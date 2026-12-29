namespace LocalLens;

internal sealed partial class Live
{
    // At fractional pixel scales a nearest-neighbour blit may repeat column
    // k on one step and k+1 on the next. Match the complete ordered sequence
    // of full-colour columns. A changed pixel, omitted stroke or different
    // inter-word spacing must not be interpreted as a camera movement.
    sealed class PlateColumns
    {
        readonly (ulong Color,int End)[] columns;
        readonly int height,width;
        PlateColumns((ulong,int)[] runs,Size original){
            columns=runs;height=original.Height;width=original.Width;
        }
        static int Encode(Frame f,Rectangle r,Span<(ulong Color,int End)> runs){
            if(!PlateVisible(f,r)||r.Width is <42 or >254||r.Height is <7 or >13)return 0;
            int k=0;
            for(int x=r.Left;x<r.Right;x++){
                ulong col=14695981039346656037UL;
                for(int y=r.Top;y<r.Bottom;y++)
                    col=unchecked((col^(uint)f.At(x,y))*1099511628211UL);
                if(k==0||runs[k-1].Color!=col)k++;
                runs[k-1]=(col,x-r.Left+1);
            }
            return k;
        }
        internal static PlateColumns? Read(Frame f,Rectangle box){
            Span<(ulong Color,int End)> runs=stackalloc (ulong,int)[254];
            int count=Encode(f,box,runs);
            return count<24?null:new PlateColumns(runs[..count].ToArray(),box.Size);
        }
        internal bool Matches(Frame f,Rectangle box){
            if(height!=box.Height||Math.Abs(width-box.Width)>1)return false;
            Span<(ulong Color,int End)> runs=stackalloc (ulong,int)[254];
            if(Encode(f,box,runs)!=columns.Length)return false;
            int last=0;
            for(int i=0;i<columns.Length;i++){
                int drift=runs[i].End-columns[i].End;
                if(columns[i].Color!=runs[i].Color||Math.Abs(drift)>1||Math.Abs(drift-last)>1)return false;
                last=drift;
            }
            return true;
        }
    }

    Point? RefitPlate(Entry e,Frame f,out bool occupied){
        occupied=false;
        if(e.Columns==null)return null;
        Rectangle one=default;
        foreach(var b in PlateCandidates(f)){
            if(!e.Columns.Matches(f,b))continue;
            if(!one.IsEmpty)return null;
            one=b;
        }
        if(one.IsEmpty)return null;
        foreach(var other in active){
            if(other==e||!CurrentBox(other).IntersectsWith(one))continue;
            occupied=true;
            return null;
        }
        var old=e.Original;
        var delta=new Point(one.X-old.Box.X,one.Y-old.Box.Y);
        var patch=TinyAssist.Build(f,one,old.Text,false,-1);
        if(patch==null||patch.Box!=one||Motion.Follow(patch,f,Point.Empty,0,0)!=Point.Empty)return null;
        // Rebuild only the mask that changed, retaining the translation, identity
        // and original coordinate system. Never stretch a rendered glyph tile.
        e.Original=Motion.Shift(patch,-delta.X,-delta.Y) with{FontHint=old.FontHint,Bold=old.Bold};
        e.Source=Motion.ShiftX(e.Original,e.Delta.X);
        e.RebasedStamp=PlateStamp(f,one);e.Previous=null;
        visibleDirty=true;
        return delta;
    }

    static void CheckPlateColumns(Action<bool,string> require){
        var f=new Frame(new Size(220,48));
        var b=new Rectangle(6,5,62,10);
        var r=new Rectangle(80,22,63,10);
        for(int i=0;i<b.Width;i++)for(int j=0;j<b.Height;j++){
            int c=(i+1)*347+j;
            f.Pixels[(j+b.Top)*f.W+i+b.Left]=c;
            f.Pixels[(j+r.Top)*f.W+i+r.Left+(i>21?1:0)]=c;
            if(i==21)f.Pixels[(j+r.Top)*f.W+i+r.Left+1]=c;
        }
        var shape=PlateColumns.Read(f,b);
        require(shape!=null&&shape.Matches(f,r),"fractional scale can duplicate one exact colour column");
        f.Pixels[(r.Top+2)*f.W+r.Left+14]^=1;
        require(shape!=null&&!shape.Matches(f,r),"one changed stroke prevents a scaled plate match");
    }
}
