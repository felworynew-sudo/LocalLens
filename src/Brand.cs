using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace LocalLens;

// VETOR brand system: plum background, acid lime accent, milk text, ghost plate
// as the app mark with the Chinese character 译 ("translate") inside.
internal static class Brand
{
    public static readonly Color Plum = Color.FromArgb(0x1D, 0x06, 0x2E);
    public static readonly Color Deep = Color.FromArgb(0x0D, 0x0A, 0x13);
    public static readonly Color Surface = Color.FromArgb(0x32, 0x18, 0x40);
    public static readonly Color SurfaceQuiet = Color.FromArgb(0x21, 0x16, 0x2D);
    public static readonly Color Violet = Color.FromArgb(0x27, 0x09, 0x45);
    public static readonly Color Acid = Color.FromArgb(0xDD, 0xEA, 0x30);
    public static readonly Color AcidSoft = Color.FromArgb(0xEA, 0xF4, 0x6A);
    public static readonly Color Milk = Color.FromArgb(0xF7, 0xEF, 0xFF);
    public static readonly Color Muted = Color.FromArgb(0xC1, 0xAA, 0xCD);
    public static readonly Color Line = Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
    public static readonly Color LineStrong = Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
    public static readonly Color Danger = Color.FromArgb(0xFF, 0x8A, 0x9B);
    public static readonly Color GhostGlyph = Color.FromArgb(0x1D, 0x06, 0x2E);
    public const string Hieroglyph = "\u8BD1"; // 译 — translate

    static readonly PrivateFontCollection Fonts = new();
    static readonly Lazy<FontFamily?> BrandFamily = new(() =>
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Vetor.ttf");
            if (!File.Exists(path)) return null;
            Fonts.AddFontFile(path);
            return Fonts.Families.Length > 0 ? Fonts.Families[0] : null;
        }
        catch { return null; }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool HasBrandFont => BrandFamily.Value != null;

    public static Font UiFont(float size, FontStyle style = FontStyle.Regular)
    {
        try
        {
            FontFamily? family = BrandFamily.Value;
            if (family != null)
            {
                // The candidate variable face may not expose every style; fall
                // back to synthetic styling rather than failing to draw.
                if (family.IsStyleAvailable(style))
                    return new Font(family, size, style, GraphicsUnit.Point);
                return new Font(family, size, FontStyle.Regular, GraphicsUnit.Point);
            }
        }
        catch { }
        return new Font("Segoe UI", size, style, GraphicsUnit.Point);
    }

    // Logical-pixel sized Vetor text (96-dpi logical px converted to points) used
    // by the manually laid-out settings surface. GDI/WinForms scales the point
    // font to the monitor DPI, while our layout grid applies the same factor to
    // spacing and capsule bounds.
    public static Font UiFontPx(float pixelSize, FontStyle style = FontStyle.Regular)
    {
        try
        {
            FontFamily? family = BrandFamily.Value;
            if (family != null)
            {
                float points = pixelSize * 0.75f;
                if (family.IsStyleAvailable(style))
                    return new Font(family, points, style, GraphicsUnit.Point);
                return new Font(family, points, FontStyle.Regular, GraphicsUnit.Point);
            }
        }
        catch { }
        return new Font("Segoe UI", pixelSize * 0.75f, style, GraphicsUnit.Point);
    }

