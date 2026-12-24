using System.Drawing;

namespace LocalLens;

internal readonly record struct SelectionLine(Rectangle Box, string Text);

internal sealed record SelectionResult(string Text, IReadOnlyList<Rectangle> Rects)
{
    public static readonly SelectionResult Empty = new("", Array.Empty<Rectangle>());
}

// Pure text-selection geometry over translated labels. Given pointer positions
// it selects the rendered translation text (never the hidden source) and maps
// the selected characters back to highlight rectangles.
internal static class TextSelection
{
    public static (int Line, int Char)? Hit(IReadOnlyList<SelectionLine> lines, Point p, bool clamp)
    {
        if (lines.Count == 0) return null;
        if (!clamp)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var b = lines[i].Box;
                if (p.X >= b.Left - 2 && p.X <= b.Right + 2 && p.Y >= b.Top - 2 && p.Y <= b.Bottom + 2)
                    return (i, CharAt(lines[i], p.X));
            }
            return null;
        }
        int best = 0;
        long bestDist = long.MaxValue;
        for (int i = 0; i < lines.Count; i++)
        {
            var b = lines[i].Box;
            int dy = p.Y < b.Top ? b.Top - p.Y : p.Y > b.Bottom ? p.Y - b.Bottom : 0;
            int dx = p.X < b.Left ? b.Left - p.X : p.X > b.Right ? p.X - b.Right : 0;
            long dist = (long)dy * 10000 + dx;
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        return (best, CharAt(lines[best], p.X));
    }

    static int CharAt(SelectionLine line, int x)
    {
        int len = line.Text.Length;
        if (len == 0 || line.Box.Width <= 0) return 0;
        double t = (x - line.Box.Left) / (double)line.Box.Width;
        return Math.Clamp((int)Math.Round(t * len), 0, len);
    }

    public static (int Start, int End) WordAt(SelectionLine line, int index)
    {
        string t = line.Text;
        if (t.Length == 0) return (0, 0);
        static bool WordChar(char c) => char.IsLetterOrDigit(c) || c == '\'' || c == '\u2019' || c == '_';
        int i = Math.Clamp(index, 0, t.Length);
        if (i == t.Length || !WordChar(t[i]))
        {
            if (i > 0 && WordChar(t[i - 1])) i--;
            else
            {
                // Advance to the next word if the caret sits on a space.
                while (i < t.Length && !WordChar(t[i])) i++;
                if (i >= t.Length) return (t.Length, t.Length);
            }
        }
        int a = i, b = i;
        while (a > 0 && WordChar(t[a - 1])) a--;
        while (b < t.Length && WordChar(t[b])) b++;
        if (a == b && b < t.Length) b++;
        return (a, b);
    }

    public static SelectionResult Build(IReadOnlyList<SelectionLine> lines, int lineA, int charA, int lineB, int charB)
    {
        if (lines.Count == 0) return SelectionResult.Empty;
        lineA = Math.Clamp(lineA, 0, lines.Count - 1);
        lineB = Math.Clamp(lineB, 0, lines.Count - 1);
        charA = Math.Clamp(charA, 0, lines[lineA].Text.Length);
        charB = Math.Clamp(charB, 0, lines[lineB].Text.Length);
        if (lineA > lineB || (lineA == lineB && charA > charB))
        {
            (lineA, lineB) = (lineB, lineA);
            (charA, charB) = (charB, charA);
        }
        if (lineA == lineB && charA == charB) return SelectionResult.Empty;

        var pieces = new List<string>();
        var rects = new List<Rectangle>();
        if (lineA == lineB)
        {
            string text = lines[lineA].Text[charA..charB];
            if (text.Length > 0) pieces.Add(text);
            AddRect(rects, lines[lineA], charA, charB);
        }
        else
        {
            string first = lines[lineA].Text[charA..].TrimEnd();
            if (first.Length > 0) pieces.Add(first);
            AddRect(rects, lines[lineA], charA, lines[lineA].Text.Length);
            for (int i = lineA + 1; i < lineB; i++)
            {
                string mid = lines[i].Text.Trim();
                if (mid.Length > 0) pieces.Add(mid);
                AddRect(rects, lines[i], 0, lines[i].Text.Length);
            }
            string last = lines[lineB].Text[..charB].TrimStart();
            if (last.Length > 0) pieces.Add(last);
            if (charB > 0) AddRect(rects, lines[lineB], 0, charB);
        }
        string joined = string.Join("\n", pieces);
        return new SelectionResult(joined, rects);
    }

    static void AddRect(List<Rectangle> rects, SelectionLine line, int a, int b)
    {
        int len = line.Text.Length;
        if (len == 0 || b <= a) return;
        var box = line.Box;
        if (box.Width <= 0 || box.Height <= 0) return;
        double f0 = a / (double)len, f1 = b / (double)len;
        int x0 = box.Left + (int)Math.Round(box.Width * f0);
        int x1 = box.Left + (int)Math.Round(box.Width * f1);
        if (x1 <= x0) x1 = x0 + 1;
        x0 = Math.Max(box.Left, x0);
        x1 = Math.Min(box.Right, Math.Max(x1, x0 + 1));
        rects.Add(new Rectangle(x0, box.Top - 1, Math.Max(1, x1 - x0), box.Height + 2));
    }
}
