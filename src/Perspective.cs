using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalLens;

// ============================================================================
// Perspective.cs — fast, local, dependency-free perspective support.
//
// SCOPE
//   Only estimates a line quad from the ORIGINAL frame and warps an already
//   rendered TRANSLATED transparent bitmap onto that quad. It does not OCR,
//   capture, translate, track, or modify any other file. Everything is local,
//   deterministic, in-memory and bounded in cost.
//
// EXACT API (namespace LocalLens, all members on internal static class Perspective)
//
//   PerspectiveEstimate Estimate(Frame frame, Rectangle lineBox)
//       lineBox: detected text line in physical pixels of the original frame
//                (OCR text-line rect or UIA label rect; clipped to the frame).
//       Returns a value; never null, never throws for a valid frame.
//       Confident == true only for a well-supported, clearly non-horizontal
//       perspective quad. On any rejection Quad is default and Reason says why.
//
//   PerspectiveEstimate Estimate(Bitmap original, Rectangle lineBox)
//       Convenience wrapper: copies the whole bitmap into a Frame (O(W*H)).
//       Prefer the Frame overload when a Frame already exists.
//
//   Bitmap? Warp(Bitmap source, PerspectiveQuad quad, out Point location,
//                Rectangle clip = default)
//   Bitmap? Warp(Bitmap source, Rectangle sourceRegion, PerspectiveQuad quad,
//                out Point location, Rectangle clip = default)
//       Maps the whole source (or sourceRegion inside a larger layer, e.g. the
//       full transparent canvas with the translated patch already painted in
//       it) onto quad.TopLeft/TopRight/BottomRight/BottomLeft in order.
//       Returns a new Format32bppPArgb bitmap cropped to the quad's pixel
//       bounds (optionally intersected with clip) and sets location to that
//       bitmap's top-left corner in destination/original-frame coordinates.
//       Pixels outside the quad are transparent (alpha 0); quad edges are
//       antialiased with 2x2 coverage; inside the quad the source is sampled
//       with bilinear interpolation. Premultiplied alpha is interpolated
//       correctly, so transparent/soft edges do not bleed dark fringes.
//       Returns null when the source region or the clip leaves nothing to draw.
//       Throws ArgumentNullException for a null source, ArgumentException for a
//       non-convex/non-finite/degenerate quad or out-of-range coordinates,
//       InvalidOperationException when the clipped output exceeds
//       Perspective.MaxWarpPixels (4,000,000 px) before allocation.
//       clip: optional Rectangle in destination coordinates with positive
//       width/height; Rectangle.Empty (default) means unclipped.
//       sourceRegion: optional sub-rectangle of source to use as the texture
//       (clipped to source bounds).
//
//   bool WarpInto(Graphics graphics, Bitmap source, PerspectiveQuad quad,
//                 Rectangle clip = default)
//   bool WarpInto(Graphics graphics, Bitmap source, Rectangle sourceRegion,
//                 PerspectiveQuad quad, Rectangle clip = default)
//       Warps and draws the result onto graphics 1:1 at its location using
//       SourceOver, restoring the Graphics state afterwards. Returns false
//       when nothing was drawn. Same validation/limits as Warp.
//
//   bool SelfTest(out string report)   /   string SelfTest()
//       Pure synthetic in-memory selftest (no files, network, capture, or user
//       data). Covers horizontal-UI rejection, blank/noise rejection, three
//       perspective round-trips, quad inversion, identity bilinear warp,
//       fractional bilinear sampling, rotated quad with transparent outside
//       and AA edges, sourceRegion overload, and clip. Returns true when all
//       checks pass and writes PASS/FAIL lines to report.
//
// RESULT TYPES
//   PerspectiveQuad(PointF TopLeft, PointF TopRight, PointF BottomRight,
//                   PointF BottomLeft) — y grows downward, same coordinates as
//       the original frame. Helpers: FromRectangle(RectangleF), Corners,
//       Bounds, IsWellFormed (finite + strictly convex).
//   PerspectiveEstimate(Confident, Reason, Confidence, Quad, LineBox,
//       TopSlope, BottomSlope, BaselineTiltDegrees, HeightChange, InkColumns,
//       TopSupport, BottomSupport, TopResidual, BottomResidual)
//       Reason is one of: "ok", "too-small", "too-large", "background",
//       "no-ink", "sparse-ink", "fit-failed", "degenerate", "extreme",
//       "horizontal", "low-confidence".
//       Confidence is in [0,1] and is naturally low (well under 0.5) for
//       horizontal/weakly tilted lines.
//
// ESTIMATION (conservative, bounded)
//   - Background: dominant colour of the 2 px ring around lineBox; rejects a
//     busy/photo-like background when fewer than 55% of ring pixels agree.
//   - Per sampled column group (at most 1024 groups, whole box read once):
//     topmost and bottommost ink pixel vs. background.
//   - Baseline: dense robust RANSAC line through the ink-bottom points over at
//     most 40 evenly spaced columns (<= 780 pairs), densest two-ended group
//     wins (descenders below it and partial columns above it are ignored),
//     refined through touching inliers by two least-squares passes.
//   - Top envelope core: under perspective the cap/ascender height above the
//     baseline is linear in x. It is estimated as the upper envelope of block
//     maxima (<= 12 x-blocks, <= 66 pairs); blocks without tall glyphs fall
//     below and are ignored. Columns reaching >= 86% of that local tall height
//     are caps/ascenders; up to 36 of them seed a Theil-Sen line (<= 630 pairs)
//     refined by two least-squares passes inside a band of +-max(2 px, 12% of
//     local tall height).
//   - Outward extensions (tallest ascender tips or accents above the core,
//     descenders below the baseline) are measured as fractions of the local
//     baseline-to-core height. A line at a constant fraction between the top
//     and bottom edges concurs at the same vanishing point, so the final top
//     and bottom edges stay straight and scale with perspective; extensions
//     above 70% / 55% of that height reject the line as degenerate.
//   - The quad spans lineBox.Left..lineBox.Right horizontally; its top/bottom
//     edges are the final envelope lines evaluated at those x positions.
//   - Rejects normal horizontal UI: requires tilt >= 2 degrees OR relative
//     height change >= 12% across the line, plus Confidence >= 0.50, convex
//     non-degenerate quad, positive heights within 0.25x..2x box height,
//     height ratio <= 6 and slope <= tan(50 degrees). Confidence is scaled
//     down when the top edge is backed by ink over a small part of the line
//     (extrapolated corners). Flat UI normally ends as "horizontal"; if a
//     glyph-height difference tilts an extrapolated top edge it still ends as
//     "low-confidence" (well under 0.50) and is never accepted.
//   Typical cost: a few thousand pixel reads + <= 1.6M simple comparisons +
//   <= 780 + 630 RANSAC/Theil-Sen pairs + <= 12 block maxima for Estimate;
//   O(quad bounding box) with one bilinear lookup per pixel for Warp.
//
// INTEGRATION SKETCH (for the caller; intentionally not wired here)
//   var est = Perspective.Estimate(frame, lineBox);
//   if (est.Confident) {
//       // Render translated patch into a transparent layer at its normal place,
//       // e.g. (sourcePatch with { Text = translation }).Paint(scratch, 0);
//       // then map the patch's rectangle (or the whole scratch) onto est.Quad:
//       using var warped = Perspective.Warp(scratch, patchRect, est.Quad, out var at);
//       if (warped != null) { g.DrawImageUnscaled(warped, at.X, at.Y); }
//   }
//   else { /* keep the existing axis-aligned path; est.Reason tells why */ }
// ============================================================================