    // Every capsule control shares one shape: fully round ends whose radius is
    // half the shortest side. Used for cards, rows, buttons, selects and badges.
    public static GraphicsPath CreateCapsulePath(RectangleF r)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return path;
        float radius = MathF.Min(r.Width, r.Height) / 2f;
        float d = radius * 2f;
        if (d >= r.Width - 0.01f || d >= r.Height - 0.01f)
        {
            path.AddArc(r.X, r.Y, Math.Min(d, r.Width), Math.Min(d, r.Height), 180, 90);
            path.AddArc(r.Right - Math.Min(d, r.Width), r.Y, Math.Min(d, r.Width), Math.Min(d, r.Height), 270, 90);
            path.AddArc(r.Right - Math.Min(d, r.Width), r.Bottom - Math.Min(d, r.Height), Math.Min(d, r.Width), Math.Min(d, r.Height), 0, 90);
            path.AddArc(r.X, r.Bottom - Math.Min(d, r.Height), Math.Min(d, r.Width), Math.Min(d, r.Height), 90, 90);
        }
        else
        {
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        }
        path.CloseFigure();
        return path;
    }

    // Hand-drawn interface arrow (never a Unicode arrow glyph). Points right
    // from the source language to the target language.
    public static void DrawArrow(Graphics g, RectangleF bounds, Color color, float thickness)
    {
        if (bounds.Width <= 2f || bounds.Height <= 1f) return;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float cy = bounds.Y + bounds.Height / 2f;
            float x0 = bounds.X + bounds.Width * 0.12f;
            float x1 = bounds.Right - bounds.Width * 0.12f;
            float head = MathF.Min(bounds.Height * 0.34f, bounds.Width * 0.24f);
            using var pen = new Pen(color, thickness)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLine(pen, x0, cy, x1, cy);
            g.DrawLines(pen, new[]
            {
                new PointF(x1 - head, cy - head * 0.82f),
                new PointF(x1, cy),
                new PointF(x1 - head, cy + head * 0.82f)
            });
        }
        finally { g.Restore(state); }
    }

    static PointF Pt(float x, float y, RectangleF r)
    {
        // Ghost mark native box: 0..70.5 x 0..64.2, uniformly fitted and centred.
        const float srcW = 70.5f, srcH = 64.2f;
        float scale = MathF.Min(r.Width / srcW, r.Height / srcH);
        float ox = r.X + (r.Width - srcW * scale) / 2f;
        float oy = r.Y + (r.Height - srcH * scale) / 2f;
        return new PointF(ox + x * scale, oy + y * scale);
    }

    // VETOR master-mark silhouette (ghost body with the soft scalloped foot).
    public static GraphicsPath CreateGhostPath(RectangleF r)
    {
        var path = new GraphicsPath(FillMode.Winding);
        PointF P(float x, float y) => Pt(x, y, r);
        path.StartFigure();
        path.AddBezier(P(36, 3.75f), P(55.35f, 3.75f), P(70.45f, 18.85f), P(70.45f, 38.05f));
        path.AddBezier(P(70.45f, 38.05f), P(70.45f, 44.65f), P(68.45f, 51.05f), P(64.85f, 56.15f));
        path.AddBezier(P(64.85f, 56.15f), P(63.85f, 57.57f), P(62.83f, 58.00f), P(61.74f, 57.31f));
        path.AddBezier(P(61.74f, 57.31f), P(59.69f, 56.01f), P(60.01f, 52.85f), P(57.47f, 52.79f));
        path.AddBezier(P(57.47f, 52.79f), P(53.77f, 52.70f), P(54.45f, 60.68f), P(50.12f, 61.03f));
        path.AddBezier(P(50.12f, 61.03f), P(45.45f, 61.41f), P(47.40f, 51.22f), P(42.39f, 50.48f));
        path.AddBezier(P(42.39f, 50.48f), P(36.88f, 49.67f), P(35.41f, 63.53f), P(28.19f, 63.86f));
        path.AddBezier(P(28.19f, 63.86f), P(21.82f, 64.15f), P(24.00f, 56.43f), P(19.96f, 56.05f));
        path.AddBezier(P(19.96f, 56.05f), P(16.54f, 55.73f), P(17.76f, 60.94f), P(13.00f, 60.95f));
        path.AddBezier(P(13.00f, 60.95f), P(8.03f, 60.96f), P(1.65f, 48.83f), P(1.65f, 38.05f));
        path.AddBezier(P(1.65f, 38.05f), P(1.65f, 18.85f), P(16.65f, 3.75f), P(36f, 3.75f));
        path.CloseFigure();
        return path;
    }

    static void DrawGlyph(Graphics g, RectangleF markRect, Color color)
    {
        // Put 译 in the widest safe part of the ghost body (above the soft foot).
        float scale = MathF.Min(markRect.Width / 70.5f, markRect.Height / 64.2f);
        float ox = markRect.X + (markRect.Width - 70.5f * scale) / 2f;
        float oy = markRect.Y + (markRect.Height - 64.2f * scale) / 2f;
        var glyphArea = new RectangleF(ox + 20f * scale, oy + 13.4f * scale, 31f * scale, 33f * scale);
        string[] candidates = { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "SimSun", "MS Gothic", "Yu Gothic", "Segoe UI" };
        foreach (string name in candidates)
        {
            try
            {
                using var family = new FontFamily(name);
                using var path = new GraphicsPath(FillMode.Winding);
                path.AddString(Hieroglyph, family, (int)FontStyle.Bold, 100f, PointF.Empty, StringFormat.GenericTypographic);
                RectangleF ink = path.GetBounds();
                if (ink.Width <= 1f || ink.Height <= 1f || float.IsInfinity(ink.Width) || float.IsInfinity(ink.Height)) continue;
                float fit = MathF.Min(glyphArea.Width / ink.Width, glyphArea.Height / ink.Height);
                float sx = fit, sy = fit;
                float dx = glyphArea.X + (glyphArea.Width - ink.Width * sx) / 2f - ink.X * sx;
                float dy = glyphArea.Y + (glyphArea.Height - ink.Height * sy) / 2f - ink.Y * sy;
                using var m = new Matrix(sx, 0, 0, sy, dx, dy);
                path.Transform(m);
                using var brush = new SolidBrush(color);
                g.FillPath(brush, path);
                return;
            }
            catch { }
        }
        // Extremely defensive fallback: big "A" for Latin side if CJK fonts missing.
        using var fallback = new Font("Segoe UI", glyphArea.Height * 0.7f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fb = new SolidBrush(color);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("A", fallback, fb, glyphArea, sf);
    }

    // App mark / logo plate: ghost silhouette + 译. Active uses the acid plate,
    // idle uses the milk plate; both keep the plum glyph.
    public static void DrawMark(Graphics g, RectangleF bounds, bool active)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;

            // Leave a tiny transparent margin so the silhouette never clips.
            RectangleF r = RectangleF.Inflate(bounds, -bounds.Width * 0.015f, -bounds.Height * 0.015f);
            using var ghost = CreateGhostPath(r);
            if (active)
            {
                using var fill = new LinearGradientBrush(r, Color.FromArgb(0xED, 0xF7, 0x6A), Color.FromArgb(0xD3, 0xE2, 0x28), 55f);
                g.FillPath(fill, ghost);
                using var rim = new Pen(Color.FromArgb(90, 255, 255, 255), Math.Max(1f, bounds.Width * 0.018f));
                g.DrawPath(rim, ghost);
            }
            else
            {
                using var fill = new SolidBrush(Milk);
                g.FillPath(fill, ghost);
                using var rim = new Pen(Color.FromArgb(170, 0xDD, 0xEA, 0x30), Math.Max(1f, bounds.Width * 0.02f));
                g.DrawPath(rim, ghost);
            }
            DrawGlyph(g, r, GhostGlyph);
        }
        finally { g.Restore(state); }
    }

    static Bitmap RenderMarkBitmap(int size, bool active)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        DrawMark(g, new RectangleF(0, 0, size, size), active);
        return bmp;
    }

    // Multi-resolution ICO (PNG-compressed entries) so tray/taskbar/window icons
    // stay crisp at 16-64 px. Falls back to a single 32 bpp bitmap icon.
    public static Icon CreateIcon(bool active)
    {
        int[] sizes = { 16, 20, 24, 32, 48, 64 };
        try
        {
            var pngs = new List<byte[]>();
            foreach (int size in sizes)
            {
                using Bitmap bmp = RenderMarkBitmap(size, active);
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                pngs.Add(ms.ToArray());
            }
            using var ico = new MemoryStream();
            using (var bw = new BinaryWriter(ico, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int s = sizes[i];
                    bw.Write((byte)(s >= 256 ? 0 : s));
                    bw.Write((byte)(s >= 256 ? 0 : s));
                    bw.Write((byte)0); bw.Write((byte)0);
                    bw.Write((ushort)1); bw.Write((ushort)32);
                    bw.Write((uint)pngs[i].Length);
                    bw.Write((uint)offset);
                    offset += pngs[i].Length;
                }
                foreach (byte[] png in pngs) bw.Write(png);
                bw.Flush();
            }
            ico.Position = 0;
            using var temp = new Icon(ico);
            return (Icon)temp.Clone();
        }
        catch
        {
            using Bitmap bmp = RenderMarkBitmap(64, active);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    public static Bitmap RenderMark(int size, bool active) => RenderMarkBitmap(size, active);
}
