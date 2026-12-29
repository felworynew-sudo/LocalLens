using System.Drawing.Imaging;
namespace LocalLens;

internal sealed partial class Live
{
    // Hidden test harness: no keyboard registration, screen reads or activation.
    private Live(bool testsOnly,Layer testLayer){
        nativeOcr=new WindowsText();
        layer=testLayer;
        area=new Rectangle(0,0,600,150);
        sourceSetting=effectiveSource="en";targetSetting="ru";
    }


    // The test runner is sequential and uses the same OCR engines across fixtures.
    static class TestReaders {
        internal static readonly WindowsText Fast=new(), Second=new();
    }
    // Optional PNG fixtures live outside the distribution. No focus or desktop capture.
    internal static void VerifyStill(string file,Offline fast,Offline careful,TextWriter report,Action<bool,string> require){
        using var sample=new Bitmap(file);
        if(sample.Width>4096||sample.Height>4096)throw new InvalidDataException("oversized fixture");
        using var source=new Bitmap(sample.Width,sample.Height,PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(source))
            g.DrawImage(sample,new Rectangle(0,0,sample.Width,sample.Height),0,0,sample.Width,sample.Height,GraphicsUnit.Pixel);
        var f=new Frame(source);
        using var live=new Live(true,new Layer(false));
        live.area=new Rectangle(Point.Empty,source.Size);
        live.current=f;live.sourceLanguage=1;live.reviewAfter=320;
        string stem=Path.Combine(Path.GetDirectoryName(file)!,Path.GetFileNameWithoutExtension(file));
        var watch=System.Diagnostics.Stopwatch.StartNew();
        long firstMs=0,saveMs=0;
        long Mark()=>watch.ElapsedMilliseconds;
        var raw=TestReaders.Fast.ReadBilingual(source)??TestReaders.Fast.Read(source)??new();
        long scanMs=Mark();
        var initial=ExtractPatches(f,raw,false,"en");
        bool plateHint=MapPlateRead.Defer(f,initial);
        live.Accept(initial,live.generation,true);
        void Fill(){
            var missing=live.active.Where(x=>x.Translation==null).Select(x=>x.Source.Text).Distinct().ToArray();
            foreach(var batch in missing.Chunk(3))fast.Fill(batch).GetAwaiter().GetResult();
            foreach(var e in live.active)e.Translation??=fast.Translate(e.Source.Text);
        }
        int Paint(string suffix){
            using var dst=new Bitmap(f.W,f.H,PixelFormat.Format32bppPArgb);
            using(var g=Graphics.FromImage(dst))g.DrawImageUnscaled(source,0,0);
            live.tiles.BeginFrame();
            int count=0;
            foreach(var e in live.active){
                if(e.Translation is not string text||string.Equals(text,e.Source.Text,StringComparison.OrdinalIgnoreCase))continue;
                e.Painted=live.PresentChange(e,text,9500,dst);
                if(e.Painted)count++;
            }
            live.tiles.EndFrame();
            if(count>0){using var g=Graphics.FromImage(dst);Effects.Veil(g,dst.Size);}
            long elapsed=watch.ElapsedMilliseconds;
            if(suffix=="-fast")firstMs=elapsed;
            if(suffix.Length!=0)dst.Save(stem+suffix+".png",ImageFormat.Png);
            saveMs+=watch.ElapsedMilliseconds-elapsed;
            return count;
        }
        long readyMs=Mark();
        int direct=live.active.Count(e=>e.Translation!=null);
        long directMs=-1;
        if(direct>0&&Path.GetFileName(file) is "settings.png" or "menu.png" or "dialog.png"){
            Paint("");
            directMs=Mark();
        }
        Fill();
        int before=Paint("-fast");
        bool smallProbe=before==0&&raw.Count==0&&f.W<=560&&f.H<=460&&MemoryPressure.Low;
        var second=!smallProbe&&!plateHint&&(AllowSecondRead(raw)||SecondRead.Tiny(f,raw))?SecondRead.Scan(f,TestReaders.Second,raw,()=>false):new();
        var patches=ExtractPatches(f,second,false,"en");
        for(int i=0;i<patches.Count;i++)patches[i]=SurveyForPaint(f,patches[i],patches);
        if(plateHint||before==0&&f.W>=560&&f.H>=300&&raw.Count<=4)
            patches.AddRange(MapPlateRead.Scan(f,TestReaders.Second,()=>false));
        if(before==0)TinyAssist.Rescue(f,raw,patches,()=>false);
        live.MergeReview(f,patches,2000);
        Fill();
        while(live.reviewQueue.TryDequeue(out var fix)){
            string normalized=ReviewRules.Normalize(fix.Patch.Text);
            careful.Fill([normalized]).GetAwaiter().GetResult();
            if(careful.Translate(normalized) is string text)
                live.reviewAnswers.Enqueue(new ReviewAnswer(fix,ReviewRules.RestoreCase(fix.Patch.Text,text)));
        }
        while(live.reviewAnswers.TryDequeue(out var answer))live.CommitReview(answer,f,3000);
        // Live renders the newly recognized rows before scheduling contextual work.
        if(live.active.Exists(e=>e.Previous!=null||!e.Painted&&e.Translation!=null))Paint("");
        // Independently decode complete paragraphs. A single worker run is also
        // supported on machines without enough memory for a second process.
        for(int pass=0;pass<6;pass++){
            live.PlanParagraphs(7100);
            if(!live.reviewQueue.TryDequeue(out var job)||job.Context==null)break;
            string sourceText=job.Context.Block.Source;
            careful.Fill([sourceText]).GetAwaiter().GetResult();
            if(careful.Translate(sourceText) is not string block)break;
            var oldTexts=job.Context.Items.Select(t=>t.Line.Translation).ToArray();
            live.CommitReview(new ReviewAnswer(job,block),f,7600);
            report.WriteLine($"paragraph {Path.GetFileName(file)} rows={job.Context.Items.Length} changed={!oldTexts.SequenceEqual(job.Context.Items.Select(t=>t.Line.Translation))}");
            if(!job.Line.ParagraphChecked)break;
        }
        int after=Paint("-refined");
        if(directMs>=0)report.WriteLine($"timing {Path.GetFileName(file)} ocr_ms={scanMs} accepted_ms={readyMs} direct_labels={direct} direct_drawn_ms={directMs}");
        report.WriteLine($"scene {Path.GetFileName(file)} raw={raw.Count} first={before} second={second.Count} final={after} fast_ms={firstMs} total_ms={watch.ElapsedMilliseconds-saveMs}");
        require(after>=before&&after!=0,"still scene retains its visible text");
        if(Path.GetFileName(file)=="menu.png"){
            string[] menu={"Campaigns","Multiplayer","Load","Add-ons","Achievements","Map Editor","Community","Preferences","Help","Quit"};
            var tip=live.active.Where(e=>e.Source.Text.StartsWith("Skeletons are ")||e.Source.Text.StartsWith("impact, fire,")).OrderBy(e=>e.Source.Box.Top).ToArray();
            if(tip.Length==2){
                string joined=string.Join(" ",tip.Select(e=>e.Translation));
                require(tip.All(e=>e.Painted)&&joined.Contains("колющему")&&joined.Contains("магическому")&&!ScreenTerms.HasEcho(joined),
                    "damage types survive a paragraph break without repeating");
            }
            require(menu.All(name=>live.active.Exists(e=>e.Painted&&name.Equals(e.Source.Text,StringComparison.OrdinalIgnoreCase))),
                "all ten menu labels tracked, translated and drawn");
        }
        File.WriteAllLines(stem+"-lines.tsv",live.active.Select(e=>{
            var b=CurrentBox(e);var ink=VisibleType(live,e);
            return $"{e.Source.Text}\t{e.Translation}\t{e.Painted}\t{e.Refined}\t{b.X}\t{b.Y}\t{b.Width}\t{b.Height}\t{ink.Width}\t{ink.Height}";
        }));
    }

