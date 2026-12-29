namespace LocalLens;

internal sealed partial class Live
{
    // One foreground generation, UI thread only. Keep neither a frame, a
    // translation, an Entry, nor arbitrary OCR strings. At most ten references
    // to existing immutable masks of common, dictionary-backed UI commands.
    const int ReturnLimit=10, ReturnLifeMs=2000;
    readonly record struct ReturningCommand(int Id,LabelPatch Patch,Point Shift,
        ulong Stamp,long LeftAt,int Direction,bool FaceChecked);
    readonly List<ReturningCommand> returningCommands=new(ReturnLimit);
    int returnGeneration;

    // In a list the next row may start with all letters of this one. The
    // original word can then "stick" to its longer neighbour on a reversal.
    // Record a short blank guard once. Nothing is searched on still frames.
    static ulong WordSignature(Frame f,Rectangle b)
    {
        if(b.Left<0||b.Top<0||b.Right+13>f.W||b.Bottom>f.H)return 0;
        ulong h=14695981039346656037UL;
        for(int y=b.Top;y<b.Bottom;y++)
            for(int x=b.Left;x<b.Right+13;x++)
                h=unchecked((h^(uint)(f.At(x,y)&0xffffff))*1099511628211UL);
        return h;
    }

    static void MarkBoundary(Entry e,Frame f){
        if(e.IsUia||e.Original.Plane!=null||e.Original.Text.Length is <3 or >22||
           e.Original.Text.Contains(' '))return;
        var b=CurrentBox(e);
        if(b.Height is <8 or >36||b.Width is <12 or >210||
           b.Right+13>f.W||b.Left<0||b.Top<0||b.Bottom>f.H)return;
        int c=f.At(b.Right+3,b.Top);
        for(int y=b.Top;y<b.Bottom;y++)
            for(int x=b.Right+3;x<b.Right+13;x++)
                if(Frame.Diff(c,f.At(x,y))>12)return;
        e.WordGuard=c;
        e.WordStamp=WordSignature(f,b);
    }

    void CheckWordBoundaries(Frame f,long now)
    {
        if(active.Count<2)return;
        int budget=5;
        foreach(var e in active){
            if(e.Hidden||e.IsUia||e.WordStamp==0||e.LastMovedAt==now||e.Previous!=null)continue;
            var b=CurrentBox(e);
            if(b.Right+13>f.W||b.Left<0||b.Top<0||b.Bottom>f.H)continue;
            int extra=0;
            for(int y=b.Top;y<b.Bottom&&extra<3;y+=2)
                for(int x=b.Right+3;x<b.Right+13;x+=2)
                    if(Frame.Diff(e.WordGuard,f.At(x,y))>30)extra++;
            if(extra<3)continue;
            if(--budget<0)break;
            // Another visible row can supply the candidate even when all other
            // rows left the viewport. It is never enough to accept the position:
            // the complete word, its gaps and the blank suffix must match.
            int step=ColumnStep(b,now,active.Count,out _,out _,wordBoundary:true);
            if(step==0||Math.Abs(step)<b.Height-2)continue;
            b.Offset(0,step);
            if(WordSignature(f,b)!=e.WordStamp)continue;
            var at=new Point(e.Delta.X,e.Delta.Y+step);
            var room=e.Source.Layout.Bounds(b);
            bool busy=false;
            foreach(var other in active)
                if(other!=e&&room.IntersectsWith(other.Source.Layout.Bounds(CurrentBox(other)))){busy=true;break;}
            if(busy||Motion.Follow(e.Original,f,at,0,0)!=at)continue;
            e.Delta=at;e.Offset=at.Y;e.LastMovedAt=now;e.Velocity=new Point(0,step);
            visibleDirty=uiaDirty=true;
            Diag.Event("recover",("id",e.Id),("via","word_end"));
        }
    }

