using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text.Json;

namespace LocalLens;

// One translated text region on an image. Box is normalized to 0..1 relative to
// the image width/height (x,y = top-left, w,h = size).
internal sealed record ImageTranslationBlock(string Source, string Translation, RectangleF Box);

internal static class ImageTranslationParser
{
    public static List<ImageTranslationBlock> Parse(string? content, int imageWidth = 0, int imageHeight = 0)
    {
        var result = new List<ImageTranslationBlock>();
        if (string.IsNullOrWhiteSpace(content)) return result;
        string json = ExtractJson(content!);
        if (json.Length == 0) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement array = default;
            bool found = false;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
                found = true;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (string name in new[] { "blocks", "items", "regions", "text_blocks" })
                {
                    if (root.TryGetProperty(name, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
                    {
                        array = candidate;
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    foreach (var prop in root.EnumerateObject())
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            array = prop.Value;
                            found = true;
                            break;
                        }
                }
            }
            if (!found) return result;
            foreach (var el in array.EnumerateArray())
            {
                if (result.Count >= 160) break;
                if (el.ValueKind != JsonValueKind.Object) continue;
                string source = GetString(el, "text", "source", "original", "src");
                string translation = GetString(el, "translation", "translated", "target", "dst");
                if (string.IsNullOrWhiteSpace(source)) source = translation;
                if (string.IsNullOrWhiteSpace(translation)) translation = source;
                if (string.IsNullOrWhiteSpace(translation)) continue;
                if (!TryReadBox(el, imageWidth, imageHeight, out RectangleF box)) continue;
                result.Add(new ImageTranslationBlock(source.Trim(), translation.Trim(), box));
            }
        }
        catch (JsonException) { }
        return result;
    }

    static string GetString(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        return "";
    }

    static bool TryReadBox(JsonElement obj, int width, int height, out RectangleF box)
    {
        box = default;
        JsonElement b = default;
        bool found = false;
        foreach (string name in new[] { "box", "bbox", "rect", "rectangle", "bounds" })
            if (obj.TryGetProperty(name, out b)) { found = true; break; }
        if (!found) return false;
        double x, y, w, h;
        if (b.ValueKind == JsonValueKind.Array && b.GetArrayLength() >= 4)
        {
            var vals = new double[4];
            int i = 0;
            foreach (var v in b.EnumerateArray())
            {
                if (i >= 4) break;
                vals[i++] = v.ValueKind == JsonValueKind.Number ? v.GetDouble() : ParseNumber(v.ValueKind == JsonValueKind.String ? v.GetString() : null);
            }
            if (i < 4) return false;
            // Accept [x1,y1,x2,y2] only if explicitly named? Prompt asks x,y,w,h; keep w,h semantics.
            x = vals[0]; y = vals[1]; w = vals[2]; h = vals[3];
        }
        else if (b.ValueKind == JsonValueKind.Object)
        {
            double Get(string k1, string k2)
            {
                if (b.TryGetProperty(k1, out var v) && v.ValueKind == JsonValueKind.Number) return v.GetDouble();
                if (b.TryGetProperty(k2, out v) && v.ValueKind == JsonValueKind.Number) return v.GetDouble();
                return 0;
            }
            x = Get("x", "left"); y = Get("y", "top");
            w = Get("w", "width"); h = Get("h", "height");
            if (b.TryGetProperty("right", out _) && !b.TryGetProperty("w", out _) && !b.TryGetProperty("width", out _))
            {
                double right = Get("right", "x2"); double bottom = Get("bottom", "y2");
                w = right - x; h = bottom - y;
            }
        }
        else return false;

        bool any = x != 0 || y != 0 || w != 0 || h != 0;
        if (!any || w <= 0 || h <= 0) return false;
        double max = Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), Math.Max(w, h));
        if (max > 1.001)
        {
            if (max <= 1000.5)
            {
                x /= 1000.0; y /= 1000.0; w /= 1000.0; h /= 1000.0;
            }
            else
            {
                if (width <= 0 || height <= 0) return false;
                x /= width; y /= height; w /= width; h /= height;
            }
        }
        // Clamp into the image. Blocks completely outside are dropped.
        if (x >= 1 || y >= 1 || x + w <= 0 || y + h <= 0) return false;
        x = Math.Clamp(x, 0, 0.999); y = Math.Clamp(y, 0, 0.999);
        w = Math.Clamp(w, 0.005, 1 - x);
        h = Math.Clamp(h, 0.005, 1 - y);
        if (w < 0.004 || h < 0.004) return false;
        box = new RectangleF((float)x, (float)y, (float)w, (float)h);
        return true;
    }

    static double ParseNumber(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim().TrimEnd('%');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
    }

    public static string ExtractJson(string content)
    {
        string text = content.Trim();
        int fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            int lineEnd = text.IndexOf('\n', fence);
            int close = lineEnd > 0 ? text.IndexOf("```", lineEnd + 1, StringComparison.Ordinal) : -1;
            if (lineEnd > 0 && close > lineEnd) text = text[(lineEnd + 1)..close].Trim();
        }
        int start = -1;
        foreach (char c in new[] { '{', '[' })
        {
            int i = text.IndexOf(c);
            if (i >= 0 && (start < 0 || i < start)) { start = i; break; }
        }
        if (start < 0) return "";
        char open = text[start];
        char closeChar = open == '{' ? '}' : ']';
        int depth = 0;
        bool inString = false, escape = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == open) depth++;
            else if (c == closeChar)
            {
                depth--;
                if (depth == 0) return text[start..(i + 1)];
            }
        }
        return "";
    }
}

