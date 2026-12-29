using System.Diagnostics;

namespace LocalLens;

internal static class TinyAssist
{
    static int unavailable,active;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool GetThreadTimes(IntPtr thread,out long start,out long end,out long kernel,out long user);
    static long CpuMs()=>GetThreadTimes(GetCurrentThread(),out _,out _,out var k,out var u)?(k+u)/10000:-1;
    static readonly string Folder=Path.Combine(AppContext.BaseDirectory,"tiny");
    static readonly bool enabled=Environment.GetEnvironmentVariable("LOCALLENS_TINY")!="0"&&
        OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)&&File.Exists(Path.Combine(Folder,"english.onnx"))&&
        File.Exists(Path.Combine(Folder,"characters.txt"));

    internal static string? Numbered(string s){
        if(s.Length is <6 or >54||!char.IsAsciiDigit(s[^1]))return null;
        int split=s.LastIndexOf(' ');
        if(split<3||s.Length-split>6)return null;
        string number=s[(split+1)..];
        if(!number.All(char.IsAsciiDigit))return null;
        string title=s[..split];
        var translated=title.ToLowerInvariant() switch {
            "train"=>"Поезд","road vehicle"=>"Автомобиль","vehicle"=>"Транспорт",
            "aircraft"=>"Самолёт","bus"=>"Автобус","ship"=>"Корабль","truck"=>"Грузовик",
            "display"=>"Дисплей","monitor"=>"Монитор","built-in display"=>"Встроенный дисплей",
            "screen"=>"Экран","player"=>"Игрок","team"=>"Команда","level"=>"Уровень",_=>null
        };
        if(translated!=null)return translated+" "+number;
        const string suffix=" Built-in Display";
        if(title.EndsWith(suffix,StringComparison.OrdinalIgnoreCase)){
            var brand=title[..^suffix.Length];
            if(brand.Length is >=2 and <=18&&brand.All(char.IsAsciiLetter))
                return "Встроенный экран "+brand+" "+number;
        }
        return null;
    }

    static string? Resolve((string Text,float Confidence) read,Rectangle b){
        var (s,c)=read;
        if(!float.IsFinite(c)||c<.66f||s.Length<3)return null;
        if(c>=.91f&&Numbered(s)!=null)return s;
        if(c>=.90f){
            string value=string.Join(' ',s.Trim(' ','*').Split(' ',StringSplitOptions.RemoveEmptyEntries));
            switch(value.Replace(" / ","/").ToLowerInvariant()){
                case "paused":return "Paused";
                case "map owners": case "map - owners":return "Map owners";
                case "loading/unloading":return "Loading / Unloading";
                case "loading":return "Loading";
                case "unloading":return "Unloading";
            }
        }
        return TinyLexicon.Repair(s,c,b);
    }

    // Only on a settled, otherwise unreadable image. No full-screen model,
    // no worker during tracking and no retained model after the pass.
    internal static void Rescue(Frame f, List<(string Text,Rectangle Box)> original, List<LabelPatch> dst,
        Func<bool> stop, Action<LabelPatch>? ready=null){
        if(!enabled||Volatile.Read(ref unavailable)!=0||Volatile.Read(ref active)!=0||stop()||!MemoryPressure.AllowSparseRead||dst.Count!=0||original.Count>5||
           f.W<180||f.H<90||(long)f.W*f.H>2304000||
           original.Sum(x=>SourceLanguage.CountCyrillic(x.Text))>=12)return;
        var strips=PixelLabels.Find(f,stop);
        bool small=f.W<=560&&f.H<=460;
        // A thumbnail may be embedded in a quiet document window. A sparse
        // precheck avoids running the region detector on animated game scenery.
        bool plain=false;
        if(!small&&strips.Count==0&&(long)f.W*f.H<=1500000){
            int smooth=0,total=0;
            for(int y=4;y<f.H;y+=17)for(int x=4;x<f.W;x+=17){
                total++;if(Frame.Diff(f.At(x,y),f.At(x-3,y-3))<=9)smooth++;
            }
            plain=smooth*100>=total*84;
        }
        if(stop())return;
        var rows=small||plain?TinyRegions.Find(f):new List<Rectangle>();
        if(stop()||rows.Count==0&&strips.Count==0)return;
        // A complex scene full of textures must not trigger 24 model calls.
        if(strips.Count==0&&rows.Count>=3){
            int smooth=0,total=0;
            for(int y=3;y<f.H;y+=7)for(int x=3;x<f.W;x+=7){
                total++;if(Frame.Diff(f.At(x,y),f.At(x-2,y-2))<=10)smooth++;
            }
            if(smooth*100<total*52)return;
        }
        // A cancelled synchronous WinML Evaluate can still be returning while
        // the next scene arrives. Never start a second transient session.
        if(stop() || !MemoryPressure.AllowSparseRead || Interlocked.CompareExchange(ref active,1,0)!=0)return;
        var watch=Stopwatch.StartNew();
        long loaded=-1;
        int calls=0;
        bool low=false;
        try{
            low=MemoryPressure.Low;
            bool Abort(){
                if(stop() || MemoryPressure.StopSparseRead)return true;
                low|=MemoryPressure.Low;
                return watch.ElapsedMilliseconds>=(low?4200:6800);
            }
            using var reader=new TinyReader(Abort);
            loaded=watch.ElapsedMilliseconds;
            var missed=new List<(Rectangle Box,(string Text,float Confidence) First)>(12);
            long cpuStart=CpuMs();
            bool Done(){
                if(calls>=24||dst.Count>=18||Abort())return true;
                long elapsed=watch.ElapsedMilliseconds-loaded;
                if(low && (calls>=22 || elapsed>=2350))return true;
                if(elapsed>=5200)return true;
                if(elapsed<1800)return false;
                long now=CpuMs();
                return cpuStart<0||now<0||now-cpuStart>=1800;
            }
            if(Done())return;
            bool Add(Rectangle b,string? s,int colour,bool sprite){
                if(s==null||stop()||dst.Any(x=>x.Box.IntersectsWith(b)))return false;
                var p=Build(f,b,s,sprite,colour);
                if(p==null||Motion.Track(p,f,Point.Empty)!=Point.Empty)return false;
                if(dst.Any(q=>q.Layout.Bounds(q.Box).IntersectsWith(p.Layout.Bounds(p.Box))))return false;
                dst.Add(p);ready?.Invoke(p);
                return true;
            }
            void Attempt(Rectangle b,int colour,bool sprite){
                if(Done()||b.Height<3||b.Width<10||b.Width>b.Height*27||
                   dst.Any(x=>x.Box.IntersectsWith(b)))return;
                var first=reader.Read(f,b,b.Height<=5?1:0,colour,stop);
                calls++;
                string? s=Resolve(first,b);
                if(s==null&&first.Confidence>=.61f&&!Done()){
                    if(sprite){
                        var retry=reader.Read(f,b,b.Height<=5?0:1,cancel:stop);
                        calls++;s=Resolve(retry,b);
                    }else if(first.Text.Contains(' '))missed.Add((b,first));
                }
                Add(b,s,colour,sprite);
            }
            foreach(var r in strips.Where(t=>t.Ink.Height>=6).Take(small?4:6)){
                if(Done())break;
                Attempt(r.Ink,r.Colour,true);
            }
            // Keep some of the image-based ranking (word boundaries) as well
            // as geometry-based priority, and give new labels the first pass.
            var plan=FastCaptionPlan.Order(rows);
            int i=0;
            int Priority(Rectangle p){
                int score=rows.IndexOf(p)*2+plan.IndexOf(p);
                if(p.Height>=5&&p.Width>=p.Height*6)score-=14;
                if(p.Height==4&&p.Width>=p.Height*9&&p.Width<=p.Height*12)score-=11;
                if(p.Height==4&&p.Width>=p.Height*13&&p.Width<=p.Height*16)score-=4;
                if(p.Height>=5&&p.Width>=p.Height*3&&p.Width<=p.Height*4&&rows.Count<=12)score-=12;
                if(p.Height<=3||p.Width<p.Height*3)score+=16;
                return score;
            }
            foreach(var r in plan.OrderBy(Priority)){
                if(Done())break;
                Attempt(r,-1,false);
                if(++i>=14&&missed.Count>=3&&dst.Count>0&&dst.Count<6)break;
            }
            // Only independent hits may act as anchors. A repaired word must
            // never turn a second doubtful reading into a cascade of guesses.
            var anchors=new List<LabelPatch>(dst);
            foreach(var (box,first) in missed.OrderByDescending(x=>x.Box.Width>=x.Box.Height*10)
                .ThenByDescending(x=>x.First.Confidence)){
                if(stop()||dst.Count>=18)break;
                var context=TinyLexicon.Context(first,default,box,anchors);
                if(Add(box,context,-1,false)||Done()||box.Height>6)continue;
                if(first.Confidence>=.9f||first.Text.Length<8||anchors.Count==0&&calls>=16)continue;
                var retry=reader.Read(f,box,box.Height<=5?0:1,cancel:stop);
                calls++;
                string? pick=Resolve(retry,box)??TinyLexicon.Context(first,retry,box,anchors);
                Add(box,pick,-1,false);
            }
        }catch(OperationCanceledException){
            // Cancellation is normal while scrolling or closing the window.
        }catch(Exception e){
            if(e is NotSupportedException or FileNotFoundException or InvalidDataException)
                Interlocked.Exchange(ref unavailable,1);
            Diag.Event("tiny_skip",("reason",e.GetType().Name));
        }finally{
            Volatile.Write(ref active,0);
            Diag.Event("tiny",("calls",calls),("lines",dst.Count),("ms",watch.ElapsedMilliseconds),
                ("loadMs",loaded),("low",low));
        }
    }

    internal static void TestLeadingIcon(Action<bool,string> require){
        using var bitmap=new Bitmap(84,17);
        using(var g=Graphics.FromImage(bitmap)){
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Gray,7,1,1,13);
            g.FillRectangle(Brushes.Black,11,5,4,6);
        }
        var f=new Frame(bitmap);
        TinyReader.TestEncoding(f,require);
        var b=new Rectangle(7,5,62,6);
        require(SkipLeadingIcon(f,b).Left==11,"a tall checkbox edge stays outside the text mask");
        f.Pixels[4*f.W+7]=f.Pixels[11*f.W+7]=0xffffff;
        require(SkipLeadingIcon(f,b)==b,"a short leading vertical glyph is retained");
    }

    static Rectangle SkipLeadingIcon(Frame f,Rectangle b){
        if(b.Width<4*b.Height||b.Height>10)return b;
        int top=Math.Max(0,b.Top-1),bottom=Math.Min(f.H-1,b.Bottom);
        int limit=Math.Min(b.Right-10,b.Left+b.Height*2+3);
        // A checkbox edge or the last column of a keycap can be part
        // of a tiny text proposal. Unlike a letter, its stroke continues
        // above AND below the row, before a clear gap and the first glyph.
        if(top<b.Top&&bottom>=b.Bottom&&b.Width>12){
            int x0=b.Left,c=f.At(x0,top),paper=f.At(x0+2,top);
            bool margin=Frame.Diff(c,paper)>26;
            for(int y=top;y<=bottom&&margin;y++)
                margin=Frame.Diff(f.At(x0,y),c)<=(y==bottom?30:20)&&Frame.Diff(f.At(x0+1,y),paper)<=30&&
                    Frame.Diff(f.At(x0+2,y),paper)<=16;
            if(margin){
                for(int x=x0+3;x<=x0+Math.Min(6,b.Width-10);x++)
                    for(int y=b.Top;y<b.Bottom;y++)
                        if(Frame.Diff(f.At(x,y),paper)>30)return Rectangle.FromLTRB(x,b.Top,b.Right,b.Bottom);
            }
        }
        int blank=0,colour=0,solid=0;
        for(int x=b.Left;x<limit;x++){
            int filled=0;
            for(int y=b.Top;y<b.Bottom;y++){
                int c=f.At(x,y);
                int r=c>>16,g=c>>8&255,z=c&255;
                if(Math.Max(r,Math.Max(g,z))-Math.Min(r,Math.Min(g,z))>75)colour++;
                if(Frame.Diff(c,f.At(x,top))>25||Frame.Diff(c,f.At(x,bottom))>25)filled++;
            }
            if(filled==b.Height)solid++;
            if(filled==0)blank++;
            else{
                if(blank>=2&&colour>=b.Height&&solid>=2)
                    return Rectangle.FromLTRB(x,b.Top,b.Right,b.Bottom);
                blank=0;
            }
        }
        return b;
    }

    internal static LabelPatch? Build(Frame f,Rectangle b,string text,bool sprite,int colour){
        if(b.Left<0||b.Top<0||b.Right>f.W||b.Bottom>f.H)return null;
        if(!sprite)b=SkipLeadingIcon(f,b);
        int band=b.Top>0?b.Top-1:Math.Min(f.H-1,b.Bottom);
        var samples=new List<(int,int,int)>();
        var mask=new List<(int,int,int)>();
        int top=Math.Max(0,b.Top-1),bottom=Math.Min(f.H-1,b.Bottom);
        int contrast=0,ink=0,flat=0;
        var colours=new List<int>();
        for(int x=b.Left;x<b.Right;x++){colours.Add(f.At(x,top));colours.Add(f.At(x,bottom));}
        colours.Sort();
        int bg=colours[colours.Count/2];
        if(sprite){
            // Very short title bars have a bevel directly above and below
            // the letters. Sample the fill horizontally inside the same row.
            var votes=new Dictionary<int,int>();
            int best=0;
            for(int y=b.Top;y<b.Bottom;y++)
                for(int x=Math.Max(0,b.Left-5);x<Math.Min(f.W,b.Right+5);x++){
                    if(x>=b.Left&&x<b.Right)continue;
                    int c=f.At(x,y);
                    if(Frame.Diff(c,colour)<30)continue;
                    int count=votes.GetValueOrDefault(c)+1;
                    votes[c]=count;
                    if(count>best){best=count;bg=c;}
                }
            if(best<Math.Max(5,b.Height*2))return null;
        }
        foreach(int c in colours)if(Frame.Diff(c,bg)<35)flat++;
        if(!sprite&&flat*2<colours.Count)return null;
        for(int x=b.Left;x<b.Right;x++){
            int a=sprite?bg:f.At(x,top),z=sprite?bg:f.At(x,bottom);
            if(Frame.Diff(a,bg)>34)a=bg;
            if(Frame.Diff(z,bg)>34)z=bg;
            for(int y=b.Top;y<b.Bottom;y++){
                var background=(y-b.Top)*2<b.Height?a:z;
                int c=f.At(x,y),v=Frame.Diff(c,background);
                if(v<12)continue;
                mask.Add((x,y,background));
                if(v>contrast){contrast=v;ink=c;}
            }
        }
        if(mask.Count<10||contrast<54)return null;
        for(int i=0;i<mask.Count;i+=Math.Max(1,mask.Count/32)){
            var (x,y,_)=mask[i];
            samples.Add((x,y,f.At(x,y)));samples.Add((x,band,f.At(x,band)));
        }
        if(sprite&&colour>=0)ink=colour;
        if(!sprite&&b.Height<=7&&Math.Abs((bg&255)-(ink&255))>55){
            int Enhance(int shift)=>Math.Clamp((int)(((ink>>shift)&255)*1.25f-((bg>>shift)&255)*.25f),0,255);
            ink=Enhance(16)<<16|Enhance(8)<<8|Enhance(0);
        }
        var patch=new LabelPatch(b,text,Color.FromArgb(unchecked((int)0xff000000)|ink),mask.ToArray(),samples.ToArray());
        var room=sprite?default:Typography.SmallCaption(f,patch);
        if(!sprite&&room.Right==0&&b.Height<=9){
            bool Free(int x,int threshold){
                for(int y=b.Top;y<b.Bottom;y++)if(Frame.Diff(f.At(x,y),bg)>threshold)return false;
                return true;
            }
            int right=b.Right;
            // A resized screenshot often leaves one low-contrast column
            // of subpixel fringe and a light ringing pixel. Only bridge
            // that fringe if the following columns are clean background.
            if(right+5<f.W&&Free(right,40)&&Free(right+1,29)&&
               Free(right+2,16)&&Free(right+3,16)&&Free(right+4,16))right+=2;
            while(right<Math.Min(f.W,b.Right+Math.Min(84,b.Width+8))&&Free(right,26))right++;
            int free=Math.Max(0,right-b.Right-4);
            if(free>0||room==default)
                room=new LabelLayout(0,free,-1){Above=Math.Min(b.Top,1),Below=Math.Min(f.H-b.Bottom,1)};
        }
        if(room==default&&b.Height<7&&b.Top>0&&b.Bottom<f.H)
            room=new LabelLayout(0,0,-1){Above=1,Below=1};
        int shadow=sprite&&((ink>>16)&255)>215&&((ink>>8)&255)>160?184:0;
        return patch with{Layout=room,Micro=true,ShadowAlpha=shadow};
    }
}