    static bool IsReturnCommand(LabelPatch p) =>
        p.Plane==null && p.Text==p.SourceGlyphs && p.FontHint is not {Length:>64} &&
        p.Box.Width is >=10 and <=380 && p.Box.Height is >=8 and <=56 &&
        p.Samples.Length is >=8 and <=150 && p.Mask.Length is >=8 and <=4000 &&
        p.Restoration is not {Length:>4000} &&
        (MenuCommands.Contains(p.Text) || p.Text is "Download" or "Refresh" or "Properties"
            or "Advanced" or "Search" or "Details" or "Edit" or "Open" or "Close"
            or "Copy" or "Paste" or "Delete" or "Rename" or "Remove" or "Update"
            or "Print" or "Share" or "Tools" or "History" or "View" or "General");

    // Once on acceptance, never on a stationary frame. The fingerprint covers
    // gaps between strokes, the entire translated room and its outer guard.
    static void StampReturn(Entry e,Frame f)
    {
        e.ScrollStamp=e.ScrollBodyStamp=0;
        var p=e.Original;
        if(!e.IsUia&&IsReturnCommand(p)&&
            MenuFingerprint(f,p,e.Delta,MenuRoom(p,e.Delta),out ulong stamp)){
            e.ScrollStamp=stamp;
            e.ScrollBodyStamp=ScrollBody(f,p,e.Delta);
        }
    }

    // A row touching a pinned header has different *exterior* probes even
    // when every source glyph is intact. Hash all glyph rows including their
    // negative space, horizontal layout and both side guards on acceptance.
    static ulong ScrollBody(Frame f,LabelPatch p,Point delta)
    {
        var b=p.Box;b.Offset(delta);
        var room=MenuRoom(p,delta);
        if(b.Top<0||b.Bottom>f.H||room.Left<0||room.Right>f.W)return 0;
        ulong value=14695981039346656037UL;
        for(int y=b.Top;y<b.Bottom;y++){
            int start=y*f.W;
            for(int x=room.Left;x<room.Right;x++)
                value=unchecked((value^(uint)(f.Pixels[start+x]&0xffffff))*1099511628211UL);
        }
        return value;
    }

    bool FollowPanelEdge(Entry e,Frame f,long now,int dy)
    {
        if(e.ScrollBodyStamp==0||e.Previous!=null||active.Count>=140)return false;
        var p=e.Original;
        var at=new Point(e.Delta.X,e.Delta.Y+dy);
        var b=p.Box;b.Offset(at);
        if(b.Top<1||b.Bottom>=f.H)return false;
        var room=MenuRoom(p,at);
        foreach(var other in active)
            if(room.IntersectsWith(other.Source.Layout.Bounds(CurrentBox(other))))return false;
        foreach(var other in lost)
            if(other.IsUia&&room.IntersectsWith(CurrentBox(other)))return false;

        // Only a changed external reference can be re-anchored. A shifted,
        // truncated or partially covered glyph must fail, even by one pixel.
        bool exterior=false;
        foreach(var s in p.Samples){
            int x=s.X+at.X,y=s.Y+at.Y;
            if((uint)x>=f.W||(uint)y>=f.H)return false;
            int diff=Frame.Diff(s.Value,f.At(x,y));
            if(b.Contains(x,y)){if(diff!=0)return false;}
            else if(diff>12&&(y<b.Top||y>=b.Bottom))exterior=true;
        }
        if(!exterior||ScrollBody(f,p,at)!=e.ScrollBodyStamp)return false;
        foreach(var m in p.Mask)if(!p.Box.Contains(m.X,m.Y))return false;
        if(p.Restoration!=null)
            foreach(var m in p.Restoration)if(!p.Box.Contains(m.X,m.Y))return false;

        var samples=((int X,int Y,int Value)[])p.Samples.Clone();
        for(int i=0;i<samples.Length;i++){
            var s=samples[i];
            if(!p.Box.Contains(s.X,s.Y))samples[i]=(s.X,s.Y,f.At(s.X+at.X,s.Y+at.Y));
        }
        // Never paint into the newly exposed header or footer.
        var fixedPatch=p with{Samples=samples,Layout=p.Layout with{Above=0,Below=0}};
        if(Motion.Follow(fixedPatch,f,at,0,0)!=at)return false;
        e.Original=fixedPatch;
        e.Source=Motion.ShiftX(fixedPatch,at.X);
        RecoverLine(e,at,now);
        e.Velocity=new Point(0,dy);
        StampReturn(e,f);
        active.Add(e);
        visibleDirty=true;
        Diag.Event("recover",("id",e.Id),("via","panel_edge"));
        return true;
    }

