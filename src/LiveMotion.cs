using System.Runtime.InteropServices;

namespace LocalLens;

internal static class LiveMotionTiming
{
    // Windows Forms timers cannot provide exact v-sync. Never spin or change
    // process-wide timer precision to chase monitor refresh rates.
    internal static int Interval(int hz,long elapsed,int normal)
    {
        if(hz is <24 or >500)return normal;
        int ms=Math.Clamp(1000/hz,10,40);
        if(hz>=58)ms=Math.Min(normal,ms);
        if(ms<normal && (elapsed<0||elapsed*2>ms))return normal;
        return ms;
    }

    internal static Point Step(Point step,long before,long after)
    {
        if(step.IsEmpty||before is <4 or >90||after is <4 or >120||
           Math.Abs(after-before)<3 || after>before*4 || before>after*4)return step;
        int Scale(int n)=>(int)Math.Clamp(Math.Round((double)n*after/before),-600,600);
        return new Point(Scale(step.X),Scale(step.Y));
    }
}

// Read the refresh rate of the monitor carrying this window. A location
// event within the same monitor does not re-read its DEVMODE.
internal sealed class MotionDisplay
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct MonitorDetails {
        internal int Size;
        internal Rectangle Monitor,Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] internal string Device;
    }
    // DEVMODEW, fixed public part (dmSize and dmDisplayFrequency).
    [StructLayout(LayoutKind.Explicit,Size=220)]
    struct DisplayMode {
        [FieldOffset(68)] internal ushort Size;
        [FieldOffset(184)] internal uint Frequency;
    }
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool GetMonitorInfoW(nint monitor,ref MonitorDetails info);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool EnumDisplaySettingsW(string device,int mode,ref DisplayMode info);
    nint window,monitor;
    Rectangle bounds;
    int hz;
    internal void Forget(){window=monitor=0;hz=0;bounds=default;}
    internal int Frequency(nint hwnd,Rectangle rect)
    {
        if(window==hwnd && bounds==rect)return hz;
        bounds=rect;window=hwnd;
        var current=MonitorFromWindow(hwnd,2);
        if(current==monitor)return hz;
        monitor=current; hz=0;
        if(current==0)return 0;
        var info=new MonitorDetails{Size=Marshal.SizeOf<MonitorDetails>(),Device=string.Empty};
        var mode=new DisplayMode{Size=(ushort)Marshal.SizeOf<DisplayMode>()};
        if(GetMonitorInfoW(current,ref info) && !string.IsNullOrEmpty(info.Device) &&
           EnumDisplaySettingsW(info.Device,-1,ref mode) && mode.Frequency is >=24 and <=500)
            hz=(int)mode.Frequency;
        return hz;
    }
}

internal sealed partial class Live
{
    readonly MotionDisplay motionDisplay=new();
    long motionFrameNumber,motionPreviousAt,motionCurrentAt,motionBefore,motionAfter;
    bool motionHasVelocity;
    int gapSearches;
    bool inkCameraStep;

    void ResetMotionTiming(){
        motionDisplay.Forget();
        motionFrameNumber=motionPreviousAt=motionCurrentAt=motionBefore=motionAfter=0;
        motionHasVelocity=false;
        plateMissEpoch++;
        slowTrackEvents=0;
        InvalidatePlateFrame();
    }

    void BeginMotionFrame(long now,bool discontinuity){
        motionFrameNumber++;
        slowTrackEvents=0;
        inkCameraStep=false;
        InvalidatePlateFrame();
        motionPreviousAt=motionCurrentAt;
        motionCurrentAt=now;
        motionBefore=discontinuity?0:motionAfter;
        motionAfter=discontinuity||motionPreviousAt==0?0:now-motionPreviousAt;
        gapSearches=motionAfter>=140?3:0;
        motionHasVelocity=false;
    }

    // A tile camera can pause between discrete steps. Keep the last
    // measurement as a hint only, separate from the current velocity.
    static Point DiscreteStep(Entry line,long now){
        if(!line.Painted||!line.Original.Micro||!line.Velocity.IsEmpty||
           now-line.LastMovedAt is <1 or >240)return Point.Empty;
        var step=line.LastVerifiedStep;
        int distance=Math.Max(Math.Abs(step.X),Math.Abs(step.Y));
        return distance is >=12 and <=192 ? step : Point.Empty;
    }

    Point MotionStep(Entry line){
        return line.LastMovedAt==motionPreviousAt
            ? LiveMotionTiming.Step(line.Velocity,motionBefore,motionAfter)
            : line.Velocity;
    }

