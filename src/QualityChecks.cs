using System.Drawing.Imaging;
namespace LocalLens;

internal sealed partial class Live
{
    // Hidden test harness: no keyboard registration, screen reads or activation.
    private Live(bool testsOnly,Layer testLayer){
        layer=testLayer;
        area=new Rectangle(0,0,600,150);
        sourceSetting=effectiveSource="en";targetSetting="ru";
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
        var raw=live.nativeOcr.ReadBilingual(source)??live.nativeOcr.Read(source)??new();
        var initial=ExtractPatches(f,raw,false,"en");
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
            dst.Save(stem+suffix+".png",ImageFormat.Png);
            return count;
        }
        Fill();
        int before=Paint("-fast");
        var second=AllowSecondRead(raw)?SecondRead.Scan(f,live.reviewReader,raw,()=>false):new();
        var patches=ExtractPatches(f,second,false,"en");
        for(int i=0;i<patches.Count;i++)patches[i]=SurveyForPaint(f,patches[i],patches);
        live.MergeReview(f,patches,2000);
        Fill();
        while(live.reviewQueue.TryDequeue(out var fix)){
            string normalized=ReviewRules.Normalize(fix.Patch.Text);
            careful.Fill([normalized]).GetAwaiter().GetResult();
            if(careful.Translate(normalized) is string text)
                live.reviewAnswers.Enqueue(new ReviewAnswer(fix,ReviewRules.RestoreCase(fix.Patch.Text,text)));
        }
        while(live.reviewAnswers.TryDequeue(out var answer))live.CommitReview(answer,f,3000);
        int after=Paint("-refined");
        report.WriteLine($"scene {Path.GetFileName(file)} raw={raw.Count} first={before} second={second.Count} final={after}");
        require(after>=before&&after!=0,"still scene retains its visible text");
        if(Path.GetFileName(file)=="menu.png"){
            string[] menu={"Campaigns","Multiplayer","Load","Add-ons","Achievements","Map Editor","Community","Preferences","Help","Quit"};
            require(menu.All(name=>live.active.Exists(e=>e.Painted&&name.Equals(e.Source.Text,StringComparison.OrdinalIgnoreCase))),
                "all ten menu labels tracked, translated and drawn");
        }
        File.WriteAllLines(stem+"-lines.tsv",live.active.Select(e=>$"{e.Source.Text}\t{e.Translation}\t{e.Painted}\t{e.Refined}"));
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
            TileDissolve.Tests(Require);
            SecondReadTests.Run(Require);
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
            var proof=new ReviewItem(e,p,Point.Empty,false);
            var answer=new ReviewAnswer(proof,"Открыть новое окно");
            live.reviewAfter=320;
            Require(live.StillHere(proof,frame),"current pixels accepted");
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
            using var slow=new Offline(false,careful:true);
            string sample="The next train will arrive at the central station before midnight.";
            live.lex.Fill([sample]).GetAwaiter().GetResult();
            var fast=live.lex.Translate(sample);
            live.lex.Dispose();
            slow.Fill([sample]).GetAwaiter().GetResult();
            var fine=slow.Translate(sample);
            Require(!string.IsNullOrEmpty(fast)&&!string.IsNullOrEmpty(fine),
                "independent greedy and beam decoders return a translation");
            report.WriteLine("fast="+fast);report.WriteLine("careful="+fine);
            slow.Dispose();
            using var sceneEngine=new Offline(false);
            foreach(string name in new[]{"menu.png","dialog.png","settings.png"}){
                string file=Path.Combine(dir,name);
                if(File.Exists(file))VerifyStill(file,sceneEngine,sceneEngine,report,Require);
            }
        }catch(Exception ex){Require(false,ex.ToString());}
        report.WriteLine("Errors="+errors);
        return errors==0?0:1;
    }
}