    // Global scroll detection can miss a list inside a fixed window. Require
    // agreement by two vertically distinct rows in this column, this capture.
    // Do not infer motion from a wheel event, a pinned title or stale velocity.
    int ColumnStep(Rectangle box,long now,int count,out int top,out int bottom,bool wordBoundary=false)
    {
        top=int.MaxValue;bottom=int.MinValue;
        int dy=0,firstY=0;
        bool pair=false;
        for(int i=0;i<count;i++){
            var e=active[i];
            if(e.Hidden||e.LastMovedAt!=now||e.Velocity.X!=0||
               Math.Abs(e.Velocity.Y) is <2 or >480)continue;
            var b=CurrentBox(e);
            if(Math.Min(box.Right,b.Right)-Math.Max(box.Left,b.Left)<6)continue;
            if(dy==0){dy=e.Velocity.Y;firstY=b.Y;}
            else if(e.Velocity.Y!=dy)return 0;
            else if(Math.Abs(b.Y-firstY)>=8)pair=true;
            top=Math.Min(top,b.Top);
            bottom=Math.Max(bottom,b.Bottom);
        }
        return pair||wordBoundary?dy:0;
    }

    void ScrollReturn(Frame f,long now,bool moved)
    {
        if(returningCommands.Count==0&&(!moved||lost.Count==0))return;
        if(returnGeneration!=generation){returningCommands.Clear();returnGeneration=generation;}
        if(closing||selectionDragging||!ReadPictures||languageIssue!=null||sourceLanguage!=1||
           effectiveSource!="en"||targetSetting!="ru"){
            returningCommands.Clear();
            return;
        }
        StepReturningCommands(f,now,moved);
    }

