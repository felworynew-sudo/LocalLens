namespace LocalLens;

// Use interior margin samples only when they explain most of a padded UI control.
// A tight OCR word often has no margins and is handled by the glyph extractor.
internal static class MaskRefiner
{
    internal static LabelPatch? Extract(Frame f, Rectangle area, string text, bool control)
    {
        if (!control || area.Width < 30 || area.Height < 18 || area.Width > 1300 || area.Height > 180)
            return LabelPatch.Extract(f, area, text, control);
        area.Intersect(new Rectangle(0,0,f.W,f.H));
        if (area.Width < 30 || area.Height < 18) return null;
        int inset = Math.Clamp(area.Height / 10, 3, 10);
        var r = Rectangle.Inflate(area,-inset,-inset);
        int x0=r.Left, x1=r.Right-1, y0=r.Top, y1=r.Bottom-1;
        int a=f.At(x0,y0), b=f.At(x1,y0), c=f.At(x0,y1), d=f.At(x1,y1);
        bool flat=a==b && b==c && c==d;
        int Bg(int x,int y)
        {
            if (flat) return a;
            float u=(x-x0)/(float)(x1-x0), v=(y-y0)/(float)(y1-y0);
            int Channel(int shift)
            {
                float top=((a>>shift)&255)*(1-u)+((b>>shift)&255)*u;
                float bottom=((c>>shift)&255)*(1-u)+((d>>shift)&255)*u;
                return Math.Clamp((int)(top*(1-v)+bottom*v+.5f),0,255)<<shift;
            }
            return Channel(0)|Channel(8)|Channel(16);
        }

        int good=0,count=0;
        for(int y=y0;y<=y1;y+=Math.Max(1,r.Height/10))
        for(int x=x0;x<=x1;x+=Math.Max(1,r.Width/32)){
            count++;
            if(Frame.Diff(f.At(x,y),Bg(x,y))<=6)good++;
        }
        if(good*100<count*65)return LabelPatch.Extract(f,area,text,true);

        // A word touching an inset edge could be clipped by the inset.
        // Fall back to the full control in that case.
        var pixels=new List<(int X,int Y,int Background)>();
        for(int x=x0;x<=x1;x++)
        for(int y=y0;y<=y1;y++){
            int bg=Bg(x,y);
            if(Frame.Diff(f.At(x,y),bg)<10)continue;
            if(x==x0||x==x1||y==y0||y==y1)return LabelPatch.Extract(f,area,text,true);
            pixels.Add((x,y,bg));
        }
        if(pixels.Count<10)return null;

        // A detached square pictogram at either end must stay outside the
        // text mask, even if it is painted in the same colour as the letters.
        int first=0,last=pixels.Count-1;
        int low=pixels.Min(p=>p.Y),high=pixels.Max(p=>p.Y);
        int h=high-low+1;
        bool oneWord=!text.Any(char.IsWhiteSpace);
        int gap=Math.Max(4,(int)(h*(oneWord ? .3 : .54)));
        bool Icon(int w,int rest)=>w>=h*.44 && w<=h*1.65 && rest>=h*1.05;
        for(int i=1;i<=last;i++){
            if(pixels[i].X-pixels[i-1].X<=gap)continue;
            int left=pixels[i-1].X-pixels[first].X+1;
            int right=pixels[last].X-pixels[i].X+1;
            if(Icon(left,right))first=i;
            break;
        }
        for(int i=last;i>first;i--){
            if(pixels[i].X-pixels[i-1].X<=gap)continue;
            int left=pixels[i-1].X-pixels[first].X+1;
            int right=pixels[last].X-pixels[i].X+1;
            if(Icon(right,left))last=i-1;
            break;
        }
        int peak=0,ink=0;
        low=y1;high=y0;
        for(int i=first;i<=last;i++){
            var p=pixels[i];
            low=Math.Min(low,p.Y);high=Math.Max(high,p.Y);
            int color=f.At(p.X,p.Y), contrast=Frame.Diff(color,p.Background);
            if(contrast>peak){peak=contrast;ink=color;}
        }
        var box=Rectangle.FromLTRB(pixels[first].X,low,pixels[last].X+1,high+1);
        int n=last-first+1;
        if(peak<48||box.Height<5||box.Width<7||n<10||n>box.Width*box.Height*.81)return null;
        var samples=new List<(int,int,int)>();
        for(int i=first;i<=last;i+=Math.Max(1,n/32)){
            var p=pixels[i];
            samples.Add((p.X,p.Y,f.At(p.X,p.Y)));
            samples.Add((p.X,low-1,f.At(p.X,low-1)));
        }
        var kept=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pixels).Slice(first,n).ToArray();
        return new(box,text,Color.FromArgb(ink|unchecked((int)0xff000000)),kept,samples.ToArray(),
            LabelPatch.EstimateBold(kept,box)){
                Layout=LabelLayout.Measure(r,box,
                    first>0?pixels[first-1].X+1:null,
                    last+1<pixels.Count?pixels[last+1].X:null)
            };
    }
}

