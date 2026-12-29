namespace LocalLens;

internal sealed partial class Live
{
    // At low memory let a small, unknown map fragment survive a couple of
    // real frames before allocating a model for noise. Drafts remain live.
    static bool IsSmallFragment(LabelPatch patch)=>patch.Plane==null&&
        patch.Box is {Height:<=26,Width:<=96}&&patch.Text.Length<=7;

    bool CheapFragment(Entry e,long now)=>!e.IsUia&&!e.Painted&&e.Translation==null&&
        e.Candidate==null&&e.Preview==null&&e.Attempts==0&&now<e.NextTryAt&&
        seenPlates.Count>0&&IsSmallFragment(e.Original);

    // On cold activation avoid initializing Windows accessibility and
    // WinRT OCR together for an image surface. Release immediately on the
    // first OCR completion or a real wheel event, even when OCR found nothing.
    long firstGameTreeAt,emptyGameTreeUntil;
    static bool SkipEmptyGameTree(bool game,long now,long until,long wheelAge,int empty,bool accessible)=>
        game&&now<until&&wheelAge>=480&&empty>=2&&!accessible;
    internal static bool FirstTreeWait(long now,long deadline,long read,bool running,long wheelAge,bool muted)=>
        now<deadline&&wheelAge>=480&&!muted&&(read==0||running);

    static int SceneDelay(int unchanged,bool game,bool plates,bool blank=false,bool slow=false,bool animatedText=false){
        int delay;
        if(!game)return plates?(unchanged>=2?1150:720):420;
        if(animatedText){
            // Stable visible translations over a moving game scene: repeated
            // blanks and no-op full reads must not run on every animation.
            delay=unchanged>=2?(blank?2200:1900):
                unchanged>=1?(blank?1400:1100):
                (blank?1000:800);
        }else{
            delay=unchanged>=2?(blank?1500:1250):
                unchanged>=1?(blank?900:650):
                plates?720:420;
        }
        if(slow)delay+=300;
        return delay;
    }

    bool JustLostPlate(long now){
        foreach(var p in seenPlates)
            if(p.Line.Hidden&&p.Line.LostAt==now)return true;
        return false;
    }

    Point? RecoverMotionCandidate(Entry e,Frame f,bool changed,long now){
        if(PinnedInk(e,f))return e.Delta;
        if(CheapFragment(e,now))return Motion.Follow(e.Original,f,e.Delta,0,0);
        // Off-screen plates have a dedicated whole-word re-entry check in
        // ReturnPlates. Don't probe several wide squares per hidden label.
        if(e.Original.Micro&&seenPlates.Count!=0)
            foreach(var p in seenPlates)
                if(ReferenceEquals(p.Line,e))
                    return Motion.Follow(e.Original,f,e.Delta,e.Velocity.X,e.Velocity.Y);
        // A second fast camera change can move an occluded marker beyond
        // the local search. Reuse this tick's index during the normal grace
        // interval instead of waiting for another full OCR.
        if(changed&&gameSurface&&!e.IsUia&&e.Translation!=null&&e.HudCode!=0&&e.Original.Box==e.HudBox&&
           JumpInk(f,e.Original,e.HudCode,e.HudColor,e.Palette) is Point jump)return jump;
        return FindReturningLine(e,f,changed);
    }

    static bool ExitsVertical(Rectangle box,Point delta,int dy,int height)=>
        dy<0?box.Top+delta.Y+dy<0:dy>0&&box.Bottom+delta.Y+dy>height;

    bool FinishTiles(long now,GpuScene? scene=null){
        // Only the four independently verifiable map signs, within the
        // existing per-frame 512 KiB cache allowance. No recognizer, textures
        // or timers are started on behalf of an invisible line.
        bool valid=true;
        foreach(var (e,_) in seenPlates){
            if(e.Hidden&&now-e.LostAt<4000&&e.Translation is string tr&&
               tiles.RetainHidden(e.Original,tr,out var id,out var size)&&scene!=null&&valid)
                valid=scene.KeepClipped(id,size);
        }
        foreach(var e in lost){
            if(e.Hidden&&now-e.LostAt<TrackGraceMs&&e.Translation is string text)
                tiles.RetainHidden(e.Original,text);
        }
        tiles.EndFrame();
        return valid;
    }

