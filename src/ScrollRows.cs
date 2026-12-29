using System.Diagnostics;
using System.Drawing;

namespace LocalLens;

// One active line as seen by the pure scroll-row planner.
internal readonly struct ScrollRow
{
    public readonly Rectangle Box;   // CurrentBox after this frame's motion
    public readonly Point Velocity;  // Entry.Velocity (pixels this frame)
    public readonly long LastMovedAt;
    public ScrollRow(Rectangle box, Point velocity, long lastMovedAt)
    {
        Box = box; Velocity = velocity; LastMovedAt = lastMovedAt;
    }
}

// One corroborated panel step. Direction -1 means content moved up (new rows
// enter at the bottom); +1 means content moved down (new rows enter at the top).
internal readonly struct ScrollRowsStep
{
    public readonly int Direction;
    public readonly int Rows;
    public readonly int Dy;
    public readonly Rectangle Strip; // Padded, bounded region in frame coordinates
    public readonly int Edge;        // Inferred panel leading edge (bottom or top)
    public readonly int KnownEdge;   // measured last visible row edge, in capture coordinates
    public readonly int RowHeight;
    public readonly int RowGap;
    public ScrollRowsStep(int direction, int rows, int dy, Rectangle strip, int edge, int rowHeight, int rowGap, int knownEdge=-1)
    {
        Direction = direction; Rows = rows; Dy = dy; Strip = strip; Edge = edge;
        RowHeight = rowHeight; RowGap = rowGap; KnownEdge=knownEdge;
    }
}

// The worker owns an immutable crop. Publish its finished list directly to
// this request so an already-running tick can consume it without a second wake.
internal sealed class ScrollRowsTicket
{
    public long Id;
    public IntPtr H;
    public Rectangle Area;
    public int Version;
    public string SourceSetting = "";
    public string TargetSetting = "";
    public string SourceCode = "";
    public Rectangle Crop;
    public Size FrameSize;
    public int Direction;
    public long StartedAt;
    public int KnownEdge=-1;
    public long ReaderMs;
    public bool EdgeRetry,EdgeRead;
    public Frame Pixels = default!;
    public string? Error;
    public volatile List<LabelPatch>? Completed;
}

// Pure planner: no UI, timers, OCR or Live state. All inputs are explicit so
// tests can drive it deterministically.
internal static class ScrollRowsPlanner
{
    public const int MinRows = 2;
    public const int MinRowStep = 2;       // Ignore 1px tracking jitter
    public const int MinReveal = 8;        // Ignore sub-row oscillation
    public const int MaxInputRows = 160;
    public const int MaxCropWidth = 640;
    public const int MaxCropHeight = 320;
    public const int MaxCropArea = 180000;
    public const int SidePad = 20;

    struct Item
    {
        public int L, T, R, B, Vx, Vy, Cluster;
    }

    struct Cluster
    {
        public int Count, Dir, LastL, LastT, LastR, LastB, UnionL, UnionR, MinT, MaxB;
    }

    static int Cmp(Item a, Item b)
    {
        int da = a.Vy < 0 ? -1 : 1, db = b.Vy < 0 ? -1 : 1;
        if (da != db) return da - db;
        if (a.T != b.T) return a.T - b.T;
        return a.L - b.L;
    }

    static bool HorizRelated(int l, int r, int unionL, int unionR)
    {
        int overlap = Math.Min(r, unionR) - Math.Max(l, unionL);
        if (overlap <= 0) return false;
        int minW = Math.Min(r - l, unionR - unionL);
        return minW > 0 && overlap * 100 >= minW * 20;
    }

    static void SortInts(Span<int> a, int count)
    {
        for (int i = 1; i < count; i++)
        {
            int key = a[i], j = i - 1;
            while (j >= 0 && a[j] > key) { a[j + 1] = a[j]; j--; }
            a[j + 1] = key;
        }
    }

