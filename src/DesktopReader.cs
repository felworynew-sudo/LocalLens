using System.Diagnostics;
namespace LocalLens;

// Pure retained-mode decision vocabulary. DesktopDecisionChecks exercises this
// exact production helper; Poll maps Resubmit/Refetch/Start to Waiting to
// keep the last validated image until a fresh frame or bounded resync.
internal enum DesktopMove { Start, Wait, Fresh, Unchanged, Refetch, Resubmit, Resync, Failed }

internal readonly struct DesktopProbe
{
    internal readonly int Phase,Result,ElapsedMs,CompletedAgeMs,StampAgeMs,Rejects,CycleMs;
    internal readonly bool Warm,Disabled,Abandoned,BoundsMatch,NeedContent,StampValid;

    internal DesktopProbe(int phase,bool warm=true,bool disabled=false,bool abandoned=false,
        bool boundsMatch=true,int result=1,bool needContent=false,bool stampValid=true,
        int elapsedMs=100,int completedAgeMs=10,int stampAgeMs=20,int rejects=0,int cycleMs=100)
    {
        Phase=phase;Warm=warm;Disabled=disabled;Abandoned=abandoned;BoundsMatch=boundsMatch;
        Result=result;NeedContent=needContent;StampValid=stampValid;ElapsedMs=elapsedMs;
        CompletedAgeMs=completedAgeMs;StampAgeMs=stampAgeMs;Rejects=rejects;CycleMs=cycleMs;
    }
}

// Pure inputs for accepting one saved superseded DXGI frame as Fresh. The
// saved pixels remain in the worker's single frame buffer because the follow-
// up read returned no desktop update; only the original DXGI stamp is reused.
internal readonly struct DesktopConfirmProbe
{
    internal readonly int Phase,Result,WaitMs,CompletedAgeMs,SavedStampAgeMs,Rejects,CycleMs;
    internal readonly bool TimedOut,Disabled,Warm,Retained,Abandoned,BoundsMatch,AreaMatch,
        SavedValid,Moving,NeedContent;

    internal DesktopConfirmProbe(int phase=2,bool warm=true,bool disabled=false,
        bool abandoned=false,bool boundsMatch=true,bool areaMatch=true,int result=0,
        bool timedOut=true,bool needContent=true,bool savedValid=true,bool moving=false,
        bool retained=true,int waitMs=12,int completedAgeMs=8,int savedStampAgeMs=100,
        int rejects=0,int cycleMs=100)
    {
        Phase=phase;Warm=warm;Disabled=disabled;Abandoned=abandoned;BoundsMatch=boundsMatch;
        AreaMatch=areaMatch;Result=result;TimedOut=timedOut;NeedContent=needContent;
        SavedValid=savedValid;Moving=moving;Retained=retained;WaitMs=waitMs;
        CompletedAgeMs=completedAgeMs;SavedStampAgeMs=savedStampAgeMs;Rejects=rejects;
        CycleMs=cycleMs;
    }
}

