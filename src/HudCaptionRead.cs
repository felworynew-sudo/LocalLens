using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
namespace LocalLens;

// One compact OCR sheet for stacked, flat-colour game captions. No retained images.
// Only for the game OCR worker, after map detection, with English source.
internal static class HudCaptionRead
{
    const int Gap=16;
    // Large pixel fonts become harder to recognize after Windows scales
    // them. Sample the glyph sheet at approximately 14–18 pixels per row.
    // The full-resolution frame, masks and tracking coordinates never change.
    readonly record struct Strip(Rectangle Box,int Colour,int Top,bool Thin=false){
        public int Scale2=>Thin?3:Box.Height>=27?4:Box.Height>=20?3:2;
        // Core detection trims the antialiased edge. Include one screen
        // pixel per side in the recognition sheet only.
        public int Width=>((Box.Width+(Thin?2:0))*2+Scale2-1)/Scale2;
        public int Height=>((Box.Height+(Thin?2:0))*2+Scale2-1)/Scale2;
        public int Original(int pixel)=>Thin?(pixel*3+1)/2-1:pixel*Scale2/2;
    }

    internal static void VerifySheet(Action<bool,string> require){
        bool bounded=true;
        for(int h=8;h<=32;h++)for(int w=28;w<=1410;w++){
            var strip=new Strip(new Rectangle(0,0,w,h),0,0);
            bounded &= strip.Original(strip.Width-1)<w&&strip.Original(strip.Height-1)<h&&
                strip.Original(strip.Width)>=w&&strip.Original(strip.Height)>=h;
            if(h<20)bounded &= strip.Width==w&&strip.Height==h;
        }
        require(bounded,"compact HUD sheet stays inside the original at all scales and odd dimensions");
        var large=new Strip(new Rectangle(0,0,105,24),0,0);
        require(large.Width==70&&large.Height==16&&large.Original(20)==30,
            "150 percent game ink returns to its original physical pixel coordinates");
        require(AcceptThin(334,24,636,150,20)&&
            !AcceptThin(334,24,300,150,20)&&!AcceptThin(334,24,8016,334,24)&&
            !AcceptThin(200,24,400,40,24)&&!AcceptThin(200,24,400,100,10)&&
            !AcceptThin(27,24,200,20,24),
            "thin 150 percent strips accept sparse exact cores but reject noise and fills");
        var scaled=new Strip(new Rectangle(0,0,105,19),0xffff00,0,true);
        require(scaled.Height==14&&scaled.Width==72&&scaled.Original(0)==-1&&
            scaled.Original(scaled.Height-1)==19,"fractional HUD keeps bottom strokes on the OCR sheet");
        var rows=new List<Strip>{
            new(new Rectangle(0,0,180,16),0xffff40,0),
            new(new Rectangle(0,30,112,21),0xffff40,0),
            new(new Rectangle(140,30,110,21),0xffff40,0),
            new(new Rectangle(0,60,106,21),0xffff40,0),
            new(new Rectangle(0,90,120,21),0xffff40,0)};
        PreserveEdges(rows,[(0,16),(30,21),(60,21),(91,21)]);
        require(!rows.Any(s=>s.Thin),"repeated words in two rows do not switch the HUD sampler");
        PreserveEdges(rows,[(30,21),(60,21),(90,21)]);
        require(!rows[0].Thin&&rows.Skip(1).All(s=>s.Thin)&&rows[1].Width==76&&rows[1].Box.Width==112,
            "three matching scaled HUD rows restore edge pixels without shifting the original ink");
        var frame=new Frame(new Size(105,19));
        Array.Fill(frame.Pixels,0x203040);
        frame.Pixels[frame.W+1]=0xdddd10;
        require(!Covered(frame,scaled,0,0)&&!Covered(frame,scaled,1,0)&&Covered(frame,scaled,1,1)&&
            !Covered(frame,scaled,scaled.Width-1,scaled.Height-1),
            "fractional HUD samples antialiasing only within the capture");
        var guard=new Frame(new Size(32,32));
        Array.Fill(guard.Pixels,0x203040);
        for(int y=2;y<10;y++)for(int x=2;x<30;x++)guard.Pixels[y*guard.W+x]=0xffff00;
        require(Linked(guard,2,2,28,8,0xffff00,224)&&
            Confirmed(guard,new Rectangle(2,2,28,8),0xffff00),
            "exact cores must form linked strokes for a confirmed caption");
        Array.Fill(guard.Pixels,0x203040);
        int isolated=0;
        for(int y=0;y<28&&isolated<42;y+=2)for(int x=0;x<28&&isolated<42;x+=2){
            guard.Pixels[y*guard.W+x]=0x00ffff;isolated++;
        }
        require(!Linked(guard,0,0,28,28,0x00ffff,42)&&
            !Confirmed(guard,new Rectangle(0,0,24,20),0x00ffff),
            "isolated bright pixels cannot pass the thin strip or result pixel checks");
    }