    // Returns the best corroborated vertically moving group, or null for
    // stationary/pinned rows, jitter, horizontal pans or uncorroborated motion.
    public static ScrollRowsStep? Step(ReadOnlySpan<ScrollRow> rows, long now, Size frame)
    {
        if (frame.Width < 16 || frame.Height < 16) return null;
        Span<Item> items = stackalloc Item[MaxInputRows];
        int count = 0;
        for (int i = 0; i < rows.Length && count < items.Length; i++)
        {
            var r = rows[i];
            if (r.LastMovedAt != now) continue;
            int vx = r.Velocity.X, vy = r.Velocity.Y;
            if (vy == 0) continue;
            int avy = Math.Abs(vy), avx = Math.Abs(vx);
            if (avy < MinRowStep) continue;       // trivial jitter
            if (avx > avy) continue;              // horizontal pan dominates
            var b = r.Box;
            if (b.Width < 4 || b.Height < 4) continue;
            if (b.Right <= 0 || b.Bottom <= 0 || b.Left >= frame.Width || b.Top >= frame.Height) continue;
            items[count++] = new Item { L = b.Left, T = b.Top, R = b.Right, B = b.Bottom, Vx = vx, Vy = vy, Cluster = -1 };
        }
        if (count < MinRows) return null;

        // Group by direction and vertical/proximity order (small insertion sort).
        for (int i = 1; i < count; i++)
        {
            var key = items[i];
            int j = i - 1;
            while (j >= 0 && Cmp(items[j], key) > 0) { items[j + 1] = items[j]; j--; }
            items[j + 1] = key;
        }

        Span<Cluster> clusters = stackalloc Cluster[MaxInputRows];
        int clusterCount = 0;
        for (int i = 0; i < count; i++)
        {
            var it = items[i];
            int dir = it.Vy < 0 ? -1 : 1;
            int bestC = -1, bestGap = int.MaxValue;
            for (int c = 0; c < clusterCount; c++)
            {
                var cl = clusters[c];
                if (cl.Dir != dir) continue;
                int gap = it.T - cl.LastB;
                int h = Math.Min(it.B - it.T, cl.LastB - cl.LastT);
                int maxGap = Math.Clamp(h * 6, 48, 132);
                if (gap > maxGap || gap < -Math.Max(8, h)) continue;
                if (!HorizRelated(it.L, it.R, cl.UnionL, cl.UnionR)) continue;
                if (gap < bestGap || (gap == bestGap && bestC >= 0 && cl.Count > clusters[bestC].Count))
                {
                    bestGap = gap; bestC = c;
                }
            }
            if (bestC < 0)
            {
                bestC = clusterCount++;
                clusters[bestC] = new Cluster
                {
                    Count = 1, Dir = dir, LastL = it.L, LastT = it.T, LastR = it.R, LastB = it.B,
                    UnionL = it.L, UnionR = it.R, MinT = it.T, MaxB = it.B
                };
            }
            else
            {
                var cl = clusters[bestC];
                cl.Count++;
                cl.LastL = it.L; cl.LastT = it.T; cl.LastR = it.R; cl.LastB = it.B;
                cl.UnionL = Math.Min(cl.UnionL, it.L);
                cl.UnionR = Math.Max(cl.UnionR, it.R);
                cl.MinT = Math.Min(cl.MinT, it.T);
                cl.MaxB = Math.Max(cl.MaxB, it.B);
                clusters[bestC] = cl;
            }
            items[i].Cluster = bestC;
        }

        int best = -1;
        long bestScore = -1;
        for (int c = 0; c < clusterCount; c++)
        {
            var cl = clusters[c];
            if (cl.Count < MinRows) continue;
            long score = (long)cl.Count * 100000L + (cl.MaxB - cl.MinT);
            if (score > bestScore) { bestScore = score; best = c; }
        }
        if (best < 0) return null;

        Span<int> steps = stackalloc int[MaxInputRows];
        Span<int> heights = stackalloc int[MaxInputRows];
        Span<int> gaps = stackalloc int[MaxInputRows];
        int n = 0, prevBottom = int.MinValue / 2;
        int minAfterTop = int.MaxValue, maxAfterBottom = int.MinValue;
        int minBeforeTop = int.MaxValue, maxBeforeBottom = int.MinValue;
        int minLeft = int.MaxValue, maxRight = int.MinValue;
        for (int i = 0; i < count; i++)
        {
            if (items[i].Cluster != best) continue;
            var it = items[i];
            steps[n] = it.Vy;
            heights[n] = it.B - it.T;
            if (n > 0) gaps[n - 1] = Math.Max(0, it.T - prevBottom);
            prevBottom = it.B;
            int beforeTop = it.T - it.Vy, beforeBottom = it.B - it.Vy;
            minAfterTop = Math.Min(minAfterTop, it.T);
            maxAfterBottom = Math.Max(maxAfterBottom, it.B);
            minBeforeTop = Math.Min(minBeforeTop, beforeTop);
            maxBeforeBottom = Math.Max(maxBeforeBottom, beforeBottom);
            minLeft = Math.Min(minLeft, Math.Min(it.L, it.L - it.Vx));
            maxRight = Math.Max(maxRight, Math.Max(it.R, it.R - it.Vx));
            n++;
        }
        if (n < MinRows) return null;

        SortInts(steps, n); SortInts(heights, n); SortInts(gaps, Math.Max(0, n - 1));
        int dy = steps[n / 2];
        if (dy == 0 || Math.Abs(dy) < MinRowStep) return null;
        int dirFinal = dy < 0 ? -1 : 1;
        int rowHeight = Math.Max(4, heights[n / 2]);
        int rowGap = n > 1 ? gaps[(n - 1) / 2] : 0;
        if (rowGap <= 0) rowGap = Math.Max(8, rowHeight);
        rowGap = Math.Clamp(rowGap, 6, 64);

        int edgePad = Math.Clamp(Math.Max(12, rowGap), 12, 48);
        int overlap = Math.Clamp(rowHeight + 6, 10, 48);
        int sidePad = Math.Clamp(Math.Max(SidePad, rowHeight), SidePad, 36);
        int left = Math.Max(0, minLeft - sidePad);
        int right = Math.Min(frame.Width, maxRight + sidePad);
        if (right - left < 16) return null;

        Rectangle strip;
        int edge;
        if (dirFinal < 0)
        {
            // Content moved up: new rows arrive at the bottom of the panel.
            edge = Math.Min(frame.Height, maxBeforeBottom + edgePad);
            int top = Math.Max(0, maxAfterBottom - overlap);
            if (edge <= top) return null;
            strip = Rectangle.FromLTRB(left, top, right, edge);
        }
        else
        {
            // Content moved down: new rows arrive at the top of the panel.
            edge = Math.Max(0, minBeforeTop - edgePad);
            int bottom = Math.Min(frame.Height, minAfterTop + overlap);
            if (bottom <= edge) return null;
            strip = Rectangle.FromLTRB(left, edge, right, bottom);
        }
        strip = ClampRegion(strip, dirFinal, frame);
        if (strip.Width <= 0 || strip.Height <= 0) return null;
        return new ScrollRowsStep(dirFinal, n, dy, strip, edge, rowHeight, rowGap,
            dirFinal<0?maxAfterBottom:minAfterTop);
    }

