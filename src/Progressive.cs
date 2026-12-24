namespace LocalLens;

internal sealed partial class Live
{
    // One observer of a settled frame, never another foreground scan queue.
    // The first pass does not depend on this worker, its model, or its cache.
    readonly WindowsText reviewReader=new();
    readonly Queue<ReviewItem> reviewQueue=new();
    readonly Queue<ReviewAnswer> reviewAnswers=new();
    sealed record ReviewItem(Entry Line, LabelPatch Patch, Point Delta, bool Corrected);
    sealed record ReviewAnswer(ReviewItem Item,string Text);
    sealed record PreviousTile(LabelPatch Patch,string Text,Point Delta,long Started);
    sealed record SecondResult(long Epoch,List<LabelPatch> Patches);
    List<(string Text, Rectangle Box)>? firstRead;
    SecondResult? pendingReview;
    long qualityEpoch, reviewAfter, reviewCooldown, firstSignature, lastQualityUse;
    bool readingAgain,reviewTranslation,reviewedFrame,reviewOnSettle;
    long qualityPollAt;
    Offline? carefulEngine;
    static readonly bool allowReview=Environment.GetEnvironmentVariable("LOCALLENS_REFINE")!="0";

    void CancelReview(long now,bool release=false){
        Interlocked.Increment(ref qualityEpoch);
        reviewAfter=now+320;
        firstRead=null;
        pendingReview=null;
        reviewedFrame=false;
        reviewQueue.Clear();
        reviewAnswers.Clear();
        if(release){reviewCooldown=0;ReleaseCareful();}
    }

    void ReleaseCareful(){
        var old=carefulEngine;
        carefulEngine=null;
        if(old!=null)ThreadPool.QueueUserWorkItem(_=>old.Dispose());
    }

    void RememberRead(ScanResult result){
        if(!allowReview||result.Request.Raw==null||result.Request.Signature!=signature||
           result.Issue!=null||result.Error!=null||reviewedFrame)return;
        if(sourceSetting is not ("en" or "auto")||targetSetting!="ru")return;
        firstRead=result.Request.Raw;
        firstSignature=signature;
    }

    void CheckQuality(Frame f,long now,bool moving){
        if(now<qualityPollAt&&pendingReview==null&&reviewAnswers.Count==0)return;
        qualityPollAt=now+120;
        if(carefulEngine!=null&&((!reviewTranslation&&now-lastQualityUse>12000)||MemoryPressure.DropCareful))
            ReleaseCareful();
        if(!allowReview||moving||closing||captureInMotion||now<reviewAfter||
           sourceSetting is not ("auto" or "en")||targetSetting!="ru"||!tick.Enabled)return;
        if(!ocr.Checked)reviewedFrame=true;
        if((pendingReview!=null||reviewAnswers.Count!=0)&&(!CurrentOrigin(out var origin)||origin!=area.Location))return;
        // Deliver only inside UpdateFrame, after the current pixels have been checked.
        if(pendingReview is {} result){
            pendingReview=null;
            if(ocr.Checked&&result.Epoch==qualityEpoch)MergeReview(f,result.Patches,now);
        }
        for(int count=0;count<3&&reviewAnswers.TryDequeue(out var a);count++)
            CommitReview(a,f,now);
        bool firstVisible=active.Any(e=>!e.Hidden&&e.Painted);
        bool waiting=translating||active.Exists(e=>!e.Hidden&&e.Translation==null&&e.Attempts==0);
        if(ocr.Checked&&!reviewedFrame&&!readingAgain&&!ocrState.Running&&firstSignature==signature&&
            firstRead is {} raw&&now>=reviewCooldown&&(!waiting||firstVisible)&&
            (long)f.W*f.H<=9000000&&!MemoryPressure.Low){
            reviewedFrame=true;
            firstRead=null;
            if(AllowSecondRead(raw)){
                readingAgain=true;
                reviewCooldown=now+1450;
                long epoch=qualityEpoch;
                var snapshot=new Frame(f);
                Diag.Event("review_start",("lines",raw.Count));
                new Thread(()=>{
                    List<LabelPatch> output=new();
                    bool Cancelled()=>Interlocked.Read(ref qualityEpoch)!=epoch;
                    try{
                        var words=SecondRead.Scan(snapshot,reviewReader,raw,Cancelled);
                        if(!Cancelled()){
                            output=ExtractPatches(snapshot,words,false,"en");
                            for(int i=0;i<output.Count&&!Cancelled();i++)
                                output[i]=SurveyForPaint(snapshot,output[i],output);
                        }
                    }catch(Exception ex){Diag.Event("review_error",("type",ex.GetType().Name));output.Clear();}
                    Post(()=>{
                        readingAgain=false;
                        if(epoch!=qualityEpoch||disposed)return;
                        pendingReview=new SecondResult(epoch,output);
                        RequestTick();
                    });
                }){IsBackground=true,Priority=ThreadPriority.BelowNormal,Name="LocalLensSecondRead"}.Start();
            }
        }
        if(waiting||reviewTranslation||failure!=null||effectiveSource!="en"||reviewAnswers.Count>0)return;
        // Only consider a second decoding after the visible foreground queue drains.
        // This includes native UIA text, which needs no second OCR.
        if(reviewQueue.Count==0&&(reviewedFrame||active.Any(t=>t.IsUia))&&!readingAgain&&pendingReview==null&&now>=reviewCooldown-1000){
            foreach(var e in active){
                if(e.Reviewed||!e.Painted||e.Hidden||e.Translation==null||now-e.Ready<220||
                   e.Previous!=null||e.Original.Plane!=null)continue;
                if(lex.InDictionary(e.Source.Text)||!ReviewRules.Prose(e.Source.Text)){e.Reviewed=true;continue;}
                if(carefulEngine==null&&!MemoryPressure.AllowCareful)break;
                reviewQueue.Enqueue(new ReviewItem(e,e.Original,e.Delta,false));
                if(reviewQueue.Count>=6)break;
            }
        }
        if(reviewQueue.Count!=0&&!MemoryPressure.Low)ImproveNext(f,now);
    }

