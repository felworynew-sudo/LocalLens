using System;
using System.Collections.Generic;
using System.Drawing;

namespace LocalLens;

// Deterministic, geometry-only prioritization for tiny caption boxes.
// Every supplied rectangle is retained in the returned list.
internal static class FastCaptionPlan
{
    const int DiversityCost = 5;
    const int MaxColumnBonus = 16;

    internal static List<Rectangle> Order(List<Rectangle> candidates)
    {
        if (candidates == null || candidates.Count == 0)
            return new List<Rectangle>();

        int n = candidates.Count;
        int[] score = new int[n];
        int[] loss = new int[n];
        bool[] taken = new bool[n];

        for (int i = 0; i < n; i++)
        {
            Rectangle box = candidates[i];
            int peers = 0;
            if (box.Width > 0 && box.Height > 0)
            {
                for (int j = 0; j < n; j++)
                    if (j != i && IsColumnPeer(box, candidates[j])) peers++;
            }
            score[i] = BaseScore(box) + ColumnBonus(peers);
        }

        var result = new List<Rectangle>(n);
        for (int step = 0; step < n; step++)
        {
            int best = -1;
            int bestValue = int.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (taken[i]) continue;
                int value = score[i] - loss[i];
                if (best < 0 || value > bestValue ||
                    (value == bestValue && Earlier(candidates, i, best)))
                {
                    best = i;
                    bestValue = value;
                }
            }

            taken[best] = true;
            result.Add(candidates[best]);

            Rectangle chosen = candidates[best];
            for (int i = 0; i < n; i++)
            {
                if (taken[i]) continue;
                int similarity = LateralSimilarity(chosen, candidates[i]);
                if (similarity > 0) loss[i] += DiversityCost * similarity / 100;
            }
        }
        return result;
    }

    static int BaseScore(Rectangle box)
    {
        int w = box.Width, h = box.Height;
        if (w <= 0 || h <= 0) return -100000;

        double aspect = (double)w / h;
        int score = 60 + HeightScore(h) + AspectScore(aspect);

        if (aspect >= 2.6 && aspect <= 11.5)
        {
            // Compact commands and ordinary single-line labels.
            score += 4;
        }
        else if (aspect > 15.5)
        {
            // Prose-like rows, and especially overlong path-like strips.
            score -= 4;
            if (aspect > 24.0) score -= 6;
            if (h <= 4) score -= 4;
        }
        if (h <= 3 && aspect >= 13.0) score -= 3;
        return score;
    }

    static int HeightScore(int h)
    {
        if (h == 1) return -45;
        if (h == 2) return -30;
        if (h == 3) return -10;
        if (h == 4) return 1;
        if (h == 5) return 9;
        if (h == 6) return 12;
        if (h == 7) return 11;
        if (h == 8) return 6;
        if (h == 9) return 2;
        if (h == 10) return -4;
        if (h == 11) return -9;
        int extra = (int)Math.Min(35L, (long)(h - 11) * 2L);
        return -10 - extra;
    }

    static int AspectScore(double aspect)
    {
        if (aspect < 1.2) return -32 - (int)Math.Min(20.0, (1.2 - aspect) * 12.0);
        if (aspect < 2.0) return -24;
        if (aspect < 2.5) return -13;
        if (aspect < 3.0) return -5;
        if (aspect <= 11.0) return 5;
        if (aspect <= 13.0) return 3;
        if (aspect <= 15.5) return -2;
        if (aspect <= 19.0) return -7;
        if (aspect <= 24.0) return -13;
        if (aspect <= 30.0) return -20;
        return -28 - (int)Math.Min(24.0, (aspect - 30.0) * 1.5);
    }

    static bool IsColumnPeer(Rectangle a, Rectangle b)
    {
        if (a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0) return false;

        int tolerance = Math.Clamp(Math.Min(a.Height, b.Height) / 2 + 1, 2, 5);
        bool edgeAligned = Math.Abs(a.Left - b.Left) <= tolerance ||
            Math.Abs(a.Right - b.Right) <= tolerance;
        if (!edgeAligned) return false;

        int overlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return overlap <= 0 || (long)overlap * 2 < Math.Min(a.Height, b.Height);
    }

    static int ColumnBonus(int peers)
    {
        if (peers <= 0) return 0;
        return Math.Min(MaxColumnBonus, 2 + peers * 5);
    }

    static int LateralSimilarity(Rectangle a, Rectangle b)
    {
        if (a.Width <= 0 || b.Width <= 0) return 0;
        long overlap = (long)Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        if (overlap <= 0) return 0;
        long percent = overlap * 100L / Math.Min(a.Width, b.Width);
        return percent > 100 ? 100 : (int)percent;
    }

    static bool Earlier(List<Rectangle> boxes, int a, int b)
    {
        Rectangle x = boxes[a], y = boxes[b];
        if (x.Top != y.Top) return x.Top < y.Top;
        if (x.Left != y.Left) return x.Left < y.Left;
        if (x.Height != y.Height) return x.Height > y.Height;
        if (x.Width != y.Width) return x.Width > y.Width;
        return a < b;
    }

    internal static void Tests(Action<bool, string> require)
    {
        if (require == null) throw new ArgumentNullException(nameof(require));

        require(Order(new List<Rectangle>()).Count == 0, "empty input yields an empty plan");
        require(Order(null!).Count == 0, "null input yields an empty plan");

        var original = new List<Rectangle>
        {
            new Rectangle(12, 12, 42, 6),
            new Rectangle(12, 12, 42, 6),
            new Rectangle(90, 28, 36, 6),
            new Rectangle(12, 48, 205, 6),
            new Rectangle(150, 64, 0, 6),
            new Rectangle(150, 78, 24, 0),
            new Rectangle(180, 92, 60, 5)
        };
        var snapshot = new List<Rectangle>(original);
        var all = Order(original);
        require(all.Count == original.Count && SameMultiset(snapshot, all),
            "every candidate and duplicate is retained");
        bool unchanged = original.Count == snapshot.Count;
        for (int i = 0; unchanged && i < original.Count; i++)
            if (original[i] != snapshot[i]) unchanged = false;
        require(unchanged, "input order is not mutated");

        var compact = new Rectangle(12, 12, 42, 6);
        var thin = new Rectangle(80, 12, 42, 2);
        var giant = new Rectangle(140, 12, 42, 28);
        var narrow = new Rectangle(210, 12, 9, 6);
        var shapes = Order(new List<Rectangle> { thin, giant, narrow, compact });
        require(shapes[0] == compact, "plausible line height ranks ahead of extremes");

        int baseX = 12, baseY = 12;
        var command = new Rectangle(baseX, baseY, 36, 6);
        var prose = new Rectangle(baseX + 72, baseY, 96, 6);
        var path = new Rectangle(baseX + 204, baseY, 198, 6);
        var tiers = Order(new List<Rectangle> { path, prose, command });
        require(SameSequence(tiers, new List<Rectangle> { command, prose, path }),
            "compact commands outrank prose and long path-like strips");

        int colX = 24, loneX = 156, rowH = 5, rowW = 40, topY = 16;
        var columnTop = new Rectangle(colX, topY, rowW, rowH);
        var columnMid = new Rectangle(colX, topY + 2 * rowH, rowW, rowH);
        var columnBottom = new Rectangle(colX, topY + 4 * rowH, rowW, rowH);
        var lone = new Rectangle(loneX, topY + 7 * rowH, rowW, rowH);
        var aligned = Order(new List<Rectangle> { lone, columnBottom, columnTop, columnMid });
        require(aligned[0] == columnTop && aligned[1] == columnMid &&
            aligned[2] == columnBottom && aligned[3] == lone,
            "repeated aligned column is promoted over an isolated match");

        int laneH = 6, laneW = 36, laneGap = 24, laneY = 16;
        int x0 = 12, x1 = x0 + laneW + laneGap, x2 = x1 + laneW + laneGap;
        var lanes = new List<Rectangle>
        {
            new Rectangle(x0, laneY, laneW, laneH),
            new Rectangle(x0, laneY + 2 * laneH, laneW, laneH),
            new Rectangle(x1, laneY, laneW, laneH),
            new Rectangle(x1, laneY + 2 * laneH, laneW, laneH),
            new Rectangle(x2, laneY, laneW, laneH),
            new Rectangle(x2, laneY + 2 * laneH, laneW, laneH)
        };
        var spread = Order(lanes);
        require(spread[0].X != spread[1].X && spread[1].X != spread[2].X &&
            spread[0].X != spread[2].X, "early picks spread across lateral lanes");
        require(SameSequence(spread, Order(lanes)), "ordering is deterministic");
    }

    static bool SameMultiset(List<Rectangle> a, List<Rectangle> b)
    {
        if (a.Count != b.Count) return false;
        bool[] used = new bool[b.Count];
        for (int i = 0; i < a.Count; i++)
        {
            int match = -1;
            for (int j = 0; j < b.Count; j++)
            {
                if (!used[j] && b[j] == a[i]) { match = j; break; }
            }
            if (match < 0) return false;
            used[match] = true;
        }
        return true;
    }

    static bool SameSequence(List<Rectangle> a, List<Rectangle> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}