// Quadrilateral in original-frame / destination pixel coordinates, ordered
// TopLeft -> TopRight -> BottomRight -> BottomLeft (y grows downward).
internal readonly record struct PerspectiveQuad(PointF TopLeft, PointF TopRight, PointF BottomRight, PointF BottomLeft)
{
    public static PerspectiveQuad FromRectangle(RectangleF r) =>
        new(new PointF(r.Left, r.Top), new PointF(r.Right, r.Top), new PointF(r.Right, r.Bottom), new PointF(r.Left, r.Bottom));

    public PointF[] Corners => new[] { TopLeft, TopRight, BottomRight, BottomLeft };

    public RectangleF Bounds
    {
        get
        {
            float minX = Math.Min(Math.Min(TopLeft.X, TopRight.X), Math.Min(BottomRight.X, BottomLeft.X));
            float minY = Math.Min(Math.Min(TopLeft.Y, TopRight.Y), Math.Min(BottomRight.Y, BottomLeft.Y));
            float maxX = Math.Max(Math.Max(TopLeft.X, TopRight.X), Math.Max(BottomRight.X, BottomLeft.X));
            float maxY = Math.Max(Math.Max(TopLeft.Y, TopRight.Y), Math.Max(BottomRight.Y, BottomLeft.Y));
            return new RectangleF(minX, minY, maxX - minX, maxY - minY);
        }
    }

    // Finite corners, no self-intersection and strictly convex (all four edge
    // cross products share the same sign). Any cyclic orientation is accepted.
    public bool IsWellFormed
    {
        get
        {
            if (!float.IsFinite(TopLeft.X) || !float.IsFinite(TopLeft.Y) ||
                !float.IsFinite(TopRight.X) || !float.IsFinite(TopRight.Y) ||
                !float.IsFinite(BottomRight.X) || !float.IsFinite(BottomRight.Y) ||
                !float.IsFinite(BottomLeft.X) || !float.IsFinite(BottomLeft.Y)) return false;
            double c1 = Cross(TopLeft, TopRight, BottomRight);
            double c2 = Cross(TopRight, BottomRight, BottomLeft);
            double c3 = Cross(BottomRight, BottomLeft, TopLeft);
            double c4 = Cross(BottomLeft, TopLeft, TopRight);
            const double Eps = 1e-4;
            bool positive = c1 > Eps && c2 > Eps && c3 > Eps && c4 > Eps;
            bool negative = c1 < -Eps && c2 < -Eps && c3 < -Eps && c4 < -Eps;
            return positive || negative;
        }
    }

    static double Cross(PointF a, PointF b, PointF c) =>
        ((double)b.X - a.X) * ((double)c.Y - b.Y) - ((double)b.Y - a.Y) * ((double)c.X - b.X);
}

// Immutable result of Perspective.Estimate. Quad is default unless Confident.
internal readonly record struct PerspectiveEstimate(
    bool Confident,
    string Reason,
    double Confidence,
    PerspectiveQuad Quad,
    Rectangle LineBox,
    float TopSlope,
    float BottomSlope,
    float BaselineTiltDegrees,
    float HeightChange,
    int InkColumns,
    int TopSupport,
    int BottomSupport,
    float TopResidual,
    float BottomResidual);

internal static class Perspective
{
    // ---- Public limits / thresholds (stable, documented) --------------------
    public const int MinLineWidth = 24, MinLineHeight = 8;
    public const int MaxLineWidth = 2048, MaxLineHeight = 384;
    public const int MaxScanColumns = 1024;
    public const int MaxWarpPixels = 4_000_000;
    public const float MinTiltDegrees = 2.0f;
    public const float MinHeightChange = 0.12f;
    public const float MaxTiltDegrees = 50f;
    public const float MaxHeightRatio = 6f;
    public const double MinConfidence = 0.50;

    // ---- Internal tuning ----------------------------------------------------
    const double MaxEnvelopeSlope = 1.20;          // ~50.2 degrees, per envelope line
    const double MinSupportFraction = 0.06;        // support may be a thin group of tall stems
    const double TallFraction = 0.86;              // column is tall when >= 86% of local tall height
    const double TallBandFraction = 0.12;          // cap/ascender inlier band around the tall core line
    const double MaxFringeUp = 0.70;               // outward top extension cap (fraction of baseline-to-core height)
    const double MaxFringeDown = 0.55;             // descender extension cap (fraction of baseline-to-core height)
    const double BackgroundCoherence = 0.55;
    const int BackgroundTolerance = 28;

    // ========================================================================
    // ESTIMATION
    // ========================================================================

    // Convenience overload: copies the whole bitmap once (O(W*H)). Prefer the
    // Frame overload when the caller already owns a Frame of the original image.
    public static PerspectiveEstimate Estimate(Bitmap original, Rectangle lineBox)
    {
        if (original == null) throw new ArgumentNullException(nameof(original));
        return Estimate(new Frame(original), lineBox);
    }