    // A dark game's picture may yield just a few spurious Cyrillic glyphs.
    // Never force an English reading over a page of actual Russian text.
    internal static bool AllowSecondRead(List<(string Text,Rectangle Box)> rows){
        int lat=0,cyr=0;
        foreach(var row in rows){
            lat+=SourceLanguage.CountLatin(row.Text);
            cyr+=SourceLanguage.CountCyrillic(row.Text);
        }
        return cyr<14||lat>=cyr*2;
    }

    static LabelPatch SurveyForPaint(Frame frame,LabelPatch source,List<LabelPatch> labels){
        var styled=SecondRead.SurveyMenu(frame,source,labels);
        return ReferenceEquals(styled.Mask,source.Mask)?styled:styled with{Mask=source.Mask,Restoration=styled.Mask};
    }

    void MergeReview(Frame f,List<LabelPatch> patches,long now){
        if(patches.Count==0||effectiveSource!="en")return;
        var extra=new List<LabelPatch>();
        foreach(var p in patches){
            if(Motion.Track(p,f,Point.Empty)!=Point.Empty)continue;
            Entry? hit=null;
            bool reject=false;
            foreach(var e in active){
                var box=CurrentBox(e);
                if(!box.IntersectsWith(p.Box))continue;
                if(hit!=null||e.IsUia||e.Hidden||!SameOcrBounds(box,p.Box)){reject=true;break;}
                hit=e;
            }
            if(reject)continue;
            if(hit==null){
                // Don't translate isolated artwork read as an oversized word.
                if(p.Box.Height>72&&p.Text.Length<10&&p.Layout==default)continue;
                extra.Add(p);continue;
            }
            if(hit.Refined||hit.Original.Plane!=null)continue;
            var old=hit.Source.Text;
            bool same=string.Equals(old,p.Text,StringComparison.OrdinalIgnoreCase);
            bool improvesRoom=p.Layout!=default&&p.Layout.Bounds(p.Box).Width>hit.Original.Layout.Bounds(hit.Original.Box).Width+5;
            if(same){
                if(improvesRoom&&hit.Translation is string answer)
                    reviewAnswers.Enqueue(new(new(hit,p,Point.Empty,false),answer));
                continue;
            }
            if(lex.InDictionary(old)||(!lex.InDictionary(p.Text)&&!SecondRead.Better(old,p.Text)))continue;
            var item=new ReviewItem(hit,p,Point.Empty,true);
            if(lex.Translate(p.Text) is string ready)reviewAnswers.Enqueue(new(item,ready));
            else reviewQueue.Enqueue(item);
        }
        if(extra.Count>0){
            int added=Accept(extra,generation,true);
            if(added>0){
                sourceLanguage=1;languageProbeAt=now+1200;languageIssue=null;
                foreach(var e in active)if(extra.Contains(e.Original))e.Refined=true;
                visibleDirty=true;
                RequestTick();
            }
        }
        Diag.Event("review_read",("found",patches.Count),("extra",extra.Count),("queued",reviewQueue.Count));
    }

