using System.Drawing.Imaging;
namespace LocalLens;

// Keep visible lines and a bounded set awaiting revalidation. Scroll moves an immutable raster rather
// than reshaping glyphs and rebuilding the restoration mask every frame.
internal sealed class LineTiles
{
    sealed record Tile(string Text,Bitmap Image,ulong Serial,float Detail){
        public bool Used;
        public Rectangle? Ink;
    }
    ulong serial;
    internal ulong NextId()=>++serial;
    readonly Dictionary<LabelPatch,Tile> items=new(ReferenceEqualityComparer.Instance);
    // A failed fit on the local, unclipped bitmap cannot be fixed by moving
    // the window. Keep only the identity/text for this visible line. Changes
    // to the font, layout, OCR patch or translation get a fresh attempt.
    sealed class Rejected(string text){
        public readonly string Text=text;
        public bool Used=true;
    }
    readonly Dictionary<LabelPatch,Rejected> rejected=new(ReferenceEqualityComparer.Instance);
    internal int FitMisses {get;private set;}
    const int HiddenTileLimit=8;
    const long HiddenByteLimit=512L*1024;
    int hiddenTiles;
    long hiddenBytes;
    public void BeginFrame(){
        hiddenTiles=0;hiddenBytes=0;
        foreach(var tile in items.Values)tile.Used=false;
        foreach(var miss in rejected.Values)miss.Used=false;
    }
    public void Clear(){BeginFrame();EndFrame();}
    public void EndFrame(){
        foreach(var pair in rejected)if(!pair.Value.Used)rejected.Remove(pair.Key);
        foreach(var pair in items){
            if(pair.Value.Used)continue;
            pair.Value.Image.Dispose();
            items.Remove(pair.Key);
        }
    }
    // Keep a recently hidden tile's finished raster alive for the next frame
    // when it is requested again as the same label and translation. Bound the
    // extra retention per frame and touch only cache metadata.
    internal bool RetainHidden(LabelPatch source,string text)=>RetainHidden(source,text,out _,out _);
    internal bool RetainHidden(LabelPatch source,string text,out ulong id,out Size size){
        id=0;size=default;
        if(text==null||!items.TryGetValue(source,out var tile))return false;
        if(tile.Used||tile.Text!=text||tile.Detail!=1)return false;
        if(hiddenTiles>=HiddenTileLimit)return false;
        long bytes=(long)tile.Image.Width*tile.Image.Height*4;
        if(hiddenBytes+bytes>HiddenByteLimit)return false;
        tile.Used=true;
        hiddenTiles++;
        hiddenBytes+=bytes;
        id=tile.Serial;size=tile.Image.Size;
        return true;
    }
    public bool Draw(Bitmap canvas,LabelPatch source,string text,Point delta){
        if(!Prepare(canvas.Size,source,text,delta,out var image,out var origin,out _))return false;
        using var g=Graphics.FromImage(canvas);
        g.DrawImageUnscaled(image,origin);
        return true;
    }
    internal bool Prepare(Size size,LabelPatch source,string text,Point delta,out Bitmap image,out Point origin,out ulong id,float detail=1){
        image=null!;origin=default;id=0;
        if(rejected.TryGetValue(source,out var miss)){
            if(miss.Text==text){miss.Used=true;return false;}
            rejected.Remove(source);
        }
        var b=source.Layout.Bounds(source.Box);
        if(source.Layout!=default&&!Inside(source.Box,delta,size))return false;
        // Fast tracking may request the same tile several times between two
        // background updates. Reuse its glyphs for up to 28 ms, always
        // publishing the final patch, and never regressing a finished tile.
        detail=float.IsFinite(detail)?Math.Clamp(detail,0,1):1;
        if(!items.TryGetValue(source,out var tile)||tile.Text!=text||
           tile.Detail<1&&(detail>=1||detail-tile.Detail>=.2f)){
            var bitmap=Raster(source,text,detail);
            if(!Accept(source,text,bitmap,detail))return false;
            tile=items[source];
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
    // Immutable input, a new local bitmap and no references to the live
    // scene or its tile cache. Ownership transfers to Accept on the UI.
    internal static Bitmap? Raster(LabelPatch source,string text,float detail=1){
        var b=source.Layout.Bounds(source.Box);
        var paint=source.Restoration==null?source:source with{Mask=source.Restoration,Restoration=null};
        var local=Motion.ShiftX(paint,1-b.X) with{Text=text};
        var bitmap=new Bitmap(b.Width+2,b.Height,PixelFormat.Format32bppPArgb);
        try{
            if(source.Layout.SolidGuard!=0){
                using var surface=Graphics.FromImage(bitmap);
                using var brush=new SolidBrush(Color.FromArgb(source.Layout.SolidGuard));
                surface.FillRectangle(brush,local.Box.X-1,0,local.Box.Width+2,b.Height);
            }
            if(local.Paint(bitmap,-b.Y,detail))return bitmap;
        }catch{bitmap.Dispose();throw;}
        bitmap.Dispose();
        return null;
    }
    internal bool Accept(LabelPatch source,string text,Bitmap? bitmap,float detail=1){
        if(bitmap==null){
            // Only intrinsic failures, never clipping against the viewport.
            FitMisses++;
            if(rejected.Count<16)rejected[source]=new Rejected(text);
            return false;
        }
        rejected.Remove(source);
        if(items.TryGetValue(source,out var previous))previous.Image.Dispose();
        items[source]=new Tile(text,bitmap,NextId(),detail){Used=true};
        return true;
    }
    internal bool Ready(LabelPatch source,string text)=>
        (items.TryGetValue(source,out var tile)&&tile.Text==text&&tile.Detail==1)||
        (rejected.TryGetValue(source,out var miss)&&miss.Text==text);
    internal bool CanStage=>rejected.Count<16;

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
