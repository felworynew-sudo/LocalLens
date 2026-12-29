using System.Collections.Generic;
using System.Drawing;

namespace LocalLens;

// Deterministic synthetic tests for the pure scroll-row planner, accumulator,
// stale-result validation and crop-to-frame coordinate conversion.
internal static class ScrollRowsTests
{
    static ScrollRow[] MakeRows(int left, int width, int[] currentTops, int height, int dy, long now)
    {
        var rows = new ScrollRow[currentTops.Length];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = new ScrollRow(new Rectangle(left + 20, currentTops[i], width - 40, height), new Point(0, dy), now);
        return rows;
    }

    static LabelPatch MakePatch(Rectangle box)
    {
        var mask = new List<(int X, int Y, int Background)>();
        var samples = new List<(int X, int Y, int Value)>();
        for (int gx = 0; gx < 6; gx++)
        {
            int x = box.Left + 4 + gx * 5;
            for (int y = box.Top + 3; y <= box.Top + 10; y++)
            {
                mask.Add((x, y, 0x202020));
                if (y == box.Top + 3 || y == box.Top + 7 || y == box.Top + 10)
                    samples.Add((x, y, 0x00FFFFFF));
            }
        }
        return new LabelPatch(box, "Row", Color.White, mask.ToArray(), samples.ToArray(), false)
        { Layout = new LabelLayout(3, 5, -1) };
    }

