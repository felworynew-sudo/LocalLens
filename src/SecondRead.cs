using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace LocalLens;

// Optional English refinement for a settled scan snapshot. This file is pure
// worker code: it never touches UI controls, never mutates the snapshot and
// never runs more than one OCR engine pass at a time.
internal static class SecondRead
{
    const int HighMaxWidth = 3100;
    const int HighMaxHeight = 1800;
    const int HighMinNormalHits = 3;       // retry only when almost nothing was read
    const long HighMaxSourcePixels = 12_000_000;

    // Only the background pass can enlarge a low-resolution UI. Keep the
    // working set below 1.8 million pixels and map back before mask extraction.
    internal static bool Tiny(Frame f,List<(string Text, Rectangle Box)> rows)=>
        f.W>=240&&f.H>=100&&f.W<=1024&&f.H<=760&&
        (rows.Count==0||rows.Count(r=>r.Box.Height<=12)*2>=rows.Count);
    static List<(string Text,Rectangle Box)> Magnified(Frame frame,WindowsText reader,Func<bool> cancel){
        var result=new List<(string Text,Rectangle Box)>();
        double scale=Math.Min(frame.W<=500?4:3,Math.Sqrt(1800000.0/((long)frame.W*frame.H)));
        if(scale<1.38||IsCancelled(cancel))return result;
        int w=(int)Math.Round(frame.W*scale),h=(int)Math.Round(frame.H*scale);
        using var larger=new Bitmap(w,h,PixelFormat.Format32bppRgb);
        frame.WithReadOnlyBitmap(bmp=>{
            using var g=Graphics.FromImage(larger);
            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            g.DrawImage(bmp,new Rectangle(0,0,w,h),0,0,frame.W,frame.H,GraphicsUnit.Pixel);
            return true;
        });
        if(IsCancelled(cancel))return result;
        var words=reader.ReadBilingual(larger);
        if(words==null||IsCancelled(cancel))return result;
        bool KnownLabel(string text){
            if(text.Length is <3 or >90||text.Contains('\\')||text.Contains('/')||
               text.Contains('$')||text.Contains('@')||text.Contains('_'))return false;
            var parts=text.Split(' ',StringSplitOptions.RemoveEmptyEntries)
                .Select(s=>s.Trim('.',',','(',')',':')).Where(s=>s.Length>2).ToArray();
            if(parts.Length==0)return false;
            if(frame.W>540||frame.H>440)return parts.Any(WindowsText.KnownUiWord);
            int known=parts.Count(WindowsText.KnownUiWord);
            // Do not turn a single familiar preposition in an otherwise
            // garbled caption into a confident full-sentence translation.
            return known>0&&known*3>=parts.Length*2&&
                (parts[^1].Length<6||WindowsText.KnownUiWord(parts[^1]));
        }
        // A 4-8px stem may be ambiguous even when enlarged. Only request the
        // narrow English pass if the bilingual scan found enough Latin ink.
        if(frame.W<=540&&frame.H<=440&&words.Count>0&&
           !IsStronglyCyrillic(words,cancel,out _)&&!IsCancelled(cancel)){
            var local=reader.Read(larger);
            if(local!=null&&!IsCancelled(cancel)){
                var clean=local.Where(x=>KnownLabel(x.Text)&&IsCredibleText(x.Text)&&
                    !words.Any(w=>IsGenuineCyrillic(w.Text)&&Touches(w.Box,x.Box))).ToList();
                if(clean.Count>=2)words=clean;
                else if(clean.Count==1&&!words.Any(w=>IsGenuineCyrillic(w.Text))&&
                    clean[0].Text.Split(' ').Count(WindowsText.KnownUiWord)>=2)words=clean;
            }
        }
        foreach(var (text,rc) in words){
            if(!KnownLabel(text)||!IsCredibleText(text))continue;
            if(BasicText(text,false)==null||text.Length<3||SourceLanguage.CountCyrillic(text)!=0||
               text.Contains('\\')||text.Contains("://")||text.Contains('@'))continue;
            var box=Rectangle.FromLTRB(rc.X*frame.W/w,rc.Y*frame.H/h,
                (rc.Right*frame.W+w-1)/w,(rc.Bottom*frame.H+h-1)/h);
            if(box.Height<4||box.Height>34||box.Width<9)continue;
            if(box.Height<9)box.Inflate(0,1);
            box.Intersect(new Rectangle(0,0,frame.W,frame.H));
            if(box.Height>=6)result.Add((text,box));
        }
        return result;
    }

