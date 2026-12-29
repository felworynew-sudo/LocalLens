namespace LocalLens;

internal sealed partial class Live
{
    // Transparent game labels must use their exact ink. A conventional
    // foreground estimate can select the passing scenery or the drop shadow.
    static bool ExactCore(Frame f,Rectangle b,out int ink){
        if(HudInk(f,b,out ink)!=0&&ink>=0)return true;
        if(HudAnchor(f,b,out int mode,out var palette)==0)return false;
        if(mode==ColourGlyphs&&palette.Secondary<0){ink=palette.Primary;return true;}
        if(mode==WhiteGlyphs){ink=0xffffff;return true;}
        return false;
    }
    internal static List<LabelPatch> ExtractHudCaptions(Frame f,IEnumerable<(string Text,Rectangle Box)> nodes){
        var patches=new List<LabelPatch>();
        foreach(var (text,b) in nodes){
            if(text.Length is <3 or >160||text.Any(char.IsDigit)||text.Contains("://")||
               !SourceLanguage.AcceptsText(text,"en")||patches.Exists(p=>p.Box.IntersectsWith(b))||
               !ExactCore(f,b,out int ink))continue;
            var pixels=new List<(int X,int Y)>();
            for(int y=b.Top;y<b.Bottom;y++)for(int x=b.Left;x<b.Right;x++)
                if(f.At(x,y)==ink)pixels.Add((x,y));
            if(pixels.Count<60)continue;

            // Accept a diagonal shadow only if a single dark colour traces
            // most of the glyphs in one direction, but not the opposite one.
            int shift=0,shade=-1;
            for(int d=1;d<=3&&b.Right+d<=f.W&&b.Bottom+d<=f.H;d++){
                int votes=0,candidate=-1,exposed=0;
                foreach(var (x,y) in pixels){
                    int c=f.At(x+d,y+d);
                    if(c==ink)continue;
                    exposed++;
                    if(votes==0)candidate=c;
                    votes+=c==candidate?1:-1;
                }
                if(votes==0||exposed*3<pixels.Count||(candidate&0x808080)!=0)continue;
                int hits=0,reverse=0;
                foreach(var (x,y) in pixels){
                    if(f.At(x+d,y+d)==candidate)hits++;
                    if(x>=d&&y>=d&&f.At(x-d,y-d)==candidate)reverse++;
                }
                if(hits*4>=exposed*3&&reverse*2<hits){shift=d;shade=candidate;break;}
            }
            int Background(int x,int y){
                for(int r=1;r<=6;r++){
                    int c;
                    if(x>=r&&(c=f.At(x-r,y))!=ink&&c!=shade)return c;
                    if(y>=r&&(c=f.At(x,y-r))!=ink&&c!=shade)return c;
                    if(x+r<f.W&&(c=f.At(x+r,y))!=ink&&c!=shade)return c;
                    if(y+r<f.H&&(c=f.At(x,y+r))!=ink&&c!=shade)return c;
                }
                return f.At(x,Math.Max(0,b.Top-1));
            }
            var mask=new (int X,int Y,int Background)[pixels.Count];
            var samples=new List<(int,int,int)>(96);
            int sampleStep=Math.Max(1,pixels.Count/32),band=b.Top>1?b.Top-2:Math.Min(f.H-1,b.Bottom+1);
            for(int i=0;i<pixels.Count;i++){
                var (x,y)=pixels[i];
                mask[i]=(x,y,Background(x,y));
                if(i%sampleStep==0){samples.Add((x,y,ink));samples.Add((x,band,f.At(x,band)));}
            }
            var p=new LabelPatch(b,text,Color.FromArgb(ink|unchecked((int)0xff000000)),mask,
                samples.ToArray(),LabelPatch.EstimateBold(mask,b));
            if(shift>0){
                var restore=new List<(int,int,int)>(pixels.Count*2);
                restore.AddRange(mask);
                foreach(var (x,y) in pixels)
                    if(f.At(x+shift,y+shift)==shade)restore.Add((x+shift,y+shift,Background(x+shift,y+shift)));
                p=p with{Restoration=restore.ToArray(),ShadowAlpha=175,
                    Layout=new LabelLayout(0,shift,-1){Below=shift}};
            }
            patches.Add(p);
        }
        return patches;
    }
}
