namespace LocalLens;

internal sealed partial class Live
{
    long busySceneUntil,resumeOcr,resumeUia;
    long cameraUntil, slowCaptureUntil, nextPlateSearch, cameraEpoch, lastSceneRead;
    static bool HudReadDue(long now,long last,bool tight)=>now-last>=(tight?4200L:2200L);

    // A continuous pan must not starve stationary UI. Never search for stale
    // lines or displace existing ones. Only add a few exact, unoccupied hits.
    void ReadStationaryHud(ScanResult result,Frame? scanned){
        if(scanned==null||current==null||result.Muted||result.Issue!=null||
           result.ResolvedSource!=effectiveSource||result.Patches.Count==0||!CurrentOrigin(out _))return;
        var verified=new List<LabelPatch>(2);
        foreach(var p in result.Patches){
            if(p.Micro||p.Plane!=null)continue;
            bool covered=false;
            foreach(var e in active){
                if(CurrentBox(e).IntersectsWith(p.Box)){covered=true;break;}
            }
            if(covered)continue;
            if(Motion.Follow(p,current,Point.Empty,0,0)!=Point.Empty)continue;
            verified.Add(p);
            if(verified.Count>=2)break;
        }
        if(verified.Count!=0)Accept(verified,result.Request.Version,true,scanned:scanned);
    }
    readonly List<(Entry Line,ulong Stamp)> seenPlates=new(4);
    readonly List<(Entry Line,Point Step)> plateSteps=new(4);
    long plateStepsFrame, plateFindFrame=long.MinValue;
    List<Rectangle>? plateFindCache;
    // Exact/scale failure is memoized per entry, motion frame and search inputs.
    // Never keyed by clock; a new frame, reset, stamp or changed source retries.
    struct PlateSearchMiss{
        public long Frame,Epoch;
        public LabelPatch? Original,Source;
        public PlateColumns? Columns;
        public ulong Stamp;
        public string? Language;
    }
    long plateMissEpoch;
    int slowTrackEvents;
    const int SlowTrackLimit=4;
    static PlateSearchMiss PlateMissFor(Entry line,ulong stamp,string? source,long frame,long epoch)=>
        new PlateSearchMiss{Frame=frame,Epoch=epoch,Original=line.Original,Source=line.Source,
            Columns=line.Columns,Stamp=stamp,Language=source};
    static bool PlateMissMatches(PlateSearchMiss miss,Entry line,ulong stamp,string? source,long frame,long epoch)=>
        miss.Frame!=0&&miss.Frame==frame&&miss.Epoch==epoch&&
        ReferenceEquals(miss.Original,line.Original)&&ReferenceEquals(miss.Source,line.Source)&&
        ReferenceEquals(miss.Columns,line.Columns)&&miss.Stamp==stamp&&
        string.Equals(miss.Language,source,StringComparison.Ordinal);
    void TrackSlow(string step,Entry line,long start,bool known,bool skipped){
        if(start==0||slowTrackEvents>=SlowTrackLimit)return;
        long elapsed=Diag.Ticks()-start;
        long frequency=System.Diagnostics.Stopwatch.Frequency;
        if(elapsed*40<frequency)return;
        slowTrackEvents++;
        Diag.Event("slow_track",("step",step),("id",line.Id),("ms",elapsed*1000.0/frequency),
            ("frame",motionFrameNumber),("known",known),("skip",skipped));
    }