    // Hard bounds for one immutable crop copy; keeps the leading edge when trim needed.
    // At low speeds the outermost tracked label drifts away from the viewport
    // edge while its successor is still unreadable. Keep the leading edge fixed
    // between small steps, including steps after a job has been consumed.
    public static Rectangle ExtendLeadingEdge(Rectangle region,int direction,Size frame,
        Rectangle previous,int previousDirection,int pad)
    {
        bool same=direction==previousDirection&&region.IntersectsWith(previous);
        if(direction<0){
            int bottom=Math.Max(region.Bottom+pad,same?previous.Bottom:0);
            region=Rectangle.FromLTRB(region.Left,region.Top,region.Right,Math.Min(frame.Height,bottom));
        }else{
            int top=Math.Min(region.Top-pad,same?previous.Top:frame.Height);
            region=Rectangle.FromLTRB(region.Left,Math.Max(0,top),region.Right,region.Bottom);
        }
        return ClampRegion(region,direction,frame);
    }

    public static Rectangle ClampRegion(Rectangle region, int direction, Size frame)
    {
        region = Rectangle.Intersect(region, new Rectangle(0, 0, frame.Width, frame.Height));
        if (region.Width <= 0 || region.Height <= 0) return Rectangle.Empty;
        if (region.Width > MaxCropWidth)
        {
            int left = region.Left + (region.Width - MaxCropWidth) / 2;
            region = Rectangle.FromLTRB(left, region.Top, left + MaxCropWidth, region.Bottom);
        }
        if (region.Height > MaxCropHeight)
        {
            region = direction < 0
                ? Rectangle.FromLTRB(region.Left, region.Bottom - MaxCropHeight, region.Right, region.Bottom)
                : Rectangle.FromLTRB(region.Left, region.Top, region.Right, region.Top + MaxCropHeight);
        }
        if ((long)region.Width * region.Height > MaxCropArea)
        {
            int maxH = Math.Max(1, MaxCropArea / region.Width);
            if (maxH < region.Height)
                region = direction < 0
                    ? Rectangle.FromLTRB(region.Left, region.Bottom - maxH, region.Right, region.Bottom)
                    : Rectangle.FromLTRB(region.Left, region.Top, region.Right, region.Top + maxH);
        }
        return region.Width > 0 && region.Height > 0 ? region : Rectangle.Empty;
    }

