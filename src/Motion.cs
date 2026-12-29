using System.Drawing;
using System.Runtime.CompilerServices;

namespace LocalLens;

/// <summary>
/// Tracks pixel-aligned UI text. Offsets are absolute relative to the original
/// patch. The tracker is hinted by per-item velocity but always re-verifies the
/// actual glyph pixels in the newest frame: a hint can never paint a stale line.
/// </summary>
internal static class Motion
{
    const int StrictTolerance = 12;
    const int SoftTolerance = 20;
    const int BackgroundTolerance = 28;
    const int MaxInkTolerance = 36;

    // Search envelope around the predicted position. Smooth scrolling is covered
    // by the prediction; these bounds cover acceleration and short hand-offs.
    // Larger jumps intentionally fail and are resolved by a fresh fast scan.
    public const int NearRange = 56;
    public const int VerticalRange = 384;
    public const int AxialHorizontalRange = 192;

    // Immutable, per-patch working set. LabelPatch is a record shared by active
    // entries for many frames, so its classification work is paid once. The
    // weak table keeps the original record's lifetime and reference identity.
    sealed class PatchInfo
    {
        public readonly Rectangle Box;
        public readonly InSample[] Inside;
        public readonly OutSample[] Outside;
        public readonly MaskSample[] MaskChecks;
        public readonly PrefilterSample[] Prefilters;
        public readonly int BaseBackground;
        public readonly int StrongTotal;
        public readonly int AllowedStrongMiss;
        public readonly int AnchorX, AnchorY, AnchorValue;
        public readonly bool HasAnchor;

        public PatchInfo(Rectangle box, InSample[] inside, OutSample[] outside,
            MaskSample[] maskChecks, PrefilterSample[] prefilters, int baseBackground,
            int strongTotal, int allowedStrongMiss, int anchorX, int anchorY,
            int anchorValue, bool hasAnchor)
        {
            Box = box;
            Inside = inside;
            Outside = outside;
            MaskChecks = maskChecks;
            Prefilters = prefilters;
            BaseBackground = baseBackground;
            StrongTotal = strongTotal;
            AllowedStrongMiss = allowedStrongMiss;
            AnchorX = anchorX;
            AnchorY = anchorY;
            AnchorValue = anchorValue;
            HasAnchor = hasAnchor;
        }
    }

    readonly struct InSample
    {
        public readonly int X, Y, Value, Contrast;
        public readonly bool Strong;
        public InSample(int x, int y, int value, int contrast)
        {
            X = x; Y = y; Value = value; Contrast = contrast;
            Strong = contrast >= 48;
        }
    }

    readonly struct OutSample
    {
        public readonly int X, Y, Value;
        public OutSample(int x, int y, int value) { X = x; Y = y; Value = value; }
    }

    readonly struct MaskSample
    {
        public readonly int X, Y, Background;
        public MaskSample(int x, int y, int background) { X = x; Y = y; Background = background; }
    }