    internal static List<(string Text, Rectangle Box)> Scan(
        Frame frame, WindowsText reader, List<(string Text, Rectangle Box)> first, Func<bool> cancelled)
    {
        var none = new List<(string Text, Rectangle Box)>();
        if (frame is null || reader is null || frame.W <= 0 || frame.H <= 0) return none;
        first ??= new List<(string Text, Rectangle Box)>();
        if (IsCancelled(cancelled)) return none;

        bool strongCyrillic = IsStronglyCyrillic(first, cancelled, out bool aborted);
        if (aborted || IsCancelled(cancelled)) return none;
        if (Tiny(frame,first)){
            try{
                var magnified=Magnified(frame,reader,cancelled);
                if(IsCancelled(cancelled))return none;
                // Require independent bilingual evidence. Exclude locations
                // occupied by clear, full-height Russian text.
                var safe=magnified.Where(x=>!first.Any(old=>old.Box.Height>=13&&
                    Touches(old.Box,x.Box)&&IsGenuineCyrillic(old.Text))).ToList();
                bool compact=frame.W<=540&&frame.H<=440;
                if(safe.Count>=2&&safe.Sum(x=>SourceLanguage.CountLatin(x.Text))>=(compact?8:12)&&
                   (strongCyrillic||safe.Count>=first.Count||frame.W<=540))return safe;
                if(!strongCyrillic&&compact&&safe.Count==1&&
                   safe[0].Text.Split(' ').Count(WindowsText.KnownUiWord)>=2&&
                   SourceLanguage.CountLatin(safe[0].Text)>=8)return safe;
            }catch{ /* keep standard pass available */ }
        }
        if (strongCyrillic) return none; // do not invent Latin labels on a Russian surface

        bool english = false;
        try { english = WindowsText.HasWindowsLanguage("en"); }
        catch { english = false; }
        if (!english || IsCancelled(cancelled)) return none;

        List<(string Text, Rectangle Box)>? raw = null;
        try
        {
            raw = frame.WithReadOnlyBitmap(bmp =>
            {
                if (IsCancelled(cancelled)) return null;
                try { return reader.Read(bmp); }
                catch { return null; }
            });
        }
        catch { raw = null; }
        if (raw is null || IsCancelled(cancelled)) return none;

        var basic = FilterLines(raw, frame, false, cancelled, out aborted);
        if (aborted || IsCancelled(cancelled)) return none;

        var result = new List<(string Text, Rectangle Box)>();
        foreach (var line in basic)
        {
            if (IsCancelled(cancelled)) return none;
            if (!Eligible(line, first)) continue;
            Merge(result, line);
        }

        // Thin bright labels on dark HUDs often yield almost nothing from the
        // normal pass. Retry once on an enhanced, bounded-size copy.
        if (basic.Count < HighMinNormalHits && HasDarkArea(frame, cancelled))
        {
            if (IsCancelled(cancelled)) return none;
            var high = ReadHigh(frame, reader, cancelled);
            if (IsCancelled(cancelled)) return none;
            foreach (var line in high)
            {
                if (IsCancelled(cancelled)) return none;
                if (!Eligible(line, first)) continue;
                Merge(result, line);
            }
        }

        if (IsCancelled(cancelled)) return none;
        result.Sort((a, b) =>
        {
            int c = a.Box.Top.CompareTo(b.Box.Top);
            return c != 0 ? c : a.Box.Left.CompareTo(b.Box.Left);
        });
        return result;
    }

    // True only when the second reading is materially more credible than the
    // first. Clean labels are never swapped for another clean spelling, and
    // protected digits/symbols/shortcuts are never dropped or changed.
    internal static bool Better(string oldText, string nextText)
    {
        string old = Canonical(oldText);
        string next = Canonical(nextText);
        if (next.Length == 0) return false;
        if (old.Length == 0) return IsCredibleText(next);
        if (string.Equals(old, next, StringComparison.Ordinal) ||
            string.Equals(old, next, StringComparison.OrdinalIgnoreCase)) return false;

        var mo = Measure(old);
        if (!mo.HasContent) return IsCredibleText(next);

        var mn = Measure(next);
        if (mn.Cyrillic > 0 || mn.Latin < 1 || mn.Bad != 0) return false;
        if (CountContentTokens(old) != CountContentTokens(next)) return false;
        if (mn.Letters + 1 < mo.Letters) return false;
        if (LosesProtected(old, next)) return false;

        if (mo.Bad > 0)
        {
            string lowerNext = next.ToLowerInvariant();
            string mapped = NormalizeOld(old, true);
            string literal = NormalizeOld(old, false);
            if (lowerNext.Length < mapped.Length && mapped.StartsWith(lowerNext, StringComparison.Ordinal))
                return false;
            if (lowerNext.Length < literal.Length && literal.StartsWith(lowerNext, StringComparison.Ordinal))
                return false;
            int normalizedLen = Math.Min(mapped.Length, literal.Length);
            int limit = normalizedLen <= 2 ? 0 : normalizedLen <= 4 ? 1 : Math.Max(1, normalizedLen / 5);
            return Math.Min(Distance(mapped, lowerNext), Distance(literal, lowerNext)) <= limit;
        }

        return CompletionBetter(old, next);
    }

