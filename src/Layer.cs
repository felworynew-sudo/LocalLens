using System.Drawing.Imaging;
using System.Runtime.InteropServices;
namespace LocalLens;

internal sealed class Layer : Form
{
    [StructLayout(LayoutKind.Sequential)] struct Blend { public byte Op,Flags,Alpha,Mode; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader { public uint Size; public int Width,Height; public ushort Planes,BitCount; public uint Compression,SizeImage; public int XPelsPerMeter,YPelsPerMeter; public uint ClrUsed,ClrImportant; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr wnd,IntPtr dc,ref Point dst,ref Size size,IntPtr mem,ref Point src,int key,ref Blend blend,int flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] static extern IntPtr CreateDIBSection(IntPtr dc,ref BitmapInfo info,uint usage,out IntPtr bits,IntPtr section,uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    // A layered tool window is not reliably non-activating on its FIRST show
    // just because WS_EX_NOACTIVATE is set. Every show/position must also carry
    // SWP_NOACTIVATE (0x10) and the first show must use SW_SHOWNOACTIVATE.
    const uint SWP_NOZORDER=0x0004,SWP_NOSIZE=0x0001,SWP_NOMOVE=0x0002,SWP_NOACTIVATE=0x0010,SWP_SHOWWINDOW=0x0040;
    const int HWND_TOPMOST=-1,SW_HIDE=0,SW_SHOWNOACTIVATE=4;
    const int WM_MOUSEACTIVATE=0x0021,MA_NOACTIVATEANDEAT=4;
    const int GWLP_HWNDPARENT=-8;
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,uint flags);
    [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd,int index,IntPtr value);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int cmd);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
    readonly SurfaceThread? driver;
    internal nint Surface=>driver?.Handle??Handle;
    internal void FollowWindow(nint hwnd)=>driver?.Bind(hwnd);
    internal bool SameDimensions(Size size)=>GetWindowRect(Handle,out var r)&&
        size.Width==r.Right-r.Left&&size.Height==r.Bottom-r.Top;
    internal void Dismiss()=>ShowWindow(Surface,SW_HIDE);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr wnd,uint flags);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd,out NativeRect r);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left,Top,Right,Bottom; }

    // Hidden owner: an owned window is kept out of the top-level activation
    // set, so presenting it cannot raise it or steal focus from the app.
    sealed class AnchorWindow : NativeWindow
    {
        internal AnchorWindow()
        {
            var cp=new System.Windows.Forms.CreateParams();
            cp.Caption="LocalLensAnchor";
            cp.Style=0;cp.ExStyle=0x80; // WS_EX_TOOLWINDOW, never shown
            cp.X=cp.Y=cp.Width=cp.Height=0;
            CreateHandle(cp);
        }
        internal void Release()=>DestroyHandle();
    }
    readonly AnchorWindow? anchor;
    bool presented;
    internal readonly GpuScene Scene=new();
    IntPtr dibDc,dibBitmap,dibOld,dibBits;
    Size dibSize,uploadedSize;
    public event Action? Toggle;
    public bool Registered {get;}
    public bool CaptureExcluded {get;}
    public Layer(bool registerShortcut=true,bool separate=false,SurfaceThread? pending=null)
    {
        anchor=new AnchorWindow();
        // Do NOT set TopMost here: a topmost HWND created during the constructor
        // is activated by WinForms/Windows even with WS_EX_NOACTIVATE. The layer
        // is made topmost later, only on the first non-activating Present.
        FormBorderStyle=FormBorderStyle.None; ShowInTaskbar=false; TopMost=false;
        StartPosition=FormStartPosition.Manual; AutoScaleMode=AutoScaleMode.None;
        Registered=registerShortcut&&RegisterHotKey(Handle,1,0x4007,(uint)Keys.T);
        CaptureExcluded=SetWindowDisplayAffinity(Handle,0x11);
        if(separate&&CaptureExcluded){driver=SurfaceThread.Create(pending);Scene.Owner=driver;}
        else pending?.Dispose();
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if(anchor!=null&&IsHandleCreated)SetWindowLongPtr(Handle,GWLP_HWNDPARENT,anchor.Handle);
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams {
        get {var p=base.CreateParams; p.ExStyle|=0x80000|0x20|0x08000000|0x80;return p;}
    }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==WM_MOUSEACTIVATE){m.Result=(IntPtr)MA_NOACTIVATEANDEAT;return;}
        if(m.Msg==0x312) Toggle?.Invoke();
        else base.WndProc(ref m);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)Scene.Dispose();
        ReleaseSurface();
        if(disposing)driver?.Dispose();
        if(IsHandleCreated && Registered)UnregisterHotKey(Handle,1);
        base.Dispose(disposing);
        if(disposing)anchor?.Release();
    }
    public static Rectangle Area(IntPtr hwnd)
    {
        if(hwnd==0||IsIconic(hwnd)||!GetWindowRect(hwnd,out var r))return Rectangle.Empty;
        var a=Rectangle.Intersect(SystemInformation.VirtualScreen,Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom));
        return a.Width<30||a.Height<20||a.Width*(long)a.Height>17000000 ? Rectangle.Empty:a;
    }
    Bitmap? sharedCanvas;
    internal Bitmap Canvas(Size size){
        EnsureSurface(size);
        return sharedCanvas??=new Bitmap(size.Width,size.Height,size.Width*4,PixelFormat.Format32bppPArgb,dibBits);
    }
    internal void ReleaseSurface()
    {
        Scene.Clear();
        ReleaseBitmap();
    }
    void ReleaseBitmap()
    {
        sharedCanvas?.Dispose();sharedCanvas=null;
        if(dibDc!=IntPtr.Zero&&dibOld!=IntPtr.Zero&&dibOld!=(IntPtr)(-1))SelectObject(dibDc,dibOld);
        if(dibBitmap!=IntPtr.Zero)DeleteObject(dibBitmap);
        if(dibDc!=IntPtr.Zero)DeleteDC(dibDc);
        dibDc=dibBitmap=dibOld=dibBits=IntPtr.Zero;dibSize=Size.Empty;
    }
    void EnsureSurface(Size size)
    {
        if(dibDc!=IntPtr.Zero&&dibSize==size)return;
        // The DIB only backs software painting. The composited scene can
        // remain visible throughout a resize, including the next allocation.
        ReleaseBitmap();
        IntPtr dc=IntPtr.Zero,bmp=IntPtr.Zero,old=IntPtr.Zero,bits=IntPtr.Zero;
        try{
            dc=CreateCompatibleDC(IntPtr.Zero);
            if(dc==IntPtr.Zero)throw new InvalidOperationException("Ошибка контекста");
            var info=new BitmapInfo{Header=new BitmapInfoHeader{
                Size=(uint)Marshal.SizeOf<BitmapInfoHeader>(),Width=size.Width,Height=-size.Height,
                Planes=1,BitCount=32,Compression=0},Colors=0};
            bmp=CreateDIBSection(dc,ref info,0,out bits,IntPtr.Zero,0);
            if(bmp==IntPtr.Zero||bits==IntPtr.Zero)throw new InvalidOperationException("Ошибка изображения");
            old=SelectObject(dc,bmp);
            if(old==IntPtr.Zero||old==(IntPtr)(-1))throw new InvalidOperationException("Ошибка изображения");
            dibDc=dc;dibBitmap=bmp;dibOld=old;dibBits=bits;dibSize=size;
        }catch{
            if(old!=IntPtr.Zero&&old!=(IntPtr)(-1))SelectObject(dc,old);
            if(bmp!=IntPtr.Zero)DeleteObject(bmp);
            if(dc!=IntPtr.Zero)DeleteDC(dc);
            throw;
        }
    }
    void UploadLayer(IntPtr dc,Point origin,Size size)
    {
        Point src=default;
        var blend=new Blend{Alpha=255,Mode=1};
        if(!UpdateLayeredWindow(Surface,IntPtr.Zero,ref origin,ref size,dc,ref src,0,ref blend,2))
            throw new InvalidOperationException("Ошибка вывода слоя");
        uploadedSize=size;
    }
    unsafe void PresentPArgb(Bitmap image,Point origin)
    {
        Size size=image.Size;
        EnsureSurface(size);
        try{
            int w=size.Width,h=size.Height,rowBytes=checked(w*4);
            BitmapData data=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
            try{
                byte* src=(byte*)data.Scan0,dst=(byte*)dibBits;
                int stride=data.Stride;
                if(stride==rowBytes){
                    long total=(long)rowBytes*h;
                    Buffer.MemoryCopy(src,dst,total,total);
                }else{
                    for(int y=0;y<h;y++){
                        byte* srcRow=src+(long)y*stride;
                        Buffer.MemoryCopy(srcRow,dst+(long)y*rowBytes,rowBytes,rowBytes);
                    }
                }
            }finally{image.UnlockBits(data);}
            UploadLayer(dibDc,origin,size);
        }catch{
            ReleaseSurface();
            throw;
        }
        Reveal();
    }
    void PresentLegacy(Bitmap image,Point origin)
    {
        Size size=image.Size;
        IntPtr dc=IntPtr.Zero,bmp=IntPtr.Zero,old=IntPtr.Zero;
        try{
            dc=CreateCompatibleDC(IntPtr.Zero);
            if(dc==IntPtr.Zero)throw new InvalidOperationException("Ошибка контекста");
            bmp=image.GetHbitmap(Color.FromArgb(0));
            if(bmp==IntPtr.Zero)throw new InvalidOperationException("Ошибка изображения");
            old=SelectObject(dc,bmp);
            if(old==IntPtr.Zero||old==(IntPtr)(-1))throw new InvalidOperationException("Ошибка изображения");
            UploadLayer(dc,origin,size);
        }finally{
            if(old!=IntPtr.Zero&&old!=(IntPtr)(-1))SelectObject(dc,old);
            if(bmp!=IntPtr.Zero)DeleteObject(bmp);
            if(dc!=IntPtr.Zero)DeleteDC(dc);
        }
        Reveal();
    }
    void Reveal()
    {
        // First show is non-activating; only a hidden-to-visible reveal reasserts topmost.
        bool reveal=!presented||!IsWindowVisible(Surface);
        if(!presented){ShowWindow(Surface,SW_SHOWNOACTIVATE);presented=true;}
        if(reveal)SetWindowPos(Surface,(IntPtr)HWND_TOPMOST,0,0,0,0,
            SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE|SWP_SHOWWINDOW);
    }
    public void Present(Bitmap image,Point origin)
    {
        // On GPU -> CPU transitions upload the replacement under the old
        // visual tree before removing it. Clearing first exposed the source
        // for an entire compositor cycle (or longer on a busy machine).
        if(ReferenceEquals(image,sharedCanvas)){
            UploadLayer(dibDc,origin,dibSize);
            Scene.Clear();
            Reveal();
            return;
        }
        if(image.PixelFormat==PixelFormat.Format32bppPArgb)PresentPArgb(image,origin);
        else PresentLegacy(image,origin);
        Scene.Clear();
    }
    // The underlying layered window remains transparent and click-through.
    // GPU visuals use a separate retained tree above its empty background.
    internal bool CommitScene(Size size,Point origin,Color veil)
    {
        bool hidden=!IsWindowVisible(Surface);
        bool handoff=(!Scene.Active||uploadedSize!=size)&&!hidden;
        if(hidden||handoff){
            var surface=Canvas(size);
            using(var g=Graphics.FromImage(surface))g.Clear(Color.Transparent);
            // A new composition target needs a visible window of the right size.
            if(hidden){UploadLayer(dibDc,origin,size);Reveal();}
        }
        // UpdateLayeredWindow copies the DIB. Retain the last presented CPU
        // frame until DirectComposition accepts its replacement. On failure
        // the regular software render can replace the old frame directly.
        if(!Scene.Commit(veil))return false;
        if(handoff)UploadLayer(dibDc,origin,size);
        return true;
    }
    public void MoveOnly(Point origin)
    {
        if(!IsHandleCreated||!IsWindowVisible(Surface))return;
        if(GetWindowRect(Surface,out var current)&&current.Left==origin.X&&current.Top==origin.Y)return;
        if(!SetWindowPos(Surface,IntPtr.Zero,origin.X,origin.Y,0,0,
            SWP_NOSIZE|SWP_NOACTIVATE|SWP_NOZORDER))
            throw new InvalidOperationException("Ошибка перемещения слоя");
    }
    public static void SetWindowPosPublic(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags)
    {
        SetWindowPos(h, after, x, y, w, hgt, flags);
    }
}
