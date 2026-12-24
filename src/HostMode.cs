
namespace LocalLens;

// Hosted (--host) lifecycle: Brynhilda launches LocalLens as a child process and
// drives it over stdin/stdout. The only stdout written here is one fixed READY
// line; stdin understands only STOP, and EOF means the parent closed the pipe.
internal sealed partial class Live
{
    const string HostReadyLine="READY";
    const int HostBlinkDrainMs=550;

    int hostBegan,hostStopRequested,hostExitRequested;

    void StartHosted()
    {
        Post(HostBegin);
    }

    // Runs on the UI thread once Application.Run starts dispatching queued work.
    void HostBegin()
    {
        if(disposed)return;
        if(Interlocked.Exchange(ref hostBegan,1)!=0)return;

        if(!layer.CaptureExcluded){HostRequestExit();return;}
        if(!tick.Enabled)Switch();   // same start path as the tray/hotkey

        // Handshake only: fixed READY, then flush. A broken stdout pipe means the
        // parent is already gone, so exit instead of lingering without a host.
        try{
            Console.Out.WriteLine(HostReadyLine);
            Console.Out.Flush();
        }catch(IOException){
            HostRequestExit();return;
        }catch(ObjectDisposedException){
            HostRequestExit();return;
        }

        // The reader starts only after Switch(), so a STOP already buffered in stdin
        // cannot race ahead of the start and toggle translation back off.
        _=Task.Run(HostReadCommands);
    }

    // Background stdin reader. STOP is handled once; EOF or a broken stdin pipe asks
    // the UI thread to exit immediately.
    async Task HostReadCommands()
    {
        try{
            while(true){
                string? line=await Console.In.ReadLineAsync().ConfigureAwait(false);
                if(line==null){HostRequestExit();return;}
                if(string.Equals(line.Trim(),"STOP",StringComparison.OrdinalIgnoreCase)){
                    HostRequestStop();
                    return;   // STOP owns shutdown; later EOF must not cut the blink short
                }
            }
        }catch(Exception){
            // Closed/broken stdin is equivalent to EOF; never surface errors on stdout.
            HostRequestExit();
        }
    }

    void HostRequestStop()
    {
        if(Interlocked.Exchange(ref hostStopRequested,1)!=0)return;
        if(!Post(HostStopOnUi))HostRequestExit();
    }

    // UI thread: stop through the normal closing blink, keep pumping frames while it
    // runs, then exit after a bounded drain so shutdown cannot hang on the animation.
    void HostStopOnUi()
    {
        if(disposed||Volatile.Read(ref hostExitRequested)!=0)return;
        if(tick.Enabled&&!closing)Switch();
        _=Task.Delay(HostBlinkDrainMs).ContinueWith(t=>HostRequestExit(),TaskScheduler.Default);
    }

    // Safe from any thread; ExitThread itself is always posted to the UI thread at
    // most once, even if EOF and the STOP drain finish together.
    void HostRequestExit()
    {
        if(Interlocked.Exchange(ref hostExitRequested,1)!=0)return;
        Post(HostExitOnUi);
    }

    void HostExitOnUi()
    {
        if(!disposed)ExitThread();
    }
}