    // Cheap dark-menu family survey adapted from the working bench experiment.
    // All samples stay inside the frame; unsafe geometry returns p untouched.
    internal static LabelPatch SurveyMenu(Frame f, LabelPatch p, List<LabelPatch> labels)
    {
        if (f is null || p is null || labels is null) return p!;
        var b = p.Box;
        if (b.Height < 12 || b.Height > 50 || b.Width > 12 * b.Height || p.Plane != null) return p;
        if (b.Left < 8 || b.Top < 8 || b.Bottom + 8 >= f.H || b.Right + 8 >= f.W) return p;

        int center = b.Left + b.Width / 2;
        int family = 0;
        foreach (var t in labels)
        {
            if (t is null) continue;
            var tb = t.Box;
            if (Math.Abs(tb.Left + tb.Width / 2 - center) > Math.Max(4, b.Height / 3)) continue;
            if (tb.Height * 10 < b.Height * 6 || tb.Height * 10 > b.Height * 17) continue;
            if (Math.Abs(b.Y - tb.Y) >= b.Height * 15) continue;
            if (++family >= 4) break;
        }
        if (family < 4) return Typography.SurveyButton(f,p);

        int high = b.Top - 4, low = b.Bottom + 4;
        static int Bright(int c) => ((c >> 16) + ((c >> 8) & 255) * 2 + (c & 255)) >> 2;
        int Mean(int x, int y)
        {
            int r = 0, g = 0, b0 = 0;
            for (int dx = -1; dx <= 1; dx++)
            {
                int c = f.At(x + dx, y);
                r += c >> 16;
                g += (c >> 8) & 255;
                b0 += c & 255;
            }
            return ((r / 3) << 16) | ((g / 3) << 8) | (b0 / 3);
        }
        bool Clear(int x)
        {
            for (int y = high; y <= low; y++)
                if (Bright(f.At(x, y)) > 111 || Frame.Diff(f.At(x, y), f.At(x - 1, y)) > 33) return false;
            return true;
        }

        int radius = b.Width / 2 + 4;
        int maxR = Math.Min(Math.Min(center - 5, f.W - center - 5), b.Height * 6);
        while (radius < maxR && Clear(center - radius) && Clear(center + radius)) radius++;
        radius -= 6;
        if (radius * 2 < b.Width + 10) return p;

        var target = Rectangle.FromLTRB(center - radius, high, center + radius, low);
        foreach (var t in labels)
        {
            if (t is null || ReferenceEquals(t, p) || t.Box == b) continue;
            if (t.Box.IntersectsWith(target)) return p;
        }

        var mask = new List<(int X, int Y, int Background)>();
        for (int x = b.Left - 2; x < b.Right + 2; x++)
        {
            int top = Mean(x, high), bottom = Mean(x, low);
            if (Math.Max(Bright(top), Bright(bottom)) > 115 || Frame.Diff(top, bottom) > 65) return p;
            for (int y = high + 1; y < low; y++)
            {
                int Mix(int shift) =>
                    (((top >> shift) & 255) * (low - y) + ((bottom >> shift) & 255) * (y - high)) / (low - high);
                int bg = (Mix(16) << 16) | (Mix(8) << 8) | Mix(0);
                if (Frame.Diff(bg, f.At(x, y)) > 3) mask.Add((x, y, bg));
            }
        }
        if (mask.Count <= b.Width) return p;

        return Typography.MenuStyle(f,p,labels) with
        {
            Mask = mask.ToArray(),
            Layout = new LabelLayout(b.Left - target.Left, target.Right - b.Right, 0) { Above = 4, Below = 4 }
        };
    }

    // ---- Internal OCR passes ------------------------------------------------

