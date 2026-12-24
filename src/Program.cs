using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
namespace LocalLens;

internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT","2");
        int minWorkers=Math.Max(16,Environment.ProcessorCount*2);
        ThreadPool.SetMinThreads(minWorkers,minWorkers);
        // Optional bench-only priority override; normal launch keeps default priority.
        string? priority=Environment.GetEnvironmentVariable("LOCAL_LENS_PRIORITY");
        if(priority=="above")Process.GetCurrentProcess().PriorityClass=ProcessPriorityClass.AboveNormal;
        else if(priority=="high")Process.GetCurrentProcess().PriorityClass=ProcessPriorityClass.High;
        if(args.Length==2 && args[0]=="--test-quality")return Live.TestQuality(args[1]);
        if(args.Length==2 && args[0]=="--test")return Checks.Run(args[1]);
        if(args.Length==2 && args[0]=="--test-motion")return Checks.Run(args[1],true);
        if(args.Length==2 && args[0]=="--test-rows")return Live.TestRows(args[1]);
        if(args.Length==2 && args[0]=="--gpu-test")return CompositionTest.Run(args[1]);
        if(args.Length==2 && args[0]=="--uishot")return UiShot.Run(args[1]);
        bool hosted=args.Length==1&&args[0]=="--host";
        using var single=new Mutex(true,"LocalLensOfflineTranslator",out bool owner);
        if(!owner){if(hosted)return 2;MessageBox.Show("LocalLens уже запущен. Переключение перевода — Ctrl + Alt + Shift + T.");return 0;}
        using var app=new Live(hosted);
        Application.Run(app);
        return 0;
    }
}

