using System.Diagnostics;
using System.Drawing.Imaging;
using System.Drawing.Text;
namespace LocalLens;

internal sealed partial class Live
{
    // Paired samples, same input and OCR engine. Separate from timing how
    // quickly the live application discovers the exposed part of a viewport.
    internal static int TestRows(string path){
        Directory.CreateDirectory(path);
        using var report=new StreamWriter(Path.Combine(path,"rows.txt")){AutoFlush=true};
        using var page=new Bitmap(1440,900,PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(page)){
            g.Clear(Color.FromArgb(25,34,51));
            g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            using var font=new Font("Segoe UI",22f,FontStyle.Bold,GraphicsUnit.Pixel);
            using var label=new SolidBrush(Color.AliceBlue);
            string[] headings={"Main Menu","Display Mode","Resolution","Save Game","Controls","Inventory",
                "Brightness","Options","Audio Settings","Graphics","Accessibility","Controller","Subtitles","Exit Game"};
            for(int i=0;i<13;i++){
                g.DrawString(headings[i],font,label,36,32+i*64);
                g.DrawString(headings[(i+2)%headings.Length],font,label,555,32+i*64);
                g.DrawString(i==12?"Settings":headings[(i+6)%headings.Length],font,label,1060,32+i*64);
            }
        }
        var source=new Frame(page);
        var region=new Rectangle(930,726,510,174);
        var reader=new WindowsText();
        bool bilingual=reader.ReadBilingual(page)!=null;
        var full=new List<double>();var strip=new List<double>();
        Rectangle reference=default;
        bool Sample(bool partial,bool warm){
            var start=Stopwatch.GetTimestamp();
            var r=partial?region:new Rectangle(Point.Empty,page.Size);
            var snapshot=new Frame(source,r);
            var words=snapshot.WithReadOnlyBitmap(b=>bilingual?reader.ReadBilingual(b):reader.Read(b));
            if(words==null){report.WriteLine("FAIL no local Windows OCR");return false;}
            var patches=ExtractPatches(snapshot,words,false,"en");
            var found=patches.FirstOrDefault(p=>p.Text.Equals("Settings",StringComparison.OrdinalIgnoreCase)&&p.Box.Top+r.Y>790&&p.Box.Left+r.X>1050);
            if(found==null){
                report.WriteLine($"FAIL missing label in {r} ({string.Join(" | ",words.Where(w=>w.Box.Y+r.Y>770).Select(w=>w.Text))})");
                return false;
            }
            var projected=Motion.Shift(found,r.Left,r.Top);
            if(Motion.Track(projected,source,Point.Empty)!=Point.Empty){
                report.WriteLine("FAIL projected samples do not match the live label");return false;
            }
            double elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if(!partial)reference=projected.Box;
            if(partial&&(Math.Abs(projected.Box.X-reference.X)>3||Math.Abs(projected.Box.Y-reference.Y)>3)){
                report.WriteLine($"FAIL full={reference} crop={projected.Box}");return false;
            }
            if(!warm)(partial?strip:full).Add(elapsed);
            report.WriteLine($"{(warm?"warm ":"")}{(partial?"crop":"full")} {r.Width}x{r.Height} ms={elapsed:F2} {projected.Box}");
            return true;
        }
        if(!Sample(false,true)||!Sample(true,true))return 1;
        for(int i=0;i<5;i++){
            bool reverse=(i&1)!=0;
            if(!Sample(reverse,false)||!Sample(!reverse,false))return 1;
        }
        full.Sort();strip.Sort();
        report.WriteLine($"OK paired label and pixel alignment, median full={full[2]:F2} ms crop={strip[2]:F2} ms");
        return 0;
    }
}