    internal static int TestQuality(string dir){
        Directory.CreateDirectory(dir);
        using var report=new StreamWriter(Path.Combine(dir,"quality.txt")){AutoFlush=true};
        int errors=0;
        void Require(bool good,string name){
            if(!good)errors++;
            report.WriteLine((good?"OK ":"FAIL ")+name);
        }
        try{
            Require(NextProbeDelay(false,9600)==1200&&NextProbeDelay(true,1200)==2400&&
                NextProbeDelay(true,9600)==9600,"unchanged parked screen backs off, new content resets delay");
            using(var margin=new Bitmap(384,54)){
                using(var g=Graphics.FromImage(margin)){
                    g.Clear(Color.Navy);
                    g.FillRectangle(Brushes.White,268,6,1,39);
                }
                var mf=new Frame(margin);
                int tail=FreeTail(mf,new Rectangle(10,14,140,17),360,0xffffff);
                Require(tail>70&&tail<118&&FreeTail(mf,new Rectangle(10,14,140,17),159,0xffffff)==0,
                    "paragraph uses blank space but stops before the next separator and column boundary");
            }
            TileDissolve.Tests(Require);
            SecondReadTests.Run(Require);
            TinyLexicon.Tests(Require);
            Require(WindowsText.RepairGameCommand("Mu1tip1ayer")=="Multiplayer"&&
                WindowsText.RepairGameCommand("Si ngleplayer")=="Singleplayer"&&
                WindowsText.RepairGameCommand("Encyc10pedia")=="Encyclopedia"&&
                WindowsText.RepairGameCommand("Player 1")=="Player 1"&&
                WindowsText.RepairGameCommand("P10-B2b")=="P10-B2b","bitmap menu commands preserve real numbers and codes");
            Require(Offline.IdleEligible(18000,false)&&!Offline.IdleEligible(17999,false)&&
                !Offline.IdleEligible(600000,true),"never retire a busy worker, release only after sustained idle");
            TinyAssist.TestLeadingIcon(Require);
            PlateCaptions.Tests(Require);
            FastCaptionPlan.Tests(Require);
            PixelLabelsTests.Run(Require);
            Require(TinyAssist.Numbered("Train 182")=="Поезд 182"&&TinyAssist.Numbered("P1024AB 1")==null,"numbered caption preserves digits and rejects device codes");
            TypographyChecks.Run(Require);
            LiveMotionChecks.Run(Require);
            ParagraphTests.Run(Require);
            Require(ScreenTerms.Identifier("wopdWrapC01umn")&&ScreenTerms.Identifier("wordWrapColumn")&&
                    !ScreenTerms.Identifier("Save changes"),"unrecognised identifiers survive");
            Require(ScreenTerms.HasEcho("Уязвимы к холоду и холоду."),"non-adjacent duplicate rejected");
            Require(ScreenTerms.Combat("Dragons are immune to fire damage but are vulnerable to cold attacks.")=="Драконы невосприимчивы к огненному урону, но уязвимы к ледяному урону."&&
                ScreenTerms.Combat("Dragons are immune to unknown damage.")==null,"combat terminology skips unknown or incomplete lists");
            TestMenus(Require);
            Require(WindowsText.RepairEnglishLabel("aferDelay",false)=="afterDelay"&&
                WindowsText.RepairEnglishLabel("afterDay",false)=="afterDay","only supported clipped camelCase restored");
            Require(!ReviewRules.Accept("Show all 174 results","Показать 174 результата","Показать 17 результатов",false,false),
                "number loss is rejected");
            Require(!ReviewRules.Accept("Open this folder","Открыть папку","Открыть открыть папку",false,false),
                "repeated word rejected");
            Require(ReviewRules.Prose("Please check your connection.")&&!ReviewRules.Prose("file://test")&&
                !ReviewRules.Prose("MENU"),"prose only for a second decoding");
            Require(!AllowSecondRead(new(){("Настройки приложения",default)})&&
                AllowSecondRead(new(){("File and folder settings",default)}),"Russian-only surfaces stay unchanged");
            using var live=new Live(true,new Layer(false));
            using var original=new Bitmap(600,150,PixelFormat.Format32bppRgb);
            using(var g=Graphics.FromImage(original)){
                g.Clear(Color.FromArgb(25,34,55));
                using var font=new Font("Segoe UI",28,GraphicsUnit.Pixel);
                TextRenderer.DrawText(g,"Open a new window",font,new Point(45,50),Color.White,TextFormatFlags.NoPadding);
            }
            var frame=new Frame(original);
            var p=MaskRefiner.Extract(frame,new Rectangle(40,42,300,57),"Open a new window",false)
                ??throw new InvalidOperationException("fixture");
            p=p with{Layout=new LabelLayout(10,215,-1){Above=6,Below=7}};
            var e=new Entry(p,true){Translation="Открыть окно",Painted=true,Ready=1};
            live.active.Add(e);live.current=frame;
            Require(live.lex.Translate("Train 8")=="Поезд 8","numbered transport caption takes precedence over isolated verb");
            var proof=new ReviewItem(e,p,Point.Empty,false);
            var answer=new ReviewAnswer(proof,"Открыть новое окно");
            live.reviewAfter=320;
            Require(live.StillHere(proof,frame),"current pixels accepted");
            var tileCache=new LineTiles();
            ulong Sample(float stage){
                if(!tileCache.Prepare(live.area.Size,p,"Открыть окно",Point.Empty,out _,out _,out var id,stage))
                    throw new InvalidOperationException("staged tile");
                return id;
            }
            ulong startId=Sample(0),repeatId=Sample(.12f),midId=Sample(.5f),finalId=Sample(1);
            Require(startId==repeatId&&startId!=midId&&midId!=finalId&&Sample(.6f)==finalId,
                "same foreground reused between restoration steps, final patch never regresses");
            tileCache.Clear();
            var waitingRow=new Entry(p,true){AnswerRevision=live.lex.AnswerRevision,Candidate="Открыть окно"};
            live.AdvanceEntryState(waitingRow,250);
            Require(waitingRow.Translation=="Открыть окно"&&waitingRow.Candidate==null,
                "a fresh direct answer displays even when the dictionary revision is unchanged");
            var oldHash=frame.Signature();
            using(var g=Graphics.FromImage(original))g.FillRectangle(Brushes.Green,390,5,85,80);
            var background=new Frame(original);
            live.ObserveMotion(321,false);
            Require(background.Signature()!=oldHash&&live.qualityEpoch==0&&live.reviewAfter==320&&live.StillHere(proof,background),
                "moving background outside text does not reset stationary label");
            live.ObserveMotion(330,true);
            long epoch=live.qualityEpoch;
            live.ObserveMotion(360,true);
            live.ObserveMotion(390,false);
            Require(epoch!=0&&epoch==live.qualityEpoch&&!e.Reviewed&&live.ocrDirty,"one scroll cancellation allows a new review after settle");
            using var blank=new Bitmap(600,150,PixelFormat.Format32bppRgb);
            var replaced=new Frame(blank);
            live.CommitReview(answer,replaced,850);
            Require(e.Translation=="Открыть окно"&&!e.Refined,"changed frame rejects late result");
            e.LastMovedAt=600;
            live.CommitReview(answer,frame,950);
            Require(!e.Refined,"motion invalidates queued result");
            e.LastMovedAt=0;
            live.reviewQueue.Enqueue(proof);live.reviewAnswers.Enqueue(answer);
            live.CancelReview(1020);
            Require(live.reviewQueue.Count==0&&live.reviewAnswers.Count==0&&live.qualityEpoch!=0,"scene change clears refinement work");
            if(live.lex.InDictionary(e.Source.Text))throw new InvalidOperationException("choose a non-dictionary fixture");
            live.CommitReview(answer,frame,1510);
            Require(e.Refined&&e.Translation==answer.Text&&live.active.Count==1,"verified replacement keeps one tracked line");
            // Exercise the same presentation path even with Windows animations disabled.
            e.Previous=new PreviousTile(p,"Открыть окно",Point.Empty,1510);
            foreach(var ms in new[]{0,28,52,80,106}){
                using var dst=new Bitmap(600,150,PixelFormat.Format32bppPArgb);
                live.tiles.BeginFrame();
                Require(live.PresentChange(e,answer.Text,1510+ms,dst),"render change "+ms);
                live.tiles.EndFrame();
                using var shown=(Bitmap)original.Clone();
                using(var g=Graphics.FromImage(shown))g.DrawImageUnscaled(dst,Point.Empty);
                shown.Save(Path.Combine(dir,"blend-"+ms+".png"),ImageFormat.Png);
                Require(p.Mask.Count(m=>dst.GetPixel(m.X,m.Y).A>200)>p.Mask.Length*0.9,"old glyphs covered "+ms);
            }
            Require(e.Previous==null,"fade is bounded");
            using var slow=new Offline(false,careful:true,shareDictionary:live.lex);
            string sample="The next train will arrive at the central station before midnight.";
            int revision=live.lex.AnswerRevision;
            var coldStart=System.Diagnostics.Stopwatch.StartNew();
            live.lex.Fill([sample]).GetAwaiter().GetResult();
            report.WriteLine("fastFirstMs="+coldStart.ElapsedMilliseconds);
            Require(live.lex.AnswerRevision!=revision,"new model output wakes waiting labels");
            var fast=live.lex.Translate(sample);
            long nowIdle=Environment.TickCount64;
            Require(live.lex.TrimAt(nowIdle)==0&&live.lex.TrimAt(nowIdle+19000)>0&&
                live.lex.TrimAt(nowIdle+20000)==0&&live.lex.Translate(sample)==fast,
                "detach idle local process once, keep previous translations");
            const string restart="Tomorrow we will travel from the old station to the coast.";
            live.lex.Fill([restart]).GetAwaiter().GetResult();
            Require(!string.IsNullOrEmpty(live.lex.Translate(restart)),"worker restarts on a new sentence after release");
            live.lex.Dispose();
            coldStart.Restart();
            slow.Fill([sample]).GetAwaiter().GetResult();
            report.WriteLine("reviewFirstMs="+coldStart.ElapsedMilliseconds);
            var fine=slow.Translate(sample);
            Require(!string.IsNullOrEmpty(fast)&&!string.IsNullOrEmpty(fine),
                "independent greedy and beam decoders return a translation");
            report.WriteLine("fast="+fast);report.WriteLine("careful="+fine);
            report.WriteLine("engine="+(slow.UsingOpus?"OPUS-MT":"Bergamot"));
            if(Offline.HasOpus)Require(slow.UsingOpus,"optional OPUS worker responds");
            using var sceneEngine=new Offline(false);
            foreach(string name in new[]{"menu.png","dialog.png","settings.png"}){
                string file=Path.Combine(dir,name);
                if(File.Exists(file))VerifyStill(file,sceneEngine,slow,report,Require);
            }
        }catch(Exception ex){Require(false,ex.ToString());}
        report.WriteLine("Errors="+errors);
        return errors==0?0:1;
    }
}