    readonly struct PrefilterSample
    {
        public readonly int X, Y, Value;
        public PrefilterSample(int x, int y, int value) { X = x; Y = y; Value = value; }
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LabelPatch, PatchInfo> Infos = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Diff(int a, int b)
    {
        int dr = (a & 255) - (b & 255);
        if (dr < 0) dr = -dr;
        int dg = ((a >> 8) & 255) - ((b >> 8) & 255);
        if (dg < 0) dg = -dg;
        int db = ((a >> 16) & 255) - ((b >> 16) & 255);
        if (db < 0) db = -db;
        int m = dr > dg ? dr : dg;
        return m > db ? m : db;
    }

    static PatchInfo InfoFor(LabelPatch p) => Infos.GetValue(p, static k => BuildInfo(k));

    static PatchInfo BuildInfo(LabelPatch p)
    {
        var box = p.Box;
        int maskCount = p.Mask.Length;
        int baseBg = maskCount > 0 ? p.Mask[maskCount / 2].Background : 0;

        var inside = new List<InSample>(p.Samples.Length);
        var outside = new List<OutSample>(p.Samples.Length);
        foreach (var s in p.Samples)
        {
            if (box.Contains(s.X, s.Y))
                inside.Add(new InSample(s.X, s.Y, s.Value, Diff(s.Value, baseBg)));
            else
                outside.Add(new OutSample(s.X, s.Y, s.Value));
        }

        var insideArray = inside.ToArray();
        var outsideArray = outside.ToArray();

        // Strongest-contrast glyph sample is the cheap first-stage anchor. Ties
        // resolve exactly as the original scan (first sample wins).
        int anchorIndex = -1;
        int contrast = -1;
        for (int i = 0; i < insideArray.Length; i++)
        {
            int d = insideArray[i].Contrast;
            if (d > contrast) { contrast = d; anchorIndex = i; }
        }
        bool hasAnchor = anchorIndex >= 0 && contrast >= 24;
        int ax = anchorIndex >= 0 ? insideArray[anchorIndex].X : 0;
        int ay = anchorIndex >= 0 ? insideArray[anchorIndex].Y : 0;
        int av = anchorIndex >= 0 ? insideArray[anchorIndex].Value : 0;

        int strongTotal = 0;
        for (int i = 0; i < insideArray.Length; i++)
            if (insideArray[i].Strong) strongTotal++;

        // Secondary strong anchors only run after the primary anchor passes.
        // They reject solely when enough definite (>36) ink misses exist that
        // the tolerant strong-ink rule (>=82%) could not possibly accept them.
        PrefilterSample[] prefilters = Array.Empty<PrefilterSample>();
        int allowedStrongMiss = (strongTotal * 18) / 100;
        if (strongTotal >= 4)
        {
            var strong = new List<int>(strongTotal);
            for (int i = 0; i < insideArray.Length; i++)
                if (insideArray[i].Strong && i != anchorIndex) strong.Add(i);
            int take = Math.Min(strong.Count, Math.Min(24, Math.Max(10, allowedStrongMiss + 1)));
            if (take > allowedStrongMiss && take > 0)
            {
                prefilters = new PrefilterSample[take];
                for (int k = 0; k < take; k++)
                {
                    int pos = take == 1 ? 0 : (int)((long)k * (strong.Count - 1) / (take - 1));
                    var s = insideArray[strong[pos]];
                    prefilters[k] = new PrefilterSample(s.X, s.Y, s.Value);
                }
            }
        }

        int stride = Math.Max(1, maskCount / 40);
        var maskSamples = new List<MaskSample>(Math.Min(maskCount, 41));
        for (int i = maskCount - 1; i >= 0; i -= stride)
        {
            var m = p.Mask[i];
            maskSamples.Add(new MaskSample(m.X, m.Y, m.Background));
        }

        return new PatchInfo(box, insideArray, outsideArray, maskSamples.ToArray(), prefilters,
            baseBg, strongTotal, allowedStrongMiss, ax, ay, av, hasAnchor);
    }

    // Fast companion for scroll-following: verify the unchanged static identity
    // first (pinned headers), then the predicted global shift (one tolerant
    // match). Returns null when neither fits, so the caller can fall back to Track.
    public static Point? Follow(LabelPatch p, Frame f, Point current, int dx, int dy)
    {
        if (p.Samples.Length < 4 || p.Mask.Length == 0) return null;
        var info = InfoFor(p);
        bool fitsCurrent = Fits(p, f, current.X, current.Y);
        // Strict static identity wins over a tolerant candidate so a pinned
        // header or static menu item never drifts with a scrolled document.
        if (fitsCurrent && MatchesStrict(info, f, current.X, current.Y)) return current;

        var candidate = new Point(current.X + dx, current.Y + dy);
        bool fitsCandidate = candidate != current && Fits(p, f, candidate.X, candidate.Y);
        if (fitsCandidate &&
            (MatchesStrict(info, f, candidate.X, candidate.Y) ||
             MatchesTolerantAllowed(info, f, candidate.X, candidate.Y)))
            return candidate;
        if (fitsCurrent && MatchesTolerantAllowed(info, f, current.X, current.Y)) return current;
        return null;
    }

    // The global shift is quantised separately in each frame. Once a row
    // returns from behind an obstruction, the sum is often off by 1-3 pixels.
    // Stay on the same column and never accept the displacement on its own.
    internal static Point? ReturningRow(LabelPatch p, Frame f, Point previous, int dy)
    {
        if (Follow(p, f, previous, 0, dy) is Point exact) return exact;
        if (p.Samples.Length < 4 || p.Mask.Length == 0 || p.Box.Width > f.W || p.Box.Height > f.H) return null;
        var info = InfoFor(p);
        if (!info.HasAnchor) return null;
        return Probe(p, f, new Point(previous.X, previous.Y + dy), info, 0, 4, 1);
    }

    // Only rejects candidates that the tolerant strong-ink rule (>=82% within
    // at most 36) could not possibly accept. Lets direct hypotheses skip the
    // mode histogram on unrelated/empty surfaces without changing matching.
    static bool TolerantImpossible(PatchInfo info, Frame f, int dx, int dy)
    {
        if (info.StrongTotal < 4) return false;
        var pre = info.Prefilters;
        int allowed = info.AllowedStrongMiss;
        if (pre.Length <= allowed) return false;
        int miss = 0;
        int w = f.W, h = f.H;
        int[] pixels = f.Pixels;
        for (int i = 0; i < pre.Length; i++)
        {
            var s = pre[i];
            int x = s.X + dx, y = s.Y + dy;
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return true;
            if (Diff(pixels[y * w + x] & 0xffffff, s.Value) > MaxInkTolerance)
            {
                if (++miss > allowed) return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool MatchesTolerantAllowed(PatchInfo info, Frame f, int dx, int dy) =>
        !TolerantImpossible(info, f, dx, dy) && MatchesTolerant(info, f, dx, dy);

    public static Point? Track(LabelPatch p, Frame f, Point previous)
        => Track(p, f, previous, Point.Empty);

    public static Point? Track(LabelPatch p, Frame f, Point previous, Point velocity)
        => Track(p, f, previous, velocity, velocity);

    // Time scaling is only an extra proposal. Preserve the full legacy search,
    // including reversals, if the nearest samples do not prove this displacement.
    internal static Point? Track(LabelPatch p, Frame f, Point previous, Point velocity, Point timedStep)
    {
        if (p.Samples.Length < 4 || p.Mask.Length == 0) return null;
        var box = p.Box;
        if (box.Width <= 0 || box.Height <= 0 || box.Width > f.W || box.Height > f.H) return null;
        var info = InfoFor(p);

        // Static hit is both the common case and the proof there is no jitter.
        if (!Fits(p, f, previous.X, previous.Y)) return null;
        if (MatchesStrict(info, f, previous.X, previous.Y)) return previous;

        // A flat/thin patch without a contrasting glyph cannot be re-acquired.
        if (!info.HasAnchor) return null;

        if (timedStep != velocity && !timedStep.IsEmpty)
        {
            var timed = new Point(previous.X + timedStep.X, previous.Y + timedStep.Y);
            if (Fits(p, f, timed.X, timed.Y) && MatchesStrict(info, f, timed.X, timed.Y))
                return timed;
            // Do not widen this probe for delayed frames. Only rounding error
            // and compositor quantisation are handled here.
            if (Probe(p, f, timed, info, 2, 2, null) is Point matched) return matched;
        }
        Point predicted = new(previous.X + velocity.X, previous.Y + velocity.Y);
        if (predicted != previous && Fits(p, f, predicted.X, predicted.Y)
            && (MatchesStrict(info,f,predicted.X,predicted.Y)||
                MatchesTolerantAllowed(info, f, predicted.X, predicted.Y))) return predicted;

        // After an abrupt stop, neither the forward nor reverse search square
        // covers the few pixels next to the last position. Check this small
        // stop region before roaming for duplicate labels in a distant panel.
        if (Math.Abs((long)velocity.X) > NearRange-6 || Math.Abs((long)velocity.Y) > NearRange-6)
        {
            if (MatchesTolerantAllowed(info, f, previous.X, previous.Y)) return previous;
            if (Probe(p, f, previous, info, 6, 6, 1) is Point stop) return stop;
        }

        // 1) Bounded 2D neighbourhood ordered by distance to the prediction.
        // The scan checks the anchor pixel (and cheap secondary anchors) before
        // running the full tolerant verification, so negative probes are cheap.
        Point? near = Probe(p, f, predicted, info, NearRange, NearRange, null);
        if (near.HasValue) return near;

        // On a large hand-off the unchanged placeholder may sit outside the
        // forward probe envelope. Tolerate tint/antialias drift there before
        // roaming, which also keeps pinned labels pinned.
        if (Fits(p, f, previous.X, previous.Y)
            && MatchesTolerantAllowed(info, f, previous.X, previous.Y)) return previous;

        bool hasVelocity = velocity != Point.Empty;
        Point revFull = default, revHalf = default;
        if (hasVelocity)
        {
            // Velocity is the previous frame's displacement. On a reversal the
            // target lies back along the opposite ray; on acceleration it lies
            // farther along the forward ray. Check exact fractional/multiple
            // hypotheses first (cheaply anchor-prefiltered), nearest to the
            // forward prediction first. This avoids diagonal axial misses.
            Point? scaled = ScaledHypothesis(p, f, previous, velocity, predicted, info);
            if (scaled.HasValue) return scaled;

            revFull = Scale(previous, velocity, -1, 1);
            revHalf = Scale(previous, velocity, -1, 2);

            // A reversal that is slightly off the exact multiple is caught by
            // the same bounded neighbourhood around the reverse predictions.
            // Only worth scanning when the old velocity is big enough for those
            // neighbourhoods to leave the already-searched forward envelope.
            if (Math.Abs(velocity.X) * 2 > NearRange || Math.Abs(velocity.Y) * 2 > NearRange)
            {
                if (!InsideForwardEnvelope(revHalf, predicted) && revHalf != previous)
                {
                    Point? halfNear = Probe(p, f, revHalf, info, NearRange, NearRange, null);
                    if (halfNear.HasValue) return halfNear;
                }
                if (!InsideForwardEnvelope(revFull, predicted) && revFull != previous && revFull != revHalf)
                {
                    Point? fullNear = Probe(p, f, revFull, info, NearRange, NearRange, null);
                    if (fullNear.HasValue) return fullNear;
                }
            }
        }

        // 2) Vertical axial hand-off (fast scroll / PageUp / PageDown) at the
        // predicted and previous columns, plus reverse predictions for a
        // reversal whose vertical error exceeds the near neighbourhood.
        // 3) Horizontal axial hand-off for panning and slider drags. The near
        // boxes are not repeated.
        int fromY = NearRange + 1, fromX = NearRange + 1;
        Point? vertical = ProbeVertical(p, f, predicted.X, predicted.Y, previous.X, info, fromY);
        if (vertical.HasValue) return vertical;
        if (hasVelocity)
        {
            if (revHalf != previous && revHalf.X != predicted.X && revHalf.X != previous.X)
            {
                vertical = Probe(p, f, revHalf, info, 0, VerticalRange, fromY);
                if (vertical.HasValue) return vertical;
            }
            if (revFull != previous && revFull.X != predicted.X && revFull.X != previous.X &&
                revFull.X != revHalf.X)
            {
                vertical = Probe(p, f, revFull, info, 0, VerticalRange, fromY);
                if (vertical.HasValue) return vertical;
            }
        }

        Point? horizontal = ProbeHorizontal(p, f, predicted.X, predicted.Y, previous.Y, info, fromX);
        if (horizontal.HasValue) return horizontal;
        if (hasVelocity)
        {
            if (revHalf != previous && revHalf.Y != predicted.Y && revHalf.Y != previous.Y)
            {
                horizontal = Probe(p, f, revHalf, info, AxialHorizontalRange, 0, fromX);
                if (horizontal.HasValue) return horizontal;
            }
            if (revFull != previous && revFull.Y != predicted.Y && revFull.Y != previous.Y &&
                revFull.Y != revHalf.Y)
            {
                horizontal = Probe(p, f, revFull, info, AxialHorizontalRange, 0, fromX);
                if (horizontal.HasValue) return horizontal;
            }
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Point Scale(Point previous, Point velocity, int num, int den)
    {
        long x = previous.X + (long)velocity.X * num / den;
        long y = previous.Y + (long)velocity.Y * num / den;
        if (x < int.MinValue) x = int.MinValue;
        else if (x > int.MaxValue) x = int.MaxValue;
        if (y < int.MinValue) y = int.MinValue;
        else if (y > int.MaxValue) y = int.MaxValue;
        return new Point((int)x, (int)y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool InsideForwardEnvelope(Point candidate, Point predicted) =>
        Math.Abs(candidate.X - predicted.X) <= NearRange &&
        Math.Abs(candidate.Y - predicted.Y) <= NearRange;

    static Point? ScaledHypothesis(LabelPatch p, Frame f, Point previous, Point velocity,
        Point predicted, PatchInfo info)
    {
        // Forward acceleration/deceleration and reversed motion, including
        // horizontal components. Candidates already covered by the forward
        // near scan are skipped; the winner is nearest to the prediction.
        ReadOnlySpan<(int Num, int Den)> scales = stackalloc (int, int)[]
        {
            (2, 1), (3, 2), (1, 2),
            (-1, 1), (-1, 2), (-3, 4), (-3, 2), (-2, 1), (-1, 4)
        };
        Point best = default;
        bool found = false;
        long bestScore = long.MaxValue;
        for (int i = 0; i < scales.Length; i++)
        {
            var cand = Scale(previous, velocity, scales[i].Num, scales[i].Den);
            if (cand == previous || cand == predicted) continue;
            if (!Fits(p, f, cand.X, cand.Y)) continue;
            if (InsideForwardEnvelope(cand, predicted)) continue;
            if (!MatchesTolerantAllowed(info, f, cand.X, cand.Y)) continue;
            long dx = (long)cand.X - predicted.X;
            long dy = (long)cand.Y - predicted.Y;
            long score = dx * dx + dy * dy;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
                found = true;
            }
        }
        return found ? best : null;
    }

    static Point? ProbeVertical(LabelPatch p, Frame f, int predictedX, int predictedY,
        int previousX, PatchInfo info, int minRing)
    {
        Point? hit = Probe(p, f, new Point(predictedX, predictedY), info, 0, VerticalRange, minRing);
        if (hit.HasValue) return hit;
        if (previousX == predictedX) return null;
        return Probe(p, f, new Point(previousX, predictedY), info, 0, VerticalRange, minRing);
    }

    static Point? ProbeHorizontal(LabelPatch p, Frame f, int predictedX, int predictedY,
        int previousY, PatchInfo info, int minRing)
    {
        Point? hit = Probe(p, f, new Point(predictedX, predictedY), info, AxialHorizontalRange, 0, minRing);
        if (hit.HasValue) return hit;
        if (previousY == predictedY) return null;
        return Probe(p, f, new Point(predictedX, previousY), info, AxialHorizontalRange, 0, minRing);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Fits(LabelPatch p, Frame f, int dx, int dy) =>
        Fits(p.Box, f, dx, dy);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Fits(Rectangle box, Frame f, int dx, int dy) =>
        box.Width > 0 && box.Height > 0 && box.Width <= f.W && box.Height <= f.H
        && (uint)(box.Left + dx) <= (uint)(f.W - box.Width)
        && (uint)(box.Top + dy) <= (uint)(f.H - box.Height);

    // Probe offsets in a rectangle around center, in rings of increasing
    // Chebyshev distance. minRing skips offsets already covered by an earlier
    // stage. Returns the first verified match, i.e. the nearest one.
    static unsafe Point? Probe(LabelPatch p, Frame f, Point center, PatchInfo info,
        int rangeX, int rangeY, int? minRing)
    {
        var box = p.Box;
        int left = Math.Max(-box.Left, center.X - rangeX);
        int right = Math.Min(f.W - box.Right, center.X + rangeX);
        int top = Math.Max(-box.Top, center.Y - rangeY);
        int bottom = Math.Min(f.H - box.Bottom, center.Y + rangeY);
        if (left > right || top > bottom) return null;

        int startRing = minRing ?? 0;
        int maxRing = Math.Max(rangeX, rangeY);
        int w = f.W;
        fixed (int* pixels = f.Pixels)
        {
            if (rangeX == 0)
            {
                if (center.X < left || center.X > right) return null;
                int maxR = Math.Min(rangeY, Math.Max(Math.Abs(top - center.Y), Math.Abs(bottom - center.Y)));
                for (int r = startRing; r <= maxR; r++)
                {
                    int oy = center.Y + r;
                    if (oy >= top && oy <= bottom)
                    {
                        Point? down = ProbeAtPointer(p, f, info, pixels, w, center.X, oy);
                        if (down.HasValue) return down;
                    }
                    if (r > 0)
                    {
                        oy = center.Y - r;
                        if (oy >= top && oy <= bottom)
                        {
                            Point? up = ProbeAtPointer(p, f, info, pixels, w, center.X, oy);
                            if (up.HasValue) return up;
                        }
                    }
                }
                return null;
            }
            if (rangeY == 0)
            {
                if (center.Y < top || center.Y > bottom) return null;
                int maxR = Math.Min(rangeX, Math.Max(Math.Abs(left - center.X), Math.Abs(right - center.X)));
                for (int r = startRing; r <= maxR; r++)
                {
                    int ox = center.X + r;
                    if (ox >= left && ox <= right)
                    {
                        Point? rightHit = ProbeAtPointer(p, f, info, pixels, w, ox, center.Y);
                        if (rightHit.HasValue) return rightHit;
                    }
                    if (r > 0)
                    {
                        ox = center.X - r;
                        if (ox >= left && ox <= right)
                        {
                            Point? leftHit = ProbeAtPointer(p, f, info, pixels, w, ox, center.Y);
                            if (leftHit.HasValue) return leftHit;
                        }
                    }
                }
                return null;
            }

            int ringLimit = maxRing;
            const int InnerRing = 8;
            bool useOuterScan = rangeX == NearRange && rangeY == NearRange && maxRing > InnerRing;
            if (useOuterScan) ringLimit = InnerRing;
            for (int r = startRing; r <= ringLimit; r++)
            {
                // Top edge, left to right.
                int oy = center.Y - r;
                if (oy >= top && oy <= bottom)
                {
                    int x0 = Math.Max(center.X - r, left);
                    int x1 = Math.Min(center.X + r, right);
                    for (int ox = x0; ox <= x1; ox++)
                    {
                        Point? hit = ProbeAtPointer(p, f, info, pixels, w, ox, oy);
                        if (hit.HasValue) return hit;
                    }
                }
                // Side edges: left then right for each intermediate row.
                int yStart = Math.Max(center.Y - r + 1, top);
                int yEnd = Math.Min(center.Y + r - 1, bottom);
                if (yStart <= yEnd)
                {
                    int sideL = center.X - r;
                    int sideR = center.X + r;
                    bool lOk = sideL >= left && sideL <= right;
                    bool rOk = sideR >= left && sideR <= right;
                    if (lOk || rOk)
                    {
                        for (int y = yStart; y <= yEnd; y++)
                        {
                            if (lOk)
                            {
                                Point? lHit = ProbeAtPointer(p, f, info, pixels, w, sideL, y);
                                if (lHit.HasValue) return lHit;
                            }
                            if (rOk)
                            {
                                Point? rHit = ProbeAtPointer(p, f, info, pixels, w, sideR, y);
                                if (rHit.HasValue) return rHit;
                            }
                        }
                    }
                }
                // Bottom edge, left to right (r=0 was already the top edge).
                if (r > 0)
                {
                    oy = center.Y + r;
                    if (oy >= top && oy <= bottom)
                    {
                        int x0 = Math.Max(center.X - r, left);
                        int x1 = Math.Min(center.X + r, right);
                        for (int ox = x0; ox <= x1; ox++)
                        {
                            Point? hit = ProbeAtPointer(p, f, info, pixels, w, ox, oy);
                            if (hit.HasValue) return hit;
                        }
                    }
                }
            }
            if (useOuterScan)
            {
                Point? outer = ProbeOuterNear(p, f, info, pixels, w, center,
                    left, right, top, bottom, Math.Max(startRing, InnerRing + 1));
                if (outer.HasValue) return outer;
            }
        }
        return null;
    }

    const int MaxOuterHits = 1024;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe bool PrefilterPasses(PatchInfo info, int* pixels, int w, int dx, int dy)
    {
        var pre = info.Prefilters;
        if (pre.Length == 0) return true;
        int miss = 0, allowed = info.AllowedStrongMiss;
        for (int i = 0; i < pre.Length; i++)
        {
            var s = pre[i];
            if (Diff(pixels[(s.Y + dy) * w + s.X + dx] & 0xffffff, s.Value) > MaxInkTolerance)
            {
                if (++miss > allowed) return false;
            }
        }
        return true;
    }

    // Beyond the inner rings, scan the remaining square in row order (cache
    // friendly on large jumps) and evaluate hits in the exact ring/dy/dx order.
    static unsafe Point? ProbeOuterNear(LabelPatch p, Frame f, PatchInfo info, int* pixels,
        int w, Point center, int left, int right, int top, int bottom, int fromRing)
    {
        const int Side = NearRange * 2 + 1;
        Span<int> keys = stackalloc int[MaxOuterHits];
        int count = 0;
        bool overflow = false;
        int ax = info.AnchorX, ay = info.AnchorY;
        for (int oy = top; oy <= bottom && !overflow; oy++)
        {
            int ldy = oy - center.Y;
            int ady = ldy < 0 ? -ldy : ldy;
            int rowBase = (ay + oy) * w + ax;
            if (ady < fromRing)
            {
                int leftEnd = Math.Min(right, center.X - fromRing);
                for (int ox = left; ox <= leftEnd; ox++)
                {
                    if (Diff(pixels[rowBase + ox] & 0xffffff, info.AnchorValue) > SoftTolerance) continue;
                    if (!PrefilterPasses(info, pixels, w, ox, oy)) continue;
                    int ldx = ox - center.X;
                    int ring = Math.Max(ady, ldx < 0 ? -ldx : ldx);
                    if (count == keys.Length) { overflow = true; break; }
                    keys[count++] = ((ring * Side + (ldy + NearRange)) * Side + (ldx + NearRange));
                }
                if (overflow) break;
                int rightStart = Math.Max(left, center.X + fromRing);
                for (int ox = rightStart; ox <= right; ox++)
                {
                    if (Diff(pixels[rowBase + ox] & 0xffffff, info.AnchorValue) > SoftTolerance) continue;
                    if (!PrefilterPasses(info, pixels, w, ox, oy)) continue;
                    int ldx = ox - center.X;
                    int ring = Math.Max(ady, ldx < 0 ? -ldx : ldx);
                    if (count == keys.Length) { overflow = true; break; }
                    keys[count++] = ((ring * Side + (ldy + NearRange)) * Side + (ldx + NearRange));
                }
            }
            else
            {
                for (int ox = left; ox <= right; ox++)
                {
                    if (Diff(pixels[rowBase + ox] & 0xffffff, info.AnchorValue) > SoftTolerance) continue;
                    if (!PrefilterPasses(info, pixels, w, ox, oy)) continue;
                    int ldx = ox - center.X;
                    int ring = Math.Max(ady, ldx < 0 ? -ldx : ldx);
                    if (count == keys.Length) { overflow = true; break; }
                    keys[count++] = ((ring * Side + (ldy + NearRange)) * Side + (ldx + NearRange));
                }
            }
        }
        if (overflow)
        {
            // Pathological anchor-coloured scene: verify during the scan and keep
            // the lexicographically smallest ring key.
            Point best = default;
            int bestKey = int.MaxValue;
            for (int oy = top; oy <= bottom; oy++)
            {
                int ldy = oy - center.Y;
                int ady = ldy < 0 ? -ldy : ldy;
                int rowBase = (ay + oy) * w + ax;
                for (int ox = left; ox <= right; ox++)
                {
                    int ldx = ox - center.X;
                    int ring = Math.Max(ady, Math.Abs(ldx));
                    if (ring < fromRing) continue;
                    int key = ((ring * Side + (ldy + NearRange)) * Side + (ldx + NearRange));
                    if (key >= bestKey) continue;
                    if (Diff(pixels[rowBase + ox] & 0xffffff, info.AnchorValue) > SoftTolerance) continue;
                    if (!PrefilterPasses(info, pixels, w, ox, oy)) continue;
                    if (!MatchesRelocated(info, f, ox, oy)) continue;
                    bestKey = key;
                    best = new Point(ox, oy);
                }
            }
            return bestKey == int.MaxValue ? null : best;
        }
        if (count == 0) return null;
        keys.Slice(0, count).Sort();
        for (int i = 0; i < count; i++)
        {
            int key = keys[i];
            int ldx = key % Side - NearRange;
            key /= Side;
            int ldy = key % Side - NearRange;
            int ox = center.X + ldx, oy = center.Y + ldy;
            if (MatchesRelocated(info, f, ox, oy)) return new Point(ox, oy);
        }
        return null;
    }

    // Pointer path for hot probes: the ring bounds already guarantee that the
    // translated patch box lies inside the frame, so every in-box sample is safe.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe Point? ProbeAtPointer(LabelPatch p, Frame f, PatchInfo info, int* pixels,
        int w, int dx, int dy)
    {
        int ax = info.AnchorX + dx, ay = info.AnchorY + dy;
        if (Diff(pixels[ay * w + ax] & 0xffffff, info.AnchorValue) > SoftTolerance) return null;
        var pre = info.Prefilters;
        if (pre.Length > 0)
        {
            int miss = 0, allowed = info.AllowedStrongMiss;
            for (int i = 0; i < pre.Length; i++)
            {
                var s = pre[i];
                if (Diff(pixels[(s.Y + dy) * w + s.X + dx] & 0xffffff, s.Value) > MaxInkTolerance)
                {
                    if (++miss > allowed) return null;
                }
            }
        }
        return MatchesRelocated(info, f, dx, dy) ? new Point(dx, dy) : null;
    }

    // At a new location the exact same glyphs are still sufficient proof.
    // The tolerant path can reject them when an edge sample crosses a
    // textured surface or the row's background has no dominant colour.
    static bool MatchesRelocated(PatchInfo info,Frame f,int dx,int dy)=>
        MatchesStrict(info,f,dx,dy)||MatchesTolerant(info,f,dx,dy);

    // A long gap after a stationary camera can skip the entire near box.
    // Probe the outer band only after the normal search failed. Require
    // strict glyph identity and reject repeated identical labels.
    internal static Point? AfterGap(LabelPatch p,Frame f,Point origin){
        var b=p.Box;
        if(b.Width<22||b.Height<8||b.Width>384||b.Height>64||p.Plane!=null)return null;
        var info=InfoFor(p);
        if(!info.HasAnchor||info.StrongTotal<6)return null;
        int left=Math.Max(-b.Left,origin.X-120),right=Math.Min(f.W-b.Right,origin.X+120);
        int top=Math.Max(-b.Top,origin.Y-86),bottom=Math.Min(f.H-b.Bottom,origin.Y+86);
        Point? found=null;
        for(int dy=top;dy<=bottom;dy++){
            int y=info.AnchorY+dy;
            if((uint)y>=(uint)f.H)continue;
            int index=y*f.W+info.AnchorX;
            for(int dx=left;dx<=right;dx++){
                if((uint)(info.AnchorX+dx)>=(uint)f.W)continue;
                if(Diff(f.Pixels[index+dx]&0xffffff,info.AnchorValue)>StrictTolerance)continue;
                if(!MatchesStrict(info,f,dx,dy))continue;
                if(found.HasValue)return null;
                found=new Point(dx,dy);
            }
        }
        return found;
    }

    // Anchor-prefiltered direct check used by the scaled velocity hypotheses.
    static bool QuickAnchor(PatchInfo info, Frame f, int dx, int dy)
    {
        if (!info.HasAnchor) return false;
        int w = f.W, h = f.H;
        int[] pixels = f.Pixels;
        int ax = info.AnchorX + dx, ay = info.AnchorY + dy;
        if ((uint)ax >= (uint)w || (uint)ay >= (uint)h) return false;
        if (Diff(pixels[ay * w + ax] & 0xffffff, info.AnchorValue) > SoftTolerance) return false;
        var pre = info.Prefilters;
        if (pre.Length > 0)
        {
            int miss = 0, allowed = info.AllowedStrongMiss;
            for (int i = 0; i < pre.Length; i++)
            {
                var s = pre[i];
                int x = s.X + dx, y = s.Y + dy;
                if ((uint)x >= (uint)w || (uint)y >= (uint)h)
                {
                    if (++miss > allowed) return false;
                    continue;
                }
                if (Diff(pixels[y * w + x] & 0xffffff, s.Value) > MaxInkTolerance)
                {
                    if (++miss > allowed) return false;
                }
            }
        }
        return true;
    }

    // Strict matching proves identity for static frames. The mode histogram and
    // ink-contrast checks are only consumed by tolerant matching, so strict
    // identity is a direct pixel comparison that fails on the first mismatch.
    static bool MatchesStrict(PatchInfo info, Frame f, int dx, int dy)
    {
        if (!Fits(info.Box, f, dx, dy)) return false;
        var outside = info.Outside;
        bool clippedContext = false;
        int w = f.W, h = f.H;
        int[] pixels = f.Pixels;
        for (int i = 0; i < outside.Length; i++)
        {
            var s = outside[i];
            int sx = s.X + dx, sy = s.Y + dy;
            if ((uint)sx >= (uint)w || (uint)sy >= (uint)h)
            {
                // A background probe can leave the viewport before the first
                // glyph does. Only the exact path may omit that context, with
                // enough original ink and the entire glyph rectangle in view.
                if (info.StrongTotal < 8) return false;
                clippedContext = true;
                continue;
            }
            if (Diff(pixels[sy * w + sx] & 0xffffff, s.Value) > StrictTolerance) return false;
        }
        var inside = info.Inside;
        if (inside.Length == 0) return false;
        for (int i = 0; i < inside.Length; i++)
        {
            var s = inside[i];
            int sx = s.X + dx, sy = s.Y + dy;
            if (Diff(pixels[sy * w + sx] & 0xffffff, s.Value) > StrictTolerance) return false;
        }
        var mask = info.MaskChecks;
        for (int i = 0; i < mask.Length; i++)
        {
            var s = mask[i];
            int x = s.X + dx, y = s.Y + dy;
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return false;
            if (Diff(pixels[y * w + x] & 0xffffff, s.Background) < 6) return false;
        }
        if (clippedContext)
        {
            // Without a visible exterior probe a bright blank sheet can look
            // exactly like an all-white stroke sample. Insist on background
            // evidence between letters inside the still-visible rectangle.
            var b=info.Box;
            int stepX=Math.Max(1,b.Width/13),stepY=Math.Max(1,b.Height/7),gaps=0;
            for(int y=b.Top+dy+1;y<b.Bottom+dy-1;y+=stepY)
                for(int x=b.Left+dx+1;x<b.Right+dx-1;x+=stepX)
                    if(Diff(pixels[y*w+x]&0xffffff,info.BaseBackground)<=28&&++gaps>=5)return true;
            return false;
        }
        return true;
    }

    // Tolerant matching keeps the same glyph shape through hover tints and
    // slight antialiasing changes, while still rejecting a flat or different
    // label (ink samples dominate and must contrast with the live surface).
    static bool MatchesTolerant(PatchInfo info, Frame f, int dx, int dy)
    {
        var box = info.Box;
        if (!Fits(box, f, dx, dy)) return false;
        var inside = info.Inside;
        if (inside.Length == 0) return false;
        int w = f.W, h = f.H;
        int[] pixels = f.Pixels;
        int left = box.Left + dx, top = box.Top + dy, right = box.Right + dx, bottom = box.Bottom + dy;

        // A common colour may occur thousands of times on the game
        // surface. Reject impossible candidates before estimating a
        // background for every one. All cutoffs are the original integer
        // percentages, expressed as a budget of mismatching samples.
        int bgTotal = 0, bgOk = 0;
        var outside = info.Outside;
        for (int i = 0; i < outside.Length; i++)
        {
            var s = outside[i];
            int sx = s.X + dx, sy = s.Y + dy;
            if ((uint)sx >= (uint)w || (uint)sy >= (uint)h) return false;
            bgTotal++;
            int actual = pixels[sy * w + sx] & 0xffffff;
            if (Diff(actual, s.Value) <= BackgroundTolerance) bgOk++;
        }
        // A hover tint changes the surrounding surface (and blends the glyph
        // fringe with it). Detect that case and allow a wider fringe tolerance.
        bool bgChanged = bgTotal > 0 && bgOk * 100 < bgTotal * 50;
        int inkTol = bgChanged ? MaxInkTolerance : SoftTolerance;

        int strong = info.StrongTotal;
        int strongBudget = strong * 18 / 100;
        int inkBudget = inside.Length * (strong >= 4 ? 45 : 12) / 100;
        for (int i = 0; i < inside.Length; i++)
        {
            var s = inside[i];
            int actual = pixels[(s.Y + dy) * w + s.X + dx] & 0xffffff;
            if (Diff(actual, s.Value) <= inkTol) continue;
            if (--inkBudget < 0 || (s.Strong && strong >= 4 && --strongBudget < 0)) return false;
        }

        // Confirm that the last strokes and intermediate mask pixels still carry
        // ink. The regular sample grid does not necessarily cover glyph tails.
        var mask = info.MaskChecks;
        int maskTotal = mask.Length, maskBudget = maskTotal / 4;
        for (int i = 0; i < maskTotal; i++)
        {
            var s = mask[i];
            int x = s.X + dx, y = s.Y + dy;
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return false;
            if (Diff(pixels[y * w + x] & 0xffffff, s.Background) < 6 && --maskBudget < 0) return false;
        }

        // Dominant colour inside the candidate box estimates the live surface
        // behind the label, robust to a stripe or another widget just outside
        // the box. Ink must still contrast with THIS surface: white text from a
        // dark panel cannot migrate onto a bright page merely because the two
        // colours are numerically nearby.
        int stepX = Math.Max(1, box.Width / 8), stepY = Math.Max(1, box.Height / 6);
        Span<int> points = stackalloc int[96];
        int pointTotal = 0;
        for (int y = top + 1; y < bottom - 1 && pointTotal < points.Length; y += stepY)
            for (int x = left + 1; x < right - 1 && pointTotal < points.Length; x += stepX)
                points[pointTotal++] = pixels[y * w + x] & 0xffffff;
        Span<int> candidates = stackalloc int[12];
        int candidateCount = 0;
        for (int i = 0; i < pointTotal && candidateCount < candidates.Length; i++)
        {
            bool seen = false;
            for (int j = 0; j < candidateCount; j++)
                if (Diff(points[i], candidates[j]) <= 24) { seen = true; break; }
            if (!seen) candidates[candidateCount++] = points[i];
        }
        int modeBg = 0, modeCount = 0;
        for (int c = 0; c < candidateCount && modeCount < pointTotal; c++)
        {
            int count = 0, rs = 0, gs = 0, bs = 0;
            for (int i = 0; i < pointTotal; i++)
                if (Diff(points[i], candidates[c]) <= 28)
                {
                    count++; rs += points[i] & 255; gs += (points[i] >> 8) & 255; bs += (points[i] >> 16) & 255;
                }
            if (count > modeCount)
            {
                modeCount = count;
                modeBg = (rs / count) | ((gs / count) << 8) | ((bs / count) << 16);
            }
        }
        // Textured/busy areas are only tracked by exact pixel identity; tolerant
        // re-acquisition needs a dominant local surface to verify ink contrast.
        bool modeCoherent = pointTotal > 0 && modeCount * 100 >= pointTotal * 45;
        if (!modeCoherent) return false;

        if (strong < 4) return true;
        int contrastBudget = strong * 18 / 100;
        foreach (var s in inside)
        {
            if (!s.Strong) continue;
            int actual = pixels[(s.Y + dy) * w + s.X + dx] & 0xffffff;
            int required = Math.Max(24, (int)(s.Contrast * 0.35));
            if (Diff(actual, modeBg) < required && --contrastBudget < 0) return false;
        }
        return true;
    }

    /// <summary>Call on the original patch only when the horizontal offset changes.</summary>
    public static LabelPatch ShiftX(LabelPatch p, int x)=>Shift(p,x,0);
    public static LabelPatch Shift(LabelPatch p,int x,int y)
    {
        if (x == 0 && y == 0) return p;
        var box = p.Box;
        box.Offset(x, y);
        var mask = ((int X, int Y, int Background)[])p.Mask.Clone();
        var samples = ((int X, int Y, int Value)[])p.Samples.Clone();
        for (int i = 0; i < mask.Length; i++){mask[i].X += x;mask[i].Y+=y;}
        for (int i = 0; i < samples.Length; i++){samples[i].X += x;samples[i].Y+=y;}
        var restoration = p.Restoration;
        if (restoration != null)
        {
            restoration = ((int X,int Y,int Background)[])restoration.Clone();
            for(int i=0;i<restoration.Length;i++){restoration[i].X+=x;restoration[i].Y+=y;}
        }
        // Plane corners are already relative to Box. The restoration samples
        // are in frame coordinates, just like the original motion mask.
        return p with { Box = box, Mask = mask, Samples = samples, Restoration = restoration };
    }
}