    void InvalidatePlateFrame(){
        plateFindCache=null;
        plateFindFrame=long.MinValue;
        plateSteps.Clear();
        plateStepsFrame=motionFrameNumber;
    }
    List<Rectangle> PlateCandidates(Frame f){
        if(plateFindCache!=null&&plateFindFrame==motionFrameNumber)return plateFindCache;
        plateFindCache=PlateCaptions.Find(f);
        plateFindFrame=motionFrameNumber;
        return plateFindCache;
    }
    bool KnownPlate(Entry line,out ulong stamp){
        stamp=0;
        if(!line.Painted||line.Hidden||!line.Original.Micro||line.Translation==null)return false;
        for(int i=0;i<seenPlates.Count;i++){
            var plate=seenPlates[i];
            if(!ReferenceEquals(plate.Line,line))continue;
            stamp=line.RebasedStamp??plate.Stamp;
            return true;
        }
        return false;
    }
    void RememberPlateStep(Entry line,Point step){
        if(step.IsEmpty)return;
        if(plateStepsFrame!=motionFrameNumber){plateSteps.Clear();plateStepsFrame=motionFrameNumber;}
        plateSteps.Add((line,step));
    }
    static bool PlateVisible(Frame f,Rectangle r)=>
        r.Width>0&&r.Height>0&&r.Left>=1&&r.Top>=1&&r.Right<f.W&&r.Bottom<f.H;
    static bool PlateConfirmed(Frame f,LabelPatch p,ulong stamp,Point at){
        var r=p.Box;
        r.Offset(at);
        if(!PlateVisible(f,r)||PlateStamp(f,r)!=stamp)return false;
        return Motion.Follow(p,f,at,0,0)==at;
    }
    static Point? UniquePlateMove(Frame f,LabelPatch p,ulong stamp,IReadOnlyList<Rectangle> candidates){
        var old=p.Box;
        Rectangle only=default;
        int matches=0;
        for(int i=0;i<candidates.Count;i++){
            var box=candidates[i];
            if(box.Size!=old.Size||!PlateVisible(f,box))continue;
            if(PlateStamp(f,box)!=stamp)continue;
            if(++matches>1)return null;
            only=box;
        }
        if(matches!=1)return null;
        var delta=new Point(only.Left-old.Left,only.Top-old.Top);
        return Motion.Follow(p,f,delta,0,0)==delta?delta:null;
    }
    bool PlateStepOffscreen(Entry line,Frame f){
        if(plateStepsFrame!=motionFrameNumber||plateSteps.Count==0)return false;
        var box=line.Original.Box;
        box.Offset(line.Delta);
        for(int i=0;i<plateSteps.Count;i++){
            var (other,step)=plateSteps[i];
            if(ReferenceEquals(other,line)||step.IsEmpty)continue;
            var moved=box;
            moved.Offset(step);
            if(moved.Left<0||moved.Top<0||moved.Right>f.W||moved.Bottom>f.H)return true;
        }
        return false;
    }
    Point? TrackPlate(Entry line,Frame f,ulong stamp,Point? expectedStep,out bool skipped){
        skipped=false;
        var p=line.Original;
        var current=line.Delta;
        // Static identity (including a pinned header or menu item) wins first.
        if(Motion.Follow(p,f,current,0,0)==current)return current;
        if(expectedStep is Point step&&!step.IsEmpty){
            var at=new Point(current.X+step.X,current.Y+step.Y);
            if(at!=current&&PlateConfirmed(f,p,stamp,at))return at;
        }
        var velocity=line.Velocity;
        if(velocity.IsEmpty&&expectedStep is Point recent)velocity=recent;
        if(!velocity.IsEmpty){
            var forward=new Point(current.X+velocity.X,current.Y+velocity.Y);
            bool triedForward=expectedStep is Point e&&e.X==velocity.X&&e.Y==velocity.Y;
            if(!triedForward&&forward!=current&&PlateConfirmed(f,p,stamp,forward))return forward;
            var inverse=new Point(current.X-velocity.X,current.Y-velocity.Y);
            bool triedInverse=expectedStep is Point r&&r.X==-velocity.X&&r.Y==-velocity.Y;
            if(!triedInverse&&inverse!=current&&inverse!=forward&&PlateConfirmed(f,p,stamp,inverse))return inverse;
        }
        if(SearchPlateExactOrScaled(line,f,stamp) is Point move)return move;
        if(PlateStepOffscreen(line,f)){skipped=true;return null;}
        return null;
    }
    // Full-frame exact stamp and rescaled column fits only. The negative result
    // is reusable for this entry on the same captured frame; ReturnPlates uses it
    // too. Any new frame/reset or changed patch, stamp or language retries.
    Point? SearchPlateExactOrScaled(Entry line,Frame f,ulong stamp){
        long frame=motionFrameNumber;
        if(PlateMissMatches(line.PlateMiss,line,stamp,effectiveSource,frame,plateMissEpoch))return null;
        var found=UniquePlateMove(f,line.Original,stamp,PlateCandidates(f));
        bool occupied=false;
        if(found is null)found=RefitPlate(line,f,out occupied);
        // An overlapping label might be removed later in the same pass.
        line.PlateMiss=found is null&&!occupied
            ?PlateMissFor(line,stamp,effectiveSource,frame,plateMissEpoch)
            :default;
        return found;
    }
    bool PaintedTranslation()=>active.Exists(e=>!e.Hidden&&e.Painted&&e.Translation!=null);
    static bool CameraOcrHold(bool game,bool painted,bool scrolling,long now,long cameraUntil)=>
        game&&painted&&!scrolling&&now<cameraUntil;
    bool OcrHeldByCamera(long now,bool scrolling)=>
        gameSurface&&!scrolling&&now<cameraUntil&&
        CameraOcrHold(gameSurface,PaintedTranslation(),scrolling,now,cameraUntil);
    // An ordinary OCR result is stale when a confirmed painted camera move
    // happened since its snapshot, or while a newer capture is already waiting
    // during live camera motion. Plate probes and UIA keep their own paths.
    static bool DropStaleOcr(bool isOcr,bool plateRead,bool cameraHold,bool movedSinceScan,
        bool signatureMismatch,bool captureReady)=>
        isOcr&&!plateRead&&(movedSinceScan||cameraHold&&(signatureMismatch||captureReady));

