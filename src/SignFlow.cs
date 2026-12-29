using System.Drawing;
using System.Runtime.CompilerServices;

namespace LocalLens;

// Sparse, guarded re-anchoring for a text line already fitted to a perspective
// plane. It runs only after Motion.Track has failed. Small mixed ink/background
// templates spread over the line propose a homography; the proposal must then
// produce a fresh LabelPatch that passes a symmetric, per-segment shape and
// colour audit against the original ink. A geometric guess alone is never accepted.
internal static partial class SignFlow
{
    const int Bins = 8;
    const int GridRadius = 2;
    const double FitTolerance = 2.25;
    const float MinAnchorScore = 0.75f;

    sealed class Anchor
    {
        public int Cx, Cy;
        public int[] InkDx = Array.Empty<int>(), InkDy = Array.Empty<int>();
        public int[] ZeroDx = Array.Empty<int>(), ZeroDy = Array.Empty<int>();
    }

    // A 3x3-dilated inkness map around the predicted location. The dilation lets
    // an anchor absorb sub-pixel re-rasterisation without a full image pyramid.
    sealed class Response
    {
        public int Left, Top, W, H;
        public byte[] Max = Array.Empty<byte>();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int AtMax(int x, int y)
        {
            int ix = x - Left, iy = y - Top;
            return (uint)ix < (uint)W && (uint)iy < (uint)H ? Max[iy * W + ix] : 0;
        }
    }

    // Spatial hash of ink pixels. A cell holds maskIndex+1 for an ink pixel or a
    // neighbour within GridRadius, so mapped points can be checked and matched to
    // a real nearby mask pixel (and its background) in O(1).
    sealed class InkGrid
    {
        public int Left, Top, W, H;
        public int[] Cells = Array.Empty<int>();

        public static InkGrid Build(Rectangle box, (int X, int Y, int Background)[] mask)
        {
            int pad = GridRadius;
            var g = new InkGrid
            {
                Left = box.Left - pad, Top = box.Top - pad,
                W = box.Width + 2 * pad, H = box.Height + 2 * pad
            };
            g.Cells = new int[g.W * g.H];
            for (int i = 0; i < mask.Length; i++)
            {
                var m = mask[i];
                int x = m.X - g.Left, y = m.Y - g.Top;
                if ((uint)x < (uint)g.W && (uint)y < (uint)g.H) g.Cells[y * g.W + x] = i + 1;
            }
            for (int i = 0; i < mask.Length; i++)
            {
                var m = mask[i];
                int cx = m.X - g.Left, cy = m.Y - g.Top;
                for (int dy = -pad; dy <= pad; dy++)
                {
                    int y = cy + dy;
                    if ((uint)y >= (uint)g.H) continue;
                    for (int dx = -pad; dx <= pad; dx++)
                    {
                        if (dx * dx + dy * dy > GridRadius * GridRadius + 1) continue;
                        int x = cx + dx;
                        if ((uint)x >= (uint)g.W) continue;
                        int k = y * g.W + x;
                        if (g.Cells[k] == 0) g.Cells[k] = i + 1;
                    }
                }
            }
            return g;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Lookup(int x, int y, out int maskIndex)
        {
            int ix = x - Left, iy = y - Top;
            if ((uint)ix >= (uint)W || (uint)iy >= (uint)H) { maskIndex = -1; return false; }
            int cell = Cells[iy * W + ix];
            maskIndex = cell - 1;
            return cell != 0;
        }
    }