// One demand-driven request at a time. No polling, prefetch or frame queue.
// The UI may switch to GDI even if the driver is still inside Map().
//
// retain=true is used once the UI already owns a validated image for a stable
// game/large-raster target. It never turns a slow, warming or retrying read
// into a synchronous GDI fallback storm on low RAM: a ready frame is painted
// only when its completion and DXGI present timestamp are recent. Late, stale,
// abandoned or old-bounds results are discarded and exactly one replacement
// request is submitted (returning Waiting; the worker wake is the only retry
// trigger). Retries are bounded by a short time budget and a stale-completion
// cap. Exhaustion requests a single synchronous resync, preserving the
// healthy worker. A stuck worker or a fatal read returns Failed so the
// caller disposes this single worker without overlapping threads. A discarded
// fresh frame sets needContent so a later no-update read cannot hide the lost
// update. One last late but valid same-area frame may be kept without copying;
// it is painted only after the next read is a real 12 ms DXGI_WAIT_TIMEOUT that
// confirms it is still current. The legacy retain=false flow is kept, and its
// initial GDI fallback warm-up can switch to retained polling on the very next
// Poll.
internal sealed class DesktopReader : IDisposable
{
    const int Idle=0,Requested=1,Ready=2;
    readonly AutoResetEvent work=new(false);
    Action<DesktopReader>? wake;
    static int occupied;
    int state;
    volatile bool stopping;
    Frame? pixels;
    Rectangle area;
    int result;
    long started,stamp;
    long requestStart,completed,cycleStart;
    uint wait;
    long requestSeq;
    int rejects,lastColdRefresh;
    bool warm,abandoned,retrying,needContent,disabled;
    // Worker writes lastTimedOut before publishing Ready; the UI takes it with
    // the same ownership handoff as result/stamp/pixels.
    volatile bool lastTimedOut;
    // UI-owned one-shot confirmation candidate. Only a timestamp and area are
    // retained; the pixels stay in the worker's existing frame buffer.
    bool savedValid;
    long savedStamp;
    Rectangle savedArea;
    internal bool Completed=>Volatile.Read(ref state)==Ready;
    // Never stack device creations after rapid focus changes or a driver
    // stall. GDI remains available until the previous device is released.
    internal static DesktopReader? TryStart(Action<DesktopReader> wake){
        if(Interlocked.CompareExchange(ref occupied,1,0)!=0)return null;
        try{return new DesktopReader(wake);}
        catch{Volatile.Write(ref occupied,0);throw;}
    }

    DesktopReader(Action<DesktopReader> wake){
        this.wake=wake;
        var thread=new Thread(Loop){Name="LocalLensDesktop",IsBackground=true};
        try{thread.Start();}catch{work.Dispose();throw;}
    }

    void Loop(){
        try{
            using var graphics=new LatestDesktop();
            while(true){
                work.WaitOne();
                if(stopping)return;
                bool timedOut=false;
                try{
                    if(pixels==null||pixels.W!=area.Width||pixels.H!=area.Height)
                        pixels=new Frame(area.Size);
                    result=graphics.Read(area,pixels,out stamp,wait);
                    timedOut=graphics.LastTimedOut;
                }catch(Exception){result=-1;timedOut=false;}
                lastTimedOut=timedOut;
                completed=Stopwatch.GetTimestamp();
                if(stopping)return;
                Volatile.Write(ref state,Ready);
                Volatile.Read(ref wake)?.Invoke(this);
            }
        }finally{work.Dispose();Volatile.Write(ref occupied,0);}
    }

    // Only the UI thread calls Poll and Dispose. The event and volatile state
    // transfer exclusive ownership. A superseded image is never presented
    // unless a real WAIT_TIMEOUT confirmed that it is still the latest.
    internal const int Waiting=3, Fallback=0, Fresh=1, Unchanged=2, Failed=-1;
    // The first request builds the device. Do not lose duplication for the
    // rest of a session because cold paging took three seconds. UI work and
    // rate-limited fallback snapshots continue without a second driver thread.
    internal const int StartupLimitMs=4800, StartupRefreshMs=360;
    // A visible game caption cannot use the 360 ms idle cadence while
    // DXGI creates its first device. Only bridge that one in-flight read.
    // Back off if startup lasts more than two seconds. No additional timer.
    internal static bool ColdRefreshDue(int elapsed,int last,bool movingInk){
        int period=!movingInk?StartupRefreshMs:elapsed<2000?42:100;
        return elapsed>=last&&elapsed-last>=period&&elapsed<=StartupLimitMs;
    }
    internal const int ReadyLateMs=60, StampFreshMs=70, RetryBudgetMs=800, StaleLimit=3;
    internal const int ConfirmReadyMs=16, ConfirmStampMs=300, ConfirmWaitMs=12;
    internal static bool Expired(long elapsed,Rectangle requested,Rectangle actual)=>
        elapsed>65||requested!=actual;

    static int Millis(long ticks){
        if(ticks<=0)return 0;
        long ms=(ticks/Stopwatch.Frequency)*1000L+(ticks%Stopwatch.Frequency)*1000L/Stopwatch.Frequency;
        return ms>int.MaxValue?int.MaxValue:(int)ms;
    }