    const long OcrSlowMs=300;
    static bool OcrReadSlow(long elapsedMs,bool captureSlow)=>captureSlow||elapsedMs>=OcrSlowMs;
    static bool OcrSheetRead(bool plateRead,bool hudRead)=>plateRead||hudRead;
    static int OcrFollowupDelay(bool sheet,int unchanged,bool game,bool plates,bool blank,bool slow,bool animatedText)=>
        sheet?0:SceneDelay(unchanged,game,plates,blank,slow,animatedText);
    static int NextUiaEmpty(int empty,bool valid,bool muted,bool hasPatches,bool hasUiaLabels)=>
        valid&&!muted&&hasPatches&&hasUiaLabels?0:Math.Min(3,empty+1);
    // Continuous animation keeps the paced schedule; an isolated change after
    // a quiet moment is a genuine new scene/menu change and must scan now.
    static bool AnimatedChange(bool game,long now,long lastChange,long busyUntil)=>
        now-lastChange<250&&(!game||now<busyUntil);
    static bool ScanChangeIsolated(bool game,long now,long lastChange,long busyUntil)=>
        !AnimatedChange(game,now,lastChange,busyUntil);
    static long OcrQueueGap(int unchanged,bool animatedStable,int activeCount)=>
        animatedStable?(unchanged>=2?1250:unchanged>=1?800:420):
        (unchanged>=3&&activeCount>0?130:OcrMinGapMs);

    // Repeated frame changes in a 3D scene need tracking, not a series
    // of high-priority UI trees and full OCR passes. Back off from the
    // FINISH of the worker, including a stale/empty accessibility scan.
    static int RecheckDelay(bool isOcr,int empty,bool slow,bool camera,bool uiaVisible,bool tight=false){
        if(!isOcr)return empty>=2&&!uiaVisible?(tight?9000:6000):0;
        if(empty<=0)return 0;
        int delay=empty>=2?(camera?1800:slow?1500:1000):(camera?800:slow?650:450);
        if(tight)delay+=100;
        return delay;
    }
    static int DesktopRecheckDelay(bool isOcr,int empty,bool slow,bool camera,bool uiaVisible,bool tight=false){
        if(!isOcr)return empty>=2&&!uiaVisible?(tight?3000:1600):0;
        if(tight&&empty>=2)return camera?680:slow?400:185;
        if(empty<2)return 0;
        return camera?410:slow?250:0;
    }
    bool WaitingForGameText()=>gameSurface&&translating&&active.Count>0&&(lex.Cold||!PaintedTranslation());
    void PaceScanner(ScanState state,ScanResult result,bool isOcr){
        if(result.Request.Version!=generation||target!=result.Request.H||result.Error!=null||
           result.Issue!=null||closing)return;
        long now=clock.ElapsedMilliseconds;
        if(state.Urgent)return;
        // Keep document/desktop timings and actual wheel input independent
        // of the longer delays for animated game backgrounds.
        if(!gameSurface||now-wheelLastAt<480){
            if(!active.Exists(e=>e.Painted&&!e.Hidden)){
                if(!isOcr&&state.Empty>=2&&MemoryPressure.Low)
                    uiaNextAt=Math.Max(uiaNextAt,now+1200);
                return;
            }
            int ms=DesktopRecheckDelay(isOcr,isOcr?state.Unchanged:state.Empty,now<slowCaptureUntil,
                now<cameraUntil,!isOcr&&active.Exists(e=>e.IsUia),MemoryPressure.Low);
            if(isOcr)ocrNextAt=Math.Max(ocrNextAt,now+ms);
            else uiaNextAt=Math.Max(uiaNextAt,now+ms);
            return;
        }
        if(!isOcr){
            int ms=RecheckDelay(false,state.Empty,now<slowCaptureUntil,now<cameraUntil,
                active.Exists(e=>e.IsUia&&!e.Hidden),MemoryPressure.Low);
            if(ms>0)uiaNextAt=Math.Max(uiaNextAt,now+ms);
            return;
        }
        // The first confirmation after a small plate/HUD sheet stays prompt.
        if(OcrSheetRead(result.Request.PlateRead,result.Request.HudRead))return;
        bool slow=OcrReadSlow(now-lastSceneRead,now<slowCaptureUntil);
        // Keep the first confirmation scan. Limit subsequent full reads while
        // the first real translation is in flight. Pixel tracking and wheel
        // strip scans use independent schedules.
        if(!result.Request.StationaryProbe&&WaitingForGameText()&&now-wheelLastAt>=480)
            ocrNextAt=Math.Max(ocrNextAt,now+(MemoryPressure.Low?650:400));
        if(!PaintedTranslation())return;
        int delay=RecheckDelay(true,state.Unchanged,slow,now<cameraUntil,
            active.Exists(e=>e.IsUia),MemoryPressure.Low);
        if(delay>0)ocrNextAt=Math.Max(ocrNextAt,now+delay);
    }

