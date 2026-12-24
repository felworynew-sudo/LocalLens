using System.Drawing.Imaging;
namespace LocalLens;

// Keep only finished, visible lines. Scroll moves an immutable raster rather
// than reshaping glyphs and rebuilding the restoration mask every frame.
internal sealed class LineTiles
{
    sealed record Tile(string Text,Bitmap Image,ulong Serial,bool Finished){
        public bool Used;
        public Rectangle? Ink;
    }
    ulong serial;
    internal ulong NextId()=>++serial;
    readonly Dictionary<LabelPatch,Tile> items=new(ReferenceEqualityComparer.Instance);
    public void BeginFrame(){foreach(var tile in items.Values)tile.Used=false;}
    public void Clear(){BeginFrame();EndFrame();}
    public void EndFrame(){
        foreach(var pair in items){
            if(pair.Value.Used)continue;
            pair.Value.Image.Dispose();
            items.Remove(pair.Key);
        }
    }
    public bool Draw(Bitmap canvas,LabelPatch source,string text,Point delta){
        if(!Prepare(canvas.Size,source,text,delta,out var image,out var origin,out _))return false;
        using var g=Graphics.FromImage(canvas);
        g.DrawImageUnscaled(image,origin);
        return true;
    }
    internal bool Prepare(Size size,LabelPatch source,string text,Point delta,out Bitmap image,out Point origin,out ulong id,float detail=1){
        image=null!;origin=default;id=0;
        var b=source.Layout.Bounds(source.Box);
        if(source.Layout!=default&&!Inside(source.Box,delta,size))return false;
        if(!items.TryGetValue(source,out var tile)||tile.Text!=text||!tile.Finished){
            var paint=source.Restoration==null?source:source with{Mask=source.Restoration,Restoration=null};
            var local=Motion.ShiftX(paint,1-b.X) with{Text=text};
            var bitmap=new Bitmap(b.Width+2,b.Height,PixelFormat.Format32bppPArgb);
            if(source.Layout.SolidGuard!=0){
                using var surface=Graphics.FromImage(bitmap);
                using var brush=new SolidBrush(Color.FromArgb(source.Layout.SolidGuard));
                surface.FillRectangle(brush,local.Box.X-1,0,local.Box.Width+2,b.Height);
            }
            if(!local.Paint(bitmap,-b.Y,detail)){
                bitmap.Dispose();
                return false;
            }
            tile?.Image.Dispose();
            items[source]=tile=new Tile(text,bitmap,NextId(),detail>=1);
        }
        origin=new Point(b.X+delta.X-1,b.Y+delta.Y);
        // A wide, surveyed control can extend past a viewport edge long
        // before any letters leave it. Only inspect alpha once, on demand.
        // Both GDI and DirectComposition clip the empty tile margins.
        if(source.Layout!=default&&!Inside(b,delta,size)){
            var ink=tile.Ink??=VisibleInk(tile.Image,source.Layout.SolidGuard);
            if(ink.IsEmpty||!Inside(ink,origin,size))return false;
        }
        tile.Used=true;
        image=tile.Image;id=tile.Serial;
        return true;
    }
    static bool Inside(Rectangle b,Point d,Size s)=>b.Left+d.X>=0&&b.Top+d.Y>=0&&
        b.Right+d.X<=s.Width&&b.Bottom+d.Y<=s.Height;
    static unsafe Rectangle VisibleInk(Bitmap image,int guard){
        int w=image.Width,h=image.Height,left=w,right=-1,top=h,bottom=-1;
        var bits=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,image.PixelFormat);
        try{
            for(int y=0;y<h;y++){
                int* row=(int*)((byte*)bits.Scan0+(long)y*bits.Stride);
                for(int x=0;x<w;x++){
                    int pixel=row[x];
                    if((pixel>>24)==0||pixel==guard)continue;
                    left=Math.Min(left,x);right=Math.Max(right,x);
                    top=Math.Min(top,y);bottom=y;
                }
            }
        }finally{image.UnlockBits(bits);}
        return right<left?Rectangle.Empty:Rectangle.FromLTRB(left,top,right+1,bottom+1);
    }
}