    // Reject OCR boxes cut by a crop edge that is not also the real frame edge.
    public static bool IsTruncatedAtCropEdge(Rectangle localBox, Rectangle crop, Size frame)
    {
        const int Edge = 2;
        if (localBox.Width <= 0 || localBox.Height <= 0 || crop.Width <= 0 || crop.Height <= 0) return true;
        if (localBox.Left < 0 || localBox.Top < 0 || localBox.Right > crop.Width || localBox.Bottom > crop.Height) return true;
        if (crop.Left > 0 && localBox.Left <= Edge) return true;
        if (crop.Top > 0 && localBox.Top <= Edge) return true;
        if (crop.Right < frame.Width && localBox.Right >= crop.Width - Edge) return true;
        if (crop.Bottom < frame.Height && localBox.Bottom >= crop.Height - Edge) return true;
        return false;
    }

    // Only the uncovered end of a verified moving column can need a second
    // look. A WinRT reader may return a neighbour yet omit a complete short
    // word near the crop edge. Do not retry a blank, texture or partial row.
    internal static Rectangle MissingInk(Frame f, int direction, int knownEdge,
        List<(string Text, Rectangle Box)> read)
    {
        if(f.W<26||f.H<14||direction==0)return Rectangle.Empty;
        int first=direction<0?Math.Max(0,f.H-84):0;
        int last=direction<0?f.H:Math.Min(84,f.H);
        if(knownEdge>=0){
            if(direction<0)first=Math.Max(first,knownEdge);
            else last=Math.Min(last,knownEdge);
        }
        foreach(var item in read){
            if(direction<0)first=Math.Max(first,item.Box.Bottom);
            else last=Math.Min(last,item.Box.Top);
        }
        if(last-first<12)return Rectangle.Empty;
        int bg=f.At(1,(first+last)/2);
        int l=f.W,r=-1,t=last,b=-1,pixels=0,runs=0;
        for(int y=first;y<last;y++){
            if(Frame.Diff(f.At(1,y),bg)>8||Frame.Diff(f.At(f.W-2,y),bg)>8)
                return Rectangle.Empty;
            bool ink=false;
            for(int x=2;x<f.W-2;x++){
                if(Frame.Diff(f.At(x,y),bg)<32){ink=false;continue;}
                if(!ink)runs++;
                ink=true;
                l=Math.Min(l,x);r=Math.Max(r,x);
                t=Math.Min(t,y);b=y;
                if(++pixels>5200||r-l>220||b-t>38)return Rectangle.Empty;
            }
        }
        if(l<3||r>=f.W-3||t<first+2||b>=last-2)return Rectangle.Empty;
        int w=r-l+1,h=b-t+1;
        if(h<8||w<Math.Max(15,h)||runs<h*2||pixels*20<w*h||pixels*10>w*h*7)
            return Rectangle.Empty;
        return Rectangle.FromLTRB(l,t,r+1,b+1);
    }

    // One word, doubled against a neutral margin. OCR supplies text only;
    // all geometry, masks and backgrounds are measured on original pixels.
    internal static bool RetryCovers(Rectangle result, Rectangle ink)
    {
        var expected=new Rectangle(16,16,ink.Width*2,ink.Height*2);
        var overlap=Rectangle.Intersect(result,expected);
        return ink.Width>0&&ink.Height>0&&overlap.Width*4>=expected.Width*3&&
            overlap.Height*3>=expected.Height*2&&Rectangle.Inflate(expected,8,8).Contains(result);
    }

    internal static int LaunchGap(int travel,long lastOcrMs) =>
        travel>=24&&lastOcrMs is >0 and <=16 ? 42 : 60;

    public static LabelPatch TranslatePatch(LabelPatch patch, Rectangle crop)
        => Motion.Shift(patch, crop.X, crop.Y);

    public static bool PatchInsideFrame(LabelPatch patch, Size frame)
    {
        var b = patch.Box;
        if (b.Width < 5 || b.Height < 6) return false;
        if (b.Left < 0 || b.Top < 0 || b.Right > frame.Width || b.Bottom > frame.Height) return false;
        var bounds = patch.Layout.Bounds(b);
        return bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= frame.Width && bounds.Bottom <= frame.Height;
    }

    public static bool PatchStillValid(LabelPatch patch, Frame frame)
    {
        if (frame == null) return false;
        var b = patch.Box;
        if (b.Width < 5 || b.Height < 6) return false;
        if (b.Left < 0 || b.Top < 0 || b.Right > frame.W || b.Bottom > frame.H) return false;
        return Motion.Track(patch, frame, Point.Empty) is Point;
    }

