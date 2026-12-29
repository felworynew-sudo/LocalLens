using System.Drawing;
using System.Drawing.Imaging;

namespace LocalLens;

internal static class SecondReadTests
{
    internal static void Run(Action<bool, string> require)
    {
        BetterTests(require);
        SurveyMenuTests(require);
        ScanGuardTests(require);
    }

    static void BetterTests(Action<bool, string> require)
    {
        var positives = new (string Old, string Next, string Name)[]
        {
            ("Соттоп1у Used", "Commonly Used", "Cyrillic/digit OCR line"),
            ("Wndow", "Window", "missing middle letter"),
            ("0f", "of", "leading zero lookalike"),
            ("Mu1tip1ayet•", "Multiplayer", "internal digits and junk symbol"),
            ("Confnue", "Continue", "damaged word completed"),
            ("Dif6culty", "Difficulty", "internal digit repaired"),
            ("EngIish", "English", "internal I lookalike"),
            ("Settngs", "Settings", "dropped letter restored"),
            ("DirectX 12•", "DirectX 12", "junk symbol removed from numbered label"),
            ("H.264•", "H.264", "junk symbol removed from version code"),
            ("C# 2026•", "C# 2026", "junk symbol removed from shortcut code"),
            ("F1•", "F1", "junk symbol removed from function key"),
            ("Alt+F4•", "Alt+F4", "junk symbol removed from shortcut"),
            ("Menu 0f", "Menu of", "leading zero after a space"),
            ("0ptions", "Options", "leading zero word"),
        };
        foreach (var (oldText, nextText, name) in positives)
            require(SecondRead.Better(oldText, nextText), $"Better accepts {name}: {oldText} -> {nextText}");

        var negatives = new (string Old, string Next, string Name)[]
        {
            ("Settings", "Settings", "identical text"),
            ("Settings", "settings", "case-only change"),
            ("Settings", "Setting", "shorter clean label"),
            ("Settings", "Settingss", "arbitrary clean suffix"),
            ("Window", "Wndow", "worse second reading"),
            ("0f", "off", "short artifact does not become a different word"),
            ("Russian", "Russion", "same-length clean replacement"),
            ("Save", "Safe", "same-length clean substitution"),
            ("Save", "Stave", "clean word extended arbitrarily"),
            ("Save", "Saved", "clean label pluralized"),
            ("Cat", "Cart", "short clean word extended"),
            ("Map", "Maps", "clean label extended"),
            ("Options", "0ptions", "second reading introduces digit"),
            ("DirectX 12", "DirectX", "loses real digits"),
            ("DirectX 12", "DirectX 13", "changes real digits"),
            ("DirectX 12", "DirectX 12 Pro", "adds arbitrary word"),
            ("Alt+F4", "Alt F4", "loses shortcut plus"),
            ("Alt+F4", "Alt-F4", "changes shortcut separator"),
            ("C# 2026", "C 2026", "loses shortcut symbol"),
            ("C# 2026", "C# 2027", "changes year digits"),
            ("H.264", "H265", "loses version punctuation"),
            ("H.264", "H.264", "identical code label"),
            ("Настройки", "HacTpoiku", "real Russian protected"),
            ("Мар", "Map", "short Cyrillic protected"),
            ("Map", "Мар", "Cyrillic lookalike is not better"),
            ("Commonly Used", "Соттоп1у Used", "garbled second reading rejected"),
            ("New Game", "New Game!", "adds punctuation arbitrarily"),
            ("OK", "Okay", "short label extended"),
            ("Wndow", "Window Game", "changes word count"),
            ("Dif6culty", "Elephant", "unrelated clean replacement"),
            ("Dif6culty", "Difficult", "drops the corrected word ending"),
            ("Wndow", "Windows", "changes a completed word arbitrarily"),
            ("Here", "There", "unrelated same-length word"),
        };
        foreach (var (oldText, nextText, name) in negatives)
            require(!SecondRead.Better(oldText, nextText), $"Better rejects {name}: {oldText} -> {nextText}");
    }

    const int PanelW = 320, PanelH = 260;
    const int LabelLeft = 128, LabelWidth = 64, LabelHeight = 20;
    static readonly int[] LabelTops = { 24, 66, 108, 150 };

    static LabelPatch Patch(Rectangle box, string text = "Menu") =>
        new(box, text, Color.White,
            Array.Empty<(int X, int Y, int Background)>(),
            Array.Empty<(int X, int Y, int Value)>());

