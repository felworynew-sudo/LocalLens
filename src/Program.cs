using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
namespace LocalLens;

internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        long entered=Stopwatch.GetTimestamp();
        ApplicationConfiguration.Initialize();
        Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT","2");
        int minWorkers=Math.Max(16,Environment.ProcessorCount*2);
        ThreadPool.SetMinThreads(minWorkers,minWorkers);
        // Optional bench-only priority override; normal launch keeps default priority.
        string? priority=Environment.GetEnvironmentVariable("LOCAL_LENS_PRIORITY");
        if(priority=="above")Process.GetCurrentProcess().PriorityClass=ProcessPriorityClass.AboveNormal;
        else if(priority=="high")Process.GetCurrentProcess().PriorityClass=ProcessPriorityClass.High;
        if(args.Length==2 && args[0]=="--test-corpus")return Live.TestCorpus(args[1]);
        if(args.Length==2 && args[0]=="--test-quality")return Live.TestQuality(args[1]);
        if(args.Length==2 && args[0]=="--test")return Checks.Run(args[1]);
        if(args.Length==2 && args[0]=="--test-motion")return Checks.Run(args[1],true);
        if(args.Length==2 && args[0]=="--test-rows")return Live.TestRows(args[1]);
        if(args.Length==2 && args[0]=="--gpu-test")return CompositionTest.Run(args[1]);
        if(args.Length==2 && args[0]=="--uishot")return UiShot.Run(args[1]);
        bool hosted=args.Length==1&&args[0]=="--host";
        using var single=new Mutex(true,"LocalLensOfflineTranslator",out bool owner);
        if(!owner){if(hosted)return 2;MessageBox.Show("LocalLens уже запущен. Переключение перевода — Ctrl + Alt + Shift + T.");return 0;}
        if(Diag.FramesEnabled)Diag.Event("entry",("entered",entered));
        // Ownership passes to the layer below. The outer scope also covers
        // failures before Live finishes constructing (Dispose is idempotent).
        using var pending=hosted?SurfaceThread.BeginCreate():null;
        // Use the same preference snapshot for warm-up and the live session.
        var prefs=LanguagePreferences.Load();
        var early=hosted?Live.BeginHostedOcrWarm(prefs):null;
        using var app=new Live(hosted,pending,early,prefs);
        Application.Run(app);
        return 0;
    }
}