    // Only an established source in a supported OCR language, with OCR enabled
    // and a ready translation pair, may spend fast-path OCR budget.
    public static bool CanLaunch(string sourceSetting, string targetSetting, string? sourceCode,
        int sourceLanguage, bool ocrEnabled, string? languageIssue)
    {
        if (!ocrEnabled || sourceLanguage != 1 || languageIssue != null) return false;
        string src = sourceCode ?? "";
        if (!string.Equals(src, "en", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(src, "ru", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(sourceSetting, "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(sourceSetting, src, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(src, targetSetting, StringComparison.OrdinalIgnoreCase)) return false;
        return Offline.CanTranslatePair(src, targetSetting);
    }

    public static bool TicketMatches(ScrollRowsTicket t, bool disposed, IntPtr h, Rectangle area, int version,
        string sourceSetting, string targetSetting, string? sourceCode, int sourceLanguage, bool ocrEnabled, string? languageIssue)
    {
        if (disposed || t == null) return false;
        if (h == IntPtr.Zero || t.H != h || t.Version != version || area.IsEmpty || t.Area != area) return false;
        if (t.FrameSize.Width != area.Width || t.FrameSize.Height != area.Height) return false;
        if (!string.Equals(t.SourceSetting, sourceSetting, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(t.TargetSetting, targetSetting, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(t.SourceCode, sourceCode ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        if (!CanLaunch(sourceSetting, targetSetting, sourceCode, sourceLanguage, ocrEnabled, languageIssue)) return false;
        if (t.Crop.Width <= 0 || t.Crop.Height <= 0 || t.Crop.Left < 0 || t.Crop.Top < 0 ||
            t.Crop.Right > t.FrameSize.Width || t.Crop.Bottom > t.FrameSize.Height) return false;
        if ((long)t.Crop.Width * t.Crop.Height > MaxCropArea) return false;
        if (t.Pixels is null) return false;
        return true;
    }
}

// Pure accumulator: merges consecutive strips of the same panel and direction
// and drops the old strip on a reversal. Bounded by planner/ClampRegion.
internal sealed class ScrollRowsAccumulator
{
    public const long HoldMs = 400;
    public int Direction { get; private set; }
    public Rectangle Region { get; private set; }
    public int Travel { get; private set; }
    public long LastSeenAt { get; private set; }
    public int LastRows { get; private set; }
    public int LastDy { get; private set; }
    public int KnownEdge { get; private set; }=-1;
    public bool HasPending => Region.Width > 0 && Region.Height > 0;
    public bool Ready => HasPending && Travel >= ScrollRowsPlanner.MinReveal;

    public void Reset()
    {
        Direction = 0; Region = Rectangle.Empty; Travel = 0; LastSeenAt = 0; LastRows = 0; LastDy = 0; KnownEdge=-1;
    }

    public void Consume() => Reset();

    public bool Expire(long now)
    {
        if (HasPending && now - LastSeenAt > HoldMs) { Reset(); return true; }
        return false;
    }

    public void Add(ScrollRowsStep step, Size frame, long now)
    {
        bool merge = HasPending && Direction == step.Direction &&
            now - LastSeenAt <= HoldMs &&
            Math.Min(Region.Right, step.Strip.Right) - Math.Max(Region.Left, step.Strip.Left) > 0;
        if (!merge)
        {
            Reset();
            Region = step.Strip;
            Direction = step.Direction;
            Travel = Math.Abs(step.Dy);
        }
        else
        {
            Region = Rectangle.Union(Region, step.Strip);
            Travel = Math.Min(100000, Travel + Math.Abs(step.Dy));
        }
        Region = ScrollRowsPlanner.ClampRegion(Region, Direction, frame);
        if (Region.Width <= 0 || Region.Height <= 0) { Reset(); return; }
        LastSeenAt = now;
        LastRows = step.Rows;
        LastDy = step.Dy;
        KnownEdge=step.KnownEdge;
    }
}

internal sealed partial class Live
{
    long scrollRowsReaderMs;
    const long ScrollRowsFlightTimeoutMs = 1800;
    const long ScrollRowsFailureCooldownMs = 250;

    readonly ScrollRowsAccumulator scrollRowsAcc = new();
    ScrollRowsTicket? scrollRowsFlight;
    bool scrollRowsBusy;
    long scrollRowsNextId, scrollRowsNextAt;
    Rectangle scrollRowsLastCrop;
    int scrollRowsDirection;
    long scrollRowsPriorityUntil,scrollRowsFallbackAt;
    int scrollRowsActiveWorkers;
    WindowsText? scrollRowsText; // independent lazy reader; never warmed or shared

    void ScrollRowsReset()
    {
        scrollRowsAcc.Reset();
        scrollRowsFlight = null;
        scrollRowsBusy = false;
        scrollRowsNextAt = scrollRowsReaderMs = 0;
        scrollRowsLastCrop=Rectangle.Empty;
        scrollRowsDirection=0;
        scrollRowsPriorityUntil=scrollRowsFallbackAt=0;
        // Do not reset scrollRowsActiveWorkers/scrollRowsText: an older worker
        // may still be finishing and is rejected by its ticket id; the lazy
        // reader is reused without warming or duplicating Tesseract.
    }

    // Called on UI right after the existing motion tracking updated entries.
    void ScrollRowsAfterMotion(Frame f, IntPtr h, Rectangle a, long now)
    {
        if (disposed || f == null || a.IsEmpty || h != target || f.W != a.Width || f.H != a.Height) return;

        var size = new Size(f.W, f.H);
        Span<ScrollRow> rows = stackalloc ScrollRow[ScrollRowsPlanner.MaxInputRows];
        int n = 0;
        for (int i = 0; i < active.Count && n < rows.Length; i++)
        {
            var e = active[i];
            if (e.Hidden || e.LastMovedAt != now) continue;
            if (e.Velocity.Y == 0) continue;
            rows[n++] = new ScrollRow(e.Source.Layout.Bounds(CurrentBox(e)), e.Velocity, e.LastMovedAt);
        }
        // Wheel events are deliberately not used as evidence: only actual
        // verified movement of multiple rows can feed the planner/accumulator.
        ScrollRowsStep? step = n >= ScrollRowsPlanner.MinRows ? ScrollRowsPlanner.Step(rows[..n], now, size) : null;
        if (step is ScrollRowsStep s){
            if(scrollRowsDirection!=s.Direction||now>scrollRowsPriorityUntil+ScrollRowsAccumulator.HoldMs){
                scrollRowsLastCrop=Rectangle.Empty;
                scrollRowsDirection=s.Direction;
            }
            scrollRowsAcc.Add(s, size, now);
        }
        else scrollRowsAcc.Expire(now);

        if (scrollRowsBusy && scrollRowsFlight is { Completed:null } timed && now - timed.StartedAt >= ScrollRowsFlightTimeoutMs)
        {
            Diag.Event("scroll_ocr_drop", ("reason", "timeout"), ("id", timed.Id), ("ms", now - timed.StartedAt));
            scrollRowsFlight = null;
            scrollRowsBusy = false;
        }

        PrepareCommands(f,now,!step.HasValue);
        if (!scrollRowsAcc.Ready) return;
        // A ready result and a new step can land in the same capture. Consume
        // it now, after direction validation, instead of delaying the next crop
        // by a whole tick. The usual delivery also handles mid-tick completion.
        if(scrollRowsFlight?.Completed!=null)ScrollRowsDeliver(f,now);
        if (!ScrollRowsPlanner.CanLaunch(sourceSetting, targetSetting, effectiveSource, sourceLanguage, ReadPictures, languageIssue))
        {
            scrollRowsAcc.Reset();
            return;
        }
        if (closing) { scrollRowsAcc.Reset(); return; }
        if(scrollRowsFallbackAt==0||now>scrollRowsPriorityUntil+ScrollRowsAccumulator.HoldMs)
            scrollRowsFallbackAt=now+420;
        scrollRowsPriorityUntil=now+100;
        int direction = scrollRowsAcc.Direction;
        var region=ScrollRowsPlanner.ExtendLeadingEdge(scrollRowsAcc.Region,direction,size,
            scrollRowsLastCrop,scrollRowsDirection,72);
        scrollRowsLastCrop=region;
        if (region.Width < 16 || region.Height < 16) { scrollRowsAcc.Reset(); return; }
        // A new physical step can resolve immediately even when OCR is busy.
        // Idle captures never probe the same pixels over and over.
        if(step.HasValue&&TryCommandInk(f,region,direction,scrollRowsAcc.KnownEdge,scrollRowsAcc.Travel)){
            scrollRowsAcc.Consume();
            return;
        }
        if(scrollRowsBusy||Volatile.Read(ref scrollRowsActiveWorkers)!=0||now<scrollRowsNextAt)return;
        Frame crop;
        try { crop = new Frame(f, region); }
        catch { scrollRowsAcc.Reset(); return; }

        var ticket = new ScrollRowsTicket
        {
            Id = ++scrollRowsNextId, H = h, Area = a, Version = generation,
            SourceSetting = sourceSetting, TargetSetting = targetSetting, SourceCode = effectiveSource ?? "en",
            Crop = region, FrameSize = size, Direction = direction, StartedAt = now, Pixels = crop
        };
        // A job can start one or more idle captures after the movement.
        // Preserve the measured edge even when this tick has no moving rows.
        if(scrollRowsAcc.KnownEdge>=0)
            ticket.KnownEdge=Math.Clamp(scrollRowsAcc.KnownEdge-region.Top,0,region.Height);
        scrollRowsNextAt=now+ScrollRowsPlanner.LaunchGap(scrollRowsAcc.Travel,scrollRowsReaderMs);
        scrollRowsAcc.Consume();
        scrollRowsFlight = ticket;
        scrollRowsBusy = true;
        Interlocked.Increment(ref scrollRowsActiveWorkers);
        Diag.Event("scroll_ocr_start", ("v", ticket.Version), ("id", ticket.Id), ("dir", direction),
            ("x", region.X), ("y", region.Y), ("w", region.Width), ("h", region.Height));
        StartScrollRowsWorker(ticket);
    }

    // Consumes the staged result on the next fresh capture; Accept re-verifies
    // every patch against this frame's pixels before any label can appear.
    void ScrollRowsDeliver(Frame f, long now)
    {
        var ticket = scrollRowsFlight;
        if(ticket==null||ticket.Completed is not {} patches)return;
        scrollRowsFlight=null;
        scrollRowsBusy=false;
        if (!ScrollRowsPlanner.TicketMatches(ticket, disposed, target, area, generation,
                sourceSetting, targetSetting, effectiveSource, sourceLanguage, ReadPictures, languageIssue) ||
            ticket.FrameSize.Width != f.W || ticket.FrameSize.Height != f.H)
        {
            if (!disposed) Diag.Event("scroll_ocr_drop", ("reason", "stale_frame"), ("v", ticket.Version));
            return;
        }
        if(closing||ticket.Direction!=scrollRowsDirection)return;
        scrollRowsReaderMs=ticket.ReaderMs;
        if(ticket.Error!=null){
            scrollRowsReaderMs=0;
            scrollRowsNextAt=Math.Max(scrollRowsNextAt,now+ScrollRowsFailureCooldownMs);
            return;
        }
        // Accept already re-tracks candidates against f. Do not search twice.
        int added=Accept(patches, ticket.Version, true, incoming:true);
        if(ticket.EdgeRetry&&!ticket.EdgeRead&&added==0&&scrollRowsAcc.LastSeenAt<=ticket.StartedAt){
            // A confirmed but unreadable word warrants a normal scan if the
            // panel stopped. Respect the existing full OCR throttle.
            ocrDirty=true;
            scrollRowsFallbackAt=Math.Min(scrollRowsFallbackAt,now+35);
        }
        Diag.Event("scroll_ocr_deliver", ("v", ticket.Version), ("n", added), ("rej", patches.Count-added),
            ("ms", clock.ElapsedMilliseconds - ticket.StartedAt), ("dir", ticket.Direction));
    }

    static bool RetryMissingWord(ScrollRowsTicket ticket,WindowsText reader,
        List<(string Text,Rectangle Box)> read,List<(string Text,Rectangle Box)> nodes)
    {
        if(ticket.SourceCode!="en")return false;
        var ink=ScrollRowsPlanner.MissingInk(ticket.Pixels,ticket.Direction,ticket.KnownEdge,read);
        if(ink.IsEmpty||ScrollRowsPlanner.IsTruncatedAtCropEdge(ink,ticket.Crop,ticket.FrameSize))return false;
        ticket.EdgeRetry=true;
        try{
            using var enlarged=new Bitmap(ink.Width*2+32,ink.Height*2+32,
                System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using(var g=Graphics.FromImage(enlarged)){
                g.Clear(Color.FromArgb(unchecked((int)0xff000000)|ticket.Pixels.At(1,ink.Top)));
                g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Half;
                ticket.Pixels.WithReadOnlyBitmap(original=>
                    g.DrawImage(original,new Rectangle(12,12,(ink.Width+4)*2,(ink.Height+4)*2),
                        Rectangle.Inflate(ink,2,2),GraphicsUnit.Pixel));
            }
            var result=reader.ReadBilingual(enlarged)??reader.Read(enlarged);
            if(result==null||result.Count!=1)return false;
            var word=result[0];
            if(!ScrollRowsPlanner.RetryCovers(word.Box,ink)||!SourceLanguage.AcceptsText(word.Text,"en")||
                word.Text.Length is <3 or >32||!word.Text.All(char.IsAsciiLetter)||
                !WindowsText.KnownUiWord(word.Text))return false;
            nodes.Add((word.Text,ink));
            return true;
        }catch(Exception){return false;} // A retry never discards the original read.
    }

    void StartScrollRowsWorker(ScrollRowsTicket ticket)
    {
        try
        {
            var worker = new Thread(() =>
            {
                long t0 = Diag.Ticks();
                var patches = new List<LabelPatch>();
                string? error = null;
                int readCount = 0, dropped = 0;
                try
                {
                    var crop = ticket.Crop;
                    string source = ticket.SourceCode;
                    var text = scrollRowsText ??= new WindowsText();
                    bool bilingual=false;
                    var read=ticket.Pixels.WithReadOnlyBitmap(bitmap=>{
                        var result=text.ReadBilingual(bitmap);
                        bilingual=result!=null;
                        return result??(source=="en"?text.Read(bitmap):null);
                    });
                    if (read == null) error = "no_reader";
                    else
                    {
                        readCount = read.Count;
                        var nodes = new List<(string Text, Rectangle Box)>(read.Count);
                        foreach (var item in read)
                        {
                            if (string.IsNullOrWhiteSpace(item.Text) ||
                                !SourceLanguage.AcceptsText(item.Text, source) ||
                                ScrollRowsPlanner.IsTruncatedAtCropEdge(item.Box, crop, ticket.FrameSize))
                            {
                                dropped++;
                                continue;
                            }
                            nodes.Add(item);
                        }
                        if (nodes.Count > 0 && !bilingual && string.Equals(source, "en", StringComparison.OrdinalIgnoreCase))
                        {
                            string joined = string.Join(" ", nodes.Select(x => x.Text));
                            if (SourceLanguage.LooksGarbled(joined)) { dropped += nodes.Count; nodes.Clear(); }
                        }
                        // Do not hold a first result back for a speculative
                        // retry, and do not double work on a saturated reader.
                        if(ticket.KnownEdge>=0&&read.Count<=3&&
                            !nodes.Exists(n=>ticket.Direction<0?n.Box.Top>=ticket.KnownEdge:n.Box.Bottom<=ticket.KnownEdge)&&
                            (Diag.Ticks()-t0)*1000.0/Stopwatch.Frequency<32)
                            ticket.EdgeRead=RetryMissingWord(ticket,text,read,nodes);
                        if (nodes.Count > 0)
                        {
                            var extracted = ExtractPatches(ticket.Pixels, nodes, false, source);
                            foreach (var p in extracted)
                            {
                                var placed = ScrollRowsPlanner.TranslatePatch(p, crop);
                                if (ScrollRowsPlanner.PatchInsideFrame(placed, ticket.FrameSize)) patches.Add(placed);
                                else dropped++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name;
                    patches.Clear();
                }
                finally
                {
                    ticket.Error=error;
                    ticket.ReaderMs=Math.Max(1,(long)((Diag.Ticks()-t0)*1000.0/Stopwatch.Frequency));
                    Interlocked.Decrement(ref scrollRowsActiveWorkers);
                    ticket.Completed=patches;
                }
                long ticks = Diag.Ticks() - t0;
                Diag.Event("scroll_ocr", ("ms", ticks * 1000.0 / Stopwatch.Frequency), ("n", patches.Count),
                    ("read", readCount), ("drop", dropped), ("w", ticket.Crop.Width), ("h", ticket.Crop.Height),
                    ("v", ticket.Version), ("dir", ticket.Direction), ("err", error ?? ""),
                    ("edge",ticket.EdgeRetry?1:0),("edgeRead",ticket.EdgeRead?1:0));
                Post(()=>{
                    if(!ReferenceEquals(scrollRowsFlight,ticket)||disposed||wakeQueued||!tick.Enabled)return;
                    // Already on the UI thread. Revalidate against a fresh
                    // capture without a second trip through the message queue.
                    try{UpdateFrame();}catch(Exception e){Reset();Status("Сбой "+e.Message);}
                });
            })
            { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "LocalLensScrollOcr" };
            worker.Start();
        }
        catch (Exception ex)
        {
            Interlocked.Decrement(ref scrollRowsActiveWorkers);
            if (scrollRowsFlight != null && scrollRowsFlight.Id == ticket.Id)
            {
                scrollRowsFlight = null;
                scrollRowsBusy = false;
                scrollRowsNextAt = clock.ElapsedMilliseconds + ScrollRowsFailureCooldownMs;
            }
            Diag.Event("scroll_ocr_drop", ("reason", "start_failed"), ("err", ex.GetType().Name));
        }
    }
}
