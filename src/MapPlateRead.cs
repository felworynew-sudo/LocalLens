using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LocalLens;

internal static class MapPlateRead {
    // Desktop OCR sometimes reads a low-contrast game sign as a broken
    // place name. Keep the ordinary controls live. Only a transport suffix
    // on a geometrically verified nameplate can defer ambiguous map ink.
    internal static bool Defer(Frame f,List<LabelPatch> initial){
        if(f.W<560||f.H<300||(long)f.W*f.H>1000000||initial.Count is 0 or >16)return false;
        static bool Sign(LabelPatch p)=>p.Box.Height<=14&&p.Text.Length>=10&&
            (p.Text.EndsWith(" stop",StringComparison.OrdinalIgnoreCase)||
             p.Text.EndsWith(" station",StringComparison.OrdinalIgnoreCase));
        if(!initial.Exists(Sign))return false;
        var boxes=PlateCaptions.Find(f);
        bool OnPlate(LabelPatch p)=>boxes.Exists(r=>r.Contains(p.Box.Left+p.Box.Width/2,p.Box.Top+p.Box.Height/2)&&
            p.Box.Width<=r.Width+6&&p.Box.Height<=r.Height+4);
        var signs=initial.Where(t=>Sign(t)&&OnPlate(t)).ToArray();
        if(signs.Length==0)return false;
        // A short place name can be too narrow for the stop detector.
        // Leave it in its original alphabet if another sign repeats it,
        // with the same letter height and the very same solid fill.
        bool PlaceName(LabelPatch t){
            var r=t.Box;
            if(r.Left<1||r.Top<1||r.Right>=f.W||t.Text.Contains(' ')||!char.IsAsciiLetterUpper(t.Text[0]))return false;
            int fill=f.At(r.Left-1,r.Top-1);
            if(f.At(r.Right-1,r.Top-1)!=fill||f.At(r.Left-1,r.Bottom-1)!=fill)return false;
            return signs.Any(s=>s.Text.StartsWith(t.Text+" ",StringComparison.Ordinal)&&
                Math.Abs(s.Box.Height-r.Height)<=1&&s.Box.Left>0&&s.Box.Top>0&&
                f.At(s.Box.Left-1,s.Box.Top-1)==fill);
        }
        initial.RemoveAll(t=>t.Box.Height<=14&&t.Text.Length!=0&&(
            (Sign(t)&&OnPlate(t))||PlaceName(t)||
            (t.Box.Left<=2||t.Box.Right>=f.W-2)&&
            (char.IsLower(t.Text[0])||t.Text.Any(c=>c is '„' or '»' or '“'))));
        return true;
    }

    // Nearest-neighbour scaling can split a single name into several OCR
    // words. Remove only regular duplicate columns confirmed well outside
    // the caption, and only on the OCR sheet. Keep the original display box.
    static int[] Columns(Frame f,Rectangle b){
        if(b.Width<40||f.H<90)return Array.Empty<int>();
        List<int>? copies=null;
        int min=21,max=0;
        for(int x=b.Left+1;x<b.Right;x++){
            int y=b.Top;
            for(;y<b.Bottom;y++)if(f.At(x,y)!=f.At(x-1,y))break;
            if(y!=b.Bottom)continue;
            int varied=0,prev=-1;
            for(y=f.H/10;y<f.H-f.H/10;y+=Math.Max(1,f.H/32)){
                int c=f.At(x,y);
                if(c!=f.At(x-1,y))break;
                if(prev!=c)++varied;
                prev=c;
            }
            if(y<f.H-f.H/10||varied<6)continue;
            copies??=new();
            if(copies.Count>0){
                int distance=x-b.Left-copies[^1];
                min=Math.Min(min,distance);max=Math.Max(max,distance);
                if(min<4||max>20||max-min>1)return Array.Empty<int>();
            }
            copies.Add(x-b.Left);
        }
        if(copies==null||copies.Count<4||copies[0]>max+1||
            b.Width-copies[^1]>max+1)return Array.Empty<int>();
        return copies.ToArray();
    }
    internal static void VerifyColumns(Action<bool,string> check){
        var f=new Frame(new Size(140,142));
        var b=new Rectangle(16,28,108,10);
        for(int y=0;y<f.H;y++)for(int x=0;x<f.W;x++)f.Pixels[y*f.W+x]=x+y*173;
        check(Columns(f,b).Length==0,"native OCR plate width is preserved");
        for(int i=4;i<108;i+=9)for(int y=0;y<f.H;y++){
            int p=y*f.W+b.X+i;f.Pixels[p]=f.Pixels[p-1];
        }
        check(Columns(f,b).Length==12,"OCR removes regularly duplicated columns only on its sheet");
        f.Pixels[b.Top*f.W+b.Left+22]++;
        check(Columns(f,b).Length==0,"an unequal stroke cancels OCR column removal");
        Array.Fill(f.Pixels,0x555555);
        check(Columns(f,b).Length==0,"uniform UI backgrounds never count as resampling evidence");
    }

