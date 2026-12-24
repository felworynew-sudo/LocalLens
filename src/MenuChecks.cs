using System.Drawing.Imaging;
namespace LocalLens;

internal static class MenuChecks
{
    // Opaque GDI menu, no UIA tree. Draw source, actual translated tiles
    // and a native GDI reference independently, all at the same physical size.
    const int Width=400,Height=760;
    internal static void Run(string path,Action<bool,string> require){
        string[] labels=["Resume","New Game","Controls","Inventory","Map","Graphics","Audio","Language","Options","Save Game"];
        string[] translated=["Продолжить","Новая игра","Управление","Инвентарь","Карта","Графика","Звук","Язык","Параметры","Сохранить игру"];
        using var font=new Font("Segoe UI",25,GraphicsUnit.Pixel);
        using var fill=new SolidBrush(Color.FromArgb(22,33,58));
        using var src=new Bitmap(Width,Height,PixelFormat.Format32bppRgb);
        using var reference=new Bitmap(Width,Height,PixelFormat.Format32bppRgb);
        void Draw(Bitmap image,string[] words,int shift){
            using var g=Graphics.FromImage(image);
            g.Clear(Color.FromArgb(12,19,34));
            for(int i=0;i<words.Length;i++){
                g.FillRectangle(fill,35,32+70*i+shift,350,66);
                TextRenderer.DrawText(g,words[i],font,new Point(66,44+70*i+shift),Color.White,
                    TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
            }
        }
        Draw(src,labels,0);
        Draw(reference,translated,0);
        using var moved=new Bitmap(Width,Height,PixelFormat.Format32bppRgb);
        Draw(moved,labels,-7);
        var original=new Frame(src);
        var shifted=new Frame(moved);
        using var overlay=new Bitmap(Width,Height,PixelFormat.Format32bppPArgb);
        var tiles=new LineTiles();
        int aligned=0,painted=0,tracked=0,sized=0,guarded=0,exact=0;
        var report=new List<string>();
        static Rectangle Ink(Bitmap image,int row){
            int x0=Width,y0=Height,x1=0,y1=0;
            for(int y=34+row*70;y<96+row*70;y++)for(int x=36;x<382;x++)
                if(image.GetPixel(x,y).R>=110){
                    x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x+1);y1=Math.Max(y1,y+1);
                }
            return Rectangle.FromLTRB(x0,y0,x1,y1);
        }
        for(int i=0;i<labels.Length;i++){
            var measured=Ink(src,i);
            var p=LabelPatch.Extract(original,Rectangle.Inflate(measured,1,1),labels[i],false);
            if(p==null)continue;
            var room=LabelLayout.FindButton(original,p);
            if(room.Anchor==-1&&room.Right>70)aligned++;
            p=p with{Layout=room};
            if(Motion.Track(p,shifted,Point.Empty)==new Point(0,-7))tracked++;
            if(tiles.Draw(overlay,p,translated[i],Point.Empty))painted++;
            if(i==0){
                bool full=tiles.Prepare(overlay.Size,p,translated[i],Point.Empty,out _,out _,out var id);
                bool margin=tiles.Prepare(overlay.Size,p,translated[i],new Point(96,0),out _,out _,out var slidId);
                bool clipped=tiles.Prepare(overlay.Size,p,translated[i],new Point(220,0),out _,out _,out _);
                require(full&&margin&&id==slidId&&!clipped,
                    "unused button margins can leave viewport without flicker, clipped letters stay hidden");
            }
            if(p.Layout.SolidGuard!=0&&p.Mask.All(m=>overlay.GetPixel(m.X,m.Y-5).A==255&&
                overlay.GetPixel(m.X,m.Y+5).A==255))guarded++;
            var a=Ink(overlay,i);
            var b=Ink(reference,i);
            if(a==b)exact++;
            if(Math.Abs(a.Height-b.Height)<=2&&Math.Abs(a.Left-b.Left)<=3&&Math.Abs(a.Top-b.Top)<=2)sized++;
            double weight=LabelPatch.StrokeCoverage(original,p.Mask,p.Box,p.Foreground.ToArgb());
            report.Add($"{labels[i]}  source {p.Box}  translation {a}  native {b}  room {room}  coverage {weight:F3}");
        }
        tiles.Clear();
        using var pair=new Bitmap(Width*3,Height);
        using(var g=Graphics.FromImage(pair)){
            g.DrawImageUnscaled(src,0,0);
            g.DrawImageUnscaled(src,Width,0);
            g.DrawImageUnscaled(overlay,Width,0);
            g.DrawImageUnscaled(reference,Width*2,0);
        }
        pair.Save(Path.Combine(path,"menu-compare.png"),ImageFormat.Png);
        File.WriteAllLines(Path.Combine(path,"menu-metrics.txt"),report);
        require(aligned==labels.Length&&painted==labels.Length,$"left-aligned game menu controls keep available width {aligned}/{labels.Length}, painted {painted}");
        require(tracked==labels.Length,$"all GDI game labels survive vertical shift {tracked}/{labels.Length}");
        require(guarded==labels.Length,$"solid buttons mask original strokes for +/-5px of scroll between captures {guarded}/{labels.Length}");
        require(exact==labels.Length,$"same GDI reference and translated ink rectangles {exact}/{labels.Length}");
        require(sized==labels.Length,$"game menu matches native font ink height and anchor {sized}/{labels.Length}");
    }
}