    // Only the four most recent game nameplates. Reuse an answer when
    // the whole image of the word returns, never by position or name alone.
    static ulong PlateStamp(Frame f,Rectangle r){
        ulong h=14695981039346656037UL;
        for(int y=r.Top;y<r.Bottom;y++)for(int x=r.Left;x<r.Right;x++)
            h=unchecked((h^(uint)f.At(x,y))*1099511628211UL);
        return h;
    }
    void RememberPlate(Entry e,Frame f,Rectangle b){
        if(e.Translation==null||!e.Original.Micro||b.Height is <7 or >13||
            b.Width>254||b.Left<1||b.Top<1||b.Right>=f.W||b.Bottom>=f.H||
            PlateCaptions.Translate(e.Original.Text)==null)return;
        var hash=PlateStamp(f,b);
        e.Columns=PlateColumns.Read(f,b);e.RebasedStamp=null;
        seenPlates.RemoveAll(p=>p.Stamp==hash);
        if(seenPlates.Count>=4)seenPlates.RemoveAt(0);
        seenPlates.Add((e,hash));
    }

    // A word often leaves the viewport for one camera turn. Use a short
    // window of actual frame changes, never wheel guesses or a polling timer.
    bool firstPlateWait,firstHudChecked;
    static bool FirstHudRecheck(long imageAge,int ready,bool eligible)=>
        eligible&&imageAge>=24&&ready is >=1 and <=8;
    long firstPlateWaitSince,firstPlateMinSeq;
    const long FirstPlateWaitMs=65;
    static bool FirstPlateDeferred(bool firstOnly,bool game,bool canRead,bool changing)=>
        firstOnly&&game&&canRead&&changing;
    static bool FirstPlateFrameFresh(int path,long requestSeq,long minSeq)=>
        path==0||path is 1 or 2&&requestSeq>minSeq;
    static bool FirstPlateTimedOut(long now,long since)=>now-since>=FirstPlateWaitMs;
    // Re-anchor provisional nameplates to the fresh frame with the same exact
    // unique-plate bitmap match FirstPlate uses, before ordinary tracking.
    void ValidateFirstPlateFrame(Frame f,long now){
        foreach(var e in active){
            if(e.Painted||!e.Original.Micro||e.Hidden)continue;
            if(Motion.Follow(e.Original,f,e.Delta,0,0)==e.Delta)continue;
            ulong stamp=0;bool known=false;
            foreach(var p in seenPlates)
                if(ReferenceEquals(p.Line,e)){stamp=e.RebasedStamp??p.Stamp;known=true;break;}
            if(!known||UniquePlateMove(f,e.Original,stamp,PlateCandidates(f)) is not Point move||
               move==e.Delta)continue;
            var step=new Point(move.X-e.Delta.X,move.Y-e.Delta.Y);
            e.Velocity=new Point(Math.Clamp(step.X,-600,600),Math.Clamp(step.Y,-600,600));
            e.LastVerifiedStep=e.Velocity;
            if(move.X!=e.Delta.X)e.Source=Motion.ShiftX(e.Original,move.X);
            e.Delta=move;e.Offset=move.Y;e.LastMovedAt=now;
            visibleDirty=true;
        }
    }