    readonly struct Model
    {
        public readonly double A, B, C, D, E, F, G, H;
        public Model(double a, double b, double c, double d, double e, double f, double g, double h)
        { A = a; B = b; C = c; D = d; E = e; F = f; G = g; H = h; }

        public bool Map(double u, double v, out double tu, out double tv)
        {
            double den = 1.0 + G * u + H * v;
            if (!(Math.Abs(den) > 1e-6) || !double.IsFinite(den)) { tu = tv = 0; return false; }
            tu = (A * u + B * v + C) / den;
            tv = (D * u + E * v + F) / den;
            return double.IsFinite(tu) && double.IsFinite(tv);
        }

        public bool IsSane()
        {
            if (!(double.IsFinite(A) && double.IsFinite(B) && double.IsFinite(C) && double.IsFinite(D) &&
                  double.IsFinite(E) && double.IsFinite(F) && double.IsFinite(G) && double.IsFinite(H))) return false;
            if (Math.Abs(G) > 0.45 || Math.Abs(H) > 0.45 || A < 0.4 || E < 0.4) return false;
            for (int i = 0; i < 4; i++)
            {
                double u = (i & 1) == 0 ? -1 : 1, v = (i & 2) == 0 ? -1 : 1;
                double den = 1 + G * u + H * v;
                if (!(den > 0.5 && den < 2.0)) return false;
            }
            return true;
        }

        public bool TryInvert(out Model inverse)
        {
            inverse = default;
            double a = A, b = B, c = C, d = D, e = E, f = F, g = G, h = H, i = 1;
            double i00 = e * i - f * h, i01 = c * h - b * i, i02 = b * f - c * e;
            double i10 = f * g - d * i, i11 = a * i - c * g, i12 = c * d - a * f;
            double i20 = d * h - e * g, i21 = b * g - a * h, i22 = a * e - b * d;
            double det = a * i00 + b * i10 + c * i20;
            if (!(Math.Abs(det) > 1e-9) || !double.IsFinite(det) || !(Math.Abs(i22) > 1e-9)) return false;
            inverse = new Model(i00 / i22, i01 / i22, i02 / i22, i10 / i22, i11 / i22, i12 / i22,
                i20 / i22, i21 / i22);
            return double.IsFinite(inverse.A) && double.IsFinite(inverse.E) &&
                   double.IsFinite(inverse.G) && double.IsFinite(inverse.H);
        }
    }

    readonly struct Place
    {
        public readonly double BaseCx, BaseCy, Hw, Hh, Cx, Cy;
        public Place(double baseCx, double baseCy, double hw, double hh, double cx, double cy)
        { BaseCx = baseCx; BaseCy = baseCy; Hw = hw; Hh = hh; Cx = cx; Cy = cy; }
    }

    readonly struct Match
    {
        public readonly double U, V, TU, TV, Score;
        public Match(double u, double v, double tu, double tv, double score)
        { U = u; V = v; TU = tu; TV = tv; Score = score; }
    }

    /// <summary>
    /// Bounded planar re-anchoring after ordinary translation failed. previous is
    /// an offset relative to original's frame (Motion.Track convention); velocity
    /// is the last per-frame displacement. On success patch is newly extracted in
    /// current-frame coordinates with original.Text retained, fresh Mask/Samples
    /// and WithPlane(current) applied.
    /// </summary>
    public static bool TryRelocate(LabelPatch original, Frame current, Point previous, Point velocity, out LabelPatch patch)
    {
        patch = null!;
        if (original is null || current is null || original.Plane is null) return false;
        if (current.W < 24 || current.H < 24 || current.Pixels is null) return false;
        var box = original.Box;
        int bw = box.Width, bh = box.Height;
        if (bw < 24 || bh < 8 || bw > 1300 || bh > 180 || original.Mask.Length < 24 || original.Samples.Length < 8)
            return false;
        if(Math.Abs((long)previous.X)>1_000_000||Math.Abs((long)previous.Y)>1_000_000)return false;
        if(ProjectIsolatedLine(original,current,previous,velocity,out patch))return true;
        // A sign can stop while hidden behind an obstacle. Check the last
        // verified position before the costlier sparse correspondence pass.
        if((Math.Abs((long)velocity.X)>Math.Max(12,bw/14)||Math.Abs((long)velocity.Y)>Math.Max(8,bh/5))&&
           ProjectIsolatedLine(original,current,previous,Point.Empty,out patch))return true;

        var origInk = new bool[bw * bh];
        int inkCount = 0;
        for (int i = 0; i < original.Mask.Length; i++)
        {
            var m = original.Mask[i];
            int x = m.X - box.Left, y = m.Y - box.Top;
            if ((uint)x >= (uint)bw || (uint)y >= (uint)bh) continue;
            int k = y * bw + x;
            if (origInk[k]) continue;
            origInk[k] = true; inkCount++;
        }
        if (inkCount < 24) return false;

        var anchors = BuildAnchors(original, origInk);
        if (anchors.Count < 3) return false;

        if (Math.Abs((long)previous.X) > 1_000_000 || Math.Abs((long)previous.Y) > 1_000_000) return false;
        int searchX = Math.Clamp(bw / 12, 24, 72);
        int searchY = Math.Clamp(bh / 2 + bw / 30 + 10, 20, 52);
        int vx = Math.Clamp(velocity.X, -192, 192), vy = Math.Clamp(velocity.Y, -192, 192);

        // Prediction first; the previously verified offset is the bounded fallback
        // when a stale velocity hint overshoots after the geometry changed.
        Span<Point> offsets = stackalloc Point[2];
        long px = (long)previous.X + vx, py = (long)previous.Y + vy;
        if (Math.Abs(px) > 1_000_000 || Math.Abs(py) > 1_000_000) { px = previous.X; py = previous.Y; }
        offsets[0] = new Point((int)px, (int)py);
        int attempts = 1;
        if (vx != 0 || vy != 0) { offsets[1] = previous; attempts = 2; }

        InkGrid? origGrid = null;
        for (int a = 0; a < attempts; a++)
        {
            if (FindAtBase(original, current, anchors, offsets[a].X, offsets[a].Y, searchX, searchY,
                    ref origGrid, out patch)) return true;
        }
        patch = null!;
        return false;
    }

