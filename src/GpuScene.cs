using System.Drawing.Imaging;
using System.Runtime.InteropServices;
namespace LocalLens;

// Each line is immutable for a given tile serial. Only the first frame of
// a new tile uploads pixels. Subsequent scroll frames submit offsets.
internal sealed class GpuScene : IDisposable
{
    const string Library="LocalLensComposition.dll";
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory|DllImportSearchPath.System32)]
    static extern nint LensPrepare();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensAttach(nint handle,nint window);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensBegin(nint handle,int width,int height);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensTile(nint handle,ulong id,int x,int y,int width,int height,nint pixels,int stride);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensEnd(nint handle,uint veil);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensClear(nint handle);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int LensWaitForCommit(nint handle);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern void LensDispose(nint handle);
    internal SurfaceThread? Owner {get;set;}
    nint handle;
    Task<nint>? preparing;
    HashSet<ulong> uploaded=new(),drawing=new();
    public bool Active{get;private set;}
    bool failed;
    internal bool PreparationFinished=>preparing?.IsCompleted==true;
    internal bool CanPromote=>!failed&&!Active&&(handle!=0||PreparationFinished);
    internal bool WaitForCommitForTest()=>Active&&handle!=0&&LensWaitForCommit(handle)!=0;
    public void Prepare(){
        if(failed||handle!=0||preparing!=null)return;
        // The device is prepared without an HWND. Attach once on the window thread.
        preparing=Task.Run(static ()=>{
            var start=Diag.Ticks();
            nint device;
            try{device=LensPrepare();}
            catch(Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException){return (nint)0;}
            Diag.Event("gpu_prepare",("ms",(Diag.Ticks()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency),("ok",device!=0));
            return device;
        });
    }
    public bool Begin(nint window,Size size){
        if(failed)return false;
        try{
            if(handle==0){
                Prepare();
                if(!preparing!.IsCompleted)return false; // keep the CPU path until ready
                var task=preparing;
                preparing=null;
                if(!task.IsCompletedSuccessfully)return Fail();
                handle=task.Result;
                if(handle==0)return Fail();
                // Native Attach validates the owning thread. Only this one-time
                // call needs marshalling. Tiles and commits remain serialized here.
                if((Owner==null?LensAttach(handle,window):Owner.Attach(()=>LensAttach(handle,window)))==0)return Fail();
            }
            drawing.Clear();
            if(handle!=0&&LensBegin(handle,size.Width,size.Height)!=0)return true;
        }catch(Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException){}
        return Fail();
    }
    internal bool AddStrip(ulong id,Rectangle rect,Color color){
        if(rect.IsEmpty)return true;
        if(uploaded.Contains(id)){
            if(!drawing.Add(id))return Fail();
            return LensTile(handle,id,rect.X,rect.Y,rect.Width,rect.Height,0,0)!=0||Fail();
        }
        using var strip=new Bitmap(rect.Width,rect.Height,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(strip))g.Clear(color);
        return Add(id,rect.Location,strip);
    }
    // Retain a recently hidden nameplate only if its surface is already
    // resident. An offset outside both axes clips every pixel from the HWND.
    internal bool KeepClipped(ulong id,Size size){
        if(!uploaded.Contains(id)||drawing.Contains(id)||drawing.Count>=512)return true;
        drawing.Add(id);
        return LensTile(handle,id,-size.Width-8,-size.Height-8,size.Width,size.Height,0,0)!=0||Fail();
    }
    public bool Add(ulong id,Point pos,Bitmap bitmap){
        if(!drawing.Add(id))return Fail();
        int w=bitmap.Width,h=bitmap.Height;
        if(uploaded.Contains(id))
            return LensTile(handle,id,pos.X,pos.Y,w,h,0,0)!=0||Fail();
        var bits=bitmap.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
        try{return LensTile(handle,id,pos.X,pos.Y,w,h,bits.Scan0,bits.Stride)!=0||Fail();}
        finally{bitmap.UnlockBits(bits);}
    }
    public bool Commit(Color veil){
        if(LensEnd(handle,unchecked((uint)veil.ToArgb()))==0)return Fail();
        (uploaded,drawing)=(drawing,uploaded);
        Active=true;
        return true;
    }
    public void Clear(){
        if(!Active)return;
        Active=false;
        uploaded.Clear();
        if(handle!=0&&LensClear(handle)==0)Fail();
    }
    bool Fail(){failed=true;Dispose();return false;}
    public void Dispose(){
        if(preparing is {} pending){
            preparing=null;
            _=pending.ContinueWith(static task=>{
                if(task.IsCompletedSuccessfully&&task.Result!=0)LensDispose(task.Result);
            },TaskScheduler.Default);
        }
        if(handle!=0){LensDispose(handle);handle=0;}
        uploaded.Clear();drawing.Clear();Active=false;
    }
}
