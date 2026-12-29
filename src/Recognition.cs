using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Tesseract;
using Rectangle = System.Drawing.Rectangle;
namespace LocalLens;

internal sealed class Recognition : IDisposable
{
    readonly TesseractEngine engine;
    public string Language { get; }
    public Recognition(string language = "eng", string? tessdataPath = null)
    {
        Language = language;
        string dir = tessdataPath ?? Path.Combine(AppContext.BaseDirectory, "tessdata");
        engine = new TesseractEngine(dir, language, EngineMode.TesseractOnly);
    }
    public List<(string Text, Rectangle Box)> Read(Bitmap image)
    {
        using var buffer = new MemoryStream();
        image.Save(buffer,System.Drawing.Imaging.ImageFormat.Bmp);
        using var pix = Pix.LoadFromMemory(buffer.ToArray());
        using var page = engine.Process(pix,PageSegMode.SparseText);
        using var it = page.GetIterator();
        var result = new List<(string, Rectangle)>();
        it.Begin();
        do {
            if (!it.TryGetBoundingBox(PageIteratorLevel.TextLine,out var r)) continue;
            var text = it.GetText(PageIteratorLevel.TextLine)?.Trim();
            if (string.IsNullOrEmpty(text) || it.GetConfidence(PageIteratorLevel.TextLine)<48) continue;
            result.Add((text,new Rectangle(r.X1,r.Y1,r.Width,r.Height)));
        } while(it.Next(PageIteratorLevel.TextLine));
        return result;
    }
    public void Dispose()=>engine.Dispose();
}

// Physical pixels only. Retain the source samples so stale results cannot paint over a new scene.
internal sealed class Frame
{
    public readonly int W,H;
    public readonly int[] Pixels;
    // One independent full-frame copy, used as the per-tick scan snapshot shared by UIA and OCR.
    internal Frame(Size size){
        W=size.Width;H=size.Height;
        Pixels=GC.AllocateUninitializedArray<int>(checked(W*H));
    }
    internal Frame(Frame source){
        ArgumentNullException.ThrowIfNull(source);
        W=source.W;H=source.H;
        Pixels=GC.AllocateUninitializedArray<int>(checked(W*H));
        Array.Copy(source.Pixels,Pixels,Pixels.Length);
    }
    internal Frame(Frame source,Rectangle region){
        W=region.Width;H=region.Height;
        Pixels=GC.AllocateUninitializedArray<int>(checked(W*H));
        for(int y=0;y<H;y++)
            Array.Copy(source.Pixels,(region.Y+y)*source.W+region.X,Pixels,y*W,W);
    }
    // GDI+ Clone can detach externally backed pixel memory on the next write.
    // Only unrelated callers and tests need a standalone bitmap; scan ticks use
    // the immutable Frame snapshot and WithReadOnlyBitmap below instead.
    internal Bitmap Snapshot(){
        var image=new Bitmap(W,H,PixelFormat.Format32bppRgb);
        var bits=image.LockBits(new Rectangle(0,0,W,H),ImageLockMode.WriteOnly,PixelFormat.Format32bppRgb);
        try{Marshal.Copy(Pixels,0,bits.Scan0,Pixels.Length);}
        finally{image.UnlockBits(bits);}
        return image;
    }
    // A fresh Bitmap over the existing pinned pixels, valid only for the synchronous
    // callback. The handle keeps the array alive and pinned across GC/JIT liveness
    // changes; the Bitmap is disposed before the pin is released. Callers treat it
    // as strictly read-only and never share it outside this callback.
    internal T WithReadOnlyBitmap<T>(Func<Bitmap,T> action){
        ArgumentNullException.ThrowIfNull(action);
        GCHandle pin=default;
        Bitmap? view=null;
        try{
            pin=GCHandle.Alloc(Pixels,GCHandleType.Pinned);
            view=new Bitmap(W,H,checked(W*4),PixelFormat.Format32bppRgb,pin.AddrOfPinnedObject());
            T result=action(view);
            GC.KeepAlive(view);
            return result;
        }finally{
            view?.Dispose();
            if(pin.IsAllocated)pin.Free();
            GC.KeepAlive(this);
        }
    }
    internal void WithReadOnlyBitmap(Action<Bitmap> action){
        ArgumentNullException.ThrowIfNull(action);
        WithReadOnlyBitmap<object?>(view=>{action(view);return null;});
    }
    internal unsafe Frame(Size size,out Bitmap bitmap){
        W=size.Width;H=size.Height;
        Pixels=GC.AllocateUninitializedArray<int>(checked(W*H),pinned:true);
        fixed(int* data=Pixels)
            bitmap=new Bitmap(W,H,W*4,PixelFormat.Format32bppRgb,(IntPtr)data);
    }
    public Frame(Bitmap image,int[]? reuse=null)
    {
        ArgumentNullException.ThrowIfNull(image);
        W=image.Width; H=image.Height;
        int count=checked(W*H);
        Pixels=reuse!=null&&reuse.Length==count?reuse:GC.AllocateUninitializedArray<int>(count);
        var bits=image.LockBits(new Rectangle(0,0,W,H),ImageLockMode.ReadOnly,PixelFormat.Format32bppRgb);
        try {
            int rowBytes=checked(W*4);
            if(bits.Stride==rowBytes) Marshal.Copy(bits.Scan0,Pixels,0,Pixels.Length);
            else for(int y=0;y<H;y++)
                Marshal.Copy(IntPtr.Add(bits.Scan0,y*bits.Stride),Pixels,y*W,W);
        }
        finally { image.UnlockBits(bits); }
    }
    public int At(int x,int y)=>Pixels[y*W+x]&0xffffff;
    public static int Diff(int a,int b)=>Math.Max(Math.Abs((a&255)-(b&255)),
        Math.Max(Math.Abs(((a>>8)&255)-((b>>8)&255)),Math.Abs((a>>16)-(b>>16))));
    public long Signature()
    {
        long h=17;
        for(int y=3;y<H;y+=9) for(int x=3;x<W;x+=9) h=unchecked(h*31+At(x,y));
        return h;
    }
}

