using System.Buffers;
using System.Drawing;

namespace LocalLens;

// Tiny, antialiased UI labels that disappear when thresholding the entire
// screenshot. Infer the background immediately above AND below each stroke.
// Work on the source pixels. The caller pads and scales accepted boxes.
internal static class TinyRegions
{
    readonly record struct Proposal(Rectangle Box,int Score)
    {
        internal int Merit=>Score+Math.Min(14,Box.Width/5);
    }

    internal static List<Rectangle> Find(Frame f)
    {
        if(f==null || f.W<14 || f.H<7 || (long)f.W*f.H>1_500_000)return new();
        int w=f.W,h=f.H,n=w*h;
        byte[] grey=ArrayPool<byte>.Shared.Rent(n), ink=ArrayPool<byte>.Shared.Rent(n);
        try
        {
            for(int i=0;i<n;i++)
            {
                int c=f.Pixels[i];
                grey[i]=(byte)((((c>>16)&255)+2*((c>>8)&255)+(c&255))>>2);
            }
            var proposals=new List<Proposal>(48);
            Array.Clear(ink,0,w);
            Array.Clear(ink,n-w,w);
            for(int sign=1;sign>=-1;sign-=2)
            {
                for(int y=1;y<h-1;y++)
                {
                    int above=Math.Min(y,6),below=Math.Min(h-1-y,6);
                    for(int i=y*w,end=i+w;i<end;i++)
                    {
                        int c=grey[i]*sign,a=c,b=c;
                        for(int d=w;d<=above*w;d+=w)a=Math.Max(a,grey[i-d]*sign);
                        for(int d=w;d<=below*w;d+=w)b=Math.Max(b,grey[i+d]*sign);
                        int floor=Math.Min(a,b);
                        ink[i]=(byte)(Math.Abs(a-b)>48 || floor<(sign==1?104:-151) ? 0 : floor-c);
                    }
                }
                // Horizontal runs tolerate small counters and inter-word gaps.
                // Bound seed work independently of how busy the backdrop is.
                int budget=3600;
                for(int y=1;y<h-1 && budget>0;y++)
                {
                    int l=-1,r=-1,count=0;
                    for(int x=0;x<w;x++)
                    {
                        if(ink[y*w+x]<38)continue;
                        if(l<0||x-r>4)
                        {
                            if(count>=5 && budget-- > 0)Probe(grey,ink,w,h,l,r,y,proposals);
                            l=x;count=0;
                        }
                        r=x;count++;
                    }
                    if(count>=5&&budget-- > 0)Probe(grey,ink,w,h,l,r,y,proposals);
                }
            }
            var result=new List<Rectangle>(24);
            foreach(var p in proposals.OrderByDescending(p=>Priority(p,grey,w)))
            {
                // No duplicating a word already covered by a complete line.
                if(result.Exists(r=>Overlaps(r,p.Box)))continue;
                result.Add(p.Box);
                if(result.Count>=24)break;
            }
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(grey,true);
            ArrayPool<byte>.Shared.Return(ink,true);
        }
    }

    // Spend the limited OCR calls on labels with a word break before long
    // uninterrupted runs (file names, environment values and path lists).
    // Only rank the final non-overlapping proposals. Never split the box.
    static int Priority(Proposal p,byte[] grey,int stride)
    {
        var b=p.Box;
        int score=p.Merit;
        if(b.Width>b.Height*18)return score-26;
        if(b.Width<b.Height*4)return score;
        int above=(b.Top-1)*stride,below=b.Bottom*stride;
        int guard=Math.Max(4,b.Height),gaps=0,last=b.Left;
        for(int x=b.Left+guard;x<b.Right-guard;x++)
        {
            int a=grey[above+x],z=grey[below+x];
            if(Math.Abs(a-z)>22)continue;
            int bg=(a+z)>>1,peak=0;
            for(int y=b.Top;y<b.Bottom;y++)
                peak=Math.Max(peak,Math.Abs(grey[y*stride+x]-bg));
            if(peak>25 || x-last<guard)continue;
            gaps++;
            last=x;
            if(gaps==2)break;
        }
        if(gaps>0)score+=16+5*gaps;
        if(b.Height>=4 && b.Width<=b.Height*16)score+=8;
        return score;
    }

    internal static void Tests(Action<bool,string> require)
    {
        const int stride=48;
        var grey=new byte[stride*6];
        Array.Fill(grey,(byte)230);
        var row=new Proposal(new Rectangle(2,1,39,4),55);
        for(int y=1;y<=4;y++)
            for(int x=2;x<41;x++)grey[y*stride+x]=(byte)(x%2==0?60:92);
        int solid=Priority(row,grey,stride);
        for(int y=1;y<=4;y++)grey[y*stride+22]=230;
        require(Priority(row,grey,stride)>solid,"tiny prefer visible word breaks");
        grey[stride+22]=80;
        require(Priority(row,grey,stride)==solid,"tiny reject partial gap");
    }