internal sealed partial class Live : ApplicationContext
{
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd,out uint processId);

    readonly Layer layer;
    // The host drives the same Switch and OCR path via stdin. It has no
    // notification area UI and does not need to load the menu renderer.
    NotifyIcon? trayIcon;
    NotifyIcon tray=>trayIcon??=new NotifyIcon{Icon=SystemIcons.Information,Visible=false};
    readonly System.Windows.Forms.Timer tick=new(){Interval=15};
    ToolStripMenuItem? toggleItem,ocrItem;
    ToolStripMenuItem toggle=>toggleItem??=new ToolStripMenuItem("Включить");
    ToolStripMenuItem ocr=>ocrItem??=new ToolStripMenuItem("Распознавать картинки"){Checked=true,CheckOnClick=true};
    bool ReadPictures=>ocrItem?.Checked??true;
    readonly Offline lex=new();
    readonly System.Windows.Forms.Timer trimIdle=new(){Interval=10000};
    readonly WindowsText nativeOcr;
    readonly Dictionary<string,Recognition> tesseractEngines=new(StringComparer.OrdinalIgnoreCase);
    readonly object tessLock=new();

    sealed class Entry{
        public readonly int Id;
        public LabelPatch Original;
        public bool FaceChecked,Reviewed,Refined,ParagraphChecked;
        public PreviousTile? Previous;
        public LabelPatch Source;
        public bool IsUia;                    // UIA labels outrank overlapping OCR fragments
        public Point Delta;                   // current offset from Original
        public Point LastVerifiedStep;
        public Point Velocity;                // pixels per frame, hint for next match
        public int Offset;                    // same as Delta.Y, kept for rendering/tests
        public bool Hidden;                   // lost pixel match: hidden, retrying briefly
        public long LostAt,LastMovedAt;
        public int Misses,MissedScroll;
        public long MotionBridgeFrame,SignProbeAt;
        public int SignProbeCount;
        public PlateColumns? Columns;
        public PlateSearchMiss PlateMiss;
        public ulong HudCode;
        public int HudColor=-1;
        public HudPalette Palette;
        public Entry? HudFragment;
        public Rectangle HudBox;
        public ulong? RebasedStamp;
        public long DetectedAt;
        public bool PendingLogged,ShownLogged,FitLogged,Painted,UnderlineVisible,DetailIncomplete;
        public bool RecheckRoom;
        public int RoomProbeOffset;
        public bool RecoverRoom(Frame frame,long now){
            if(!RecheckRoom||Hidden||IsUia||Original.Layout!=default||Original.Plane!=null)return false;
            bool settled=now-Math.Max(DetectedAt,LastMovedAt)>=100;
            if(!settled&&Math.Abs(Offset-RoomProbeOffset)<Math.Max(12,Original.Box.Height))return false;
            RoomProbeOffset=Offset;
            RecheckRoom=!settled;
            var room=LabelLayout.FindRoom(frame,Original,Delta);
            if(room==default)return false;
            RecheckRoom=false;
            Original=Original with{Layout=room};
            if(ScrollStamp!=0)StampReturn(this,frame);
            Source=Motion.ShiftX(Original,Delta.X);
            return true;
        }
        public ulong PendingId,GlintId,ScrollStamp,ScrollBodyStamp,WordStamp;
        public int WordGuard;
        public int StripWidth;
        LabelPatch? checkedBackground;
        bool uniform;
        public float Detail(long now){
            if(now-Ready>=140||Original.Restoration!=null)return 1;
            if(!ReferenceEquals(checkedBackground,Original)){
                checkedBackground=Original;
                uniform=Original.Mask.Length>0;
                if(uniform){
                    int bg=Original.Mask[0].Background;
                    foreach(var sample in Original.Mask)
                        if(sample.Background!=bg){uniform=false;break;}
                }
            }
            // A flat button has the final pixels on its very first frame.
            return uniform?1:Math.Clamp((now-Ready)/140f,0,1);
        }
        public string? Translation,Preview;
        public string? CandidateVia;
        public string? Candidate;             // result waiting for pixel validation
        public int Attempts;
        public int AnswerRevision=-1;
        public long NextTryAt;
        public long Ready;
        // Replacing OCR geometry with a trusted native mask keeps the line id so
        // diagnostics, occlusion and translation caches refer to the same entity.
        public Entry(LabelPatch patch,bool isOcr,int id=0){
            Id=id!=0?id:Interlocked.Increment(ref nextEntryId);
            Original=patch;Source=patch;IsUia=!isOcr;
        }
    }
    static int nextEntryId;
    readonly List<Entry> active=new();   // visible, pixel-confirmed lines only
    readonly List<Entry> lost=new();     // hidden briefly while retrying a lost match

    // Bounded cadences: quick UIA coalescing, fast OCR while the scene changes,
    // and rare idle rescans. OCR is coalesced so an outdated snapshot is dropped.
    const long UiaMinGapMs=150,OcrMinGapMs=45;
    const long UiaIdleRescanMs=800,OcrIdleRescanMs=2500;
    const long UiaIdleMaxMs=4000,OcrIdleMaxMs=10000;
    const long TranslationFailureMs=1500,TranslationRetryMs=3000,TranslationRetryMaxMs=30000;
    const long TrackGraceMs=140,PendingHighlightMs=6000;
    const int TranslationBatchSize=2;

    // Everything touching HWNDs / visibility stays on the UI thread (UpdateFrame only).
    long blinkAt,paintAt;
    bool closing,visibleDirty,disposed,wakeQueued;
    readonly Stopwatch clock=Stopwatch.StartNew();
    Bitmap? capture,canvas;
    Graphics? captureGraphics;
    uint presentations;
    bool idlePromotion;
    DesktopReader? latest;
    Rectangle lastDesktopArea;
    bool noDesktop;
    readonly string? desktopMode=Environment.GetEnvironmentVariable("LOCALLENS_DXGI");
    bool gameSurface,sideways;
    long lastPlateRetry;
    bool plateRetryPending;
    int slowLargeReads;
    static bool LargeRaster(int samples,long pixels,bool recentWheel)=>
        samples>=4&&pixels is >=1000000 and <=2400000&&!recentWheel;
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window,ref Point point);
    bool SystemCaption(Rectangle box){
        if(target==0||box.Y>80||box.X>120||(!gameSurface&&seenPlates.Count==0))return false;
        // Never start an entire translation engine for the system's game
        // caption (typically a name/version). Client-area labels are unaffected.
        Point origin=default;
        return ClientToScreen(target,ref origin)&&box.Bottom+area.Y<=origin.Y;
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetClassNameW(IntPtr window,System.Text.StringBuilder buffer,int length);
    static bool UsesGameSurface(IntPtr h){
        var name=new System.Text.StringBuilder(96);
        return GetClassNameW(h,name,name.Capacity)>0&&
            name.ToString() is "ClassiCube_Window" or "SDL_app" or "SDL2_app" or "SDL3_app" or "UnityWndClass" or "GLFW30" or "UnrealWindow";
    }
    static bool WantDesktop(string? mode,bool surface,bool horizontal,bool plates,bool wheel)=>
        mode!="0"&&(mode=="1"||surface||plates||horizontal&&!wheel);
    Frame? current;                 // latest captured pixels, reused for UI-thread validation
    IntPtr target;
    Rectangle area;
    long signature,retryAt;
    bool uiaDirty=true,ocrDirty=true;
    // 0 unknown, 1 English source, 2 already-Russian/Cyrillic source (OCR muted).
    int sourceLanguage;
    long languageProbeAt,parkedSignature;
    int parkedDelay;
    internal static int NextProbeDelay(bool unchanged,int last)=>unchanged?Math.Clamp(last*2,1200,9600):1200;
    long uiaNextAt,ocrNextAt,uiaForceAt,ocrForceAt;
    long uiaIdleStep=UiaIdleRescanMs,ocrIdleStep=OcrIdleRescanMs;
    int generation;
    string? failure;

    // Translation: one in-flight job at a time; the queue is replanned from visible text only.
    bool translating;
    string[]? inFlightTexts;
    int inFlightVersion;
    readonly Queue<(string[] Texts,int Version)> transQueue=new();
    readonly HashSet<string> scheduled=new(StringComparer.OrdinalIgnoreCase);

    // Scanning: UIA and OCR are fully independent, one job of each kind at a time.
    internal sealed class ScanRequest{
        public IntPtr H;
        public Rectangle Area;
        public int Version;
        public Frame? Snapshot;
        public string Source="auto",Target="ru";
        public long Signature;
        public long CameraEpoch;
        public List<(string Text,Rectangle Box)>? Raw;
        public bool PlateHint,PlateRead,HudRead,StationaryProbe;
    }
    internal sealed class ScanState{
        public int Unchanged,Empty;
        public bool Urgent; // a new scene arrived while this result was in flight
        // Only the UI thread changes this reference. A worker finishing early
        // cannot release the pixels out from under another reader.
        public Frame? Reading;
        public bool Running=>Reading!=null;
    }
    internal sealed class ScanBuffers{
        Frame? first,second;
        long spareAt;
        public void Clear(){ first=second=null; }
        // At most two readers. If they start in one tick they share one copy.
        // A slot stays read-only until the last reader's UI callback runs.
        public Frame Copy(Frame live,ScanState uia,ScanState ocr){
            // Drop the spare slot only when neither worker can still own it.
            if(second!=null&&!uia.Running&&!ocr.Running&&Environment.TickCount64-spareAt>=2500&&
               MemoryPressure.Low)second=null;
            bool busy=first!=null&&(first==uia.Reading||first==ocr.Reading);
            if(busy)spareAt=Environment.TickCount64;
            ref Frame? slot=ref (busy?ref second:ref first);
            if(slot!=null&&(slot==uia.Reading||slot==ocr.Reading))
                throw new InvalidOperationException("Both scan buffers are still in use");
            if(slot==null||slot.W!=live.W||slot.H!=live.H)slot=new Frame(live);
            else Array.Copy(live.Pixels,slot.Pixels,slot.Pixels.Length);
            return slot;
        }
    }
    readonly ScanBuffers scanBuffers=new();
    // One independent pixel copy per frame tick, created only when a scanner is
    // actually queued. OCR and UIA may read it concurrently; nobody mutates it.
    internal static Frame SnapshotForTick(ref Frame? shared,Frame live)=>shared??=new Frame(live);
    internal static ScanRequest CreateScanRequest(IntPtr h,Rectangle area,int version,Frame live,
        ref Frame? shared,string source,string target,long signature)=>new(){
            H=h,Area=area,Version=version,Snapshot=SnapshotForTick(ref shared,live),
            Source=source,Target=target,Signature=signature};
    readonly record struct ScanResult(ScanRequest Request,List<LabelPatch> Patches,string? Error,
        bool Muted=false,string? ResolvedSource=null,string? Issue=null);
    readonly ScanState uiaState=new(),ocrState=new();
    ScanRequest NextScan(Frame live,ref Frame? shared){
        shared??=scanBuffers.Copy(live,uiaState,ocrState);
        var req=CreateScanRequest(target,area,generation,live,ref shared,sourceSetting,targetSetting,signature);
        req.CameraEpoch=cameraEpoch;
        return req;
    }

    static bool QueueOcrWarm(WindowsText ocr,string source,bool englishSheet,Func<bool>? canRun=null)
    {
        long w0=Diag.Ticks();
        return ThreadPool.QueueUserWorkItem(_=>{
            try{if(canRun?.Invoke()!=false)ocr.Warm(source,englishSheet);}catch{}
            Diag.Event("warm",("what","ocr"),("ms",(Diag.Ticks()-w0)*1000.0/Stopwatch.Frequency));
        });
    }

    // Only the existing synthetic probe runs while the dictionaries load.
    // No screen pixels are read until activation. DemandScan can cancel it.
    internal static WindowsText? BeginHostedOcrWarm(LanguagePreferences prefs)
    {
        if(!allowReview||prefs.Target!="ru"||prefs.Source is not ("en" or "auto")||
           !UsesGameSurface(Layer.GetForegroundWindow()))return null;
        var reader=new WindowsText();
        return QueueOcrWarm(reader,prefs.Source,true)?reader:null;
    }

    public Live(bool hosted=false,SurfaceThread? pendingSurface=null,WindowsText? earlyOcr=null,
        LanguagePreferences? prefs=null)
    {
        if(Diag.FramesEnabled)Diag.Event("construct");
        nativeOcr=earlyOcr??new WindowsText();
        InitializeLanguages(prefs);
        if(earlyOcr==null){
            bool englishSheet=hosted&&allowReview&&targetSetting=="ru"&&
                sourceSetting is "en" or "auto"&&UsesGameSurface(Layer.GetForegroundWindow());
            QueueOcrWarm(nativeOcr,sourceSetting,englishSheet,()=>!disposed);
        }
        layer=new Layer(!hosted,true,pendingSurface);
        if(Diag.FramesEnabled)Diag.Event("layer_ready");
        if(!hosted){InitializePointer();InitializeQuick();InitializeIndicator();}
        if(!hosted){SetupInteraction();tray.Visible=true;}
        tick.Tick+=(_,_)=>{try{UpdateFrame();}catch(Exception e){Reset();Status("Сбой "+e.Message);}};
        trimIdle.Tick+=(_,_)=>{if(!disposed)lex.TrimIdle();};
        trimIdle.Start();
        // The real model loads its weights on startup. Skip the entire
        // operation under pressure, including creation of an idle thread.
        preloadSkipped=!MemoryPressure.AllowPreload;
        if(!preloadSkipped)ThreadPool.QueueUserWorkItem(_=>{
            long w0=Diag.Ticks();
            try{if(!disposed)lex.StartFor(lex.CurrentSource,lex.CurrentTarget);}catch{}
            Diag.Event("warm",("what","model"),("ms",(Diag.Ticks()-w0)*1000.0/Stopwatch.Frequency));
        });
        if(hosted)StartHosted();else Status("Выключен");

    }

    void Status(string text,bool deferTray=false){
        string s="LocalLens · "+text;
        if(s.Length>62)s=s[..62];
        if(!deferTray&&trayIcon!=null&&trayIcon.Text!=s)trayIcon.Text=s;
        if(lastStatus!=text){lastStatus=text;RefreshPanel();}
    }

    // Marshal a background result back to the single UI thread; silently drop after disposal.
    bool Post(Action action){
        if(disposed)return false;
        try{
            if(layer.IsDisposed||!layer.IsHandleCreated)return false;
            layer.BeginInvoke(action);
            return true;
        }
        catch(ObjectDisposedException){return false;}
        catch(InvalidOperationException){return false;}
    }

    // Ask for one immediate frame tick without ever stacking duplicate UI callbacks.
    void RequestTick(){
        if(disposed||wakeQueued)return;
        wakeQueued=true;
        if(!Post(()=>{
            wakeQueued=false;
            if(disposed||!tick.Enabled)return;
            try{UpdateFrame();}catch(Exception e){Reset();Status("Сбой "+e.Message);}
        }))wakeQueued=false;
    }

    void NoteFrameChange(bool immediate=true){
        uiaDirty=true;ocrDirty=true;
        uiaIdleStep=UiaIdleRescanMs;ocrIdleStep=OcrIdleRescanMs;
        if(!immediate||!gameSurface)return;
        long now=clock.ElapsedMilliseconds;
        uiaNextAt=Math.Min(uiaNextAt,now);
        ocrNextAt=Math.Min(ocrNextAt,now);
        resumeOcr=0;resumeUia=0;
        if(ocrState.Running)ocrState.Urgent=true;
        if(uiaState.Running)uiaState.Urgent=true;
    }

    void Switch(){
        if(!layer.CaptureExcluded){
            Status("Windows не удалось исключить слой из захвата");
            return;
        }
        closing=tick.Enabled&&!closing;
        blinkAt=clock.ElapsedMilliseconds;
        if(closing){ForgetMenus();CancelReview(blinkAt,true);if(toggleItem!=null)toggleItem.Text="Включить";RefreshIndicator();Diag.Event("toggle",("on",false));return;}
        tick.Enabled=true;
        if(toggleItem!=null)toggleItem.Text=tick.Enabled?"Выключить":"Включить";
        if(trayIcon!=null)trayIcon.Icon=activeIcon;
        Reset();Status(tick.Enabled?"Поиск текста…":"Выключен");
        RefreshIndicator();
        Diag.Event("toggle",("on",true));
        RequestTick();                 // first capture/scan starts now, not after a timer wait
        if(useGpu)layer.Scene.Prepare();
    }

    void Reset(){
        CancelReview(clock.ElapsedMilliseconds,true);
        follower?.Dispose();
        layer.FollowWindow(0);
        scanBuffers.Clear();
        windowMotionUntil=lastContentFrame=previousWindowChange=0;dragUpdates=0;captureInMotion=false;
        ResetMotionTiming();
        ocrState.Unchanged=uiaState.Unchanged=uiaState.Empty=0;
        ocrState.Urgent=uiaState.Urgent=false;
        idlePromotion=false;lastPlateRetry=0;plateRetryPending=false;
        emptyGameTreeUntil=sceneChangedAt=lastSceneRead=quickPlateAt=plateScanAfter=busySceneUntil=resumeOcr=resumeUia=0;
        cameraUntil=slowCaptureUntil=nextPlateSearch=cameraEpoch=0;pendingPlateCheck=false;seenPlates.Clear();
        firstHudChecked=firstPlateWait=false;firstPlateMinSeq=firstPlateWaitSince=0;
        Pace(clock.ElapsedMilliseconds,true,false);
        tiles.Clear();
        generation++;                 // invalidates every in-flight scan / translation
        active.Clear();lost.Clear();returningCommands.Clear();
        pendingSign=null;
        ResetScrollAndSelection();
        ScrollRowsReset();
        layer.Dismiss();
        visibleDirty=true;
        NoteFrameChange(false);
        uiaNextAt=ocrNextAt=0;
        uiaForceAt=ocrForceAt=0;
        signature=0;
        sourceLanguage=(sourceSetting!="auto"&&string.Equals(sourceSetting,targetSetting,StringComparison.OrdinalIgnoreCase))?2:0;
        languageProbeAt=0;parkedDelay=0;languageIssue=null;
        captureGraphics?.Dispose();captureGraphics=null;
        latest?.Dispose();latest=null;lastDesktopArea=default;noDesktop=sideways=gameSurface=false;slowLargeReads=0;target=0;
        capture?.Dispose();capture=null;current=null;area=default;
        layer.ReleaseSurface();canvas=null;
        failure=null;retryAt=0;
        transQueue.Clear();scheduled.Clear();
    }

    WindowFollow? follower;
    long windowMotionUntil,lastContentFrame,previousWindowChange;
    int dragUpdates;
    bool captureInMotion;
    internal static bool HoldWindowPixels(long now,long until,long lastFrame,bool scroll,bool stable,int updates=0)=>
        // During sustained drags a synchronous DWM readback can block the WinEvent
        // hook for several frames. Keep moving the existing layer on those events.
        // Scroll, a resize, or an interruption in events always breaks the hold.
        stable&&!scroll&&now<until&&now-lastFrame<(updates>=3?2400:updates>=2?600:125);
    void FollowOrigin(IntPtr h){
        if(disposed||target!=h||area.IsEmpty||!tick.Enabled||Layer.GetForegroundWindow()!=h)return;
        var live=Layer.Area(h);
        if(!live.IsEmpty&&live.Size==area.Size){
            if(live.Location!=area.Location)NoteWindowMovement(clock.ElapsedMilliseconds);
            layer.MoveOnly(live.Location);
        }
        else{if(live.IsEmpty)layer.Dismiss();visibleDirty=true;RequestTick();}
    }

    // Scan callbacks can arrive between foreground changes and the next tick.
    // Recheck the real HWND before presenting even if its generation still matches.
    bool CurrentOrigin(out Point origin){
        origin=default;
        if(!tick.Enabled||target==0||area.IsEmpty||Layer.GetForegroundWindow()!=target)return false;
        var bounds=Layer.Area(target);
        if(bounds.IsEmpty||bounds.Size!=area.Size)return false;
        origin=bounds.Location;
        return true;
    }

    void SuspendFrame(){
        if(current!=null||active.Count!=0)Reset();
        else layer.Dismiss();
    }

    void DesktopReady(DesktopReader reader){
        Post(()=>{
            if(disposed||reader!=latest||!reader.Completed||!tick.Enabled)return;
            try{UpdateFrame();}catch(Exception e){Reset();Status("Сбой "+e.Message);}
        });
    }

    // A verified camera frame can become stale while the process is
    // paged out. Re-use the existing first-paint validation path once,
    // with its timeout and single read slot. Never defer the first text,
    // or feed an ordinary scroll, resize or repeated stall back into it.
    static bool RetryAgedPose(int path,bool interrupted,bool primed,bool changed,long ageTicks)=>
        path==DesktopReader.Fresh&&!interrupted&&!primed&&changed&&
        ageTicks>Stopwatch.Frequency*DesktopReader.StampFreshMs/1000;

    void UpdateFrame(){
        long now=clock.ElapsedMilliseconds;
        long __ft0=Diag.Ticks();
        double blink=(now-blinkAt)/370d;
        if(closing&&blink>=1){tick.Stop();closing=false;Reset();Status("Выключен");if(trayIcon!=null)trayIcon.Icon=idleIcon;RefreshIndicator();return;}
        // Keep the blink smooth at ~20 fps without starving message pumping/scanning.
        if(now-blinkAt<420&&now-paintAt>=50)visibleDirty=true;

        var h=Layer.GetForegroundWindow();
        // Never scan ourselves: the tray menu or the overlay must not become the target.
        if(h==IntPtr.Zero||h==layer.Surface){SuspendFrame();return;}
        GetWindowThreadProcessId(h,out uint pid);
        if(pid==0||pid==(uint)Environment.ProcessId){SuspendFrame();return;}

        var a=Layer.Area(h);
        if(h!=target){
            Reset();target=h;gameSurface=UsesGameSurface(h);
            firstGameTreeAt=gameSurface?now+650:0;
        }
        (follower??=new WindowFollow(FollowOrigin)).Bind(h);
        layer.FollowWindow(h);
        if(a.IsEmpty){SuspendFrame();return;}
        bool windowMoved=!area.IsEmpty&&a.Size==area.Size&&a.Location!=area.Location;
        var previousArea=area;
        bool resized=!area.IsEmpty&&a.Size!=area.Size;
        if(!Layer.IsWindowVisible(layer.Surface)){
            // In the target language the overlay is hidden intentionally.
            if(sourceLanguage!=2||active.Count>0){visibleDirty=true;NoteFrameChange(false);}
        }
        else if(windowMoved)layer.MoveOnly(a.Location);
        area=a;
        // While DWM is moving the whole window, screen readback may still
        // show its previous position. Do not apply that displacement twice.
        // Keep pumping WinEvents and move the existing surface instead.
        if(windowMoved)NoteWindowMovement(now);
        bool stableLayer=!resized&&active.Count!=0&&!closing&&now-blinkAt>=420&&!selectionDragging&&
            Layer.IsWindowVisible(layer.Surface)&&active.Exists(e=>e.Painted);
        bool localMotion=wheelDeltaAccum!=0||now<scrollActiveUntil||now<scrollRowsPriorityUntil;
        if(HoldWindowPixels(now,windowMotionUntil,lastContentFrame,localMotion,stableLayer,dragUpdates)){
            latest?.Discard();lastDesktopArea=default;
            // The retained image moves with its HWND. Avoid expensive surface
            // rebuilds here, except on a genuinely changed translation.
            if(visibleDirty)Render(now);
            return;
        }

        long __cap0=Diag.Ticks();
        if(capture==null||capture.Size!=a.Size||current==null){
            captureGraphics?.Dispose();captureGraphics=null;
            capture?.Dispose();capture=null;
            current=new Frame(a.Size,out capture);
        }
        long __capPre=Diag.Ticks();
        int path=0;long stamp=0;
        // Ordinary scrolling needs the synchronous GDI image. Duplication
        // can still report the last composited image for a newly painted row.
        // Large bitmap views can spend three refresh intervals in GDI.
        // Require repeated slow reads and a dense set of OCR lines. A real
        // wheel event immediately returns a document to synchronous capture.
        if(resized)slowLargeReads=0;
        bool large=LargeRaster(slowLargeReads,(long)a.Width*a.Height,now-wheelLastAt<480);
        bool useDesktop=WantDesktop(desktopMode,gameSurface||large,sideways,seenPlates.Count>0,localMotion);
        // A first plate may finish before desktop duplication warms up.
        // On this one validation tick use the existing GDI path in that case.
        if(firstPlateWait&&latest?.WarmFor(a)!=true)useDesktop=false;
        if(useDesktop&&(latest!=null||active.Count>0||gameSurface||!MemoryPressure.Low)&&!noDesktop&&!resized&&!windowMoved&&layer.CaptureExcluded&&(long)a.Width*a.Height<=4200000){
            int result;
            try{
                latest??=DesktopReader.TryStart(DesktopReady);
                result=latest==null?DesktopReader.Fallback:
                    latest.Poll(a,current,ref __capPre,out stamp,now<busySceneUntil,
                        lastDesktopArea==a&&!closing&&!selectionDragging&&
                        (!localMotion||gameSurface&&wheelDeltaAccum==0&&now-wheelLastAt>=480)&&
                        (gameSurface||seenPlates.Count>0||large)&&(stableLayer||now-blinkAt>=420),
                        movingInk:!latest.WarmFor(a)&&gameSurface&&stableLayer&&now<busySceneUntil&&
                            (long)a.Width*a.Height<=1200000&&now-wheelLastAt>=480&&
                            (seenPlates.Count>0||active.Exists(e=>e.Painted&&!e.Hidden&&e.HudCode!=0)));
            }
            catch(Exception){result=DesktopReader.Failed;}
            if(result==DesktopReader.Waiting)return;
            if(result<0){noDesktop=true;latest?.Dispose();latest=null;Diag.Event("capture_fallback");}
            else if(result==DesktopReader.Fresh)path=1;
            else if(result==DesktopReader.Unchanged&&lastDesktopArea==a)path=2;
            // A capture already in flight at Accept may itself predate the
            // OCR result. Ask once for the next desktop, without starting
            // another timer, retaining the scan or blocking the UI.
            if(firstPlateWait&&path!=0&&latest!=null&&
               !FirstPlateFrameFresh(path,latest.RequestSequence,firstPlateMinSeq)&&
               !FirstPlateTimedOut(clock.ElapsedMilliseconds,firstPlateWaitSince)&&
               latest.TryRefresh(a,true))return;
            if(path!=0&&__capPre<__cap0)__ft0=__cap0=__capPre;
        }
        lastDesktopArea=default;
        if(path==0){
            latest?.Discard();
            (captureGraphics??=Graphics.FromImage(capture)).CopyFromScreen(a.Location,Point.Empty,a.Size,CopyPixelOperation.SourceCopy);
        }
        long __capRaw=Diag.Ticks();
        long readMs=(__capRaw-__capPre)*1000/Stopwatch.Frequency;
        // A slow read can outlive the entire 450ms scene activity window.
        // Date all subsequent decisions from the time we obtained the pixels.
        if(readMs>=15)now=clock.ElapsedMilliseconds;
        if(readMs>=34)slowCaptureUntil=now+1100;
        if(!useDesktop&&!noDesktop&&slowLargeReads<4&&(long)a.Width*a.Height>=1000000&&
           active.Count>=12&&now-wheelLastAt>=480){
            if(readMs>=40&&active.Count(e=>!e.IsUia&&!e.Hidden)>=10)slowLargeReads++;
            else if(readMs<24)slowLargeReads=0;
        }
        if(!resized&&(stableLayer||windowMoved||now<windowMotionUntil)&&
           !MotionCaptureCurrent(current,previousArea,now,stableLayer,localMotion,windowMoved))return;
        lastDesktopArea=a;
        captureInMotion=false;
        lastContentFrame=now;
        var f=current;
        if(resized)ResizeTracks(f,previousArea,a,now);
        long key=f.Signature();
        bool frameChanged=signature!=key;
        if(frameChanged){
            // A change on a still game menu immediately bypasses the
            // game-animation backoff. Continuous animation
            // with stable painted text keeps the paced schedule.
            bool isolated=gameSurface&&ScanChangeIsolated(gameSurface,now,sceneChangedAt,busySceneUntil);
            signature=key;sceneChangedAt=now;NoteFrameChange(isolated);
            if(sourceLanguage==2&&languageIssue==null&&parkedSignature!=key){
                // A new scene should not wait for the quiet-screen backoff.
                // Keep the existing minimum gap so video cannot flood OCR.
                languageProbeAt=Math.Min(languageProbeAt,now);
                parkedDelay=0;
            }
        }

        // The global shift is only a prediction. Pinned labels and nested
        // panels still need an individual match against their current pixels.
        int probeShift=scrollProbe.Measure(f,out double scrollConfidence);
        bool shiftDetected=scrollConfidence>0&&probeShift!=0;
        long wheelNow=wheelDeltaAccum;wheelDeltaAccum=0;
        if(wheelNow!=0)scrollActiveUntil=Math.Max(scrollActiveUntil,now+150);
        if(shiftDetected)scrollActiveUntil=Math.Max(scrollActiveUntil,now+120);
        bool scrolling=now<scrollActiveUntil;
        indicatorScrolling=scrolling;
        if(shiftDetected&&wheelNow!=0&&Math.Abs(wheelNow)>=6&&(wheelNow>0)==(probeShift<0)){
            double notches=wheelNow/120.0;
            double observed=Math.Abs(probeShift/notches);
            if(observed>=4&&observed<=600)
                scrollSensitivity=Math.Clamp(scrollSensitivity*0.6+observed*0.4,8,400);
        }
        ExpireSelection(now);
        // A wheel event is not evidence that the whole viewport moved.
        // Nested panels, horizontal scrolling and direction reversals can
        // change only a few rows. Verify them even without a global shift.
        long __cap1=Diag.Ticks();
        long __capMid=(__capPre+__capRaw)/2;

        // Re-anchor every label against the live frame. Only entries whose pixels
        // still match stay active. A lost line leaves the painted set in the same
        // frame (never a stale patch) and is retried hidden for a few frames.
        BeginMotionFrame(now,resized||windowMoved);
        bool primedPlate=firstPlateWait;
        if(primedPlate){
            firstPlateWait=false;
            ValidateFirstPlateFrame(f,now);
            visibleDirty=true;
        }
        int newlyHidden=0;
        long __tr0=Diag.Ticks();
        if(shiftDetected){
            ApplyScrollShift(f,probeShift,now);
        }else{
            for(int i=active.Count-1;i>=0;i--){
                var entry=active[i];
                if((CheapFragment(entry,now)?Motion.Follow(entry.Original,f,entry.Delta,0,0):
                    TrackLive(entry,f)) is not Point shift){
                    if(gameSurface&&entry.HudFragment!=null&&RestoreFragment(entry,f) is {} word){
                        active[i]=word;
                        AdvanceEntryState(word,now);
                        visibleDirty=true;
                        if(Diag.FramesEnabled)Diag.Event("hud_restore",("from",entry.Id),("to",word.Id));
                        continue;
                    }
                    QueueSign(entry,f);
                    active.RemoveAt(i);
                    entry.Hidden=true;entry.LostAt=now;entry.Misses=0;entry.MissedScroll=0;
                    lost.Add(entry);
                    visibleDirty=true;newlyHidden++;
                    Diag.Event("hidden",("id",entry.Id));
                    continue;
                }
                if(shift!=entry.Delta){
                    Point step=new(shift.X-entry.Delta.X,shift.Y-entry.Delta.Y);
                    entry.Velocity=new Point(Math.Clamp(step.X,-600,600),Math.Clamp(step.Y,-600,600));
                    entry.LastVerifiedStep=entry.Velocity;
                    if(!entry.IsUia&&!localMotion&&!windowMoved&&!resized&&Math.Abs(step.X)>=12)sideways=true;
                    if(shift.X!=entry.Delta.X)entry.Source=Motion.ShiftX(entry.Original,shift.X);
                    entry.Delta=shift;entry.Offset=shift.Y;entry.LastMovedAt=now;visibleDirty=true;uiaDirty=true;
                }else if(!entry.Velocity.IsEmpty)entry.Velocity=Point.Empty;
                AdvanceEntryState(entry,now);
            }
            // Hidden lines are retried briefly without ever being painted; a quick
            // re-acquisition (hover/tint glitch, brief occlusion) restores the same
            // translation, while a real scene change drops them within 140 ms.
            for(int i=lost.Count-1;i>=0;i--){
                var entry=lost[i];
                if(entry.LostAt==now)continue; // already searched this frame
                if(now-entry.LostAt>=TrackGraceMs){lost.RemoveAt(i);NoteFrameChange(entry.ShownLogged&&!PaintedTranslation());continue;}
                if(RecoverMotionCandidate(entry,f,frameChanged,now) is Point shift){
                    lost.RemoveAt(i);
                    RecoverLine(entry,shift,now);
                    active.Add(entry);visibleDirty=true;
                    AdvanceEntryState(entry,now);
                    Diag.Event("recover",("id",entry.Id));
                }else{
                    entry.Misses++;
                    if(now-entry.LostAt>=TrackGraceMs||entry.Misses>=8){
                        lost.RemoveAt(i);NoteFrameChange(entry.ShownLogged&&!PaintedTranslation());
                        Diag.Event("lost",("id",entry.Id),("reason","track"));
                    }
                }
            }
            if(newlyHidden>=2){
                // Several lines moved or vanished at once: refresh the scene now.
                uiaDirty=true;ocrDirty=true;
                uiaNextAt=Math.Min(uiaNextAt,now);
                ocrNextAt=Math.Min(ocrNextAt,now+24);
                if(gameSurface)NoteFrameChange(!PaintedTranslation());
            }
        }
        // A brief camera cut can remove all siblings together. On the
        // requested follow-up, check the first changed image even if the
        // usual 16 ms interval hasn't expired yet. Spend this allowance once.
        if(plateRetryPending&&(frameChanged||now-lastPlateRetry>=100)){
            if(frameChanged&&now-lastPlateRetry<100)nextPlateSearch=0;
            plateRetryPending=false;
        }
        ReturnPlates(f,now,frameChanged||newlyHidden>0,motionHasVelocity||shiftDetected);
        RestoreSign(f,now);
        RestoreMotion(f,now,shiftDetected?probeShift:0);
        if(motionHasVelocity||shiftDetected)CheckWordBoundaries(f,now);
        ScrollReturn(f,now,motionHasVelocity||shiftDetected);
        ScrollRowsAfterMotion(f,h,a,now);
        ScrollRowsDeliver(f,now);
        if(now<scrollRowsPriorityUntil)scrolling=indicatorScrolling=true;
        if(motionHasVelocity||shiftDetected||wheelNow!=0||gameSurface&&frameChanged)
            busySceneUntil=clock.ElapsedMilliseconds+450;
        // If a known plate just disappeared at a camera step, service the next
        // actual desktop present before an expensive new scan. No extrapolation.
        bool retryPlate=path==1&&seenPlates.Count>0&&!closing&&!selectionDragging&&
            now-lastPlateRetry>=100&&JustLostPlate(now);
        if(retryPlate){plateRetryPending=true;lastPlateRetry=now;busySceneUntil=Math.Max(busySceneUntil,now+120);RequestTick();}
        // A map pan along Y also looks like a scroll. Distinguish it by
        // actual whole-label motion without wheel activity, never raw input.
        bool platePan=plateStepsFrame==motionFrameNumber&&plateSteps.Count!=0&&
            wheelNow==0&&now-wheelLastAt>=480;
        if((motionHasVelocity&&!scrolling||platePan)&&!windowMoved&&!resized){
            cameraUntil=now+Math.Clamp(motionAfter*2,110L,450L);
            if((gameSurface||platePan)&&PaintedTranslation())cameraEpoch++;
        }
        bool inMotion=scrolling||now<cameraUntil||windowMoved||resized||selectionDragging||now<windowMotionUntil;
        ObserveMotion(now,inMotion);
        if(!inMotion&&!closing&&(frameChanged||newlyHidden>0)&&
            (active.Count==0||newlyHidden>=2))RecallMenu(f,now);
        if(visibleDirty){
            // After scrolling, an old label and a freshly scanned patch can converge on
            // the same place; drop the duplicate before it is painted or translated.
            for(int i=0;i<active.Count;i++){
                if(active[i].Hidden)continue;
                for(int j=active.Count-1;j>i;j--){
                    if(active[j].Hidden)continue;
                    var keep=active[i].Source.Box;keep.Offset(0,active[i].Offset);
                    var other=active[j].Source.Box;other.Offset(0,active[j].Offset);
                    if(!keep.IntersectsWith(other))continue;
                    if(Outranks(active[j],other,active[i],keep)){
                        active.RemoveAt(i);visibleDirty=true;i=-1;break;
                    }
                    active.RemoveAt(j);visibleDirty=true;
                }
            }
        }
        // A flat translated caption may be painted only once, on the CPU.
        // Transfer its retained bitmap during a quiet tick instead of making
        // the first camera change pay for GPU attachment and texture upload.
        bool promoting=!idlePromotion&&!visibleDirty&&useGpu&&!closing&&!inMotion&&
            now-blinkAt>=420&&now-paintAt>=45&&selectionResult.Rects.Count==0&&
            layer.Scene.CanPromote&&active.Exists(e=>e.ShownLogged&&e.Painted&&!e.Hidden);
        if(promoting){idlePromotion=true;visibleDirty=true;}
        long __tr1=Diag.Ticks();
        if(gameSurface&&stableLayer&&visibleDirty&&latest!=null&&
           RetryAgedPose(path,windowMoved||resized||localMotion||selectionDragging||closing,
               primedPlate,retryPlate||motionHasVelocity||platePan,__tr1-__capRaw)){
            long minSeq=latest.RequestSequence;
            if(latest.TryRefresh(a,true)){
                firstPlateMinSeq=minSeq;
                firstPlateWaitSince=clock.ElapsedMilliseconds;
                firstPlateWait=true;
                if(Diag.FramesEnabled)Diag.Event("pose_refresh",
                    ("age",(__tr1-__capRaw)*1000.0/Stopwatch.Frequency),("hidden",newlyHidden));
                RequestTick();
                return;
            }
        }
        bool drawing=visibleDirty||closing||now-blinkAt<420;
        // Submit verified motion before copying a scan buffer, waking UIA
        // or consulting the translator. Never render twice in this tick.
        bool earlyDraw=visibleDirty&&(inMotion||primedPlate)&&!closing;
        bool following=earlyDraw&&path==DesktopReader.Fresh&&!selectionDragging&&!windowMoved&&!resized&&
            !retryPlate&&(platePan&&FollowCamera(a,__tr1)||
                FollowGameInk(a,__tr1,primedPlate,newlyHidden));
        uint beforeDraw=presentations;
        long __r0=Diag.Ticks(),__r1=__r0;
        if(earlyDraw){
            Render(now);
            __r1=Diag.Ticks();
        }

        long __work0=Diag.Ticks();
        // Failed translations are retried after a pause; the failure is cleared on target change.
        if(failure!=null && now>=retryAt){
            failure=null;retryAt=0;transQueue.Clear();scheduled.Clear();
        }
        bool needTranslation=failure==null&&!translating&&
            (transQueue.Count>0||active.Exists(e=>e.Translation==null&&e.Candidate==null&&now>=e.NextTryAt));
        if(needTranslation&&!retryPlate&&TranslationPairReady()){
            PlanTranslations(generation,now);
            if(transQueue.TryDequeue(out var job)&&job.Version==generation){
                foreach(string text in job.Texts)scheduled.Add(text);
                StartTranslate(job.Texts,job.Version);
            }
        }

        // UIA and OCR coalesce independently. A changed frame marks both dirty;
        // quiet frames still get a bounded periodic rescan so small pixel changes
        // missed by the sparse signature are picked up without constant idle OCR.
        // During motion prefer exposed rows and occasionally scan the full
        // area for unrelated changes. Refresh both on settle.
        Frame? tickSnapshot=null;
        bool crowded=active.Count>0&&(gameSurface||seenPlates.Count>0||active.Count>=6&&now<busySceneUntil)&&
            MemoryPressure.Low;
        bool mapMoving=seenPlates.Count!=0&&wheelNow==0&&now-wheelLastAt>=480&&
            (now<cameraUntil&&PaintedTranslation()||BetweenPlates(now));
        bool settlePlate=seenPlates.Count!=0&&now<plateScanAfter&&wheelNow==0&&!scrolling;
        bool busyGame=(gameSurface||seenPlates.Count>0)&&(!scrolling||gameSurface)&&now-wheelLastAt>=480&&
            (active.Count>0||uiaState.Empty>=2||ocrState.Unchanged>=2);
        bool scanOcr=!settlePlate&&!mapMoving&&!retryPlate&&((!crowded&&!busyGame)||now>=resumeOcr);
        bool scanUia=!settlePlate&&(!mapMoving||uiaState.Empty<2)&&!retryPlate&&((!crowded&&(!busyGame||uiaState.Empty==0))||now>=resumeUia);
        bool stableGame=gameSurface&&now-wheelLastAt>=480&&now<busySceneUntil&&PaintedTranslation();
        // Games with a moving background and no accessible text do not need a
        // second snapshot and tree walk while OCR is still reading the first.
        // Transient OCR losses in a game must not repeatedly wake an
        // empty UI tree. A genuine wheel event still bypasses this pause.
        if(scanUia&&gameSurface&&now<emptyGameTreeUntil&&
           SkipEmptyGameTree(gameSurface,now,emptyGameTreeUntil,now-wheelLastAt,uiaState.Empty,
               active.Exists(e=>e.IsUia&&!e.Hidden)))scanUia=false;
        if(scanUia&&gameSurface&&ReadPictures&&
           FirstTreeWait(now,firstGameTreeAt,lastSceneRead,ocrState.Running,now-wheelLastAt,sourceLanguage==2))
            scanUia=false;
        if(crowded&&gameSurface&&uiaState.Empty>0&&ocrState.Running)scanUia=false;
        if((mapMoving||OcrHeldByCamera(now,scrolling))&&!retryPlate&&ReadPictures&&
           !ocrState.Running&&now>=ocrNextAt&&now>=resumeOcr&&sourceLanguage!=2&&
           HudReadDue(now,lastSceneRead,crowded)){
            var stationary=NextScan(f,ref tickSnapshot);
            stationary.StationaryProbe=true;
            QueueScan(ocrState,stationary,true);
        }
        if(scrolling){
            // UIA rectangles come from the live tree while OCR works on its
            // snapshot, so during scroll we defer UIA until settle and keep only
            // a throttled OCR scan for lines entering the viewport.
            // Give the exposed strip a head start, but still scan the whole
            // window periodically and as soon as the motion settles.
            if(scanOcr&&ReadPictures&&sourceLanguage!=2&&(ocrDirty||now>=ocrForceAt)&&now>=ocrNextAt&&!ocrState.Running&&
               (now>=scrollRowsPriorityUntil||now>=scrollRowsFallbackAt)){
                scrollRowsFallbackAt=now+650;
                ocrDirty=false;ocrNextAt=now+160;ocrForceAt=now+ocrIdleStep;
                QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
            }
            if(!ReadPictures)ocrDirty=false;
            uiaForceAt=now+uiaIdleStep;
        }else{
            bool holdCameraOcr=OcrHeldByCamera(now,scrolling);
            if(scanUia&&(uiaDirty||now>=uiaForceAt)&&now>=uiaNextAt&&!uiaState.Running&&
               !(uiaState.Empty>=2&&ocrState.Running&&MemoryPressure.Low)){
                if(!uiaDirty)uiaIdleStep=Math.Min(UiaIdleMaxMs,uiaIdleStep*2);
                uiaDirty=false;uiaNextAt=now+(uiaState.Unchanged>=3&&active.Count>0?450:UiaMinGapMs);uiaForceAt=now+uiaIdleStep;
                QueueScan(uiaState,NextScan(f,ref tickSnapshot),false);
            }
            if(ReadPictures){
                if(sourceLanguage==2){
                    // Muted park: the surface is already the target language, has a
                    // missing pack, or no translatable text was recognized. Keep OCR
                    // quiet and probe occasionally for a changed scene.
                    if(scanOcr&&now>=languageProbeAt&&!ocrState.Running&&now>=ocrNextAt){
                        ocrDirty=false;ocrNextAt=now+350;
                        QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
                    }
                }else if(!holdCameraOcr&&scanOcr&&(ocrDirty||now>=ocrForceAt)&&now>=ocrNextAt&&!ocrState.Running){
                    if(!ocrDirty)ocrIdleStep=Math.Min(OcrIdleMaxMs,ocrIdleStep*2);
                    ocrDirty=false;ocrNextAt=now+OcrQueueGap(ocrState.Unchanged,stableGame,active.Count);ocrForceAt=now+ocrIdleStep;
                    QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
                }else if(holdCameraOcr)ocrDirty=true;
            }else{ocrDirty=false;}
        }

        long __work1=Diag.Ticks();
        // Keep the first read responsive on a still window.
        if(!earlyDraw){
            __r0=Diag.Ticks();
            Render(now);
            __r1=Diag.Ticks();
        }
        long __tail=Diag.Ticks();
        Pace(now,frameChanged||windowMoved||resized||scrolling||selectionDragging,
            drawing);
        if(!inMotion&&!closing)RefineTypeface(now);
        CheckQuality(f,now,inMotion);

        if(Diag.FramesEnabled){
            double fq=Stopwatch.Frequency;
            int vis=0;foreach(var e in active)if(!e.Hidden)vis++;
            Diag.Event("frame",("cap",(__cap1-__cap0)*1000.0/fq),("grab",path),("stamp",stamp),("raw",(__capRaw-__capPre)*1000.0/fq),("frm",(__cap1-__capRaw)*1000.0/fq),
                ("dispatch",(__work1-__work0)*1000.0/fq),("tail",(Diag.Ticks()-__tail)*1000.0/fq),
                ("early",earlyDraw),("track",(__tr1-__tr0)*1000.0/fq),
                ("render",(__r1-__r0)*1000.0/fq),("total",(Diag.Ticks()-__ft0)*1000.0/fq),
                ("active",vis),("h",a.Height),("w",a.Width),("ax",a.X),("ay",a.Y),("cts",__capMid),
                ("sh",shiftDetected?probeShift:0),("sc",scrolling?1:0),("wm",windowMoved?1:0));
            Diag.Event("vis",("cts",__capMid),("items",string.Join(";",active.Select(OnScreen).Select(e=>
                e.Id+":"+e.Source.Box.X+":"+(e.Source.Box.Y+e.Offset)+":"+e.Source.Box.Width+":"+e.Source.Box.Height+":"+(e.Translation!=null&&e.Painted?1:0)))),("n",active.Count));
            if(following)Diag.Event("camera_follow",("cts",__capMid));
            if(promoting)Diag.Event("idle_gpu",("ok",layer.Scene.Active),("ms",(__r1-__r0)*1000.0/fq));
            TracePlateFrame(f,__capMid,__r0,__r1,presentations!=beforeDraw);
        }

        // Shell_NotifyIcon can synchronously wait for Explorer. During
        // motion keep the panel/indicator live, coalescing ordinary tooltip
        // changes until settle. Toggle and errors still reach the tray.
        long statusAt=Diag.Ticks();
        RefreshIndicator();
        Status(failure??languageIssue??(active.Count>0?"Найдено · "+active.Count:
            (translating||uiaState.Running||ocrState.Running||transQueue.Count>0||scrolling)?"Поиск текста…":"Нет совпадений"),
            gameSurface&&now<busySceneUntil&&failure==null&&languageIssue==null);
        long done=Diag.Ticks();
        if(Diag.FramesEnabled&&done-statusAt>Stopwatch.Frequency/40)
            Diag.Event("slow_status",("ms",(done-statusAt)*1000.0/Stopwatch.Frequency));
        if(!following&&CameraDue(path,earlyDraw&&platePan,
            closing||selectionDragging||windowMoved||resized||retryPlate,
            (done-__ft0)*1000/Stopwatch.Frequency,tick.Interval))RequestTick();
    }

    // A cold font lookup for a late HUD caption can stall every moving
    // label. Never delay the first translation or an existing preview.
    // At most one small job, no capture copy and no waits on the UI thread.
    bool fittingCaption;
    bool DeferCaption(Entry line,string text){
        var patch=line.Original;
        if(!gameSurface||line.IsUia||line.ShownLogged||line.Preview!=null||
           line.Painted||patch.Plane!=null||patch.Box.Height>18||text.Length is 0 or >96||
           !tiles.CanStage||tiles.Ready(patch,text))return false;
        var room=patch.Layout.Bounds(patch.Box);
        if(room.Width is <2 or >640||room.Height is <2 or >64)return false;
        if(!fittingCaption&&!active.Exists(e=>e.ShownLogged&&e.Painted)&&
           !seenPlates.Exists(p=>p.Line.ShownLogged))return false;
        if(fittingCaption)return true;
        fittingCaption=true;
        int version=generation;
        ThreadPool.QueueUserWorkItem(_=>{
            long start=Diag.Ticks();
            Bitmap? result=null;
            try{result=LineTiles.Raster(patch,text);}
            catch(Exception ex){Diag.Event("caption_error",("type",ex.GetType().Name));}
            double ms=(Diag.Ticks()-start)*1000.0/Stopwatch.Frequency;
            if(!Post(()=>{
                fittingCaption=false;
                bool keep=!disposed&&generation==version&&!line.Hidden&&active.Contains(line)&&
                    ReferenceEquals(line.Original,patch)&&line.Translation==null&&line.Candidate==text;
                if(keep)tiles.Accept(patch,text,result);
                else result?.Dispose();
                if(Diag.FramesEnabled)Diag.Event("caption_fit",("id",line.Id),("ms",ms),
                    ("fit",result!=null),("kept",keep));
                // No paint here. AdvanceEntryState validates the coordinates
                // against a fresh frame before it can promote the candidate.
                if(!disposed&&tick.Enabled)RequestTick();
            }))result?.Dispose();
        });
        return true;
    }

    void AdvanceEntryState(Entry entry,long now){
        // A newly exposed line can fit in the OCR strip before the button's
        // borders do. Recover the original margins without losing its identity.
        if(entry.RecheckRoom&&current!=null&&entry.RecoverRoom(current,now)){
            visibleDirty=true;
            Diag.Event("recovered_room",("id",entry.Id));
        }
        if(entry.Translation==null){
            // A queued label need not repeat normalization and dictionary
            // lookup on every tracking frame while no new answers exist.
            if(entry.Candidate==null&&entry.AnswerRevision!=lex.AnswerRevision){
                entry.AnswerRevision=lex.AnswerRevision;
                if(lex.Translate(entry.Source.Text) is string tr){
                    entry.Candidate=tr;
                    entry.CandidateVia=lex.InDictionary(entry.Source.Text)?"dict":"cache";
                }
            }
            if(entry.Candidate is {} candidate&&!DeferCaption(entry,candidate)){
                CompleteFirst(entry,candidate,now);
                if(tiles.Ready(entry.Original,candidate))entry.Ready=now-140;
                visibleDirty=true;
                Diag.Event("ready",("id",entry.Id),("via",entry.CandidateVia??"model"));
                entry.CandidateVia=null;
            }
        }
        if(entry.HudFragment is {} fragment&&(current==null||!KeepFragment(entry,fragment,current))){
            entry.HudFragment=null;
            visibleDirty=true;
        }
        bool queued=entry.Translation==null&&scheduled.Contains(entry.Source.Text);
        bool pending=Pending(entry,now,queued);
        if(entry.UnderlineVisible!=pending||entry.Previous!=null&&now-paintAt>=14||
           ((pending&&queued||entry.DetailIncomplete)&&now-paintAt>=33))
            visibleDirty=true;
    }

    // At most one bounded crop in flight. Failed tracking hides the line
    // immediately. Never hand a worker the next capture's mutable pixels.
    bool flowBusy;
    (Entry Line,LabelPatch Patch)? pendingSign;
    void QueueSign(Entry e,Frame frame){
        if(!e.Hidden)e.SignProbeCount=0;
        if(e.IsUia||e.Original.Plane==null||flowBusy||pendingSign!=null||
            e.Original.Box.Width*e.Original.Box.Height>65000)return;
        var source=e.Original;
        var region=CurrentBox(e);
        var v=SignStep(e);
        region.Inflate(90+Math.Min(96,Math.Abs(v.X)),76+Math.Min(96,Math.Abs(v.Y)));
        region.Intersect(new Rectangle(0,0,frame.W,frame.H));
        if(region.Width<24||region.Height<24)return;
        var crop=new Frame(frame,region);
        var relative=new Point(e.Delta.X-region.X,e.Delta.Y-region.Y);
        int version=generation;
        e.SignProbeAt=clock.ElapsedMilliseconds;
        e.SignProbeCount++;
        flowBusy=true;
        ThreadPool.QueueUserWorkItem(_=>{
            long start=Diag.Ticks();
            LabelPatch? verified=null;
            try{
                if(SignFlow.TryRelocate(source,crop,relative,v,out var patch)&&patch.Plane!=null)
                    verified=Motion.Shift(patch,region.X,region.Y);
            }catch(Exception ex){Diag.Event("flow_error",("type",ex.GetType().Name));}
            Post(()=>{
                flowBusy=false;
                if(disposed||generation!=version||verified==null||!e.Hidden||!lost.Contains(e))return;
                if(Diag.FramesEnabled)Diag.Event("sign_flow",("ms",(Diag.Ticks()-start)*1000.0/Stopwatch.Frequency));
                pendingSign=(e,verified);RequestTick();
            });
        });
    }
    void RestoreSign(Frame frame,long now){
        if(pendingSign is not {} ready)return;
        pendingSign=null;
        var (entry,patch)=ready;
        if(!entry.Hidden||!lost.Contains(entry)||now-entry.LostAt>TrackGraceMs||
           Motion.Track(patch,frame,Point.Empty,entry.Velocity) is not Point shift)return;
        var b=patch.Box;b.Offset(shift);
        if(active.Any(other=>CurrentBox(other).IntersectsWith(b)))return;
        var old=CurrentBox(entry);
        entry.Velocity=new Point(b.X-old.X,b.Y-old.Y);
        entry.Original=patch;entry.Source=Motion.ShiftX(patch,shift.X);
        entry.Offset=shift.Y;entry.Delta=shift;entry.LastMovedAt=now;
        entry.Hidden=false;entry.Misses=0;
        lost.Remove(entry);active.Add(entry);visibleDirty=true;
        AdvanceEntryState(entry,now);
    }
    static bool Pending(Entry entry,long now,bool queued=false)=>entry.Translation==null&&entry.Preview==null&&entry.HudFragment==null&&
        (queued||entry.Candidate!=null||entry.Attempts==0&&now-entry.DetectedAt<PendingHighlightMs);

    readonly LineTiles tiles=new();
    bool matchingFace;
    void RefineTypeface(long now){
        if(matchingFace)return;
        // Never delay an OCR or translation batch for font recognition.
        foreach(var entry in active){
            var source=entry.Original;
            if(entry.IsUia||entry.FaceChecked||entry.Hidden||!entry.Painted||entry.Previous!=null||source.Plane!=null||
                source.FontHint!=null||now-entry.LastMovedAt<100)continue;
            entry.FaceChecked=true;
            matchingFace=true;
            int version=generation;
            ThreadPool.QueueUserWorkItem(state=>{
                (string? Name,bool Bold) guess=default;
                try{guess=FaceMatcher.Match(source);}
                catch(Exception ex){Diag.Event("font_error",("type",ex.GetType().Name));}
                Post(()=>{
                    matchingFace=false;
                    if(disposed||generation!=version||guess.Name==null||!active.Contains(entry)||
                        !ReferenceEquals(entry.Original,source)||entry.IsUia)return;
                    if(guess.Name=="Segoe UI"&&guess.Bold==source.Bold)return;
                    var next=source with{FontHint=guess.Name,Bold=guess.Bold};
                    if(entry.Hidden||entry.Previous!=null||entry.Translation is not string text||
                       !tiles.Prepare(area.Size,next,text,entry.Delta,out _,out _,out _))return;
                    BeginChange(entry,clock.ElapsedMilliseconds);
                    entry.Original=next;
                    entry.Source=Motion.ShiftX(entry.Original,entry.Delta.X);
                    visibleDirty=true;
                });
            });
            break;
        }
    }
    readonly bool useGpu=Environment.GetEnvironmentVariable("LOCALLENS_GPU")!="0";

    // Keep the CPU path for the first paint, blink and selection. Once a line
    // is fully composed its immutable bitmap can be retained by DWM and moved.
    bool PresentRetained(long now,List<(Entry E,bool Ready)> shown){
        if(!useGpu||closing||now-blinkAt<420||selectionDragging||
            selectionResult.Rects.Count!=0||(active.Count==0&&!layer.Scene.Active))return false;
        var gpu=layer.Scene;
        // Use an already prepared device for the first map label. Switching
        // renderers on the very next 64 px move can spend that entire frame
        // attaching the GPU. If the driver isn't ready keep the CPU surface
        // during the pan and promote on settle. Never wait for preparation.
        if(!gpu.Active){
            bool shownAlready=active.Exists(e=>e.ShownLogged);
            bool firstMap=!shownAlready&&gpu.CanPromote&&seenPlates.Count>0&&
                active.Exists(e=>!e.Hidden&&e.Original.Micro&&e.Translation!=null);
            if(!shownAlready&&!firstMap)return false;
            if(shownAlready&&seenPlates.Count>0&&now<cameraUntil)return false;
        }
        if(!gpu.Begin(layer.Surface,area.Size))return false;
        tiles.BeginFrame();
        foreach(var trackedEntry in active){
            var e=OnScreen(trackedEntry);
            if(e.Hidden)continue;
            bool queued=e.Translation==null&&scheduled.Contains(e.Source.Text);
            e.UnderlineVisible=Pending(e,now,queued);
            e.DetailIncomplete=false;
            e.Painted=false;
            if(e.UnderlineVisible){
                var b=CurrentBox(e);
                if(e.PendingId==0||e.StripWidth!=b.Width){
                    e.StripWidth=b.Width;e.PendingId=tiles.NextId();e.GlintId=tiles.NextId();
                }
                var (line,glint)=Effects.PendingGeometry(b,now,queued);
                if(!gpu.AddStrip(e.PendingId,line,Effects.PendingColor)||
                   !gpu.AddStrip(e.GlintId,glint,Effects.GlintColor))return false;
                if(!e.PendingLogged)shown.Add((e,false));
                continue;
            }
            if((e.Translation??e.Preview) is not string tr||tr.Length==0||
                tr.Equals(e.Source.Text,StringComparison.OrdinalIgnoreCase))continue;
            float detail=e.Detail(now);
            e.DetailIncomplete=detail<1;
            if(e.Previous!=null){
                e.Painted=PresentChange(e,tr,now,null);
                if(!e.Painted)return false;
            }else{
                e.Painted=tiles.Prepare(area.Size,e.Original,tr,e.Delta,out var img,out var pos,out var id,detail);
                if(e.Painted&&!gpu.Add(id,pos,img))return false;
            }
            if(e.Painted&&e.Translation!=null&&!e.ShownLogged)shown.Add((e,true));
        }
        if(!FinishTiles(now,gpu))return false;
        if(!CurrentOrigin(out var origin)){layer.Dismiss();gpu.Dispose();return true;}
        if(!layer.CommitScene(area.Size,origin,Effects.VeilColor))return false;
        foreach(var (e,ready) in shown){
            if(ready)e.ShownLogged=true;else e.PendingLogged=true;
            Diag.Event("shown",("id",e.Id),("ready",ready),("src",e.IsUia?"uia":"ocr"),
                ("x",e.Source.Box.X),("y",e.Source.Box.Y+e.Offset),("w",e.Source.Box.Width),("h",e.Source.Box.Height));
        }
        presentations++;paintAt=now;visibleDirty=false;
        return true;
    }

    void Render(long now){
        // An already-Russian/Cyrillic source with no English labels must stay
        // completely untouched: no translation patch and no lingering veil.
        if(sourceLanguage==2&&active.Count==0){
            if(Layer.IsWindowVisible(layer.Surface))layer.Dismiss();
            visibleDirty=false;return;
        }
        if(!visibleDirty||area.IsEmpty||firstPlateWait&&!closing)return;
        if(!CurrentOrigin(out _)){
            // A second resize can land between capture and presentation.
            // There is no content to publish for that size yet. Keep the
            // current surface only if it still fits entirely inside the
            // same foreground window.
            var live=Layer.GetForegroundWindow()==target?Layer.Area(target):Rectangle.Empty;
            if(tick.Enabled&&live.Width>=area.Width&&live.Height>=area.Height)
                layer.MoveOnly(live.Location);
            else layer.Dismiss();
            return;
        }
        canvas=layer.Canvas(area.Size);
        var shown=new List<(Entry E,bool Ready)>();
        if(PresentRetained(now,shown))return;
        shown.Clear();
        using(var g=Graphics.FromImage(canvas)){
            g.Clear(Color.Transparent);
            DrawSelection(g);
        }
        tiles.BeginFrame();
        foreach(var trackedEntry in active){
            var e=OnScreen(trackedEntry);
            if(e.Hidden)continue;
            e.Painted=false;
            bool queued=e.Translation==null&&scheduled.Contains(e.Source.Text);
            e.UnderlineVisible=Pending(e,now,queued);
            e.DetailIncomplete=false;
            if((e.Translation??e.Preview) is not string tr){
                if(!e.UnderlineVisible)continue;
                using var g=Graphics.FromImage(canvas);
                var box=e.Source.Box;box.Offset(0,e.Offset);
                Effects.Pending(g,box,now,queued);
                if(!e.PendingLogged){e.PendingLogged=true;shown.Add((e,false));}
            }else if(tr.Length>0&&!tr.Equals(e.Source.Text,StringComparison.OrdinalIgnoreCase)){
                float detail=e.Detail(now);
                e.DetailIncomplete=detail<1;
                bool painted=e.Previous!=null?PresentChange(e,tr,now,canvas):detail>=1||e.Original.Restoration!=null
                    ? tiles.Draw(canvas,e.Original,tr,e.Delta)
                    : (e.Source with{Text=tr}).Paint(canvas,e.Offset,detail);
                e.Painted=painted;
                if(e.Translation!=null){
                    if(painted){
                        e.Painted=true;
                        if(!e.ShownLogged){e.ShownLogged=true;shown.Add((e,true));}
                    }else{
                        e.Painted=false;
                        if(!e.FitLogged){e.FitLogged=true;Diag.Event("skip_fit",("id",e.Id));}
                    }
                }
            }
        }
        // Building the first fonts/tiles can fault in code during a pan.
        // Never submit that old pose. Keep the rasterized tiles for the
        // normal tracker, which rechecks every stroke on one newer capture.
        if(gameSurface&&!firstHudChecked&&shown.Count>0&&shown.Count==active.Count&&
           FirstHudRecheck(clock.ElapsedMilliseconds-lastContentFrame,shown.Count,
               !closing&&!selectionDragging&&layer.CaptureExcluded&&tick.Enabled&&
               now-wheelLastAt>=480&&seenPlates.Count==0)&&
           shown.TrueForAll(s=>s.Ready&&s.E.HudCode!=0&&s.E.Painted&&!s.E.IsUia)){
            firstHudChecked=true;
            foreach(var item in shown)item.E.ShownLogged=false;
            FinishTiles(now);
            firstPlateMinSeq=latest?.RequestSequence??0;
            latest?.TryRefresh(area,true);
            firstPlateWait=true;firstPlateWaitSince=clock.ElapsedMilliseconds;
            Diag.Event("first_hud_validation",("count",shown.Count));
            RequestTick();
            return;
        }
        if(shown.Count>0&&shown.Exists(s=>s.Ready))firstHudChecked=true;
        FinishTiles(now);
        // Tint the restored glyph pixels and the surrounding surface identically.
        using(var g=Graphics.FromImage(canvas)){
            Effects.Veil(g,area.Size);
            double blink=(now-blinkAt)/370d;
            if(blink<1)Effects.Blink(g,area.Size,blink);
        }
        if(!CurrentOrigin(out var origin)){layer.Dismiss();return;}
        layer.Present(canvas,origin);
        foreach(var (e,ready) in shown)
            Diag.Event("shown",("id",e.Id),("ready",ready),("src",e.IsUia?"uia":"ocr"),
                ("x",e.Source.Box.X),("y",e.Source.Box.Y+e.Offset),
                ("w",e.Source.Box.Width),("h",e.Source.Box.Height));
        presentations++;paintAt=now;visibleDirty=false;
    }

    static Rectangle CurrentBox(Entry e){
        var box=e.Source.Box;box.Offset(0,e.Offset);return box;
    }

    // Replacements must stay on one text line: neither a multi-line block nor a
    // corner touch may erase unrelated labels.
    static bool SameLineOverlap(Rectangle a,Rectangle b){
        int w=Math.Min(a.Right,b.Right)-Math.Max(a.Left,b.Left);
        int h=Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top);
        if(w<=0||h<=0)return false;
        int minH=Math.Min(a.Height,b.Height),maxH=Math.Max(a.Height,b.Height);
        int minW=Math.Min(a.Width,b.Width);
        if(minH<=0||maxH<=0||minW<=0)return false;
        return h*100>=minH*50&&h*100>=maxH*35&&w*100>=minW*35;
    }

    // A whole OCR phrase can absorb OCR fragments it strongly covers, but only
    // when it is substantially larger and not an unrelated oversized block.
    static bool CoversFragment(Rectangle whole,Rectangle frag){
        if(!SameLineOverlap(whole,frag))return false;
        int iw=Math.Min(whole.Right,frag.Right)-Math.Max(whole.Left,frag.Left);
        int ih=Math.Min(whole.Bottom,frag.Bottom)-Math.Max(whole.Top,frag.Top);
        if(iw<=0||ih<=0)return false;
        if(iw*100<frag.Width*60||ih*100<frag.Height*60||ih*100<whole.Height*55)return false;
        if(whole.Width>frag.Width*8||whole.Height>frag.Height*2)return false;
        long wa=(long)whole.Width*whole.Height,fa=(long)frag.Width*frag.Height;
        return wa*100>=fa*140&&whole.Width*100>=frag.Width*120&&wa<=fa*12;
    }

    // UIA evidence outranks OCR; within one source, larger coverage wins so a
    // fragment can never displace an intact label.
    static bool Outranks(Entry candidate,Rectangle cb,Entry existing,Rectangle eb){
        if(candidate.IsUia!=existing.IsUia)return candidate.IsUia;
        long ca=(long)cb.Width*cb.Height,ea=(long)eb.Width*eb.Height;
        return ca>ea;
    }

    // Narrow a correction to the same physical line. A short dictionary word
    // inside a longer phrase must not replace the phrase.
    static bool SameOcrBounds(Rectangle a,Rectangle b){
        var common=Rectangle.Intersect(a,b);
        return common.Width>0&&common.Height>0&&common.Width*100>=Math.Max(a.Width,b.Width)*85&&
            common.Height*100>=Math.Max(a.Height,b.Height)*75;
    }

    // A clipped row at the viewport edge can already have its full width
    // but only the upper or lower part of the letters. Require near-total
    // containment and the same horizontal extent, never an adjacent line.
    static bool RestoresHeight(Rectangle whole,Rectangle partial){
        if(whole.Height<partial.Height+3||whole.Height>partial.Height*2||
           Math.Abs(whole.Width-partial.Width)>Math.Max(5,whole.Width/9))return false;
        var common=Rectangle.Intersect(whole,partial);
        return common.Width*100>=Math.Max(whole.Width,partial.Width)*85&&
            common.Height>=partial.Height-1;
    }

    static bool DamagedRow(string text){
        // A partly clipped word can contain both spurious digits and odd
        // interior punctuation. Leave ordinary shortcuts and versions alone.
        foreach(var word in text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)){
            if(word.Length<5||!word.Any(char.IsDigit)||word.Count(char.IsLetter)<3)continue;
            for(int i=1;i<word.Length-1;i++)
                if(word[i] is '#' or '|' or '~' or '^' or '!' or '?' &&
                   char.IsLetter(word[i-1])&&char.IsLetter(word[i+1]))return true;
        }
        return false;
    }

    // The positions refer to the active list, not the positions in the small
    // list of overlaps. Remove in descending order so earlier indices survive.
    static void RemoveOverlaps(List<Entry> entries,List<int> indices){
        for(int k=indices.Count-1;k>=0;k--)entries.RemoveAt(indices[k]);
    }

    int Accept(List<LabelPatch> patches,int version,bool isOcr,bool incoming=false,Frame? scanned=null,bool firstPlates=false){
        if(disposed||version!=generation)return 0;
        var f=current;
        if(f==null)return 0;
        int added=0;
        bool firstOnly=firstPlates&&active.Count==0&&lost.Count==0&&seenPlates.Count==0;
        bool firstShifted=false;
        long now=clock.ElapsedMilliseconds;
        foreach(var p in patches){
            if(incoming&&(DamagedRow(p.Text)||p.Text.Length<=2&&p.Layout==default)&&!lex.InDictionary(p.Text)){
                ocrDirty=true;
                Diag.Event("row_retry",("v",version));
                continue;
            }
            // Confirm the candidate is visible in the current capture before
            // removing anything; a stale async result fails here even if its
            // scan version still matches.
            int hudColor=-1;HudPalette palette=default;
            ulong code=gameSurface&&isOcr&&scanned!=null&&p.Plane==null?
                HudAnchor(scanned,p.Box,out hudColor,out palette):0;
            bool pinned=code!=0&&MatchHud(f,p.Box,hudColor,palette)==code;
            Point? candidate=firstPlates&&p.Micro&&scanned!=null?
                FirstPlate(f,scanned,p,now):pinned?(Point?)Point.Empty:Motion.Track(p,f,Point.Empty);
            // The camera can move in both axes while the first OCR is running.
            if(candidate==null&&code!=0&&!incoming)
                candidate=JumpInk(f,p,code,hudColor,palette);
            if(candidate is not Point shift)continue;
            if(!shift.IsEmpty){
                var shifted=p.Box;shifted.Offset(shift);
                pinned=code!=0&&MatchHud(f,shifted,hudColor,palette)==code;
            }
            var cand=p.Box;cand.Offset(shift.X,shift.Y);
            if(isOcr&&SystemCaption(cand)&&!lex.InDictionary(p.Text))continue;
            if(effectiveSource=="en"&&targetSetting=="ru"&&ScreenTerms.Identifier(p.Text)&&!lex.InDictionary(p.Text))continue;
            bool blocked=false;
            var remove=new List<int>();
            for(int i=0;i<active.Count;i++){
                var t=active[i];
                var existing=CurrentBox(t);
                if(!existing.IntersectsWith(cand))continue;
                if(t.Hidden){ remove.Add(i); continue; } // fresh pixels replace a hidden husk
                if(isOcr&&t.Refined&&SameLineOverlap(cand,existing)){blocked=true;break;}
                if(string.Equals(t.Source.Text,p.Text,StringComparison.OrdinalIgnoreCase)){
                    // A first OCR hit may miss descenders. Replace its geometry with the
                    // native control mask without restarting translation or fading the text.
                    // While a line is actually moving, keep the already verified OCR
                    // geometry so box coordinates stay stable through the scroll.
                    bool fuller=isOcr&&!t.IsUia&&RestoresHeight(cand,existing);
                    if(fuller||!isOcr&&!t.IsUia&&now-t.LastMovedAt>=150&&SameLineOverlap(cand,existing)&&
                        cand.Height<=existing.Height*2&&cand.Width<=existing.Width*2){
                        active[i]=new Entry(p,isOcr,t.Id){
                            Delta=shift,Source=Motion.ShiftX(p,shift.X),Offset=shift.Y,
                            HudCode=pinned?code:0,HudColor=hudColor,Palette=palette,HudBox=p.Box,
                            Velocity=t.Velocity,RecheckRoom=fuller&&p.Layout==default,RoomProbeOffset=shift.Y,
                            Translation=t.Translation,Preview=t.Preview,Candidate=t.Candidate,CandidateVia=t.CandidateVia,
                            Attempts=t.Attempts,NextTryAt=t.NextTryAt,Ready=t.Ready,
                            DetectedAt=t.DetectedAt,ShownLogged=t.ShownLogged,PendingLogged=t.PendingLogged,
                            Painted=t.Painted,LastMovedAt=t.LastMovedAt
                        };
                        if(isOcr&&t.ScrollStamp!=0)StampReturn(active[i],f);
                        visibleDirty=true;
                    }
                    blocked=true;break;
                }
                // A cropped recognition must not remove one or more complete
                // words on the transparent HUD while the new model is busy.
                if(isOcr&&gameSurface&&ClipsPinnedWord(t,cand,f)){
                    blocked=true;break;
                }
                if(isOcr&&!t.IsUia&&(SameOcrBounds(cand,existing)||CoversFragment(cand,existing)||RestoresHeight(cand,existing))&&lex.InDictionary(p.Text)&&
                   !lex.InDictionary(t.Source.Text)){
                    remove.Add(i);
                    continue;
                }
                if(incoming){blocked=true;break;}
                bool replace=isOcr
                    ? !t.IsUia&&CoversFragment(cand,existing)
                    : !t.IsUia&&SameLineOverlap(cand,existing)&&cand.Width<=existing.Width*10&&
                      (long)cand.Width*cand.Height<=12L*existing.Width*existing.Height;
                if(!replace){blocked=true;break;}
                remove.Add(i);
            }
            if(blocked)continue;
            if(remove.Count==0&&active.Count>=140)continue;
            Entry? keptWord=isOcr&&gameSurface&&remove.Count==1?
                OnScreen(active[remove[0]]):null;
            RemoveOverlaps(active,remove);
            // A fresh detection at this spot supersedes any hidden retry there.
            for(int k=lost.Count-1;k>=0;k--)
                if(CurrentBox(lost[k]).IntersectsWith(cand)){ Diag.Event("lost",("id",lost[k].Id),("reason","replaced")); lost.RemoveAt(k); }
            int observedRevision=lex.AnswerRevision;
            string? dict=lex.Translate(p.Text);
            if(dict==null&&p.Micro&&effectiveSource=="en"&&targetSetting=="ru"&&
                PlateCaptions.Translate(p.Text) is string plate){
                dict=ShortPlate(p.Text,plate);
            }
            bool dictHit=dict!=null&&lex.InDictionary(p.Text);
            var ne=new Entry(p,isOcr){
                Delta=shift,
                HudCode=pinned?code:0,HudColor=hudColor,Palette=palette,HudBox=p.Box,
                Source=Motion.ShiftX(p,shift.X),
                Offset=shift.Y,
                RecheckRoom=isOcr&&p.Layout==default&&p.Plane==null&&(incoming||indicatorScrolling),
                RoomProbeOffset=shift.Y,
                DetectedAt=now,
                // Only an unknown moving OCR fragment waits for confirmation.
                // Dictionary/cache hits, drafts and highlights paint immediately.
                NextTryAt=dict==null&&isOcr&&seenPlates.Count>0&&IsSmallFragment(p)&&
                    MemoryPressure.Low?now+480:
                    dict==null&&isOcr&&(incoming||indicatorScrolling||now<cameraUntil)
                        ?now+(MemoryPressure.Low?180:95):0,
                Translation=dict,
                AnswerRevision=observedRevision,
                Preview=dict==null?lex.Draft(p.Text):null,
                Ready=dict!=null?now:0
            };
            if(keptWord is {Painted:true,HudCode:not 0}&&KeepFragment(ne,keptWord,f)){
                ne.HudFragment=keptWord;
                Diag.Event("hud_fragment",("from",keptWord.Id),("to",ne.Id));
            }
            if(isOcr)MarkBoundary(ne,f);
            if(isOcr&&dictHit&&effectiveSource=="en"&&targetSetting=="ru")StampReturn(ne,f);
            active.Add(ne);
            if(firstOnly){
                firstOnly=p.Micro&&dict!=null;
                if(!shift.IsEmpty)firstShifted=true;
            }
            if(p.Micro&&isOcr)RememberPlate(ne,f,cand);
            Diag.Event("detect",("id",ne.Id),("src",incoming?"rows":isOcr?"ocr":"uia"),("th",Diag.Key(p.Text)),
                ("len",p.Text.Length),("x",cand.X),("y",cand.Y),("w",p.Box.Width),("h",p.Box.Height),
                ("dict",dictHit));
            if(Diag.TextEnabled)Diag.Event("text",("id",ne.Id),("text",p.Text));
            if(dict!=null)Diag.Event("ready",("id",ne.Id),("via",dictHit?"dict":"cache"));
            visibleDirty=true;added++;
        }
        // Ordinary dictionary hits and pending underlines paint immediately.
        // A moving map must verify the first glyphs once their tiles are ready.
        if(!incoming&&added>0&&visibleDirty&&tick.Enabled&&!area.IsEmpty){
            if(firstOnly&&!closing&&seenPlates.Count>0&&FirstPlateDeferred(firstOnly,gameSurface,
               layer.CaptureExcluded,firstShifted||latest?.Completed==true||
               clock.ElapsedMilliseconds-lastContentFrame>=InteractiveMs||scanned!=null&&signature!=scanned.Signature())){
                firstPlateMinSeq=latest?.RequestSequence??0;
                latest?.TryRefresh(area,true);
                // The first glyph raster is the slowest. Prepare it while the
                // single reader waits for a new frame, then verify every plate.
                foreach(var e in active){
                    if(e.Hidden||e.Translation is not string tr)continue;
                    try{tiles.Prepare(area.Size,e.Original,tr,e.Delta,out _,out _,out _);}
                    catch(Exception ex){Diag.Event("first_plate_prime",("err",ex.GetType().Name));}
                }
                firstPlateWait=true;firstPlateWaitSince=clock.ElapsedMilliseconds;
                Diag.Event("first_plate_validation",("count",added));
                RequestTick();
                return added;
            }
            Render(clock.ElapsedMilliseconds);
            if(!translating&&failure==null&&active.Exists(e=>e.Translation==null))RequestTick();
        }
        return added;
    }

    // ---- Translation -------------------------------------------------------

    static long RetryDelay(int attempts){
        int shift=Math.Clamp(attempts-1,0,4);
        return Math.Min(TranslationRetryMaxMs,TranslationRetryMs<<shift);
    }

    void PlanTranslations(int version,long now){
        var visible=new List<Entry>();
        foreach(var e in active){
            if(e.Translation!=null||e.Candidate!=null)continue;
            if(lex.Translate(e.Source.Text)!=null)continue;
            visible.Add(e);
        }
        var needed=new HashSet<string>(visible.Select(e=>e.Source.Text),StringComparer.OrdinalIgnoreCase);

        // Rebuild the queue from currently visible unmatched text only.
        var rebuilt=new Queue<(string[] Texts,int Version)>();
        var queued=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(transQueue.Count>0){
            var job=transQueue.Dequeue();
            if(job.Version!=version)continue;
            var keep=new List<string>(job.Texts.Length);
            foreach(string text in job.Texts)
                if(needed.Contains(text)&&queued.Add(text))keep.Add(text);
            if(keep.Count>0)rebuilt.Enqueue((keep.ToArray(),version));
        }

        var seen=new HashSet<string>(queued,StringComparer.OrdinalIgnoreCase);
        if(inFlightTexts!=null)
            foreach(string text in inFlightTexts)seen.Add(text);
        var fresh=new List<string>();
        var retries=new List<Entry>();
        foreach(var e in visible){
            if(!seen.Add(e.Source.Text))continue;
            if(now<e.NextTryAt)continue;
            if(e.Attempts==0)fresh.Add(e.Source.Text);else retries.Add(e);
        }
        var pending=fresh.Concat(retries.OrderBy(e=>e.NextTryAt).ThenBy(e=>e.Attempts)
            .Select(e=>e.Source.Text)).ToList();
        if(rebuilt.Count==0&&pending.Count>0){
            var first=gameSurface&&lex.Cold?TakeColdGameBatch(pending):new List<string>();
            if(first.Count==0){                      // fastest single translation first
                first.Add(pending[0]);pending.RemoveAt(0);
            }
            rebuilt.Enqueue((first.ToArray(),version));
            foreach(string text in first)queued.Add(text);
        }
        for(int i=0;i<pending.Count;i+=TranslationBatchSize){ // then batches of up to four
            var batch=pending.GetRange(i,Math.Min(TranslationBatchSize,pending.Count-i)).ToArray();
            rebuilt.Enqueue((batch,version));
            foreach(string text in batch)queued.Add(text);
        }

        transQueue.Clear();
        foreach(var job in rebuilt)transQueue.Enqueue(job);
        scheduled.Clear();
        foreach(var job in transQueue)
            foreach(string text in job.Texts)scheduled.Add(text);
        if(translating&&inFlightVersion==version&&inFlightTexts!=null)
            foreach(string text in inFlightTexts)scheduled.Add(text);
    }

    void StartTranslate(string[] texts,int version){
        translating=true;
        inFlightTexts=texts;
        inFlightVersion=version;
        Diag.Event("tr_start",("n",texts.Length),("v",version));
        var worker=new Thread(()=>{
            try{
                lex.Fill(texts).GetAwaiter().GetResult();
                Post(()=>ApplyTranslation(texts,version));
            }catch(Exception ex){
                string message=ex.GetBaseException().Message??"Ошибка перевода";
                Post(()=>TranslationFailed(texts,version,message));
            }
        }){IsBackground=true,Priority=ThreadPriority.AboveNormal,Name="LocalLensTranslate"};
        worker.Start();
    }

    void ApplyTranslation(string[] texts,int version){
        translating=false;
        inFlightTexts=null;
        if(disposed)return;
        if(version!=generation){RequestTick();return;}
        long now=clock.ElapsedMilliseconds;
        var done=new HashSet<string>(texts,StringComparer.OrdinalIgnoreCase);
        // A finished job never stays scheduled, even if the model cache evicted
        // its phrase before this callback ran.
        foreach(string text in done)scheduled.Remove(text);
        int hits=0,misses=0;
        foreach(var e in active){
            if(e.Translation!=null||e.Candidate!=null)continue;
            if(!done.Contains(e.Source.Text))continue;
            if(lex.Translate(e.Source.Text) is string tr){
                e.Candidate=tr;                  // promoted only after pixel validation
                hits++;
            }else{
                e.Attempts++;
                e.NextTryAt=now+RetryDelay(e.Attempts);
                misses++;
            }
        }
        if(misses>0)Diag.Event("tr_miss",("v",version),("hits",hits),("misses",misses));
        failure=null;retryAt=0;
        Diag.Event("tr_done",("v",version),("n",texts.Length));
        RequestTick();                           // capture, verify and redraw on the UI thread
    }

    void TranslationFailed(string[] texts,int version,string message){
        translating=false;
        inFlightTexts=null;
        if(disposed)return;
        if(version!=generation){RequestTick();return;}
        long now=clock.ElapsedMilliseconds;
        var done=new HashSet<string>(texts,StringComparer.OrdinalIgnoreCase);
        foreach(string text in done)scheduled.Remove(text);
        foreach(var e in active)
            if(e.Translation==null&&e.Candidate==null&&done.Contains(e.Source.Text))
                e.Attempts++;
        failure="Перевод · "+message;
        retryAt=now+TranslationFailureMs;
        transQueue.Clear();scheduled.Clear();
        Diag.Event("tr_fail",("v",version),("msg",message));
        Status(failure);
    }

    // ---- Scanning (UIA and OCR are independent) ----------------------------

    void QueueScan(ScanState state,ScanRequest req,bool isOcr){
        // Every caller checks state.Running before building a request; one job per scanner.
        if(state.Running)return;
        state.Urgent=false;
        state.Reading=req.Snapshot;
        try{if(isOcr)RunOcr(req);else RunUia(req);}
        catch{state.Reading=null;throw;}
    }

    // Scans and model calls run on dedicated threads instead of ThreadPool work
    // items: a busy machine must not delay a finished scan behind pool ramp-up.
    void RunUia(ScanRequest req){
        var worker=new Thread(()=>{
            long s0=Diag.Ticks();
            var patches=new List<LabelPatch>();string? error=null;
            bool muted=false;string? resolved=null,issue=null;
            try{
                var f=req.Snapshot??throw new InvalidOperationException("UIA scan without a snapshot");
                var nodes=Accessibility.Read(req.H,req.Area,out var fonts);
                bool auto=string.Equals(req.Source,"auto",StringComparison.OrdinalIgnoreCase);
                resolved=auto?SourceLanguage.DetectAutoSource(nodes.Select(n=>n.Text),req.Target):req.Source;
                if(resolved==null){
                    muted=true;
                }else if(string.Equals(resolved,req.Target,StringComparison.OrdinalIgnoreCase)){
                    muted=true; // already target language; UIA labels filtered by script
                }else if(!Offline.CanTranslatePair(resolved,req.Target)){
                    issue="Нужен языковой пакет: "+LanguagePacks.RouteLabel(resolved,req.Target);
                }else{
                    patches=ExtractPatches(f,nodes,true,resolved,fonts);
                }
            }catch(Exception ex){error="UIA · "+ex.GetBaseException().Message;}
            finally{req.Snapshot=null;} // completed frames must not stay reachable from the UI callback
            Diag.Event("scan",("src","uia"),("msg","done"),("n",patches.Count),("ms",(Diag.Ticks()-s0)*1000.0/Stopwatch.Frequency),("v",req.Version),("err",error),("muted",muted),("srcLang",resolved??""),("issue",issue??""));
            var result=new ScanResult(req,patches,error,muted,resolved,issue);
            Post(()=>FinishScan(uiaState,result,false));
        }){IsBackground=true,Priority=uiaState.Empty>=2||active.Count>=6&&MemoryPressure.Low?ThreadPriority.Normal:ThreadPriority.AboveNormal,Name="LocalLensUia"};
        worker.Start();
    }

    Recognition? TesseractFor(string sourceCode){
        string? tess=LanguagePacks.TessCode(sourceCode);
        if(tess==null)return null;
        string local=Path.Combine(LanguagePacks.TessdataRoot,tess+".traineddata");
        string bundled=Path.Combine(AppContext.BaseDirectory,"tessdata",tess+".traineddata");
        string? dir=null;
        if(File.Exists(local))dir=LanguagePacks.TessdataRoot;
        else if(tess=="eng"&&File.Exists(bundled))dir=Path.Combine(AppContext.BaseDirectory,"tessdata");
        if(dir==null)return null;
        string key=dir+"|"+tess;
        lock(tessLock){
            if(tesseractEngines.TryGetValue(key,out var found))return found;
            try{
                var created=new Recognition(tess,dir);
                tesseractEngines[key]=created;
                return created;
            }catch{return null;}
        }
    }

    List<(string Text,Rectangle Box)>? TesseractRead(Bitmap snapshot,string sourceCode){
        var engine=TesseractFor(sourceCode);
        if(engine==null)return null;
        try{return engine.Read(snapshot);}catch{return null;}
    }

    List<(string Text,Rectangle Box)>? ReadForSource(Bitmap snapshot,ScanRequest req,bool auto,
        out bool bilingualUsed,out bool nativeRead,out string? issue){
        bilingualUsed=false;nativeRead=false;issue=null;
        string source=req.Source;
        string script=SourceLanguage.ScriptOf(source);
        if(WindowsText.PreferBilingual(source)){
            var bilingual=nativeOcr.ReadBilingual(snapshot);
            if(bilingual!=null){bilingualUsed=true;nativeRead=true;return bilingual;}
            // No bilingual engine installed: use the matching Windows/Tesseract
            // engine, falling back to bundled English OCR only for Latin/auto.
            var specific=(auto||source=="en"?nativeOcr.Read(snapshot):nativeOcr.ReadForLanguage(snapshot,source))
                ??TesseractRead(snapshot,auto?"en":source);
            if(specific!=null){nativeRead=true;return specific;}
            if(script=="latin"&&source!="en"&&!auto){
                var en=nativeOcr.Read(snapshot);
                if(en!=null){nativeRead=true;return en;}
                var tess=TesseractRead(snapshot,"en");
                if(tess!=null){nativeRead=true;return tess;}
            }
            if(!auto)issue="Нужен OCR-пакет: "+LanguagePacks.LanguageName(source);
            return null;
        }
        var other=nativeOcr.ReadForLanguage(snapshot,source);
        if(other==null)other=TesseractRead(snapshot,source);
        if(other==null){issue="Нужен OCR-пакет: "+LanguagePacks.LanguageName(source);return null;}
        nativeRead=true;
        return other;
    }

    long quickPlateAt,plateScanAfter;
    internal static bool PlateEligible(ScanRequest req)=>req.Target=="ru"&&req.Source is "en" or "auto"&&
        req.Area.Width>=560&&req.Area.Height>=300&&(long)req.Area.Width*req.Area.Height<=1000000;

    void RunOcr(ScanRequest req){
        long requested=clock.ElapsedMilliseconds;
        lastSceneRead=requested;
        bool probe=allowReview&&active.Count==0&&seenPlates.Count==0&&requested>=quickPlateAt&&
            PlateEligible(req)&&(gameSurface||MemoryPressure.Low);
        bool hudProbe=probe&&gameSurface&&!req.StationaryProbe;
        if(probe)quickPlateAt=requested+5000;
        bool kickCandidate=req.Source is "en" or "auto"&&req.Target=="ru"&&!req.StationaryProbe&&
            GameModelKickAllowed(preloadSkipped,gameSurface,sourceLanguage!=2&&!disposed&&!closing&&
                tick.Enabled&&target!=0&&req.H==target&&req.Version==generation,
                seenPlates.Count!=0,preloadSkipped&&gameSurface&&MemoryPressure.AllowForegroundModel,
                Volatile.Read(ref gameModelKick)!=0);
        nativeOcr.DemandScan();
        var worker=new Thread(()=>{
            long s0=Diag.Ticks();
            var patches=new List<LabelPatch>();string? error=null;
            bool muted=false;string? resolved=null,issue=null;
            try{
                var f=req.Snapshot??throw new InvalidOperationException("OCR scan without a snapshot");
                bool auto=string.Equals(req.Source,"auto",StringComparison.OrdinalIgnoreCase);
                // Try a single tiny OCR sheet before paging in full-frame OCR
                // for a map. No extra worker, no retained image. Empty or
                // unsupported sheets continue through the usual reader.
                if(probe){
                    try{patches=MapPlateRead.Scan(f,nativeOcr,()=>disposed||Volatile.Read(ref generation)!=req.Version);}
                    catch(Exception ex){Diag.Event("early_plate_error",("reason",ex.GetType().Name));}
                }
                bool gotPlate=patches.Count!=0;
                if(!gotPlate&&hudProbe){
                    try{
                        var labels=HudCaptionRead.Scan(f,nativeOcr,true,false,
                            ()=>disposed||Volatile.Read(ref generation)!=req.Version);
                        if(labels!=null){
                            if(Diag.FramesEnabled)Diag.Event("hud_strips",("count",labels.Count));
                            if(kickCandidate&&labels.Any(n=>lex.InDictionary(n.Text))&&
                               labels.Any(n=>n.Text.Length>=10&&SourceLanguage.CountLatin(n.Text)>=8&&!lex.InDictionary(n.Text)))
                                RequestGameModelKick(req.Version);
                            // Do not infer the screen language or translate a guessed
                            // strip from the mask alone. Keep only matching ink and
                            // known UI labels. A normal scan follows for the rest.
                            patches=ExtractHudCaptions(f,labels.Where(n=>lex.InDictionary(n.Text)));
                        }
                    }catch(Exception ex){Diag.Event("early_hud_error",("reason",ex.GetType().Name));}
                }
                if(patches.Count!=0){
                    resolved="en";
                    req.PlateRead=gotPlate;req.HudRead=!gotPlate;
                    Diag.Event(gotPlate?"early_plate":"early_hud",("n",patches.Count));
                }else{
                    // One scoped read-only view over the shared snapshot pixels feeds
                    // every Windows OCR / Tesseract fallback attempt in this job.
                    var readView=f.WithReadOnlyBitmap(image=>{
                        var result=ReadForSource(image,req,auto,out bool b,out bool n,out string? i);
                        return (Read:result,Bilingual:b,Native:n,Issue:i);
                    });
                    var read=readView.Read;
                    if(allowReview&&req.Target=="ru"&&req.Source is "en" or "auto")req.Raw=read;
                    bool bilingual=readView.Bilingual,native=readView.Native;
                    issue=readView.Issue;
                    string joined=read==null?"":string.Join(" ",read.Select(x=>x.Text));
                    if(issue==null){
                        if(auto){
                            resolved=SourceLanguage.DetectAutoSource(read?.Select(x=>x.Text)??Enumerable.Empty<string?>(), req.Target);
                            if(resolved==null){
                                muted=true; // blank or unrecognized script/text
                            }else if(string.Equals(resolved,req.Target,StringComparison.OrdinalIgnoreCase)){
                                muted=true; // already target language
                            }else if(!Offline.CanTranslatePair(resolved,req.Target)){
                                issue="Нужен языковой пакет: "+LanguagePacks.RouteLabel(resolved,req.Target);
                            }else if(!bilingual&&SourceLanguage.LooksGarbled(joined)){
                                muted=true; // garbled fallback OCR, never translate it
                            }
                        }else{
                            resolved=req.Source;
                            if(string.Equals(resolved,req.Target,StringComparison.OrdinalIgnoreCase)){
                                muted=true; // source equals target; nothing to translate
                            }else if(!Offline.CanTranslatePair(resolved,req.Target)){
                                issue="Нужен языковой пакет: "+LanguagePacks.RouteLabel(resolved,req.Target);
                            }else if(!bilingual&&!string.Equals(SourceLanguage.ScriptOf(resolved),"cjk",StringComparison.Ordinal)&&
                                     SourceLanguage.LooksGarbled(joined)){
                                muted=true;
                            }
                        }
                        if(kickCandidate&&!muted&&issue==null&&resolved=="en"&&read!=null&&
                           read.Any(line=>line.Text.Length>=5&&SourceLanguage.CountLatin(line.Text)>=5&&
                               !ScreenTerms.Identifier(line.Text)&&!lex.InDictionary(line.Text)))
                            RequestGameModelKick(req.Version);
                        if(!muted&&issue==null&&resolved!=null&&read!=null)
                            patches=ExtractPatches(f,read,false,resolved);
                        if(req.Raw!=null&&resolved=="en"&&patches.Count!=0)
                            req.PlateHint=MapPlateRead.Defer(f,patches);
                    }
                    Diag.Event("ocr_engine",("bilingual",bilingual),("native",native),("cyr",SourceLanguage.CountCyrillic(joined)),
                        ("lat",SourceLanguage.CountLatin(joined)),("src",req.Source),("resolved",resolved??""),("muted",muted));
                    if(Diag.TextEnabled)Diag.Event("ocr_lines",("native",native),("texts",joined));
                }
            }catch(Exception ex){error="OCR · "+ex.GetBaseException().Message;}
            finally{req.Snapshot=null;} // completed frames must not stay reachable from the UI callback
            Diag.Event("scan",("src","ocr"),("msg","done"),("n",patches.Count),("ms",(Diag.Ticks()-s0)*1000.0/Stopwatch.Frequency),("v",req.Version),("err",error),("muted",muted),("srcLang",resolved??""),("issue",issue??""));
            var result=new ScanResult(req,patches,error,muted,resolved,issue);
            Post(()=>{
                FinishScan(ocrState,result,true);
                if(probe&&req.Raw==null&&patches.Count>0&&req.Version==generation&&!disposed){
                    ocrDirty=true; // read ordinary controls on the next pass
                }
            });
        }){IsBackground=true,Priority=ocrState.Unchanged>=2||active.Count>=6&&MemoryPressure.Low||WaitingForGameText()?ThreadPriority.Normal:ThreadPriority.AboveNormal,Name="LocalLensOcr"};
        worker.Start();
    }

    // Text accepted here must belong to the requested source script and carry
    // real letters; this replaces the old hard-coded Latin-only filter so a
    // Russian (or CJK) source can be translated when explicitly selected.
    static List<LabelPatch> ExtractPatches(Frame f,IEnumerable<(string Text,Rectangle Box)> nodes,bool control,string sourceCode,Dictionary<Rectangle,string>? fonts=null){
        var list=new List<LabelPatch>();
        foreach(var (raw,box) in nodes){
            if(list.Count>=150)break;
            string text=raw;
            if(!control&&sourceCode=="en"&&raw.Length<=160){
                // A leading globe or user icon can be misread as '@'. Leave
                // the language selector untouched instead of erasing its icon.
                if(raw.StartsWith("@ ",StringComparison.Ordinal))continue;
                if(raw.Contains('0'))text=string.Join(" ",raw.Split(' ').Select(WindowsText.RepairInitialZero));
                bool englishColumn=text.Length<=12&&text.Any(c=>c>127)&&
                    nodes.Where(n=>Math.Abs(n.Box.Left-box.Left)<=Math.Max(6,box.Height)&&
                        SourceLanguage.CountLatin(n.Text)>=4&&SourceLanguage.CountCyrillic(n.Text)==0)
                    .Take(2).Count()==2;
                text=WindowsText.RepairEnglishLabel(WindowsText.RepairStems(text),englishColumn);
                text=WindowsText.RepairGameCommand(text);
            }
            if(text.Length>160||text.Contains("://")||!SourceLanguage.AcceptsText(text,sourceCode))continue;
            var p=MaskRefiner.Extract(f,box,text,control);
            if(p!=null&&fonts!=null&&fonts.TryGetValue(box,out var name))p=p with{FontHint=name};
            if(p==null||list.Any(t=>t.Box.IntersectsWith(p.Box)))continue;
            if(!control){
                p=p.WithPlane(f);
                var room=LabelLayout.FindRoom(f,p);
                // Windows OCR sometimes omits the first subpixel column.
                // A remaining stroke at the edge would look like a neighbour
                // and force a long translation into the original word width.
                if(room==default&&p.Plane==null&&p.Box.Height is >=10 and <=64){
                    var b=p.Box;
                    int bg=p.Mask[p.Mask.Length/2].Background;
                    bool fringe=false;
                    for(int y=b.Top;y<b.Bottom&&!fringe;y++)
                        fringe=b.Left>0&&Frame.Diff(f.At(b.Left-1,y),bg)>9||
                               b.Right<f.W&&Frame.Diff(f.At(b.Right,y),bg)>9;
                    if(fringe&&LabelPatch.Extract(f,Rectangle.Inflate(b,2,2),text,false) is {} wider&&
                       wider.Box.Contains(b)&&wider.Box.Width>b.Width){
                        room=LabelLayout.FindButton(f,wider);
                        if(room!=default)p=wider;
                    }
                }
                if(room==default&&p.Plane==null&&p.Box.Height is >=5 and <=10)
                    room=Typography.SmallCaption(f,p);
                if(room!=default)p=p with{Layout=room};
                else if(p.Plane==null&&text.Length<=18)p=Typography.SurveyButton(f,p);
            }
            list.Add(p);
        }
        return list;
    }

    void DisposeEngine(){
        if(ocrState.Running)return;
        lock(tessLock){
            foreach(var e in tesseractEngines.Values){try{e.Dispose();}catch{}}
            tesseractEngines.Clear();
        }
    }

    // Remove OCR-sourced labels (including OCR geometry later upgraded by UIA)
    // while keeping trustworthy English UIA labels. Called when the live surface
    // is detected as already Russian/Cyrillic.
    void DropOcrEntries(){
        bool changed=false;
        for(int i=active.Count-1;i>=0;i--){
            if(active[i].IsUia)continue;
            active.RemoveAt(i);changed=true;
        }
        int before=lost.Count;
        lost.RemoveAll(e=>!e.IsUia);
        if(lost.Count!=before)changed=true;
        if(changed)visibleDirty=true;
    }

    void FinishScan(ScanState state,ScanResult result,bool isOcr){
        var scanned=state.Reading;
        state.Reading=null;
        if(disposed){
            if(isOcr&&!ocrState.Running)DisposeEngine();
            return;
        }
        if(captureInMotion){
            // The very last readback straddled a window move. Reacquire
            // before accepting positive or negative results from that area.
            if(isOcr)ocrDirty=true;else uiaDirty=true;
            return;
        }
        // An ordinary OCR snapshot goes stale as soon as a painted game
        // translation is seen moving. Do not spend the UI turn retracking its
        // candidates, consulting the lexicon or rendering them on a frame that
        // a waiting DXGI present is about to replace. Keep the live entries,
        // drop only this result and rescan after motion settles.
        if(isOcr&&result.Error==null&&
           result.Request.Version==generation&&target==result.Request.H&&area.Size==result.Request.Area.Size){
            long dropAt=clock.ElapsedMilliseconds;
            bool cameraHold=OcrHeldByCamera(dropAt,indicatorScrolling)||
                dropAt-wheelLastAt>=480&&BetweenPlates(dropAt);
            bool movedSinceScan=result.Request.CameraEpoch!=cameraEpoch&&PaintedTranslation();
            bool signatureMismatch=result.Request.Signature!=signature;
            bool captureReady=latest is {Completed:true};
            if(DropStaleOcr(true,result.Request.PlateRead,cameraHold,movedSinceScan,signatureMismatch,captureReady)||
               result.Request.StationaryProbe&&cameraHold){
                ocrDirty=true;
                if(result.Request.StationaryProbe)ReadStationaryHud(result,scanned);
                ocrNextAt=Math.Min(ocrNextAt,dropAt);
                ocrForceAt=Math.Min(ocrForceAt,dropAt);
                resumeOcr=0;
                Diag.Event("ocr_stale",("why",movedSinceScan?"moved":captureReady?"capture":"signature"),
                    ("v",result.Request.Version));
                RequestTick();
                return;
            }
        }
        bool urgent=state.Urgent;
        if(urgent)state.Unchanged=0;
        // A UIA tree walk can take longer than a frame (or several under load).
        // Its rectangle/text pairs are only trustworthy while the pixels it was
        // queued against are still the current frame; otherwise discard it so a
        // pre-scroll snapshot can never be paired with post-scroll node boxes.
        bool uiaFresh=isOcr||result.Request.Signature==signature;
        bool valid=result.Request.Version==generation&&target==result.Request.H&&area.Size==result.Request.Area.Size&&
            uiaFresh&&(isOcr||area.Location==result.Request.Area.Location)&&CurrentOrigin(out _);
        // Stale negative results must not hide a successful partial scan.
        // Matching labels still undergo normal pixel validation during motion.
        if(valid&&isOcr&&result.Request.Signature!=signature&&
            (result.Muted||result.Issue!=null||result.ResolvedSource!=effectiveSource&&
             !result.Patches.Any(p=>Motion.Follow(p,current!,Point.Empty,0,0) is not null))){
            valid=false;ocrDirty=true;
        }
        if(!isOcr&&result.Request.Version==generation&&!uiaFresh)uiaDirty=true;
        if(result.Error!=null&&result.Request.Version==generation)Status(result.Error);
        if(valid){
            long now=clock.ElapsedMilliseconds;
            if(isOcr)RememberRead(result);
            if(isOcr&&result.Muted&&PaintedTranslation())state.Unchanged=Math.Min(3,state.Unchanged+1);
            if(result.Muted||result.Issue!=null){
                // In automatic mode a scanner that sees only the target language
                // (e.g. UIA sees Russian browser UI while OCR found English text
                // inside an image) must not drop the other scanner's active
                // labels or park the whole layer — that caused the blue veil to
                // blink between scans. Keep active translations; park only once
                // nothing is left to show.
                bool auto=string.Equals(sourceSetting,"auto",StringComparison.OrdinalIgnoreCase);
                // OCR is the only scanner that can read text inside images, so a
                // muted UIA result (Russian page around an English image) must
                // never park OCR or delay its fast scan cadence.
                bool ignoreMute=result.Muted&&result.Issue==null&&
                    ((auto&&(active.Count>0||!isOcr))||active.Any(e=>!e.Hidden&&e.Refined));
                // A UIA scan with no text at all must not park OCR; it just has
                // nothing to contribute. Real mutes/issues park and hide.
                if(!ignoreMute&&!(!isOcr&&result.Issue==null&&result.ResolvedSource==null)){
                    languageIssue=result.Issue;
                    if(result.Issue!=null)Status(result.Issue);
                    DropOcrEntries();
                    if(isOcr||sourceLanguage!=2){
                        parkedDelay=NextProbeDelay(sourceLanguage==2&&parkedSignature==signature,parkedDelay);
                        parkedSignature=signature;
                        languageProbeAt=now+parkedDelay;
                    }
                    sourceLanguage=2;
                    visibleDirty=true;
                    Render(now); // hides the layer when no English UIA labels remain
                }
            }else{
                string resolved=result.ResolvedSource??effectiveSource;
                if(!string.Equals(resolved,effectiveSource,StringComparison.OrdinalIgnoreCase)){
                    CancelReview(now,true);
                    effectiveSource=resolved;
                    active.Clear();lost.Clear();seenPlates.Clear();returningCommands.Clear();transQueue.Clear();scheduled.Clear();
                    try{lex.Configure(effectiveSource,targetSetting);}catch{}
                    visibleDirty=true;
                }
                languageIssue=null;
                sourceLanguage=1;if(isOcr)languageProbeAt=now+1200;
                long acceptStart=Diag.Ticks();
                int added=Accept(result.Patches,result.Request.Version,isOcr,scanned:scanned,firstPlates:isOcr&&result.Request.PlateRead);
                if(Diag.FramesEnabled&&Diag.Ticks()-acceptStart>Stopwatch.Frequency/40)
                    Diag.Event("slow_accept",("ms",(Diag.Ticks()-acceptStart)*1000.0/Stopwatch.Frequency),("n",result.Patches.Count));
                state.Unchanged=added>0?0:Math.Min(3,state.Unchanged+1);
            }
        }
        if(!isOcr&&result.Request.Version==generation&&target==result.Request.H&&
           area.Size==result.Request.Area.Size&&result.Error==null&&result.Issue==null){
            // Rejected or empty probes are no-ops too: never reset the empty
            // streak from labels of a stale camera snapshot or a blocked tree.
            state.Empty=gameSurface
                ?NextUiaEmpty(state.Empty,valid,result.Muted,result.Patches.Count!=0,active.Exists(e=>e.IsUia&&!e.Hidden))
                :result.Patches.Count==0?Math.Min(3,state.Empty+1):0;
            if(gameSurface){
                emptyGameTreeUntil=state.Empty>=2&&!active.Exists(e=>e.IsUia&&!e.Hidden)
                    ?clock.ElapsedMilliseconds+RecheckDelay(false,state.Empty,false,false,false,MemoryPressure.Low):0;
            }
        }
        if(result.Request.Version==generation&&target==result.Request.H&&
           (gameSurface||seenPlates.Count>0||active.Count>=6&&clock.ElapsedMilliseconds<busySceneUntil)){
            long finished=clock.ElapsedMilliseconds;
            if(isOcr&&result.Request.PlateRead&&seenPlates.Count!=0)plateScanAfter=finished+280;
            if(isOcr){
                if(urgent)resumeOcr=finished;
                else{
                    bool sheet=OcrSheetRead(result.Request.PlateRead,result.Request.HudRead);
                    bool slow=OcrReadSlow(finished-lastSceneRead,finished<slowCaptureUntil);
                    bool blank=result.Patches.Count==0;
                    bool stable=active.Exists(e=>e.Painted&&!e.Hidden);
                    bool animated=gameSurface&&finished<busySceneUntil;
                    int delay=!sheet&&gameSurface&&active.Count==0&&seenPlates.Count==0?260:
                        OcrFollowupDelay(sheet,state.Unchanged,gameSurface,seenPlates.Count>0,
                        blank,slow,stable&&animated);
                    resumeOcr=finished+delay;
                }
            }
            else resumeUia=urgent?finished:finished+820;
        }
        if(!isOcr||valid)PaceScanner(state,result,isOcr);
    }

    protected override void Dispose(bool disposing){
        if(disposing)follower?.Dispose();
        if(disposing&&!disposed){
            disposed=true;
            ForgetMenus();
            generation++;
            tick.Stop();
            Reset();
            DisposePointer();
            DisposeIndicator();
            tick.Dispose();trimIdle.Dispose();
            if(trayIcon!=null){trayIcon.Visible=false;trayIcon.Dispose();}DisposeInteraction();
            layer.Dispose();
            lex.Dispose();
            if(!ocrState.Running)DisposeEngine();
        }
        base.Dispose(disposing);
    }
}
