namespace LocalLens;

internal sealed partial class Live
{
    const int InteractiveMs=15,QuietMs=46;
    long lastActivity;

    static int Cadence(long quietFor,bool moving,bool drawing)=>moving||drawing||quietFor<550
        ?InteractiveMs:QuietMs;
    void Pace(long now,bool moving,bool drawing){
        if(moving||drawing)lastActivity=now;
        int next=Cadence(now-lastActivity,moving,drawing);
        if(next==InteractiveMs && moving && !area.IsEmpty && target!=0 && active.Count!=0 &&
           (indicatorScrolling || now<windowMotionUntil || motionHasVelocity)){
            // Limit active captures to the display cadence. No global timer
            // resolution change, no extra thread and no extra idle wake-ups.
            int hz=motionDisplay.Frequency(target,area);
            next=LiveMotionTiming.Interval(hz,clock.ElapsedMilliseconds-now,InteractiveMs);
        }
        if(tick.Interval!=next)tick.Interval=next;
    }

    // Same foreground HWND, different visible bounds. A panel leaving the
    // desktop may have an entirely different screen origin for its first
    // visible pixel. Keep only labels independently confirmed on the new frame.
    static Point? VerifyResize(LabelPatch patch,Frame frame,Point delta,Rectangle before,Rectangle after){
        if(Motion.Follow(patch,frame,delta,before.X-after.X,before.Y-after.Y) is Point exact)return exact;
        // A right-aligned command or status bar moves with the client edge,
        // even when the top-left origin did not change. Only try the few
        // standard anchors. A scale change still needs a newly measured patch.
        int dw=after.Width-before.Width,dh=after.Height-before.Height;
        if(dw==0&&dh==0)return null;
        if(Motion.Follow(patch,frame,delta,dw,dh) is Point corner)return corner;
        if(dw!=0&&dh!=0){
            if(Motion.Follow(patch,frame,delta,dw,0) is Point right)return right;
            if(Motion.Follow(patch,frame,delta,0,dh) is Point bottom)return bottom;
        }
        return Motion.Follow(patch,frame,delta,dw/2,dh/2);
    }

    void ResizeTracks(Frame frame,Rectangle before,Rectangle after,long now){
        generation++;
        scanBuffers.Clear();
        pendingSign=null;lost.Clear();
        ResetScrollAndSelection();
        ScrollRowsReset();
        transQueue.Clear();scheduled.Clear();
        uiaNextAt=ocrNextAt=uiaForceAt=ocrForceAt=0;
        ocrState.Unchanged=uiaState.Unchanged=0;
        languageProbeAt=0;
        windowMotionUntil=0;
        signature=0;
        NoteFrameChange();
        for(int i=active.Count-1;i>=0;i--){
            var e=active[i];
            if(VerifyResize(e.Original,frame,e.Delta,before,after) is not Point shift){
                active.RemoveAt(i);
                continue;
            }
            if(e.Original.Layout!=default||!e.IsUia){
                var room=LabelLayout.FindRoom(frame,e.Original,shift);
                if(room!=e.Original.Layout)e.Original=e.Original with{Layout=room};
            }
            e.Delta=shift;e.Offset=shift.Y;
            e.Source=Motion.ShiftX(e.Original,shift.X);
            e.Velocity=Point.Empty;e.LastMovedAt=now;
        }
        visibleDirty=true;
    }

    // A row that was temporarily covered may already have moved two or more
    // steps by the next frame. The sum is only a prediction. Never display
    // a line that has not passed the pixel comparison in this frame.
    static Point? CheckReturningRow(Entry entry,Frame frame,int dy,long now){
        entry.MissedScroll=Math.Clamp(entry.MissedScroll+dy,-frame.H,frame.H);
        if(entry.LostAt==now||now-entry.LostAt>=TrackGraceMs)return null;
        return Motion.ReturningRow(entry.Original,frame,entry.Delta,entry.MissedScroll);
    }

    internal static void VerifyPacing(Action<bool,string> require){
        require(Cadence(800,false,false)==QuietMs&&Cadence(800,true,false)==InteractiveMs&&
            Cadence(800,false,true)==InteractiveMs&&Cadence(50,false,false)==InteractiveMs,
            "idle frame pacing restores interactive cadence on input or visible changes");
        using var img=new Bitmap(340,120);
        using(var g=Graphics.FromImage(img)){
            g.Clear(Color.Navy);
            using var font=new Font("Segoe UI",24,GraphicsUnit.Pixel);
            g.DrawString("Settings",font,Brushes.White,80,54);
        }
        var src=new Frame(img);
        var p=LabelPatch.Extract(src,new Rectangle(72,49,175,45),"Settings",false);
        require(p!=null,"resize motion fixture");
        if(p==null)return;
        var after=new Frame(src,new Rectangle(44,14,285,100));
        var before=new Rectangle(0,0,340,120);
        var cropped=new Rectangle(44,14,285,100);
        require(VerifyResize(p,after,Point.Empty,before,cropped)==new Point(-44,-14)&&
            VerifyResize(p,src,Point.Empty,before,new Rectangle(14,18,340,120))==Point.Empty,
            "resize preserves confirmed source pixels in both window and desktop coordinates");
        using var empty=new Bitmap(285,100);
        var blank=new Frame(empty);
        require(VerifyResize(p,blank,Point.Empty,before,cropped)==null,"resize does not carry translations onto a blank page");
        var lostLine=new Entry(p,true){Hidden=true,LostAt=100};
        var moved=new Frame(src,new Rectangle(0,20,340,100));
        require(CheckReturningRow(lostLine,blank,-8,100)==null&&
            CheckReturningRow(lostLine,moved,-12,132)==new Point(0,-20)&&
            CheckReturningRow(lostLine,moved,0,260)==null,
            "covered row reacquired mid-scroll only on verified pixels and before deadline");
    }
}
