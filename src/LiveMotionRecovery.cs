namespace LocalLens;

internal sealed partial class Live
{
    // A window location event can arrive before the next capture, including
    // while a previous OCR/translation worker is posting its result.
    void NoteWindowMovement(long now){
        if(previousWindowChange==0||now-previousWindowChange>135)dragUpdates=1;
        else if(now>previousWindowChange)dragUpdates=Math.Min(3,dragUpdates+1);
        previousWindowChange=now;
        windowMotionUntil=now+(dragUpdates>=2?110:52);
        captureInMotion=true;
        ObserveMotion(now,true);
    }

    // DWM may still be returning the *old* window position even after USER
    // reports stable bounds. If the glyphs have all shifted by precisely the
    // inverse of the drag, treating that as page motion would move them twice.
    static bool IsPreviousWindowImage(List<Entry> lines,Frame f,Point inverse){
        if(inverse.IsEmpty)return false;
        int checkedLines=0,visited=0;
        foreach(var line in lines){
            if(++visited>12)break;
            if(!line.Painted||line.Hidden)continue;
            var at=Motion.Follow(line.Original,f,line.Delta,inverse.X,inverse.Y);
            if(at is not Point measured)continue;
            if(measured==line.Delta)return false;
            if(++checkedLines==4)break;
        }
        return checkedLines>=2;
    }

    bool MotionCaptureCurrent(Frame f,Rectangle before,long now,bool stable,bool localMotion,bool moved){
        if(!CurrentOrigin(out var actual)){
            // Do not match the previous window's phrases against a new window,
            // or against a capture straddling a size/monitor transition.
            captureInMotion=true;
            ObserveMotion(now,true);
            visibleDirty=true;
            var live=Layer.GetForegroundWindow()==target?Layer.Area(target):Rectangle.Empty;
            if(live.Width<area.Width||live.Height<area.Height)layer.Dismiss();
            else layer.MoveOnly(live.Location);
            return false;
        }
        if(actual==area.Location){
            if(!stable||localMotion||!moved||
               !IsPreviousWindowImage(active,f,new Point(before.X-area.X,before.Y-area.Y)))return true;
        }else layer.MoveOnly(actual);
        lastContentFrame=clock.ElapsedMilliseconds;
        NoteWindowMovement(lastContentFrame);
        return false;
    }

    static Point? FindReturningLine(Entry line,Frame frame,bool changed){
        // A wheel may stop on the very frame on which an obstruction clears.
        // Preserve the last measured displacement even with no new global dy.
        if(line.MissedScroll!=0 &&
           Motion.ReturningRow(line.Original,frame,line.Delta,line.MissedScroll) is Point returned)
            return returned;
        int steps=Math.Clamp(line.Misses+2,2,4);
        Point v=line.Velocity;
        var predicted=new Point(Math.Clamp(v.X*steps,-1200,1200),Math.Clamp(v.Y*steps,-1200,1200));
        // A hidden row on an unchanged screen need not search several large
        // rectangles on every tick. Keep checking both likely positions.
        if(!changed&&line.Misses!=0&&line.Misses!=3)
            return Motion.Follow(line.Original,frame,line.Delta,predicted.X,predicted.Y);
        return Motion.Track(line.Original,frame,line.Delta,v,predicted);
    }