    static List<Anchor> BuildAnchors(LabelPatch original, bool[] ink)
    {
        var box = original.Box;
        int bw = box.Width, bh = box.Height;
        int rx = Math.Clamp((int)Math.Round(bw / 18.0), 9, 16);
        int ry = Math.Clamp((int)Math.Round(bh * 0.26), 5, 10);
        var anchors = new List<Anchor>(6);
        var inkPts = new List<(int X, int Y)>(128);
        var zeroPts = new List<(int X, int Y)>(128);
        for (int row = 0; row < 2; row++)
            for (int col = 0; col < 3; col++)
            {
                int cx = (int)Math.Round(box.Left + bw * (col + 0.5) / 3.0);
                int cy = (int)Math.Round(box.Top + bh * (row == 0 ? 0.33 : 0.67));
                inkPts.Clear(); zeroPts.Clear();
                for (int dy = -ry; dy <= ry; dy++)
                    for (int dx = -rx; dx <= rx; dx++)
                    {
                        int gx = cx + dx - box.Left, gy = cy + dy - box.Top;
                        if ((uint)gx < (uint)bw && (uint)gy < (uint)bh && ink[gy * bw + gx])
                            inkPts.Add((dx, dy));
                    }
                if (inkPts.Count < 8) continue;
                for (int dy = -ry + 1; dy <= ry - 1; dy += 2)
                    for (int dx = -rx + 1; dx <= rx - 1; dx += 2)
                    {
                        bool near = false;
                        for (int yy = Math.Max(-ry, dy - 1); yy <= Math.Min(ry, dy + 1) && !near; yy++)
                            for (int xx = Math.Max(-rx, dx - 1); xx <= Math.Min(rx, dx + 1); xx++)
                            {
                                int gx = cx + xx - box.Left, gy = cy + yy - box.Top;
                                if ((uint)gx < (uint)bw && (uint)gy < (uint)bh && ink[gy * bw + gx])
                                { near = true; break; }
                            }
                        if (!near) zeroPts.Add((dx, dy));
                    }
                if (zeroPts.Count < 6) continue;
                var anchor = new Anchor { Cx = cx, Cy = cy };
                Subsample(inkPts, 56, out anchor.InkDx, out anchor.InkDy);
                Subsample(zeroPts, 36, out anchor.ZeroDx, out anchor.ZeroDy);
                anchors.Add(anchor);
            }
        return anchors;
    }

    static void Subsample(List<(int X, int Y)> source, int max, out int[] dx, out int[] dy)
    {
        int n = Math.Min(max, source.Count);
        dx = new int[n]; dy = new int[n];
        for (int i = 0; i < n; i++)
        {
            int k = n == source.Count ? i : (int)((long)i * source.Count / n);
            dx[i] = source[k].X; dy[i] = source[k].Y;
        }
    }