    long sceneChangedAt, lastFollowRead;
    static bool FollowDue(Point delta,long since,int interval)=>
        (Math.Abs(delta.X)>=32||Math.Abs(delta.Y)>=32)&&since>=Math.Max(InteractiveMs,interval);
    bool FollowCamera(Rectangle bounds,long ticks){
        if(latest==null||plateSteps.Count==0)return false;
        long elapsed=(ticks-lastFollowRead)*1000/System.Diagnostics.Stopwatch.Frequency;
        foreach(var (_,step) in plateSteps){
            if(!FollowDue(step,elapsed,tick.Interval))continue;
            if(!latest.FollowPresent(bounds,ticks))return false;
            lastFollowRead=ticks;
            return true;
        }
        return false;
    }
    // When all moving captions are lost together there may be no
    // velocity left on this tick. Count only newly lost lines so an
    // occlusion cannot keep the capture worker running on its own.
    static bool FollowLostInk(int newlyHidden,bool moving,long now,long until)=>
        newlyHidden>=2&&(moving||now<until);
    // A real, measured jump on two axes can leave the next desktop
    // already queued. Use the same single-slot reader as map panning.
    bool FollowGameInk(Rectangle bounds,long ticks,bool primed,int hidden){
        if(!gameSurface||latest==null||indicatorScrolling)return false;
        long elapsed=(ticks-lastFollowRead)*1000/System.Diagnostics.Stopwatch.Frequency;
        if(elapsed<Math.Max(InteractiveMs,tick.Interval))return false;
        if(!primed&&!inkCameraStep&&
           !FollowLostInk(hidden,motionHasVelocity,motionCurrentAt,cameraUntil))return false;
        if(!latest.FollowPresent(bounds,ticks))return false;
        lastFollowRead=ticks;
        return true;
    }
    bool PlateOutside(long now){
        foreach(var p in seenPlates)
            if(p.Line.Hidden&&now-p.Line.LostAt<2200)return true;
        return false;
    }
    bool BetweenPlates(long now)=>seenPlates.Count!=0&&now-sceneChangedAt<285&&PlateOutside(now);
    // The camera can move by several screenfuls during the first OCR read.
    // Reacquire only the very same bitmap. Keep absent words out of active,
    // with the same four-entry limit as previously displayed plates.
    Point? FirstPlate(Frame live,Frame scan,LabelPatch p,long now){
        if(!PlateVisible(scan,p.Box)||PlateCaptions.Translate(p.Text) is not string title)return null;
        ulong stamp=PlateStamp(scan,p.Box);
        if(PlateConfirmed(live,p,stamp,Point.Empty))return Point.Empty;
        if(UniquePlateMove(live,p,stamp,PlateCandidates(live)) is Point delta)return delta;
        if(seenPlates.Count<4&&!seenPlates.Exists(item=>item.Stamp==stamp)){
            var line=new Entry(p,true){Hidden=true,LostAt=now,DetectedAt=now,Ready=now,
                Translation=lex.Translate(p.Text)??ShortPlate(p.Text,title)};
            RememberPlate(line,scan,p.Box);
            Diag.Event("plate_wait",("id",line.Id));
        }
        return null;
    }
    static string ShortPlate(string source,string translated)=>translated.Length>source.Length+3?
        translated.Replace(" остановка "," ост. ").Replace(" станция "," ст. "):translated;
    bool pendingPlateCheck;
    static bool CheckReturningPlate(bool changed,bool verifiedMotion,long now,long next,ref bool pending){
        // A step can land inside the scan cooldown and then stay still.
        // Confirm on this tick if a sibling moved. Otherwise remember the
        // change until the first eligible tick, even on an identical frame.
        pending|=changed;
        if(!verifiedMotion&&(!pending||now<next))return false;
        pending=false;
        return true;
    }

    void ReturnPlates(Frame f,long now,bool changed,bool verifiedMotion){
        if(seenPlates.Count==0||closing||selectionDragging||!ReadPictures||
            effectiveSource!="en"||targetSetting!="ru")return;
        bool missing=false;
        foreach(var p in seenPlates)
            if(p.Line.Hidden&&now-p.Line.LostAt<12000){missing=true;break;}
        if(!missing){pendingPlateCheck=false;return;}
        if(!CheckReturningPlate(changed,verifiedMotion,now,nextPlateSearch,ref pendingPlateCheck))return;
        nextPlateSearch=now+(PlateOutside(now)?16:50);
        foreach(var (e,stamp) in seenPlates){
            if(!e.Hidden||now-e.LostAt>=12000)continue;
            long __find=Diag.FramesEnabled?Diag.Ticks():0;
            var found=SearchPlateExactOrScaled(e,f,e.RebasedStamp??stamp);
            TrackSlow("return",e,__find,true,false);
            if(found is not Point delta)continue;
            var rect=e.Original.Box;rect.Offset(delta);
            if(active.Exists(line=>CurrentBox(line).IntersectsWith(rect)))continue;
            lost.Remove(e);
            RecoverLine(e,delta,now);
            e.Velocity=Point.Empty;
            active.Add(e);
            visibleDirty=true;
            if(!e.ShownLogged){
                Diag.Event("detect",("id",e.Id),("src","ocr"),("th",Diag.Key(e.Original.Text)),
                    ("len",e.Original.Text.Length),("x",rect.X),("y",rect.Y),("w",rect.Width),("h",rect.Height),("dict",false));
                Diag.Event("ready",("id",e.Id),("via","plate"));
            }
            Diag.Event("plate_return",("id",e.Id));
        }
    }