    static void RecoverLine(Entry line,Point found,long now){
        int frames=line.Misses+2;
        int dx=found.X-line.Delta.X,dy=found.Y-line.Delta.Y;
        // The entire displacement through the covered interval is not the
        // velocity of one frame. A completed global scroll has already stopped.
        line.Velocity=line.MissedScroll!=0 ? Point.Empty
            : new Point(Math.Clamp(dx/frames,-600,600),Math.Clamp(dy/frames,-600,600));
        if(dx!=0)line.Source=Motion.ShiftX(line.Original,found.X);
        line.Delta=found;line.Offset=found.Y;
        line.LastMovedAt=now;line.Hidden=false;
        line.Misses=line.MissedScroll=0;
        line.Previous=null;
    }
    internal static void VerifyMotionRecovery(LabelPatch p, Frame f, int bg, int fg, Action<bool,string> require)
    {
        void Draw(LabelPatch label,Point shift){
            foreach(var m in label.Mask)
                f.Pixels[(m.Y+shift.Y)*f.W+m.X+shift.X]=fg;
        }
        var tiled=new Entry(p with{Micro=true},true){Painted=true,LastMovedAt=60,LastVerifiedStep=new Point(64,0)};
        Array.Fill(f.Pixels,bg);
        Draw(p,new Point(64,0));
        Point hint=DiscreteStep(tiled,200);
        require(hint==new Point(64,0)&&DiscreteStep(tiled,310).IsEmpty&&
                Motion.Track(tiled.Original,f,Point.Empty,Point.Empty,hint)==hint,
                "discrete camera step survives a quiet tick and expires");
        Draw(p,Point.Empty);
        require(Motion.Track(tiled.Original,f,Point.Empty,Point.Empty,hint)==Point.Empty,
                "a fixed label wins over a moving duplicate");
        Array.Fill(f.Pixels,bg);
        require(Motion.Track(tiled.Original,f,Point.Empty,Point.Empty,hint)==null,
                "a camera step cannot move a label without pixel evidence");
        var returned=new Entry(p,true){Hidden=true,LostAt=100,LastMovedAt=84,Velocity=new Point(0,-12)};
        Array.Fill(f.Pixels,bg);
        require(CheckReturningRow(returned,f,-11,100)==null &&
                FindReturningLine(returned,f,true)==null,"no row is painted on the covered frame");
        Draw(p,new Point(0,-21));
        require(CheckReturningRow(returned,f,-12,116)==new Point(0,-21),
                "two pixels of accumulated scroll rounding recovered immediately");
        require(FindReturningLine(returned,f,false)==new Point(0,-21),
                "wheel stopped while the previous row was occluded");
        RecoverLine(returned,new Point(0,-21),116);
        require(!returned.Hidden && returned.LastMovedAt==116 && returned.MissedScroll==0 &&
                returned.Velocity.IsEmpty && CurrentBox(returned).Y==p.Box.Y-21,
                "a recovered stopped row has no stale velocity or motion stamp");

        returned=new Entry(p,true){Hidden=true,LostAt=140,Velocity=new Point(39,7)};
        Array.Fill(f.Pixels,bg);
        Draw(p,new Point(78,14));
        require(FindReturningLine(returned,f,true)==new Point(78,14),"two-axis path through one hidden frame");
        RecoverLine(returned,new Point(78,14),156);
        require(returned.Velocity==new Point(39,7)&&CurrentBox(returned).X==p.Box.X+78,
                "a recovery interval is not a single-frame fling");

        Array.Fill(f.Pixels,bg);
        Draw(p,new Point(69,-22));
        require(Motion.AfterGap(p,f,Point.Empty)==new Point(69,-22),"stationary camera reacquires an abrupt two-axis jump");
        Draw(p,new Point(69,18));
        require(Motion.AfterGap(p,f,Point.Empty)==null,"duplicate camera captions remain ambiguous");
        Array.Fill(f.Pixels,bg);
        require(Motion.AfterGap(p,f,Point.Empty)==null,"a long frame never paints a vanished camera caption");
        var second=Motion.Shift(p,0,-45);
        var labels=new List<Entry>{new(p,true){Painted=true},new(second,true){Painted=true}};
        var inverse=new Point(-9,-7);
        Draw(p,inverse);Draw(second,inverse);
        require(IsPreviousWindowImage(labels,f,inverse),"DWM readback at old window coordinates is detected");
        Array.Fill(f.Pixels,bg);
        Draw(p,inverse);Draw(second,Point.Empty);
        require(!IsPreviousWindowImage(labels,f,inverse),"fixed header prevents mistaking inner scroll for a window drag");
        Array.Fill(f.Pixels,bg);
        Draw(p,new Point(33,18));
        require(VerifyResize(p,f,Point.Empty,new Rectangle(0,0,f.W-33,f.H-18),new Rectangle(0,0,f.W,f.H))==new Point(33,18),
                "bottom right control follows both anchored edges through resize");
    }
}