    static bool Overlaps(Rectangle a,Rectangle b)
    {
        int dx=Math.Min(a.Right,b.Right)-Math.Max(a.Left,b.Left);
        int dy=Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top);
        return dx*100>=Math.Min(a.Width,b.Width)*46 && dy*2>=Math.Min(a.Height,b.Height);
    }

    static void Probe(byte[] grey,byte[] ink,int w,int h,int left,int right,int y,List<Proposal> proposals)
    {
        int seed=right-left+1;
        if(seed is <9 or >244)return;
        int top=y,bottom=y;
        bool Active(int row)
        {
            int mass=0,count=0,offset=row*w;
            for(int x=left;x<=right;x++)
            {
                int v=ink[offset+x];
                if(v>=23){mass+=v;count++;}
            }
            return mass>=Math.Max(58,seed*3)&&count>=Math.Max(1,seed/23);
        }
        void Expand()
        {
            while(top>1&&y-top<10&&Active(top-1))top--;
            while(bottom<h-2&&bottom-y<10&&Active(bottom+1))bottom++;
        }
        Expand();
        int height=bottom-top+1;
        if(height is <2 or >11)return;
        bool Occupied(int x)
        {
            for(int j=top;j<=bottom;j++)if(ink[j*w+x]>=33)return true;
            return false;
        }
        int gap=Math.Clamp(height*55/100,2,4);
        for(int x=left-1;x>=0&&left-x<=gap+1&&right-left<245;x--)if(Occupied(x))left=x;
        for(int x=right+1;x<w&&x-right<=gap+1&&right-left<245;x++)if(Occupied(x))right=x;
        if(right-left>=245)return;
        Expand();
        height=bottom-top+1;
        if(height is <3 or >11)return;
        // A checkbox or an icon touching an outer column tends to continue
        // above and below the text. Leave that column outside the crop.
        int inner=left;
        while(inner<=right && ink[(top-1)*w+inner]>=32 && ink[(bottom+1)*w+inner]>=32)inner++;
        if(inner>left && inner-left<=3 && inner+1<right&&!Occupied(inner)&&!Occupied(inner+1))
        {
            while(inner<=right&&!Occupied(inner))inner++;
            left=inner;
        }
        int width=right-left+1;
        if(width is <11 or >245 || width*10<21*height || width>height*34)return;

        // Flat margins and multiple alternations on several rows reject rules,
        // solid icons and most photographic or textured scenery.
        int area=width*height,edges=0,on=0,massTotal=0,rows=0,peak=0,border=0,sum=0;
        for(int x=left;x<=right;x++)sum+=grey[(top-1)*w+x]+grey[(bottom+1)*w+x];
        int background=sum/(2*width);
        for(int x=left;x<=right;x++)
            if(Math.Abs(grey[(top-1)*w+x]-background)>23||
               Math.Abs(grey[(bottom+1)*w+x]-background)>23)border++;
        if(border*3>width)return;
        for(int j=top;j<=bottom;j++)
        {
            int transitions=0;
            for(int x=left;x<=right;x++)
            {
                int i=j*w+x,v=ink[i];
                if(v>=33){on++;massTotal+=v;peak=Math.Max(peak,v);}
                if(x>left&&Math.Abs(v-ink[i-1])>=28)transitions++;
            }
            edges+=transitions;
            if(transitions>=Math.Max(3,width/6))rows++;
        }
        if(on*9<area || on*10>area*9 || peak<55 || rows<2 || edges*100<area*18)return;
        int score=(int)Math.Round((edges*46+massTotal/3.0)/area+Math.Min(width,66)*.35+
            Math.Min(height,7)*3-55.0*border/width);
        var candidate=new Proposal(Rectangle.FromLTRB(left,top,right+1,bottom+1),score);
        int weakest=0;
        for(int i=0;i<proposals.Count;i++)
        {
            if(Overlaps(proposals[i].Box,candidate.Box))
            {
                if(candidate.Merit>proposals[i].Merit)proposals[i]=candidate;
                return;
            }
            if(proposals[i].Merit<proposals[weakest].Merit)weakest=i;
        }
        if(proposals.Count<72)proposals.Add(candidate);
        else if(candidate.Merit>proposals[weakest].Merit)proposals[weakest]=candidate;
    }
}
