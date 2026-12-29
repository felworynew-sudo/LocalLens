namespace LocalLens;

internal sealed partial class Live
{
    // UI thread, only after the normal tracker misses. Never retain a capture.
    // Two exact ink colours, 16 KiB total, shared across every label in this tick.
    const int JumpLimit=2048;
    int[]? jumpOffsets;
    int jumpGeneration,jumpFirst=-1,jumpSecond=-1,jumpCountA,jumpCountB,jumpQueries;
    long jumpTick=long.MinValue;

    static int IndexInk(ReadOnlySpan<int> pixels,int rgb,Span<int> offsets){
        int count=0;
        var mask=new System.Numerics.Vector<int>(0xffffff);
        var target=new System.Numerics.Vector<int>(rgb);
        int width=System.Numerics.Vector<int>.Count;
        var lanes=System.Runtime.InteropServices.MemoryMarshal.Cast<int,System.Numerics.Vector<int>>(pixels);
        for(int i=0;i<=lanes.Length;i++){
            // Ignore alpha. Only inspect matching blocks and the final short tail.
            if(i<lanes.Length&&!System.Numerics.Vector.EqualsAny(lanes[i]&mask,target))continue;
            int end=Math.Min((i+1)*width,pixels.Length);
            for(int j=i*width;j<end;j++){
                if((pixels[j]&0xffffff)!=rgb)continue;
                if(count==offsets.Length)return 0; // Dense colour: cannot prove uniqueness.
                offsets[count++]=j;
            }
        }
        return count;
    }

    ReadOnlySpan<int> JumpOffsets(Frame frame,int rgb){
        if(jumpTick!=motionFrameNumber||jumpGeneration!=generation){
            jumpTick=motionFrameNumber;jumpGeneration=generation;
            jumpFirst=jumpSecond=-1;jumpQueries=0;
        }
        if(++jumpQueries>8)return default;
        if(jumpFirst==rgb)return jumpOffsets.AsSpan(0,jumpCountA);
        if(jumpSecond==rgb)return jumpOffsets.AsSpan(JumpLimit,jumpCountB);
        if(jumpSecond!=-1)return default;
        int offset=jumpFirst<0?0:JumpLimit;
        var store=jumpOffsets??=new int[2*JumpLimit];
        int count=IndexInk(frame.Pixels,rgb,store.AsSpan(offset,JumpLimit));
        if(offset==0){jumpFirst=rgb;jumpCountA=count;}
        else{jumpSecond=rgb;jumpCountB=count;}
        return store.AsSpan(offset,count);
    }

    static int JumpDiff(int a,int b){
        int dr=(a&255)-(b&255);if(dr<0)dr=-dr;
        int dg=((a>>8)&255)-((b>>8)&255);if(dg<0)dg=-dg;
        int db=((a>>16)&255)-((b>>16)&255);if(db<0)db=-db;
        int d=dr>dg?dr:dg;
        return d>db?d:db;
    }

    Point? JumpInk(Frame f,LabelPatch p,ulong code,int colour,HudPalette palette){
        var b=p.Box;
        if(code==0||p.Plane!=null||p.Micro||p.Text.Length<3||selectionDragging||
           b.Width is <28 or >300||b.Height is <8 or >44||p.Samples.Length<12||
           f.Pixels.Length>4_200_000)return null;
        // Foreground may be an unsampled antialiased edge. Pick an actual sample.
        int ink=0,peak=249,a=-1,z=-1,span=0;
        for(int i=0;i<p.Samples.Length;i++){
            var s=p.Samples[i];
            if(!b.Contains(s.X,s.Y))continue;
            int c=s.Value&0xffffff;
            int light=Math.Max(c>>16,Math.Max((c>>8)&255,c&255));
            if(light>peak){a=i;peak=light;ink=c;}
        }
        if(a<0)return null;
        // Prefer a second sample of the same bright ink, far from the
        // first one. A shaded edge or background is a poor second anchor.
        int solid=-1,solidSpan=0;
        for(int i=0;i<p.Samples.Length;i++){
            var s=p.Samples[i];
            if(!b.Contains(s.X,s.Y))continue;
            int d=Math.Abs(p.Samples[a].X-s.X);
            if(d>span){span=d;z=i;}
            if((s.Value&0xffffff)==ink&&d>solidSpan){solidSpan=d;solid=i;}
        }
        if(solidSpan*3>=b.Width){z=solid;span=solidSpan;}
        if(z<0||span*3<b.Width)return null;
        var first=p.Samples[a];var far=p.Samples[z];
        Point? found=null;
        foreach(int pos in JumpOffsets(f,ink)){
            int y=pos/f.W;
            var at=new Point(pos-y*f.W-first.X,y-first.Y);
            var box=b;box.Offset(at);
            if(box.Left<1||box.Top<1||box.Right>=f.W||box.Bottom>=f.H||
               f.At(far.X+at.X,far.Y+at.Y)!=(far.Value&0xffffff))continue;
            // The complete bright glyph map, including gaps, must be
            // identical. Permit a small shade change only on non-bright
            // samples between verified strokes. No position carry.
            bool valid=true;int checkedPixels=0;
            foreach(var s in p.Samples){
                if(!b.Contains(s.X,s.Y))continue;
                int original=s.Value&0xffffff;
                int actual=f.At(s.X+at.X,s.Y+at.Y);
                if(actual!=original&&(original==ink||
                    (original&255)>=250||((original>>8)&255)>=250||(original>>16)>=250||
                    JumpDiff(actual,original)>12)){valid=false;break;}
                checkedPixels++;
            }
            if(!valid||checkedPixels<8)continue;
            // Samples reject most repeated strokes before the full walk.
            // Reuse the palette that produced this signature, even when
            // the new background contains other saturated colours.
            if(MatchHud(f,box,colour,palette)!=code)continue;
            if(found.HasValue)return null;
            found=at;
        }
        return found;
    }
}