    static Frame MakePatchFrame(bool ink)
    {
        var frame = new Frame(new Size(100, 60), out var bitmap);
        using (bitmap)
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.FromArgb(0x20, 0x20, 0x20));
            if (ink)
                for (int gx = 0; gx < 6; gx++)
                    g.FillRectangle(Brushes.White, 24 + gx * 5, 19, 2, 8);
        }
        return frame;
    }

    static ScrollRowsTicket MakeTicket(Frame pixels, IntPtr? h = null, Rectangle? area = null, int version = 7,
        string sourceSetting = "auto", string targetSetting = "ru", string sourceCode = "en",
        Rectangle? crop = null, Size? frameSize = null)
        => new ScrollRowsTicket
        {
            Id = 1, H = h ?? new IntPtr(42), Area = area ?? new Rectangle(100, 100, 1280, 800),
            Version = version, SourceSetting = sourceSetting, TargetSetting = targetSetting, SourceCode = sourceCode,
            Crop = crop ?? new Rectangle(860, 600, 420, 200), FrameSize = frameSize ?? new Size(1280, 800),
            Direction = -1, StartedAt = 100, Pixels = pixels
        };

    internal static void Run(Action<bool, string> require)
    {
        const int W = 1280, H = 800;
        var frameSize = new Size(W, H);

        // A short, still unread word can be the only fresh ink past the
        // existing row. Never synthesize an OCR answer from its position.
        var wordFrame=MakePatchFrame(true);
        var known=new List<(string Text, Rectangle Box)>{("prior",new Rectangle(15,2,40,9))};
        var fresh=ScrollRowsPlanner.MissingInk(wordFrame,-1,14,known);
        require(fresh==new Rectangle(24,19,27,8),"unread lower row measured from real ink");
        require(ScrollRowsPlanner.MissingInk(wordFrame,1,34,new())==fresh,
            "upper row uses the opposite leading edge");
        require(ScrollRowsPlanner.MissingInk(MakePatchFrame(false),-1,14,known).IsEmpty&&
            ScrollRowsPlanner.MissingInk(wordFrame,-1,20,known).IsEmpty,
            "blank and clipped strips have no second read");
        known.Add(("seen",fresh));
        require(ScrollRowsPlanner.MissingInk(wordFrame,-1,14,known).IsEmpty,
            "a word already seen by OCR never earns a retry");
        require(ScrollRowsPlanner.RetryCovers(new Rectangle(16,16,54,16),fresh)&&
            !ScrollRowsPlanner.RetryCovers(new Rectangle(16,16,22,16),fresh)&&
            !ScrollRowsPlanner.RetryCovers(new Rectangle(55,16,54,16),fresh),
            "scaled read must cover the original full-width text");
        require(ScrollRowsPlanner.LaunchGap(40,11)==42&&ScrollRowsPlanner.LaunchGap(40,28)==60&&
            ScrollRowsPlanner.LaunchGap(8,5)==60&&ScrollRowsPlanner.LaunchGap(50,0)==60,
            "only a measured fast reader and a substantial move reduce the launch interval");

        // 1) Five moving entries in the right 420px panel (54px pitch) moved up
        //    by 200px. Pinned left/header rows and an unrelated left-moving row
        //    must be ignored. The crop must cover the bottom 200px of the panel.
        var upRows = new List<ScrollRow>(MakeRows(860, 420, new[] { 330, 384, 438, 492, 546 }, 20, -200, 10));
        upRows.Add(new ScrollRow(new Rectangle(20, 300, 240, 20), Point.Empty, 0));            // fixed left panel
        upRows.Add(new ScrollRow(new Rectangle(100, 10, 600, 30), new Point(0, -200), 0));    // fixed header, stale velocity
        upRows.Add(new ScrollRow(new Rectangle(40, 350, 180, 18), new Point(0, -200), 10));   // unrelated moving node
        var firstCrop=ScrollRowsPlanner.ExtendLeadingEdge(new Rectangle(390,455,350,55),-1,new Size(800,540),default,0,72);
        var laterCrop=ScrollRowsPlanner.ExtendLeadingEdge(new Rectangle(390,425,350,55),-1,new Size(800,540),firstCrop,-1,36);
        require(firstCrop.Bottom==540&&laterCrop.Bottom==540&&laterCrop.Top==425,"small steps keep the exposed lower edge anchored");
        var reversed=ScrollRowsPlanner.ExtendLeadingEdge(new Rectangle(390,105,350,55),1,new Size(800,540),laterCrop,-1,36);
        require(reversed.Top==69&&reversed.Bottom==160,"reversal forgets the previous lower edge");
        var up = ScrollRowsPlanner.Step(upRows.ToArray(), 10, frameSize);
        require(up.HasValue && up.Value.Direction == -1 && up.Value.Rows == 5,
            "planner groups the five upward right-panel rows and ignores pinned/unrelated rows");
        if (up.HasValue)
        {
            var strip = up.Value.Strip;
            require(strip.Contains(new Rectangle(860, 600, 420, 200)),
                "upward scroll strip covers bottom 200px of the right 420px panel (" + strip + ")");
            require(strip.Left >= 860 && strip.Right <= W && strip.Top >= 0 && strip.Bottom <= H,
                "upward scroll strip stays bounded to the inferred panel");
        }

        // 2) Opposite direction: content moved down by 200px; new rows enter at
        //    the top of the same panel. The strip must cover the top 200px.
        var down = ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 234, 288, 342, 396, 450 }, 20, 200, 20), 20, frameSize);
        require(down.HasValue && down.Value.Direction == 1 && down.Value.Rows == 5,
            "planner groups the five downward right-panel rows");
        if (down.HasValue)
        {
            var strip = down.Value.Strip;
            require(strip.Contains(new Rectangle(860, 0, 420, 200)),
                "downward scroll strip covers top 200px of the right 420px panel (" + strip + ")");
            require(strip.Left >= 860 && strip.Right <= W && strip.Top >= 0 && strip.Bottom <= H,
                "downward scroll strip stays bounded to the inferred panel");
        }

        // 3) Nested panel not touching frame edges: inferred panel edges must
        //    bound the crop instead of the frame edges.
        var nested = ScrollRowsPlanner.Step(MakeRows(400, 500, new[] { 210, 260, 310, 360, 410 }, 20, -100, 10), 10, frameSize);
        require(nested.HasValue && nested.Value.Direction == -1, "nested panel planner group");
        if (nested.HasValue)
        {
            var strip = nested.Value.Strip;
            require(strip.Contains(new Rectangle(400, 460, 500, 100)),
                "nested panel crop covers its newly revealed bottom strip (" + strip + ")");
            require(strip.Left == 400 && strip.Right == 900 && strip.Bottom == 560 && strip.Bottom < H,
                "nested panel crop respects inferred left/right/bottom panel edges (" + strip + ")");
        }

        // 4) Reject jitter, horizontal pan, uncorroborated motion and stale rows.
        require(ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 300, 354 }, 20, 1, 10), 10, frameSize) == null,
            "1px jitter is ignored");
        require(ScrollRowsPlanner.Step(new[]
        {
            new ScrollRow(new Rectangle(880, 300, 380, 20), new Point(18, 0), 10),
            new ScrollRow(new Rectangle(880, 354, 380, 20), new Point(18, 0), 10)
        }, 10, frameSize) == null, "horizontal pan is ignored");
        require(ScrollRowsPlanner.Step(new[]
        {
            new ScrollRow(new Rectangle(880, 300, 380, 20), new Point(0, 40), 10),
            new ScrollRow(new Rectangle(880, 354, 380, 20), new Point(0, -40), 10)
        }, 10, frameSize) == null, "opposite single-row movement is uncorroborated");
        require(ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 330, 384 }, 20, -40, 10)[..1], 10, frameSize) == null,
            "a single moving row is uncorroborated");
        require(ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 330, 384 }, 20, -40, 9), 10, frameSize) == null,
            "rows whose LastMovedAt is not now are ignored");
        require(ScrollRowsPlanner.Step(Array.Empty<ScrollRow>(), 10, frameSize) == null,
            "a wheel tick without verified row motion starts nothing");

        // 5) Accumulator merges same-direction frames and resets on rapid reversal.
        var acc = new ScrollRowsAccumulator();
        acc.Add(up!.Value, frameSize, 10);
        require(acc.Ready && acc.Direction == -1 && acc.Region.Contains(new Rectangle(860, 600, 420, 200)),
            "accumulator ready after the real upward scroll strip");
        var reverseStep = ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 200, 254, 308, 362, 416 }, 20, 4, 20), 20, frameSize);
        require(reverseStep.HasValue && reverseStep.Value.Direction == 1, "small reverse step detected");
        if (reverseStep.HasValue)
        {
            acc.Add(reverseStep.Value, frameSize, 20);
            require(acc.Direction == 1 && !acc.Ready && acc.Region == reverseStep.Value.Strip && acc.Region.Bottom < H,
                "rapid reversal drops the old strip and old travel, not ready yet");
            var continueReverse = ScrollRowsPlanner.Step(MakeRows(860, 420, new[] { 210, 264, 318, 372, 426 }, 20, 6, 30), 30, frameSize);
            require(continueReverse.HasValue && continueReverse.Value.Direction == 1, "continued reverse step detected");
            if (continueReverse.HasValue)
            {
                acc.Add(continueReverse.Value, frameSize, 30);
                require(!acc.Expire(85)&&acc.KnownEdge==210,
                    "a delayed capture retains the latest measured visible boundary");
                require(acc.Ready && acc.Direction == 1 && acc.Travel == 10 &&
                    acc.Region.Top == reverseStep.Value.Strip.Top && acc.Region.Bottom == continueReverse.Value.Strip.Bottom,
                    "continued reverse direction accumulates into one bounded strip (" + acc.Region + ")");
            }
        }
        acc.Consume();
        require(!acc.HasPending && !acc.Ready && acc.Direction == 0 && acc.KnownEdge==-1, "accumulator consume clears pending work");

        // 6) Crop clamp keeps the leading edge and enforces area limits.
        var big = new Rectangle(0, 0, 1000, 700);
        var clampBottom = ScrollRowsPlanner.ClampRegion(big, -1, frameSize);
        var clampTop = ScrollRowsPlanner.ClampRegion(big, 1, frameSize);
        require(clampBottom.Width <= ScrollRowsPlanner.MaxCropWidth &&
            clampBottom.Height <= ScrollRowsPlanner.MaxCropHeight &&
            (long)clampBottom.Width * clampBottom.Height <= ScrollRowsPlanner.MaxCropArea &&
            clampBottom.Bottom == big.Bottom, "crop clamp bounds upward-reveal region keeping bottom leading edge");
        require(clampTop.Width <= ScrollRowsPlanner.MaxCropWidth &&
            clampTop.Height <= ScrollRowsPlanner.MaxCropHeight &&
            (long)clampTop.Width * clampTop.Height <= ScrollRowsPlanner.MaxCropArea &&
            clampTop.Top == big.Top, "crop clamp bounds downward-reveal region keeping top leading edge");

        // 7) Truncated OCR boxes at artificial crop edges are rejected; real
        //    frame edges are not treated as artificial.
        var crop = new Rectangle(860, 600, 420, 200);
        require(ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(0, 10, 80, 18), crop, frameSize),
            "left artificial crop edge truncation rejected");
        require(ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(10, 0, 80, 18), crop, frameSize),
            "top artificial crop edge truncation rejected");
        require(!ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(340, 10, 80, 18), crop, frameSize),
            "box touching the real bottom/right frame edge is not an artificial crop cut");
        require(!ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(300, 170, 100, 18), crop, frameSize),
            "box touching real frame bottom is not an artificial crop cut");
        require(!ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(20, 20, 100, 18), crop, frameSize),
            "interior OCR box is kept");
        var nestedCrop = new Rectangle(400, 120, 500, 440);
        require(ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(420, 431, 60, 9), nestedCrop, frameSize),
            "nested panel bottom crop cut rejected");
        require(ScrollRowsPlanner.IsTruncatedAtCropEdge(new Rectangle(420, 100, 80, 18), nestedCrop, frameSize),
            "nested panel right crop cut rejected");

        // 8) Crop-to-frame coordinate conversion via Motion.Shift preserves
        //    box, mask, samples and layout bounds; original patch stays intact.
        var localPatch = MakePatch(new Rectangle(10, 12, 40, 18));
        var placed = ScrollRowsPlanner.TranslatePatch(localPatch, crop);
        var expectedBounds = new Rectangle(870 - 3, 612, 40 + 3 + 5, 18);
        require(placed.Box == new Rectangle(870, 612, 40, 18), "patch box translated back to frame coordinates");
        require(placed.Mask[0].X == localPatch.Mask[0].X + crop.X &&
            placed.Mask[0].Y == localPatch.Mask[0].Y + crop.Y &&
            placed.Samples[0].X == localPatch.Samples[0].X + crop.X &&
            placed.Samples[0].Y == localPatch.Samples[0].Y + crop.Y,
            "mask and sample coordinates translated back");
        require(placed.Layout.Bounds(placed.Box) == expectedBounds && localPatch.Box == new Rectangle(10, 12, 40, 18),
            "layout bounds translated and original patch unchanged");
        require(ScrollRowsPlanner.PatchInsideFrame(placed, frameSize), "translated patch inside frame");
        var outsidePatch = ScrollRowsPlanner.TranslatePatch(localPatch, new Rectangle(1260, 780, 20, 20));
        require(!ScrollRowsPlanner.PatchInsideFrame(outsidePatch, frameSize), "patch outside frame rejected");

        // 9) Pixel validity re-check rejects stale OCR results.
        var livePatch = MakePatch(new Rectangle(20, 16, 40, 18));
        var freshFrame = MakePatchFrame(true);
        var staleFrame = MakePatchFrame(false);
        require(ScrollRowsPlanner.PatchStillValid(livePatch, freshFrame), "fresh crop patch passes pixel validity");
        require(!ScrollRowsPlanner.PatchStillValid(livePatch, staleFrame), "stale crop patch fails pixel validity");

        // 10) Ticket/state validation: h, version, area, settings, source pair,
        //     OCR switch and established source must all match on UI.
        var ticketPixels = MakePatchFrame(false);
        var validTicket = MakeTicket(ticketPixels);
        bool Valid(ScrollRowsTicket t, IntPtr? h = null, Rectangle? area = null, int version = 7,
            string ss = "auto", string ts = "ru", string sc = "en", int lang = 1, bool ocr = true,
            bool disposed = false, string? issue = null)
            => ScrollRowsPlanner.TicketMatches(t, disposed, h ?? new IntPtr(42), area ?? new Rectangle(100, 100, 1280, 800),
                version, ss, ts, sc, lang, ocr, issue);
        require(Valid(validTicket), "valid ticket matches current UI state");
        require(!Valid(validTicket, h: new IntPtr(43)), "ticket rejected for different target hwnd");
        require(!Valid(validTicket, version: 8), "ticket rejected for different generation/version");
        require(!Valid(validTicket, area: new Rectangle(101, 100, 1280, 800)), "ticket rejected for moved area");
        require(!Valid(validTicket, area: new Rectangle(100, 100, 1280, 790)), "ticket rejected for resized area");
        require(!Valid(validTicket, ss: "ru"), "ticket rejected for changed source setting");
        require(!Valid(validTicket, ts: "de"), "ticket rejected for changed target setting");
        require(!Valid(validTicket, sc: "fr"), "ticket rejected for changed effective source");
        require(!Valid(validTicket, lang: 0) && !Valid(validTicket, lang: 2), "ticket rejected for unestablished source");
        require(!Valid(validTicket, ocr: false), "ticket rejected when OCR disabled");
        require(!Valid(validTicket, disposed: true), "ticket rejected after dispose");
        require(!Valid(validTicket, issue: "missing pack"), "ticket rejected while language issue active");
        require(!Valid(MakeTicket(ticketPixels, crop: new Rectangle(900, 600, 420, 200))),
            "ticket crop outside frame rejected");
        require(!Valid(MakeTicket(ticketPixels, crop: new Rectangle(0, 0, 640, 300))),
            "ticket crop over area limit rejected");
        require(!Valid(MakeTicket(ticketPixels, frameSize: new Size(1280, 780))),
            "ticket frame size mismatch rejected");
        require(ScrollRowsPlanner.CanLaunch("auto", "ru", "en", 1, true, null), "fast OCR allowed for established en->ru OCR");
        require(!ScrollRowsPlanner.CanLaunch("auto", "ru", "en", 0, true, null), "fast OCR blocked before source established");
        require(!ScrollRowsPlanner.CanLaunch("auto", "ru", "en", 1, false, null), "fast OCR blocked when OCR disabled");
        require(!ScrollRowsPlanner.CanLaunch("auto", "ru", "en", 1, true, "issue"), "fast OCR blocked on language issue");
        require(!ScrollRowsPlanner.CanLaunch("auto", "ru", "de", 1, true, null), "fast OCR budget limited to en/ru OCR");
        require(!ScrollRowsPlanner.CanLaunch("ru", "ru", "en", 1, true, null), "fast OCR blocked when source setting disagrees");
        require(!ScrollRowsPlanner.CanLaunch("auto", "ru", "ru", 1, true, null), "fast OCR blocked when source equals target");
    }
}