internal static class ImageTranslationRenderer
{
    static readonly string[] CjkNames = { "Microsoft YaHei", "MS Gothic", "SimSun", "Segoe UI" };

    static bool HasCjk(string text) => SourceLanguage.CountCjk(text) is var c && (c.han + c.kana + c.hangul) > 0;

    static FontFamily FamilyFor(string text, out bool cjk)
    {
        cjk = HasCjk(text);
        if (cjk)
        {
            foreach (string name in CjkNames)
                try { return new FontFamily(name); } catch { }
        }
        try { return new FontFamily("Segoe UI"); } catch { return FontFamily.GenericSansSerif; }
    }

    static Color SampleBackground(Bitmap image, Rectangle r)
    {
        int w = image.Width, h = image.Height;
        r = Rectangle.Intersect(r, new Rectangle(0, 0, w, h));
        if (r.Width <= 0 || r.Height <= 0) return Color.FromArgb(33, 22, 45);
        double rs = 0, gs = 0, bs = 0;
        int n = 0;
        void Add(int x, int y)
        {
            if (x < 0 || y < 0 || x >= w || y >= h) return;
            var c = image.GetPixel(x, y);
            rs += c.R; gs += c.G; bs += c.B; n++;
        }
        var inner = Rectangle.Inflate(r, -Math.Min(2, r.Width / 6), -Math.Min(2, r.Height / 6));
        if (inner.Width <= 0 || inner.Height <= 0) inner = r;
        for (int x = inner.Left; x < inner.Right; x++)
        {
            Add(x, inner.Top); Add(x, inner.Bottom - 1);
        }
        for (int y = inner.Top; y < inner.Bottom; y++)
        {
            Add(inner.Left, y); Add(inner.Right - 1, y);
        }
        // A few interior samples reduce the bias from a dark border/frame.
        for (int i = 0; i < 12 && n > 0; i++)
        {
            int x = inner.Left + (int)((i + 0.5) * inner.Width / 12);
            int y = inner.Top + inner.Height / 2;
            Add(x, y);
        }
        if (n == 0) return Color.FromArgb(33, 22, 45);
        return Color.FromArgb(255, (int)Math.Round(rs / n), (int)Math.Round(gs / n), (int)Math.Round(bs / n));
    }

    static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    static Color InkFor(Color bg) => Luminance(bg) > 0.54 ? Color.FromArgb(20, 12, 30) : Color.FromArgb(247, 239, 255);

