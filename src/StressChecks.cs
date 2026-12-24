using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;

namespace LocalLens;

// Exercises the real tracker and tile cache without a desktop, input events,
// network, OCR provider, or frame deadlines. All offsets are physical pixels.
internal static class StressChecks
{
    const int W=560,H=356;
    static readonly Rectangle Header=new(25,8,316,44);
    static readonly Rectangle Small=new(96,105,360,44);
    static readonly Rectangle Large=new(96,226,360,68);
    static readonly Rectangle[] Rows=[Header,Small,Large];
    static readonly string[] Labels=["Preferences","Download","Continue"];
    static readonly string[] Translations=["Настройки","Загрузка","Далее"];

    // Include a few duplicate frames at the ends of flings. Fast reversals
    // deliberately make the previous displacement a poor location hint.
    static readonly Point[][] Paths=[
        [new(0,-29),new(0,23),new(0,-27),new(0,25),new(0,-24),new(0,2),
         new(0,28),new(0,28),new(0,-26),new(0,16),new(0,0),new(0,0)],
        [new(-67,0),new(-34,0),new(38,0),new(74,0),new(15,0),new(-55,0),
         new(-71,0),new(-71,0),new(-14,0),new(51,0),new(0,0),new(0,0)],
        [new(1,-1),new(-1,1),new(-1,0),new(0,1),new(1,1),new(1,1),
         new(-1,-1),new(1,0),new(0,0),new(1,-1),new(0,0),new(0,0)],
        [new(6,5),new(19,14),new(34,24),new(37,25),new(31,18),new(16,3),
         new(-6,-9),new(-25,-20),new(-24,-18),new(-14,-10),new(0,0),new(0,0)]
    ];

    enum Surface { Flat, Gradient, StripedNoise }
    enum Content { Original, Different, Empty, Enlarged }

    static Frame MakeFrame(Surface surface,Content content)
    {
        var image=new Frame(new Size(W,H),out var bitmap);
        using(bitmap){
            Array.Fill(image.Pixels,Color.FromArgb(8,13,22).ToArgb());
            for(int i=0;i<Rows.Length;i++){
                var b=Rows[i];
                for(int y=b.Top;y<b.Bottom;y++){
                    for(int x=b.Left;x<b.Right;x++){
                        // Keep the detail within a few colour levels of the
                        // panel fill. Ink, not wallpaper, is the tracked signal.
                        int texture=surface switch{
                            Surface.Gradient=>12*(x-b.Left)/b.Width+4*(y-b.Top)/b.Height,
                            Surface.StripedNoise=>((x+3*y)%19<3?6:0)+((x*31+y*23+x*y)%5),
                            _=>0
                        };
                        image.Pixels[y*W+x]=Color.FromArgb(32+texture,46+texture,68+texture).ToArgb();
                    }
                }
            }
            using var g=Graphics.FromImage(bitmap);
            g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            using var format=new StringFormat(StringFormat.GenericTypographic){
                Alignment=StringAlignment.Near,LineAlignment=StringAlignment.Center
            };
            for(int i=0;i<Rows.Length;i++){
                if(i!=0&&content==Content.Empty)continue;
                var b=Rows[i];
                int px=i==0?20:i==1?16:31;
                if(i!=0&&content==Content.Enlarged)px=i==1?23:43;
                using var font=new Font("Segoe UI",px,i==0?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel);
                string text=i!=0&&content==Content.Different?(i==1?"Keyboard":"Language"):Labels[i];
                g.DrawString(text,font,Brushes.White,new PointF(b.Left+16,b.Top+b.Height/2),format);
            }
        }
        return image;
    }

    static LabelPatch? Extract(Frame source,int i)
    {
        var b=Rectangle.Inflate(Rows[i],-5,-3);
        var p=LabelPatch.Extract(source,b,Labels[i],false);
        return p==null?null:p with{Layout=LabelLayout.FindRoom(source,p)};
    }

    static void CopyPanel(Frame source,Frame live,Point offset)
    {
        // Move the entire row, including its nonuniform fill. The fixed title
        // and the gap between the rows must not move along with the panel.
        Array.Fill(live.Pixels,source.Pixels[0],Header.Bottom*W,(H-Header.Bottom)*W);
        for(int i=1;i<Rows.Length;i++){
            var b=Rows[i];
            for(int y=b.Top;y<b.Bottom;y++)
                Array.Copy(source.Pixels,y*W+b.Left,live.Pixels,(y+offset.Y)*W+b.Left+offset.X,b.Width);
        }
    }

    public static void Run(Action<bool,string> require,TextWriter report)
    {
        foreach(var surface in Enum.GetValues<Surface>())Exercise(surface,require,report);
    }

