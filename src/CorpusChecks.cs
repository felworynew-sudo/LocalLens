using System.Diagnostics;
using System.Drawing.Imaging;
namespace LocalLens;

internal sealed partial class Live
{
    // Hidden and opt-in. The live path never measures glyphs or saves frames.
    internal static int TestCorpus(string dir){
        using var report=new StreamWriter(Path.Combine(dir,"corpus.txt"),append:true){AutoFlush=true};
        var files=Directory.GetFiles(dir).Where(x=>Path.GetExtension(x).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
            .Where(x=>!x.EndsWith("-fast.png")&&!x.EndsWith("-refined.png")).OrderBy(x=>x).ToArray();
        using var fast=new Offline(false);
        using var slow=new Offline(false,careful:true);
        int failed=0;
        bool detailed=Environment.GetEnvironmentVariable("LOCALLENS_BENCH_CONTEXT")=="1";
        foreach(string file in files){
            var stem=Path.Combine(dir,Path.GetFileNameWithoutExtension(file));
            if(File.Exists(stem+"-lines.tsv"))continue;
            try{
                VerifyStill(file,fast,detailed?slow:fast,report,(ok,msg)=>{if(!ok)report.WriteLine($"CHECK {Path.GetFileName(file)} {msg}");});
            }catch(Exception e){failed++; report.WriteLine($"ERROR {Path.GetFileName(file)} {e.GetType().Name} {e.Message}");}
        }
        report.WriteLine($"Completed files={files.Length} exceptions={failed}");
        return failed==0&&files.Length>0?0:1;
    }

    // Bound the opaque foreground-coloured pixels of a rendered tile. This is
    // an estimate of actual ink dimensions, including any matching outline.
    static unsafe Size VisibleType(Live live,Entry e){
        if(!e.Painted||e.Translation==null||
           !live.tiles.Prepare(live.area.Size,e.Original,e.Translation,e.Delta,out var img,out _,out _))return Size.Empty;
        int w=img.Width,h=img.Height,x0=w,x1=-1,y0=h,y1=-1,fg=e.Source.Foreground.ToArgb()&0xffffff;
        var bits=img.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
        try{
            for(int y=0;y<h;y++){
                int* row=(int*)((byte*)bits.Scan0+bits.Stride*y);
                for(int x=0;x<w;x++){
                    if((uint)row[x]>>24<125||Frame.Diff(row[x]&0xffffff,fg)>65)continue;
                    x0=Math.Min(x0,x);y0=Math.Min(y0,y);
                    x1=Math.Max(x1,x);y1=Math.Max(y1,y);
                }
            }
        }finally{img.UnlockBits(bits);}
        return new Size(Math.Max(0,x1-x0+1),Math.Max(0,y1-y0+1));
    }
}