internal sealed partial class Live
{
    internal static void VerifyRasterMenu(string path,Offline dictionary,Action<bool,string> require){
        using var font=new Font("Segoe UI",25,GraphicsUnit.Pixel);
        using var heading=new Font("Segoe UI",30,FontStyle.Bold,GraphicsUnit.Pixel);
        using var fill=new SolidBrush(Color.FromArgb(22,33,58));
        using var bg=new SolidBrush(Color.FromArgb(12,19,34));
        string[] labels=["Resume","New Game","Controls","Inventory","Map","Graphics","Audio","Language","Options"];
        var scanner=new WindowsText();
        using var proof=new Bitmap(800,540);
        var tiles=new LineTiles();
        var log=new List<string>();
        foreach(int start in new[]{0,4}){
            using var src=new Bitmap(400,540,PixelFormat.Format32bppRgb);
            using(var g=Graphics.FromImage(src)){
                g.Clear(Color.FromArgb(6,11,28));g.FillRectangle(bg,20,20,380,500);
                TextRenderer.DrawText(g,"Settings",heading,new Point(56,45),Color.White,TextFormatFlags.NoPadding);
                g.DrawLine(Pens.Gray,56,96,364,96);
                for(int i=0;i<5;i++){
                    g.FillRectangle(fill,35,112+i*70,350,66);
                    TextRenderer.DrawText(g,labels[start+i],font,new Point(66,124+i*70),Color.White,TextFormatFlags.NoPadding);
                }
            }
            var frame=new Frame(src);
            var read=Task.Run(()=>scanner.ReadBilingual(src)).GetAwaiter().GetResult();
            if(read==null){require(false,"Windows bilingual menu OCR unavailable");return;}
            var patches=ExtractPatches(frame,read,false,"en");
            using var overlay=new Bitmap(400,540,PixelFormat.Format32bppPArgb);
            int painted=0;
            tiles.BeginFrame();
            foreach(var p in patches){
                var target=dictionary.Translate(p.Text);
                log.Add($"{start} {p.Text} / {target} {p.Box} {p.Layout} bold={p.Bold} coverage={LabelPatch.StrokeCoverage(frame,p.Mask,p.Box,p.Foreground.ToArgb()):F3}");
                if(target!=null&&Motion.Track(p,frame,Point.Empty)==Point.Empty&&tiles.Draw(overlay,p,target,Point.Empty))painted++;
            }
            tiles.EndFrame();
            require(patches.All(p=>p.Bold==(p.Text=="Settings")),"GDI menu retains regular rows and bold heading");
            using(var g=Graphics.FromImage(proof)){
                int x=start==0?0:400;
                g.DrawImageUnscaled(src,x,0);g.DrawImageUnscaled(overlay,x,0);
            }
            require(patches.Any(p=>p.Text=="Settings")&&patches.All(p=>p.Layout.Anchor==-1&&p.Layout.Right>20)&&
                labels.Skip(start).Take(5).All(s=>patches.Any(p=>p.Text==s))&&painted==6,
                $"native OCR, local dictionary and game menu tiles at scroll {start*70}px, drawn {painted}/6");
        }
        tiles.Clear();
        proof.Save(Path.Combine(path,"game-menu.png"),ImageFormat.Png);
        File.WriteAllLines(Path.Combine(path,"game-menu.txt"),log);
    }
}
