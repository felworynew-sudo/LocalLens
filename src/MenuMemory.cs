using System.Runtime.InteropServices;
using System.Text;
namespace LocalLens;

internal sealed partial class Live
{
    // UI thread only. No screenshots, bitmaps, Entry objects, UIA objects,
    // paths or window titles are retained. The immutable patch arrays are
    // shared with tracking. Their full sizes count toward the budget.
    const int MenuByteLimit=2*1024*1024, MenuGroupLimit=8, MenuLineLimit=18;
    const int MenuPixels=100_000, MenuLifetime=45_000;
    readonly record struct MenuKey(IntPtr Hwnd,uint Pid,Rectangle Area,string Input,string Source,string Target);
    sealed record MenuLabel(LabelPatch Patch,Point Delta,Rectangle Room,ulong Fingerprint,
        string? Translation,bool FaceChecked);
    sealed record MenuPage(MenuKey Key,List<MenuLabel> Rows,int Bytes,long Saved);
    readonly List<MenuPage> menus=new(MenuGroupLimit);
    int menuBytes, menuSaveGeneration=-1, menuProbeGeneration=-1;
    long menuSaveAt, menuProbeAt;

    // Closed vocabulary is intentional. OCR cannot tell a typed name from
    // a caption. Caching arbitrary short words would retain user content.
    static readonly HashSet<string> MenuCommands=new(StringComparer.OrdinalIgnoreCase)
    {
        "New Game","Load Game","Save Game","Start Game","New Campaign","Campaign","Campaigns",
        "Start","Load","Save","Resume","Resume Game","Continue","Continue Game","Play",
        "Multiplayer","Singleplayer","Single Player","Multiplayer Game","Tutorial","Tutorials",
        "Options","Preferences","Game Options","Settings","Game Settings","Controls","Key Bindings",
        "Graphics","Video","Display","Audio","Sound","Music","Language","Languages","Accessibility",
        "New Profile","Select Profile","Select Campaign","Select Difficulty","Difficulty",
        "Main Menu","Back","Return","Return to Menu","Exit to Menu","Exit to Desktop","Exit Game",
        "Quit Game","Exit","Quit","Restart","Restart Game","Credits","Achievements","Leaderboards",
        "Map Editor","Level Editor","Scenario Editor","Add-ons","Community","Mods","Downloads",
        "About","Help","Apply","Cancel","Next","Previous","Save Changes","Restore Defaults",
        "Join Game","Host Game","Custom Game","Local Game","Online Game","Challenges","Extras"
    };