internal sealed partial class Live : ApplicationContext
{
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd,out uint processId);

    readonly Layer layer;
    readonly NotifyIcon tray=new(){Icon=SystemIcons.Information,Visible=false};
    readonly System.Windows.Forms.Timer tick=new(){Interval=15};
    readonly ToolStripMenuItem toggle=new("Включить");
    readonly ToolStripMenuItem ocr=new("Распознавать картинки"){Checked=true,CheckOnClick=true};
    readonly Offline lex=new();
    readonly WindowsText nativeOcr=new();
    readonly Dictionary<string,Recognition> tesseractEngines=new(StringComparer.OrdinalIgnoreCase);
    readonly object tessLock=new();

    sealed class Entry{
        public readonly int Id;
        public LabelPatch Original;
        public bool FaceChecked,Reviewed,Refined;
        public PreviousTile? Previous;
        public LabelPatch Source;
        public bool IsUia;                    // UIA labels outrank overlapping OCR fragments
        public Point Delta;                   // current offset from Original
        public Point Velocity;                // pixels per frame, hint for next match
        public int Offset;                    // same as Delta.Y, kept for rendering/tests
        public bool Hidden;                   // lost pixel match: hidden, retrying briefly
        public long LostAt,LastMovedAt;
        public int Misses,MissedScroll;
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
            Source=Motion.ShiftX(Original,Delta.X);
            return true;
        }
        public ulong PendingId,GlintId;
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
        public string? Candidate;             // result waiting for pixel validation
        public int Attempts;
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
    Frame? current;                 // latest captured pixels, reused for UI-thread validation
    IntPtr target;
    Rectangle area;
    long signature,retryAt;
    bool uiaDirty=true,ocrDirty=true;
    // 0 unknown, 1 English source, 2 already-Russian/Cyrillic source (OCR muted).
    int sourceLanguage;
    long languageProbeAt;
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
        public List<(string Text,Rectangle Box)>? Raw;
    }
    internal sealed class ScanState{
        public int Unchanged;
        // Only the UI thread changes this reference. A worker finishing early
        // cannot release the pixels out from under another reader.
        public Frame? Reading;
        public bool Running=>Reading!=null;
    }
    internal sealed class ScanBuffers{
        Frame? first,second;
        public void Clear(){ first=second=null; }
        // At most two readers. If they start in one tick they share one copy.
        // A slot stays read-only until the last reader's UI callback runs.
        public Frame Copy(Frame live,ScanState uia,ScanState ocr){
            bool busy=first!=null&&(first==uia.Reading||first==ocr.Reading);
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
        return CreateScanRequest(target,area,generation,live,ref shared,sourceSetting,targetSetting,signature);
    }

    public Live(bool hosted=false)
    {
        layer=new Layer(!hosted);
        InitializeLanguages();
        if(!hosted){InitializePointer();InitializeQuick();InitializeIndicator();}
        if(!hosted){SetupInteraction();tray.Visible=true;}
        tick.Tick+=(_,_)=>{try{UpdateFrame();}catch(Exception e){Reset();Status("Сбой "+e.Message);}};
        string warmSource=sourceSetting;
        new Thread(()=>{
            long w0=Diag.Ticks();
            try{nativeOcr.Warm(warmSource);}catch{}
            Diag.Event("warm",("what","ocr"),("ms",(Diag.Ticks()-w0)*1000.0/Stopwatch.Frequency));
        }){IsBackground=true,Priority=ThreadPriority.Normal,Name="LocalLensOcrWarm"}.Start();
        new Thread(()=>{
            long w0=Diag.Ticks();
            try{
                if(MemoryPressure.AllowPreload)lex.Warmup();
            }catch{}
            Diag.Event("warm",("what","model"),("ms",(Diag.Ticks()-w0)*1000.0/Stopwatch.Frequency));
        }){IsBackground=true,Priority=ThreadPriority.Normal,Name="LocalLensModelWarm"}.Start();
        if(hosted)StartHosted();else Status("Выключен");

    }

    void Status(string text){
        string s="LocalLens · "+text;
        if(s.Length>62)s=s[..62];
        if(tray.Text!=s)tray.Text=s;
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

    void NoteFrameChange(){
        uiaDirty=true;ocrDirty=true;
        uiaIdleStep=UiaIdleRescanMs;ocrIdleStep=OcrIdleRescanMs;
    }

    void Switch(){
        if(!layer.CaptureExcluded){
            Status("Windows не удалось исключить слой из захвата");
            return;
        }
        closing=tick.Enabled&&!closing;
        blinkAt=clock.ElapsedMilliseconds;
        if(closing){CancelReview(blinkAt,true);toggle.Text="Включить";RefreshIndicator();Diag.Event("toggle",("on",false));return;}
        tick.Enabled=true;
        toggle.Text=tick.Enabled?"Выключить":"Включить";
        tray.Icon=activeIcon;
        Reset();Status(tick.Enabled?"Поиск текста…":"Выключен");
        RefreshIndicator();
        Diag.Event("toggle",("on",true));
        RequestTick();                 // first capture/scan starts now, not after a timer wait
        if(useGpu)layer.Scene.Prepare();
    }

    void Reset(){
        CancelReview(clock.ElapsedMilliseconds,true);
        follower?.Dispose();
        scanBuffers.Clear();
        windowMotionUntil=lastContentFrame=0;captureInMotion=false;
        ocrState.Unchanged=uiaState.Unchanged=0;
        Pace(clock.ElapsedMilliseconds,true,false);
        tiles.Clear();
        generation++;                 // invalidates every in-flight scan / translation
        active.Clear();lost.Clear();
        pendingSign=null;
        ResetScrollAndSelection();
        ScrollRowsReset();
        layer.Dismiss();
        visibleDirty=true;
        NoteFrameChange();
        uiaNextAt=ocrNextAt=0;
        uiaForceAt=ocrForceAt=0;
        signature=0;
        sourceLanguage=(sourceSetting!="auto"&&string.Equals(sourceSetting,targetSetting,StringComparison.OrdinalIgnoreCase))?2:0;
        languageProbeAt=0;languageIssue=null;
        capture?.Dispose();capture=null;current=null;area=default;
        layer.ReleaseSurface();canvas=null;
        failure=null;retryAt=0;
        transQueue.Clear();scheduled.Clear();
    }

    WindowFollow? follower;
    long windowMotionUntil,lastContentFrame;
    bool captureInMotion;
    internal static bool HoldWindowPixels(long now,long until,long lastFrame,bool scroll,bool stable)=>
        stable&&!scroll&&now<until&&now-lastFrame<125;
    void FollowOrigin(IntPtr h){
        if(disposed||target!=h||area.IsEmpty||!tick.Enabled||Layer.GetForegroundWindow()!=h)return;
        var live=Layer.Area(h);
        if(!live.IsEmpty&&live.Size==area.Size){
            if(live.Location!=area.Location)windowMotionUntil=clock.ElapsedMilliseconds+42;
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

    void UpdateFrame(){
        long now=clock.ElapsedMilliseconds;
        long __ft0=Diag.Ticks();
        double blink=(now-blinkAt)/370d;
        if(closing&&blink>=1){tick.Stop();closing=false;Reset();Status("Выключен");tray.Icon=idleIcon;RefreshIndicator();return;}
        // Keep the blink smooth at ~20 fps without starving message pumping/scanning.
        if(now-blinkAt<420&&now-paintAt>=50)visibleDirty=true;

        var h=Layer.GetForegroundWindow();
        // Never scan ourselves: the tray menu or the overlay must not become the target.
        if(h==IntPtr.Zero||h==layer.Handle){SuspendFrame();return;}
        GetWindowThreadProcessId(h,out uint pid);
        if(pid==0||pid==(uint)Environment.ProcessId){SuspendFrame();return;}

        var a=Layer.Area(h);
        if(h!=target){Reset();target=h;}
        (follower??=new WindowFollow(FollowOrigin)).Bind(h);
        if(a.IsEmpty){SuspendFrame();return;}
        bool windowMoved=!area.IsEmpty&&a.Size==area.Size&&a.Location!=area.Location;
        var previousArea=area;
        bool resized=!area.IsEmpty&&a.Size!=area.Size;
        if(!Layer.IsWindowVisible(layer.Handle)){visibleDirty=true;NoteFrameChange();}
        else if(windowMoved)layer.MoveOnly(a.Location);
        area=a;
        // While DWM is moving the whole window, screen readback may still
        // show its previous position. Do not apply that displacement twice.
        // Keep pumping WinEvents and move the existing surface instead.
        if(windowMoved)windowMotionUntil=now+42;
        bool stableLayer=!resized&&active.Count!=0&&!closing&&now-blinkAt>=420&&!selectionDragging&&
            Layer.IsWindowVisible(layer.Handle)&&active.Exists(e=>e.Painted);
        bool localMotion=wheelDeltaAccum!=0||now<scrollActiveUntil||now<scrollRowsPriorityUntil;
        if(HoldWindowPixels(now,windowMotionUntil,lastContentFrame,localMotion,stableLayer)){
            if(visibleDirty)Render(now);
            return;
        }

        long __cap0=Diag.Ticks();
        if(capture==null||capture.Size!=a.Size||current==null){
            capture?.Dispose();capture=null;
            current=new Frame(a.Size,out capture);
        }
        long __capPre=Diag.Ticks();
        using(var g=Graphics.FromImage(capture))g.CopyFromScreen(a.Location,Point.Empty,a.Size,CopyPixelOperation.SourceCopy);
        long __capRaw=Diag.Ticks();
        if(stableLayer&&!localMotion&&CurrentOrigin(out var actual)&&actual!=a.Location){
            layer.MoveOnly(actual);
            captureInMotion=true;
            lastContentFrame=clock.ElapsedMilliseconds;
            windowMotionUntil=lastContentFrame+42;
            return;
        }
        captureInMotion=false;
        lastContentFrame=now;
        var f=current;
        if(resized)ResizeTracks(f,previousArea,a,now);
        long key=f.Signature();
        bool frameChanged=signature!=key;
        if(frameChanged){signature=key;NoteFrameChange();}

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
        int newlyHidden=0;
        long __tr0=Diag.Ticks();
        if(shiftDetected){
            ApplyScrollShift(f,probeShift,now);
        }else{
            for(int i=active.Count-1;i>=0;i--){
                var entry=active[i];
                if(Motion.Track(entry.Original,f,entry.Delta,entry.Velocity) is not Point shift){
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
                if(now-entry.LostAt>=TrackGraceMs){lost.RemoveAt(i);NoteFrameChange();continue;}
                if(Motion.Track(entry.Original,f,entry.Delta,entry.Velocity) is Point shift){
                    lost.RemoveAt(i);
                    entry.Hidden=false;entry.Misses=0;
                    if(shift!=entry.Delta){
                        Point step=new(shift.X-entry.Delta.X,shift.Y-entry.Delta.Y);
                        entry.Velocity=new Point(Math.Clamp(step.X,-600,600),Math.Clamp(step.Y,-600,600));
                        if(shift.X!=entry.Delta.X)entry.Source=Motion.ShiftX(entry.Original,shift.X);
                        entry.Delta=shift;entry.Offset=shift.Y;
                    }
                    active.Add(entry);visibleDirty=true;
                    Diag.Event("recover",("id",entry.Id));
                }else{
                    entry.Misses++;
                    if(now-entry.LostAt>=TrackGraceMs||entry.Misses>=8){
                        lost.RemoveAt(i);NoteFrameChange();
                        Diag.Event("lost",("id",entry.Id),("reason","track"));
                    }
                }
            }
            if(newlyHidden>=2){
                // Several lines moved or vanished at once: refresh the scene now.
                uiaDirty=true;ocrDirty=true;
                uiaNextAt=Math.Min(uiaNextAt,now);
                ocrNextAt=Math.Min(ocrNextAt,now+24);
            }
        }
        RestoreSign(f,now);
        ScrollRowsAfterMotion(f,h,a,now);
        ScrollRowsDeliver(f,now);
        if(now<scrollRowsPriorityUntil)scrolling=indicatorScrolling=true;
        bool inMotion=scrolling||windowMoved||resized||selectionDragging||now<windowMotionUntil;
        if(frameChanged||inMotion||newlyHidden>0){
            if(inMotion)reviewOnSettle=true;
            CancelReview(now);
        }
        if(!inMotion&&reviewOnSettle){reviewOnSettle=false;ocrDirty=true;}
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
        long __tr1=Diag.Ticks();

        // Failed translations are retried after a pause; the failure is cleared on target change.
        if(failure!=null && now>=retryAt){
            failure=null;retryAt=0;transQueue.Clear();scheduled.Clear();
        }
        bool needTranslation=failure==null&&!translating&&
            (transQueue.Count>0||active.Exists(e=>e.Translation==null&&e.Candidate==null&&now>=e.NextTryAt));
        if(needTranslation&&TranslationPairReady()){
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
        if(scrolling){
            // UIA rectangles come from the live tree while OCR works on its
            // snapshot, so during scroll we defer UIA until settle and keep only
            // a throttled OCR scan for lines entering the viewport.
            // Give the exposed strip a head start, but still scan the whole
            // window periodically and as soon as the motion settles.
            if(ocr.Checked&&sourceLanguage!=2&&(ocrDirty||now>=ocrForceAt)&&now>=ocrNextAt&&!ocrState.Running&&
               (now>=scrollRowsPriorityUntil||now>=scrollRowsFallbackAt)){
                scrollRowsFallbackAt=now+650;
                ocrDirty=false;ocrNextAt=now+160;ocrForceAt=now+ocrIdleStep;
                QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
            }
            if(!ocr.Checked)ocrDirty=false;
            uiaForceAt=now+uiaIdleStep;
        }else{
            if((uiaDirty||now>=uiaForceAt)&&now>=uiaNextAt&&!uiaState.Running){
                if(!uiaDirty)uiaIdleStep=Math.Min(UiaIdleMaxMs,uiaIdleStep*2);
                uiaDirty=false;uiaNextAt=now+(uiaState.Unchanged>=3&&active.Count>0?450:UiaMinGapMs);uiaForceAt=now+uiaIdleStep;
                QueueScan(uiaState,NextScan(f,ref tickSnapshot),false);
            }
            if(ocr.Checked){
                if(sourceLanguage==2){
                    // Muted park: the surface is already the target language, has a
                    // missing pack, or no translatable text was recognized. Keep OCR
                    // quiet and probe occasionally for a changed scene.
                    if(now>=languageProbeAt&&!ocrState.Running&&now>=ocrNextAt){
                        ocrDirty=false;ocrNextAt=now+350;
                        QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
                    }
                }else if((ocrDirty||now>=ocrForceAt)&&now>=ocrNextAt&&!ocrState.Running){
                    if(!ocrDirty)ocrIdleStep=Math.Min(OcrIdleMaxMs,ocrIdleStep*2);
                    ocrDirty=false;ocrNextAt=now+(ocrState.Unchanged>=3&&active.Count>0?130:OcrMinGapMs);ocrForceAt=now+ocrIdleStep;
                    QueueScan(ocrState,NextScan(f,ref tickSnapshot),true);
                }
            }else{ocrDirty=false;}
        }

        // Paint after scans and translation planning were kicked off, so worker
        // threads run in parallel with composition instead of waiting behind it.
        long __r0=Diag.Ticks();
        Pace(now,frameChanged||windowMoved||resized||scrolling||selectionDragging,
            visibleDirty||closing||now-blinkAt<420);
        Render(now);
        long __r1=Diag.Ticks();
        if(!scrolling&&!windowMoved&&!closing)RefineTypeface(now);
        CheckQuality(f,now,inMotion);

        if(Diag.FramesEnabled){
            double fq=Stopwatch.Frequency;
            int vis=0;foreach(var e in active)if(!e.Hidden)vis++;
            Diag.Event("frame",("cap",(__cap1-__cap0)*1000.0/fq),("raw",(__capRaw-__capPre)*1000.0/fq),("frm",(__cap1-__capRaw)*1000.0/fq),
                ("track",(__tr1-__tr0)*1000.0/fq),
                ("render",(__r1-__r0)*1000.0/fq),("total",(Diag.Ticks()-__ft0)*1000.0/fq),
                ("active",vis),("h",a.Height),("w",a.Width),("ax",a.X),("ay",a.Y),("cts",__capMid),
                ("sh",shiftDetected?probeShift:0),("sc",scrolling?1:0),("wm",windowMoved?1:0));
            Diag.Event("vis",("cts",__capMid),("items",string.Join(";",active.Select(e=>
                e.Id+":"+e.Source.Box.X+":"+(e.Source.Box.Y+e.Offset)+":"+e.Source.Box.Width+":"+e.Source.Box.Height+":"+(e.Translation!=null&&e.Painted?1:0)))),("n",active.Count));
        }

        RefreshIndicator();
        Status(failure??languageIssue??(active.Count>0?"Найдено · "+active.Count:
            (translating||uiaState.Running||ocrState.Running||transQueue.Count>0||scrolling)?"Поиск текста…":"Нет совпадений"));
    }

    void AdvanceEntryState(Entry entry,long now){
        // A newly exposed line can fit in the OCR strip before the button's
        // borders do. Recover the original margins without losing its identity.
        if(entry.RecheckRoom&&current!=null&&entry.RecoverRoom(current,now)){
            visibleDirty=true;
            Diag.Event("recovered_room",("id",entry.Id));
        }
        if(entry.Translation==null && lex.Translate(entry.Source.Text) is string tr){
            CompleteFirst(entry,tr,now);
            visibleDirty=true;Diag.Event("ready",("id",entry.Id),("via",lex.InDictionary(entry.Source.Text)?"dict":"cache"));
        }
        if(entry.Translation==null && entry.Candidate!=null){
            CompleteFirst(entry,entry.Candidate,now);
            visibleDirty=true;Diag.Event("ready",("id",entry.Id),("via","model"));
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
        if(e.IsUia||e.Original.Plane==null||flowBusy||pendingSign!=null||
            e.Original.Box.Width*e.Original.Box.Height>65000)return;
        var source=e.Original;
        var region=CurrentBox(e);
        var v=e.Velocity;
        region.Inflate(90+Math.Min(96,Math.Abs(v.X)),76+Math.Min(96,Math.Abs(v.Y)));
        region.Intersect(new Rectangle(0,0,frame.W,frame.H));
        if(region.Width<24||region.Height<24)return;
        var crop=new Frame(frame,region);
        var relative=new Point(e.Delta.X-region.X,e.Delta.Y-region.Y);
        int version=generation;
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
           Motion.Track(patch,frame,Point.Empty) is not Point shift)return;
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
    static bool Pending(Entry entry,long now,bool queued=false)=>entry.Translation==null&&entry.Preview==null&&
        (queued||entry.Attempts==0&&now-entry.DetectedAt<PendingHighlightMs);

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
        // Never start the graphics driver on the first frame of a new scan.
        if(!gpu.Active&&!active.Exists(e=>e.ShownLogged))return false;
        if(!gpu.Begin(layer.Handle,area.Size))return false;
        tiles.BeginFrame();
        foreach(var e in active){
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
        tiles.EndFrame();
        if(!CurrentOrigin(out var origin)){layer.Dismiss();gpu.Dispose();return true;}
        if(!layer.CommitScene(area.Size,origin,Effects.VeilColor))return false;
        foreach(var (e,ready) in shown){
            if(ready)e.ShownLogged=true;else e.PendingLogged=true;
            Diag.Event("shown",("id",e.Id),("ready",ready),("src",e.IsUia?"uia":"ocr"),
                ("x",e.Source.Box.X),("y",e.Source.Box.Y+e.Offset),("w",e.Source.Box.Width),("h",e.Source.Box.Height));
        }
        paintAt=now;visibleDirty=false;
        return true;
    }

    void Render(long now){
        // An already-Russian/Cyrillic source with no English labels must stay
        // completely untouched: no translation patch and no lingering veil.
        if(sourceLanguage==2&&active.Count==0){layer.Dismiss();visibleDirty=false;return;}
        if(!visibleDirty||area.IsEmpty)return;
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
        foreach(var e in active){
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
        tiles.EndFrame();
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
        paintAt=now;visibleDirty=false;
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

    int Accept(List<LabelPatch> patches,int version,bool isOcr,bool incoming=false){
        if(disposed||version!=generation)return 0;
        var f=current;
        if(f==null)return 0;
        int added=0;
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
            if(Motion.Track(p,f,Point.Empty) is not Point shift)continue;
            var cand=p.Box;cand.Offset(shift.X,shift.Y);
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
                            Velocity=t.Velocity,RecheckRoom=fuller&&p.Layout==default,RoomProbeOffset=shift.Y,
                            Translation=t.Translation,Preview=t.Preview,Candidate=t.Candidate,
                            Attempts=t.Attempts,NextTryAt=t.NextTryAt,Ready=t.Ready,
                            DetectedAt=t.DetectedAt,ShownLogged=t.ShownLogged,PendingLogged=t.PendingLogged,
                            Painted=t.Painted,LastMovedAt=t.LastMovedAt
                        };
                        visibleDirty=true;
                    }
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
            RemoveOverlaps(active,remove);
            // A fresh detection at this spot supersedes any hidden retry there.
            for(int k=lost.Count-1;k>=0;k--)
                if(CurrentBox(lost[k]).IntersectsWith(cand)){ Diag.Event("lost",("id",lost[k].Id),("reason","replaced")); lost.RemoveAt(k); }
            string? dict=lex.Translate(p.Text);
            bool dictHit=dict!=null&&lex.InDictionary(p.Text);
            var ne=new Entry(p,isOcr){
                Delta=shift,
                Source=Motion.ShiftX(p,shift.X),
                Offset=shift.Y,
                RecheckRoom=isOcr&&p.Layout==default&&p.Plane==null&&(incoming||indicatorScrolling),
                RoomProbeOffset=shift.Y,
                DetectedAt=now,
                // Only an unknown moving OCR fragment waits for confirmation.
                // Dictionary/cache hits, drafts and highlights paint immediately.
                NextTryAt=dict==null&&isOcr&&(incoming||indicatorScrolling)?now+95:0,
                Translation=dict,
                Preview=dict==null?lex.Draft(p.Text):null,
                Ready=dict!=null?now:0
            };
            active.Add(ne);
            Diag.Event("detect",("id",ne.Id),("src",incoming?"rows":isOcr?"ocr":"uia"),("th",Diag.Key(p.Text)),
                ("len",p.Text.Length),("x",cand.X),("y",cand.Y),("w",p.Box.Width),("h",p.Box.Height),
                ("dict",dictHit));
            if(Diag.TextEnabled)Diag.Event("text",("id",ne.Id),("text",p.Text));
            if(dict!=null)Diag.Event("ready",("id",ne.Id),("via",dictHit?"dict":"cache"));
            visibleDirty=true;added++;
        }
        // Dictionary hits and thin detection underlines must be visible in the
        // same message turn that accepted the scan, not after the next timer tick.
        if(!incoming&&added>0&&visibleDirty&&tick.Enabled&&!area.IsEmpty){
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
        int start=0;
        if(rebuilt.Count==0&&pending.Count>0){       // fastest single translation first
            rebuilt.Enqueue((new[]{pending[0]},version));
            queued.Add(pending[0]);
            start=1;
        }
        for(int i=start;i<pending.Count;i+=TranslationBatchSize){ // then batches of up to four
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
        }){IsBackground=true,Priority=ThreadPriority.AboveNormal,Name="LocalLensUia"};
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

    void RunOcr(ScanRequest req){
        nativeOcr.DemandScan();
        var worker=new Thread(()=>{
            long s0=Diag.Ticks();
            var patches=new List<LabelPatch>();string? error=null;
            bool muted=false;string? resolved=null,issue=null;
            try{
                var f=req.Snapshot??throw new InvalidOperationException("OCR scan without a snapshot");
                bool auto=string.Equals(req.Source,"auto",StringComparison.OrdinalIgnoreCase);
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
                    if(!muted&&issue==null&&resolved!=null&&read!=null)
                        patches=ExtractPatches(f,read,false,resolved);
                }
                Diag.Event("ocr_engine",("bilingual",bilingual),("native",native),("cyr",SourceLanguage.CountCyrillic(joined)),
                    ("lat",SourceLanguage.CountLatin(joined)),("src",req.Source),("resolved",resolved??""),("muted",muted));
                if(Diag.TextEnabled)Diag.Event("ocr_lines",("native",native),("texts",joined));
            }catch(Exception ex){error="OCR · "+ex.GetBaseException().Message;}
            finally{req.Snapshot=null;} // completed frames must not stay reachable from the UI callback
            Diag.Event("scan",("src","ocr"),("msg","done"),("n",patches.Count),("ms",(Diag.Ticks()-s0)*1000.0/Stopwatch.Frequency),("v",req.Version),("err",error),("muted",muted),("srcLang",resolved??""),("issue",issue??""));
            var result=new ScanResult(req,patches,error,muted,resolved,issue);
            Post(()=>FinishScan(ocrState,result,true));
        }){IsBackground=true,Priority=ThreadPriority.AboveNormal,Name="LocalLensOcr"};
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
                if(raw.Contains('0'))text=string.Join(" ",raw.Split(' ').Select(WindowsText.RepairInitialZero));
                bool englishColumn=text.Length<=12&&text.Any(c=>c>127)&&
                    nodes.Where(n=>Math.Abs(n.Box.Left-box.Left)<=Math.Max(6,box.Height)&&
                        SourceLanguage.CountLatin(n.Text)>=4&&SourceLanguage.CountCyrillic(n.Text)==0)
                    .Take(2).Count()==2;
                text=WindowsText.RepairEnglishLabel(text,englishColumn);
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
                if(room!=default)p=p with{Layout=room};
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
                    sourceLanguage=2;languageProbeAt=now+1200;
                    visibleDirty=true;
                    Render(now); // hides the layer when no English UIA labels remain
                }
            }else{
                string resolved=result.ResolvedSource??effectiveSource;
                if(!string.Equals(resolved,effectiveSource,StringComparison.OrdinalIgnoreCase)){
                    effectiveSource=resolved;
                    active.Clear();lost.Clear();transQueue.Clear();scheduled.Clear();
                    try{lex.Configure(effectiveSource,targetSetting);}catch{}
                    visibleDirty=true;
                }
                languageIssue=null;
                sourceLanguage=1;if(isOcr)languageProbeAt=now+1200;
                int added=Accept(result.Patches,result.Request.Version,isOcr);
                state.Unchanged=added>0?0:Math.Min(3,state.Unchanged+1);
            }
        }
    }

    protected override void Dispose(bool disposing){
        if(disposing)follower?.Dispose();
        if(disposing&&!disposed){
            disposed=true;
            generation++;
            tick.Stop();
            Reset();
            DisposePointer();
            DisposeIndicator();
            tick.Dispose();
            tray.Visible=false;tray.Dispose();DisposeInteraction();
            layer.Dispose();
            lex.Dispose();
            if(!ocrState.Running)DisposeEngine();
        }
        base.Dispose(disposing);
    }
}
