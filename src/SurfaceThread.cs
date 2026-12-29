namespace LocalLens;

// The HWND is moved on its own message queue. Windows delivers location
// notifications there even while the main UI is waiting for DWM, text metrics
// or a scan callback. Neither pixels nor OCR state are shared with this pump.
internal sealed class SurfaceThread:IDisposable
{
    readonly TaskCompletionSource<nint> ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    Layer? host;
    WindowFollow? watch;
    nint target;
    volatile bool stopping;
    internal nint Handle {get;private set;}
    SurfaceThread(){}

    // Start the same single STA early. The main thread can initialize
    // WinForms, preferences and the lexicon while this window is built.
    internal static SurfaceThread? BeginCreate(){
        if(Environment.GetEnvironmentVariable("LOCALLENS_SURFACE_THREAD")=="0")return null;
        var owner=new SurfaceThread();
        try{
            var runner=new Thread(owner.Run){Name="LocalLensPosition",IsBackground=true};
            runner.SetApartmentState(ApartmentState.STA);
            runner.Start();
            return owner;
        }catch(Exception ex){Diag.Event("surface_start",("error",ex.GetType().Name));}
        owner.Dispose();return null;
    }
    internal static SurfaceThread? Create(SurfaceThread? pending=null){
        var owner=pending??BeginCreate();
        if(owner==null)return null;
        long began=System.Diagnostics.Stopwatch.GetTimestamp();
        try{
            if(owner.ready.Task.Wait(1800)&&(owner.Handle=owner.ready.Task.Result)!=0){
                if(Diag.FramesEnabled)Diag.Event("surface_ready",("early",pending!=null),
                    ("wait",System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds));
                return owner;
            }
        }catch(Exception ex){Diag.Event("surface_start",("error",ex.GetType().Name));}
        owner.Dispose();return null;
    }
    void Run(){
        try{
            using var window=new Layer(false);
            if(!window.CaptureExcluded||stopping)return;
            using var follow=new WindowFollow(h=>{
                if(stopping||h!=Volatile.Read(ref target)||Layer.GetForegroundWindow()!=h||
                    !Layer.IsWindowVisible(window.Handle))return;
                var screen=Layer.Area(h);
                // Size changes are a separate operation owned by the renderer.
                if(screen.IsEmpty||!window.SameDimensions(screen.Size))return;
                window.MoveOnly(screen.Location);
            });
            host=window;watch=follow;
            ready.TrySetResult(window.Handle);
            if(!stopping)Application.Run();
        }catch(Exception ex){Diag.Event("surface_stop",("error",ex.GetType().Name));}
        finally{ready.TrySetResult(0);}
    }
    internal int Attach(Func<int> attach){
        if(stopping||host==null)return 0;
        try{return host.Invoke(attach);}
        catch(InvalidOperationException){return 0;}
        catch(System.Reflection.TargetInvocationException){return 0;}
    }
    internal void Bind(nint window){
        if(stopping||Interlocked.Exchange(ref target,window)==window)return;
        try{host?.BeginInvoke((Action)(()=>watch?.Bind(Volatile.Read(ref target))));}
        catch(InvalidOperationException){}
    }
    public void Dispose(){
        if(stopping)return;
        stopping=true;
        try{host?.BeginInvoke((Action)Application.ExitThread);}
        catch(InvalidOperationException){}
    }
}
