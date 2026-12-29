using System.Runtime.InteropServices;
using System.Drawing.Imaging;
namespace LocalLens;

// Explicit local integration test. Sample only the two colour markers of
// our synthetic fixture. Never log any screen data or activate a window.
internal static class CompositionTest
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(nint hwnd,uint flags);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point pt);
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd,nint dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(nint dc,int x,int y);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    sealed class SampleForm:Form{
        protected override bool ShowWithoutActivation=>true;
        protected override CreateParams CreateParams{
            get{var p=base.CreateParams;p.ExStyle|=0x08000000|0x80;return p;}
        }
    }
    static void Settle(){
        for(int i=0;i<4;i++){Application.DoEvents();DwmFlush();Thread.Sleep(10);}
    }
    public static int Run(string path){
        Directory.CreateDirectory(path);
        using var output=new StreamWriter(Path.Combine(path,"composition.txt")){AutoFlush=true};
        int failures=0;
        bool Check(bool ok,string name){output.WriteLine((ok?"OK ":"FAIL ")+name);if(!ok)failures++;return ok;}
        var foreground=Layer.GetForegroundWindow();
        var bounds=Screen.PrimaryScreen!.WorkingArea;
        var origin=new Point(bounds.Left+24,bounds.Top+38);
        var size=new Size(152,64);
        using var bg=new SampleForm{ShowInTaskbar=false,FormBorderStyle=FormBorderStyle.None,
            StartPosition=FormStartPosition.Manual,BackColor=Color.Blue,AutoScaleMode=AutoScaleMode.None,
            Bounds=new Rectangle(origin,size),TopMost=true};
        using var layer=new Layer(false,true);
        if(Environment.GetEnvironmentVariable("LOCALLENS_SURFACE_THREAD")!="0")
            Check(layer.Surface!=layer.Handle,"dedicated position pump owns the visible window");
        using var block=new Bitmap(40,40,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(block))g.Clear(Color.Red);
        var gpu=layer.Scene;
        bool Draw(int x,Color tint){
            layer.Canvas(size);
            if(!gpu.Begin(layer.Surface,size)||!gpu.Add(1,new Point(x,12),block)||
                !layer.CommitScene(size,origin,tint))return false;
            // DwmFlush alone does not say whether DirectComposition has
            // finished processing this particular visual tree yet.
            var wait=System.Diagnostics.Stopwatch.StartNew();
            bool accepted=gpu.WaitForCommitForTest();
            output.WriteLine($"DComp commit wait {wait.Elapsed.TotalMilliseconds:F2} ms");
            return accepted;
        }
        bool Marker(int x,bool red){
            var p=new Point(origin.X+x,origin.Y+32);
            if(WindowFromPoint(p)!=bg.Handle)return false;
            nint dc=GetDC(0);
            try{
                uint c=GetPixel(dc,p.X,p.Y);
                int r=(int)c&255,b=(int)(c>>16)&255;
                return red?r>b+90:b>r+90;
            }finally{ReleaseDC(0,dc);}
        }
        try{
            if(!Check(layer.CaptureExcluded,"capture exclusion supported"))return 1;
            gpu.Prepare();
            gpu.Prepare(); // a repeated toggle must reuse the pending device
            if(!Check(SpinWait.SpinUntil(()=>gpu.PreparationFinished,TimeSpan.FromSeconds(15)),
                "background device preparation finished"))return 1;
            Check(!gpu.Active,"preparing a device leaves the layer untouched");
            if(!Check(SetWindowDisplayAffinity(layer.Surface,0),"synthetic markers visible to test"))return 1;
            bg.Show();Settle();
            if(!Check(Marker(32,false)&&Marker(112,false),"background visible"))return 1;
            if(!Check(Draw(12,Color.Transparent),"hardware initialization and commit"))return 1;
            Settle();
            Check(Marker(32,true)&&Marker(112,false),"visible tile and transparent background");
            Check(WindowFromPoint(new Point(origin.X+32,origin.Y+32))==bg.Handle,"click-through");
            if(!Check(Draw(92,Effects.VeilColor),"retained offset commit"))return 1;
            Settle();
            Check(Marker(32,false)&&Marker(112,true),"old tile removed and new position visible");
            if(!Check(gpu.Begin(layer.Surface,size)&&gpu.KeepClipped(1,block.Size)&&
                gpu.KeepClipped(999,block.Size)&&layer.CommitScene(size,origin,Effects.VeilColor)&&
                gpu.WaitForCommitForTest(),"park an uploaded label without uploading a missing tile"))return 1;
            Settle();
            Check(Marker(32,false)&&Marker(112,false),"parked tile leaves no stale pixels");
            using(var g=Graphics.FromImage(block))g.Clear(Color.Blue);
            if(!Check(Draw(92,Color.Transparent),"restore parked tile"))return 1;
            Settle();
            Check(Marker(32,false)&&Marker(112,true),"return reuses the GPU surface without reading the CPU bitmap");
            using(var g=Graphics.FromImage(block))g.Clear(Color.Red);
            gpu.Clear();Settle();
            Check(Marker(32,false)&&Marker(112,false),"clear");
            var cpu=layer.Canvas(size);
            using(var g=Graphics.FromImage(cpu)){
                g.Clear(Color.Transparent);
                g.DrawImageUnscaled(block,92,12);
            }
            layer.Present(cpu,origin);
            Settle();
            Check(Marker(32,false)&&Marker(112,true),"software marker before GPU handoff");
            if(!Check(Draw(12,Color.Transparent),"handoff from visible CPU frame"))return 1;
            Settle();
            Check(Marker(32,true)&&Marker(112,false),"hardware replaces previous CPU frame");
            size=new Size(112,64);
            layer.Canvas(size);
            Settle();
            Check(gpu.Active&&Marker(32,true),"DIB resize preserves the last committed GPU frame");
            if(!Check(Draw(12,Effects.VeilColor),"retained resize commit"))return 1;
            Settle();
            var resized=Layer.Area(layer.Surface);
            Check(resized==new Rectangle(origin,size),$"resized native window {resized} requested {size}");
            Check(Marker(32,true),"marker in resized window");
            Check(Marker(112,false),"background beyond resized window");
            size=new Size(152,64);
            if(!Check(gpu.Begin(layer.Surface,size)&&layer.CommitScene(size,origin,Effects.VeilColor),
                "empty frame between two scrolling pages"))return 1;
            Settle();
            Check(gpu.Active&&Marker(32,false)&&Marker(112,false),"no stale tiles on an empty page");
            if(!Check(Draw(92,Color.Transparent),"restore retained scene after empty frame"))return 1;
            Settle();
            Check(Marker(32,false)&&Marker(112,true),"restored marker");
            cpu=layer.Canvas(size);
            using(var g=Graphics.FromImage(cpu)){
                g.Clear(Color.Transparent);
                g.DrawImageUnscaled(block,12,12);
            }
            layer.Present(cpu,origin);
            Settle();
            Check(!gpu.Active&&Marker(32,true)&&Marker(112,false),"CPU replaces a committed GPU frame");
            gpu.Clear();Settle();
            Check(SetWindowDisplayAffinity(layer.Surface,0x11),"capture exclusion restored");
            if(Check(Draw(12,Effects.VeilColor),"protected surface commit")){
                Settle();
                Check(Marker(32,false)&&Marker(112,false),"overlay absent from screen capture");
            }
            Check(Layer.GetForegroundWindow()==foreground,"foreground unchanged");
        }catch(Exception e){Check(false,e.GetType().Name);}
        return failures==0?0:1;
    }
}