    bool StillHere(ReviewItem item,Frame f){
        var line=item.Line;
        if(line.Hidden||!active.Contains(line)||line.LastMovedAt>reviewAfter-320||
           !SameOcrBounds(CurrentBox(line),new Rectangle(item.Patch.Box.Location+new Size(item.Delta),item.Patch.Box.Size)))return false;
        return Motion.Track(item.Patch,f,item.Delta)==item.Delta;
    }

    void ImproveNext(Frame f,long now){
        var batch=new List<ReviewItem>(2);
        bool enough=carefulEngine!=null||MemoryPressure.AllowCareful;
        while(batch.Count<2&&reviewQueue.TryDequeue(out var it)){
            if(!StillHere(it,f)||(!it.Corrected&&!enough))continue;
            it.Line.Reviewed=true;
            batch.Add(it);
        }
        if(batch.Count==0)return;
        // Under pressure only correct OCR mistakes with the warm foreground model.
        // Never start a second model unless the machine has headroom.
        long epoch=qualityEpoch;
        reviewTranslation=true;
        lastQualityUse=now;
        Offline? existing=enough?carefulEngine:lex;
        new Thread(()=>{
            Offline? engine=existing;
            var answers=new List<ReviewAnswer>();
            try{
                if(Interlocked.Read(ref qualityEpoch)==epoch&&(existing!=null||MemoryPressure.AllowCareful)){
                    engine??=new Offline(false,careful:true);
                    var inputs=batch.Select(it=>enough?ReviewRules.Normalize(it.Patch.Text):it.Patch.Text).ToArray();
                    engine.Fill(inputs).GetAwaiter().GetResult();
                    for(int i=0;i<batch.Count;i++){
                        if(engine.Translate(inputs[i]) is not string improved)continue;
                        answers.Add(new(batch[i],ReviewRules.RestoreCase(batch[i].Patch.Text,improved)));
                    }
                }
            }catch(Exception ex){Diag.Event("review_model_error",("type",ex.GetType().Name));}
            bool created=engine!=null&&existing==null;
            if(!Post(()=>{
                reviewTranslation=false;
                if(epoch!=qualityEpoch||disposed){
                    if(created)ThreadPool.QueueUserWorkItem(_=>engine!.Dispose());
                    return;
                }
                if(created)carefulEngine=engine;
                lastQualityUse=clock.ElapsedMilliseconds;
                foreach(var a in answers)reviewAnswers.Enqueue(a);
                RequestTick();
            })&&created)engine!.Dispose();
        }){IsBackground=true,Priority=ThreadPriority.BelowNormal,Name="LocalLensCareful"}.Start();
    }

    void CommitReview(ReviewAnswer a,Frame f,long now){
        var it=a.Item;
        var line=it.Line;
        if(!StillHere(it,f)||line.Hidden||line.Previous!=null||line.IsUia&&it.Corrected)return;
        var old=line.Translation??line.Preview;
        bool geometry=it.Patch.Layout!=line.Original.Layout;
        if(!geometry&&a.Text==old||!ReviewRules.Accept(it.Patch.Text,old,a.Text,it.Corrected,geometry))return;
        if(old!=null&&lex.InDictionary(line.Source.Text)&&old!=a.Text)return;
        // Preflight under a distinct key so a failure cannot evict the last good tile.
        var next=!it.Corrected&&!geometry?line.Original with{}:it.Patch with{};
        var newBounds=next.Layout.Bounds(next.Box);newBounds.Offset(it.Delta);
        if(active.Exists(other=>other!=line&&!other.Hidden&&CurrentBox(other).IntersectsWith(newBounds)))return;
        if(!tiles.Prepare(area.Size,next,a.Text,it.Delta,out _,out _,out _))return;
        BeginChange(line,now);
        line.Original=next;
        line.FaceChecked=next.FontHint!=null||!it.Corrected&&line.FaceChecked;
        line.Delta=it.Delta;
        line.Offset=it.Delta.Y;
        line.Source=Motion.ShiftX(next,it.Delta.X);
        line.Translation=a.Text;
        line.Reviewed=true;
        line.Refined=true;
        line.Ready=now-140;
        line.Candidate=line.Preview=null;
        line.RecheckRoom=false;
        visibleDirty=true;
        Diag.Event("review_commit",("id",line.Id),("ocr",it.Corrected),("fade",line.Previous!=null));
    }

