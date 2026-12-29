using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace LocalLens;

// Run on an OCR worker. Compare the original English glyphs, before
// translation; using the width of the Russian text would bias the match.
internal static class FaceMatcher
{
    static readonly string[] Families = ["Segoe UI", "Arial", "Tahoma", "Consolas", "Times New Roman", "Georgia"];
    static readonly Dictionary<(int Text, ulong Shape), (string? Name, bool Bold)> Cache = new();

    internal static (string? Name, bool Bold) Match(LabelPatch source)=>MatchCore(source,null);
    static (string? Name, bool Bold) MatchCore(LabelPatch source,List<string>? log)
    {
        int unlimited=-1;
        return MatchCore(source,log,ref unlimited);
    }
    internal static (string? Name,bool Bold) MenuMatch(LabelPatch source,ref int budget) => MatchCore(source,null,ref budget);
    static (string? Name, bool Bold) MatchCore(LabelPatch source,List<string>? log,ref int budget)
    {
        var b = source.Box;
        var text = source.Text;
        var fallback = (Name:(string?)null, source.Bold);
        if (source.Plane != null || source.FontHint != null || text.Length is <5 or >32 ||
            b.Height is <14 or >80 || b.Width is <36 or >640 || b.Width < 2*b.Height ||
            source.Mask.Length < b.Width*b.Height/15 || source.Mask.Length > b.Width*b.Height*.68 ||
            text.Any(c=>c<' ' || c>'~') || text.Count(char.IsAsciiLetter)<4) return fallback;

        // Keep only process-local hashes and the selected family/style.
        // The relative coordinates let a scrolled label reuse the result.
        ulong shape = (ulong)(b.Width*128+b.Height);
        foreach (var m in source.Mask)
        {
            int x=m.X-b.Left,y=m.Y-b.Top;
            if ((uint)x >= b.Width || (uint)y >= b.Height) return fallback;
            shape = unchecked((shape ^ (uint)(x + y*b.Width))*1099511628211UL);
        }
        var key = (StringComparer.Ordinal.GetHashCode(text),shape);
        lock(Cache)
            if(log==null && Cache.TryGetValue(key,out var hit)) return hit.Name==null ? fallback : hit;
        if (budget==0) return fallback;
        if (budget>0) budget--;
        (string? Name,bool Bold) result;
        try { result=Compare(source,log); }
        catch(Exception ex) when(ex is ExternalException or ArgumentException) { log?.Add(ex.Message);return fallback; }
        lock(Cache)
        {
            if(Cache.Count>=384)Cache.Clear();
            Cache[key]=result;
        }
        return result.Name==null ? fallback : result;
    }

    static (string? Name,bool Bold) Compare(LabelPatch p,List<string>? log)
    {
        var b=p.Box;
        // Compare local ink density rather than individual pixels so subpixel
        // hinting and antialiasing can differ slightly across renderers.
        int step=Math.Max(2,Math.Max((b.Width+159)/160,(b.Height+23)/24));
        int cols=(b.Width+step-1)/step,rows=(b.Height+step-1)/step;
        var target=new byte[cols*rows];
        foreach(var m in p.Mask)target[(m.Y-b.Y)/step*cols+(m.X-b.X)/step]++;
        var cells=new byte[target.Length];
        // DrawString and outline paths use different kerning/hinting. In
        // particular a small advance error accumulates across a long label.
        // Render at native pixel sizes, crop to visible ink, then compare.
        using var sample=new Bitmap(b.Width+2*b.Height+32,3*b.Height+24,PixelFormat.Format32bppRgb);
        using var format=StringFormat.GenericTypographic;
        using var metricImage=new Bitmap(1,1);
        using var metrics=Graphics.FromImage(metricImage);
        metrics.TextRenderingHint=TextRenderingHint.AntiAlias;
        double first=0,second=0;
        (string? Name,bool Bold) choice=default;
        foreach(var name in Families)
        {
            FontFamily face;
            try { face=new FontFamily(name); }
            catch(ArgumentException) { continue; }
            using(face)
            for(int weight=0;weight<=1;weight++)
            {
                var style=weight==1?FontStyle.Bold:FontStyle.Regular;
                if(!face.IsStyleAvailable(style))continue;
                using var reference=new Font(face,64,style,GraphicsUnit.Pixel);
                float advance=metrics.MeasureString(p.Text,reference,PointF.Empty,format).Width;
                if(advance<=0)continue;
                int em=(int)Math.Round(64*b.Width/advance);
                double value=0;
                for(int pass=0;pass<2 && em>=8 && em<=Math.Min(160,b.Height*2.35);pass++)
                {
                    using var font=new Font(face,em,style,GraphicsUnit.Pixel);
                    using(var g=Graphics.FromImage(sample)){
                        g.Clear(Color.Black);
                        g.TextRenderingHint=TextRenderingHint.AntiAlias;
                        g.DrawString(p.Text,font,Brushes.White,8,7,format);
                    }
                    double score=Similarity(sample,b,target,cells,step,cols,out int width);
                    log?.Add($"{name}/{style}@{em} w{width}={score:F3}");
                    value=Math.Max(value,score);
                    // MeasureString includes side bearings. Correct the
                    // first estimate once using the actual ink width.
                    if(width<=0 || Math.Abs(width-b.Width)<=1)break;
                    int corrected=(int)Math.Round(em*(double)b.Width/width);
                    if(corrected==em)break;
                    em=corrected;
                }
                if(value>first){second=first;first=value;choice=(name,weight==1);}
                else second=Math.Max(second,value);
            }
        }
        return first>=.78 && first-second>=.03 ? choice : default;
    }