    void StepReturningCommands(Frame f,long now,bool moved)
    {
        while(returningCommands.Count>0&&now-returningCommands[0].LeftAt>=ReturnLifeMs)
            returningCommands.RemoveAt(0);
        if(!moved)return;
        int witnesses=active.Count;
        if(witnesses<2)return;
        // Leave the normal short occlusion retry untouched. Only bookmark
        // lines that are actually disappearing past a moving group's edge.
        int edgeChecks=0;
        for(int k=lost.Count-1;k>=0;k--){
            var e=lost[k];
            if(e.LostAt!=now||!e.Hidden||e.ScrollStamp==0||!e.Painted||e.IsUia||
               e.Translation==null||!IsReturnCommand(e.Original))continue;
            var box=CurrentBox(e);
            int dy=ColumnStep(box,now,witnesses,out int top,out int bottom);
            if(dy==0)continue;
            if((box.Bottom+dy<=top||box.Top+dy>=bottom)&&edgeChecks++<3&&FollowPanelEdge(e,f,now,dy)){
                lost.RemoveAt(k);
                continue;
            }
            if(dy<0?box.Bottom+dy>top:box.Top+dy<bottom)continue;
            for(int j=returningCommands.Count-1;j>=0;j--)
                if(returningCommands[j].Id==e.Id)returningCommands.RemoveAt(j);
            if(returningCommands.Count==ReturnLimit)returningCommands.RemoveAt(0);
            returningCommands.Add(new(e.Id,e.Original,e.Delta,e.ScrollStamp,now,Math.Sign(dy),e.FaceChecked));
        }
        int probes=0;
        for(int i=returningCommands.Count-1;i>=0;i--){
            var row=returningCommands[i];
            var p=row.Patch;
            bool recovered=false;
            foreach(var e in active)
                if(e.Id==row.Id){recovered=true;break;}
            if(recovered){returningCommands.RemoveAt(i);continue;}
            var b=p.Box;b.Offset(row.Shift);
            int dy=ColumnStep(b,now,witnesses,out _,out _);
            if(dy==0)continue;
            var next=new Point(row.Shift.X,row.Shift.Y+dy);
            returningCommands[i]=row with{Shift=next};
            if(Math.Sign(dy)==row.Direction||active.Count>=140||probes>=4)continue;
            var room=MenuRoom(p,next);
            if(room.Top<0||room.Bottom>f.H)continue;
            bool blocked=false;
            foreach(var e in active)
                if(room.IntersectsWith(e.Source.Layout.Bounds(CurrentBox(e)))){blocked=true;break;}
            if(blocked)continue;
            foreach(var e in lost)
                if(e.IsUia&&room.IntersectsWith(CurrentBox(e))){blocked=true;break;}
            if(blocked)continue;
            probes++;
            // Exactly one position. No sweep, no new capture or OCR, no
            // stale text on another page, even if a few glyph samples match.
            if(!MenuFingerprint(f,p,next,room,out ulong stamp)||stamp!=row.Stamp)continue;
            returningCommands.RemoveAt(i);
            if(!lex.InDictionary(p.Text)||lex.Translate(p.Text) is not string answer||answer.Length==0)continue;
            for(int k=lost.Count-1;k>=0;k--)
                if(!lost[k].IsUia&&(lost[k].Id==row.Id||room.IntersectsWith(CurrentBox(lost[k]))))
                    lost.RemoveAt(k);
            active.Add(new Entry(p,true,row.Id){
                Source=Motion.ShiftX(p,next.X),Delta=next,Offset=next.Y,ScrollStamp=stamp,
                ScrollBodyStamp=ScrollBody(f,p,next),
                Translation=answer,FaceChecked=row.FaceChecked,Ready=now-160,DetectedAt=now,
                Velocity=new Point(0,dy),LastMovedAt=now,ShownLogged=true,AnswerRevision=lex.AnswerRevision
            });
            visibleDirty=true;
            Diag.Event("recover",("id",row.Id),("via","scroll"));
        }
    }