    // Estimates the text-line quadrilateral from ink top/bottom envelopes in
    // the original frame. See the file header for the contract and Reason codes.
    public static PerspectiveEstimate Estimate(Frame frame, Rectangle lineBox)
    {
        if (frame == null) throw new ArgumentNullException(nameof(frame));
        var box = Rectangle.Intersect(lineBox, new Rectangle(0, 0, frame.W, frame.H));
        if (box.Width < MinLineWidth || box.Height < MinLineHeight) return Make(false, "too-small", 0, default, box);
        if (box.Width > MaxLineWidth || box.Height > MaxLineHeight) return Make(false, "too-large", 0, default, box);

        // --- 1. Background: dominant colour of the 2 px ring around the box.
        const int Ring = 2;
        var outer = Rectangle.FromLTRB(Math.Max(0, box.Left - Ring), Math.Max(0, box.Top - Ring),
            Math.Min(frame.W, box.Right + Ring), Math.Min(frame.H, box.Bottom + Ring));
        var hist = new int[4096];
        var sumR = new int[4096];
        var sumG = new int[4096];
        var sumB = new int[4096];
        int ringCount = 0;
        for (int y = outer.Top; y < outer.Bottom; y++)
        {
            for (int x = outer.Left; x < outer.Right; x++)
            {
                if (box.Contains(x, y)) continue;
                int c = frame.At(x, y), r = c & 255, g = (c >> 8) & 255, b = (c >> 16) & 255;
                int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                hist[key]++; sumR[key] += r; sumG[key] += g; sumB[key] += b; ringCount++;
            }
        }
        if (ringCount == 0) return Make(false, "background", 0, default, box);
        int best = 0;
        for (int i = 1; i < 4096; i++) if (hist[i] > hist[best]) best = i;
        int modeCount = hist[best];
        if (modeCount == 0) return Make(false, "background", 0, default, box);
        int bg = (sumR[best] / modeCount) | ((sumG[best] / modeCount) << 8) | ((sumB[best] / modeCount) << 16);

        var diffHist = new int[256];
        int near = 0;
        for (int y = outer.Top; y < outer.Bottom; y++)
        {
            for (int x = outer.Left; x < outer.Right; x++)
            {
                if (box.Contains(x, y)) continue;
                int d = Frame.Diff(frame.At(x, y), bg);
                diffHist[d]++;
                if (d <= BackgroundTolerance) near++;
            }
        }
        if (near < ringCount * BackgroundCoherence) return Make(false, "background", 0, default, box);
        int p90 = Percentile(diffHist, ringCount, 0.90);
        int inkThreshold = Math.Clamp(p90 + 20, 32, 96);

        // --- 2. Per sampled column group: topmost and bottommost ink pixels.
        // The whole box is read at most once (<= MaxLineWidth * MaxLineHeight).
        int step = Math.Max(1, (box.Width + MaxScanColumns - 1) / MaxScanColumns);
        int expected = (box.Width + step - 1) / step;
        var xs = new int[expected];
        var tops = new int[expected];
        var bots = new int[expected];
        int n = 0;
        for (int x0 = box.Left; x0 < box.Right; x0 += step)
        {
            int x1 = Math.Min(box.Right, x0 + step);
            int top = -1, bottom = -1;
            for (int x = x0; x < x1; x++)
            {
                for (int y = box.Top; y < box.Bottom; y++)
                {
                    if (Frame.Diff(frame.At(x, y), bg) < inkThreshold) continue;
                    if (top < 0 || y < top) top = y;
                    if (y > bottom) bottom = y;
                }
            }
            if (top < 0) continue;
            xs[n] = x0; tops[n] = top; bots[n] = bottom; n++;
        }
        if (n == 0) return Make(false, "no-ink", 0, default, box);
        int coordSpan = xs[n - 1] - xs[0];
        if (n < 10 || n * 100 < expected * 25 || (coordSpan + step) * 100 < box.Width * 55)
            return Make(false, "sparse-ink", 0, default, box, inkColumns: n);

        var heights = new int[n];
        for (int i = 0; i < n; i++) heights[i] = bots[i] - tops[i] + 1;
        Array.Sort(heights);
        double medianHeight = heights[n / 2];
        double tol = Math.Clamp(1.25 + 0.03 * medianHeight, 1.5, 2.75);
        double xMid = (box.Left + box.Right) * 0.5;
        int minSupport = Math.Max(3, (int)Math.Ceiling(n * MinSupportFraction));

        // --- 3. Dense baseline line from the ink-bottom points. Descender
        // columns lie below it and partial edge columns above it; neither moves
        // the line because the densest consistent group wins.
        if (!FitDenseLine(xs, bots, n, xMid, coordSpan, tol, minSupport,
                out var baseline, out int baselineSupport, out float baselineRms))
            return Make(false, "fit-failed", 0, default, box, inkColumns: n);

        // --- 4. Top envelope core: Theil-Sen + least squares through the columns
        // whose ink reaches the local cap/ascender height (see FitTopEnvelope).
        // x-height rows are ignored, so the top edge follows tall glyphs even
        // when their stems are few and their height varies across the line.
        if (!FitTopEnvelope(xs, tops, n, xMid, coordSpan, baseline, tol, minSupport, out var topCore))
            return Make(false, "fit-failed", 0, default, box, inkColumns: n,
                bottomSupport: baselineSupport, bottomResidual: baselineRms);

        // --- 5. Outward extensions as fractions of the local core height, so
        // perspective scaling of cap height and descender depth is preserved.
        // Lines at a constant fraction between the top and bottom edges concur
        // at the same vanishing point, hence a linear combination of two lines
        // is again a straight line and the quad edges stay straight.
        double maxEps = 0, maxDelta = 0, sumH0 = 0;
        for (int i = 0; i < n; i++)
        {
            double topAt = topCore.Eval(xs[i], xMid), baseAt = baseline.Eval(xs[i], xMid);
            double h0 = baseAt - topAt;
            if (!(h0 >= 2.0) || !double.IsFinite(h0))
                return Make(false, "degenerate", 0, default, box, inkColumns: n,
                    bottomSupport: baselineSupport, bottomResidual: baselineRms);
            sumH0 += h0;
            double up = (topAt - tops[i]) / h0;
            if (up > maxEps) maxEps = up;
            double down = (bots[i] - baseAt) / h0;
            if (down > maxDelta) maxDelta = down;
        }
        if (maxEps > MaxFringeUp || maxDelta > MaxFringeDown)
            return Make(false, "degenerate", 0, default, box, inkColumns: n,
                bottomSupport: baselineSupport, bottomResidual: baselineRms);
        double eps = Math.Max(0.0, maxEps), delta = Math.Max(0.0, maxDelta);
        double meanH0 = sumH0 / n;
        // top(x) = (1 + eps) * topCore(x) - eps * baseline(x)
        // h1(x)  = baseline(x) - top(x) = (1 + eps) * (baseline(x) - topCore(x))
        // bot(x) = baseline(x) + delta * h1(x)
        EnvelopeLine topLine = Combine(topCore, baseline, 1.0 + eps, -eps);
        EnvelopeLine h1Line = Combine(baseline, topCore, 1.0 + eps, -(1.0 + eps));
        EnvelopeLine botLine = Combine(baseline, h1Line, 1.0, delta);
        double meanH1 = (1.0 + eps) * meanH0;

        // Support counts: columns whose ink reaches the final top / bottom edge
        // within 12% of the local line height.
        int topSupport = 0, bottomSupport = 0;
        double sumTopSq = 0;
        int topMinX = int.MaxValue, topMaxX = int.MinValue;
        for (int i = 0; i < n; i++)
        {
            double h = h1Line.Eval(xs[i], xMid);
            double topAt = topLine.Eval(xs[i], xMid);
            double botAt = botLine.Eval(xs[i], xMid);
            if (tops[i] <= topAt + 0.12 * h)
            {
                topSupport++;
                double r = tops[i] - topAt;
                sumTopSq += r * r;
                if (xs[i] < topMinX) topMinX = xs[i];
                if (xs[i] > topMaxX) topMaxX = xs[i];
            }
            if (bots[i] >= botAt - 0.12 * h) bottomSupport++;
        }
        float topRms = topSupport > 0 ? (float)Math.Sqrt(sumTopSq / topSupport) : 0f;
        float bottomRms = baselineRms;
        // How much of the box width is actually backed by ink at the top edge.
        // Tall glyphs are often absent near one end; extrapolated corners then
        // carry less evidence, so confidence is reduced (never increased).
        double topSpan = topSupport >= 2 ? topMaxX - topMinX : 0.0;
        float spanFactor = 0.70f + 0.30f * Clamp01((float)(topSpan / (0.75 * box.Width)));

        // --- 6. Quad corners: box horizontal extents, fitted envelope values.
        double topL = topLine.Eval(box.Left, xMid), topR = topLine.Eval(box.Right, xMid);
        double botL = botLine.Eval(box.Left, xMid), botR = botLine.Eval(box.Right, xMid);
        double hL = botL - topL, hR = botR - topR;
        double minH = Math.Max(6.0, box.Height * 0.25), maxH = box.Height * 2.0;
        if (!double.IsFinite(hL) || !double.IsFinite(hR) || hL < minH || hR < minH || hL > maxH || hR > maxH)
            return Make(false, "degenerate", 0, default, box, inkColumns: n, topSupport: topSupport,
                bottomSupport: bottomSupport, topResidual: topRms, bottomResidual: bottomRms);

        double hMean = (hL + hR) * 0.5;
        double heightRatio = Math.Max(hL, hR) / Math.Min(hL, hR);
        double heightChange = Math.Abs(hR - hL) / hMean;
        double tilt = Math.Atan(Math.Abs((topLine.Slope + botLine.Slope) * 0.5)) * (180.0 / Math.PI);
        if (heightRatio > MaxHeightRatio || tilt > MaxTiltDegrees || tilt > Math.Atan(MaxEnvelopeSlope) * (180.0 / Math.PI))
            return Make(false, "extreme", 0, default, box, topLine.Slope, botLine.Slope, tilt, heightChange,
                n, topSupport, bottomSupport, topRms, bottomRms);

        var quad = new PerspectiveQuad(
            new PointF(box.Left, (float)topL), new PointF(box.Right, (float)topR),
            new PointF(box.Right, (float)botR), new PointF(box.Left, (float)botL));
        if (!quad.IsWellFormed || !Homography.TryInvert(quad, out _))
            return Make(false, "degenerate", 0, default, box, topLine.Slope, botLine.Slope, tilt, heightChange,
                n, topSupport, bottomSupport, topRms, bottomRms);

        // --- 7. Confidence: zero for horizontal/weakly tilted lines, high only
        // when a clear tilt/height change is backed by clean, supported fits.
        float tiltStrength = Clamp01((float)((tilt - 1.0) / 5.0));
        float heightStrength = Clamp01((float)((heightChange - 0.05) / 0.30));
        float slopeQuality = Math.Max(tiltStrength, heightStrength);
        float topNorm = (float)Math.Max(2.5, 0.10 * meanH1);
        float fitQuality = 1f - Clamp01(Math.Max(bottomRms / (float)tol, topRms / topNorm));
        float coverageQuality = Clamp01(n / (float)expected / 0.60f);
        float topFraction = topSupport / (float)n, bottomFraction = bottomSupport / (float)n;
        float supportQuality = 0.5f * Clamp01(Math.Max(topFraction, bottomFraction) / 0.45f) +
                               0.5f * Clamp01(Math.Min(topFraction, bottomFraction) / 0.12f);
        double confidence = slopeQuality * spanFactor *
                            (0.50 + 0.25 * fitQuality + 0.15 * coverageQuality + 0.10 * supportQuality);

        bool horizontal = tilt < MinTiltDegrees && heightChange < MinHeightChange;
        if (horizontal)
            return Make(false, "horizontal", confidence, default, box, topLine.Slope, botLine.Slope, tilt, heightChange,
                n, topSupport, bottomSupport, topRms, bottomRms);
        if (confidence < MinConfidence)
            return Make(false, "low-confidence", confidence, default, box, topLine.Slope, botLine.Slope, tilt, heightChange,
                n, topSupport, bottomSupport, topRms, bottomRms);

        return Make(true, "ok", confidence, quad, box, topLine.Slope, botLine.Slope, tilt, heightChange,
            n, topSupport, bottomSupport, topRms, bottomRms);
    }

    // Dense robust line for the ink-bottom envelope (baseline). RANSAC over at
    // most 40 evenly spaced columns (<= 780 pairs), each scored on all columns;
    // the line with the most touching columns and no more violations than
    // touches wins, so descenders below it and partial columns above it do not
    // tilt it. Touching inliers refine it through two least-squares passes.
    static bool FitDenseLine(int[] xs, int[] ys, int n, double xMid, int coordSpan, double tol, int minSupport,
        out EnvelopeLine line, out int support, out float rms)
    {
        line = default; support = 0; rms = 0f;
        if (n < 3 || coordSpan <= 0) return false;
        int k = Math.Min(40, n);
        var cx = new int[k];
        var cy = new int[k];
        for (int i = 0; i < k; i++)
        {
            int idx = (int)Math.Round(i * (n - 1.0) / (k - 1));
            cx[i] = xs[idx];
            cy[i] = ys[idx];
        }
        double minPairDx = Math.Max(4.0, 0.15 * coordSpan);
        int xFirst = xs[0], xLast = xs[n - 1];
        double bandLeft = xFirst + 0.30 * coordSpan;
        double bandRight = xLast - 0.30 * coordSpan;

        Candidate best = default;
        for (int a = 0; a < k; a++)
        {
            for (int b = a + 1; b < k; b++)
            {
                double dx = cx[b] - cx[a];
                if (dx < minPairDx) continue;
                double slope = (cy[b] - cy[a]) / dx;
                if (Math.Abs(slope) > MaxEnvelopeSlope) continue;
                double c = cy[a] - slope * (cx[a] - xMid);

                int touch = 0, viol = 0, left = 0, right = 0;
                for (int i = 0; i < n; i++)
                {
                    double res = ys[i] - (c + slope * (xs[i] - xMid));
                    if (res >= -tol && res <= tol)
                    {
                        touch++;
                        if (xs[i] <= bandLeft) left++;
                        if (xs[i] >= bandRight) right++;
                    }
                    else if (res > tol) viol++;   // ink below the line
                }
                // Two-ended support keeps the slope measured, not extrapolated.
                if (touch < minSupport || left == 0 || right == 0) continue;
                if (viol > touch) continue;
                if (!best.Has || touch > best.Touch || (touch == best.Touch && viol < best.Viol))
                    best = new Candidate(true, touch, viol, c, slope);
            }
        }
        if (!best.Has) return false;
        return RefineEnvelope(xs, ys, n, false, xMid, bandLeft, bandRight, tol, minSupport, 1.0, best,
            out line, out support, out rms);
    }