    static unsafe double Similarity(Bitmap sample,Rectangle box,byte[] target,byte[] cells,int step,int cols,out int width)
    {
        Array.Clear(cells);
        int w=sample.Width,h=sample.Height;
        width=0;
        int left=w,right=-1,top=h,bottom=-1;
        double stretch;
        var bits=sample.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,sample.PixelFormat);
        try
        {
            for(int y=0;y<h;y++)
            {
                byte* row=(byte*)bits.Scan0+y*bits.Stride;
                for(int x=0;x<w;x++)if(row[x*4]>=18){
                    left=Math.Min(left,x);right=Math.Max(right,x);
                    top=Math.Min(top,y);bottom=y;
                }
            }
            if(right<left || top==0 || bottom==h-1 || right==w-1)return 0;
            width=right-left+1;
            int height=bottom-top+1;
            stretch=Math.Abs(Math.Log((double)width*box.Height/(height*box.Width)));
            if(stretch>.23)return 0;
            for(int y=0;y<box.Height;y++){
                int sy=top+(2*y+1)*height/(2*box.Height);
                byte* row=(byte*)bits.Scan0+sy*bits.Stride;
                int offset=y/step*cols;
                for(int x=0;x<box.Width;x++){
                    int sx=left+(2*x+1)*width/(2*box.Width);
                    if(row[sx*4]>=18)cells[offset+x/step]++;
                }
            }
        }
        finally{sample.UnlockBits(bits);}
        int ab=0,aa=0,bb=0;
        for(int i=0;i<target.Length;i++)
        {
            int a=target[i],b=cells[i];
            ab+=a*b;aa+=a*a;bb+=b*b;
        }
        return 2.0*ab/Math.Max(1,aa+bb)-.3*stretch;
    }

    internal static void Tests(Action<bool,string> require)
    {
        const string text="Width and Timing";
        foreach(bool bold in new[]{false,true})
        {
            using var face=new FontFamily("Consolas");
            using var img=new Bitmap(512,80);
            using(var g=Graphics.FromImage(img))
            using(var font=new Font(face,36,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))
            using(var format=StringFormat.GenericTypographic)
            {
                g.Clear(Color.Black);
                g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.DrawString(text,font,Brushes.White,8,7,format);
            }
            var p=LabelPatch.Extract(new Frame(img),new Rectangle(2,2,500,74),text,false);
            require(p!=null,"font fixture ink");
            if(p==null)continue;
            var log=new List<string>();
            var guess=MatchCore(p,log);
            bool ok=guess.Name=="Consolas"&&guess.Bold==bold;
            require(ok,$"raster font expected Consolas bold={bold}, got {guess}"+
                (ok?"":$" {p.Box} ink={p.Mask.Length} {string.Join("; ",log)}"));
            require(Match(Motion.ShiftX(p,12))==guess,"font match follows horizontal movement");
            require(Match(p with{Text="OK"}).Name==null&&Match(p with{FontHint="Arial"}).Name==null,
                    "font ambiguity and native metadata fallback");
        }
    }
}
