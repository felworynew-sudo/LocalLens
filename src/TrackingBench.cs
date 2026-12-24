using System.Diagnostics;

namespace LocalLens;

internal static class TrackingBench
{
    // Positions depend only on frame number. Even a very slow host must
    // evaluate all frames, including both sides of each direction change.
    internal static void Run(Action<bool,string> require, TextWriter report)
    {
        const int width=440, height=266, bodyY=120, rowHeight=42, count=128;
        string[] labels={"Settings","Control bindings","New game","Audio options"};
        using var source=new Bitmap(width,height,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(source))
        using(var font=new Font("Segoe UI",19,FontStyle.Regular,GraphicsUnit.Pixel)){
            g.Clear(Color.FromArgb(24,36,54));
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            for(int i=0;i<labels.Length;i++)
                g.DrawString(labels[i],font,Brushes.White,32,i==0?8:bodyY+(i-1)*rowHeight);
        }
        var original=new Frame(source);
        var live=new Frame(source);
        var patches=new List<LabelPatch>();
        for(int i=0;i<labels.Length;i++){
            int y=i==0?8:bodyY+(i-1)*rowHeight;
            var patch=LabelPatch.Extract(original,new Rectangle(24,y-4,212,34),labels[i],true);
            if(patch==null){require(false,"tracking bench missing fixture "+labels[i]);return;}
            patches.Add(patch);
        }
        var previous=new Point[labels.Length];
        var speeds=new Point[labels.Length];
        Point hint=Point.Empty, last=Point.Empty;
        int pinned=0, matched=0, wrong=0, fallbacks=0;
        var times=new double[count];
        for(int i=1;i<=count;i++){
            // Four round trips. The predictor only sees the previous step.
            int phase=(i-1)/32, step=(i-1)%32+1;
            int t=Math.Min(step,32-step);
            Point offset=phase switch{
                0=>new Point(0,-5*t),
                1=>new Point(10*t,0),
                2=>new Point(6*t,-4*t),
                _=>new Point(0,step%2==1?-72:0)
            };
            // Move a whole block of pixels so all glyphs share the same
            // rasterization. Leave the pinned header untouched.
            Array.Fill(live.Pixels,original.Pixels[0],36*width,(height-36)*width);
            for(int y=bodyY-4;y<bodyY+3*rowHeight;y++)
                Array.Copy(original.Pixels,y*width+24,live.Pixels,(y+offset.Y)*width+24+offset.X,212);

            long start=Stopwatch.GetTimestamp();
            for(int j=0;j<patches.Count;j++){
                var p=patches[j];
                Point? found=Motion.Follow(p,live,previous[j],hint.X,hint.Y);
                if(found==null){
                    fallbacks++;
                    found=Motion.Track(p,live,previous[j],speeds[j]);
                }
                if(found is not Point actual)continue;
                speeds[j]=new Point(actual.X-previous[j].X,actual.Y-previous[j].Y);
                previous[j]=actual;
                if(actual!=(j==0?Point.Empty:offset))wrong++;
                else if(j==0)pinned++;
                else matched++;
            }
            times[i-1]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            hint=new Point(offset.X-last.X,offset.Y-last.Y);
            last=offset;
        }
        Array.Sort(times);
        int total=count*(labels.Length-1);
        report.WriteLine($"Motion-only {count} frames, {labels.Length} labels, aligned {matched}/{total}, pinned {pinned}/{count}, incorrect {wrong}, fallback calls {fallbacks}, p50 {times[count/2]:F3} ms, p95 {times[(int)Math.Ceiling(count*.95)-1]:F3} ms");
        require(pinned==count,"tracking bench pinned header stays fixed");
        require(wrong==0,"tracking bench no incorrectly placed labels");
        require(matched==total,"tracking bench complete coverage across scroll, pan and reversal");
    }
}