    // Tall-glyph core line for the ink-top envelope.
    //   1. d_i = baseline(x_i) - top_i is the ink height above the baseline:
    //      full tall (cap/ascender) height on tall columns, x-height on most
    //      other columns, less on partial glyph edges.
    //   2. Under perspective the tall height above the baseline is linear in
    //      x. The line is estimated as the upper envelope of x-block maxima
    //      (<= 12 blocks, <= 66 pairs): no block may exceed it beyond its
    //      tolerance and as many blocks as possible must sit on it. Blocks
    //      without tall glyphs fall below the line and are simply ignored, so
    //      the tall height stays correct even where only x-height letters sit.
    //   3. Tall columns (d_i >= 86% of that local tall height) are the evidence
    //      for the top edge. Up to 36 evenly spaced tall columns seed a
    //      Theil-Sen line (median pair slope over <= 630 pairs, bounded), then
    //      two least-squares passes refit through columns inside a symmetric
    //      band of +-max(tol, 12% of local tall height). Caps and ascender tips
    //      differ by a few percent of the height, so both stay inliers.
    //   4. The caller extends this core outward by the measured distance to the
    //      very tallest tips, scaled by the local height.
    static bool FitTopEnvelope(int[] xs, int[] tops, int n, double xMid, int coordSpan, EnvelopeLine baseline,
        double tol, int minSupport, out EnvelopeLine line)
    {
        line = default;
        if (n < 5 || coordSpan <= 0) return false;
        var d = new double[n];
        for (int i = 0; i < n; i++) d[i] = baseline.Eval(xs[i], xMid) - tops[i];

        // --- Local tall-height line from x-block maxima.
        int blocks = Math.Min(12, Math.Max(4, n / 8));
        var bx = new double[blocks];
        var bh = new double[blocks];
        int blockCount = 0;
        double xFirst = xs[0], xLast = xs[n - 1];
        for (int b = 0; b < blocks; b++)
        {
            double from = xFirst + (xLast - xFirst) * b / blocks;
            double to = xFirst + (xLast - xFirst) * (b + 1) / blocks;
            double maxD = double.MinValue, sumX = 0;
            int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                if (xs[i] < from || (b < blocks - 1 ? xs[i] >= to : xs[i] > xLast)) continue;
                if (d[i] > maxD) maxD = d[i];
                sumX += xs[i]; cnt++;
            }
            if (cnt < 3 || maxD <= 0) continue;
            bx[blockCount] = sumX / cnt;
            bh[blockCount] = maxD;
            blockCount++;
        }
        if (blockCount < 2) return false;

        double tallC = 0, tallS = 0;
        int bestInliers = 0;
        bool foundTall = false;
        for (int a = 0; a < blockCount; a++)
        {
            for (int b = a + 1; b < blockCount; b++)
            {
                double dx = bx[b] - bx[a];
                if (Math.Abs(dx) < 1e-6) continue;
                double s = (bh[b] - bh[a]) / dx;
                if (Math.Abs(s) > 2.0) continue;
                double c = bh[a] - s * (bx[a] - xMid);
                int blockInliers = 0, above = 0;
                for (int j = 0; j < blockCount; j++)
                {
                    double pred = c + s * (bx[j] - xMid);
                    double band = Math.Max(3.0, 0.09 * bh[j]);
                    double e = bh[j] - pred;
                    if (e > band) above++;              // taller ink than this line
                    else if (e >= -band) blockInliers++; // block sits on the line
                    // far below: block has no tall glyphs, ignore it
                }
                if (above > 0 || blockInliers < 2) continue;
                if (!foundTall || blockInliers > bestInliers)
                {
                    foundTall = true; bestInliers = blockInliers; tallC = c; tallS = s;
                }
            }
        }
        if (!foundTall) return false;

        // --- Tall columns relative to the local tall height.
        var tallIdx = new List<int>();
        for (int i = 0; i < n; i++)
        {
            double hTall = tallC + tallS * (xs[i] - xMid);
            if (hTall > 0 && d[i] >= TallFraction * hTall) tallIdx.Add(i);
        }
        if (tallIdx.Count < 4) return false;

        // --- Seed: Theil-Sen line through up to 36 evenly spaced tall columns.
        int k = Math.Min(36, tallIdx.Count);
        var cx = new double[k];
        var cy = new double[k];
        for (int i = 0; i < k; i++)
        {
            int idx = tallIdx[(int)Math.Round(i * (tallIdx.Count - 1.0) / (k - 1))];
            cx[i] = xs[idx];
            cy[i] = tops[idx];
        }
        double minPairDx = Math.Max(4.0, 0.15 * coordSpan);
        var slopes = new List<double>(k * (k - 1) / 2);
        for (int a = 0; a < k; a++)
        {
            for (int b = a + 1; b < k; b++)
            {
                double dx = cx[b] - cx[a];
                if (dx < minPairDx) continue;
                double s = (cy[b] - cy[a]) / dx;
                if (Math.Abs(s) <= MaxEnvelopeSlope) slopes.Add(s);
            }
        }
        if (slopes.Count == 0) return false;
        slopes.Sort();
        double slope = slopes[slopes.Count / 2];
        var offsets = new double[k];
        for (int i = 0; i < k; i++) offsets[i] = cy[i] - slope * (cx[i] - xMid);
        Array.Sort(offsets);
        double c0 = offsets[k / 2];

