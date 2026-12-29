using System.Drawing.Text;
namespace LocalLens;
internal static class Checks
{
    internal static int Run(string path,bool motionOnly=false)
    {
        Directory.CreateDirectory(path);
        using var report=new StreamWriter(Path.Combine(path,"report.txt"));
        int errors=0;
        void Require(bool ok,string name){report.WriteLine((ok?"OK ":"FAIL ")+name);if(!ok)errors++;}
        try{
            TrackingBench.Run(Require,report);
            FaceMatcher.Tests(Require);
            var flowTimer=System.Diagnostics.Stopwatch.StartNew();
            SignFlowTests.Run(Require);
            report.WriteLine($"Sign flow synthetic suite {flowTimer.Elapsed.TotalMilliseconds:F2} ms including fixture generation");
            Live.VerifyFrameRules(Require);
            Live.VerifyPacing(Require);
            Live.VerifyScrollReturn(Require);
            Live.VerifyCommandInk(Require);
            Live.VerifyCameraPacing(Require);
            Live.VerifyGameFrame(Require);
            DesktopDecisionChecks.Run(Require);
            TileGraceChecks.Run(Require);
            using(var markers=new Bitmap(24,16))
            using(var g=Graphics.FromImage(markers)){
                for(int width=2;width<10;width++)Effects.Pending(g,new Rectangle(2,1,width,10),100,true);
                Require(markers.GetPixel(2,10).A>0,"narrow pending label animates safely");
            }
            ProbeTests.Run(Require);
            ScanFrameTests.Run(Require);
            StressChecks.Run(Require,report);
            ScrollRowsTests.Run(Require);
            Require(WindowsText.PreferBilingual("auto")&&WindowsText.PreferBilingual("ru")&&
                !WindowsText.PreferBilingual("ja")&&!WindowsText.PreferBilingual("zh_hant"),
                "OCR does not run an unused Latin pass for a CJK source");
            Require(WindowsText.RepairInitialZero("0ptions")=="Options"&&
                WindowsText.RepairInitialZero("0xFFD0")=="0xFFD0","OCR menu repair preserves codes");
            using(var levelLabelFixture=new Bitmap(330,76)){
                using(var flatGraphics=Graphics.FromImage(levelLabelFixture)){
                    flatGraphics.Clear(Color.RoyalBlue);
                    flatGraphics.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var labelFixtureFont=new Font("Segoe UI",42,FontStyle.Bold,GraphicsUnit.Pixel);
                    flatGraphics.DrawString("Settings",labelFixtureFont,Brushes.White,14,9);
                }
                var flatFixtureFrame=new Frame(levelLabelFixture);
                var flatLabel=LabelPatch.Extract(flatFixtureFrame,new Rectangle(6,4,284,68),"Settings",false);
                Require(flatLabel!=null&&flatLabel.WithPlane(flatFixtureFrame).Plane==null,"level mixed case stays horizontal");
            }
            using(var fallback=new FontFamily("Segoe UI")){
                Require(ReferenceEquals(FontHints.Resolve("unknown-local-family-827",fallback),fallback),"missing font fallback");
                Require(FontHints.Resolve("Arial",fallback).Name=="Arial","native Arial family");
            }
            LayoutTests.Run(Require);
            MenuChecks.Run(path,Require);
            NativeGlyphs.Run(Require);
            var shared=new Frame(new Size(321,97),out var surface);
            using(surface){
                using(var g=Graphics.FromImage(surface))g.Clear(Color.Navy);
                using var independent=shared.Snapshot();
                using(var g=Graphics.FromImage(surface))g.Clear(Color.Red);
                Require(shared.At(320,96)==0xff0000&&independent.GetPixel(320,96).B==128,$"shared capture and isolated scan {shared.At(320,96):X6} {independent.GetPixel(320,96)}");
                GC.KeepAlive(shared);
            }
            using(var src=new Bitmap(330,120)){
                using(var g=Graphics.FromImage(src)){
                    g.Clear(Color.Navy);
                    using var font=new Font("Segoe UI",18f);
                    g.DrawString("Settings",font,Brushes.White,36,22);
                }
                var p=LabelPatch.Extract(new Frame(src),new Rectangle(26,15,155,55),"Settings",true);
                Require(p!=null,"tile source");
                if(p!=null){
                    var tiles=new LineTiles();
                    foreach(var (delta,label) in new[]{(Point.Empty,"Опции"),(new Point(47,32),"Опции"),(new Point(-9,-7),"Меню")}){
                        using var a=new Bitmap(330,120,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        using var b=new Bitmap(330,120,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        tiles.BeginFrame();
                        bool ok=tiles.Draw(a,p,label,delta)&&(Motion.ShiftX(p,delta.X) with{Text=label}).Paint(b,delta.Y);
                        tiles.EndFrame();
                        int mismatch=0;
                        for(int y=0;y<a.Height;y++)for(int x=0;x<a.Width;x++)
                            if(a.GetPixel(x,y)!=b.GetPixel(x,y))mismatch++;
                        Require(ok&&mismatch<10,$"tile moves and refreshes {delta} diff {mismatch}");
                    }
                    tiles.Clear();
                }
            }
            using(var sign=new Bitmap(400,130)){
                using(var g=Graphics.FromImage(sign)){
                    g.Clear(Color.Navy);
                    using var outline=new System.Drawing.Drawing2D.GraphicsPath();
                    outline.AddString("SETTINGS MENU",FontFamily.GenericSansSerif,1,44,Point.Empty,StringFormat.GenericTypographic);
                    outline.Warp(new PointF[]{new(24,18),new(364,58),new(24,66),new(364,92)},outline.GetBounds());
                    g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillPath(Brushes.White,outline);
                }
                var f=new Frame(sign);
                var patch=LabelPatch.Extract(f,new Rectangle(21,15,347,81),"SETTINGS MENU",false)?.WithPlane(f);
                Require(patch?.Plane!=null,"perspective detected on sloped sign");
                if(patch?.Plane!=null){
                    using var overlay=new Bitmap(400,130,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    var tiles=new LineTiles();
                    Require(tiles.Draw(overlay,patch,"МЕНЮ НАСТРОЕК",Point.Empty),"perspective tile");
                    tiles.Clear();
                    double mean(int left,int right){
                        double sum=0,n=0;
                        for(int x=left;x<right;x++)for(int y=0;y<130;y++)
                            if(overlay.GetPixel(x,y).R>150){sum+=y;n++;}
                        return sum/n;
                    }
                    double rise=mean(255,370)-mean(18,132);
                    Require(rise>13&&rise<35,$"perspective rendered slope {rise:F1}");
                    using var g=Graphics.FromImage(sign);
                    g.DrawImageUnscaled(overlay,0,0);
                    sign.Save(Path.Combine(path,"perspective.png"));
                }
            }
            if(motionOnly)return errors==0?0:2;
            using var dict=new Offline(false);
            Live.VerifyRasterMenu(path,dict,Require);
            const string unseen="Please bring the green notebook to the railway station tomorrow.";
            Require(dict.Translate(unseen)==null,"no cached inference fixture");
            var timer=System.Diagnostics.Stopwatch.StartNew();
            dict.Fill(new[]{unseen}).GetAwaiter().GetResult();
            timer.Stop();
            report.WriteLine("Cold ms "+timer.ElapsedMilliseconds);
            Require(dict.Translate(unseen)?.Any(c=>c>='А'&&c<='я')==true,"local model");
            report.WriteLine(dict.Translate(unseen));
            Require(dict.Translate("Press any key to continue")?.Contains("клавиш")==true,"game prompt");
            Require(dict.Translate("Settings")=="Настройки","Settings");
            Require(dict.Translate("Control Bindings")=="Назначение кнопок","controller mapping");
            Require(dict.Translate("Storage and Saves")=="Данные и сохранения","save menu");
            Require(dict.Translate("Settings...")?.StartsWith("Настройки")==true,"ellipsis");
            Require(dict.Translate("Save Ctrl+S")?.EndsWith("Ctrl+S")==true,"key preserved");
            Require(dict.Translate("Save changes")!=null,"Save changes");
            Require(dict.Translate("xyzzy 8617")==null,"unknown");
            Require(dict.Translate("Use the lever next to the stone archway.")=="Используйте рычаг рядом с каменной аркой.","grammar lever");
            Require(dict.Translate("Load Game")=="Загрузить игру"&&dict.Translate("Save Game")=="Сохранить игру","context load/save");
            Require(dict.Translate("Back")=="Назад"&&dict.Translate("Apply")=="Применить"&&dict.Translate("Resume")=="Продолжить"&&
                dict.Translate("Settings")=="Настройки"&&dict.Translate("Controls")=="Управление"&&dict.Translate("Quit")=="Выйти"&&
                dict.Translate("Close")=="Закрыть"&&dict.Translate("Slot")=="Слот"&&dict.Translate("Party")=="Группа","context menu pairs");
            Require(dict.Translate("Download now")=="Скачать","short action label");
            Require(dict.Translate("Настройки")==null&&dict.Draft("Настройки")==null,"Russian source never reaches model");
            Require(SourceLanguage.IsCyrillicHeavy("Главная идея, которую я заложил в задание, — пользователь должен забывать, что переводчик включён."),"Cyrillic source guard");
            Require(!SourceLanguage.IsCyrillicHeavy("Settings | Resume | New Game | Cancel"),"English source is not Cyrillic-heavy");
            Require(SourceLanguage.DetectAutoSource(new[]{"Настройки","Профиль","Play","Settings"},"ru")=="en","auto target ru prefers English in mixed UI");
            Require(SourceLanguage.DetectAutoSource(new[]{"Настройки","Профиль"},"ru")=="ru","auto target ru detects Russian only");
            Require(SourceLanguage.DetectAutoSource(new[]{"Settings","Play"},"en")=="en","auto target en sees English target");
            Require(SourceLanguage.DetectAutoSource(new[]{"Settings","Play","Настройки"},"en")=="ru","auto target en prefers Russian");
            Require(SourceLanguage.AcceptsText("Settings","en")&&!SourceLanguage.AcceptsText("Настройки","en")&&
                !SourceLanguage.AcceptsText("Настройки и язык","en"),"auto en filters out Russian UI lines");
            Require(SourceLanguage.LooksGarbled("r naBHafi VIAefi, KOTOP)ft0 3aJIOXVlJ1 B 3aaaHL.ne | nonb30BaTeJ1b AOJ1>KeH"),"garbled Latin fallback guard");
            Require(!SourceLanguage.LooksGarbled("Settings | Resume | New Game | Cancel | Audio Settings | Control Bindings | Save changes | Download now"),"clean English not flagged garbled");
            using(var ruShot=new Bitmap(360,80,System.Drawing.Imaging.PixelFormat.Format32bppRgb)){
                using(var g=Graphics.FromImage(ruShot)){
                    g.Clear(Color.FromArgb(20,22,26));
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var fnt=new Font("Segoe UI",26f,GraphicsUnit.Pixel);
                    g.DrawString("Настройки",fnt,Brushes.White,12f,16f);
                }
                var bilingual=new WindowsText();
                var ruRead=Task.Run(()=>bilingual.ReadBilingual(ruShot)).GetAwaiter().GetResult();
                Require(ruRead!=null&&SourceLanguage.IsCyrillicHeavy(string.Join(" ",ruRead.Select(x=>x.Text))),"bilingual OCR returns Cyrillic for Russian");
                using var enShot=new Bitmap(360,80,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using(var g=Graphics.FromImage(enShot)){
                    g.Clear(Color.FromArgb(20,22,26));
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var fnt=new Font("Segoe UI",26f,GraphicsUnit.Pixel);
                    g.DrawString("Settings",fnt,Brushes.White,12f,16f);
                }
                var enRead=Task.Run(()=>bilingual.ReadBilingual(enShot)).GetAwaiter().GetResult();
                string enText=enRead==null?"":string.Join(" ",enRead.Select(x=>x.Text));
                Require(enText.Contains("Settings")&&!SourceLanguage.ContainsCyrillic(enText),"bilingual OCR reads English");
                using var mixedShot=new Bitmap(520,190,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using(var mg=Graphics.FromImage(mixedShot)){
                    mg.Clear(Color.FromArgb(20,22,26));
                    mg.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var f1=new Font("Segoe UI",28f,FontStyle.Bold,GraphicsUnit.Pixel);
                    mg.DrawString("Настройки",f1,Brushes.White,20f,20f);
                    mg.DrawString("Settings",f1,Brushes.White,20f,110f);
                }
                var mixedRead=Task.Run(()=>bilingual.ReadBilingual(mixedShot)).GetAwaiter().GetResult();
                string mixedText=mixedRead==null?"":string.Join(" | ",mixedRead.Select(x=>x.Text));
                report.WriteLine("mixed OCR: "+mixedText);
                Require(mixedRead!=null&&mixedRead.Any(x=>SourceLanguage.AcceptsText(x.Text,"en")),"bilingual OCR reads English line from mixed surface");
                Require(SourceLanguage.DetectAutoSource(mixedRead!.Select(x=>x.Text),"ru")=="en","mixed RU UI + EN image resolves EN for RU target");
            }

            // ---- Language labels, selection geometry and scroll estimation ----
            Require(!LanguagePacks.PairLabel("en","ru").Contains('→')&&!LanguagePacks.RouteLabel("en","ru").Contains('→'),
                "language labels avoid unicode arrow glyphs");
            {
                var lines=new List<SelectionLine>{
                    new(new Rectangle(10,10,180,22),"Настройки"),
                    new(new Rectangle(10,42,180,22),"Сохранить игру")
                };
                var hit0=TextSelection.Hit(lines,new Point(30,20),false);
                Require(hit0 is (0,>=0),"selection hit first line");
                var whole=TextSelection.Build(lines,0,0,0,lines[0].Text.Length);
                Require(whole.Text=="Настройки"&&whole.Rects.Count==1,"selection returns translation text");
                var word=TextSelection.WordAt(lines[0],3);
                Require(word==(0,9),"word selection bounds");
                var cross=TextSelection.Build(lines,0,3,1,9);
                Require(cross.Text=="тройки\nСохранить","multiline translation selection");
                var reverse=TextSelection.Build(lines,1,9,0,3);
                Require(reverse.Text==cross.Text,"reverse selection normalized");
                var emptySel=TextSelection.Build(lines,0,2,0,2);
                Require(emptySel.Text.Length==0&&emptySel.Rects.Count==0,"empty selection");
                var clamped=TextSelection.Hit(lines,new Point(400,300),true);
                Require(clamped is (1,int lenEnd)&&lenEnd==lines[1].Text.Length,"selection clamps to nearest line end");
            }
            {
                using var page=new Bitmap(420,260,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using(var g=Graphics.FromImage(page)){
                    g.Clear(Color.FromArgb(24,28,36));
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var fnt=new Font("Segoe UI",18,GraphicsUnit.Pixel);
                    int y=8;
                    foreach(string label in new[]{"Settings","Resume","New Game","Controls","Save changes","Download now","Audio","Language","Keyboard","Display"}){
                        g.DrawString(label,fnt,Brushes.White,18,y);
                        y+=23;
                    }
                }
                Bitmap Shift(Bitmap src,int dy){
                    var b=new Bitmap(src.Width,src.Height,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using var g=Graphics.FromImage(b);
                    g.Clear(Color.FromArgb(24,28,36));
                    g.DrawImageUnscaled(src,0,dy);
                    return b;
                }
                var probe=new ScrollProbe();
                var f0=new Frame(page);
                Require(probe.Measure(f0,out _)==0,"scroll probe baseline");
                using var up=Shift(page,-37);
                int shiftUp=probe.Measure(new Frame(up),out double confUp);
                if(shiftUp!=-37||confUp<=0)report.WriteLine($"scroll probe up shift={shiftUp} conf={confUp:0.00}");
                Require(shiftUp==-37&&confUp>0,"scroll probe detects upward content shift");
                int still=probe.Measure(new Frame(up),out _);
                Require(still==0,"scroll probe static frame");
                using var down=Shift(up,37);
                int shiftDown=probe.Measure(new Frame(down),out double confDown);
                if(shiftDown!=37)report.WriteLine($"scroll probe down shift={shiftDown} conf={confDown:0.00}");
                Require(shiftDown==37,"scroll probe detects downward content shift");
                using var blank=new Bitmap(420,260,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using(var g=Graphics.FromImage(blank))g.Clear(Color.FromArgb(24,28,36));
                Require(probe.Measure(new Frame(blank),out double confBlank)==0&&confBlank==0,"scroll probe ignores scene change");
            }

            // ---- QuickSettings persistence, OpenCode Go client, image parsing ----
            {
                string temp=Path.Combine(path,"quick-test.tsv");
                var defaults=QuickSettings.Load(Path.Combine(path,Guid.NewGuid().ToString("N")+".tsv"));
                Require(!defaults.Enabled&&defaults.ApiKey.Length==0,"new profile uses local mode without external credentials");
                var qs=new QuickSettings{Enabled=false,Model="hy4",ApiKey="sk-test-key",Target="de"};
                qs.Save(temp);
                var loaded=QuickSettings.Load(temp);
                Require(!loaded.Enabled&&loaded.Model=="hy4"&&loaded.ApiKey=="sk-test-key"&&loaded.Target=="de","quick settings roundtrip");
                Require(QuickSettings.NormalizeModel("unknown")==QuickSettings.DefaultModel&&QuickSettings.NormalizeModel("HY4")=="hy4","quick model normalization");
                try{File.Delete(temp);}catch{}
                try
                {
                    OpenCodeClient.TranslateTextAsync("","hy4","Hello","ru").GetAwaiter().GetResult();
                    Require(false,"missing OpenCode key rejected");
                }
                catch(OpenCodeException ex){ Require(ex.Message.Contains("ключ",StringComparison.OrdinalIgnoreCase),"missing OpenCode key rejected"); }

                var good=new MockServer(200,"{\"choices\":[{\"message\":{\"content\":\"Привет, мир\"}}]}");
                OpenCodeClient.EndpointOverride=$"http://127.0.0.1:{good.Port}/v1/chat/completions";
                try
                {
                    string translated=OpenCodeClient.TranslateTextAsync("sk-test","hy4","Hello world","ru").GetAwaiter().GetResult();
                    good.WaitAsync().GetAwaiter().GetResult();
                    Require(translated=="Привет, мир","OpenCode Go mock translation");
                    Require(good.Headers.Contains("Authorization: Bearer sk-test",StringComparison.OrdinalIgnoreCase)&&
                            good.Headers.Contains("x-opencode-session",StringComparison.OrdinalIgnoreCase),"OpenCode Go auth and session headers");
                    Require(good.Body.Contains("\"model\":\"hy4\"")&&good.Body.Contains("Hello world")&&good.Body.Contains("Русский"),
                        "OpenCode Go text request payload");
                }
                finally{ good.Dispose(); OpenCodeClient.EndpointOverride=null; }

                string inner="{\"blocks\":[{\"text\":\"Hello\",\"translation\":\"Привет\",\"box\":[100,200,400,120]}]}";
                string imageResponse=System.Text.Json.JsonSerializer.Serialize(new{choices=new[]{new{message=new{content=inner}}}});
                var imgSrv=new MockServer(200,imageResponse);
                OpenCodeClient.EndpointOverride=$"http://127.0.0.1:{imgSrv.Port}/v1/chat/completions";
                try
                {
                    var blocks=OpenCodeClient.TranslateImageAsync("sk-test","deepseek-v4.1-flash",new byte[]{1,2,3},800,400,"ru").GetAwaiter().GetResult();
                    imgSrv.WaitAsync().GetAwaiter().GetResult();
                    Require(blocks.Count==1&&blocks[0].Translation=="Привет"&&blocks[0].Box.Width>0.39f&&blocks[0].Box.Width<0.41f,
                        "OpenCode Go mock image blocks");
                    Require(imgSrv.Body.Contains("data:image/png;base64,AQID")&&imgSrv.Body.Contains("image_url")&&imgSrv.Body.Contains("deepseek-v4.1-flash"),
                        "OpenCode Go image request payload");
                }
                finally{ imgSrv.Dispose(); OpenCodeClient.EndpointOverride=null; }

                var badSrv=new MockServer(401,"{\"error\":{\"type\":\"authentication_error\",\"code\":\"api_key_expired\",\"message\":\"This API key has expired\"}}");
                OpenCodeClient.EndpointOverride=$"http://127.0.0.1:{badSrv.Port}/v1/chat/completions";
                try
                {
                    OpenCodeClient.TranslateTextAsync("sk-expired","hy4","Hello","ru").GetAwaiter().GetResult();
                    Require(false,"OpenCode 401 mapped");
                }
                catch(OpenCodeException ex){ Require(ex.Message.Contains("истёк",StringComparison.OrdinalIgnoreCase)||ex.Message.Contains("недействител",StringComparison.OrdinalIgnoreCase),"OpenCode 401 mapped"); }
                finally{ badSrv.Dispose(); OpenCodeClient.EndpointOverride=null; }

                string fenced="Вот результат:\n```json\n{\"blocks\":[{\"text\":\"One\",\"translation\":\"Один\",\"box\":{\"x\":100,\"y\":200,\"w\":300,\"h\":100}},"+
                    "{\"text\":\"Two\",\"translation\":\"Два\",\"box\":[100,650,300,100]}]}\n```";
                var parsed=ImageTranslationParser.Parse(fenced,800,400);
                Require(parsed.Count==2&&parsed[0].Translation=="Один"&&parsed[1].Translation=="Два"&&Math.Abs(parsed[0].Box.X-0.1f)<0.001f&&
                    Math.Abs(parsed[0].Box.Width-0.3f)<0.001f,"image translation JSON parser");
                Require(ImageTranslationRenderer.JoinText(parsed)=="Один\nДва","image translation text join");
                using var sourceImg=new Bitmap(320,160,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using(var g=Graphics.FromImage(sourceImg))g.Clear(Color.FromArgb(20,26,36));
                var blocks2=new List<ImageTranslationBlock>{
                    new("Hi","Привет",new RectangleF(0.08f,0.12f,0.36f,0.22f)),
                    new("Open","Открыть",new RectangleF(0.52f,0.55f,0.38f,0.24f))
                };
                using var translatedImg=ImageTranslationRenderer.RenderTranslatedImage(sourceImg,blocks2);
                using var layoutImg=ImageTranslationRenderer.RenderTextLayout(sourceImg,blocks2);
                Require(translatedImg.Width==320&&translatedImg.Height==160&&layoutImg.Width==320&&layoutImg.Height==160,
                    "image translation render size");
                int changed=0;
                for(int y=0;y<160;y++)for(int x=0;x<320;x++)
                    if(Frame.Diff(translatedImg.GetPixel(x,y).ToArgb()&0xffffff,sourceImg.GetPixel(x,y).ToArgb()&0xffffff)>4)changed++;
                Require(changed>200,"translated image paints translated blocks");
                Require(Frame.Diff(layoutImg.GetPixel(5,5).ToArgb()&0xffffff,sourceImg.GetPixel(5,5).ToArgb()&0xffffff)>8,"text layout has its own background");
            }
            foreach(string phrase in new[]{"The summer festival will start tomorrow morning.","There are three empty bottles in the kitchen.","Follow the narrow path through the old forest.","Find the hidden passage behind the wooden table."}){
                timer.Restart(); dict.Fill(new[]{phrase}).GetAwaiter().GetResult();
                report.WriteLine("Warm ms "+timer.ElapsedMilliseconds+" "+dict.Translate(phrase));
            }
            string[] nouns={"cat","guard","merchant","traveler","child","singer","painter","farmer"};
            string[] verbs={"opens","finds","carries","watches","repairs","follows","draws","hides"};
            string[] objects={"the old gate","a silver key","the wooden bridge","a small lantern","the hidden map","a glass bottle","the quiet garden","a heavy box"};
            int sample=0;
            foreach(string noun in nouns)
                foreach(string verb in verbs){
                    if(sample>=30)break;
                    string phrase=$"The {noun} {verb} {objects[sample%objects.Length]} near the river.";
                    timer.Restart(); dict.Fill(new[]{phrase}).GetAwaiter().GetResult();
                    report.WriteLine($"WarmSample ms={timer.ElapsedMilliseconds} ok={dict.Translate(phrase)!=null}");
                    sample++;
                }
            timer.Restart();for(int i=0;i<10000;i++)dict.Translate("Settings");
            report.WriteLine("10k hits ms "+timer.Elapsed.TotalMilliseconds);
            using var ocr=new Recognition();
            using var image=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using(var g=Graphics.FromImage(image)){
                g.Clear(Color.White);
                g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                using var font=new Font("Segoe UI",30,GraphicsUnit.Pixel);
                g.DrawString("Settings",font,Brushes.Black,35,38);
                g.DrawString("Save changes",font,Brushes.Black,35,122);
                g.DrawString("Cancel",font,Brushes.Black,35,206);
            }
            var frame=new Frame(image);
            var results=ocr.Read(image);
            using var layer=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var shifted=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using(var g=Graphics.FromImage(shifted)){g.Clear(Color.White);g.DrawImageUnscaled(image,0,-24);}
            var scroll=new Frame(shifted);
            using var empty=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            var gone=new Frame(empty);
            int painted=0;
            foreach(var (text,box) in results){
                report.WriteLine(text+" "+box);
                if(dict.Translate(text) is not string tr)continue;
                var patch=MaskRefiner.Extract(frame,box,tr,false);
                if(patch==null)continue;
                Require(Motion.Track(patch,frame,Point.Empty)==Point.Empty,"static");
                Require(Motion.Track(patch,scroll,Point.Empty)==new Point(0,-24),"scroll");
                Require(Motion.Track(patch,gone,Point.Empty)==null,"scene");
                int missed=0;
                for(int y=box.Top-1;y<=box.Bottom;y++)
                    for(int x=box.Left-1;x<=box.Right;x++)
                        if(Frame.Diff(frame.At(x,y),0xffffff)>32&&!patch.Mask.Any(m=>m.X==x&&m.Y==y))missed++;
                Require(missed==0,"no source ink left "+text+" "+missed);
                patch.Paint(layer,0); painted++;
                Require(patch.Mask.All(p=>layer.GetPixel(p.X,p.Y).A==255),"source mask fully covered "+text);
                var leftMask=patch.Mask.FirstOrDefault(m=>m.X==patch.Box.Left);
                var rightMask=patch.Mask.FirstOrDefault(m=>m.X==patch.Box.Right-1);
                int rightCover=Array.FindLastIndex(patch.Mask,m=>m.X==patch.Box.Right-1);
                bool rightOk=rightCover>=0&&layer.GetPixel(patch.Box.Right,patch.Mask[rightCover].Y).A==255;
                bool leftOk=leftMask.Y!=0?layer.GetPixel(patch.Box.Left-1,leftMask.Y).A==255:true;
                Require(leftMask.X!=patch.Box.Left||leftOk,"cover plate 1px wider left "+text);
                Require(rightCover<0||rightOk,"cover plate 1px wider right "+text);
                using var offsetLayer=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                patch.Paint(offsetLayer,-24);
                Require(patch.Mask.All(p=>offsetLayer.GetPixel(p.X,p.Y-24).A==255),"mask follows scroll "+text);
                int stray=0;
                var bound=patch.Box;bound.Offset(0,-24);bound.Inflate(1,0);
                for(int yy=0;yy<offsetLayer.Height;yy++)for(int xx=0;xx<offsetLayer.Width;xx++)
                    if(!bound.Contains(xx,yy)&&offsetLayer.GetPixel(xx,yy).A!=0)stray++;
                Require(stray==0,"no pixels outside capsule cover bounds "+text+" "+stray);
            }
            Require(painted==3,"3 translated labels");
            using(var effects=new Bitmap(620,320,System.Drawing.Imaging.PixelFormat.Format32bppPArgb)){
                using(var g=Graphics.FromImage(effects)){
                    Effects.Veil(g,effects.Size);
                    Effects.Pending(g,new Rectangle(40,40,120,25),0);
                }
                int veilAlpha=effects.GetPixel(10,10).A;
                Require(effects.GetPixel(45,50).A==veilAlpha,"pending leaves original readable");
                Require(effects.GetPixel(45,64).A>veilAlpha,"pending thin underline");
                using(var g=Graphics.FromImage(effects)){
                    g.Clear(Color.Transparent);
                    Effects.Pending(g,new Rectangle(40,40,120,25),200,true);
                }
                int glint=0;
                for(int x=40;x<160;x++)if(effects.GetPixel(x,64).A>150)glint++;
                Require(glint>0,"pending translating glint");
                using(var g=Graphics.FromImage(effects)){g.Clear(Color.Transparent);Effects.Blink(g,effects.Size,.5);}
                Require(effects.GetPixel(310,160).A>245,"blink closed");
            }
            Require(layer.GetPixel(10,10).A==0,"transparent margin");
            image.Save(Path.Combine(path,"source.png"));
            using(var g=Graphics.FromImage(image))g.DrawImageUnscaled(layer,0,0);
            image.Save(Path.Combine(path,"render.png"));
            using(var dark=new Bitmap(520,215,System.Drawing.Imaging.PixelFormat.Format32bppRgb)){
                using(var g=Graphics.FromImage(dark)){
                    g.Clear(Color.FromArgb(25,31,42));
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    foreach(int h in new[]{14,20,36}){
                        using var font=new Font("Segoe UI",h,GraphicsUnit.Pixel);
                        g.DrawString("New Game",font,Brushes.White,30,h==14?20:h==20?68:128);
                    }
                }
                var f=new Frame(dark);
                // Mixed scroll: fixed header and document content move independently.
                using var mixed=(Bitmap)dark.Clone();
                using(var mg=Graphics.FromImage(mixed)){
                    using var fill=new SolidBrush(Color.FromArgb(25,31,42));
                    mg.FillRectangle(fill,0,50,520,165);
                    mg.DrawImage(dark,new Rectangle(0,68,520,147),new Rectangle(0,50,520,147),GraphicsUnit.Pixel);
                }
                var moved=new Frame(mixed);
                var header=LabelPatch.Extract(f,new Rectangle(26,18,95,24),"Новая игра",true);
                var body=LabelPatch.Extract(f,new Rectangle(26,64,140,35),"Новая игра",true);
                if(body!=null)report.WriteLine($"weight body avgRun={LabelPatch.AverageRun(body.Mask,body.Box):0.00} h={body.Box.Height} bold={body.Bold}");
                Require(body!=null&&!body.Bold,"regular weight detection");
                Require(header!=null&&Motion.Track(header,moved,Point.Empty)==Point.Empty,"pinned header");
                Require(body!=null&&Motion.Track(body,moved,Point.Empty)==new Point(0,18),"independent content scroll");
                Require(header!=null&&Motion.Follow(header,moved,Point.Empty,0,18)==Point.Empty,"scroll follow keeps pinned header");
                Require(body!=null&&Motion.Follow(body,moved,Point.Empty,0,18)==new Point(0,18),"scroll follow moves content label");
                using(var changed=new Bitmap(dark)){
                    using(var cg=Graphics.FromImage(changed)){
                        using var brush=new SolidBrush(Color.FromArgb(25,31,42));
                        cg.FillRectangle(brush,26,64,140,35);
                    }
                    Require(body!=null&&Motion.Track(body,new Frame(changed),Point.Empty)==null,"no ghost on content removal");
                }
                if(body!=null){
                    // 2D diagonal jump beyond the local box is found through the velocity hint.
                    using var diagBmp=new Bitmap(700,400,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var dg=Graphics.FromImage(diagBmp)){
                        using var fill=new SolidBrush(Color.FromArgb(25,31,42));
                        dg.FillRectangle(fill,0,0,700,400);
                        dg.DrawImageUnscaled(dark,100,80);
                    }
                    var diagFrame=new Frame(diagBmp);
                    var hit=Motion.Track(body,diagFrame,Point.Empty,new Point(100,80));
                    if(hit is not Point hp||hp!=new Point(100,80))report.WriteLine("diag hit "+hit);
                    Require(hit is Point hitPoint&&hitPoint==new Point(100,80),"velocity predicts diagonal move");
                    Require(Motion.Track(body,diagFrame,Point.Empty)==null,"far diagonal rejected without hint");
                    // Two identical labels: the copy nearest to the predicted point wins.
                    using var dupOnly=new Bitmap(700,500,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var dg=Graphics.FromImage(dupOnly)){
                        using var fill=new SolidBrush(Color.FromArgb(25,31,42));
                        dg.FillRectangle(fill,0,0,700,500);
                        dg.DrawImage(dark,new Rectangle(0,120,520,215),new Rectangle(0,0,520,215),GraphicsUnit.Pixel);
                        dg.DrawImage(dark,new Rectangle(0,330,520,120),new Rectangle(0,0,520,120),GraphicsUnit.Pixel);
                    }
                    var dupFrame=new Frame(dupOnly);
                    var dupHit=Motion.Track(body,dupFrame,Point.Empty,new Point(0,120));
                    if(dupHit is not Point dh||dh!=new Point(0,120))report.WriteLine("dup hit "+dupHit);
                    Require(dupHit is Point dupPoint&&dupPoint==new Point(0,120),"nearest duplicate wins");
                    // A hover tint changes the surrounding colour but keeps the glyph pixels.
                    using var hover=new Bitmap(520,215,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var hg=Graphics.FromImage(hover)){
                        hg.Clear(Color.FromArgb(46,66,104));
                        hg.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                        using var font=new Font("Segoe UI",20,GraphicsUnit.Pixel);
                        hg.DrawString("New Game",font,Brushes.White,30,68);
                    }
                    Require(Motion.Track(body,new Frame(hover),Point.Empty)==Point.Empty,"hover tint keeps glyph tracking");
                    // White text must not survive into a flat bright scene that happens to be near white.
                    using var bright=new Bitmap(520,215,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var bg=Graphics.FromImage(bright))bg.Clear(Color.FromArgb(244,241,232));
                    Require(Motion.Track(body,new Frame(bright),Point.Empty)==null,"bright flat scene rejects white text");
                    // Bright page with grey text and a divider line must not impersonate a dark menu item.
                    using var darkMenu=new Bitmap(360,110,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var dm=Graphics.FromImage(darkMenu)){
                        dm.Clear(Color.FromArgb(14,19,27));
                        dm.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                        using var menuFont=new Font("Segoe UI",42f,FontStyle.Bold,GraphicsUnit.Pixel);
                        dm.DrawString("Resume",menuFont,new SolidBrush(Color.FromArgb(226,232,240)),18f,18f);
                    }
                    var resume=LabelPatch.Extract(new Frame(darkMenu),new Rectangle(16,18,200,58),"Продолжить",true);
                    using var lightPage=new Bitmap(800,540,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using(var lp=Graphics.FromImage(lightPage)){
                        lp.Clear(Color.FromArgb(244,241,232));
                        lp.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                        using var subFont=new Font("Segoe UI",24f,FontStyle.Regular,GraphicsUnit.Pixel);
                        lp.DrawString("Fresh labels on a bright canvas",subFont,new SolidBrush(Color.FromArgb(51,65,85)),44f,184f);
                        lp.FillRectangle(new SolidBrush(Color.FromArgb(203,213,225)),44,236,712,2);
                    }
                    Require(resume!=null&&Motion.Track(resume,new Frame(lightPage),Point.Empty)==null,"divider line does not resurrect menu text");
                }
                using var ink=new Bitmap(520,215,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                foreach(var rect in new[]{new Rectangle(26,18,95,24),new Rectangle(26,64,140,35),new Rectangle(26,124,220,60)}){
                    var p=MaskRefiner.Extract(f,rect,"Новая игра",true);
                    Require(p!=null,"dark control "+rect.Height);
                    if(p==null)continue;
                    p.Paint(ink,0);
                    Require(p.Mask.All(c=>ink.GetPixel(c.X,c.Y).A==255),"dark background restored "+rect.Height);
                    Require(p.Foreground.GetBrightness()>.85,"light foreground");
                }
                using(var g=Graphics.FromImage(dark))g.DrawImageUnscaled(ink,0,0);
                dark.Save(Path.Combine(path,"dark.png"));
                using var boldImg=new Bitmap(300,80,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using(var bg=Graphics.FromImage(boldImg)){
                    bg.Clear(Color.FromArgb(25,31,42));
                    bg.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var fnt=new Font("Segoe UI",26f,FontStyle.Bold,GraphicsUnit.Pixel);
                    bg.DrawString("Settings",fnt,Brushes.White,14f,18f);
                }
                var boldPatch=LabelPatch.Extract(new Frame(boldImg),new Rectangle(10,12,200,52),"Настройки",true);
                if(boldPatch!=null)report.WriteLine($"weight bold avgRun={LabelPatch.AverageRun(boldPatch.Mask,boldPatch.Box):0.00} h={boldPatch.Box.Height} bold={boldPatch.Bold}");
                Require(boldPatch!=null&&boldPatch.Bold,"bold weight detection");
                if(boldPatch!=null){
                    using var boldLayer=new Bitmap(300,80,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    Require(boldPatch.Paint(boldLayer,0),"bold translation paints");
                    Require(boldPatch.Mask.All(c=>boldLayer.GetPixel(c.X,c.Y).A==255),"bold mask covered");
                }
            }
            using(var synthetic=new Bitmap(720,460,System.Drawing.Imaging.PixelFormat.Format32bppRgb)){
                using(var g=Graphics.FromImage(synthetic)){
                    g.Clear(Color.FromArgb(22,28,39));
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    foreach(int h in new[]{14,18,24,32}){
                        using var font=new Font("Segoe UI",h,GraphicsUnit.Pixel);
                        g.DrawString(h switch{14=>"Settings",18=>"Resume",24=>"New Game",_=>"Cancel"},font,Brushes.White,40,30+(h-14)*19);
                    }
                }
                timer.Restart();
                var darkLabels=ocr.Read(synthetic);
                report.WriteLine("Dark OCR ms "+timer.ElapsedMilliseconds+" · "+string.Join(" | ",darkLabels.Select(x=>x.Text)));
                Require(darkLabels.Any(n=>n.Text=="New Game"),"dark OCR game");
                var independent=(Bitmap)synthetic.Clone();
                timer.Restart();
                var native=Task.Run(()=>new WindowsText().Read(independent)).GetAwaiter().GetResult();
                independent.Dispose();
                report.WriteLine("Windows OCR ms "+timer.ElapsedMilliseconds+" · "+(native==null?"not available":string.Join(" | ",native.Select(x=>x.Text))));
                if(native!=null){
                    Require(native.Any(n=>n.Text=="New Game"),"Windows OCR game");
                    var sourceFrame=new Frame(synthetic);
                    using var overlay=new Bitmap(720,460,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    int nLabels=0;
                    foreach(var (label,bounds) in native){
                        if(dict.Translate(label) is not string tr) continue;
                        var match=MaskRefiner.Extract(sourceFrame,bounds,tr,false);
                        if(match==null)continue;
                        match.Paint(overlay,0);nLabels++;
                        Require(match.Mask.All(c=>overlay.GetPixel(c.X,c.Y).A==255),"actual overlay "+label);
                    }
                    Require(nLabels>=3,"native OCR + dictionary + overlay");
                    using var composed=(Bitmap)synthetic.Clone();
                    using(var g=Graphics.FromImage(composed))g.DrawImageUnscaled(overlay,0,0);
                    composed.Save(Path.Combine(path,"game.png"));
                }
                var f=new Frame(synthetic);
                var p=LabelPatch.Extract(f,new Rectangle(36,215,154,40),"Новая игра",true);
                if(p!=null){
                    using var full=new Bitmap(1920,1080,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    timer.Restart();
                    for(int i=0;i<60;i++)p.Paint(full,0);
                    report.WriteLine("60 labels paint ms "+timer.Elapsed.TotalMilliseconds);
                }
            }
            // Windows OCR may report a line below the actual tops of its glyphs.
            using(var page=new Bitmap(840,490,System.Drawing.Imaging.PixelFormat.Format32bppRgb)){
                using(var g=Graphics.FromImage(page)){
                    g.Clear(Color.White);
                    g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    using var labelFont=new Font("Segoe UI",24,GraphicsUnit.Pixel);
                    g.DrawString("Save changes",labelFont,Brushes.Black,62,48);
                    g.DrawString("Exit",labelFont,Brushes.Black,62,184);
                }
                var lines=Task.Run(()=>new WindowsText().Read(page)).GetAwaiter().GetResult();
                if(lines!=null){
                    var source=new Frame(page);
                    using var result=new Bitmap(page.Width,page.Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    foreach(var (label,bounds) in lines)
                        if(dict.Translate(label) is string translated)
                            MaskRefiner.Extract(source,bounds,translated,false)?.Paint(result,0);
                    int uncovered=0;
                    for(int y=30;y<240;y++)
                        for(int x=40;x<245;x++)
                            if(Frame.Diff(source.At(x,y),0xffffff)>32&&result.GetPixel(x,y).A!=255)uncovered++;
                    Require(uncovered==0,"light menu original ink fully hidden, uncovered "+uncovered);
                    using(var g=Graphics.FromImage(result))Effects.Veil(g,result.Size);
                    using(var g=Graphics.FromImage(page))g.DrawImageUnscaled(result,0,0);
                    page.Save(Path.Combine(path,"light-menu.png"));
                }
            }
            using var window=new Form { Text="LocalLens Test", Size=new Size(400,200),ShowInTaskbar=false };
            window.Controls.Add(new Button{Text="Settings",Bounds=new Rectangle(40,40,150,45)});
            window.Controls.Add(new TextBox{Text="Secret",UseSystemPasswordChar=true,Bounds=new Rectangle(40,95,150,25)});
            window.Shown+=async(_,_)=>{
                try{
                    using(var panel=new ControlPanel(true,false,true,()=>{},_=>{},()=>{})){
                        panel.StartPosition=FormStartPosition.Manual;
                        panel.Location=new Point(-16000,-16000);
                        panel.Show();
                        panel.RefreshState(false,true,"Выключен");
                        using var screen=new Bitmap(panel.Width,panel.Height);
                        panel.DrawToBitmap(screen,new Rectangle(Point.Empty,screen.Size));
                        screen.Save(Path.Combine(path,"panel.png"));
                        Require(panel.Width>250&&panel.Height<1000,"panel dimensions");
            bool bundledFont=File.Exists(Path.Combine(AppContext.BaseDirectory,"Vetor.ttf"));
            string expectedFont=bundledFont?"Vetor":"Segoe UI";
            Require(Brand.HasBrandFont==bundledFont&&panel.PrimaryFontNameForTest().Contains(expectedFont,StringComparison.OrdinalIgnoreCase),
                expectedFont+" display font in settings");
                        char[] forbidden={'→','←','●','○','×'};
                        bool clean=panel.VisibleTextFragmentsForTest().All(t=>t.IndexOfAny(forbidden)<0);
                        Require(clean,"settings text avoids unicode symbol icons");
                        using(var capsule=UiDraw.Capsule(new RectangleF(0,0,200,40)))
                            Require(!capsule.IsVisible(0,0)&&capsule.IsVisible(100,20),"capsule geometry");
                        panel.Hide();
                    }
                    var hwnd=window.Handle;var rect=window.Bounds;
                    var nodes=await Task.Run(()=>Accessibility.Read(hwnd,rect)).WaitAsync(TimeSpan.FromSeconds(5));
                    Require(nodes.Any(n=>n.Text=="Settings"),"UIA button");
                    Require(!nodes.Any(n=>n.Text=="Secret"),"password");
                    var before=Layer.GetForegroundWindow();
                    using var overlay=new Layer();
                    var constructed=Layer.GetForegroundWindow();
                    overlay.Present(layer,rect.Location);
                    Require(Layer.IsWindowVisible(overlay.Handle),"layer shown");
                    report.WriteLine($"before {before}, constructed {constructed}, after {Layer.GetForegroundWindow()}, overlay {overlay.Handle}, target {hwnd}");
                    Require(Layer.GetForegroundWindow()!=overlay.Handle,"nonactivating");
                    await Task.Delay(80);
                    Require(Layer.GetForegroundWindow()!=overlay.Handle,"focus after 80ms");
                    overlay.Dismiss();
                    Require(!Layer.IsWindowVisible(overlay.Handle),"hidden");
                    overlay.Present(layer,rect.Location);
                    Require(Layer.GetForegroundWindow()!=overlay.Handle,"repeat show");
                }catch(Exception e){Require(false,e.ToString());}
                finally{window.Close();}
            };
            Application.Run(window);
        }catch(Exception ex){Require(false,ex.ToString());}
        return errors;
    }

    sealed class MockServer : IDisposable
    {
        readonly System.Net.Sockets.TcpListener _listener;
        readonly Task _task;
        public int Port { get; }
        public string Headers { get; private set; } = "";
        public string Body { get; private set; } = "";

        public MockServer(int status, string responseBody)
        {
            _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            _task = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    using var ms = new MemoryStream();
                    var buffer = new byte[4096];
                    int headerEnd = -1, contentLength = 0;
                    while (true)
                    {
                        int n = await stream.ReadAsync(buffer);
                        if (n <= 0) break;
                        ms.Write(buffer, 0, n);
                        byte[] data = ms.ToArray();
                        if (headerEnd < 0)
                        {
                            string ascii = System.Text.Encoding.ASCII.GetString(data);
                            int sep = ascii.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (sep >= 0)
                            {
                                headerEnd = sep;
                                Headers = ascii[..sep];
                                foreach (string line in Headers.Split("\r\n"))
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                        int.TryParse(line[15..].Trim(), out int len)) contentLength = len;
                            }
                        }
                        if (headerEnd >= 0 && data.Length >= headerEnd + 4 + contentLength) break;
                    }
                    byte[] all = ms.ToArray();
                    if (headerEnd >= 0 && headerEnd + 4 <= all.Length)
                        Body = System.Text.Encoding.UTF8.GetString(all, headerEnd + 4, all.Length - headerEnd - 4);
                    byte[] resp = System.Text.Encoding.UTF8.GetBytes(
                        "HTTP/1.1 " + status + " " + (status == 200 ? "OK" : "Error") + "\r\n" +
                        "Content-Type: application/json; charset=utf-8\r\n" +
                        "Content-Length: " + System.Text.Encoding.UTF8.GetByteCount(responseBody) + "\r\n" +
                        "Connection: close\r\n\r\n" + responseBody);
                    await stream.WriteAsync(resp);
                    await stream.FlushAsync();
                }
                catch { }
            });
        }

        public async Task WaitAsync()
        {
            await Task.WhenAny(_task, Task.Delay(3000));
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
        }
    }
}