    const int ColdGameBatchMax=2,ColdGameBatchChars=64;
    readonly bool preloadSkipped;
    int gameModelKick;

    internal static bool GameModelKickAllowed(bool preloadSkipped,bool game,bool live,
        bool mapSignsOnly,bool commitAllows,bool used)=>preloadSkipped&&game&&live&&
        !mapSignsOnly&&commitAllows&&!used;

    // One demand-driven background kick for the primary foreground model only.
    // Never called from the UI thread and never queues inference; Offline
    // reuses an existing process and rejects a stale language pair.
    void RequestGameModelKick(int version){
        if(disposed||version!=Volatile.Read(ref generation)||!MemoryPressure.AllowForegroundModel||
           Interlocked.CompareExchange(ref gameModelKick,1,0)!=0)return;
        ThreadPool.QueueUserWorkItem(_=>{
            bool started=false;
            try{
                if(!disposed&&version==Volatile.Read(ref generation))
                    started=lex.StartFor("en","ru");
            }catch{} // demand translation will retry through the usual error path
            finally{if(!started)Interlocked.Exchange(ref gameModelKick,0);}
        });
    }

    internal static bool CompactColdGameLabel(string? text){
        if(string.IsNullOrWhiteSpace(text))return false;
        string t=text.Trim();
        if(t.Length<2||t.Length>ColdGameBatchChars)return false;
        int letters=0,other=0;
        foreach(char c in t){
            if(char.IsLetter(c))letters++;
            else if(char.IsDigit(c))return false;
            else if(!char.IsWhiteSpace(c))other++;
        }
        return letters>=2&&other<=letters&&!ScreenTerms.Identifier(t);
    }

    internal static List<string> TakeColdGameBatch(List<string> pending){
        var picked=new List<string>(ColdGameBatchMax);
        int chars=0;
        foreach(string text in pending){
            if(picked.Count>=ColdGameBatchMax)break;
            if(!CompactColdGameLabel(text))continue;
            int length=text.Length;
            if(chars+length>ColdGameBatchChars)continue;
            picked.Add(text);chars+=length;
        }
        foreach(var label in picked)pending.Remove(label);
        return picked;
    }