    [StructLayout(LayoutKind.Sequential)]
    struct MenuGuiInfo
    {
        public int Size,Flags;
        public IntPtr Active,Focus,Capture,MenuOwner,MoveSize,Caret;
        public int Left,Top,Right,Bottom;
    }
    [DllImport("user32.dll",EntryPoint="GetGUIThreadInfo")]
    static extern bool ReadMenuGuiInfo(uint thread,ref MenuGuiInfo info);
    [DllImport("user32.dll",EntryPoint="GetClassNameW",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int ReadMenuClass(IntPtr window,StringBuilder name,int length);

    static bool MenuClassAllowed(string name) =>
        name.Length>0 && !name.Contains("Edit",StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Chrome_WidgetWin",StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Mozilla",StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Notepad",StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("WindowsForms10.",StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("HwndWrapper",StringComparison.OrdinalIgnoreCase) &&
        name is not ("Scintilla" or "OpusApp" or "WordPadClass" or "XLMAIN" or "ConsoleWindowClass" or
            "CASCADIA_HOSTING_WINDOW_CLASS" or "CabinetWClass" or "ApplicationFrameWindow");

    bool CurrentMenuKey(out MenuKey key)
    {
        key=default;
        if(target==IntPtr.Zero || Layer.GetForegroundWindow()!=target)return false;
        uint thread=GetWindowThreadProcessId(target,out uint pid);
        if(thread==0||pid==0||pid==(uint)Environment.ProcessId)return false;
        MenuGuiInfo info=new(){Size=Marshal.SizeOf<MenuGuiInfo>()};
        if(!ReadMenuGuiInfo(thread,ref info)||info.Caret!=IntPtr.Zero||info.Active!=target)return false;
        var name=new StringBuilder(256);
        bool Allowed(IntPtr handle) => ReadMenuClass(handle,name,name.Capacity)>0 && MenuClassAllowed(name.ToString());
        if(!Allowed(target)||info.Focus!=IntPtr.Zero&&info.Focus!=target&&!Allowed(info.Focus))return false;
        key=new(target,pid,area,sourceSetting,effectiveSource,targetSetting);
        return true;
    }

    bool MenuEnabled(Frame f,long now) =>
        !disposed && !closing && ReadPictures && !selectionDragging && !captureInMotion &&
        !indicatorScrolling && now>=windowMotionUntil && languageIssue==null &&
        sourceSetting is "auto" or "en" && effectiveSource=="en" && targetSetting=="ru" &&
        area.Width==f.W && area.Height==f.H;

    void ForgetMenus()
    {
        menus.Clear();
        menuBytes=0;
        menuSaveGeneration=menuProbeGeneration=-1;
        menuSaveAt=menuProbeAt=0;
    }

    void RemoveMenu(int i)
    {
        menuBytes-=menus[i].Bytes;
        menus.RemoveAt(i);
    }

    void PruneMenus(long now)
    {
        for(int i=menus.Count-1;i>=0;i--)
            if(now<menus[i].Saved || now-menus[i].Saved>=MenuLifetime)RemoveMenu(i);
    }

    static bool MenuAnswer(string? text) =>
        text is {Length:>=2 and <=36} && text.All(c=>c is >='А' and <='я' or 'ё' or 'Ё' or ' ' or '-')
        && text.Any(char.IsLetter);

    static bool MenuCandidate(Entry e,long now)
    {
        var p=e.Original;
        return !e.IsUia && !e.Hidden && e.Painted && e.Previous==null &&
            now-Math.Max(e.DetectedAt,e.LastMovedAt)>=160 && MenuAnswer(e.Translation) &&
            p.Plane==null && p.Text==p.SourceGlyphs && p.Text==e.Source.Text &&
            p.FontHint is not {Length:>64} && MenuCommands.Contains(p.Text) &&
            p.Box.Width is >=10 and <=380 && p.Box.Height is >=8 and <=56 &&
            p.Samples.Length is >=4 and <=150 && p.Mask.Length is >=4 and <=6500 &&
            p.Restoration is not {Length:>7000};
    }

    static bool MenuPeer(Rectangle a, Rectangle b)
    {
        int h=Math.Max(a.Height,b.Height);
        if(a.IntersectsWith(b)||Math.Min(a.Height,b.Height)*2<h)return false;
        int pad=Math.Max(4,h/3);
        return (Math.Abs(a.Y-b.Y)<=h*15 && (Math.Abs(a.Left-b.Left)<=pad ||
            Math.Abs(a.Right-b.Right)<=pad || Math.Abs((a.Left+a.Right)-(b.Left+b.Right))<=pad*2))
            || (Math.Abs(a.X-b.X)<=h*21 && Math.Abs(a.Top-b.Top)<=pad);
    }

    static Rectangle MenuRoom(LabelPatch patch,Point delta)
    {
        var room=patch.Layout.Bounds(patch.Box);
        room.Offset(delta);
        room.Inflate(1,1); // include the renderer's antialias guard and surrounding background
        return room;
    }

    // Reject even single-pixel changes in empty spaces between strokes, the
    // surveyed margins, mask backgrounds and the outer guard. No search for
    // a near match. Motion.Follow with a zero shift does no tracking sweep.
    static bool MenuFingerprint(Frame f,LabelPatch p,Point delta,Rectangle room,out ulong hash)
    {
        hash=0;
        if(room.Left<0 || room.Top<0 || room.Right>f.W || room.Bottom>f.H ||
           room.Width is <3 or >540 || room.Height is <3 or >80)return false;
        foreach(var s in p.Samples)
        {
            int x=s.X+delta.X,y=s.Y+delta.Y;
            if((uint)x>=f.W || (uint)y>=f.H || f.At(x,y)!=(s.Value&0xffffff))return false;
        }
        if(Motion.Follow(p,f,delta,0,0)!=delta)return false;
        ulong value=14695981039346656037UL;
        for(int y=room.Top;y<room.Bottom;y++)
        {
            int offset=y*f.W;
            for(int x=room.Left;x<room.Right;x++)
                value=unchecked((value^(uint)(f.Pixels[offset+x]&0xffffff))*1099511628211UL);
        }
        bool Include((int X,int Y,int Background)[] mask)
        {
            foreach(var m in mask)
            {
                if(!room.Contains(m.X+delta.X,m.Y+delta.Y))return false;
                value=unchecked((value^(uint)m.Background)*1099511628211UL);
            }
            return true;
        }
        if(!Include(p.Mask) || p.Restoration!=null&&!Include(p.Restoration))return false;
        hash=value;
        return true;
    }

    void RememberMenu(Frame f,long now)
    {
        PruneMenus(now);
        if(!MenuEnabled(f,now)||active.Count is <3 or >72 ||
           menuSaveGeneration==generation&&now<menuSaveAt)return;
        menuSaveGeneration=generation;
        menuSaveAt=now+800;
        if(!active.Exists(e=>MenuCandidate(e,now)) || !CurrentMenuKey(out var key))return;
        SaveMenuRows(f,now,key);
    }

    void SaveMenuRows(Frame f,long now,MenuKey key)
    {
        var candidates=active.Where(e=>MenuCandidate(e,now)).Take(30).ToArray();
        if(candidates.Length<3)return;
        int bytes=1024,pixels=MenuPixels;
        var rows=new List<MenuLabel>(MenuLineLimit);
        foreach(var e in candidates)
        {
            var p=e.Original;
            var box=CurrentBox(e);
            int neighbors=0;
            foreach(var other in candidates)
                if(!ReferenceEquals(e,other)&&MenuPeer(box,CurrentBox(other))&&++neighbors>=2)break;
            if(neighbors<2)continue;
            var room=MenuRoom(p,e.Delta);
            int cost=room.Width*room.Height;
            if(cost<=0||cost>pixels)continue;
            // Pessimistically account for array headers, cached Motion data,
            // record overhead, style names and strings, even if shared.
            int weight=4096+16*(p.Mask.Length+(p.Restoration?.Length??0))+40*p.Samples.Length;
            if(bytes+weight>MenuByteLimit-4096)continue;
            pixels-=cost;
            if(!MenuFingerprint(f,p,e.Delta,room,out ulong fingerprint))continue;
            // Never keep a private dictionary answer here. Resolve it again on
            // recall so newer terminology always outranks a model response.
            string? answer=lex.InDictionary(p.Text)?null:e.Translation;
            rows.Add(new(p,e.Delta,room,fingerprint,answer,e.FaceChecked));
            bytes+=weight;
            if(rows.Count==MenuLineLimit)break;
        }
        if(rows.Count<3)return;
        for(int i=menus.Count-1;i>=0;i--)
        {
            var page=menus[i];
            if(page.Key==key && page.Rows.Count==rows.Count &&
               rows.All(row=>page.Rows.Exists(old=>old.Room==row.Room &&
                   old.Fingerprint==row.Fingerprint && old.Patch.Text==row.Patch.Text)))RemoveMenu(i);
        }
        while(menus.Count>=MenuGroupLimit||menuBytes+bytes>MenuByteLimit-4096)RemoveMenu(0);
        menus.Add(new(key,rows,bytes,now));
        menuBytes+=bytes;
    }

    void RecallMenu(Frame f,long now)
    {
        PruneMenus(now);
        if(menus.Count==0||!MenuEnabled(f,now)||menuProbeGeneration==generation&&now<menuProbeAt)return;
        menuProbeGeneration=generation;
        menuProbeAt=now+100;
        if(!menus.Exists(m=>m.Key.Hwnd==target&&m.Key.Area==area)||!CurrentMenuKey(out var key))return;
        RecallMenuRows(f,now,key);
    }

    void RecallMenuRows(Frame f,long now,MenuKey key)
    {
        int pixels=MenuPixels*2;
        for(int i=menus.Count-1;i>=0;i--)
        {
            var page=menus[i];
            if(page.Key!=key)continue;
            int bits=0,matches=0;
            for(int index=0;index<page.Rows.Count;index++)
            {
                var row=page.Rows[index];
                int cost=row.Room.Width*row.Room.Height;
                if(cost>pixels)continue;
                // Samples usually reject another scene before the pixel scan.
                if(!MenuFingerprint(f,row.Patch,row.Delta,row.Room,out ulong found))continue;
                pixels-=cost;
                if(found==row.Fingerprint){bits|=1<<index;matches++;}
            }
            if(matches<2)continue;
            int added=0;
            for(int index=0;index<page.Rows.Count&&active.Count<140;index++)
            {
                if((bits&(1<<index))==0)continue;
                var row=page.Rows[index];
                var p=row.Patch;
                // Never displace a live or pending UIA reading or an unrelated
                // caption. A recalled line remains OCR, eligible for UIA upgrade.
                if(active.Exists(e=>row.Room.IntersectsWith(CurrentBox(e))) ||
                   lost.Exists(e=>e.IsUia&&row.Room.IntersectsWith(CurrentBox(e))))continue;
                string? answer=lex.InDictionary(p.Text)?lex.Translate(p.Text):row.Translation;
                if(!MenuAnswer(answer))continue;
                var entry=new Entry(p,true)
                {
                    Source=Motion.ShiftX(p,row.Delta.X), Delta=row.Delta, Offset=row.Delta.Y,
                    Translation=answer, FaceChecked=row.FaceChecked, Ready=now-150, DetectedAt=now
                };
                lost.RemoveAll(e=>!e.IsUia&&row.Room.IntersectsWith(CurrentBox(e)));
                active.Add(entry);
                added++;
            }
            if(added==0)continue;
            sourceLanguage=1;
            visibleDirty=true;
            return; // the caller owns scheduling and presentation
        }
    }

    internal static void TestMenus(Action<bool,string> require)
    {
        // Synthetic pixels and a made-up identity. No desktop capture, Win32
        // queries, live process lookup, network, UI or model invocation.
        using var live=new Live(true,new Layer(false));
        using var bitmap=new Bitmap(320,210,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var frame=new Frame(bitmap);
        const int bg=0x172843, fg=0xeef4ff;
        Array.Fill(frame.Pixels,bg);
        live.area=new Rectangle(50,60,frame.W,frame.H);
        live.current=frame;
        var key=new MenuKey((IntPtr)77,900,live.area,"auto","en","ru");
        Entry Make(string command,int top)
        {
            var b=new Rectangle(86,top,70,16);
            var mask=new List<(int X,int Y,int Background)>();
            var samples=new List<(int X,int Y,int Value)>();
            for(int n=0;n<10;n++)
            {
                int x=b.Left+n*7,y=top+2+n;
                frame.Pixels[y*frame.W+x]=fg;
                mask.Add((x,y,bg));
                samples.Add((x,y,fg));
            }
            samples.Add((b.Left,b.Top-2,bg));
            var patch=new LabelPatch(b,command,Color.White,mask.ToArray(),samples.ToArray())
                { FontHint="Tahoma", Layout=new LabelLayout(8,8,0){Above=3,Below=3},Restoration=mask.ToArray() };
            return new Entry(patch,true){Painted=true,Translation="Подпись",FaceChecked=true};
        }
        var original=new[]{Make("Settings",30),Make("Load",74),Make("Exit",118),Make("Help",162)};
        live.active.AddRange(original);
        live.SaveMenuRows(frame,500,key);
        require(live.menus.Count==1 && live.menus[0].Rows.Count==4 && live.menuBytes<=MenuByteLimit,
            "menu cache retains only a bounded group");
        live.active.Clear();
        live.RecallMenuRows(frame,550,key with{Hwnd=(IntPtr)88});
        live.RecallMenuRows(frame,560,key with{Pid=901});
        live.RecallMenuRows(frame,570,key with{Area=new Rectangle(51,60,frame.W,frame.H)});
        live.RecallMenuRows(frame,580,key with{Target="de"});
        require(live.active.Count==0,"menu window, owning process, bounds and language must match");
        live.RecallMenuRows(frame,600,key);
        require(live.active.Count==4 && live.active.All(e=>!e.IsUia&&e.FaceChecked&&e.Original.FontHint=="Tahoma")
            && live.active[0].Translation==live.lex.Translate("Settings") && live.visibleDirty,
            "menu cache restores styles and authoritative dictionary wording");
        live.active.Clear();
        var box=original[0].Original.Box;
        int idx=(box.Top+1)*frame.W+box.Left+3;
        frame.Pixels[idx]^=1;
        live.RecallMenuRows(frame,610,key);
        require(live.active.Count==3 && !live.active.Exists(e=>e.Original.Box==box),
            "menu rejects a single changed pixel between sampled strokes");
        frame.Pixels[idx]^=1;
        live.active.Clear();
        idx=(box.Top+1)*frame.W+box.Right+3;
        frame.Pixels[idx]^=1;
        live.RecallMenuRows(frame,620,key);
        require(!live.active.Exists(e=>e.Original.Box==box),"menu rejects changed background in the layout margin");
        frame.Pixels[idx]^=1;
        live.active.Clear();
        var native=new Entry(original[0].Original,false){Translation="Настройки"};
        live.active.Add(native);
        live.RecallMenuRows(frame,630,key);
        require(live.active.Count==4 && ReferenceEquals(live.active[0],native) && native.IsUia,
            "menu replay preserves native controls");
        require(!MenuCandidate(native,720)&&!MenuCandidate(Make("user@example.com",30),720)
            && !MenuCandidate(Make("Save 2026",30),720)&&!MenuCandidate(Make("My Name",30),720)
            && !MenuClassAllowed("RichEdit20W")&&!MenuClassAllowed("Chrome_WidgetWin_1"),
            "menu never caches input, addresses, numbers or free text");
        live.active.Clear();
        live.active.AddRange(original);
        for(int i=1;i<=12;i++)live.SaveMenuRows(frame,740+i,key with{Pid=(uint)(900+i)});
        require(live.menus.Count<=MenuGroupLimit && live.menuBytes<=MenuByteLimit,
            "menu cache evicts old pages");
        live.PruneMenus(800+MenuLifetime);
        require(live.menus.Count==0&&live.menuBytes==0,"menu cache expires without disk access");
        live.SaveMenuRows(frame,1000+MenuLifetime,key);
        live.ForgetMenus();
        require(live.menus.Count==0&&live.menuBytes==0,"disabling clears menu references");
    }
}