    static void DrawFitted(Graphics g, string text, RectangleF rect, Color ink, bool centered)
    {
        if (string.IsNullOrWhiteSpace(text) || rect.Width < 3 || rect.Height < 3) return;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var family = FamilyFor(text, out _);
        try
        {
            using var format = new StringFormat
            {
                Alignment = centered ? StringAlignment.Center : StringAlignment.Near,
                LineAlignment = centered ? StringAlignment.Center : StringAlignment.Near,
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.LineLimit
            };
            float width = Math.Max(4f, rect.Width - 2f);
            float height = Math.Max(4f, rect.Height - 2f);
            float max = Math.Clamp(rect.Height * 0.72f, 7f, 72f);
            float min = 5f;
            Font? chosen = null;
            string normalized = text;
            // GDI+ DrawString wraps on spaces, but long unbroken tokens or CJK
            // need explicit breaking to fit a tight line box.
            for (float size = max; size >= min - 0.01f; size -= Math.Max(0.5f, size * 0.06f))
            {
                var probe = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
                var measured = g.MeasureString(normalized, probe, new SizeF(width, 0), format);
                if (measured.Width <= width + 0.6f && measured.Height <= height + 0.6f)
                {
                    chosen = probe;
                    break;
                }
                probe.Dispose();
            }
            if (chosen == null)
            {
                chosen = new Font(family, min, FontStyle.Regular, GraphicsUnit.Pixel);
                normalized = BreakLongTokens(normalized, g, chosen, width);
            }
            using (chosen)
            using (var brush = new SolidBrush(ink))
            {
                var state = g.Save();
                try
                {
                    g.SetClip(rect);
                    g.DrawString(normalized, chosen, brush, rect, format);
                }
                finally { g.Restore(state); }
            }
        }
        finally { family.Dispose(); }
    }

    static string BreakLongTokens(string text, Graphics g, Font font, float width)
    {
        var sb = new System.Text.StringBuilder();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine;
            while (line.Length > 0)
            {
                int take = line.Length;
                while (take > 1 && g.MeasureString(line[..take], font).Width > width) take--;
                if (take <= 1 && g.MeasureString(line[..1], font).Width > width) take = 1;
                sb.Append(line[..take]);
                line = line[take..];
                if (line.Length > 0) sb.Append('\n');
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    public static Bitmap RenderTranslatedImage(Bitmap original, IReadOnlyList<ImageTranslationBlock> blocks)
    {
        var output = new Bitmap(original.Width, original.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(output))
        {
            g.DrawImageUnscaled(original, 0, 0);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            int W = original.Width, H = original.Height;
            foreach (var block in blocks)
            {
                var rect = new RectangleF(block.Box.X * W, block.Box.Y * H, block.Box.Width * W, block.Box.Height * H);
                if (rect.Width < 4 || rect.Height < 4) continue;
                var pixelRect = Rectangle.Round(rect);
                var bg = SampleBackground(original, pixelRect);
                // Cover the source region a little wider by 1px per side, like the
                // on-screen cover plate, with a soft rounded capsule.
                var plate = RectangleF.Inflate(rect, 1f, 1f);
                using (var path = UiDraw.Capsule(plate))
                using (var brush = new SolidBrush(bg))
                    g.FillPath(brush, path);
                DrawFitted(g, block.Translation, plate, InkFor(bg), centered: false);
            }
        }
        return output;
    }

    public static Bitmap RenderTextLayout(Bitmap original, IReadOnlyList<ImageTranslationBlock> blocks)
    {
        int W = original.Width, H = original.Height;
        // Match the lightness of the source so blocks keep their visual contrast.
        double lum = 0;
        int samples = 0;
        for (int i = 0; i < 24; i++)
        {
            int x = Math.Clamp((int)((i + 0.5) * W / 24), 0, W - 1);
            for (int j = 0; j < 4; j++)
            {
                int y = Math.Clamp((int)((j + 0.5) * H / 4), 0, H - 1);
                lum += Luminance(original.GetPixel(x, y));
                samples++;
            }
        }
        bool light = samples == 0 || lum / samples > 0.52;
        Color bg = light ? Brand.Milk : Brand.Deep;
        Color ink = light ? Brand.Plum : Brand.Milk;
        var output = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(output))
        {
            g.Clear(bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            foreach (var block in blocks)
            {
                var rect = new RectangleF(block.Box.X * W, block.Box.Y * H, block.Box.Width * W, block.Box.Height * H);
                if (rect.Width < 4 || rect.Height < 4) continue;
                // Subtle guide plate so the mirrored layout is easy to scan.
                using (var path = UiDraw.Capsule(RectangleF.Inflate(rect, 1f, 1f)))
                using (var plate = new SolidBrush(light ? Color.FromArgb(235, 226, 240) : Brand.Surface))
                    g.FillPath(plate, path);
                DrawFitted(g, block.Translation, rect, ink, centered: false);
            }
        }
        return output;
    }

    public static string JoinText(IReadOnlyList<ImageTranslationBlock> blocks)
    {
        var lines = new List<string>();
        foreach (var b in blocks)
            if (!string.IsNullOrWhiteSpace(b.Translation)) lines.Add(b.Translation.Trim());
        return string.Join("\n", lines);
    }
}