internal sealed record LabelPatch(Rectangle Box,string Text,Color Foreground,
    (int X,int Y,int Background)[] Mask,(int X,int Y,int Value)[] Samples,bool Bold=false)
{
    // Relative coordinates survive both horizontal shifts and tile caching.
    internal PerspectiveQuad? Plane {get;init;}
    // Preserved when the translated string replaces Text in a record copy.
    // The source determines the point size even when only it has descenders.
    internal string SourceGlyphs {get;}=Text;
    internal string? FontHint {get;init;}
    internal bool Micro {get;init;}
    internal float MenuEm {get;init;}
    internal int ShadowAlpha {get;init;}
    // Tracking tests only the original strokes. The more expansive repair for
    // shadowed text on a dark panel is used in tile coordinates when painting.
    internal (int X,int Y,int Background)[]? Restoration {get;init;}
    internal LabelLayout Layout {get;init;}
    internal LabelPatch WithPlane(Frame f){
        if(Box.Width>=100&&Box.Height>=32&&Box.Width>=Box.Height*1.5){
            // Corners of a tilted sign often include the darker background
            // outside the plate. A single-colour glyph cannot blend away from
            // its foreground. Keep this refinement only if a plane fits.
            int fg=Foreground.ToArgb()&0xffffff;
            bool Glyph((int X,int Y,int Background) m){
                int bg=m.Background;
                int c=f.At(m.X,m.Y);
                int dot=0;
                for(int s=0;s<24;s+=8)
                    dot+=(((fg>>s)&255)-((bg>>s)&255))*(((c>>s)&255)-((bg>>s)&255));
                return dot>0;
            }
            if(Mask.Any(m=>!Glyph(m))){
                var ink=Mask.Where(Glyph).ToArray();
                if(ink.Length>=Mask.Length*.42&&ink.Length>=32){
                    var box=Rectangle.FromLTRB(ink.Min(m=>m.X),ink.Min(m=>m.Y),ink.Max(m=>m.X)+1,ink.Max(m=>m.Y)+1);
                    var samples=new List<(int,int,int)>();
                    int bgY=box.Top>1?box.Top-2:Math.Min(f.H-1,box.Bottom+1);
                    for(int i=0;i<ink.Length;i+=Math.Max(1,ink.Length/32)){
                        var m=ink[i];samples.Add((m.X,m.Y,f.At(m.X,m.Y)));samples.Add((m.X,bgY,f.At(m.X,bgY)));
                    }
                    var p=(this with{Box=box,Mask=ink,Samples=samples.ToArray()}).FitPlane(f);
                    if(p.Plane!=null)return p;
                }
            }
        }
        return FitPlane(f);
    }

    LabelPatch FitPlane(Frame f){
        if(Box.Width<64||Box.Height<16||Box.Width<Box.Height*1.5)return this;
        // Avoid fitting envelopes for ordinary level UI lines.
        int lo=Box.Height,ro=lo,lb=-1,rb=-1;
        foreach(var m in Mask){
            int x=m.X-Box.X,y=m.Y-Box.Y;
            if(x<Box.Width/4){lo=Math.Min(lo,y);lb=Math.Max(lb,y);}
            if(x>=Box.Width*3/4){ro=Math.Min(ro,y);rb=Math.Max(rb,y);}
        }
        if(lb<lo||rb<ro||Math.Max(Math.Abs(lo-ro),Math.Abs(lb-rb))<4)return this;
        // A single descender or an initial capital can make one edge
        // appear tilted while the opposite edge remains level.
        if(Math.Min(Math.Abs(lo-ro),Math.Abs(lb-rb))<Math.Max(2,Box.Height/12))return this;
        var estimate=Perspective.Estimate(f,Box);
        if(!estimate.Confident||estimate.Confidence<0.6||
            (estimate.BaselineTiltDegrees<2.8&&estimate.HeightChange<0.28))return this;
        var q=estimate.Quad;
        float Y(PointF pt)=>Math.Clamp(pt.Y-Box.Y,0,Box.Height);
        float a=Y(q.TopLeft),b=Y(q.TopRight),c=Y(q.BottomRight),d=Y(q.BottomLeft);
        // On level mixed-case labels the fitted cap line may lean even
        // when the baseline is flat. Require both edges to support a warp.
        if(Math.Min(Math.Abs(a-b),Math.Abs(c-d))<Math.Max(4f,Box.Height*.18f))return this;
        if(Math.Min(d-a,c-b)<9)return this;
        return this with{Plane=new PerspectiveQuad(new(0,a),new(Box.Width,b),new(Box.Width,c),new(0,d))};
    }
    // One immutable family reused by every paint call (never disposed).
    static readonly Lazy<FontFamily> UiFace=new(()=>{
        try{return new FontFamily("Segoe UI");}
        catch(ArgumentException){return FontFamily.GenericSansSerif;}
    },LazyThreadSafetyMode.ExecutionAndPublication);
    // Estimate weight from the mask itself: bold faces have visibly thicker
    // horizontal strokes for the same cap height. Purely local, no font match.
    internal static double AverageRun(IReadOnlyList<(int X,int Y,int Background)> mask,Rectangle box){
        if(mask.Count==0||box.Width<4||box.Height<6)return 0;
        var grid=new bool[box.Width*box.Height];
        int count=0;
        foreach(var p in mask){
            int gx=p.X-box.Left,gy=p.Y-box.Top;
            if((uint)gx>=(uint)box.Width||(uint)gy>=(uint)box.Height)continue;
            int idx=gy*box.Width+gx;
            if(!grid[idx]){grid[idx]=true;count++;}
        }
        if(count==0)return 0;
        int runs=0;
        for(int y=0;y<box.Height;y++){
            bool on=false;
            for(int x=0;x<box.Width;x++){
                bool cur=grid[y*box.Width+x];
                if(cur&&!on)runs++;
                on=cur;
            }
        }
        return runs==0?0:(double)count/runs;
    }
    internal static bool EstimateBold(IReadOnlyList<(int X,int Y,int Background)> mask,Rectangle box){
        double avgRun=AverageRun(mask,box);
        // Measured on Segoe UI fixtures: regular stroke run ≈ 0.23×cap height,
        // bold ≈ 0.27×cap height. 0.255 separates them without font metadata.
        return avgRun>0&&box.Height>=6&&avgRun>=Math.Max(2.0,box.Height*0.255);
    }
    // A one-pixel ClearType fringe on either side of a regular stroke can
    // otherwise give it the same apparent width as a bold stroke. Compare
    // actual channel coverage to the strongest ink instead of counting fringe.
    internal static double StrokeCoverage(Frame f,IReadOnlyList<(int X,int Y,int Background)> mask,
        Rectangle box,int foreground){
        if(box.Width<5||box.Height<8||box.Height>180)return 0;
        Span<int> last=stackalloc int[box.Height];
        last.Fill(-2);
        double mass=0;int runs=0;
        foreach(var m in mask){
            int y=m.Y-box.Y;
            if((uint)y>=box.Height)continue;
            int bg=m.Background,c=f.At(m.X,m.Y);
            static int RgbDistance(int a,int b)=>Math.Abs((a&255)-(b&255))+
                Math.Abs(((a>>8)&255)-((b>>8)&255))+Math.Abs(((a>>16)&255)-((b>>16)&255));
            int max=RgbDistance(bg,foreground);
            if(max<60)continue;
            double coverage=Math.Min(1,RgbDistance(c,bg)/(double)max);
            if(coverage<.1)continue;
            if(last[y]+1!=m.X)runs++;
            last[y]=m.X;
            mass+=coverage;
        }
        return runs<8?0:mass/runs/box.Height;
    }
    public static LabelPatch? Extract(Frame f,Rectangle area,string translation,bool control)
    {
        if(area.Width<5||area.Height<6||area.Width>1300||area.Height>180) return null;
        area.Intersect(new Rectangle(0,0,f.W,f.H));
        if(area.Width<5||area.Height<6) return null;

        // Work from the exact rect. UIA text rects may be padded controls while
        // OCR text rects are tight around glyphs, sometimes with dark strokes
        // touching both top and bottom. Keep a two pixel ring around the rect so
        // the actual outer margin can supply the background.
        var outer=Rectangle.FromLTRB(Math.Max(0,area.Left-2),Math.Max(0,area.Top-2),
            Math.Min(f.W,area.Right+2),Math.Min(f.H,area.Bottom+2));
        if(outer.Width<6||outer.Height<7) return null;

        // Dominant colour of the padded patch (for padded controls) and of the
        // outer margin alone (for tight OCR boxes). The ring excludes glyphs so
        // dark strokes cannot win its histogram.
        var hist=new int[4096]; var sums=new int[12288];
        var ringHist=new int[4096];
        int ringCount=0;
        for(int y=outer.Top;y<outer.Bottom;y++) for(int x=outer.Left;x<outer.Right;x++){
            int c=f.At(x,y),r=c&255,g=(c>>8)&255,b=(c>>16)&255;
            int key=((r>>4)<<8)|((g>>4)<<4)|(b>>4);
            hist[key]++; sums[key*3]+=r; sums[key*3+1]+=g; sums[key*3+2]+=b;
            if(x<area.Left||x>=area.Right||y<area.Top||y>=area.Bottom){
                ringHist[key]++; ringCount++;
            }
        }
        int best=0; for(int i=1;i<4096;i++) if(hist[i]>hist[best]) best=i;
        int modeBg;
        if(hist[best]==0) modeBg=f.At(area.Left,area.Top);
        else {
            int n=hist[best];
            modeBg=Math.Clamp(sums[best*3]/n,0,255)|
                (Math.Clamp(sums[best*3+1]/n,0,255)<<8)|
                (Math.Clamp(sums[best*3+2]/n,0,255)<<16);
        }
        int ringBest=0; for(int i=1;i<4096;i++) if(ringHist[i]>ringHist[ringBest]) ringBest=i;
        int ringBg=modeBg;
        if(ringCount>0&&ringHist[ringBest]>0){
            // Median of the winning ring bin: fringe in the same bin cannot pull
            // the background away from the true fill.
            var rr=new List<int>(); var gg=new List<int>(); var bb=new List<int>();
            for(int y=outer.Top;y<outer.Bottom;y++) for(int x=outer.Left;x<outer.Right;x++){
                if(x>=area.Left&&x<area.Right&&y>=area.Top&&y<area.Bottom) continue;
                int c=f.At(x,y),r=c&255,g=(c>>8)&255,b=(c>>16)&255;
                if((((r>>4)<<8)|((g>>4)<<4)|(b>>4))!=ringBest) continue;
                rr.Add(r); gg.Add(g); bb.Add(b);
            }
            rr.Sort(); gg.Sort(); bb.Sort();
            int mid=rr.Count/2;
            ringBg=rr[mid]|(gg[mid]<<8)|(bb[mid]<<16);
        }

        // The outer margin is trustworthy background only when it is nearly
        // uniform and that colour also appears across the interior. This keeps
        // framed controls (whose ring is the page outside the border) on modeBg.
        int ringNear=0;
        if(ringCount>0)
            for(int y=outer.Top;y<outer.Bottom;y++) for(int x=outer.Left;x<outer.Right;x++)
                if((x<area.Left||x>=area.Right||y<area.Top||y>=area.Bottom)&&
                   Frame.Diff(f.At(x,y),ringBg)<=16) ringNear++;
        int areaPixels=area.Width*area.Height,interiorNear=0;
        for(int y=area.Top;y<area.Bottom;y++) for(int x=area.Left;x<area.Right;x++)
            if(Frame.Diff(f.At(x,y),ringBg)<=24) interiorNear++;
        bool ringCoherent=ringCount>0&&ringNear*100>=ringCount*60;
        bool ringSupported=interiorNear*100>=areaPixels*25;

        // A tight OCR rect has glyph ink touching its sides. A side almost
        // entirely non-background is a border or a full-height glyph stem and is
        // not counted as a touch, so framed controls are not expanded.
        int touchTol=40,touched=0;
        bool topEdge=false,bottomEdge=false,leftEdge=false,rightEdge=false;
        bool topFull=false,bottomFull=false,leftFull=false,rightFull=false;
        if(ringSupported){
            int topN=0,bottomN=0,leftN=0,rightN=0;
            for(int x=area.Left;x<area.Right;x++){
                if(Frame.Diff(f.At(x,area.Top),ringBg)>touchTol) topN++;
                if(Frame.Diff(f.At(x,area.Bottom-1),ringBg)>touchTol) bottomN++;
            }
            for(int y=area.Top;y<area.Bottom;y++){
                if(Frame.Diff(f.At(area.Left,y),ringBg)>touchTol) leftN++;
                if(Frame.Diff(f.At(area.Right-1,y),ringBg)>touchTol) rightN++;
            }
            topFull=topN*100>=area.Width*95; bottomFull=bottomN*100>=area.Width*95;
            leftFull=leftN*100>=area.Height*95; rightFull=rightN*100>=area.Height*95;
            topEdge=topN>0&&!topFull; bottomEdge=bottomN>0&&!bottomFull;
            leftEdge=leftN>0&&!leftFull; rightEdge=rightN>0&&!rightFull;
            touched=(topEdge?1:0)+(bottomEdge?1:0)+(leftEdge?1:0)+(rightEdge?1:0);
        }
        bool tight=ringCoherent&&ringSupported&&(touched>=3||
            (topEdge&&bottomEdge&&(leftEdge||leftFull)&&(rightEdge||rightFull)&&!topFull&&!bottomFull));
        int bgMode=tight?ringBg:modeBg;

        // On a flat tight OCR background the anti-aliased fringe can sit just
        // outside the tight rect. Expand by 1-2px only when every added pixel is
        // background or faint glyph fringe anchored to ink inside the rect, so
        // nearby borders and icons are never swallowed into the mask.
        const int TightThreshold=8;
        var work=area;
        if(tight){
            for(int grow=2;grow>=1;grow--){
                var cand=Rectangle.FromLTRB(Math.Max(0,area.Left-grow),Math.Max(0,area.Top-grow),
                    Math.Min(f.W,area.Right+grow),Math.Min(f.H,area.Bottom+grow));
                if(cand.Width==area.Width&&cand.Height==area.Height) continue;
                bool clean=true;
                for(int y=cand.Top;y<cand.Bottom&&clean;y++) for(int x=cand.Left;x<cand.Right;x++){
                    if(x>=area.Left&&x<area.Right&&y>=area.Top&&y<area.Bottom) continue;
                    int d=Frame.Diff(f.At(x,y),bgMode);
                    if(d<TightThreshold) continue;
                    int dist=Math.Max(Math.Max(x<area.Left?area.Left-x:x>=area.Right?x-(area.Right-1):0,
                        y<area.Top?area.Top-y:y>=area.Bottom?y-(area.Bottom-1):0),0);
                    bool adjacentInk=false;
                    for(int oy=-1;oy<=1&&!adjacentInk;oy++) for(int ox=-1;ox<=1;ox++){
                        if(ox==0&&oy==0) continue;
                        int qx=x+ox,qy=y+oy;
                        if(qx<0||qx>=f.W||qy<0||qy>=f.H) continue;
                        int qd=Math.Max(Math.Max(qx<area.Left?area.Left-qx:qx>=area.Right?qx-(area.Right-1):0,
                            qy<area.Top?area.Top-qy:qy>=area.Bottom?qy-(area.Bottom-1):0),0);
                        if(qd<dist&&Frame.Diff(f.At(qx,qy),bgMode)>32){adjacentInk=true;break;}
                    }
                    if(d<=160&&adjacentInk) continue;
                    clean=false; break;
                }
                if(clean){work=cand;break;}
            }
        }

        // Per column, prefer inner margins when they really are background,
        // otherwise the outer ring, otherwise fall back to robust background with
        // a higher contrast threshold. Tight rects never sample the outer ring
        // as a gradient stop because it may contain an icon or border.
        var top=new int[work.Width]; var bottom=new int[work.Width];
        bool conservative=false;
        for(int x=work.Left;x<work.Right;x++){
            int ix=x-work.Left;
            int it=f.At(x,work.Top),ib=f.At(x,work.Bottom-1);
            if(Frame.Diff(it,bgMode)<=28&&Frame.Diff(ib,bgMode)<=28){top[ix]=it;bottom[ix]=ib;}
            else if(tight){top[ix]=bottom[ix]=bgMode;}
            else{
                int ot=f.At(x,outer.Top),ob=f.At(x,outer.Bottom-1);
                if(Frame.Diff(ot,bgMode)<=32&&Frame.Diff(ob,bgMode)<=32){top[ix]=ot;bottom[ix]=ob;}
                else {top[ix]=bottom[ix]=bgMode;conservative=true;}
            }
            if(Frame.Diff(top[ix],bottom[ix])>60){top[ix]=bottom[ix]=bgMode;conservative=true;}
        }
        int threshold=conservative?36:tight?TightThreshold:18;

        var mask=new List<(int X,int Y,int Background)>();
        var row=new int[work.Height]; var col=new int[work.Width];
        int peak=0,ink=0;
        for(int x=work.Left;x<work.Right;x++){
            int ix=x-work.Left,a=top[ix],b=bottom[ix],span=work.Height-1;
            for(int y=work.Top;y<work.Bottom;y++){
                int bg=a;
                if(a!=b){
                    int t=y-work.Top;
                    int Mix(int shift)=>(int)((((a>>shift)&255)*(span-t)+((b>>shift)&255)*t)/span)<<shift;
                    bg=Mix(0)|Mix(8)|Mix(16);
                }
                int c=f.At(x,y),d=Frame.Diff(bg,c);
                if(d<threshold) continue;
                row[y-work.Top]++; col[ix]++;
                if(d>peak){peak=d;ink=c;}
                mask.Add((x,y,bg));
            }
        }

        // A nearly full edge row/column is a control border, not a glyph; drop
        // it so reconstruction never paints over the border itself. Tight OCR
        // boxes are exempt because their edge stroke can be a real glyph (the
        // final "l" of Cancel spans the full height and must be replaced).
        int x0=work.Right,x1=work.Left-1,y0=work.Bottom,y1=work.Top-1;
        var final=new List<(int X,int Y,int Background)>(mask.Count);
        foreach(var p in mask){
            int ix=p.X-work.Left,iy=p.Y-work.Top;
            if(!tight){
                if((iy<2||iy>=work.Height-2)&&row[iy]>work.Width*.95) continue;
                if((ix<2||ix>=work.Width-2)&&col[ix]>work.Height*.95) continue;
            }
            final.Add(p);
            x0=Math.Min(x0,p.X); x1=Math.Max(x1,p.X); y0=Math.Min(y0,p.Y); y1=Math.Max(y1,p.Y);
        }
        var box=Rectangle.FromLTRB(x0,y0,x1+1,y1+1);
        if(x1<x0||y1<y0) return null;
        if(peak<54||box.Height<5||box.Width<7||final.Count<10||
           final.Count>box.Width*box.Height*.82) return null;
        if(control&&box.Height>45) return null;

        // Keep the original glyph pixels plus a background pixel for scroll / scene
        // confirmation (Track). The background row must not be a glyph row.
        int bgRow=area.Top>1?area.Top-2:Math.Min(f.H-1,area.Bottom+1);
        var samples=new List<(int,int,int)>();
        for(int i=0;i<final.Count;i+=Math.Max(1,final.Count/32)){
            var p=final[i];
            samples.Add((p.X,p.Y,f.At(p.X,p.Y)));
            samples.Add((p.X,bgRow,f.At(p.X,bgRow)));
        }
        bool bold=EstimateBold(final,box);
        if(!control&&bold&&box.Height>=14){
            double coverage=StrokeCoverage(f,final,box,ink);
            // Thin antialiased stems can span four or five touched columns.
            if(coverage is >0 and <.184)bold=false;
        }
        return new(box,translation,Color.FromArgb(ink|unchecked((int)0xff000000)),final.ToArray(),samples.ToArray(),bold);
    }
    bool Matches(Frame f,int dy)
    {
        foreach(var p in Samples)
            if(p.X>=f.W || (uint)(p.Y+dy)>=f.H || Frame.Diff(p.Value,f.At(p.X,p.Y+dy))>12) return false;
        if(Box.Bottom+dy>f.H||Box.Top+dy<0||Box.Right>f.W)return false;
        return true;
    }
    public int? Track(Frame f,int previous)
    {
        if(Matches(f,previous)) return previous;
        for(int i=1;i<=180;i++){
            if(Matches(f,previous+i))return previous+i;
            if(Matches(f,previous-i))return previous-i;
        }
        return null;
    }
    public bool Paint(Bitmap layer,int dy,float detail=1)
    {
        // Never clear pixels when there is nothing legible to draw instead.
        if(string.IsNullOrEmpty(Text)||Mask.Length==0) return false;
        var format=layer.PixelFormat;
        if(format!=PixelFormat.Format32bppArgb&&format!=PixelFormat.Format32bppPArgb&&
           format!=PixelFormat.Format32bppRgb) return false;
        var box=Layout.Bounds(Box); box.Offset(0,dy);
        if(Layout!=default&&(box.Left<0||box.Right>layer.Width||box.Top<0||box.Bottom>layer.Height))return false;
        box.Intersect(new Rectangle(0,0,layer.Width,layer.Height));
        if(box.Width<2||box.Height<2) return false;
        string display=Typography.DisplayText(this,box,UiFace.Value);
        if(display!=Text && (this with{Text=display}).PaintFitted(layer,box,dy,detail))return true;
        return PaintFitted(layer,box,dy,detail);
    }

    bool PaintFitted(Bitmap layer,Rectangle box,int dy,float detail)
    {
        if(!Micro&&Layout!=default&&Plane==null&&ShadowAlpha==0&&MenuEm<=0&&NativeGlyphs.TryDraw(layer,this,box,dy))return true;

        // Fit the measured ink outline, not line metrics, so ascenders,
        // descenders and Cyrillic overhangs stay inside Box. A small safety
        // inset leaves room for the anti-aliased fringe.
        const float RefEm=100f, PreferredEm=11f, MinCondense=0.85f, Pad=0.25f;
        float MinEm=Micro?Math.Clamp(Box.Height*.75f,4.2f,7f):8f;
        float targetW=box.Width-Pad*2f, targetH=box.Height-Pad*2f;
        if(Plane is {} plane){
            if(box.Size!=Box.Size)return false;
            targetH=(plane.BottomLeft.Y-plane.TopLeft.Y+plane.BottomRight.Y-plane.TopRight.Y)*.5f-2*Pad;
        }
        if(targetW<=0f||targetH<=0f) return false;

        FontFamily face=FontHints.Resolve(FontHint,UiFace.Value);
        // Prefer the detected weight, then fall back to regular when bold
        // metrics cannot fit the original ink box without clipping.
        FontStyle[] styles=Bold?new[]{FontStyle.Bold,FontStyle.Regular}:new[]{FontStyle.Regular};

        foreach(var style in styles){
            using var path=new System.Drawing.Drawing2D.GraphicsPath();
            path.FillMode=System.Drawing.Drawing2D.FillMode.Winding;
            try{
                path.AddString(Text,face,(int)style,RefEm,PointF.Empty,StringFormat.GenericTypographic);
            }catch(ArgumentException){continue;}

            var ink=path.GetBounds();
            if(!(ink.Width>0.01f&&ink.Height>0.01f)||float.IsInfinity(ink.Width)||float.IsInfinity(ink.Height)) continue;

            // Take the largest natural size that fits both dimensions. Only
            // when width would force tiny text do we trade a modest horizontal
            // condensation (never below MinCondense) for a legible glyph size.
            float hEm=RefEm*targetH/ink.Height, wEm=RefEm*targetW/ink.Width;
            float sourceTop=0,sourceEm=0;
            if(!Micro&&Layout!=default&&Plane==null&&SourceGlyphs.Length is >0 and <=160&&SourceGlyphs!=Text){
                using var original=new System.Drawing.Drawing2D.GraphicsPath();
                try{
                    original.AddString(SourceGlyphs,face,(int)style,RefEm,PointF.Empty,StringFormat.GenericTypographic);
                    var src=original.GetBounds();
                    if(src.Width>0&&src.Height>0){
                        // Width and height should agree for a credible font match.
                        // This also excludes icons and padded automation rectangles.
                        float byHeight=(Box.Height-2*Pad)*RefEm/src.Height;
                        float byWidth=Box.Width*RefEm/src.Width;
                        if(byWidth>=byHeight*.74f&&byWidth<=byHeight*1.25f&&byHeight>=MinEm){
                            sourceEm=Math.Clamp(byWidth,byHeight*.92f,byHeight*1.05f);
                            if(MenuEm>0)sourceEm=Math.Clamp(MenuEm,sourceEm*.90f,sourceEm*1.10f);
                            sourceTop=src.Y;
                            hEm=Math.Min(hEm,sourceEm);
                        }
                    }
                }catch(ArgumentException){ /* keep the measured target bounds */ }
            }
            if(MenuEm>0&&sourceEm==0&&Plane==null)hEm=Math.Min(hEm,MenuEm);
            if(Micro)hEm=Math.Min(hEm,Math.Max(7f,Box.Height*1.35f));
            float em=Math.Min(hEm,wEm), condense=1f;
            if(wEm<hEm&&(em<PreferredEm||sourceEm>0)){
                float boosted=Math.Min(hEm,wEm/MinCondense);
                // The reciprocal of the limit can round down by one
                // float ULP. Keep the intended limit instead of discarding
                // a perfectly valid word. The final path is still bounded.
                if(boosted>em){em=boosted;condense=Math.Max(MinCondense,wEm/em);}
            }
            if(!(em>=MinEm)||float.IsInfinity(em)) continue;

            float sy=em/RefEm, sx=sy*condense;
            float x=box.X+Pad+(targetW-ink.Width*sx)*((1+Layout.Anchor)*0.5f)-ink.X*sx;
            if(Layout.Anchor==-1)x+=Math.Min(Layout.Left,Math.Max(0,targetW-ink.Width*sx));
            if(Layout.Anchor==1)x-=Math.Min(Layout.Right,Math.Max(0,targetW-ink.Width*sx));
            float spare=Math.Max(0,targetH-ink.Height*sy);
            float top=sourceEm>0&&em>=sourceEm*.98f
                ?Math.Clamp(Box.Top+dy-box.Top+(ink.Y-sourceTop)*sy,0,spare):spare*.5f;
            float y=box.Y+Pad+top-ink.Y*sy;
            using(var matrix=new System.Drawing.Drawing2D.Matrix(sx,0f,0f,sy,x,y)) path.Transform(matrix);
            if(Plane is {} q){
                // Warp the vector outlines only. The erasure mask already
                // follows the original ink, so projecting it twice leaves ghosts.
                PointF At(PointF pt)=>new(box.X+pt.X,box.Y+pt.Y);
                path.Warp(new[]{At(q.TopLeft),At(q.TopRight),At(q.BottomLeft),At(q.BottomRight)},
                    new RectangleF(box.X,box.Y,box.Width,targetH+2*Pad),null,
                    System.Drawing.Drawing2D.WarpMode.Perspective,.08f);
            }

            // If the finished outline does not sit wholly inside Box, leave the
            // captured pixels untouched rather than clip a partial label.
            var placed=path.GetBounds();
            if(!(placed.Width>0f&&placed.Height>0f)||placed.Left<box.Left-0.01f||placed.Top<box.Top-0.01f||
               placed.Right>box.Right+0.01f||placed.Bottom>box.Bottom+0.01f) continue;

            // Replace the fine glyph mask through LockBits first, with no
            // Graphics open on the bitmap, then draw the new outlines.
            // The erased plate is one physical pixel wider on each side than
            // the glyph box so anti-aliased source fringes can never peek out.
            var clearBox = Rectangle.FromLTRB(Math.Max(0, box.Left - 1), box.Top,
                Math.Min(layer.Width, box.Right + 1), box.Bottom);
            if (clearBox.Width <= 0 || clearBox.Height <= 0) return false;
            ClearMask(layer,clearBox,dy,detail);

            using var g=Graphics.FromImage(layer);
            g.SetClip(box);
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if(ShadowAlpha>0&&Plane==null&&placed.Bottom+1<=box.Bottom&&placed.Right+1<=box.Right){
                using var shadow=new SolidBrush(Color.FromArgb(ShadowAlpha,0,0,0));
                var state=g.Save();
                g.TranslateTransform(1,1);
                g.FillPath(shadow,path);
                g.Restore(state);
            }
            using var brush=new SolidBrush(Foreground);
            g.FillPath(brush,path);
            return true;
        }
        return false;
    }

    // Rewrites only the masked glyph pixels of the translated Box. Every other
    // pixel (and its premultiplied alpha) is left untouched; mask pixels become
    // opaque background, where straight and premultiplied RGB are identical.
    // Pointer rows use BitmapData.Stride because a sub-rect lock still has the
    // full image stride, so linear copies or Index*4 addressing corrupt rows.
    unsafe void ClearMask(Bitmap layer,Rectangle box,int dy,float detail)
    {
        float t=float.IsNaN(detail)?1f:Math.Clamp(detail,0f,1f);
        int flat=Mask[Mask.Length/2].Background;
        var bits=layer.LockBits(box,ImageLockMode.ReadWrite,layer.PixelFormat);
        try{
            byte* scan=(byte*)bits.Scan0;
            int stride=bits.Stride;
            int left=box.Left,top=box.Top,right=box.Right,bottom=box.Bottom;
            for(int i=0;i<Mask.Length;i++){
                var p=Mask[i];
                int px=p.X,py=p.Y+dy;
                if(px<left||px>=right||py<top||py>=bottom) continue;

                // detail ramps the flat fill back to the exact per-pixel
                // background, retaining gradients inside the glyph mask.
                int bg;
                if(t>=1f) bg=p.Background;
                else if(t<=0f) bg=flat;
                else{
                    int Mix(int shift)=>(int)(((flat>>shift)&255)*(1f-t)+((p.Background>>shift)&255)*t);
                    bg=(Mix(16)<<16)|(Mix(8)<<8)|Mix(0);
                }

                int* row=(int*)(scan+(long)(py-top)*stride);
                for(int dx=-1;dx<=1;dx++){
                    int tx=px+dx;
                    if(tx<left||tx>=right)continue;
                    row[tx-left]=unchecked((int)0xff000000)|(bg&0xffffff);
                }
            }
        }finally{layer.UnlockBits(bits);}
    }
}