    // Pure retained-mode policy used by PollRetained. No state is touched here:
    // callers supply the monotonic Stopwatch ages and the current handoff flags.
    internal static DesktopMove Decide(in DesktopProbe p){
        if(p.Disabled)return DesktopMove.Failed;
        if(p.Phase==Idle)return DesktopMove.Start;
        if(p.Phase==Requested){
            // The very first request includes device/driver creation. Cold
            // paging should not permanently disable an otherwise healthy reader.
            if(!p.Warm){
                if(p.ElapsedMs>StartupLimitMs)return DesktopMove.Failed;
                if(p.ElapsedMs>=StartupRefreshMs)return DesktopMove.Resync;
                return DesktopMove.Wait;
            }
            if(p.ElapsedMs>RetryBudgetMs)return DesktopMove.Failed;
            return DesktopMove.Wait;
        }
        if(p.Phase!=Ready)return DesktopMove.Failed;
        if(p.Result<0||p.Result>1)return DesktopMove.Failed;
        if(!p.Warm)return DesktopMove.Refetch;
        if(p.BoundsMatch&&!p.Abandoned&&p.CompletedAgeMs<=ReadyLateMs){
            if(p.Result==1){
                if(p.StampValid&&p.StampAgeMs<=StampFreshMs)return DesktopMove.Fresh;
            }else if(!p.NeedContent)return DesktopMove.Unchanged;
        }
        if(p.Rejects+1>=StaleLimit||p.CycleMs>RetryBudgetMs)return DesktopMove.Resync;
        return DesktopMove.Resubmit;
    }

    // Pure confirmation policy. A saved late frame is painted only after the
    // very next read is a real 12 ms DXGI_WAIT_TIMEOUT that completed promptly
    // for the same, still-unmoved area and the saved DXGI stamp is still fresh.
    // Mouse-only notifications, caps and every invalidated/warming/legacy state
    // fail closed.
    // Moving is recent activity *inside* the same window. Bounds checks and
    // Discard guard actual moves. Use a tighter age limit during a camera pan.
    internal static bool CanConfirm(in DesktopConfirmProbe p)=>
        !p.Disabled&&p.Retained&&p.Warm&&!p.Abandoned&&p.NeedContent&&
        p.Phase==Ready&&p.Result==0&&p.TimedOut&&p.WaitMs==ConfirmWaitMs&&
        p.CompletedAgeMs>=0&&p.CompletedAgeMs<=ConfirmReadyMs&&
        p.BoundsMatch&&p.AreaMatch&&p.SavedValid&&
        p.SavedStampAgeMs>=0&&p.SavedStampAgeMs<=(p.Moving?180:ConfirmStampMs)&&
        p.Rejects+1<StaleLimit&&p.CycleMs<=RetryBudgetMs;

    void InvalidateSaved(){
        savedValid=false;
        savedStamp=0;
        savedArea=default;
    }

    internal int Poll(Rectangle bounds,Frame live,ref long from,out long present,bool moving,bool retain=false,bool movingInk=false){
        present=0;
        if(disabled){InvalidateSaved();return Failed;}
        if(!retain){InvalidateSaved();return PollLegacy(bounds,live,ref from,out present,moving);}
        return PollRetained(bounds,live,ref from,out present,moving,movingInk);
    }