    static List<(string Text, Rectangle Box)> FilterLines(
        IEnumerable<(string Text, Rectangle Box)> raw, Frame frame, bool strict,
        Func<bool> cancelled, out bool aborted)
    {
        aborted = false;
        var list = new List<(string Text, Rectangle Box)>();
        int maxHeight = Math.Max(64, frame.H / 3);
        int index = 0;
        foreach (var item in raw)
        {
            if ((index++ & 31) == 0 && IsCancelled(cancelled)) { aborted = true; return list; }
            string? text = BasicText(item.Text, strict);
            if (text is null) continue;
            var box = Rectangle.Intersect(item.Box, new Rectangle(0, 0, frame.W, frame.H));
            if (box.Width < 6 || box.Height < 6 || box.Height > maxHeight) continue;
            if (box.Width > frame.W || box.Height > frame.H) continue;
            list.Add((text, box));
        }
        return list;
    }

    static List<(string Text, Rectangle Box)> ReadHigh(Frame f, WindowsText reader, Func<bool> cancelled)
    {
        var empty = new List<(string Text, Rectangle Box)>();
        int w = f.W, h = f.H;
        if (!CanRunHigh(w, h) || IsCancelled(cancelled)) return empty;

        Bitmap? mask = null;
        Bitmap? enlarged = null;
        try
        {
            mask = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            bool aborted = false;
            var bits = mask.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                unsafe
                {
                    for (int y = 0; y < h; y++)
                    {
                        if ((y & 31) == 0 && IsCancelled(cancelled)) { aborted = true; break; }
                        int* row = (int*)((byte*)bits.Scan0 + (long)y * bits.Stride);
                        for (int x = 0; x < w; x++)
                        {
                            int c = f.At(x, y);
                            int r = c >> 16, g = (c >> 8) & 255, b = c & 255;
                            int m = Math.Min(r, Math.Min(g, b));
                            int lum = (2 * r + 3 * g + b + 2 * m) / 8;
                            int v = 255 - Math.Clamp((lum - 92) * 2, 0, 255);
                            row[x] = unchecked((int)0xff000000) | (v * 65793);
                        }
                    }
                }
            }
            finally { mask.UnlockBits(bits); }
            if (aborted || IsCancelled(cancelled)) return empty;

            double scale = Math.Min(1.6, Math.Min(HighMaxWidth / (double)w, HighMaxHeight / (double)h));
            if (!double.IsFinite(scale) || scale <= 0) return empty;
            int tw = Math.Clamp((int)Math.Round(w * scale), 1, HighMaxWidth);
            int th = Math.Clamp((int)Math.Round(h * scale), 1, HighMaxHeight);
            enlarged = new Bitmap(tw, th, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(enlarged))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(mask, new Rectangle(0, 0, tw, th), 0, 0, w, h, GraphicsUnit.Pixel);
            }
            if (IsCancelled(cancelled)) return empty;

            List<(string Text, Rectangle Box)>? read;
            try { read = reader.Read(enlarged); }
            catch { return empty; }
            if (read is null || IsCancelled(cancelled)) return empty;

