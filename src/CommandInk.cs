using System.Drawing.Text;

namespace LocalLens;

internal sealed partial class Live
{
    // A verified, uniform text column can reveal short UI commands faster
    // than a second Windows OCR request. Only generated dictionary shapes
    // are indexed. No user text or captured screen pixels are retained.
    readonly record struct InkKey(int W,int H,ulong Bits);
    sealed record CommandIndex(int Background,int Foreground,int Em,Dictionary<InkKey,string?> Words,TextRenderingHint Hint);
    sealed record InkExample(string Text,int Bg,int Fg,InkKey Key);
    Task<CommandIndex?>? pendingIndex;
    int indexGeneration,pendingIndexGeneration;
    long nextIndexAt;
    CommandIndex? commandIndex;
    // Partial type field order varies between builds. Defer access to MenuCommands.
    static string[] CommandWords=>CommandCatalog.Words;
    static class CommandCatalog {
    internal static readonly string[] Words=MenuCommands.Concat(new[]{
        "Open","Open file","Open folder","Close","Save as","Copy","Cut","Paste","Rename","Move",
        "Copy link","Edit","Undo","Redo","Delete","Search","Find","Replace","Print","Share","Send",
        "Download","Upload","Advanced","General","Details","Properties","Refresh","Update","History",
        "View","Tools","System","Windows","Default","Display settings","Storage","Network","Security",
        "Privacy","Bluetooth","Devices","Personalization","Notifications","Keyboard","Mouse","Actions",
        "Manage","Add","Remove","Enable","Disable","Reset","Retry","Install","Uninstall","Finish",
        "Confirm","Accept","Decline","Support","Profile","Account","Edit profile","Sign in","Sign out",
        "Favorites","Bookmarks","Recent","Library","Documents","Pictures","Applications","Extensions",
        "Print preview","More","Go back","Previous page","Next page","Export","Import","Filter","Sort"
    }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Include both the gaps between letters and their antialiased contours.
    // Quantise only the weakest edge pixels to tolerate compositor rounding.
    static InkKey MeasureInk(Frame f,Rectangle r,int bg,out Rectangle ink,out int fg){
        int l=r.Right,t=r.Bottom,b=-1,z=-1,contrast=0,best=0;
        fg=bg;ink=Rectangle.Empty;
        if(r.Top<0||r.Left<0||r.Bottom>f.H||r.Right>f.W)return default;
        for(int y=r.Top;y<r.Bottom;y++)for(int x=r.Left;x<r.Right;x++){
            int c=f.At(x,y);if(c==bg)continue;
            int d=Frame.Diff(c,bg);if(d<32)continue;
            contrast=Math.Max(d,contrast);
            int weight=Math.Abs((bg&255)-(c&255))+Math.Abs((bg>>8&255)-(c>>8&255))+Math.Abs((bg>>16)-(c>>16));
            if(weight>best){best=weight;fg=c;}
            l=Math.Min(l,x);z=Math.Max(z,x);t=Math.Min(t,y);b=y;
        }
        if(contrast<84||z-l<8||b-t<6||z-l>=284||b-t>=42)return default;
        ink=Rectangle.FromLTRB(l,t,z+1,b+1);
        ulong key=14695981039346656037UL;
        for(int y=t;y<=b;y++)for(int x=l;x<=z;x++){
            int d=Frame.Diff(f.At(x,y),bg);
            key=unchecked((key^(uint)(d*2<contrast?0:1))*1099511628211UL);
        }
        return new InkKey(ink.Width,ink.Height,key);
    }

    static CommandIndex? MakeIndex(InkExample a,InkExample b,InkExample? third=null){
        const int W=308,H=58;
        using var bitmap=new Bitmap(W,H);
        const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter;
        var paper=Color.FromArgb(a.Bg>>16,(a.Bg>>8)&255,a.Bg&255);
        var pen=Color.FromArgb(a.Fg>>16,(a.Fg>>8)&255,a.Fg&255);
        var data=new int[W*H];
        InkKey Draw(Font font,string text,TextRenderingHint hint){
            using(var g=Graphics.FromImage(bitmap)){
                g.TextRenderingHint=hint;
                g.Clear(paper);
                TextRenderer.DrawText(g,text,font,new Rectangle(4,0,W-8,H),pen,paper,flags);
            }
            var fr=new Frame(bitmap,data);
            var k=MeasureInk(fr,new Rectangle(0,0,W,H),a.Bg,out var rect,out _);
            return rect.Right>=W-6?default:k;
        }
        static bool Near(InkKey actual,InkKey expected)=>
            Math.Abs(actual.H-expected.H)<=2&&Math.Abs(actual.W-expected.W)<=3;
        // A single worker, bitmap and scratch array. A bad OCR seed can be
        // outvoted by the other two. Never accept a one-word calibration.
        int guess=Math.Clamp((int)Math.Round(a.Key.H*(a.Text.IndexOfAny(['g','j','p','q','y'])>=0?1.06:1.35)),10,36);
        foreach(var face in new[]{"Segoe UI","Arial"}){
            for(int i=0;i<15;i++){
                int em=guess+(i%2==0?i/2:-(i+1)/2);
                if(em is <10 or >38)continue;
                using var font=new Font(face,em,FontStyle.Regular,GraphicsUnit.Pixel);
                for(int pass=0;pass<3;pass++){
                    var hint=pass==0?TextRenderingHint.SystemDefault:
                        pass==1?TextRenderingHint.ClearTypeGridFit:TextRenderingHint.AntiAliasGridFit;
                    var first=Draw(font,a.Text,hint);
                    var second=first==a.Key||third!=null?Draw(font,b.Text,hint):default;
                    int hits=(first==a.Key?1:0)+(second==b.Key?1:0);
                    if(hits==1&&third!=null&&Draw(font,third.Text,hint)==third.Key)hits++;
                    if(hits<2){
                        // Rendering hints affect fringes, not large metric errors.
                        if(pass==0&&!Near(first,a.Key)&&!Near(second,b.Key))break;
                        continue;
                    }
                    var words=new Dictionary<InkKey,string?>();
                    foreach(var s in CommandWords){
                        var k=Draw(font,s,hint);
                        if(k!=default&&!words.TryAdd(k,s))words[k]=null;
                    }
                    return new CommandIndex(a.Bg,a.Fg,em,words,hint);
                }
            }
        }
        return null;
    }

    void PrepareCommands(Frame f,long now,bool sample){
        if(indexGeneration!=generation){
            indexGeneration=generation;commandIndex=null;nextIndexAt=0;
        }
        if(pendingIndex is {} work){
            if(!work.IsCompleted)return;
            pendingIndex=null;
            string error=work.Exception?.GetBaseException().GetType().Name??"";
            if(pendingIndexGeneration!=generation)return;
            commandIndex=work.IsCompletedSuccessfully?work.Result:null;
            Diag.Event("ink_index",("em",commandIndex?.Em??0),("count",commandIndex?.Words.Count??0),
                ("mode",commandIndex?.Hint.ToString()??""),("err",error));
            return;
        }
        if(!sample||commandIndex!=null||now<nextIndexAt||active.Count<3||closing||captureInMotion||
           effectiveSource!="en"||targetSetting!="ru"||!ReadPictures)return;
        nextIndexAt=now+1200;
        InkExample? first=null,second=null,third=null;
        Rectangle anchor=default;
        foreach(var e in active){
            var box=CurrentBox(e);string s=e.Original.Text;
            if(!e.Painted||e.Hidden||e.IsUia||e.Original.Plane!=null||e.LastMovedAt==now||
               box.Width is <18 or >224||box.Height is <9 or >36||s.Length>22||
               !CommandWords.Contains(s,StringComparer.Ordinal))continue;
            var scan=Rectangle.Inflate(box,3,3);
            if(scan.Left<0||scan.Top<0||scan.Right>f.W||scan.Bottom>f.H)continue;
            int bg=f.At(scan.Left,scan.Top);
            if(f.At(scan.Right-1,scan.Bottom-1)!=bg)continue;
            var k=MeasureInk(f,scan,bg,out _,out int fg);
            if(k==default)continue;
            if(first==null||first.Bg!=bg||Math.Abs(anchor.X-box.X)>8||Math.Abs(box.Height-anchor.Height)>7){
                if(second==null){first=new InkExample(s,bg,fg,k);anchor=box;}
                continue;
            }
            if(first.Text==s||first.Key==k||Math.Abs(box.Y-anchor.Y)<box.Height||Frame.Diff(first.Fg,fg)>8)continue;
            if(second==null){second=new InkExample(s,bg,fg,k);continue;}
            if(second.Text==s||second.Key==k)continue;
            third=new InkExample(s,bg,fg,k);
            break;
        }
        if(first==null||second==null)return;
        Diag.Event("ink_pair",("wa",first.Key.W),("ha",first.Key.H),("wb",second.Key.W),
            ("hb",second.Key.H),("seeds",third==null?2:3));
        nextIndexAt=long.MaxValue; // no periodic rebuilding on an unsupported font
        pendingIndexGeneration=generation;
        pendingIndex=Task.Run(()=>MakeIndex(first,second,third));
    }

    // Separate lines before hashing. A partially visible next line must not
    // change the height or the hash of the fully revealed one above it.
    static int InkBands(Frame f,Rectangle clip,int bg,Span<Rectangle> rows,out bool incomplete){
        int count=0,start=-1,last=-1;
        incomplete=false;
        for(int y=clip.Top;y<=clip.Bottom;y++){
            bool ink=false;
            if(y<clip.Bottom)for(int x=clip.Left;x<clip.Right;x++){
                int c=f.At(x,y);
                if(c!=bg&&Frame.Diff(c,bg)>=32){ink=true;break;}
            }
            if(ink){
                if(start<0)start=y;
                last=y;
            }
            if(start<0||y<clip.Bottom&&y-last<3)continue;
            if(start<=clip.Top+1||last>=clip.Bottom-2||last-start<6||last-start>=42||count>=rows.Length)
                incomplete=true;
            else rows[count++]=Rectangle.FromLTRB(clip.Left,start,clip.Right,last+1);
            start=-1;
        }
        return count;
    }

    // On reversal a stationary toolbar can share the OCR crop with the
    // exposed band. Never include it in a command's fingerprint. Trim only
    // the outer edge, require clean left AND right gutters on the inside.
    static Rectangle ListBackground(Frame f,Rectangle clip,int bg,int direction){
        bool Plain(int y)=>f.At(clip.Left,y)==bg&&f.At(clip.Right-1,y)==bg;
        int a=clip.Top,b=clip.Bottom;
        if(direction>0)while(a<b&&!Plain(a))a++;
        else while(b>a&&!Plain(b-1))b--;
        if(b-a<10||!Plain(a)||!Plain(b-1))return Rectangle.Empty;
        return Rectangle.FromLTRB(clip.Left,a,clip.Right,b);
    }

    bool TryCommandInk(Frame f,Rectangle r,int direction,int edge,int travel){
        if(commandIndex is not {} index||indexGeneration!=generation||edge<0||
           effectiveSource!="en"||targetSetting!="ru"||travel>Math.Min(288,index.Em*12)||selectionDragging)return false;
        edge=Math.Clamp(edge,r.Top,r.Bottom);
        var clip=direction<0?Rectangle.FromLTRB(r.Left,edge,r.Right,r.Bottom)
                            :Rectangle.FromLTRB(r.Left,r.Top,r.Right,edge);
        if(clip.Width<20||clip.Width>640||clip.Height<10||clip.Height>288)return false;
        clip=ListBackground(f,clip,index.Background,direction);
        if(clip.IsEmpty)return false;
        Span<Rectangle> bands=stackalloc Rectangle[6];
        int n=InkBands(f,clip,index.Background,bands,out bool incomplete);
        int matched=0;
        for(int i=0;i<n;i++){
            var key=MeasureInk(f,bands[i],index.Background,out var ink,out int fg);
            if(key==default||Frame.Diff(fg,index.Foreground)>8||ink.Left<=clip.Left+1||
               ink.Right>=clip.Right-1||!index.Words.TryGetValue(key,out var text)||
               text==null||!lex.InDictionary(text))continue;
            bool blocked=false;
            foreach(var old in active)if(CurrentBox(old).IntersectsWith(ink)){blocked=true;break;}
            if(blocked)continue;
            foreach(var old in lost)if(old.IsUia&&CurrentBox(old).IntersectsWith(ink)){blocked=true;break;}
            if(blocked)continue;
            var labels=ExtractPatches(f,new[]{(text,ink)},false,"en");
            if(labels.Count!=1||Motion.Follow(labels[0],f,Point.Empty,0,0)!=Point.Empty||
                Accept(labels,generation,true,true)!=1)continue;
            matched++;
            Diag.Event("ink_hit",("x",ink.X),("y",ink.Y),("width",ink.Width));
        }
        // Keep OCR available for anything unfamiliar, clipped or ambiguous.
        return matched>0&&matched==n&&!incomplete;
    }

    internal static void VerifyCommandInk(Action<bool,string> require){
        using var bitmap=new Bitmap(330,136);
        var bg=Color.FromArgb(38,39,43);var fg=Color.FromArgb(246,242,235);
        using(var g=Graphics.FromImage(bitmap)){
            g.Clear(bg);
            using var font=new Font("Segoe UI",21,FontStyle.Regular,GraphicsUnit.Pixel);
            int top=0;
            foreach(string word in new[]{"General","System","Privacy"}){
                TextRenderer.DrawText(g,word,font,new Rectangle(12,top,280,42),fg,bg,
                    TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
                top+=42;
            }
        }
        var f=new Frame(bitmap);int color=f.At(0,0);
        InkExample Row(string name,int y){
            var key=MeasureInk(f,new Rectangle(0,y,310,42),color,out _,out int pen);
            return new InkExample(name,color,pen,key);
        }
        var a=Row("General",0);var b=Row("System",42);
        var secondKey=MeasureInk(f,new Rectangle(0,42,310,42),color,out var secondBox,out _);
        var clipped=new Rectangle(0,0,310,secondBox.Top+secondBox.Height/2);
        Span<Rectangle> bands=stackalloc Rectangle[3];
        int n=InkBands(f,clipped,color,bands,out bool incomplete);
        require(secondKey==b.Key&&n==1&&incomplete&&
            MeasureInk(f,bands[0],color,out _,out _)==a.Key,
            "a clipped second word never spoils the first fully visible command");
        n=InkBands(f,new Rectangle(0,0,310,84),color,bands,out incomplete);
        require(n==2&&!incomplete&&MeasureInk(f,bands[1],color,out _,out _)==b.Key,
            "two complete labels are matched independently");
        require(MakeIndex(a with{Text="Wrong"},b,Row("Privacy",84))?.Words.ContainsKey(a.Key)==true,
            "two agreeing examples outvote a mismatched first reading");
        var map=MakeIndex(a,b);
        require(map?.Words.GetValueOrDefault(Row("Privacy",84).Key)=="Privacy","calibrated command index reads a third unseen word");
        f.Pixels[104*f.W+169]=fg.ToArgb();
        require(map!=null&&!map.Words.ContainsKey(Row("Privacy",84).Key),"extra ink invalidates a command, including a suffix");
        require(MakeIndex(a,b with{Text="Different"})==null,"a single matching row never calibrates a menu");
        Array.Fill(f.Pixels,0x435677,0,f.W*42);
        var band=ListBackground(f,new Rectangle(0,0,310,84),color,1);
        require(band.Top==42&&InkBands(f,band,color,bands,out _)==1&&
            MeasureInk(f,bands[0],color,out _,out _)==b.Key,"reversal reveals a complete row under a fixed header");
    }
}