    // Original retain=false behavior, with the discarded-fresh-content guard
    // added across timeout, retry, abandonment and Discard paths.
    int PollLegacy(Rectangle bounds,Frame live,ref long from,out long present,bool moving){
        present=0;
        int phase=Volatile.Read(ref state);
        if(phase==Idle){
            area=bounds;
            // If we just missed the next present, let DXGI wake the reader.
            // There is no timer spin and no wait on the UI thread.
            wait=warm&&moving?12u:0u;
            started=from;
            requestStart=Stopwatch.GetTimestamp();
            abandoned=!warm;
            requestSeq++;
            Volatile.Write(ref state,Requested);
            work.Set();
            if(!warm){
                needContent=false;rejects=0;cycleStart=0;
                return Fallback;
            }
            return Waiting;
        }
        long elapsed=(from-started)*1000/Stopwatch.Frequency;
        // A late wakeup under paging pressure must not cascade into back-to-back
        // full GDI reads. Allow one fresh request before switching methods.
        if(!abandoned&&area==bounds&&elapsed>65&&elapsed<125&&!retrying){
            if(phase==Requested)return Waiting;
            if(phase==Ready&&result>=0){
                retrying=true;
                Volatile.Write(ref state,Idle);
                if(result==1)needContent=true;
                Diag.Event("capture_retry",("ms",elapsed));
                return PollLegacy(bounds,live,ref from,out present,false);
            }
        }
        if(!abandoned&&Expired(elapsed,area,bounds)){
            abandoned=true;
            Diag.Event("capture_timeout",("ms",elapsed),("moved",area!=bounds));
        }
        if(phase!=Ready){
            if(abandoned){
                needContent=false;rejects=0;cycleStart=0;
                return Fallback;
            }
            return Waiting;
        }
        Volatile.Write(ref state,Idle);
        if(result<0)return Failed;
        warm=true;retrying=false;
        if(abandoned){
            // GDI fallback delivers current content, including any discarded frame.
            needContent=false;rejects=0;cycleStart=0;
            return Fallback;
        }
        if(result==0){
            if(needContent){
                // Never answer Unchanged after a fresh frame was skipped.
                needContent=false;rejects=0;cycleStart=0;
                Diag.Event("capture_refresh",("ms",elapsed));
                return Fallback;
            }
            rejects=0;cycleStart=0;
            from=started;
            return Unchanged;
        }
        needContent=false;rejects=0;cycleStart=0;
        from=started;
        Array.Copy(pixels!.Pixels,live.Pixels,live.Pixels.Length);
        present=stamp;
        return Fresh;
    }

    // Only the single read overlapped with a verified camera update can
    // span two refresh intervals. AcquireNextFrame returns on the first
    // present. Idle, wheel and missed-frame confirmation keep their budgets.
    internal const uint CameraWaitMs=32;
    internal static uint WaitBudget(bool warm,bool moving,bool contentWait,bool follow)=>
        !warm?0u:contentWait?ConfirmWaitMs:follow&&moving?CameraWaitMs:moving?12u:0u;
    void SubmitRetained(Rectangle bounds,long from,bool moving,bool contentWait=false,bool follow=false){
        area=bounds;
        wait=WaitBudget(warm,moving,contentWait,follow);
        started=from;
        requestStart=Stopwatch.GetTimestamp();
        abandoned=!warm;
        retrying=false;
        requestSeq++;
        Volatile.Write(ref state,Requested);
        work.Set();
    }

    // Demand-driven refresh for first map validation. It uses the same single
    // worker, request slot and frame buffer; no second read or copy is made.
    internal bool WarmFor(Rectangle bounds)=>warm&&!stopping&&!disabled&&!abandoned&&area==bounds;
    internal long RequestSequence=>requestSeq;
    internal bool TryRefresh(Rectangle bounds,bool moving){
        if(!warm||stopping||disabled||abandoned||area!=bounds||
           Volatile.Read(ref state)!=Idle)return false;
        InvalidateSaved();
        SubmitRetained(bounds,Stopwatch.GetTimestamp(),moving,needContent);
        return true;
    }

    // The last Fresh poll already copied into the UI-owned live frame.
    // A verified fast move may overlap one wait for the next desktop present
    // with rendering. Never steal the buffer from a pending or completed read.
    internal bool FollowPresent(Rectangle bounds,long now){
        if(!warm||stopping||disabled||abandoned||needContent||area!=bounds||
           Volatile.Read(ref state)!=Idle)return false;
        InvalidateSaved();
        SubmitRetained(bounds,now,true,follow:true);
        return true;
    }