    static Frame DarkPanel(Action<Graphics>? extra = null, bool bars = true)
    {
        var frame = new Frame(new Size(PanelW, PanelH), out var bitmap);
        using (bitmap)
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.FromArgb(12, 16, 28));
            if (bars)
                foreach (int top in LabelTops)
                    for (int i = 0; i < 5; i++)
                        g.FillRectangle(Brushes.White, LabelLeft + 8 + i * 10, top + 4, 2, 12);
            extra?.Invoke(g);
        }
        return frame;
    }

    static void SurveyMenuTests(Action<bool, string> require)
    {
        var frame = DarkPanel();
        var p = Patch(new Rectangle(LabelLeft, LabelTops[0], LabelWidth, LabelHeight));
        var labels = LabelTops
            .Select(top => Patch(new Rectangle(LabelLeft, top, LabelWidth, LabelHeight)))
            .ToList();

        var changed = SecondRead.SurveyMenu(frame, p, labels);
        require(!ReferenceEquals(changed, p), "SurveyMenu expands an aligned dark label family");
        require(changed.FontHint == p.FontHint && changed.Bold == p.Bold && changed.Layout.Anchor == 0 &&
                changed.Layout.Above == 4 && changed.Layout.Below == 4,
                "SurveyMenu preserves uncertain font metadata and applies surveyed layout");
        var bounds = changed.Layout.Bounds(changed.Box);
        require(bounds.Top == p.Box.Top - 4 && bounds.Bottom == p.Box.Bottom + 4 &&
                bounds.Left < p.Box.Left - 20 && bounds.Right > p.Box.Right + 20 &&
                bounds.Left >= 0 && bounds.Right <= frame.W && bounds.Top >= 0 && bounds.Bottom <= frame.H,
                "SurveyMenu bounds follow cleared horizontal margins");
        require(changed.Mask.Length > p.Box.Width &&
                changed.Mask.All(m => bounds.Contains(m.X, m.Y)) &&
                changed.Mask.All(m => m.Y >= p.Box.Top - 3 && m.Y <= p.Box.Bottom + 3),
                "SurveyMenu mask covers glyph ink inside surveyed band");

        var few = labels.Take(3).ToList();
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, p, few), p),
            "SurveyMenu rejects fewer than four aligned labels");

        var misaligned = LabelTops
            .Select((top, i) => Patch(new Rectangle(LabelLeft + i * 14, top, LabelWidth, LabelHeight)))
            .ToList();
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, p, misaligned), p),
            "SurveyMenu rejects a misaligned group");

        var edge = p with { Box = new Rectangle(4, LabelTops[0], LabelWidth, LabelHeight) };
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, edge, labels), edge),
            "SurveyMenu rejects boxes near the frame edge");

        var tooTall = p with { Box = new Rectangle(LabelLeft, LabelTops[0], 40, 51) };
        var tooWide = p with { Box = new Rectangle(20, LabelTops[0], 260, LabelHeight) };
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, tooTall, labels), tooTall) &&
                ReferenceEquals(SecondRead.SurveyMenu(frame, tooWide, labels), tooWide),
                "SurveyMenu rejects out-of-range label geometry");

        var plane = p with
        {
            Plane = new PerspectiveQuad(new PointF(0, 0), new PointF(10, 0), new PointF(10, 10), new PointF(0, 10))
        };
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, plane, labels), plane),
            "SurveyMenu leaves an already warped patch untouched");

        var extra = Patch(new Rectangle(LabelLeft + LabelWidth + 12, LabelTops[0], 24, LabelHeight), "Marker");
        var withExtra = labels.Append(extra).ToList();
        require(ReferenceEquals(SecondRead.SurveyMenu(frame, p, withExtra), p),
            "SurveyMenu refuses to overwrite another label");

        var blank = DarkPanel(bars: false);
        require(ReferenceEquals(SecondRead.SurveyMenu(blank, p, labels), p),
            "SurveyMenu rejects a blank panel with no glyph ink");

        int sideX = LabelLeft + LabelWidth / 2 - LabelWidth / 2 - 6;
        var busy = DarkPanel(g => g.FillRectangle(Brushes.White, sideX, LabelTops[0] - 4, 3, LabelHeight + 9));
        require(ReferenceEquals(SecondRead.SurveyMenu(busy, p, labels), p),
            "SurveyMenu stops at a bright obstacle outside the label");

        var brightEdge = DarkPanel(g => g.FillRectangle(Brushes.White, LabelLeft - 2, LabelTops[0] - 4,
            LabelWidth + 4, 1));
        require(ReferenceEquals(SecondRead.SurveyMenu(brightEdge, p, labels), p),
            "SurveyMenu rejects a non-flat bright panel edge");

        // Every label in the group expands independently on the same panel.
        int expanded = 0;
        foreach (int top in LabelTops)
        {
            var item = Patch(new Rectangle(LabelLeft, top, LabelWidth, LabelHeight));
            var surveyed = SecondRead.SurveyMenu(frame, item, labels);
            if (!ReferenceEquals(surveyed, item) && surveyed.Mask.Length > item.Box.Width &&
                surveyed.Layout.Bounds(item.Box).Height == item.Box.Height + 8) expanded++;
        }
        require(expanded == LabelTops.Length, "SurveyMenu handles each aligned row cheaply and independently");
    }

    static void ScanGuardTests(Action<bool, string> require)
    {
        var frame = new Frame(new Size(96, 64), out var bitmap);
        using (bitmap)
        using (var g = Graphics.FromImage(bitmap))
            g.Clear(Color.Black);

        var emptyFirst = new List<(string Text, Rectangle Box)>();
        int calls = 0;
        var cancelled = SecondRead.Scan(frame, new WindowsText(), emptyFirst, () => { calls++; return true; });
        require(cancelled.Count == 0 && calls > 0, "Scan honors cancellation before any OCR pass");

        var throwing = SecondRead.Scan(frame, new WindowsText(), emptyFirst,
            () => { throw new InvalidOperationException("cancel"); });
        require(throwing.Count == 0, "Scan treats a throwing cancellation callback as cancelled");

        var cyrillicFirst = new List<(string Text, Rectangle Box)>
        {
            ("Настройки", new Rectangle(8, 4, 80, 16)),
            ("Играть", new Rectangle(8, 24, 68, 16)),
            ("Выход", new Rectangle(8, 44, 68, 16)),
        };
        int guardCalls = 0;
        var protectedScreen = SecondRead.Scan(frame, new WindowsText(), cyrillicFirst,
            () => { guardCalls++; return false; });
        require(protectedScreen.Count == 0 && guardCalls > 0,
            "Scan returns no speculative labels on a strongly Cyrillic surface");
    }
}
