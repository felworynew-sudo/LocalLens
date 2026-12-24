using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LocalLens;

internal static class SignFlowTests
{
    const int W = 700, H = 360;
    // Plate and surround stay within LabelPatch.Extract's background tolerance
    // on purpose: the fixture is about text flow, not sign/edge segmentation.
    static readonly Color Canvas = Color.FromArgb(18, 26, 36);
    static readonly Color Plate = Color.FromArgb(24, 38, 52);
    static readonly Color Ink = Color.White;

    internal static void Run(Action<bool, string> require)
    {
        // Same tilted geometry as the known Settings Menu plane fixture, scaled
        // to a wider synthetic sign and framed by a generated sign plate.
        PointF[] originalQuad =
        {
            new(110, 85), new(535, 135), new(535, 177.5f), new(110, 145)
        };
        // A contrasting background is visible in the corners of the OCR
        // rectangle. Neither the plate nor its surround may become glyphs.
        using(var road=Render("ROAD CLOSED",Expand(originalQuad,1.38f),originalQuad,Ink,null,true)){
            var roadFrame=new Frame(road);
            var first=LabelPatch.Extract(roadFrame,new Rectangle(100,75,445,113),"ROAD CLOSED",false)?.WithPlane(roadFrame);
            require(first?.Plane!=null,"road sign with contrasting surround has a plane");
            if(first?.Plane!=null){
                foreach(var q in new[]{Transform(originalQuad,1.08f,1.05f,1.2f,12,4),Transform(originalQuad,.93f,1.07f,2.1f,16,8,-.07f)}){
                    using var next=Render("ROAD CLOSED",Expand(q,1.38f),q,Ink,null,true);
                    var pixels=new Frame(next);
                    var ok=SignFlow.TryRelocate(first,pixels,new Point(12,4),Point.Empty,out var tracked);
                    int leak=ok?tracked.Mask.Count(m=>pixels.At(m.X,m.Y)==(Color.FromArgb(18,20,26).ToArgb()&0xffffff)):-1;
                    require(ok&&tracked.Plane!=null&&leak==0,
                        $"road sign keeps background out of mask, width {Bounds(q).Width:F0}, match {ok}, plane {tracked?.Plane!=null}, leak {leak}");
                }
            }
        }
        using var originalBitmap = Render("SETTINGS MENU", Expand(originalQuad, 1.6f), originalQuad, Ink, null);
        var originalFrame = new Frame(originalBitmap);
        var original = LabelPatch.Extract(originalFrame, new Rectangle(100, 75, 445, 113), "SETTINGS MENU", false)
            ?.WithPlane(originalFrame);
        require(original is not null && original.Plane is not null, "sign flow fixture extracts a planar patch");
        if (original?.Plane is null) return;

        // Movement 1: scale + translation; previous and velocity are offsets in
        // Motion.Track convention, so predicted translation is (12, 4).
        var movedQuad = Transform(originalQuad, 1.08f, 1.05f, 1.2f, 12f, 4f);
        using (var movedBitmap = Render("SETTINGS MENU", Expand(movedQuad, 1.6f), movedQuad, Ink, null))
        {
            var movedFrame = new Frame(movedBitmap);
            var region=new Rectangle(46,45,590,225);
            var crop=new Frame(movedFrame,region);
            bool found=SignFlow.TryRelocate(original,crop,new Point(8-region.X,4-region.Y),new Point(4,0),out var cropped);
            require(found&&cropped.Plane!=null&&Motion.Track(Motion.Shift(cropped,region.X,region.Y),movedFrame,Point.Empty)==Point.Empty,
                "sign flow rechecks worker crop in live frame coordinates");
            require(found&&Motion.Track(Motion.Shift(cropped,region.X,region.Y),originalFrame,Point.Empty)==null,
                "sign flow rejects outdated worker result");
            bool ok = SignFlow.TryRelocate(original, movedFrame, new Point(8, 4), new Point(4, 0), out var moved);
            require(ok && moved is not null, "sign flow relocates scaled and translated sign");
            if (ok && moved is not null)
            {
                require(moved.Text == original.Text, "sign flow retains label text");
                require(!ReferenceEquals(moved.Mask, original.Mask) && !ReferenceEquals(moved.Samples, original.Samples),
                    "sign flow returns fresh mask and samples");
                require(moved.Box.Width > original.Box.Width + 8 && moved.Box.Height >= original.Box.Height - 2,
                    $"sign flow follows scale change {original.Box.Width}x{original.Box.Height} -> {moved.Box.Width}x{moved.Box.Height}");
                double ecx = original.Box.X + original.Box.Width / 2.0 + 12;
                double ecy = original.Box.Y + original.Box.Height / 2.0 + 4;
                double mcx = moved.Box.X + moved.Box.Width / 2.0, mcy = moved.Box.Y + moved.Box.Height / 2.0;
                require(Math.Abs(mcx - ecx) < 16 && Math.Abs(mcy - ecy) < 16,
                    $"sign flow lands near predicted centre ({mcx:F1},{mcy:F1}) vs ({ecx:F1},{ecy:F1})");
                bool samplesFresh = moved.Samples.Length > 0;
                foreach (var s in moved.Samples)
                    if ((uint)s.X >= (uint)W || (uint)s.Y >= (uint)H || movedFrame.At(s.X, s.Y) != s.Value)
                    { samplesFresh = false; break; }
                require(samplesFresh, "sign flow samples are re-extracted from current frame");
                require(moved.Plane is not null, "sign flow reapplies WithPlane to relocated tilted sign");
            }
        }

        // Movement 2: rotation, anisotropic scale, shear and a modest perspective
        // change (left side shorter, right side taller) keep the sign planar.
        var tiltedQuad = Transform(originalQuad, 0.93f, 1.07f, 2.1f, 16f, 8f, -0.07f);
        tiltedQuad[0].Y += 3f; tiltedQuad[3].Y -= 3f;
        tiltedQuad[1].Y -= 3f; tiltedQuad[2].Y += 3f;
        using (var tiltedBitmap = Render("SETTINGS MENU", Expand(tiltedQuad, 1.6f), tiltedQuad, Ink, null))
        {
            var tiltedFrame = new Frame(tiltedBitmap);
            bool ok = SignFlow.TryRelocate(original, tiltedFrame, new Point(16, 8), Point.Empty, out var tilted);
            require(ok && tilted is not null && tilted.Text == original.Text,
                "sign flow relocates tilted, anisotropically scaled sign");
            if (ok && tilted is not null)
            {
                double ecx = original.Box.X + original.Box.Width / 2.0 + 16;
                double ecy = original.Box.Y + original.Box.Height / 2.0 + 8;
                double mcx = tilted.Box.X + tilted.Box.Width / 2.0, mcy = tilted.Box.Y + tilted.Box.Height / 2.0;
                require(tilted.Box.Width >= 320 && Math.Abs(mcx - ecx) < 18 && Math.Abs(mcy - ecy) < 18,
                    $"sign flow tilted bounds land in place {tilted.Box}");
            }
        }

        // Movement 3: a true perspective change (the two sides change relative
        // height, so an affine model alone would not fit) plus translation.
        PointF[] perspectiveQuad =
        {
            new(124, 94), new(548, 137), new(548, 185), new(124, 147)
        };
        using (var perspectiveBitmap = Render("SETTINGS MENU", Expand(perspectiveQuad, 1.6f), perspectiveQuad, Ink, null))
        {
            var perspectiveFrame = new Frame(perspectiveBitmap);
            bool ok = SignFlow.TryRelocate(original, perspectiveFrame, new Point(10, 4), new Point(4, 2), out var skewed);
            require(ok && skewed is not null && skewed.Text == original.Text,
                "sign flow relocates modest perspective tilt change");
            if (ok && skewed is not null)
            {
                double ecx = original.Box.X + original.Box.Width / 2.0 + 14;
                double ecy = original.Box.Y + original.Box.Height / 2.0 + 6;
                double mcx = skewed.Box.X + skewed.Box.Width / 2.0, mcy = skewed.Box.Y + skewed.Box.Height / 2.0;
                require(Math.Abs(mcx - ecx) < 18 && Math.Abs(mcy - ecy) < 18,
                    $"sign flow perspective bounds land in place {skewed.Box}");
            }
        }

        // False positive: a different word at a plausible transformed location.
        var wrongQuad = Transform(originalQuad, 1.04f, 1.04f, 0.6f, 14f, 6f);
        using (var wrongBitmap = Render("WRONG LABEL", Expand(wrongQuad, 1.6f), wrongQuad, Ink, null))
        {
            var wrongFrame = new Frame(wrongBitmap);
            require(!SignFlow.TryRelocate(original, wrongFrame, new Point(14, 6), Point.Empty, out _),
                "sign flow rejects a different word");
        }

        // False positive: only a prefix overlaps the old line; the rest is gone.
        var partialQuad = Transform(originalQuad, 1.02f, 1.02f, 0.8f, 12f, 4f);
        var prefixQuad = LeftPart(partialQuad, 0.52f);
        using (var partialBitmap = Render("SETTINGS", Expand(partialQuad, 1.6f), prefixQuad, Ink, null))
        {
            var partialFrame = new Frame(partialBitmap);
            require(!SignFlow.TryRelocate(original, partialFrame, new Point(12, 4), Point.Empty, out _),
                "sign flow rejects partial overlapping wording");
        }

        // False positive: opaque object across the middle of an otherwise matching sign.
        var occQuad = Transform(originalQuad, 1.05f, 1.04f, 1.0f, 12f, 4f);
        var occBounds = Bounds(occQuad);
        var occluder = Rectangle.Round(new RectangleF(
            occBounds.Left + occBounds.Width * 0.36f, occBounds.Top - 6,
            occBounds.Width * 0.28f, occBounds.Height + 12));
        using (var occBitmap = Render("SETTINGS MENU", Expand(occQuad, 1.6f), occQuad, Ink, occluder))
        {
            var occFrame = new Frame(occBitmap);
            require(!SignFlow.TryRelocate(original, occFrame, new Point(12, 4), Point.Empty, out _),
                "sign flow rejects occluded sign");
        }

        // False positive: same shape, wrong foreground colour.
        var colourQuad = Transform(originalQuad, 1.03f, 1.03f, 0.5f, 10f, 2f);
        using (var colourBitmap = Render("SETTINGS MENU", Expand(colourQuad, 1.6f), colourQuad,
            Color.FromArgb(255, 190, 60), null))
        {
            var colourFrame = new Frame(colourBitmap);
            require(!SignFlow.TryRelocate(original, colourFrame, new Point(10, 2), Point.Empty, out _),
                "sign flow rejects recoloured text");
        }

        // False positive: empty sign plate must never be accepted by geometry alone.
        var blankQuad = Transform(originalQuad, 1.04f, 1.04f, 0.8f, 14f, 4f);
        using (var blankBitmap = Render(null, Expand(blankQuad, 1.6f), blankQuad, Ink, null))
        {
            var blankFrame = new Frame(blankBitmap);
            require(!SignFlow.TryRelocate(original, blankFrame, new Point(14, 4), Point.Empty, out _),
                "sign flow never moves onto a blank surface");
        }
    }