        // --- Two least-squares passes through columns inside +-band of the line.
        for (int pass = 0; pass < 2; pass++)
        {
            double sx = 0, sy = 0, sxx = 0, sxy = 0;
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                double hTall = tallC + tallS * (xs[i] - xMid);
                if (!(hTall > 0)) continue;
                double band = Math.Max(tol, TallBandFraction * hTall);
                double res = tops[i] - (c0 + slope * (xs[i] - xMid));
                if (res < -band || res > band) continue;
                double x = xs[i], y = tops[i];
                sx += x; sy += y; sxx += x * x; sxy += x * y; m++;
            }
            if (m < 4) return false;
            double denom = m * sxx - sx * sx;
            if (denom < 1e-6) return false;
            double nextSlope = (m * sxy - sx * sy) / denom;
            if (!double.IsFinite(nextSlope) || Math.Abs(nextSlope) > MaxEnvelopeSlope) return false;
            double meanX = sx / m, meanY = sy / m;
            c0 = meanY + nextSlope * (xMid - meanX);
            slope = nextSlope;
        }

        // --- Validate: enough inliers spanning a meaningful part of the line.
        int inliers = 0;
        double minX = double.MaxValue, maxX = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            double hTall = tallC + tallS * (xs[i] - xMid);
            if (!(hTall > 0)) continue;
            double band = Math.Max(tol, TallBandFraction * hTall);
            double res = tops[i] - (c0 + slope * (xs[i] - xMid));
            if (res < -band || res > band) continue;
            inliers++;
            if (xs[i] < minX) minX = xs[i];
            if (xs[i] > maxX) maxX = xs[i];
        }
        int minInliers = Math.Max(4, minSupport * 3 / 4);
        if (inliers < minInliers) return false;
        if (maxX - minX < 0.25 * coordSpan) return false;

        line = new EnvelopeLine(c0, slope);
        return true;
    }
    // Refines a seed line through touching inliers (two least-squares passes)
    // and validates support, two-ended span and residual violations.
    static bool RefineEnvelope(int[] xs, int[] ys, int n, bool upper, double xMid, double bandLeft, double bandRight,
        double tol, int minSupport, double maxViolationRatio, Candidate seed,
        out EnvelopeLine line, out int support, out float rms)
    {
        line = default; support = 0; rms = 0f;
        var current = new EnvelopeLine(seed.C, seed.Slope);
        double tolRefine = tol + 0.25;
        for (int pass = 0; pass < 2; pass++)
        {
            double sx = 0, sy = 0, sxx = 0, sxy = 0;
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                if (Math.Abs(ys[i] - current.Eval(xs[i], xMid)) > tolRefine) continue;
                double x = xs[i], y = ys[i];
                sx += x; sy += y; sxx += x * x; sxy += x * y; m++;
            }
            if (m < 3) return false;
            double denom = m * sxx - sx * sx;
            if (denom < 1e-6) return false;
            double slope = (m * sxy - sx * sy) / denom;
            if (!double.IsFinite(slope) || Math.Abs(slope) > MaxEnvelopeSlope) return false;
            double meanX = sx / m, meanY = sy / m;
            current = new EnvelopeLine(meanY + slope * (xMid - meanX), slope);
        }

        int touchCount = 0, violCount = 0, leftCount = 0, rightCount = 0;
        double sumSq = 0;
        for (int i = 0; i < n; i++)
        {
            double res = ys[i] - current.Eval(xs[i], xMid);
            if (Math.Abs(res) <= tolRefine)
            {
                touchCount++; sumSq += res * res;
                if (xs[i] <= bandLeft) leftCount++;
                if (xs[i] >= bandRight) rightCount++;
            }
            else if (upper ? res < -tolRefine : res > tolRefine) violCount++;
        }
        int minFinal = Math.Max(3, minSupport * 3 / 4);
        if (touchCount < minFinal || leftCount == 0 || rightCount == 0) return false;
        if (violCount > touchCount * maxViolationRatio) return false;

        line = current;
        support = touchCount;
        rms = (float)Math.Sqrt(sumSq / touchCount);
        return true;
    }

    readonly struct EnvelopeLine
    {
        public readonly double C;      // y at xMid
        public readonly double Slope;  // dy/dx
        public EnvelopeLine(double c, double slope) { C = c; Slope = slope; }
        public double Eval(double x, double xMid) => C + Slope * (x - xMid);
    }

    readonly struct Candidate
    {
        public readonly bool Has;
        public readonly int Touch, Viol;
        public readonly double C, Slope;
        public Candidate(bool has, int touch, int viol, double c, double slope)
        { Has = has; Touch = touch; Viol = viol; C = c; Slope = slope; }
    }

    // ca * a + cb * b: still a straight line, e.g. a line at a constant fraction
    // between two envelope lines (they concur at the same vanishing point).
    static EnvelopeLine Combine(EnvelopeLine a, EnvelopeLine b, double ca, double cb) =>
        new(ca * a.C + cb * b.C, ca * a.Slope + cb * b.Slope);
    static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

    static int Percentile(int[] histogram, int total, double fraction)
    {
        int target = (int)Math.Ceiling(total * fraction);
        int acc = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            acc += histogram[i];
            if (acc >= target) return i;
        }
        return histogram.Length - 1;
    }

    static PerspectiveEstimate Make(bool confident, string reason, double confidence, PerspectiveQuad quad, Rectangle box,
        double topSlope = 0, double bottomSlope = 0, double tilt = 0, double heightChange = 0, int inkColumns = 0,
        int topSupport = 0, int bottomSupport = 0, float topResidual = 0, float bottomResidual = 0) =>
        new(confident, reason, Math.Round(Math.Clamp(confidence, 0.0, 1.0), 4), quad, box,
            (float)topSlope, (float)bottomSlope, (float)tilt, (float)heightChange, inkColumns,
            topSupport, bottomSupport, topResidual, bottomResidual);

    // ========================================================================
    // WARP (bilinear sampling, 2x2 antialiased quad edges, transparent outside)
    // ========================================================================

    // Maps the whole source bitmap onto quad (source TL->quad.TopLeft,
    // TR->TopRight, BR->BottomRight, BL->BottomLeft). See file header.
    public static Bitmap? Warp(Bitmap source, PerspectiveQuad quad, out Point location, Rectangle clip = default)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        return Warp(source, new Rectangle(0, 0, source.Width, source.Height), quad, out location, clip);
    }

    // Maps sourceRegion of source (e.g. the patch rectangle inside a full-size
    // transparent layer) onto quad. Returns null if the region/clip is empty.
    public static Bitmap? Warp(Bitmap source, Rectangle sourceRegion, PerspectiveQuad quad, out Point location, Rectangle clip = default)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        location = Point.Empty;
        if (!quad.IsWellFormed) throw new ArgumentException("Quad must have finite, strictly convex corners.", nameof(quad));
        if (!Homography.TryInvert(quad, out var inverse)) throw new ArgumentException("Quad is degenerate and cannot be mapped.", nameof(quad));

        var region = Rectangle.Intersect(sourceRegion, new Rectangle(0, 0, source.Width, source.Height));
        if (region.Width <= 0 || region.Height <= 0) return null;

        // Destination pixel bounds of the quad, optionally clipped.
        double minX = Math.Min(Math.Min(quad.TopLeft.X, quad.TopRight.X), Math.Min(quad.BottomRight.X, quad.BottomLeft.X));
        double minY = Math.Min(Math.Min(quad.TopLeft.Y, quad.TopRight.Y), Math.Min(quad.BottomRight.Y, quad.BottomLeft.Y));
        double maxX = Math.Max(Math.Max(quad.TopLeft.X, quad.TopRight.X), Math.Max(quad.BottomRight.X, quad.BottomLeft.X));
        double maxY = Math.Max(Math.Max(quad.TopLeft.Y, quad.TopRight.Y), Math.Max(quad.BottomRight.Y, quad.BottomLeft.Y));
        const double CoordLimit = 1_000_000.0;
        if (minX < -CoordLimit || minY < -CoordLimit || maxX > CoordLimit || maxY > CoordLimit)
            throw new ArgumentException("Quad coordinates are outside the supported range.", nameof(quad));
        int bx0 = (int)Math.Floor(minX), by0 = (int)Math.Floor(minY);
        int bx1 = (int)Math.Ceiling(maxX), by1 = (int)Math.Ceiling(maxY);
        if (clip.Width > 0 && clip.Height > 0)
        {
            bx0 = Math.Max(bx0, clip.Left); by0 = Math.Max(by0, clip.Top);
            bx1 = Math.Min(bx1, clip.Right); by1 = Math.Min(by1, clip.Bottom);
        }
        int outW = bx1 - bx0, outH = by1 - by0;
        if (outW <= 0 || outH <= 0) return null;
        if ((long)outW * outH > MaxWarpPixels)
            throw new InvalidOperationException($"Warped quad bounds {outW}x{outH} exceed the {MaxWarpPixels} pixel limit.");

        int sw = region.Width, sh = region.Height;
        int[] texture = ReadPremultiplied(source, region);

        var output = new Bitmap(outW, outH, PixelFormat.Format32bppPArgb);
        var data = output.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int stride = data.Stride;
            var row = new int[outW];
            for (int py = 0; py < outH; py++)
            {
                int yBase = by0 + py;
                for (int px = 0; px < outW; px++)
                {
                    int xBase = bx0 + px;
                    // 2x2 coverage samples for antialiased quad edges.
                    int inside = 0;
                    for (int sy = 0; sy < 2; sy++)
                    {
                        double y = yBase + (sy == 0 ? 0.25 : 0.75);
                        for (int sx = 0; sx < 2; sx++)
                        {
                            double x = xBase + (sx == 0 ? 0.25 : 0.75);
                            if (!inverse.Map(x, y, out double uu, out double vv)) continue;
                            if (uu >= 0.0 && uu <= 1.0 && vv >= 0.0 && vv <= 1.0) inside++;
                        }
                    }
                    if (inside == 0) { row[px] = 0; continue; }

                    // Colour comes from the pixel centre -> exact bilinear
                    // resampling with no blur on integer-aligned quads.
                    if (!inverse.Map(xBase + 0.5, yBase + 0.5, out double u, out double v)) { row[px] = 0; continue; }
                    u = u < 0.0 ? 0.0 : u > 1.0 ? 1.0 : u;
                    v = v < 0.0 ? 0.0 : v > 1.0 ? 1.0 : v;
                    int c = SampleBilinear(texture, sw, sh, u * sw - 0.5, v * sh - 0.5);
                    row[px] = inside == 4 ? c : ScalePremultiplied(c, inside);
                }
                Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, py * stride), outW);
            }
        }
        finally { output.UnlockBits(data); }

        location = new Point(bx0, by0);
        return output;
    }

    // Warps and composites onto graphics at the quad's location (1:1 pixels).
    public static bool WarpInto(Graphics graphics, Bitmap source, PerspectiveQuad quad, Rectangle clip = default)
    {
        if (graphics == null) throw new ArgumentNullException(nameof(graphics));
        if (source == null) throw new ArgumentNullException(nameof(source));
        return WarpInto(graphics, source, new Rectangle(0, 0, source.Width, source.Height), quad, clip);
    }

    // Warps sourceRegion of source and composites it onto graphics.
    public static bool WarpInto(Graphics graphics, Bitmap source, Rectangle sourceRegion, PerspectiveQuad quad, Rectangle clip = default)
    {
        if (graphics == null) throw new ArgumentNullException(nameof(graphics));
        using var warped = Warp(source, sourceRegion, quad, out Point at, clip);
        if (warped == null) return false;
        var state = graphics.Save();
        try
        {
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.DrawImageUnscaled(warped, at.X, at.Y);
        }
        finally { graphics.Restore(state); }
        return true;
    }

    // Inverse bilinear sample of a premultiplied BGRA texture. Coordinates are
    // continuous texel positions: texel centres sit at integers, so the caller
    // maps u in [0,1] to u * width - 0.5. Edge texels are clamped.
    static int SampleBilinear(int[] tex, int w, int h, double sx, double sy)
    {
        if (sx < 0) sx = 0; else if (sx > w - 1) sx = w - 1;
        if (sy < 0) sy = 0; else if (sy > h - 1) sy = h - 1;
        int x0 = (int)sx, y0 = (int)sy;
        int x1 = x0 + 1 < w ? x0 + 1 : x0;
        int y1 = y0 + 1 < h ? y0 + 1 : y0;
        float fx = (float)(sx - x0), fy = (float)(sy - y0);
        int row0 = y0 * w, row1 = y1 * w;
        int c00 = tex[row0 + x0], c10 = tex[row0 + x1], c01 = tex[row1 + x0], c11 = tex[row1 + x1];
        if (c00 == c10 && c00 == c01 && c00 == c11) return c00;
        int a = LerpChannel(c00, c10, c01, c11, fx, fy, 24);
        int r = LerpChannel(c00, c10, c01, c11, fx, fy, 16);
        int g = LerpChannel(c00, c10, c01, c11, fx, fy, 8);
        int b = LerpChannel(c00, c10, c01, c11, fx, fy, 0);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    static int LerpChannel(int c00, int c10, int c01, int c11, float fx, float fy, int shift)
    {
        float a00 = (c00 >> shift) & 255, a10 = (c10 >> shift) & 255;
        float a01 = (c01 >> shift) & 255, a11 = (c11 >> shift) & 255;
        float top = a00 + (a10 - a00) * fx;
        float bottom = a01 + (a11 - a01) * fx;
        int v = (int)(top + (bottom - top) * fy + 0.5f);
        return v < 0 ? 0 : v > 255 ? 255 : v;
    }

    // Scales a premultiplied pixel by coverage (inside is 1..3 out of 4).
    static int ScalePremultiplied(int c, int inside)
    {
        int a = (((c >> 24) & 255) * inside + 2) >> 2;
        int r = (((c >> 16) & 255) * inside + 2) >> 2;
        int g = (((c >> 8) & 255) * inside + 2) >> 2;
        int b = ((c & 255) * inside + 2) >> 2;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    // Copies sourceRegion into a premultiplied 0xAARRGGBB int array.
    // Fast paths: 32bpp ARGB / PArgb / Rgb and 24bpp Rgb. Any other pixel
    // format is converted once through a 32bpp ARGB clone.
    static int[] ReadPremultiplied(Bitmap source, Rectangle region)
    {
        int w = region.Width, h = region.Height;
        var pixels = new int[w * h];
        PixelFormat format = source.PixelFormat;
        if (format == PixelFormat.Format32bppArgb || format == PixelFormat.Format32bppPArgb ||
            format == PixelFormat.Format32bppRgb || format == PixelFormat.Format24bppRgb)
        {
            var data = source.LockBits(region, ImageLockMode.ReadOnly, format);
            try
            {
                int stride = data.Stride;
                if (format == PixelFormat.Format24bppRgb)
                {
                    int bytes = w * 3;
                    var row = new byte[bytes];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, bytes);
                        int o = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int i = x * 3;
                            pixels[o + x] = unchecked((int)0xff000000) | (row[i + 2] << 16) | (row[i + 1] << 8) | row[i];
                        }
                    }
                }
                else
                {
                    var row = new int[w];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, w);
                        int o = y * w;
                        if (format == PixelFormat.Format32bppPArgb)
                        {
                            Array.Copy(row, 0, pixels, o, w);
                        }
                        else if (format == PixelFormat.Format32bppRgb)
                        {
                            for (int x = 0; x < w; x++) pixels[o + x] = unchecked((int)0xff000000) | (row[x] & 0xffffff);
                        }
                        else
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int c = row[x], a = (c >> 24) & 255;
                                int r = (((c >> 16) & 255) * a + 127) / 255;
                                int g = (((c >> 8) & 255) * a + 127) / 255;
                                int b = ((c & 255) * a + 127) / 255;
                                pixels[o + x] = (a << 24) | (r << 16) | (g << 8) | b;
                            }
                        }
                    }
                }
            }
            finally { source.UnlockBits(data); }
            return pixels;
        }
        using var converted = source.Clone(region, PixelFormat.Format32bppArgb);
        return ReadPremultiplied(converted, new Rectangle(0, 0, w, h));
    }

    // Projective map from the unit square to a convex quad and its inverse
    // (destination x,y -> texture u,v). Double precision throughout.
    readonly struct Homography
    {
        readonly double m00, m01, m02, m10, m11, m12, m20, m21, m22;

        Homography(double m00, double m01, double m02, double m10, double m11, double m12, double m20, double m21, double m22)
        { this.m00 = m00; this.m01 = m01; this.m02 = m02; this.m10 = m10; this.m11 = m11; this.m12 = m12; this.m20 = m20; this.m21 = m21; this.m22 = m22; }

        // Builds the square->quad homography (Heckbert) and stores its inverse.
        public static bool TryInvert(PerspectiveQuad q, out Homography inverse)
        {
            inverse = default;
            double x0 = q.TopLeft.X, y0 = q.TopLeft.Y, x1 = q.TopRight.X, y1 = q.TopRight.Y;
            double x2 = q.BottomRight.X, y2 = q.BottomRight.Y, x3 = q.BottomLeft.X, y3 = q.BottomLeft.Y;
            double dx1 = x1 - x2, dx2 = x3 - x2, dx3 = x0 - x1 + x2 - x3;
            double dy1 = y1 - y2, dy2 = y3 - y2, dy3 = y0 - y1 + y2 - y3;
            double a13 = 0, a23 = 0;
            if (Math.Abs(dx3) > 1e-9 || Math.Abs(dy3) > 1e-9)
            {
                double den = dx1 * dy2 - dx2 * dy1;
                if (Math.Abs(den) < 1e-12) return false;
                a13 = (dx3 * dy2 - dx2 * dy3) / den;
                a23 = (dx1 * dy3 - dx3 * dy1) / den;
            }
            double a11 = x1 - x0 + a13 * x1, a21 = x3 - x0 + a23 * x3, a31 = x0;
            double a12 = y1 - y0 + a13 * y1, a22 = y3 - y0 + a23 * y3, a32 = y0;
            // Forward matrix rows: [a11 a21 a31; a12 a22 a32; a13 a23 1].
            double i00 = a22 - a32 * a23;
            double i01 = a31 * a23 - a21;
            double i02 = a21 * a32 - a31 * a22;
            double i10 = a32 * a13 - a12;
            double i11 = a11 - a31 * a13;
            double i12 = a31 * a12 - a11 * a32;
            double i20 = a12 * a23 - a22 * a13;
            double i21 = a21 * a13 - a11 * a23;
            double i22 = a11 * a22 - a21 * a12;
            double det = a11 * i00 + a21 * i10 + a31 * i20;
            if (!double.IsFinite(det) || Math.Abs(det) < 1e-9) return false;
            inverse = new Homography(i00, i01, i02, i10, i11, i12, i20, i21, i22);
            return true;
        }

        // (x,y) in destination space -> (u,v) in the unit square.
        public bool Map(double x, double y, out double u, out double v)
        {
            double w = m20 * x + m21 * y + m22;
            if (Math.Abs(w) < 1e-12) { u = 0; v = 0; return false; }
            u = (m00 * x + m01 * y + m02) / w;
            v = (m10 * x + m11 * y + m12) / w;
            return double.IsFinite(u) && double.IsFinite(v);
        }
    }

    // ========================================================================
    // SYNTHETIC SELFTEST (in memory only; no files, network, capture or user data)
    // ========================================================================

    public static string SelfTest()
    {
        SelfTest(out string report);
        return report;
    }

    public static bool SelfTest(out string report)
    {
        var sb = new StringBuilder();
        bool ok = true;
        void Check(string name, bool pass, string detail = "")
        {
            if (!pass) ok = false;
            sb.Append(pass ? "PASS " : "FAIL ").Append(name);
            if (detail.Length > 0) sb.Append(" · ").Append(detail);
            sb.AppendLine();
        }

        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();

            // ---- 1. Homography maps every quad corner onto the unit square.
            {
                var quads = new[]
                {
                    new PerspectiveQuad(new PointF(80, 108), new PointF(470, 62), new PointF(470, 132), new PointF(80, 160)),
                    new PerspectiveQuad(new PointF(70, 52), new PointF(430, 82), new PointF(430, 118), new PointF(70, 88)),
                    new PerspectiveQuad(new PointF(90, 100), new PointF(470, 130), new PointF(470, 176), new PointF(90, 216)),
                };
                double worst = 0;
                bool all = true;
                foreach (var q in quads)
                {
                    if (!q.IsWellFormed || !Homography.TryInvert(q, out var inv)) { all = false; continue; }
                    (PointF P, double U, double V)[] corners =
                    {
                        (q.TopLeft, 0, 0), (q.TopRight, 1, 0), (q.BottomRight, 1, 1), (q.BottomLeft, 0, 1)
                    };
                    foreach (var c in corners)
                    {
                        if (!inv.Map(c.P.X, c.P.Y, out double u, out double v)) { all = false; continue; }
                        worst = Math.Max(worst, Math.Max(Math.Abs(u - c.U), Math.Abs(v - c.V)));
                    }
                }
                Check("homography corners", all && worst < 1e-6, $"max error {worst:0.##e+0}");
            }

            // ---- 2. Synthetic perspective lines: accepted, quad within 3.5 px.
            (string Name, PerspectiveQuad Quad)[] lines =
            {
                ("perspective+tilt", new PerspectiveQuad(new PointF(80, 108), new PointF(470, 62), new PointF(470, 132), new PointF(80, 160))),
                ("pure tilt", new PerspectiveQuad(new PointF(70, 52), new PointF(430, 82), new PointF(430, 118), new PointF(70, 88))),
                ("keystone, zero mean tilt", new PerspectiveQuad(new PointF(90, 100), new PointF(470, 130), new PointF(470, 176), new PointF(90, 216))),
            };
            foreach (var (name, truth) in lines)
            {
                using var canvas = RenderPerspectiveLine("Perspective sample line", truth, 580, 300, out Rectangle lineBox);
                var estimate = Estimate(new Frame(canvas), lineBox);
                const float Tolerance = 3.5f;
                float MaxErr(float actual, float expected) => Math.Abs(actual - expected);
                double error = double.NaN;
                if (estimate.Confident)
                {
                    var q = estimate.Quad;
                    error = Math.Max(
                        Math.Max(MaxErr(q.TopLeft.Y, LineY(truth.TopLeft, truth.TopRight, q.TopLeft.X)),
                                 MaxErr(q.TopRight.Y, LineY(truth.TopLeft, truth.TopRight, q.TopRight.X))),
                        Math.Max(MaxErr(q.BottomLeft.Y, LineY(truth.BottomLeft, truth.BottomRight, q.BottomLeft.X)),
                                 MaxErr(q.BottomRight.Y, LineY(truth.BottomLeft, truth.BottomRight, q.BottomRight.X))));
                }
                bool pass = estimate.Confident && estimate.Reason == "ok" && error <= Tolerance &&
                            Math.Abs(estimate.Quad.TopLeft.X - truth.TopLeft.X) <= 1.5f &&
                            Math.Abs(estimate.Quad.TopRight.X - truth.TopRight.X) <= 1.5f &&
                            estimate.Confidence >= MinConfidence;
                Check("accept " + name, pass,
                    $"reason={estimate.Reason} conf={estimate.Confidence:0.00} maxErr={(double.IsNaN(error) ? "n/a" : error.ToString("0.00"))} " +
                    $"tilt={estimate.BaselineTiltDegrees:0.0}deg dH={estimate.HeightChange:0.00} support={estimate.TopSupport}/{estimate.BottomSupport} of {estimate.InkColumns}");
            }

            // ---- 3. Normal horizontal UI lines must be rejected as horizontal.
            {
                using var ui = new Bitmap(640, 250, PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(ui))
                {
                    g.Clear(Color.FromArgb(248, 248, 250));
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    using var family = SelftestFamily();
                    using var font = new Font(family, 30f, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var brush = new SolidBrush(Color.FromArgb(24, 24, 30));
                    g.DrawString("Settings and preferences", font, brush, 36f, 46f, StringFormat.GenericTypographic);
                    g.DrawString("Save changes before leaving", font, brush, 36f, 116f, StringFormat.GenericTypographic);
                }
                var uiFrame = new Frame(ui);
                int bg = ui.GetPixel(2, 2).ToArgb() & 0xffffff;
                var first = InkBox(ui, bg, 36, 40, 600, 100);
                var second = InkBox(ui, bg, 36, 110, 600, 170);
                var e1 = Estimate(uiFrame, first);
                var e2 = Estimate(uiFrame, second);
                // Normal horizontal UI must never be accepted; it is rejected
                // either by the tilt/height gate ("horizontal") or, when a
                // glyph-height difference tilts an extrapolated top edge, by
                // the confidence gate ("low-confidence").
                bool Rejected(PerspectiveEstimate e, Rectangle b) =>
                    !e.Confident && e.Confidence < MinConfidence && e.Reason != "ok" && b.Width > 0;
                Check("reject horizontal UI line 1", Rejected(e1, first) && (e1.Reason == "horizontal" || e1.Reason == "low-confidence"),
                    $"reason={e1.Reason} conf={e1.Confidence:0.00} tilt={e1.BaselineTiltDegrees:0.00}deg dH={e1.HeightChange:0.000} box={first}");
                Check("reject horizontal UI line 2", Rejected(e2, second) && (e2.Reason == "horizontal" || e2.Reason == "low-confidence"),
                    $"reason={e2.Reason} conf={e2.Confidence:0.00} tilt={e2.BaselineTiltDegrees:0.00}deg dH={e2.HeightChange:0.000} box={second}");

                var blank = Estimate(uiFrame, new Rectangle(36, 190, 200, 32));
                Check("reject blank area", !blank.Confident && blank.Reason == "no-ink", $"reason={blank.Reason}");
                var tiny = Estimate(uiFrame, new Rectangle(36, 46, 12, 20));
                Check("reject too-small box", !tiny.Confident && tiny.Reason == "too-small", $"reason={tiny.Reason}");
            }

            // ---- 4. Busy random background must be rejected (conservative).
            {
                using var noise = new Bitmap(260, 100, PixelFormat.Format32bppRgb);
                uint state = 0x1234567u;
                for (int y = 0; y < noise.Height; y++)
                    for (int x = 0; x < noise.Width; x++)
                    {
                        state = state * 1664525u + 1013904223u;
                        noise.SetPixel(x, y, Color.FromArgb((int)(state >> 8) & 255, (int)(state >> 16) & 255, (int)(state >> 24) & 255));
                    }
                var e = Estimate(new Frame(noise), new Rectangle(20, 20, 200, 50));
                Check("reject noisy background", !e.Confident && e.Reason == "background", $"reason={e.Reason}");
            }

            // ---- 5. Identity warp on integer-aligned quad: exact pixels + alpha.
            using (var patch = new Bitmap(16, 12, PixelFormat.Format32bppPArgb))
            {
                for (int y = 0; y < 12; y++)
                    for (int x = 0; x < 16; x++)
                    {
                        bool clear = (x == 0 && y == 0) || (x == 15 && y == 11) || (x == 7 && y == 5);
                        patch.SetPixel(x, y, clear ? Color.FromArgb(0, 0, 0, 0)
                            : Color.FromArgb(255, (x * 17 + 9) & 255, (y * 23 + 5) & 255, ((x + y) * 11) & 255));
                    }
                var q = PerspectiveQuad.FromRectangle(new RectangleF(20, 30, 16, 12));
                using var warped = Warp(patch, q, out Point at);
                int mismatch = 0;
                if (warped == null || at != new Point(20, 30) || warped.Size != new Size(16, 12)) mismatch = -1;
                else
                {
                    for (int y = 0; y < 12; y++)
                        for (int x = 0; x < 16; x++)
                            if (warped.GetPixel(x, y).ToArgb() != patch.GetPixel(x, y).ToArgb()) mismatch++;
                }
                Check("warp identity (pixels + transparency)", mismatch == 0,
                    mismatch < 0 ? "bounds mismatch" : $"mismatches={mismatch} at={(warped == null ? "null" : at.ToString())}");
            }

            // ---- 6. Bilinear sampling at a fractional texel position.
            using (var quadTex = new Bitmap(2, 2, PixelFormat.Format32bppArgb))
            {
                quadTex.SetPixel(0, 0, Color.FromArgb(255, 0, 0, 0));
                quadTex.SetPixel(1, 0, Color.White);
                quadTex.SetPixel(0, 1, Color.White);
                quadTex.SetPixel(1, 1, Color.FromArgb(255, 0, 0, 0));
                // 3x3 output: pixel (1,1) centre maps to source (0.5,0.5);
                // (0,0) clamps to texel (0,0)=black; (2,0) clamps to (1,0)=white.
                var q = PerspectiveQuad.FromRectangle(new RectangleF(0, 0, 3, 3));
                using var warped = Warp(quadTex, q, out _);
                Color mid = warped?.GetPixel(1, 1) ?? Color.Empty;
                Color cornerBlack = warped?.GetPixel(0, 0) ?? Color.Empty;
                Color cornerWhite = warped?.GetPixel(2, 0) ?? Color.Empty;
                bool pass = warped != null && mid.A == 255 && mid.R == mid.G && mid.G == mid.B &&
                            Math.Abs(mid.R - 128) <= 1 && cornerBlack.ToArgb() == Color.Black.ToArgb() && cornerWhite.ToArgb() == Color.White.ToArgb();
                Check("warp bilinear midpoint", pass, $"mid=({mid.R},{mid.G},{mid.B},{mid.A}) corners={cornerBlack.R}/{cornerWhite.R}");
            }

            // ---- 7. Tilted quad: premultiplied colours inside, transparent
            // outside, antialiased partial coverage on the boundary.
            using (var stripes = new Bitmap(40, 20, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < 20; y++)
                    for (int x = 0; x < 40; x++)
                        stripes.SetPixel(x, y, x < 20 ? Color.FromArgb(255, 220, 30, 30) : Color.FromArgb(255, 30, 60, 220));
                var q = new PerspectiveQuad(new PointF(50, 30), new PointF(150, 55), new PointF(150, 75), new PointF(50, 50));
                using var warped = Warp(stripes, q, out Point at);
                bool bounds = warped != null && at == new Point(50, 30) && warped.Size == new Size(100, 45);
                Color red = warped?.GetPixel(75 - 50, 45 - 30) ?? Color.Empty;
                Color blue = warped?.GetPixel(125 - 50, 56 - 30) ?? Color.Empty;
                Color outside = warped?.GetPixel(145 - 50, 32 - 30) ?? Color.Empty;
                int clear = 0, solid = 0, partial = 0;
                if (warped != null)
                    for (int y = 0; y < warped.Height; y++)
                        for (int x = 0; x < warped.Width; x++)
                        {
                            int a = warped.GetPixel(x, y).A;
                            if (a == 0) clear++; else if (a == 255) solid++; else partial++;
                        }
                bool redOk = red.A == 255 && red.R > 190 && red.G < 70 && red.B < 70;
                bool blueOk = blue.A == 255 && blue.B > 180 && blue.R < 70;
                bool pass = bounds && redOk && blueOk && outside.A == 0 && clear > 100 && solid > 1000 && partial > 0;
                Check("warp tilted quad + AA edges", pass,
                    $"bounds={bounds} red=({red.R},{red.G},{red.B},{red.A}) blue=({blue.R},{blue.G},{blue.B},{blue.A}) outsideA={outside.A} clear/solid/partial={clear}/{solid}/{partial}");
            }

            // ---- 8. sourceRegion overload + clip + off-clip null.
            using (var stripes = new Bitmap(40, 20, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < 20; y++)
                    for (int x = 0; x < 40; x++)
                        stripes.SetPixel(x, y, x < 20 ? Color.FromArgb(255, 220, 30, 30) : Color.FromArgb(255, 30, 60, 220));
                using var layer = new Bitmap(220, 110, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(layer)) g.DrawImageUnscaled(stripes, 30, 20);
                var q = PerspectiveQuad.FromRectangle(new RectangleF(60, 40, 40, 20));
                using var whole = Warp(stripes, q, out Point atWhole);
                using var region = Warp(layer, new Rectangle(30, 20, 40, 20), q, out Point atRegion);
                int mismatch = 0;
                if (whole == null || region == null || atWhole != new Point(60, 40) || atRegion != atWhole) mismatch = -1;
                else
                    for (int y = 0; y < whole.Height; y++)
                        for (int x = 0; x < whole.Width; x++)
                            if (whole.GetPixel(x, y).ToArgb() != region.GetPixel(x, y).ToArgb()) mismatch++;
                Check("warp sourceRegion matches cropped source", mismatch == 0, mismatch < 0 ? "bounds mismatch" : $"mismatches={mismatch}");

                // Quad pixel bounds are x 60..100, y 40..60.
                using var clipped = Warp(stripes, q, out Point atClip, new Rectangle(80, 50, 30, 20));
                using var empty = Warp(stripes, q, out _, new Rectangle(150, 80, 20, 10));
                bool clipPass = clipped != null && atClip == new Point(80, 50) && clipped.Size == new Size(20, 10) && empty == null;
                Check("warp clip bounds", clipPass,
                    clipped == null ? "clipped null" : $"at={atClip} size={clipped.Size} offClipNull={empty == null}");
            }

            sb.AppendLine($"selftest ms={clock.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            ok = false;
            sb.AppendLine("FAIL selftest exception · " + ex.GetType().Name + ": " + ex.Message);
        }
        report = sb.ToString().TrimEnd();
        return ok;
    }

    static FontFamily SelftestFamily()
    {
        try { return new FontFamily("Segoe UI"); }
        catch (ArgumentException) { return FontFamily.GenericSansSerif; }
    }

    // Rasterises text onto a transparent bitmap and crops to its exact ink box.
    static Bitmap RenderTightText(string text, float pixelSize, Color ink)
    {
        using var temp = new Bitmap(720, 180, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(temp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            using var family = SelftestFamily();
            using var font = new Font(family, pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(ink);
            g.DrawString(text, font, brush, 12f, 12f, StringFormat.GenericTypographic);
        }
        int x0 = temp.Width, y0 = temp.Height, x1 = -1, y1 = -1;
        for (int y = 0; y < temp.Height; y++)
            for (int x = 0; x < temp.Width; x++)
                if (temp.GetPixel(x, y).A != 0)
                {
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
        if (x1 < x0) return new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        return temp.Clone(Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1), PixelFormat.Format32bppPArgb);
    }

    // Draws a synthetic text line already warped into truth onto a flat canvas
    // and returns the tight bounding box of the quad as the detected line box.
    static Bitmap RenderPerspectiveLine(string text, PerspectiveQuad truth, int width, int height, out Rectangle lineBox)
    {
        using var ink = RenderTightText(text, 38f, Color.FromArgb(255, 26, 30, 38));
        var canvas = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.FromArgb(242, 240, 236));
            using var warped = Warp(ink, truth, out Point at);
            if (warped != null) g.DrawImageUnscaled(warped, at.X, at.Y);
        }
        float minX = Math.Min(Math.Min(truth.TopLeft.X, truth.TopRight.X), Math.Min(truth.BottomRight.X, truth.BottomLeft.X));
        float maxX = Math.Max(Math.Max(truth.TopLeft.X, truth.TopRight.X), Math.Max(truth.BottomRight.X, truth.BottomLeft.X));
        float minY = Math.Min(Math.Min(truth.TopLeft.Y, truth.TopRight.Y), Math.Min(truth.BottomRight.Y, truth.BottomLeft.Y));
        float maxY = Math.Max(Math.Max(truth.TopLeft.Y, truth.TopRight.Y), Math.Max(truth.BottomRight.Y, truth.BottomLeft.Y));
        lineBox = Rectangle.FromLTRB((int)Math.Floor(minX), (int)Math.Floor(minY), (int)Math.Ceiling(maxX), (int)Math.Ceiling(maxY));
        return canvas;
    }

    static float LineY(PointF a, PointF b, float x) => a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X);

    // Tight rectangle of pixels differing from bg inside a search region.
    static Rectangle InkBox(Bitmap image, int bg, int left, int top, int right, int bottom)
    {
        int x0 = right, y0 = bottom, x1 = left - 1, y1 = top - 1;
        for (int y = Math.Max(0, top); y < Math.Min(image.Height, bottom); y++)
            for (int x = Math.Max(0, left); x < Math.Min(image.Width, right); x++)
                if (Frame.Diff(image.GetPixel(x, y).ToArgb() & 0xffffff, bg) > 24)
                {
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
        return x1 < x0 ? Rectangle.Empty : Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1);
    }
}