    // A scaled HUD can have enough ink for the ordinary split, while
    // downsampling its exact cores alone drops whole strokes. Match the
    // row boundaries already found in this scan. Require three distinct
    // coloured rows before using the padded sampler, no second OCR pass.
    static void PreserveEdges(List<Strip> strips,ReadOnlySpan<(int Top,int Height)> bands){
        if(bands.Length is <3 or >=24)return;
        uint mask=0;int last=-1,rows=0;
        for(int i=0;i<strips.Count;i++){
            var s=strips[i];var box=s.Box;
            if(box.Height is <20 or >26)continue;
            foreach(var b in bands){
                if(b.Top!=box.Top||b.Height!=box.Height)continue;
                mask|=1u<<i;
                if(box.Top!=last&&s.Colour!=0xffffff&&box.Width>=100){last=box.Top;rows++;}
                break;
            }
        }
        if(rows<3)return;
        for(int i=0;i<strips.Count;i++)
            if((mask&(1u<<i))!=0)strips[i]=strips[i] with{Thin=true};
    }

    static bool Ink(int c){
        if(c==0xffffff)return true;
        int r=c>>16,g=c>>8&255,b=c&255;
        return (r>=250||g>=250||b>=250)&&(r==g||g==b||r==b)&&(r<210||g<210||b<210);
    }

    // A 150 percent bilinear frame keeps only exact stroke cores. Allow half
    // the normal ink count and density, but require cores on enough distinct
    // rows and columns and linked into strokes so scattered highlights fail.
    static bool AcceptThin(int w,int h,int ink,int cols,int rows)=>
        w>=28&&w<=1410&&ink>=40&&ink*24>=w*h&&ink*2<=w*h&&
        cols*4>=w&&rows>=4&&rows*2>=h;

    static bool Linked(Frame f,int left,int top,int w,int h,int colour,int ink){
        int n=0,linked=0;
        for(int y=top;y<top+h;y++){
            int at=y*f.W+left;
            for(int x=0;x<w;x++){
                if((f.Pixels[at+x]&0xffffff)!=colour)continue;
                n++;
                if((x>0&&(f.Pixels[at+x-1]&0xffffff)==colour)||
                   (x+1<w&&(f.Pixels[at+x+1]&0xffffff)==colour)||
                   (y>top&&(f.Pixels[at-f.W+x]&0xffffff)==colour)||
                   (y+1<top+h&&(f.Pixels[at+f.W+x]&0xffffff)==colour))linked++;
            }
        }
        return n>=40&&linked*3>=ink*2;
    }

    // Reject texture noise, broad highlights and panel fills. A colour change
    // separates a label from its value even when there is no extra space.
    static void Split(Frame f,int y,int h,List<Strip> strips,bool thin){
        int left=-1,right=0,ink=0,colour=-1,cols=0;
        int maxGap=thin?2*h+4:h;
        uint rowMask=0;
        for(int x=0;x<=f.W;x++){
            int c=-1,n=0;
            uint colRows=0;
            if(x<f.W){
                int row=0;
                for(int j=y*f.W+x;j<(y+h)*f.W;j+=f.W,row++){
                    int v=f.Pixels[j]&0xffffff;
                    if(!Ink(v)||thin&&!FullChannel(v))continue;
                    if(c>=0&&v!=c){n=0;c=-1;colRows=0;break;}
                    c=v;n++;
                    colRows|=1u<<row;
                }
            }
            if(left>=0&&(x==f.W||x-right>maxGap||n>0&&c!=colour)){
                int w=right-left;
                bool ok;
                if(thin)ok=AcceptThin(w,h,ink,cols,BitOperations.PopCount(rowMask))&&
                    Linked(f,left,y,w,h,colour,ink);
                else ok=w>=28&&w<=(h>=20?1410:940)&&ink>=80&&ink*2<=w*h&&ink*12>=w*h;
                if(ok&&strips.Count<=16)
                    strips.Add(new Strip(new Rectangle(left,y,w,h),colour,0,thin));
                left=-1;ink=0;cols=0;rowMask=0;
            }
            if(n==0)continue;
            if(left<0){left=x;colour=c;cols=0;rowMask=0;}
            right=x+1;ink+=n;cols++;rowMask|=colRows;
        }
    }

    static bool FullChannel(int c)=>(c&255)==255||((c>>8)&255)==255||(c>>16)==255;
    static bool Covered(Frame f,in Strip s,int x,int y){
        int sx=s.Box.Left+s.Original(x),sy=s.Box.Top+s.Original(y);
        if(!s.Thin)return f.At(sx,sy)==s.Colour;
        // Only OCR may read blended pixels. The shape check below and
        // all later tracking still require exact ink from the live frame.
        return (uint)sx<(uint)f.W&&(uint)sy<(uint)f.H&&Frame.Diff(f.At(sx,sy),s.Colour)<=80;
    }