    internal static void VerifyGameFrame(Action<bool,string> require){
        HudCaptionRead.VerifySheet(require);
        require(SkipEmptyGameTree(true,700,6000,480,2,false)&&
            !SkipEmptyGameTree(false,700,6000,480,2,false)&&!SkipEmptyGameTree(true,6000,6000,480,2,false)&&
            !SkipEmptyGameTree(true,700,6000,479,2,false)&&!SkipEmptyGameTree(true,700,6000,480,1,false)&&
            !SkipEmptyGameTree(true,700,6000,480,3,true),
            "lost OCR fragments do not wake an empty game tree, real input and accessible text do");
        require(FirstTreeWait(0,650,0,false,600,false)&&FirstTreeWait(300,650,15,true,600,false)&&
            !FirstTreeWait(650,650,15,true,600,false)&&!FirstTreeWait(300,650,15,false,600,false)&&
            !FirstTreeWait(300,650,15,true,10,false)&&!FirstTreeWait(300,650,0,false,600,true),
            "initial game accessibility yields once to OCR with bounded wait, wheel and completion bypass");
        long late=System.Diagnostics.Stopwatch.Frequency*DesktopReader.StampFreshMs/1000+1;
        require(RetryAgedPose(DesktopReader.Fresh,false,false,true,late)&&
            !RetryAgedPose(DesktopReader.Fresh,false,false,true,late-1)&&
            !RetryAgedPose(DesktopReader.Fresh,true,false,true,late)&&
            !RetryAgedPose(DesktopReader.Fresh,false,true,true,late)&&
            !RetryAgedPose(DesktopReader.Fresh,false,false,false,late)&&
            !RetryAgedPose(DesktopReader.Unchanged,false,false,true,late)&&
            !RetryAgedPose(DesktopReader.Fallback,false,false,true,late),
            "recheck one outdated verified pose, never an interruption, repeat or unchanging frame");
        CheckHudInk(require);
        const ulong MiB=1048576UL;
        require(!MemoryPressure.FitsBudget(4096*MiB,960*MiB,1200,1408)&&
            !MemoryPressure.FitsBudget(640*MiB,1600*MiB,800,256)&&
            !MemoryPressure.FitsBudget(2048*MiB,255*MiB,800,256)&&
            MemoryPressure.FitsBudget(1200*MiB,1408*MiB,1200,1408),
            "refinement checks physical and commit headroom independently");
        require(MemoryPressure.FitsCommit(896*MiB,896)&&
            !MemoryPressure.FitsCommit(895*MiB,896)&&
            MemoryPressure.FitsCommit(1408*MiB,896)&&
            !MemoryPressure.FitsBudget(188*MiB,1408*MiB,1024,896),
            "foreground demand start uses commit headroom without weakening the RAM preload guard");
        require(GameModelKickAllowed(true,true,true,false,true,false)&&
            !GameModelKickAllowed(false,true,true,false,true,false)&&
            !GameModelKickAllowed(true,false,true,false,true,false)&&
            !GameModelKickAllowed(true,true,false,false,true,false)&&
            !GameModelKickAllowed(true,true,true,true,true,false)&&
            !GameModelKickAllowed(true,true,true,false,false,false)&&
            !GameModelKickAllowed(true,true,true,false,true,true),
            "demand kick requires skipped preload, live game OCR, commit headroom and one shot");
        require(Offline.SamePair(("en","ru"),"EN","ru")&&
            !Offline.SamePair(("en","ru"),"de","ru"),
            "a queued demand kick is dropped if the configured pair changed");
        string labelA=string.Join(" ",Enumerable.Repeat("label",8));
        string labelB=string.Join(" ",Enumerable.Repeat("note",8));
        string longLabel=string.Join(" ",Enumerable.Repeat("label",12));
        var pending=new List<string>{"100",longLabel,"wordWrapColumn",labelA,labelB,"Map"};
        var picked=TakeColdGameBatch(pending);
        require(picked.Count==2&&picked[0]==labelA&&picked[1]=="Map"&&
            picked.Sum(t=>t.Trim().Length)<=64&&picked.All(CompactColdGameLabel)&&
            !CompactColdGameLabel(longLabel)&&
            pending.SequenceEqual(new[]{"100",longLabel,"wordWrapColumn",labelB}),
            "first cold game batch takes at most two compact labels within 64 chars and preserves the rest");
        var b=new Rectangle(50,22,70,10);
        require(ExitsVertical(b,new Point(0,200),32,252)&&!ExitsVertical(b,new Point(0,188),32,252)&&
            ExitsVertical(b,Point.Empty,-32,252)&&!ExitsVertical(b,Point.Empty,-22,252),
            "only a confirmed shift beyond the vertical edge can skip the wide plate search");
        require(SceneDelay(2,true,false)>SceneDelay(1,true,false)&&
            SceneDelay(1,true,false)>SceneDelay(0,true,false)&&
            SceneDelay(0,false,true)==720&&SceneDelay(3,false,false)==420,
            "repeated unchanged game scans extend the follow-up cadence tier by tier");
        require(SceneDelay(2,true,false,blank:false,slow:false,animatedText:true)>
                SceneDelay(2,true,false)&&
            SceneDelay(2,true,false,blank:true)>SceneDelay(2,true,false,blank:false)&&
            SceneDelay(2,true,false,slow:true)>SceneDelay(2,true,false,slow:false)&&
            SceneDelay(0,true,false)>260,
            "animated stable text, blanks and slow OCR space out later full scans");
        require(SceneDelay(0,false,true)==SceneDelay(1,false,true)&&
            SceneDelay(1,false,true)<SceneDelay(2,false,true),
            "non-game plates still use the first follow-up cadence separately");
    }
}
