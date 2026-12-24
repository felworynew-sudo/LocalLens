using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LocalLens;

// Native GDI raster for verified flat controls. Source and translated labels are
// both measured from opaque RGB scratch renders; the layer is only touched after
// the translated glyphs are known to fit room.
internal static class NativeGlyphs
{
    const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
    const int MaxEm = 128, Search = 4, Pad = 4;
    const int MaxScratchW = 1024, MaxScratchH = 224, MaxScratchPixels = 262144;

    static readonly Lazy<FontFamily> Fallback = new(() =>
    {
        try { return new FontFamily("Segoe UI"); }
        catch (ArgumentException) { return FontFamily.GenericSansSerif; }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    struct InkBounds
    {
        public int L, T, R, B;
        public readonly int Left=>L;
        public readonly int Top=>T;
        public readonly int Right=>R;
        public readonly int Bottom=>B;
        public readonly bool Any => R > L && B > T;
        public readonly int Width => R - L;
        public readonly int Height => B - T;
        public static InkBounds Empty => new() { L = int.MaxValue, T = int.MaxValue, R = -1, B = -1 };
        public void Add(int x, int y)
        {
            if (x < L) L = x;
            if (x >= R) R = x + 1;
            if (y < T) T = y;
            if (y >= B) B = y + 1;
        }
    }

    internal static bool TryDraw(Bitmap layer, LabelPatch p, Rectangle room, int dy)
    {
        if (layer is null || p is null) return false;
        try { return Draw(layer, p, room, dy); }
        catch (Exception e) when (e is ArgumentException or ExternalException or InvalidOperationException) { return false; }
    }

    static bool Draw(Bitmap layer, LabelPatch p, Rectangle room, int dy)
    {
        var format = layer.PixelFormat;
        if (format != PixelFormat.Format32bppPArgb && format != PixelFormat.Format32bppArgb &&
            format != PixelFormat.Format32bppRgb) return false;
        if (p.Layout == default || p.Plane != null || p.Mask is null || p.Mask.Length == 0) return false;
        int anchor = p.Layout.Anchor;
        if (anchor < -1 || anchor > 1) return false;

        string source = p.SourceGlyphs ?? string.Empty, text = p.Text ?? string.Empty;
        if (source.Length == 0 || text.Length == 0 || source.Length > 160 || text.Length > 160 ||
            string.Equals(source, text, StringComparison.Ordinal) || BadText(source) || BadText(text)) return false;

        int lw = layer.Width, lh = layer.Height;
        var box = p.Box;
        if (lw <= 0 || lh <= 0 || box.Width <= 0 || box.Height <= 0 ||
            box.Width > MaxScratchW - 32 || box.Height > MaxScratchH - 32) return false;
        var reference = box;
        reference.Offset(0, dy);
        var layerRect = new Rectangle(0, 0, lw, lh);
        if (reference.Left < 0 || reference.Top < 0 || reference.Right > lw || reference.Bottom > lh) return false;
        if (room.Width <= 0 || room.Height <= 0) return false;

        int flatRgb = p.Mask[p.Mask.Length / 2].Background & 0xffffff;
        for (int i = 0; i < p.Mask.Length; i++)
        {
            var m = p.Mask[i];
            if (DiffRgb(m.Background, flatRgb) > 2) return false;
            int x = m.X, y = m.Y + dy;
            if (x < reference.Left || x >= reference.Right || y < reference.Top || y >= reference.Bottom) return false;
        }

        int fgRgb = ((p.Foreground.R << 16) | (p.Foreground.G << 8) | p.Foreground.B) & 0xffffff;
        if (DiffRgb(flatRgb, fgRgb) < 20) return false;
        Color bg = Color.FromArgb(255, (flatRgb >> 16) & 255, (flatRgb >> 8) & 255, flatRgb & 255);
        Color fg = Color.FromArgb(255, p.Foreground.R, p.Foreground.G, p.Foreground.B);

        FontFamily face = FontHints.Resolve(p.FontHint, Fallback.Value);
        FontStyle style = p.Bold ? FontStyle.Bold : FontStyle.Regular;
        if (!face.IsStyleAvailable(style)) return false;

        // Coarse GDI em estimate from the outline ink, then a small integer search.
        int coarse;
        using (var probe = new GraphicsPath())
        {
            probe.AddString(source, face, (int)style, 100f, PointF.Empty, StringFormat.GenericTypographic);
            var pb = probe.GetBounds();
            if (!(pb.Width > 0.01f && pb.Height > 0.01f) || float.IsInfinity(pb.Width) || float.IsInfinity(pb.Height))
                return false;
            coarse = (int)MathF.Round(100f * box.Height / pb.Height, MidpointRounding.AwayFromZero);
        }
        int lo = Math.Max(4, coarse - Search), hi = Math.Min(MaxEm, coarse + Search);
        if (lo > hi) return false;

        int bestEm = 0, bestScore = int.MaxValue, bestDH = int.MaxValue, bestDW = int.MaxValue, bestSourceTop = 0, bestSourceLeft = 0;
        for (int pass = 0; pass <= 2 * Search; pass++)
        {
            int em=coarse+((pass&1)==0?pass/2:-(pass+1)/2);
            if(em<lo||em>hi)continue;
            using var font = new Font(face, em, style, GraphicsUnit.Pixel);
            using var scratch = RenderScratch(source, font, bg, fg);
            if (scratch is null) continue;
            var m = Measure(scratch, flatRgb);
            if (!m.All.Any) continue;

            int localScore = int.MaxValue, localDH = int.MaxValue, localDW = int.MaxValue;
            Consider(m.All, box, ref localScore, ref localDH, ref localDW);
            Consider(m.Faint, box, ref localScore, ref localDH, ref localDW);
            Consider(m.Mid, box, ref localScore, ref localDH, ref localDW);
            Consider(m.Strong, box, ref localScore, ref localDH, ref localDW);
            if (localScore < bestScore ||
                (localScore == bestScore && (localDH < bestDH || (localDH == bestDH && localDW < bestDW))))
            {
                bestScore = localScore;
                bestDH = localDH;
                bestDW = localDW;
                bestEm = em;
                bestSourceTop = m.All.Top;
                bestSourceLeft = m.All.Left;
                if(bestScore==0)break;
            }
        }
        if (bestEm == 0 || bestScore == int.MaxValue || bestDH > 2 || bestDW > Math.Max(3, box.Width / 12))
            return false;

        // Same em as the source. If the translation cannot fit naturally, leave the
        // pixels untouched for the vector path's fitted outline.
        using var targetFont = new Font(face, bestEm, style, GraphicsUnit.Pixel);
        using var target = RenderScratch(text, targetFont, bg, fg);
        if (target is null) return false;
        var tb = Measure(target, flatRgb).All;
        if (!tb.Any || tb.Left <= 0 || tb.Top <= 0 || tb.Right >= target.Width || tb.Bottom >= target.Height)
            return false;

        int tw = tb.Width, th = tb.Height;
        // Both scratch draws share the same origin, so their top difference carries
        // the font baseline across cap/ascender/descender differences.
        int top = reference.Top + (tb.Top - bestSourceTop);
        int left = anchor switch
        {
            -1 => p.Layout.Left>0?Math.Max(room.Left,reference.Left+tb.Left-bestSourceLeft):reference.Left,
            1 => reference.Right - tw,
            _ => reference.Left + (int)MathF.Floor((reference.Width - tw) * 0.5f)
        };
        var dst = Rectangle.FromLTRB(left, top, left + tw, top + th);
        if (!room.Contains(dst) || !layerRect.Contains(dst)) return false;

        // All validation is complete. Erase only the source ink mask, then write
        // opaque scratch pixels (including the anti-aliased fringe) for target ink.
        var lb = layer.LockBits(new Rectangle(0, 0, lw, lh), ImageLockMode.ReadWrite, format);
        try
        {
            var sb = target.LockBits(new Rectangle(0, 0, target.Width, target.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                unsafe
                {
                    byte* lscan = (byte*)lb.Scan0;
                    int lstride = lb.Stride;
                    for (int i = 0; i < p.Mask.Length; i++)
                    {
                        var m = p.Mask[i];
                        int* row = (int*)(lscan + (long)(m.Y + dy) * lstride);
                        row[m.X] = unchecked((int)0xff000000) | (m.Background & 0xffffff);
                    }

                    byte* sscan = (byte*)sb.Scan0;
                    int sstride = sb.Stride;
                    int dx = left - tb.Left;
                    for (int sy = tb.Top; sy < tb.Bottom; sy++)
                    {
                        int* srow = (int*)(sscan + (long)sy * sstride);
                        int* lrow = (int*)(lscan + (long)(top + sy - tb.Top) * lstride);
                        for (int sx = tb.Left; sx < tb.Right; sx++)
                        {
                            int c = srow[sx] & 0xffffff;
                            if (DiffRgb(c, flatRgb) > 0)
                                lrow[sx + dx] = unchecked((int)0xff000000) | c;
                        }
                    }
                }
            }
            finally { target.UnlockBits(sb); }
        }
        finally { layer.UnlockBits(lb); }
        return true;
    }

    static bool BadText(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsControl(s[i])) return true;
        return false;
    }

    static int DiffRgb(int a, int b) => Frame.Diff(a & 0xffffff, b & 0xffffff);

    static void Consider(InkBounds b, Rectangle box, ref int score, ref int dh, ref int dw)
    {
        if (!b.Any) return;
        int h = Math.Abs(b.Height - box.Height), w = Math.Abs(b.Width - box.Width);
        int s = h * 24 + w;
        if (s < score || (s == score && (h < dh || (h == dh && w < dw)))) { score = s; dh = h; dw = w; }
    }

    // Always draw into an opaque RGB scratch: TextRenderer/GDI drops alpha on a
    // transparent bitmap, whereas here color diff against bg marks the real ink.
    static Bitmap? RenderScratch(string text, Font font, Color bg, Color fg)
    {
        Size measured = TextRenderer.MeasureText(text, font, new Size(MaxScratchW, MaxScratchH), Flags);
        int w = measured.Width + 2 * Pad + 4;
        int h = Math.Max(measured.Height, font.Height) + 2 * Pad + 4;
        if (measured.Width <= 0 || measured.Height <= 0 || w > MaxScratchW || h > MaxScratchH ||
            (long)w * h > MaxScratchPixels) return null;
        var scratch = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        try
        {
            using (var g = Graphics.FromImage(scratch))
            {
                g.Clear(bg);
                TextRenderer.DrawText(g, text, font, new Rectangle(Pad, Pad, w - 2 * Pad, h - 2 * Pad), fg, bg, Flags);
            }
            return scratch;
        }
        catch { scratch.Dispose(); throw; }
    }

    static unsafe (InkBounds All, InkBounds Faint, InkBounds Mid, InkBounds Strong) Measure(Bitmap scratch, int bgRgb)
    {
        var all = InkBounds.Empty;
        var faint = InkBounds.Empty;
        var mid = InkBounds.Empty;
        var strong = InkBounds.Empty;
        int w = scratch.Width, h = scratch.Height;
        var bits = scratch.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* scan = (byte*)bits.Scan0;
            int stride = bits.Stride;
            for (int y = 0; y < h; y++)
            {
                int* row = (int*)(scan + (long)y * stride);
                for (int x = 0; x < w; x++)
                {
                    int d = DiffRgb(row[x], bgRgb);
                    if (d <= 0) continue;
                    all.Add(x, y);
                    if (d >= 8)
                    {
                        faint.Add(x, y);
                        if (d >= 18)
                        {
                            mid.Add(x, y);
                            if (d >= 36) strong.Add(x, y);
                        }
                    }
                }
            }
        }
        finally { scratch.UnlockBits(bits); }
        return (all, faint, mid, strong);
    }

    // Standalone self-test: left-aligned 25px Segoe UI game caption in a 260x34
    // slot, plus a too-small slot that must fail without changing the layer.
    public static void Run(Action<bool, string> require)
    {
        ArgumentNullException.ThrowIfNull(require);
        Color bg = Color.FromArgb(24, 32, 44), fg = Color.FromArgb(236, 232, 220);
        int bgRgb = (bg.R << 16) | (bg.G << 8) | bg.B;
        var slot = new Rectangle(20, 10, 260, 34);
        LabelPatch? built = null;
        using (var sourceImage = new Bitmap(320, 70, PixelFormat.Format32bppRgb))
        {
            using (var g = Graphics.FromImage(sourceImage))
            {
                g.Clear(bg);
                using var font = new Font(Fallback.Value, 25f, FontStyle.Regular, GraphicsUnit.Pixel);
                TextRenderer.DrawText(g, "Resume", font,
                    new Rectangle(slot.Left + 8, slot.Top, slot.Width - 8, 60), fg, bg, Flags);
            }
            var frame = new Frame(sourceImage);
            var extracted = LabelPatch.Extract(frame,
                new Rectangle(slot.Left, slot.Top, slot.Width, slot.Height), "Resume", true);
            if (extracted is not null)
                built = extracted with
                {
                    Text = "Продолжить",
                    Layout = new LabelLayout(0, Math.Max(1, slot.Right - extracted.Box.Right), -1),
                    FontHint = "Segoe UI",
                    Bold = false
                };
        }
        require(built is not null && built.SourceGlyphs == "Resume" && built.Text == "Продолжить" &&
            built.Layout != default && built.Layout.Anchor == -1, "native glyph fixture ready");
        if (built is null) return;
        var p = built;

        using var layer = new Bitmap(320, 70, PixelFormat.Format32bppPArgb);
        bool ok = TryDraw(layer, p, slot, 0);
        require(ok, "native glyphs drawn into transparent overlay");
        if (!ok) return;

        int opaqueInk = 0, opaqueBg = 0, outside = 0, nonOpaque = 0;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        var bits = layer.LockBits(new Rectangle(0, 0, layer.Width, layer.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            unsafe
            {
                byte* scan = (byte*)bits.Scan0;
                int stride = bits.Stride;
                for (int y = 0; y < layer.Height; y++)
                {
                    int* row = (int*)(scan + (long)y * stride);
                    for (int x = 0; x < layer.Width; x++)
                    {
                        int argb = row[x];
                        int a = (argb >> 24) & 255;
                        if (a == 0) continue;
                        if (a != 255) nonOpaque++;
                        if (!slot.Contains(x, y)) outside++;
                        if ((argb & 0xffffff) == bgRgb) opaqueBg++;
                        else
                        {
                            opaqueInk++;
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
            }
        }
        finally { layer.UnlockBits(bits); }

        require(outside == 0 && nonOpaque == 0 && opaqueBg <= p.Mask.Length,
            "overlay changes stay opaque and inside slot");
        require(opaqueInk > 0 && minX == p.Box.Left && minY <= p.Box.Top + 2 && maxY >= p.Box.Bottom &&
            maxX - minX + 1 > p.Box.Width, "translation keeps source physical size and left alignment");

        using var tiny = new Bitmap(320, 70, PixelFormat.Format32bppPArgb);
        bool tinyOk = TryDraw(tiny, p, new Rectangle(slot.Left, slot.Top, 36, slot.Height), 0);
        bool untouched = true;
        var tb = tiny.LockBits(new Rectangle(0, 0, tiny.Width, tiny.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            unsafe
            {
                byte* scan = (byte*)tb.Scan0;
                int stride = tb.Stride;
                for (int y = 0; y < tiny.Height && untouched; y++)
                {
                    int* row = (int*)(scan + (long)y * stride);
                    for (int x = 0; x < tiny.Width; x++)
                        if (row[x] != 0) { untouched = false; break; }
                }
            }
        }
        finally { tiny.UnlockBits(tb); }
        require(!tinyOk && untouched, "tiny slot refuses without touching overlay");
    }
}