    Point? TrackLive(Entry line,Frame frame){
        if(PinnedInk(line,frame))return line.Delta;
        bool trace=Diag.FramesEnabled;
        var hint=DiscreteStep(line,motionCurrentAt);
        bool known=KnownPlate(line,out ulong stamp);
        if(known){
            long __plate=trace?Diag.Ticks():0;
            var plate=TrackPlate(line,frame,stamp,hint,out bool skipped);
            TrackSlow(plate.HasValue?"plate_hit":"plate_miss",line,__plate,true,skipped);
            if(plate is Point found){
                if(found!=line.Delta){
                    motionHasVelocity=true;
                    RememberPlateStep(line,new Point(found.X-line.Delta.X,found.Y-line.Delta.Y));
                }
                return found;
            }
            // The exact/scale search already failed on this frame. Skip the wide
            // tolerant probes only when verified/measured motion carries the
            // plate out of frame; an on-screen fallback is still attempted.
            if(skipped)return null;
        }
        long __wide=trace?Diag.Ticks():0;
        var hit=Motion.Track(line.Original,frame,line.Delta,line.Velocity,
            hint.IsEmpty?MotionStep(line):hint);
        TrackSlow(hit.HasValue?"wide_hit":"wide_miss",line,__wide,known,false);
        long __rest=trace?Diag.Ticks():0;
        if(hit==null&&gameSurface&&line.HudCode!=0&&line.Painted&&!line.IsUia&&
           line.Original.Box==line.HudBox){
            hit=JumpInk(frame,line.Original,line.HudCode,line.HudColor,line.Palette);
            if(hit.HasValue&&Diag.FramesEnabled)Diag.Event("ink_jump",("id",line.Id));
        }
        if(hit==null&&gapSearches>0&&!line.IsUia&&line.Painted&&line.Translation!=null&&
           line.Original.Text.Length>=4&&line.Original.Box.Height>=8&&!selectionDragging){
            gapSearches--;
            hit=Motion.AfterGap(line.Original,frame,line.Delta);
            if(hit.HasValue)Diag.Event("gap_hit",("id",line.Id),("ms",motionAfter));
        }
        if(hit is Point moved && moved!=line.Delta){
            motionHasVelocity=true;
            var step=new Point(moved.X-line.Delta.X,moved.Y-line.Delta.Y);
            if(known)RememberPlateStep(line,step);
            else if(line.HudCode!=0&&line.Painted&&(Math.Abs(step.X)>=32||Math.Abs(step.Y)>=32))
                inkCameraStep=true;
        }
        TrackSlow(hit.HasValue?"fallback_hit":"fallback_miss",line,__rest,known,false);
        return hit;
    }

    Point SignStep(Entry line){
        if(!line.Hidden)return MotionStep(line);
        // Only a crop/search hint. MissedScroll is accumulated from actual
        // pixel measurements, never from unconfirmed wheel detents.
        if(line.MissedScroll!=0)return new Point(0,Math.Clamp(line.MissedScroll,-96,96));
        if(line.Velocity.IsEmpty||motionAfter<4||motionAfter>60)return line.Velocity;
        long elapsed=motionCurrentAt-line.LastMovedAt;
        if(elapsed<1 || elapsed>TrackGraceMs)return Point.Empty;
        int multiplier=(int)Math.Clamp((elapsed+motionAfter/2)/motionAfter,1,4);
        return new Point(Math.Clamp(line.Velocity.X*multiplier,-96,96),
                         Math.Clamp(line.Velocity.Y*multiplier,-96,96));
    }

    // One bounded chance to preserve an already visible translation through
    // a temporary change of glyph opacity. An occluded sign stays hidden and
    // gets a fresh perspective fit after the obstruction has moved away.
    void RestoreMotion(Frame frame,long now,int dy){
        if(lost.Count==0)return;
        int budget=8;
        Entry? retry=null;
        for(int i=lost.Count-1;i>=0;i--){
            var line=lost[i];
            if(line.Original.Plane!=null){
                if(!line.IsUia&&!flowBusy&&pendingSign==null&&now>line.LostAt&&
                   now-line.LostAt<TrackGraceMs-12&&line.SignProbeCount<3&&
                   (line.SignProbeCount==0||now-line.SignProbeAt>=36)&&
                   (retry==null||line.SignProbeAt<retry.SignProbeAt))
                    retry=line;
                continue;
            }
            if(line.LostAt!=now||!line.Painted||line.Previous!=null||
               motionAfter is <1 or >50 || line.MotionBridgeFrame==motionFrameNumber-1||
               budget--<=0)continue;
            Point step=dy!=0?new Point(0,dy):MotionStep(line);
            var proposed=new Point(line.Delta.X+step.X,line.Delta.Y+step.Y);
            if(!LiveMotionEvidence.Confirms(line.Original,frame,proposed)){
                if(proposed==line.Delta||!LiveMotionEvidence.Confirms(line.Original,frame,line.Delta))continue;
                proposed=line.Delta;
            }
            var b=line.Original.Box;
            b.Offset(proposed);
            bool collision=false;
            foreach(var other in active)
                if(CurrentBox(other).IntersectsWith(b)){collision=true;break;}
            if(collision)continue;
            line.MotionBridgeFrame=motionFrameNumber;
            line.Velocity=new Point(proposed.X-line.Delta.X,proposed.Y-line.Delta.Y);
            if(proposed.X!=line.Delta.X)line.Source=Motion.ShiftX(line.Original,proposed.X);
            if(proposed!=line.Delta)line.LastMovedAt=now;
            line.Delta=proposed;line.Offset=proposed.Y;
            line.Hidden=false;line.Misses=line.MissedScroll=0;
            lost.RemoveAt(i);active.Add(line);
            visibleDirty=true;
            AdvanceEntryState(line,now);
            Diag.Event("motion_bridge",("id",line.Id));
        }
        if(retry!=null)QueueSign(retry,frame);
    }
}