    // Only a verified move of an already translated label may spend the
    // next timer interval early. The worker is demand-driven and a no-update
    // reply can never enqueue another request. Respect low refresh rates.
    static bool CameraDue(int path,bool moved,bool interrupted,long elapsed,int interval)=>
        path==DesktopReader.Fresh && moved && !interrupted && elapsed>=Math.Max(InteractiveMs,interval);

    internal static void VerifyCameraPacing(Action<bool,string> require){
        CheckPlateColumns(require);
        require(FirstHudRecheck(24,5,true)&&!FirstHudRecheck(23,5,true)&&
            !FirstHudRecheck(120,1,false)&&!FirstHudRecheck(120,0,true)&&!FirstHudRecheck(120,9,true),
            "only a slow first batch of tracked game ink needs one pose recheck");
        require(FirstPlateDeferred(true,true,true,true)&&
            !FirstPlateDeferred(false,true,true,true)&&
            !FirstPlateDeferred(true,false,true,true)&&
            !FirstPlateDeferred(true,true,false,true)&&
            !FirstPlateDeferred(true,true,true,false),
            "first plate cold paint yields only to a changing game map with a usable capture path with nothing else visible");
        require(FirstPlateFrameFresh(0,4,8)&&FirstPlateFrameFresh(1,9,8)&&
            !FirstPlateFrameFresh(1,8,8)&&!FirstPlateFrameFresh(2,7,8)&&
            FirstPlateFrameFresh(2,9,8),
            "fresh first-plate validation needs a synchronous capture or a post-accept async sample");
        require(!FirstPlateTimedOut(FirstPlateWaitMs-1,0)&&
            FirstPlateTimedOut(FirstPlateWaitMs,0)&&
            !FirstPlateTimedOut(140,100)&&FirstPlateTimedOut(165,100),
            "first-plate validation wait is bounded independently of cold priming");
        require(!FollowDue(new Point(4,4),60,15)&&!FollowDue(new Point(-64,0),10,15)&&
            !FollowDue(new Point(64,0),16,33)&&FollowDue(new Point(0,-32),36,33)&&
            FollowDue(new Point(-64,0),20,15),"only a large measured step can overlap a read within display cadence");
        require(FollowLostInk(3,false,112,185)&&FollowLostInk(2,true,205,185)&&
            !FollowLostInk(1,false,122,185)&&!FollowLostInk(0,false,130,185)&&
            !FollowLostInk(2,false,185,185),
            "one follow-up capture for simultaneous caption loss during recent camera movement");
        require(!HudReadDue(2200,1,false)&&HudReadDue(2201,1,false)&&
            !HudReadDue(4000,1,true)&&HudReadDue(4201,1,true),"stationary HUD probes during camera motion stay bounded");
        require(CameraDue(1,true,false,16,15)&&!CameraDue(1,true,false,14,15)&&
            !CameraDue(1,true,false,18,33)&&!CameraDue(1,false,false,70,15)&&
            !CameraDue(2,true,false,21,15)&&!CameraDue(0,true,false,21,15)&&
            !CameraDue(1,true,true,22,15),"a confirmed camera move may use a spent timer interval once");
        require(CameraOcrHold(true,true,false,100,200)&&!CameraOcrHold(true,true,false,200,200)&&
            !CameraOcrHold(true,false,false,100,200)&&!CameraOcrHold(false,true,false,100,200)&&
            !CameraOcrHold(true,true,true,100,200),
            "camera OCR hold requires a game, a painted translation and active non-scroll motion");
        require(DropStaleOcr(true,false,false,true,false,false)&&
            DropStaleOcr(true,false,true,false,true,false)&&
            DropStaleOcr(true,false,true,false,false,true)&&
            !DropStaleOcr(true,true,true,true,true,true)&&
            !DropStaleOcr(false,false,true,true,true,true)&&
            !DropStaleOcr(true,false,true,false,false,false)&&
            !DropStaleOcr(true,false,false,false,true,true),
            "stale ordinary OCR drops on camera motion or waiting capture, never plate/UIA or a settled HUD");
        bool retry=false;
        require(!CheckReturningPlate(true,false,130,150,ref retry)&&retry&&
            CheckReturningPlate(false,false,152,150,ref retry)&&!retry&&
            !CheckReturningPlate(false,false,222,210,ref retry)&&
            CheckReturningPlate(true,true,236,255,ref retry)&&!retry,
            "returning plate inside cooldown survives a stationary frame, verified sibling step takes priority");
        require(!LargeRaster(3,1400000,false)&&!LargeRaster(4,640000,false)&&
            !LargeRaster(4,1400000,true)&&LargeRaster(4,1400000,false),
            "large raster acceleration needs sustained latency and yields to real wheel input");
        require(!WantDesktop(null,false,false,false,false)&&!WantDesktop(null,false,true,false,true)&&
            WantDesktop(null,false,true,false,false)&&WantDesktop(null,true,false,false,false)&&
            WantDesktop(null,false,false,true,false)&&!WantDesktop("0",true,true,true,true),
            "keep synchronous document scroll, select desktop for game camera and allow fallback");
        var original=new Rectangle(16,28,800,540);
        require(PlateEligible(new ScanRequest{Area=original})&&
            !PlateEligible(new ScanRequest{Area=original,Target="fr"})&&
            !PlateEligible(new ScanRequest{Area=original,Source="ru"})&&
            !PlateEligible(new ScanRequest{Area=new Rectangle(0,0,1800,920)}),
            "single-sheet probe only for small English-to-Russian scenes");
        require(!DesktopReader.Expired(25,original,original)&&DesktopReader.Expired(80,original,original)&&
            DesktopReader.Expired(2,original,new Rectangle(17,28,800,540)),
            "stalled desktop read or changed origin must not paint");
        require(RecheckDelay(true,0,true,true,true,true)==0&&RecheckDelay(true,3,true,true,false,true)>=600&&
            RecheckDelay(false,3,true,true,true,true)==0,"memory pressure backs off duplicate game scans only");
        require(RecheckDelay(false,1,true,true,false)==0&&RecheckDelay(true,0,true,true,true)==0,
            "no delay on first scans or after a new line");
        require(RecheckDelay(false,3,true,false,true)==0&&RecheckDelay(false,2,false,true,false)>=6000&&
            RecheckDelay(false,2,false,false,false,true)>=9000,
            "empty UIA strongly backs off only after two empty probes without UIA labels");
        require(RecheckDelay(true,3,false,false,false)>=900&&RecheckDelay(true,2,true,true,false)>=350&&
            RecheckDelay(true,1,false,false,false)>0&&
            RecheckDelay(true,2,false,false,false)>RecheckDelay(true,1,false,false,false)&&
            RecheckDelay(true,2,true,false,false)>RecheckDelay(true,2,false,false,false)&&
            RecheckDelay(true,2,false,true,false)>RecheckDelay(true,2,false,false,false),
            "second and later no-op OCR backs off, more when slow or under a moving camera");
        require(!OcrReadSlow(OcrSlowMs-1,false)&&OcrReadSlow(OcrSlowMs-1,true)&&
            OcrReadSlow(OcrSlowMs,false)&&OcrSheetRead(true,false)&&OcrSheetRead(false,true)&&
            !OcrSheetRead(false,false),
            "slow previous OCR and small plate/HUD sheets are classified explicitly");
        require(AnimatedChange(true,1000,960,1450)&&!AnimatedChange(true,1500,960,1450)&&
            !AnimatedChange(true,1400,960,1450)&&
            AnimatedChange(false,1200,1000,0)&&!AnimatedChange(false,1300,1000,0)&&
            ScanChangeIsolated(true,1500,960,1450)&&!ScanChangeIsolated(true,1000,960,1450),
            "only continuous animation keeps pacing; an isolated still-menu change is new-scene immediate");
        require(OcrQueueGap(2,true,1)>OcrQueueGap(1,true,1)&&OcrQueueGap(1,true,1)>OcrQueueGap(0,true,1)&&
            OcrQueueGap(0,true,1)>OcrQueueGap(0,false,1)&&OcrQueueGap(3,false,1)==130&&
            OcrQueueGap(0,false,0)==OcrMinGapMs,
            "animated game text keeps a bounded minimum scan gap without changing ordinary cadence");
        require(OcrFollowupDelay(true,2,true,false,true,true,true)==0&&
            OcrFollowupDelay(false,2,true,false,true,true,true)>2000,
            "small plate/HUD confirmation stays immediate while normal follow-up backs off");
        require(NextUiaEmpty(2,false,false,true,false)==3&&
            NextUiaEmpty(2,false,false,true,true)==3&&
            NextUiaEmpty(2,true,false,true,false)==3&&
            NextUiaEmpty(2,true,true,true,true)==3&&
            NextUiaEmpty(2,true,false,true,true)==0&&
            NextUiaEmpty(2,true,false,false,true)==3,
            "rejected, muted or unlabeled UIA probes never reset the two-empty no-op streak");

        using var bitmap=new Bitmap(240,90);
        var frame=new Frame(bitmap);
        const int plateBg=0x202020, plateFg=0xf0f0f0;
        var plateBox=new Rectangle(16,20,47,9);
        var plateMask=new List<(int X,int Y,int Background)>();
        var plateSamples=new List<(int X,int Y,int Value)>();
        for(int n=0;n<6;n++){
            int left=plateBox.Left+8*n;
            for(int x=left;x<left+5;x++)
                for(int y=plateBox.Top;y<plateBox.Bottom;y++)
                    if(x==left||y==plateBox.Top||y==plateBox.Bottom-1||x==left+4&&y<plateBox.Top+5)
                        plateMask.Add((x,y,plateBg));
            plateSamples.Add((left,plateBox.Top+4,plateFg));
            plateSamples.Add((left+3,plateBox.Top,plateFg));
            plateSamples.Add((left,plateBox.Top-2,plateBg));
        }
        var patch=new LabelPatch(plateBox,"Test label",
            Color.FromArgb(unchecked((int)0xff000000)|plateFg),plateMask.ToArray(),plateSamples.ToArray());
        void DrawPlate(Point at){
            foreach(var m in patch.Mask)frame.Pixels[(m.Y+at.Y)*frame.W+m.X+at.X]=plateFg;
        }
        Rectangle PlateBoxAt(Point at){var r=plateBox;r.Offset(at);return r;}
        Array.Fill(frame.Pixels,plateBg);
        var move=new Point(70,24);
        DrawPlate(move);
        var stamp=PlateStamp(frame,PlateBoxAt(move));
        require(UniquePlateMove(frame,patch,stamp,new[]{PlateBoxAt(move)})==move,
            "unique plate rectangle is confirmed by stamp, bounds and pixels");
        require(UniquePlateMove(frame,patch,stamp,new[]{PlateBoxAt(move),PlateBoxAt(move)})==null,
            "duplicate candidate rectangles are ambiguous");
        var wrongSize=PlateBoxAt(move);wrongSize.Width--;
        require(UniquePlateMove(frame,patch,stamp,new[]{wrongSize})==null,
            "plate rectangle must keep the original size");
        var second=new Point(150,24);
        DrawPlate(second);
        require(UniquePlateMove(frame,patch,stamp,new[]{PlateBoxAt(move),PlateBoxAt(second)})==null,
            "two identical plate captions are ambiguous");
        Array.Fill(frame.Pixels,plateBg);DrawPlate(move);
        frame.Pixels[(PlateBoxAt(move).Top+2)*frame.W+PlateBoxAt(move).Left+2]^=0xffffff;
        require(UniquePlateMove(frame,patch,stamp,new[]{PlateBoxAt(move)})==null,
            "changed plate pixels cannot reuse the remembered stamp");
        Array.Fill(frame.Pixels,plateBg);
        var clippedDelta=new Point(-plateBox.Left,0);
        DrawPlate(clippedDelta);
        var clipped=PlateBoxAt(clippedDelta);
        var clippedStamp=PlateStamp(frame,clipped);
        require(!PlateVisible(frame,clipped)&&UniquePlateMove(frame,patch,clippedStamp,new[]{clipped})==null,
            "clipped plate geometry at the frame edge is rejected");
        Array.Fill(frame.Pixels,plateBg);DrawPlate(move);
        require(PlateConfirmed(frame,patch,stamp,move)&&!PlateConfirmed(frame,patch,stamp,new Point(move.X+1,move.Y)),
            "plate hypothesis needs full rectangle confirmation");
        var memoLine=new Entry(patch,true);
        var memo=PlateMissFor(memoLine,stamp,"en",7,3);
        require(PlateMissMatches(memo,memoLine,stamp,"en",7,3)&&
            !PlateMissMatches(default,memoLine,stamp,"en",7,3)&&
            !PlateMissMatches(memo,memoLine,stamp,"en",8,3)&&
            !PlateMissMatches(memo,memoLine,stamp,"en",0,3)&&
            !PlateMissMatches(memo,memoLine,stamp,"de",7,3)&&
            !PlateMissMatches(memo,memoLine,stamp+1,"en",7,3)&&
            !PlateMissMatches(memo,memoLine,stamp,"en",7,4),
            "negative plate exact/scale memo is keyed by frame, epoch, stamp, language and patch, never clock");
        memoLine.Source=patch with{Box=new Rectangle(plateBox.X+1,plateBox.Y,plateBox.Width,plateBox.Height)};
        require(!PlateMissMatches(memo,memoLine,stamp,"en",7,3),
            "changed plate source patch invalidates the negative exact/scale memo");
        memoLine=new Entry(patch,true);
        memo=PlateMissFor(memoLine,stamp,"en",7,3);
        memoLine.Original=patch with{Box=new Rectangle(plateBox.X,plateBox.Y+1,plateBox.Width,plateBox.Height)};
        require(!PlateMissMatches(memo,memoLine,stamp,"en",7,3),
            "changed original plate invalidates the negative exact/scale memo");
    }
}