    // One small, monochrome Windows OCR batch. No model or texture retained.
    internal static List<LabelPatch> Scan(Frame frame,WindowsText reader,Func<bool> cancel){
        var result=new List<LabelPatch>(4);
        if(cancel())return result;
        var boxes=PlateCaptions.Find(frame);
        if(boxes.Count==0||cancel())return result;
        const int pitch=22,scale=3;
        int w=boxes.Max(x=>x.Width)+12;
        var widths=new int[boxes.Count];
        using var rows=new Bitmap(w,pitch*boxes.Count,PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(rows))g.Clear(Color.White);
        for(int i=0;i<boxes.Count;i++){
            var b=boxes[i];
            var copies=Columns(frame,b);
            widths[i]=b.Width-copies.Length;
            int bg=frame.At(b.Left-1,b.Top-1),peak=0;
            for(int y=b.Top;y<b.Bottom;y++)for(int x=b.Left;x<b.Right;x++)
                peak=Math.Max(peak,Frame.Diff(frame.At(x,y),bg));
            if(peak<55)continue;
            int top=i*pitch+(pitch-b.Height)/2;
            int skip=0;
            for(int x=0;x<b.Width;x++){
                if(skip<copies.Length&&copies[skip]==x){skip++;continue;}
                for(int y=0;y<b.Height;y++){
                    int v=255-255*Frame.Diff(frame.At(x+b.Left,y+b.Top),bg)/peak;
                    rows.SetPixel(x+6-skip,y+top,Color.FromArgb(v,v,v));
                }
            }
        }
        if(cancel())return result;
        using var sheet=new Bitmap(w*scale,rows.Height*scale,PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(sheet)){
            g.Clear(Color.White);
            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            g.DrawImage(rows,new Rectangle(0,0,sheet.Width,sheet.Height),0,0,w,rows.Height,GraphicsUnit.Pixel);
        }
        var words=reader.Read(sheet)??reader.ReadBilingual(sheet);
        if(words==null||cancel())return result;
        for(int i=0;i<boxes.Count;i++){
            var group=words.Where(t=>(t.Box.Y+t.Box.Height/2)/(pitch*scale)==i).OrderBy(t=>t.Box.X).ToArray();
            if(group.Length==0)continue;
            var b=boxes[i];
            if(group.First().Box.Left>scale*10||group.Last().Box.Right<scale*(widths[i]+2))continue;
            string s=string.Join(' ',group.Select(t=>t.Text.Trim()));
            if(PlateCaptions.Translate(s)==null)continue;
            var p=TinyAssist.Build(frame,b,s,false,-1);
            if(p!=null&&Motion.Track(p,frame,Point.Empty)==Point.Empty)result.Add(p);
        }
        Diag.Event("plates",("count",boxes.Count),("read",words.Count),("accepted",result.Count));
        return result;
    }
}