    static Bitmap Render(string? text, PointF[] plate, PointF[] textQuad, Color ink, Rectangle? occluder,bool contrasting=false)
    {
        var bmp = new Bitmap(W, H, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(contrasting?Color.FromArgb(18,20,26):Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var outline = new[] { plate[0], plate[1], plate[2], plate[3] };
        using (var plateBrush = new SolidBrush(contrasting?Color.FromArgb(26,64,84):Plate)) g.FillPolygon(plateBrush, outline);
        if (text is not null)
        {
            using var path = new GraphicsPath(FillMode.Winding);
            path.AddString(text, FontFamily.GenericSansSerif, (int)FontStyle.Bold, 48f,
                PointF.Empty, StringFormat.GenericTypographic);
            var src = path.GetBounds();
            // GraphicsPath.Warp order is TL, TR, BL, BR; quads here are TL, TR, BR, BL.
            path.Warp(new[] { textQuad[0], textQuad[1], textQuad[3], textQuad[2] }, src);
            using var brush = new SolidBrush(ink);
            g.FillPath(brush, path);
        }
        if (occluder is Rectangle r && r.Width > 0 && r.Height > 0)
        {
            using var block = new SolidBrush(Color.FromArgb(12, 14, 20));
            g.FillRectangle(block, r);
        }
        return bmp;
    }

    static PointF[] Expand(PointF[] q, float factor)
    {
        float cx = (q[0].X + q[1].X + q[2].X + q[3].X) / 4f;
        float cy = (q[0].Y + q[1].Y + q[2].Y + q[3].Y) / 4f;
        var r = new PointF[4];
        for (int i = 0; i < 4; i++)
            r[i] = new(cx + (q[i].X - cx) * factor, cy + (q[i].Y - cy) * factor);
        return r;
    }

    static PointF[] Transform(PointF[] q, float sx, float sy, float deg, float dx, float dy, float shear = 0f)
    {
        float cx = (q[0].X + q[1].X + q[2].X + q[3].X) / 4f;
        float cy = (q[0].Y + q[1].Y + q[2].Y + q[3].Y) / 4f;
        double rad = deg * Math.PI / 180.0, cos = Math.Cos(rad), sin = Math.Sin(rad);
        var r = new PointF[4];
        for (int i = 0; i < 4; i++)
        {
            double x = (q[i].X - cx) * sx, y = (q[i].Y - cy) * sy;
            x += shear * y;
            r[i] = new((float)(cx + x * cos - y * sin + dx), (float)(cy + x * sin + y * cos + dy));
        }
        return r;
    }

    static PointF[] LeftPart(PointF[] q, float fraction)
    {
        return new[]
        {
            q[0], Lerp(q[0], q[1], fraction), Lerp(q[3], q[2], fraction), q[3]
        };
    }

    static PointF Lerp(PointF a, PointF b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    static RectangleF Bounds(PointF[] q)
    {
        float l = q[0].X, t = q[0].Y, r = q[0].X, b = q[0].Y;
        for (int i = 1; i < q.Length; i++)
        {
            l = Math.Min(l, q[i].X); t = Math.Min(t, q[i].Y);
            r = Math.Max(r, q[i].X); b = Math.Max(b, q[i].Y);
        }
        return RectangleF.FromLTRB(l, t, r, b);
    }
}