    const int DissolveMs=105;
    void BeginChange(Entry line,long now){
        var old=line.Translation??line.Preview;
        line.Previous=line.Painted&&old!=null&&!line.Hidden&&!indicatorScrolling&&
            now>=windowMotionUntil&&SystemInformation.IsMenuAnimationEnabled
            ?new PreviousTile(line.Original,old,line.Delta,now):null;
    }

    // Only the changed line is composited, with pixel-aligned endpoints.
    bool PresentChange(Entry e,string text,long now,Bitmap? destination){
        if(!tiles.Prepare(area.Size,e.Original,text,e.Delta,out var img,out var pos,out var id))return false;
        Bitmap? temporary=null;
        if(e.Previous is {} prior){
            long elapsed=now-prior.Started;
            if(elapsed>=0&&elapsed<DissolveMs&&e.LastMovedAt<prior.Started&&!indicatorScrolling&&now>=windowMotionUntil&&
               tiles.Prepare(area.Size,prior.Patch,prior.Text,prior.Delta,out var from,out var prev,out _)){
                float t=elapsed/(float)DissolveMs;
                // Steeper in the middle: minimise double glyphs while preserving soft endpoints.
                float u=t<.5f?4*t*t*t:1-4*(1-t)*(1-t)*(1-t);
                temporary=TileDissolve.Mix(from,prev,img,pos,u,out var mixed);
                if(temporary!=null){img=temporary;pos=mixed;id=tiles.NextId();e.DetailIncomplete=true;}
            }
            if(temporary==null)e.Previous=null;
        }
        using(temporary){
            if(destination==null)return layer.Scene.Add(id,pos,img);
            using var g=Graphics.FromImage(destination);
            g.DrawImageUnscaled(img,pos);
            return true;
        }
    }

    void CompleteFirst(Entry e,string value,long now){
        if(e.Painted&&e.Preview is {} draft&&draft!=value){
            var next=e.Original with{};
            if(!tiles.Prepare(area.Size,next,value,e.Delta,out _,out _,out _)){
                e.Translation=draft;e.Candidate=e.Preview=null;return;
            }
            BeginChange(e,now);
            e.Original=next;
            e.Source=Motion.ShiftX(next,e.Delta.X);
        }
        e.Translation=value;e.Candidate=e.Preview=null;
        e.Ready=e.Previous==null?now:now-140;e.Painted=false;
    }
}

internal static class ReviewRules
{
    internal static bool Prose(string text){
        if(text.Length is <10 or >160||text.Contains("://")||text.Contains('@')||
           text.Contains('_')||text.Contains('\\')||text.Contains('{')||text.Contains((char)96))return false;
        return SourceLanguage.CountLatin(text)>=8&&text.Contains(' ')&&SourceLanguage.CountCyrillic(text)==0;
    }

    internal static string Normalize(string s){
        if(s.Length<2||!s.Contains(' ')||s.Any(char.IsLower)||!s.Any(char.IsUpper))return s;
        return s[..1]+s[1..].ToLowerInvariant();
    }
    internal static string RestoreCase(string source,string output)=>
        source.Length>2&&source.Any(char.IsUpper)&&!source.Any(char.IsLower)?output.ToUpperInvariant():output;

    static IEnumerable<string> Numbers(string text)=>
        System.Text.RegularExpressions.Regex.Matches(text,@"[0-9]+").Select(m=>m.Value);
    internal static bool Accept(string source,string? old,string next,bool corrected,bool geometry){
        if(string.IsNullOrWhiteSpace(next)||next.Length>220||next.Contains('\uFFFD')||
           next.Equals(source,StringComparison.OrdinalIgnoreCase)||SourceLanguage.CountCyrillic(next)==0||
           !Numbers(source).Order().SequenceEqual(Numbers(next).Order()))return false;
        if(old==next)return geometry;
        if(old!=null&&string.Equals(old,next,StringComparison.OrdinalIgnoreCase))return false;
        if(!corrected&&old!=null){
            if(next.Length<old.Length*.58||next.Length>old.Length*1.55)return false;
            if(SourceLanguage.CountLatin(next)>SourceLanguage.CountLatin(old))return false;
        }
        string? last=null;
        foreach(var word in next.Split(' ',StringSplitOptions.RemoveEmptyEntries)){
            if(word.Length>=3&&string.Equals(word,last,StringComparison.OrdinalIgnoreCase))return false;
            last=word;
        }
        return true;
    }
}
