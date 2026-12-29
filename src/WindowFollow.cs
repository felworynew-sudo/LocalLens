using System.Runtime.InteropServices;
namespace LocalLens;

// Out-of-context events arrive on the installing UI thread. Always read
// the latest bounds, even if several notifications were queued during capture.
internal sealed class WindowFollow : IDisposable
{
    const uint LocationChange = 0x800B;
    delegate void Callback(nint hook,uint ev,nint hwnd,int obj,int child,uint tid,uint time);
    [DllImport("user32.dll")] static extern nint SetWinEventHook(uint first,uint last,
        nint module,Callback callback,uint process,uint thread,uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    readonly Callback callback;
    nint hook, target;
    public WindowFollow(Action<nint> moved)
    {
        callback=(id,ev,h,obj,child,tid,time)=>{
            if(id!=hook||h!=target||obj!=0||child!=0)return;
            try { moved(h); }
            catch(InvalidOperationException) { /* closed HWND or MoveOnly failure, retry on the next frame */ }
            catch(System.ComponentModel.Win32Exception) { /* retry on frame */ }
        };
    }
    public void Bind(nint window)
    {
        if(window==target)return;
        Dispose();
        if(window==0)return;
        uint thread=GetWindowThreadProcessId(window,out uint process);
        if(thread==0||process==0||process==Environment.ProcessId)return;
        target=window;
        hook=SetWinEventHook(LocationChange,LocationChange,0,callback,process,thread,2);
    }
    public void Dispose()
    {
        target=0;
        if(hook!=0)UnhookWinEvent(hook);
        hook=0;
    }
}