    static void Exercise(Surface surface,Action<bool,string> require,TextWriter report)
    {
        var source=MakeFrame(surface,Content.Original);
        var live=new Frame(source);
        var patches=new LabelPatch[Rows.Length];
        for(int i=0;i<Rows.Length;i++){
            var patch=Extract(source,i);
            if(patch==null){require(false,$"stress {surface} cannot extract {Labels[i]}");return;}
            patches[i]=patch;
        }
        if(surface==Surface.Flat)
            require(patches[2].Layout is {Anchor:-1,Right:>30},"stress wide control reserves space on the right");

        Point[] previous=new Point[Rows.Length],speed=new Point[Rows.Length];
        var ids=new ulong[Rows.Length];
        var tiles=new LineTiles();
        var timings=new List<double>(Paths.Sum(path=>path.Length));
        int frames=0,dropped=0,misplaced=0,pinned=0,skipped=0,rebuilt=0,incorrectOrigin=0;
        int falsePositives=0,recovered=0,invalidScale=0,expired=0;
        long allocations=0;
        try{
            for(int scenario=0;scenario<Paths.Length;scenario++){
                int failuresBefore=dropped+misplaced;
                foreach(Point offset in Paths[scenario]){
                    CopyPanel(source,live,offset);
                    tiles.BeginFrame();
                    long bytes=GC.GetAllocatedBytesForCurrentThread();
                    long start=Stopwatch.GetTimestamp();
                    for(int i=0;i<Rows.Length;i++){
                        var p=patches[i];
                        // The fixed header gets a deliberately misleading
                        // velocity as it would under a global scroll estimate.
                        Point velocity=i==0?speed[1]:speed[i];
                        if(Motion.Track(p,live,previous[i],velocity) is not Point found){
                            dropped++;continue;
                        }
                        if(found!=(i==0?Point.Empty:offset))misplaced++;
                        else if(i==0)pinned++;
                        speed[i]=new Point(found.X-previous[i].X,found.Y-previous[i].Y);
                        previous[i]=found;
                        if(!tiles.Prepare(new Size(W,H),p,Translations[i],found,out var tile,out var pos,out var id)){
                            skipped++;continue;
                        }
                        var room=p.Layout.Bounds(p.Box);
                        if(pos!=new Point(room.Left-1+found.X,room.Top+found.Y)||
                            tile.Width!=room.Width+2||tile.Height!=room.Height)incorrectOrigin++;
                        if(ids[i]!=0&&id!=ids[i])rebuilt++;
                        ids[i]=id;
                    }
                    double elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if(frames++!=0){
                        timings.Add(elapsed);
                        allocations+=GC.GetAllocatedBytesForCurrentThread()-bytes;
                    }
                    tiles.EndFrame();
                }
                if(dropped+misplaced!=failuresBefore)
                    report.WriteLine($"Stress {surface} path {scenario}: {dropped+misplaced-failuresBefore} tracking failures");
            }

            foreach(var kind in new[]{Content.Different,Content.Empty,Content.Enlarged}){
                var changed=MakeFrame(surface,kind);
                tiles.BeginFrame();
                for(int i=1;i<Rows.Length;i++){
                    if(Motion.Track(patches[i],changed,Point.Empty) is not null)falsePositives++;
                    if(kind!=Content.Enlarged)continue;
                    // A UI scale change must use fresh geometry. Never stretch
                    // the old tile or blindly keep it while waiting for OCR.
                    var fresh=Extract(changed,i);
                    if(fresh==null||fresh.Box.Height<=patches[i].Box.Height||
                       Motion.Track(fresh,changed,Point.Empty)!=Point.Empty||
                       !tiles.Prepare(new Size(W,H),fresh,Translations[i],Point.Empty,out _,out _,out var newId)||
                       newId==ids[i])invalidScale++;
                }
                tiles.EndFrame();
                tiles.BeginFrame();
                for(int i=1;i<Rows.Length;i++){
                    if(Motion.Track(patches[i],source,Point.Empty)!=Point.Empty)continue;
                    recovered++;
                    if(tiles.Prepare(new Size(W,H),patches[i],Translations[i],Point.Empty,
                        out _,out _,out var newId)&&newId!=ids[i]){
                        expired++;ids[i]=newId;
                    }
                }
                tiles.EndFrame();
            }
        }finally{tiles.Clear();}

        timings.Sort();
        report.WriteLine($"Stress {surface} frames={frames} labels={frames*Rows.Length} missed={dropped} wrong={misplaced} pinned={pinned} stale={falsePositives}/6 skipped={skipped} rerasterized={rebuilt} wrongOrigin={incorrectOrigin} scaleFailures={invalidScale} recovered={recovered}/6 expired={expired}/6");
        report.WriteLine($"Stress {surface} warm Track + Prepare only, 3 labels, p50={timings[timings.Count/2]:F3} ms p95={timings[(int)Math.Ceiling(.95*timings.Count)-1]:F3} ms main-thread allocations={allocations} bytes for {timings.Count} frames");
        require(dropped==0&&misplaced==0&&pinned==frames,$"stress {surface} complete tracking through rapid reversals, panning and jitter");
        require(skipped==0&&incorrectOrigin==0&&rebuilt==0,$"stress {surface} cached glyphs retain placement and identity");
        require(falsePositives==0,$"stress {surface} replaced, removed and resized text never reuses a stale match");
        require(invalidScale==0&&recovered==6&&expired==6,$"stress {surface} fresh scale and restored scene reuse no expired tiles");
    }
}