    int PollRetained(Rectangle bounds,Frame live,ref long from,out long present,bool moving,bool movingInk){
        present=0;
        int phase=Volatile.Read(ref state);
        if(phase==Idle){
            // Starting/warming (warm=false) still waits for the worker; it
            // never asks the caller for synchronous GDI in retained mode.
            InvalidateSaved();
            SubmitRetained(bounds,from,moving);
            return Waiting;
        }
        if(phase==Requested){
            long now=Stopwatch.GetTimestamp();
            int elapsedMs=Millis(now-requestStart);
            int cycleMs=cycleStart!=0?Millis(now-cycleStart):elapsedMs;
            // Do not touch worker-owned result/stamp/pixels while Requested.
            var waitMove=Decide(new DesktopProbe(phase,warm:warm,disabled:disabled,abandoned:abandoned,
                boundsMatch:area==bounds,result:0,needContent:needContent,stampValid:false,
                elapsedMs:elapsedMs,completedAgeMs:0,stampAgeMs:0,rejects:rejects,cycleMs:cycleMs));
            bool bridge=movingInk&&!warm&&area==bounds;
            if(waitMove==DesktopMove.Resync||bridge&&waitMove==DesktopMove.Wait){
                // Keep the one in-flight request owned by the worker. A slow
                // initialization gets at most one sync sample per interval.
                if(!ColdRefreshDue(elapsedMs,lastColdRefresh,bridge))return Waiting;
                lastColdRefresh=elapsedMs;
                abandoned=true;
                InvalidateSaved();
                Diag.Event("capture_warming",("ms",elapsedMs));
                return Fallback;
            }
            if(waitMove==DesktopMove.Failed){
                // Hard-stuck driver: terminal failure, never queue a second read.
                InvalidateSaved();
                disabled=true;
                Diag.Event("capture_failed",("reason","hang"),("ms",elapsedMs),("cycle",cycleMs));
                return Failed;
            }
            if(area!=bounds){
                InvalidateSaved();
                if(!abandoned){
                    // Cannot change area while the worker owns it. Mark it so the
                    // completion is discarded and one request is made for new bounds.
                    abandoned=true;
                    Diag.Event("capture_abandon",("reason","bounds"));
                }
            }
            return Waiting;
        }
        if(phase!=Ready){
            InvalidateSaved();
            disabled=true;
            return Failed;
        }

        // Ready transfers ownership back to the UI; snapshot before any resubmit.
        long completedAt=completed;
        long stampAt=stamp;
        int res=result;
        bool timedOut=lastTimedOut;
        uint requestedWait=wait;
        bool wasAbandoned=abandoned;
        bool boundsMatch=area==bounds;
        long nowReady=Stopwatch.GetTimestamp();
        int elapsedReady=Millis(nowReady-requestStart);
        int cycleReady=cycleStart!=0?Millis(nowReady-cycleStart):elapsedReady;
        int completedAge=Millis(nowReady-completedAt);
        bool stampValid=res==1&&stampAt>0;
        int stampAge=stampValid?Millis(nowReady-stampAt):0;
        bool savedStampValid=savedValid&&savedStamp>0&&savedStamp<=nowReady;
        int savedStampAge=savedStampValid?Millis(nowReady-savedStamp):0;
        bool savedAreaMatch=savedStampValid&&savedArea==area&&savedArea==bounds;
        var move=Decide(new DesktopProbe(Ready,warm:warm,disabled:disabled,abandoned:wasAbandoned,
            boundsMatch:boundsMatch,result:res,needContent:needContent,stampValid:stampValid,
            elapsedMs:elapsedReady,completedAgeMs:completedAge,stampAgeMs:stampAge,
            rejects:rejects,cycleMs:cycleReady));

        // Only a normal Resubmit decision keeps existing retry/stale caps.
        // Reuse the saved frame's pixels via the usual live copy, stamped with
        // its original DXGI present time, after a real timeout confirms it.
        if(move==DesktopMove.Resubmit&&CanConfirm(new DesktopConfirmProbe(phase:Ready,
            warm:warm,disabled:disabled,abandoned:wasAbandoned,boundsMatch:boundsMatch,
            areaMatch:savedAreaMatch,result:res,timedOut:timedOut,needContent:needContent,
            savedValid:savedStampValid,moving:moving,retained:true,waitMs:(int)requestedWait,
            completedAgeMs:completedAge,savedStampAgeMs:savedStampAge,rejects:rejects,
            cycleMs:cycleReady))){
            long confirmedStamp=savedStamp;
            Volatile.Write(ref state,Idle);
            warm=true;retrying=false;abandoned=false;rejects=0;cycleStart=0;needContent=false;
            InvalidateSaved();
            from=started;
            Array.Copy(pixels!.Pixels,live.Pixels,live.Pixels.Length);
            present=confirmedStamp;
            Diag.Event("capture_confirm",("ms",savedStampAge),("ready",completedAge),
                ("wait",(int)requestedWait));
            return Fresh;
        }

        if(move==DesktopMove.Fresh){
            Volatile.Write(ref state,Idle);
            warm=true;retrying=false;abandoned=false;rejects=0;cycleStart=0;needContent=false;
            InvalidateSaved();
            from=started;
            Array.Copy(pixels!.Pixels,live.Pixels,live.Pixels.Length);
            present=stampAt;
            return Fresh;
        }
        if(move==DesktopMove.Unchanged){
            Volatile.Write(ref state,Idle);
            warm=true;retrying=false;abandoned=false;rejects=0;cycleStart=0;needContent=false;
            InvalidateSaved();
            from=started;
            return Unchanged;
        }
        if(move==DesktopMove.Refetch){
            // A long cold start may straddle a final camera move. If its
            // resync preceded an update, confirm the image on the next read.
            if(lastColdRefresh!=0&&res==1)needContent=true;
            Volatile.Write(ref state,Idle);
            warm=true;retrying=false;abandoned=false;rejects=0;cycleStart=0;
            InvalidateSaved();
            SubmitRetained(bounds,from,moving);
            return Waiting;
        }
        if(move==DesktopMove.Resubmit){
            // A valid-stamped frame rejected only for being late/too old can
            // be the one saved candidate. The subsequent zero reads leave the
            // worker's pixels untouched; keep the DXGI stamp and its area.
            bool retainLate=res==1&&stampValid&&boundsMatch&&!wasAbandoned&&warm;
            Volatile.Write(ref state,Idle);
            if(res==1)needContent=true;
            if(cycleStart==0)cycleStart=requestStart;
            rejects++;
            abandoned=false;retrying=false;
            if(retainLate){
                savedValid=true;
                savedStamp=stampAt;
                savedArea=area;
            }else InvalidateSaved();
            Diag.Event("capture_discard",
                ("reason",RejectReason(res,boundsMatch,wasAbandoned,completedAge,stampValid,needContent)),
                ("ms",completedAge),("try",rejects));
            // A skipped present asks DXGI to wait briefly for either a newer
            // result or a real WAIT_TIMEOUT that confirms the saved frame.
            SubmitRetained(bounds,from,moving,needContent);
            return Waiting;
        }

        Volatile.Write(ref state,Idle);
        InvalidateSaved();
        if(move==DesktopMove.Resync){
            // A stale present followed by no-update reads is normal after
            // motion stops. Restore the skipped content exactly once and
            // keep this device for the next update. No worker owns pixels.
            Diag.Event("capture_resync",("reason",FailReason(res,elapsedReady,cycleReady,rejects)),
                ("cycle",cycleReady),("try",rejects));
            warm=true;retrying=false;abandoned=false;rejects=0;cycleStart=0;needContent=false;
            return Fallback;
        }
        disabled=true;
        Diag.Event("capture_failed",
            ("reason",FailReason(res,elapsedReady,cycleReady,rejects)),
            ("ms",elapsedReady),("cycle",cycleReady),("try",rejects));
        return Failed;
    }

    static string RejectReason(int result,bool boundsMatch,bool abandoned,int completedAge,
        bool stampValid,bool needContent){
        if(!boundsMatch)return "bounds";
        if(abandoned)return "abandoned";
        if(completedAge>ReadyLateMs)return "late";
        if(result==1)return stampValid?"stamp_stale":"stamp_missing";
        if(result==0&&needContent)return "refresh";
        return "retry";
    }

    static string FailReason(int result,int elapsedMs,int cycleMs,int rejectCount){
        if(result<0)return "fatal";
        if(rejectCount+1>=StaleLimit)return "stale_limit";
        if(cycleMs>RetryBudgetMs)return "cycle";
        if(elapsedMs>RetryBudgetMs)return "hang";
        return "failed";
    }

    internal void Discard(){abandoned=true;InvalidateSaved();}

    public void Dispose(){
        if(stopping)return;
        stopping=true;Volatile.Write(ref wake,null);
        try{work.Set();}catch(ObjectDisposedException){}
    }
}
