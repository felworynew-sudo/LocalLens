namespace LocalLens;

internal sealed partial class Live
{
    // Test instrumentation only. No Frame, Entry, sample arrays or words are
    // retained. Numeric identities cannot carry across a resize or target swap.
    sealed class PlateProbe
    {
        internal static readonly bool Enabled =
            Environment.GetEnvironmentVariable("LOCAL_LENS_PLATE_PROBE")=="1";
        internal readonly HashSet<int> Known=new();
        internal int Generation,Sequence;
    }
    PlateProbe? plateProbe;

    static bool ExactPlateSamples(Frame f,LabelPatch p,Rectangle candidate)
    {
        if(p.Box.Size!=candidate.Size||p.Samples.Length<8)return false;
        int dx=candidate.X-p.Box.X,dy=candidate.Y-p.Box.Y;
        int inside=0;
        foreach(var sample in p.Samples){
            int x=sample.X+dx,y=sample.Y+dy;
            if((uint)x>=f.W||(uint)y>=f.H||f.At(x,y)!=(sample.Value&0xffffff))return false;
            if(candidate.Contains(x,y))inside++;
        }
        return inside>=4;
    }

    // Invoke on the UI thread after Render, with timestamps in QPC ticks.
    // The test observes source pixels and the app's paint flags, not DWM
    // presentation. Neither PrintWindow nor another desktop capture is used.
    void TracePlateFrame(Frame f,long cts,long beforePresent,long afterPresent,bool submitted)
    {
        if(!PlateProbe.Enabled||!Diag.FramesEnabled)return;
        long begin=Diag.Ticks();
        var state=plateProbe??=new PlateProbe();
        if(state.Generation!=generation){
            state.Generation=generation;
            state.Known.Clear();
            state.Sequence=0;
        }
        int frame=++state.Sequence;
        foreach(var pair in seenPlates)
            if(active.Contains(pair.Line)||lost.Contains(pair.Line))state.Known.Add(pair.Line.Id);
        if(state.Known.Count==0)return;
        var boxes=PlateCaptions.Find(f);
        int claimed=0;
        // Visit live instances before the hidden history. Re-detection with a
        // new identity must not count the same physical inscription twice.
        foreach(var line in active)
            if(state.Known.Contains(line.Id))Observe(line,true);
        foreach(var pair in seenPlates){
            var line=pair.Line;
            if(!state.Known.Contains(line.Id)||active.Exists(a=>a.Id==line.Id))continue;
            Observe(line,false);
        }

        void Observe(Entry line,bool live)
        {
            var source=line.Original;
            int count=0,which=-1;
            for(int i=0;i<boxes.Count;i++){
                if(!ExactPlateSamples(f,source,boxes[i]))continue;
                count++;which=i;
            }
            if(count==1){
                if((claimed&(1<<which))!=0)count=-1;
                else claimed|=1<<which;
            }
            var truth=count==1?boxes[which]:Rectangle.Empty;
            bool tracked=live&&!line.Hidden;
            var draw=tracked?CurrentBox(line):Rectangle.Empty;
            Diag.Event("plate_probe",("gen",generation),("seq",frame),("id",line.Id),
                ("cts",cts),("pre",beforePresent),("post",afterPresent),("submit",submitted?1:0),
                ("matches",count),("candidates",boxes.Count),("x",truth.X),("y",truth.Y),
                ("w",truth.Width),("h",truth.Height),("px",draw.X),("py",draw.Y),
                ("tracked",tracked?1:0),("painted",tracked&&line.Painted?1:0),
                ("probeTicks",Diag.Ticks()-begin));
        }
    }
}