    static bool Confirmed(Frame f,Rectangle b,int colour){
        if(b.Width<24||b.Height<8)return false;
        int n=0,cols=0;
        uint rows=0;
        for(int x=b.Left;x<b.Right;x++){
            bool any=false;
            int at=b.Top*f.W+x;
            for(int y=b.Top;y<b.Bottom;y++,at+=f.W)
                if((f.Pixels[at]&0xffffff)==colour){
                    n++;any=true;rows|=1u<<(y-b.Top);
                }
            if(any)cols++;
        }
        int rowCount=BitOperations.PopCount(rows);
        return n>=16&&cols>=6&&cols*5>=b.Width&&rowCount>=3&&rowCount*4>=b.Height;
    }

    internal static unsafe List<(string Text,Rectangle Box)>? Scan(Frame f,WindowsText reader,
        bool game,bool map,Func<bool> stop){
        if(!game||map||f.W<320||f.H<180||(long)f.W*f.H>2400000||stop())return null;
        var strips=new List<Strip>(12);
        // Keep only row boundaries until the ordinary sheet fails.
        Span<(int Top,int Height)> bands=stackalloc (int,int)[24];
        int start=-1,thinStart=-1,coloured=0,bandCount=0;
        for(int y=0;y<=f.H;y++){
            if((y&63)==0&&stop())return null;
            int runs=0,count=0,exactRuns=0,exact=0;
            if(y<f.H)for(int x=y*f.W,end=x+f.W;x<end;){
                int c=f.Pixels[x++]&0xffffff;
                if(!Ink(c))continue;
                int a=x-1;
                while(x<end&&(f.Pixels[x]&0xffffff)==c)x++;
                if(x-a>24)continue;
                runs++;count+=x-a;
                if(FullChannel(c)){exactRuns++;exact+=x-a;}
            }
            bool row=runs>=4&&count>=8&&count*4<f.W*3;
            if(row){if(start<0)start=y;}
            else if(start>=0){
                int h=y-start;
                if(strips.Count<=16&&h is >=8 and <=32){
                    int old=strips.Count;
                    Split(f,start,h,strips,false);
                    for(int i=old;i<strips.Count;i++)
                        if(strips[i].Colour!=0xffffff&&strips[i].Box.Width>=100){coloured++;break;}
                }
                start=-1;
            }
            bool thinRow=exactRuns>=4&&exact>=8&&exact*4<f.W*3;
            if(thinRow){if(thinStart<0)thinStart=y;}
            else if(thinStart>=0){
                int h=y-thinStart;
                if(h is >=18 and <=26&&bandCount<bands.Length)bands[bandCount++]=(thinStart,h);
                thinStart=-1;
            }
        }
        if(stop())return null;
        bool thin=coloured<3||strips.Count is <4 or >16;
        if(thin){
            if(bandCount<3||bandCount==bands.Length)return null;
            strips.Clear();coloured=0;
            foreach(var band in bands[..bandCount]){
                if(stop())return null;
                int first=strips.Count;
                Split(f,band.Top,band.Height,strips,true);
                if(strips.Count>16)return null;
                for(int i=first;i<strips.Count;i++)
                    if(strips[i].Colour!=0xffffff&&strips[i].Box.Width>=100){coloured++;break;}
            }
            if(coloured<3||strips.Count<4)return null;
        }
        else PreserveEdges(strips,bands[..bandCount]);
        var chosen=strips;
        int width=0,height=Gap;
        for(int i=0;i<chosen.Count;i++){
            var s=chosen[i];
            chosen[i]=s with{Top=height};
            width=Math.Max(width,s.Width+2*Gap);
            height+=s.Height+Gap;
            if(width*height>400000)return null;
        }

        using var image=new Bitmap(width,height,PixelFormat.Format32bppRgb);
        var data=image.LockBits(new Rectangle(0,0,width,height),ImageLockMode.WriteOnly,PixelFormat.Format32bppRgb);
        try{
            for(int y=0;y<height;y++)new Span<int>((byte*)data.Scan0+y*data.Stride,width).Fill(-1);
            foreach(var s in chosen)for(int y=0;y<s.Height;y++){
                int* row=(int*)((byte*)data.Scan0+(s.Top+y)*data.Stride)+Gap;
                for(int x=0;x<s.Width;x++)
                    if(Covered(f,s,x,y))row[x]=unchecked((int)0xff000000);
            }
        }finally{image.UnlockBits(data);}
        var nodes=reader.Read(image);
        if(nodes==null||stop())return null;
        var output=new List<(string Text,Rectangle Box)>();
        foreach(var (text,box) in nodes){
            if(text.Length<3||text.Any(char.IsDigit))continue;
            foreach(var s in chosen){
                if(box.Y<s.Top-3||box.Bottom>s.Top+s.Height+3)continue;
                int left=Math.Max(0,s.Original(box.Left-Gap)-1);
                int right=Math.Min(s.Box.Width,s.Original(box.Right-Gap)+1);
                if(right-left<24)break;
                var mapped=new Rectangle(s.Box.X+left,s.Box.Y,right-left,s.Box.Height);
                if(!s.Thin||Confirmed(f,mapped,s.Colour))output.Add((text,mapped));
                break;
            }
        }
        return output.Count>=3?output:null;
    }
}