            var items = new List<(string Text, Rectangle Box)>();
            double sx = w / (double)tw, sy = h / (double)th;
            int maxHeight = Math.Max(48, h / 10);
            int index = 0;
            foreach (var (rawText, rc) in read)
            {
                if ((index++ & 7) == 0 && IsCancelled(cancelled)) return empty;
                string? text = BasicText(rawText, true);
                if (text is null) continue;
                var box = Rectangle.FromLTRB(
                    (int)Math.Floor(rc.Left * sx), (int)Math.Floor(rc.Top * sy),
                    (int)Math.Ceiling(rc.Right * sx), (int)Math.Ceiling(rc.Bottom * sy));
                box = Rectangle.Intersect(box, new Rectangle(0, 0, w, h));
                if (box.Width < 8 || box.Height < 7 || box.Height > maxHeight) continue;

                int n = 0, dark = 0;
                var sample = Rectangle.FromLTRB(
                    Math.Max(0, box.Left - 2), Math.Max(0, box.Top - 2),
                    Math.Min(w, box.Right + 2), Math.Min(h, box.Bottom + 2));
                for (int y = sample.Top; y < sample.Bottom; y += 2)
                {
                    if (((y - sample.Top) & 31) == 0 && IsCancelled(cancelled)) return empty;
                    for (int x = sample.Left; x < sample.Right; x += 2)
                    {
                        int c = f.At(x, y);
                        n++;
                        if (((c >> 16) + ((c >> 8) & 255) + (c & 255)) < 3 * 96) dark++;
                    }
                }
                if (n == 0 || dark * 100 < 62 * n) continue;
                items.Add((text, box));
            }
            return items;
        }
        catch { return empty; }
        finally
        {
            enlarged?.Dispose();
            mask?.Dispose();
        }
    }

    static bool HasDarkArea(Frame f, Func<bool> cancelled)
    {
        int step = Math.Max(1, Math.Min(f.W, f.H) / 48);
        int n = 0, dark = 0, row = 0;
        for (int y = 0; y < f.H; y += step, row++)
        {
            if ((row & 15) == 0 && IsCancelled(cancelled)) return false;
            for (int x = 0; x < f.W; x += step)
            {
                int c = f.At(x, y);
                n++;
                if (((c >> 16) + ((c >> 8) & 255) + (c & 255)) < 3 * 96) dark++;
            }
        }
        return n > 0 && dark * 100 >= n * 25;
    }

    static bool CanRunHigh(int w, int h)
    {
        if (w < 32 || h < 16) return false;
        if (w > h * 3) return false; // avoid ultra-wide frames
        if (w > 6144 || h > 3072) return false;
        return (long)w * h <= HighMaxSourcePixels;
    }

    // ---- Candidate eligibility / merging ------------------------------------

    static bool Eligible((string Text, Rectangle Box) cand, List<(string Text, Rectangle Box)> first)
    {
        bool hasText = false, improved = false, unmatched = false;
        foreach (var old in first)
        {
            // Never paint over a genuine Cyrillic label, even on a mixed screen.
            if (!Touches(old.Box,cand.Box)) continue;
            if (IsGenuineCyrillic(old.Text)) return false;
            if (!SameLineOverlap(old.Box, cand.Box)) continue;
            if (!HasContent(old.Text)) continue;
            hasText = true;
            // Identical labels still contribute evidence about column width.
            if (string.Equals(old.Text,cand.Text,StringComparison.OrdinalIgnoreCase) || Better(old.Text, cand.Text)) improved = true;
            else unmatched = true;
        }
        if (!hasText) return true; // new English label or replacement for noise
        return improved && !unmatched;
    }

    static void Merge(List<(string Text, Rectangle Box)> result, (string Text, Rectangle Box) cand)
    {
        for (int i = result.Count - 1; i >= 0; i--)
        {
            var existing = result[i];
            if (!SameLineOverlap(existing.Box, cand.Box)) continue;
            if (string.Equals(existing.Text, cand.Text, StringComparison.OrdinalIgnoreCase)) return;
            if (Better(existing.Text, cand.Text)) { result[i] = cand; return; }
            if (Better(cand.Text, existing.Text)) return;
            return; // overlapping unrelated readings: keep the first
        }
        result.Add(cand);
    }

    static bool IsStronglyCyrillic(
        List<(string Text, Rectangle Box)> first, Func<bool> cancelled, out bool aborted)
    {
        aborted = false;
        int cyr = 0, lat = 0, index = 0;
        foreach (var (text, _) in first)
        {
            if ((index++ & 15) == 0 && IsCancelled(cancelled)) { aborted = true; return false; }
            if (string.IsNullOrWhiteSpace(text)) continue;
            lat += SourceLanguage.CountLatin(text);
            var m = Measure(text);
            if (m.Cyrillic >= 2 && m.MixedCyrillic == 0 && m.LookalikeCyrillic == 0) cyr += m.Cyrillic;
        }
        // Small clusters of 2-3 glyphs often come from game artwork.
        // Each genuine Cyrillic label still has its own exclusion rectangle.
        if (cyr < 14 && first.Count <= 4 && !first.Any(x => x.Text?.Count(char.IsLetter) >= 4)) return false;
        return cyr >= 6 && cyr * 100 >= (cyr + lat) * 30;
    }

    static bool IsGenuineCyrillic(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Measure(text);
        return m.Cyrillic >= 2 && m.MixedCyrillic == 0 && m.LookalikeCyrillic == 0;
    }

    static bool HasContent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Measure(text);
        return m.HasContent;
    }

    static bool Touches(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        return i.Width >= 2 && i.Height >= 2;
    }

    static bool SameLineOverlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        if (i.Width <= 0 || i.Height <= 0) return false;
        int minH = Math.Min(a.Height, b.Height), maxH = Math.Max(a.Height, b.Height);
        int minW = Math.Min(a.Width, b.Width);
        if (minH <= 0 || maxH <= 0 || minW <= 0) return false;
        return i.Height * 100 >= minH * 50 && i.Height * 100 >= maxH * 35 &&
               i.Width * 100 >= minW * 35;
    }

    // ---- Text credibility ---------------------------------------------------

    readonly record struct TextMetrics(
        int Latin, int Cyrillic, int Letters, int Digits, int InternalDigits, int Junk,
        int MixedCyrillic, int LookalikeCyrillic, int BadCase)
    {
        public int Bad => InternalDigits + Junk + MixedCyrillic + LookalikeCyrillic + BadCase;
        public bool HasContent => Letters > 0 || Digits > 0;
    }

    static string Canonical(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool gap = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (sb.Length > 0) gap = true;
                continue;
            }
            if (gap) { sb.Append(' '); gap = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    static string? BasicText(string? raw, bool strict)
    {
        string text = Canonical(raw);
        if (text.Length < 2 || text.Length > 160) return null;
        if (!SourceLanguage.AcceptsText(text, "en")) return null;
        if (SourceLanguage.LooksGarbled(text)) return null;

        int latin = SourceLanguage.CountLatin(text);
        int nonSpace = 0;
        foreach (char c in text) if (!char.IsWhiteSpace(c)) nonSpace++;
        if (latin < 2 || nonSpace == 0) return null;
        int needed = strict ? 60 : 55;
        if (latin * 100 < nonSpace * needed) return null;
        if (strict && latin < 3 && text.Length > 4) return null;
        return text;
    }

    static TextMetrics Measure(string text)
    {
        int latin = 0, cyr = 0, letters = 0, digits = 0, internalDigits = 0, junk = 0;
        int mixedCyr = 0, lookalikeCyr = 0, badCase = 0;
        int i = 0, n = text.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            int start = i;
            while (i < n && !char.IsWhiteSpace(text[i])) i++;
            string token = text.Substring(start, i - start);

            int tl = 0, tc = 0, td = 0;
            bool hasL = false, hasC = false, hasD = false;
            foreach (char c in token)
            {
                if (IsAsciiLetter(c)) { tl++; hasL = true; }
                else if (IsCyrillic(c)) { tc++; hasC = true; }
                else if (IsAsciiDigit(c)) { td++; hasD = true; }
                if (IsJunkSymbol(c)) junk++;
            }
            latin += tl; cyr += tc; digits += td; letters += tl + tc;

            if (hasC && (hasL || hasD)) mixedCyr += tc;
            else if (hasC && !hasL && !hasD && tc >= 4 && AllCyrillicHomoglyphs(token, tc))
                lookalikeCyr += tc;

            for (int k = 0; k < token.Length;)
            {
                if (!IsAsciiDigit(token[k])) { k++; continue; }
                int ds = k;
                while (k < token.Length && IsAsciiDigit(token[k])) k++;
                int de = k;
                bool prevLetter = ds > 0 && char.IsLetter(token[ds - 1]);
                bool nextLetter = de < token.Length && char.IsLetter(token[de]);
                bool artifact = prevLetter && nextLetter;
                if (!artifact && ds == 0 && de - ds == 1 && token[ds] == '0' && nextLetter)
                {
                    char nc = token[de];
                    if (nc >= 'a' && nc <= 'z' && nc != 'x') artifact = true;
                }
                if (artifact) internalDigits++;
            }

            for (int k = 1; k + 1 < token.Length; k++)
                if (token[k] == 'I' && char.IsLower(token[k - 1]) && char.IsLower(token[k + 1])) badCase++;
        }
        return new(latin, cyr, letters, digits, internalDigits, junk, mixedCyr, lookalikeCyr, badCase);
    }

    static bool IsCredibleText(string text)
    {
        if (SourceLanguage.LooksGarbled(text)) return false;
        var m = Measure(text);
        if (m.Cyrillic > 0 || m.Latin < 2 || m.Bad != 0) return false;
        int nonSpace = 0;
        foreach (char c in text) if (!char.IsWhiteSpace(c)) nonSpace++;
        return nonSpace > 0 && m.Latin * 100 >= nonSpace * 55;
    }

    static bool CompletionBetter(string old, string next)
    {
        var ot = Tokens(old);
        var nt = Tokens(next);
        if (ot.Count == 0 || ot.Count != nt.Count) return false;
        bool changed = false;
        for (int i = 0; i < ot.Count; i++)
        {
            if (string.Equals(ot[i], nt[i], StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsCompletionToken(ot[i], nt[i])) return false;
            changed = true;
        }
        return changed;
    }

    static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        int i = 0, n = text.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(text[i])) i++;
            int start = i;
            while (i < n && !char.IsWhiteSpace(text[i])) i++;
            if (i > start) tokens.Add(text.Substring(start, i - start));
        }
        return tokens;
    }

    static bool IsCompletionToken(string oldToken, string nextToken)
    {
        if (!SplitCore(oldToken, out string oldCore, out string oldRest)) return false;
        if (!SplitCore(nextToken, out string nextCore, out string nextRest)) return false;
        if (!string.Equals(oldRest, nextRest, StringComparison.Ordinal)) return false;
        if (oldCore.Length < 3 || nextCore.Length <= oldCore.Length ||
            nextCore.Length - oldCore.Length > 3) return false;
        char first = char.ToLowerInvariant(oldCore[0]);
        char last = char.ToLowerInvariant(oldCore[^1]);
        if (first != char.ToLowerInvariant(nextCore[0]) || last != char.ToLowerInvariant(nextCore[^1]))
            return false;
        if (Distance(oldCore.ToLowerInvariant(), nextCore.ToLowerInvariant()) > 2) return false;
        return WordSuspectCount(oldCore) > 0 && WordSuspectCount(nextCore) == 0;
    }

    static bool SplitCore(string token, out string core, out string rest)
    {
        var letters = new StringBuilder(token.Length);
        var other = new StringBuilder();
        foreach (char c in token)
        {
            if (IsAsciiLetter(c)) letters.Append(c);
            else if (char.IsLetter(c)) { core = ""; rest = ""; return false; }
            else other.Append(c);
        }
        core = letters.ToString();
        rest = other.ToString();
        return core.Length > 0;
    }

    static int WordSuspectCount(string core)
    {
        string w = core.ToLowerInvariant();
        int len = w.Length, n = 0;
        for (int i = 0; i + 1 < len; i++)
            if (IsRareBigram(w[i], w[i + 1])) n++;
        int start = 0;
        while (start < len && IsConsonant(w[start])) start++;
        if (start >= 3) n++;
        int run = 0, maxRun = 0;
        for (int i = 0; i < len; i++)
        {
            if (IsConsonant(w[i])) { run++; if (run > maxRun) maxRun = run; }
            else run = 0;
        }
        if (maxRun >= 4) n++;
        int vowels = 0;
        for (int i = 0; i < len; i++) if ("aeiouy".IndexOf(w[i]) >= 0) vowels++;
        if (len >= 4 && vowels * 100 < len * 24) n++;
        for (int i = 2; i < len; i++)
            if (w[i] == w[i - 1] && w[i] == w[i - 2]) n++;
        return n;
    }

    static bool IsConsonant(char c) =>
        c >= 'a' && c <= 'z' && "aeiouy".IndexOf(c) < 0;

    static bool IsRareBigram(char a, char b) =>
        a == 'f' && "nmpvwxzbcdgjkq".IndexOf(b) >= 0;

    // Protected content: real digits and meaningful punctuation must survive.
    static bool LosesProtected(string old, string next)
    {
        var oldDigits = new List<string>();
        var nextDigits = new List<string>();
        CollectDigits(old, true, oldDigits);
        CollectDigits(next, false, nextDigits);
        if (oldDigits.Count != nextDigits.Count) return true;
        for (int i = 0; i < oldDigits.Count; i++)
            if (!string.Equals(oldDigits[i], nextDigits[i], StringComparison.Ordinal)) return true;

        string oldSymbols = MeaningfulSymbols(old);
        string nextSymbols = MeaningfulSymbols(next);
        return !string.Equals(oldSymbols, nextSymbols, StringComparison.Ordinal);
    }

    // Digit runs are examined per whitespace token, matching Measure, so a
    // leading zero artifact is recognized after a space as well as at index 0.
    static void CollectDigits(string text, bool skipArtifacts, List<string> runs)
    {
        int i = 0, n = text.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            int start = i;
            while (i < n && !char.IsWhiteSpace(text[i])) i++;
            int end = i;
            for (int k = start; k < end;)
            {
                if (!IsAsciiDigit(text[k])) { k++; continue; }
                int ds = k;
                while (k < end && IsAsciiDigit(text[k])) k++;
                int de = k;
                bool artifact = false;
                if (skipArtifacts)
                {
                    bool prevLetter = ds > start && char.IsLetter(text[ds - 1]);
                    bool nextLetter = de < end && char.IsLetter(text[de]);
                    artifact = prevLetter && nextLetter;
                    if (!artifact && ds == start && de - ds == 1 && text[ds] == '0' && nextLetter)
                    {
                        char nc = text[de];
                        if (nc >= 'a' && nc <= 'z' && nc != 'x') artifact = true;
                    }
                }
                if (!artifact) runs.Add(text.Substring(ds, de - ds));
            }
        }
    }

    static string MeaningfulSymbols(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text)
            if (IsMeaningfulSymbol(c)) sb.Append(c);
        return sb.ToString();
    }

    static int CountContentTokens(string text)
    {
        int count = 0; bool inToken = false, hasContent = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (inToken && hasContent) count++;
                inToken = false; hasContent = false;
            }
            else
            {
                inToken = true;
                if (char.IsLetterOrDigit(c)) hasContent = true;
            }
        }
        if (inToken && hasContent) count++;
        return count;
    }

    static string NormalizeOld(string text, bool mapDigits)
    {
        var sb = new StringBuilder(text.Length + 4);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsJunkSymbol(c)) continue;
            if (c == 'I' && i > 0 && i + 1 < text.Length &&
                char.IsLower(text[i - 1]) && char.IsLower(text[i + 1]))
            {
                sb.Append('l');
                continue;
            }
            if (IsAsciiLetter(c)) { sb.Append(char.ToLowerInvariant(c)); continue; }
            if (IsCyrillic(c) && TryHomoglyph(c, out char g))
            {
                sb.Append(char.ToLowerInvariant(g));
                continue;
            }
            if (mapDigits)
            {
                switch (c)
                {
                    case '0': sb.Append('o'); continue;
                    case '1': sb.Append('l'); continue;
                    case '3': sb.Append('e'); continue;
                    case '4': sb.Append('a'); continue;
                    case '5': sb.Append('s'); continue;
                    case '6': sb.Append("fi"); continue;
                    case '7': sb.Append('t'); continue;
                    case '8': sb.Append('b'); continue;
                    case '9': sb.Append('g'); continue;
                }
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    static bool AllCyrillicHomoglyphs(string token, int cyrCount)
    {
        int mapped = 0;
        foreach (char c in token)
        {
            if (char.IsLetter(c))
            {
                if (!IsCyrillic(c) || !TryHomoglyph(c, out _)) return false;
                mapped++;
            }
            else if (IsAsciiDigit(c) || IsJunkSymbol(c)) return false;
        }
        return mapped == cyrCount && mapped >= 4;
    }

    static bool TryHomoglyph(char c, out char latin)
    {
        switch (c)
        {
            case 'А': latin = 'A'; return true;
            case 'В': latin = 'B'; return true;
            case 'Е': latin = 'E'; return true;
            case 'К': latin = 'K'; return true;
            case 'М': latin = 'M'; return true;
            case 'Н': latin = 'H'; return true;
            case 'О': latin = 'O'; return true;
            case 'Р': latin = 'P'; return true;
            case 'С': latin = 'C'; return true;
            case 'Т': latin = 'T'; return true;
            case 'У': latin = 'Y'; return true;
            case 'Х': latin = 'X'; return true;
            case 'І': latin = 'I'; return true;
            case 'Ј': latin = 'J'; return true;
            case 'Ѕ': latin = 'S'; return true;
            case 'а': latin = 'a'; return true;
            case 'е': latin = 'e'; return true;
            case 'о': latin = 'o'; return true;
            case 'р': latin = 'p'; return true;
            case 'с': latin = 'c'; return true;
            case 'у': latin = 'y'; return true;
            case 'х': latin = 'x'; return true;
            case 'п': latin = 'n'; return true;
            case 'т': latin = 'm'; return true;
            case 'і': latin = 'i'; return true;
            case 'ј': latin = 'j'; return true;
            case 'ѕ': latin = 's'; return true;
            default: latin = '\0'; return false;
        }
    }

    static int Distance(string a, string b)
    {
        if (a == b) return 0;
        int n = a.Length, m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;
        var prev = new int[m + 1];
        var cur = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            cur[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j <= m; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                int del = prev[j] + 1, ins = cur[j - 1] + 1, sub = prev[j - 1] + cost;
                cur[j] = Math.Min(Math.Min(del, ins), sub);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[m];
    }

    static bool IsCancelled(Func<bool>? cancelled)
    {
        if (cancelled is null) return false;
        try { return cancelled(); }
        catch { return true; }
    }

    static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';
    static bool IsCyrillic(char c) => c is >= '\u0400' and <= '\u04FF';

    static bool IsJunkSymbol(char c) =>
        "•·|¦¬§¤¨^~`©®™■□▪▫◆◇○●★☆→←↑↓✓✔✗✘".IndexOf(c) >= 0;

    static bool IsMeaningfulSymbol(char c) =>
        !char.IsWhiteSpace(c) && !char.IsLetter(c) && !char.IsDigit(c) && !IsJunkSymbol(c);
}