    static Response? BuildResponse(LabelPatch original, Frame f, int offX, int offY, int searchX, int searchY)
    {
        var box = original.Box;
        int padX = searchX + 20, padY = searchY + 16;
        int left = Math.Max(0, box.Left + offX - padX), top = Math.Max(0, box.Top + offY - padY);
        int right = Math.Min(f.W, box.Right + offX + padX), bottom = Math.Min(f.H, box.Bottom + offY + padY);
        int w = right - left, h = bottom - top;
        if (left >= f.W || top >= f.H || w < 4 || h < 4 || (long)w * h > 4_000_000) return null;

        int fg = original.Foreground.ToArgb() & 0xffffff;
        long contrast = 0;
        for (int i = 0; i < original.Mask.Length; i++)
            contrast += Frame.Diff(fg, original.Mask[i].Background & 0xffffff);
        int tol = Math.Clamp((int)(contrast / Math.Max(1, original.Mask.Length) * 3 / 5), 36, 96);

        var r = new Response { Left = left, Top = top, W = w, H = h, Max = new byte[w * h] };
        var max = r.Max;
        for (int y = top; y < bottom; y++)
        {
            int srcRow = y * f.W, iy = y - top;
            for (int x = left; x < right; x++)
            {
                int d = Frame.Diff(f.Pixels[srcRow + x] & 0xffffff, fg);
                if (d >= tol) continue;
                byte level = (byte)((tol - d) * 255 / tol);
                int ix = x - left;
                for (int oy = -1; oy <= 1; oy++)
                {
                    int yy = iy + oy;
                    if ((uint)yy >= (uint)h) continue;
                    int row = yy * w;
                    for (int ox = -1; ox <= 1; ox++)
                    {
                        int xx = ix + ox;
                        if ((uint)xx >= (uint)w) continue;
                        int k = row + xx;
                        if (max[k] < level) max[k] = level;
                    }
                }
            }
        }
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float AnchorScore(Response r, Anchor a, int tx, int ty, out float ink, out float zero)
    {
        int inkSum = 0, zeroSum = 0;
        for (int i = 0; i < a.InkDx.Length; i++)
            inkSum += r.AtMax(tx + a.InkDx[i], ty + a.InkDy[i]);
        for (int i = 0; i < a.ZeroDx.Length; i++)
            zeroSum += 255 - r.AtMax(tx + a.ZeroDx[i], ty + a.ZeroDy[i]);
        ink = inkSum / (255f * a.InkDx.Length);
        zero = zeroSum / (255f * a.ZeroDx.Length);
        return 0.65f * ink + 0.35f * zero;
    }

    static bool FindAtBase(LabelPatch original, Frame current, List<Anchor> anchors, int offX, int offY,
        int searchX, int searchY, ref InkGrid? origGrid, out LabelPatch patch)
    {
        patch = null!;
        int bw = original.Box.Width, bh = original.Box.Height;
        var response = BuildResponse(original, current, offX, offY, searchX, searchY);
        if (response is null) return false;

        double baseCx = original.Box.Left + bw / 2.0, baseCy = original.Box.Top + bh / 2.0;
        double hw = bw / 2.0, hh = bh / 2.0;
        double cx = baseCx + offX, cy = baseCy + offY;
        var place = new Place(baseCx, baseCy, hw, hh, cx, cy);
        float norm = searchX * searchX + searchY * searchY;
        var matches = new List<Match>(anchors.Count);

        for (int i = 0; i < anchors.Count; i++)
        {
            var a = anchors[i];
            int ancX = a.Cx + offX, ancY = a.Cy + offY;
            float best = float.NegativeInfinity, ink = 0, zero = 0;
            int bx = 0, by = 0;
            for (int oy = -searchY; oy <= searchY; oy += 2)
                for (int ox = -searchX; ox <= searchX; ox += 2)
                {
                    float s = AnchorScore(response, a, ancX + ox, ancY + oy, out _, out _)
                        - (ox * ox + oy * oy) * (1e-6f / norm);
                    if (s > best) { best = s; bx = ox; by = oy; }
                }
            float final = float.NegativeInfinity;
            int fx = bx, fy = by;
            for (int oy = Math.Max(-searchY, by - 2); oy <= Math.Min(searchY, by + 2); oy++)
                for (int ox = Math.Max(-searchX, bx - 2); ox <= Math.Min(searchX, bx + 2); ox++)
                {
                    float s = AnchorScore(response, a, ancX + ox, ancY + oy, out float ai, out float az)
                        - (ox * ox + oy * oy) * (1e-6f / norm);
                    if (s > final) { final = s; fx = ox; fy = oy; ink = ai; zero = az; }
                }
            if (final < MinAnchorScore || ink < 0.50f || zero < 0.62f) continue;
            matches.Add(new Match((a.Cx - baseCx) / hw, (a.Cy - baseCy) / hh,
                (a.Cx + offX + fx - cx) / hw, (a.Cy + offY + fy - cy) / hh, final));
        }
        if (matches.Count < 3) return false;

        var ms = matches.ToArray();
        if (!FitModels(ms, hw, hh, out var primary, out var secondary, out bool hasSecondary)) return false;
        origGrid ??= InkGrid.Build(original.Box, original.Mask);
        if (TryModel(original, current, primary, place, origGrid, out patch)) return true;
        if (hasSecondary && TryModel(original, current, secondary, place, origGrid, out patch)) return true;
        patch = null!;
        return false;
    }

    static bool FitModels(Match[] ms, double hw, double hh, out Model primary, out Model secondary, out bool hasSecondary)
    {
        primary = default; secondary = default; hasSecondary = false;
        int m = ms.Length;

        Model hModel = default; bool hasH = false;
        double hRms = double.MaxValue, hScore = 0;
        if (m >= 4)
        {
            int hCount = 0;
            Span<int> pick = stackalloc int[8];
            for (int a = 0; a < m - 3; a++)
                for (int b = a + 1; b < m - 2; b++)
                    for (int c = b + 1; c < m - 1; c++)
                        for (int d = c + 1; d < m; d++)
                        {
                            pick[0] = a; pick[1] = b; pick[2] = c; pick[3] = d;
                            if (!SolveFit(ms, pick, 4, false, 2e-4, 2e-3, out var cand)) continue;
                            if (!CollectInliers(ms, cand, hw, hh, FitTolerance, true, Span<int>.Empty,
                                    out int count, out double rms, out double score, out _)) continue;
                            bool better = !hasH || count > hCount ||
                                (count == hCount && rms < hRms - 0.08) ||
                                (count == hCount && Math.Abs(rms - hRms) <= 0.08 && score > hScore);
                            if (!better) continue;
                            hasH = true; hModel = cand; hCount = count; hRms = rms; hScore = score;
                        }
            if (hasH)
            {
                Span<int> inl = stackalloc int[m];
                if (CollectInliers(ms, hModel, hw, hh, FitTolerance, true, inl,
                        out int cnt, out _, out _, out _) && cnt >= 4 &&
                    SolveFit(ms, inl, cnt, false, 5e-4, 8e-3, out var refit) &&
                    CollectInliers(ms, refit, hw, hh, FitTolerance, true, Span<int>.Empty,
                        out int rc, out double rr, out double rs, out double rm) &&
                    rc >= cnt && rm <= FitTolerance * 1.3 && rr <= hRms + 0.3)
                { hModel = refit; hCount = rc; hRms = rr; hScore = rs; }
            }
        }

        Model aModel = default; bool hasA = false;
        double aRms = double.MaxValue, aScore = 0;
        if (m >= 3)
        {
            int aCount = 0;
            Span<int> pick = stackalloc int[8];
            for (int a = 0; a < m - 2; a++)
                for (int b = a + 1; b < m - 1; b++)
                    for (int c = b + 1; c < m; c++)
                    {
                        pick[0] = a; pick[1] = b; pick[2] = c;
                        if (!SolveFit(ms, pick, 3, true, 5e-4, 0, out var cand)) continue;
                        if (!CollectInliers(ms, cand, hw, hh, FitTolerance, true, Span<int>.Empty,
                                out int count, out double rms, out double score, out _)) continue;
                        bool better = !hasA || count > aCount ||
                            (count == aCount && rms < aRms - 0.08) ||
                            (count == aCount && Math.Abs(rms - aRms) <= 0.08 && score > aScore);
                        if (!better) continue;
                        hasA = true; aModel = cand; aCount = count; aRms = rms; aScore = score;
                    }
            if (hasA)
            {
                Span<int> inl = stackalloc int[m];
                if (CollectInliers(ms, aModel, hw, hh, FitTolerance, true, inl,
                        out int cnt, out _, out _, out _) && cnt >= 3 &&
                    SolveFit(ms, inl, cnt, true, 1e-3, 0, out var refit) &&
                    CollectInliers(ms, refit, hw, hh, FitTolerance, true, Span<int>.Empty,
                        out int rc, out double rr, out double rs, out double rm) &&
                    rc >= cnt && rm <= FitTolerance * 1.3 && rr <= aRms + 0.3)
                { aModel = refit; aCount = rc; aRms = rr; aScore = rs; }
            }
        }

        if (hasH)
        {
            primary = hModel;
            if (hasA) { secondary = aModel; hasSecondary = true; }
            return true;
        }
        if (hasA) { primary = aModel; return true; }
        return false;
    }

    static double Residual(in Model md, in Match m, double hw, double hh)
    {
        if (!md.Map(m.U, m.V, out double u, out double v)) return double.MaxValue;
        double dx = (u - m.TU) * hw, dy = (v - m.TV) * hh;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    static bool CollectInliers(Match[] ms, in Model md, double hw, double hh, double tol, bool requireRows,
        Span<int> idxOut, out int count, out double rms, out double score, out double maxErr)
    {
        count = 0; score = 0; maxErr = 0;
        double sumSq = 0, minU = 9, maxU = -9, minV = 9, maxV = -9;
        for (int i = 0; i < ms.Length; i++)
        {
            double e = Residual(md, ms[i], hw, hh);
            if (e > tol) continue;
            if (count < idxOut.Length) idxOut[count] = i;
            count++; sumSq += e * e; score += ms[i].Score;
            if (e > maxErr) maxErr = e;
            if (ms[i].U < minU) minU = ms[i].U;
            if (ms[i].U > maxU) maxU = ms[i].U;
            if (ms[i].V < minV) minV = ms[i].V;
            if (ms[i].V > maxV) maxV = ms[i].V;
        }
        rms = count > 0 ? Math.Sqrt(sumSq / count) : double.MaxValue;
        return count > 0 && minU < -0.25 && maxU > 0.25 && (!requireRows || (minV < -0.12 && maxV > 0.12));
    }

    static bool SolveFit(Match[] ms, ReadOnlySpan<int> idx, int count, bool affine,
        double linearRidge, double perspRidge, out Model model)
    {
        model = default;
        int n = affine ? 6 : 8;
        Span<double> A = stackalloc double[64];
        Span<double> rhs = stackalloc double[8];
        Span<double> x = stackalloc double[8];
        Span<double> r1 = stackalloc double[8];
        Span<double> r2 = stackalloc double[8];
        A.Clear(); rhs.Clear(); x.Clear();
        for (int k = 0; k < count; k++)
        {
            var q = ms[idx[k]];
            r1.Clear(); r2.Clear();
            r1[0] = q.U; r1[1] = q.V; r1[2] = 1;
            r2[3] = q.U; r2[4] = q.V; r2[5] = 1;
            if (!affine)
            {
                r1[6] = -q.U * q.TU; r1[7] = -q.V * q.TU;
                r2[6] = -q.U * q.TV; r2[7] = -q.V * q.TV;
            }
            for (int i = 0; i < n; i++)
            {
                rhs[i] += r1[i] * q.TU + r2[i] * q.TV;
                for (int j = 0; j < n; j++) A[i * n + j] += r1[i] * r1[j] + r2[i] * r2[j];
            }
        }
        for (int i = 0; i < n; i++)
        {
            double prior = i == 0 || i == 4 ? 1.0 : 0.0;
            double lam = i >= 6 ? perspRidge : linearRidge;
            A[i * n + i] += lam;
            rhs[i] += lam * prior;
        }
        if (!Gauss(A, rhs, x, n)) return false;
        for (int i = 0; i < n; i++) if (!double.IsFinite(x[i])) return false;
        model = affine
            ? new Model(x[0], x[1], x[2], x[3], x[4], x[5], 0, 0)
            : new Model(x[0], x[1], x[2], x[3], x[4], x[5], x[6], x[7]);
        return model.IsSane();
    }

    static bool Gauss(Span<double> A, Span<double> b, Span<double> x, int n)
    {
        for (int col = 0; col < n; col++)
        {
            int piv = col;
            double best = Math.Abs(A[col * n + col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(A[r * n + col]);
                if (v > best) { best = v; piv = r; }
            }
            if (!(best > 1e-11)) return false;
            if (piv != col)
            {
                for (int c = col; c < n; c++)
                {
                    double t = A[col * n + c]; A[col * n + c] = A[piv * n + c]; A[piv * n + c] = t;
                }
                double tb = b[col]; b[col] = b[piv]; b[piv] = tb;
            }
            double diag = A[col * n + col];
            for (int r = col + 1; r < n; r++)
            {
                double factor = A[r * n + col] / diag;
                if (factor == 0) continue;
                A[r * n + col] = 0;
                for (int c = col + 1; c < n; c++) A[r * n + c] -= factor * A[col * n + c];
                b[r] -= factor * b[col];
            }
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double s = b[i];
            for (int j = i + 1; j < n; j++) s -= A[i * n + j] * x[j];
            x[i] = s / A[i * n + i];
            if (!double.IsFinite(x[i])) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Round(double v) => (int)Math.Floor(v + 0.5);

    static bool MapPoint(in Model md, in Place p, double x, double y, out double tx, out double ty)
    {
        double u = (x - p.BaseCx) / p.Hw, v = (y - p.BaseCy) / p.Hh;
        if (!md.Map(u, v, out double U, out double V)) { tx = ty = 0; return false; }
        tx = p.Cx + p.Hw * U; ty = p.Cy + p.Hh * V;
        return double.IsFinite(tx) && double.IsFinite(ty);
    }

    static bool TryModel(LabelPatch original, Frame current, in Model model, in Place p, InkGrid origGrid,
        out LabelPatch result)
    {
        result = null!;
        var box = original.Box;
        int bw = box.Width, bh = box.Height;
        if (!MapPoint(model, p, box.Left, box.Top, out double tlx, out double tly) ||
            !MapPoint(model, p, box.Right, box.Top, out double trx, out double try_) ||
            !MapPoint(model, p, box.Right, box.Bottom, out double brx, out double bry) ||
            !MapPoint(model, p, box.Left, box.Bottom, out double blx, out double bly)) return false;

        // The mapped ink box must still be a modest, non-mirrored deformation.
        double topLen = Math.Sqrt((trx - tlx) * (trx - tlx) + (try_ - tly) * (try_ - tly));
        double botLen = Math.Sqrt((brx - blx) * (brx - blx) + (bry - bly) * (bry - bly));
        double leftLen = Math.Sqrt((blx - tlx) * (blx - tlx) + (bly - tly) * (bly - tly));
        double rightLen = Math.Sqrt((brx - trx) * (brx - trx) + (bry - try_) * (bry - try_));
        if (!(topLen >= bw * 0.62 && topLen <= bw * 1.55 && botLen >= bw * 0.62 && botLen <= bw * 1.55) ||
            !(leftLen >= bh * 0.62 && leftLen <= bh * 1.62 && rightLen >= bh * 0.62 && rightLen <= bh * 1.62))
            return false;
        double hRatio = leftLen / rightLen;
        if (!(hRatio >= 0.64 && hRatio <= 1.56)) return false;
        if ((trx - tlx) * (bly - tly) - (try_ - tly) * (blx - tlx) <= 0) return false;

        double minX = Math.Min(Math.Min(tlx, trx), Math.Min(brx, blx));
        double maxX = Math.Max(Math.Max(tlx, trx), Math.Max(brx, blx));
        double minY = Math.Min(Math.Min(tly, try_), Math.Min(bry, bly));
        double maxY = Math.Max(Math.Max(tly, try_), Math.Max(bry, bly));
        int margin = Math.Clamp(4 + Math.Max(bw, bh) / 45, 4, 9);
        int left = Math.Max(0, (int)Math.Floor(minX) - margin);
        int top = Math.Max(0, (int)Math.Floor(minY) - margin);
        int right = Math.Min(current.W, (int)Math.Ceiling(maxX) + margin);
        int bottom = Math.Min(current.H, (int)Math.Ceiling(maxY) + margin);
        int aw = right - left, ah = bottom - top;
        if (aw < 5 || ah < 6 || aw > 1300 || ah > 180) return false;

        var candidate = LabelPatch.Extract(current, Rectangle.FromLTRB(left, top, right, bottom), original.Text, false);
        if (candidate is null || candidate.Mask.Length < 16) return false;
        int fg = original.Foreground.ToArgb() & 0xffffff;
        if (Frame.Diff(fg, candidate.Foreground.ToArgb() & 0xffffff) > 72) return false;
        double countRatio = candidate.Mask.Length / (double)original.Mask.Length;
        if (countRatio < 0.45 || countRatio > 2.0) return false;

        if (!Validate(original, current, candidate, model, p, origGrid, fg)) return false;

        var relocated = candidate with
        {
            Text = original.Text,
            Bold = original.Bold,
            FontHint = original.FontHint,
            Layout = original.Layout,
            Plane = null
        };
        result = relocated.WithPlane(current);
        return true;
    }

    static bool Validate(LabelPatch original, Frame current, LabelPatch candidate, in Model model, in Place p,
        InkGrid origGrid, int fg)
    {
        var ob = original.Box; var cb = candidate.Box;
        int bw = ob.Width;
        if (!model.TryInvert(out var inverse)) return false;
        var candGrid = InkGrid.Build(cb, candidate.Mask);

        Span<int> fTotal = stackalloc int[Bins];
        Span<int> fShape = stackalloc int[Bins];
        Span<int> fColor = stackalloc int[Bins];
        Span<int> bTotal = stackalloc int[Bins];
        Span<int> bShape = stackalloc int[Bins];
        Span<int> bColor = stackalloc int[Bins];
        fTotal.Clear(); fShape.Clear(); fColor.Clear();
        bTotal.Clear(); bShape.Clear(); bColor.Clear();
        int fTotalAll = 0, fShapeAll = 0, fColorAll = 0;
        int bTotalAll = 0, bShapeAll = 0, bColorAll = 0;

        // Forward: original ink must land on candidate ink of consistent colour
        // and contrast, in substantial amounts in every part of the line.
        int step = Math.Max(1, (original.Mask.Length + 719) / 720);
        for (int i = 0; i < original.Mask.Length; i += step)
        {
            var m = original.Mask[i];
            int bin = Math.Clamp((m.X - ob.Left) * Bins / bw, 0, Bins - 1);
            fTotal[bin]++; fTotalAll++;
            if (!MapPoint(model, p, m.X, m.Y, out double tx, out double ty)) continue;
            int qx = Round(tx), qy = Round(ty);
            if (!candGrid.Lookup(qx, qy, out int ci)) continue;
            fShape[bin]++; fShapeAll++;
            var cm = candidate.Mask[ci];
            int actual = current.Pixels[cm.Y * current.W + cm.X] & 0xffffff;
            if (ColorOk(actual, cm.Background & 0xffffff, fg, m.Background & 0xffffff))
            { fColor[bin]++; fColorAll++; }
        }

        // Backward: every candidate ink pixel must be explained by original ink.
        // This rejects extra strokes, changed glyphs, and partial overlaps that
        // merely contain the old word somewhere inside a longer line.
        step = Math.Max(1, (candidate.Mask.Length + 719) / 720);
        for (int i = 0; i < candidate.Mask.Length; i += step)
        {
            var m = candidate.Mask[i];
            int bin = Math.Clamp((m.X - cb.Left) * Bins / cb.Width, 0, Bins - 1);
            bTotal[bin]++; bTotalAll++;
            double U = (m.X - p.Cx) / p.Hw, V = (m.Y - p.Cy) / p.Hh;
            if (!inverse.Map(U, V, out double u, out double v)) continue;
            int ix = Round(p.BaseCx + p.Hw * u), iy = Round(p.BaseCy + p.Hh * v);
            if (!origGrid.Lookup(ix, iy, out int oi)) continue;
            bShape[bin]++; bShapeAll++;
            var om = original.Mask[oi];
            int actual = current.Pixels[m.Y * current.W + m.X] & 0xffffff;
            if (ColorOk(actual, m.Background & 0xffffff, fg, om.Background & 0xffffff))
            { bColor[bin]++; bColorAll++; }
        }

        if (fTotalAll < 24 || bTotalAll < 24) return false;
        if (fShapeAll * 100 < fTotalAll * 90 || bShapeAll * 100 < bTotalAll * 90) return false;
        if (fColorAll * 100 < fTotalAll * 80 || bColorAll * 100 < bTotalAll * 80) return false;
        for (int i = 0; i < Bins; i++)
        {
            if (fTotal[i] >= 6 &&
                (fShape[i] * 100 < fTotal[i] * 80 || fColor[i] * 100 < fTotal[i] * 64)) return false;
            if (bTotal[i] >= 6 &&
                (bShape[i] * 100 < bTotal[i] * 80 || bColor[i] * 100 < bTotal[i] * 64)) return false;
        }
        return true;
    }

    static bool ColorOk(int actual, int actualBg, int refFg, int refBg)
    {
        int er = (refFg & 255) - (refBg & 255);
        int eg = ((refFg >> 8) & 255) - ((refBg >> 8) & 255);
        int eb = ((refFg >> 16) & 255) - ((refBg >> 16) & 255);
        int ar = (actual & 255) - (actualBg & 255);
        int ag = ((actual >> 8) & 255) - ((actualBg >> 8) & 255);
        int ab = ((actual >> 16) & 255) - ((actualBg >> 16) & 255);
        int magE = Math.Max(Math.Abs(er), Math.Max(Math.Abs(eg), Math.Abs(eb)));
        int magA = Math.Max(Math.Abs(ar), Math.Max(Math.Abs(ag), Math.Abs(ab)));
        int rawTol = Math.Clamp(magE / 2, 36, 84);
        if (magA >= 16 && Frame.Diff(actual, refFg) <= rawTol) return true;
        if (magE < 24 || magA < 22) return false;
        long dot = (long)er * ar + (long)eg * ag + (long)eb * ab;
        long lenE = (long)er * er + (long)eg * eg + (long)eb * eb;
        long lenA = (long)ar * ar + (long)ag * ag + (long)ab * ab;
        return dot > 0 && lenA > 0 && dot * dot * 100 >= lenE * lenA * 36;
    }
}