    internal static void VerifyScrollReturn(Action<bool,string> require)
    {
        using var live=new Live(true,new Layer(false));
        using var bitmap=new Bitmap(320,270);
        var f=new Frame(bitmap);
        const int bg=0x202020,fg=0xf0f0f0;
        var box=new Rectangle(50,30,70,14);
        var mask=new List<(int X,int Y,int Background)>();
        var samples=new List<(int X,int Y,int Value)>();
        for(int n=0;n<10;n++){
            int x=box.X+n*7;
            for(int y=box.Top;y<box.Bottom;y++)mask.Add((x,y,bg));
            samples.Add((x,box.Y+4,fg));samples.Add((x,box.Y-2,bg));
        }
        LabelPatch Make(string name)=>new(box,name,Color.White,mask.ToArray(),samples.ToArray());
        var p=Make("Settings");
        void Draw(int dy){
            Array.Fill(f.Pixels,bg);
            foreach(var m in p.Mask)f.Pixels[(m.Y+dy)*f.W+m.X]=fg;
        }
        Draw(0);
        var cmd=new Entry(p,true){Painted=true,Translation="Настройки",Hidden=true,LostAt=100};
        StampReturn(cmd,f);
        var native=new Entry(p,false);
        StampReturn(native,f);
        require(cmd.ScrollStamp!=0&&native.ScrollStamp==0&&!IsReturnCommand(Make("user@example.com"))&&
            !IsReturnCommand(Make("Name")),"scroll history excludes UIA and free text");
        void Step(long now,int dy,bool pair=true){
            live.active.Clear();
            for(int n=0;n<(pair?2:1);n++){
                var peer=new Entry(p,true){Velocity=new Point(0,dy),LastMovedAt=now,Offset=90+n*48};
                live.active.Add(peer);
            }
            live.StepReturningCommands(f,now,true);
        }
        void Leave(){
            live.returningCommands.Clear();
            live.lost.Clear();live.lost.Add(cmd);
            Array.Fill(f.Pixels,bg);
            Step(100,-40);
            live.lost.Clear();
            Step(210,-80);
            Step(500,80);
        }
        Leave();
        Draw(0);
        Step(900,40);
        require(live.active.Count==3&&live.active[2].Id==cmd.Id&&live.active[2].Offset==0&&
            live.active[2].Translation==live.lex.Translate(p.Text)&&live.returningCommands.Count==0,
            "a scroll reversal beyond the occlusion grace restores on the first visible frame");
        Leave();
        Draw(0);f.Pixels[(box.Y+2)*f.W+box.X+3]^=1;
        Step(900,40);
        require(live.active.Count==2,"scroll return rejects changed pixels between letters");
        Leave();Draw(0);
        live.lost.Add(native);
        Step(900,40);
        require(live.active.Count==2,"pending UIA has priority over returning OCR");
        Leave();Draw(0);
        Step(900,40,false);
        require(live.active.Count==1,"one moving label cannot restore a row");
        live.StepReturningCommands(f,100+ReturnLifeMs,false);
        require(live.returningCommands.Count==0,"scroll history expires on an idle capture");

        void TouchHeader(bool changed){
            live.lost.Clear();live.returningCommands.Clear();
            Draw(0);
            var row=new Entry(p,true){Hidden=true,LostAt=3000,Painted=true,Translation="Настройки"};
            StampReturn(row,f);
            live.lost.Add(row);
            Draw(-10);
            Array.Fill(f.Pixels,0x34537a,0,20*f.W);
            if(changed)f.Pixels[22*f.W+box.X+3]^=1;
            Step(3000,-10);
        }
        TouchHeader(true);
        require(live.active.Count==2,"an altered glyph gap blocks the header-edge fallback");
        TouchHeader(false);
        require(live.active.Count==3&&live.lost.Count==0&&live.active[2].Offset==-10&&
            Motion.Follow(live.active[2].Original,f,new Point(0,-10),0,0)==new Point(0,-10),
            "unchanged glyphs survive a changed exterior header probe and the next stationary frame");

        Draw(0);
        var shortWord=new Entry(p,true);
        MarkBoundary(shortWord,f);
        Step(4000,20);
        live.active.Add(shortWord);
        foreach(var m in p.Mask)f.Pixels[(m.Y+20)*f.W+m.X]=fg;
        live.CheckWordBoundaries(f,4000);
        require(shortWord.Offset==0,"a true duplicate leaves a pinned original in place");
        for(int y=box.Top;y<box.Bottom;y++)
            f.Pixels[y*f.W+box.Right+5]=fg;
        live.CheckWordBoundaries(f,4000);
        require(shortWord.Offset==20,"a longer neighbour must not capture a short command on reversal");
        Step(4100,-20,false);
        live.active.Add(shortWord);
        Draw(0);
        foreach(var m in p.Mask)f.Pixels[(m.Y+20)*f.W+m.X]=fg;
        for(int y=box.Top+20;y<box.Bottom+20;y++)f.Pixels[y*f.W+box.Right+5]=fg;
        f.Pixels[(box.Y+2)*f.W+box.X+3]^=1;
        live.CheckWordBoundaries(f,4100);
        require(shortWord.Offset==20,"last moving peer cannot move a command onto a changed glyph");
        f.Pixels[(box.Y+2)*f.W+box.X+3]^=1;
        live.CheckWordBoundaries(f,4100);
        require(shortWord.Offset==0,"a verified word boundary returns after other rows leave the viewport");
    }
}
