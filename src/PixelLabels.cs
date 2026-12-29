using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LocalLens;

// Last resort for stationary frames with no accepted labels. Pixel fonts
// typically have a few flat colours, short stems and a 1px drop shadow.
// Segment by *ink colour*, not brightness: saturated ink can have the same
// luminance as its panel. Never upscale the full scene or OCR each crop.
internal static class PixelLabels
{
    internal readonly record struct Strip(Rectangle Ink,int Colour,int Score,bool Shadow);
    readonly record struct Slot(int Index,Rectangle Bounds);
    const int SeedWidth=22, MaxHeight=16, MaxWidth=320, MaxSeeds=1100, MaxStrips=30;

    static bool Stop(Func<bool> cancel)
    {
        try{return cancel();}catch{return true;}
    }

    // Sample two adjacent rows. Rendered scenery quickly overflows the small
    // palette and is rejected before doing any connected-strip work.
    static int Seed(Frame f,int x,int y,Span<int> colours,Span<int> strokes)
    {
        int n=0;
        strokes.Clear();
        for(int v=0;v<2;v++)
        {
            int offset=(y+v)*f.W+x, last=-1;
            for(int u=0;u<SeedWidth;u++)
            {
                int colour=f.Pixels[offset+u]&0xffffff;
                if(colour==last)continue;
                int k=0;
                while(k<n && colours[k]!=colour)k++;
                if(k==n)
                {
                    if(n==colours.Length)return 0;
                    colours[n++]=colour;
                }
                strokes[k]++;
                last=colour;
            }
        }
        return n;
    }

    static Strip? Grow(Frame f,int x,int y,int colour)
    {
        int left=x+SeedWidth,right=x-1;
        for(int i=x;i<x+SeedWidth;i++)
        {
            if(f.At(i,y)!=colour && f.At(i,y+1)!=colour)continue;
            left=Math.Min(left,i);right=i;
        }
        if(right-left<6)return null;
        bool OnRow(int v)
        {
            int count=0;
            for(int i=left;i<=right;i++)if(f.At(i,v)==colour)count++;
            return count>0 && count*10<=(right-left+1)*9;
        }
        int top=y,bottom=y+1;
        if(!OnRow(top))top++;
        if(!OnRow(bottom))bottom--;
        if(top>bottom)return null;
        while(top>0&&bottom-top+1<=MaxHeight&&OnRow(top-1))top--;
        while(bottom+1<f.H&&bottom-top+1<=MaxHeight&&OnRow(bottom+1))bottom++;
        if(bottom-top+1 is <4 or >MaxHeight)return null;
        bool OnColumn(int u)
        {
            for(int j=top;j<=bottom;j++)if(f.At(u,j)==colour)return true;
            return false;
        }
        int gap=Math.Clamp(bottom-top+1,6,10);
        for(int u=left-1;u>=0&&left-u<=gap&&right-left<MaxWidth;u--)
            if(OnColumn(u))left=u;
        for(int u=right+1;u<f.W&&u-right<=gap&&right-left<MaxWidth;u++)
            if(OnColumn(u))right=u;
        if(right-left+1 is <13 or >MaxWidth)return null;
        // The seed often falls entirely on lowercase letters. Recover any
        // ascenders/descenders belonging to the rest of the same line.
        while(top>0&&bottom-top+1<=MaxHeight&&OnRow(top-1))top--;
        while(bottom+1<f.H&&bottom-top+1<=MaxHeight&&OnRow(bottom+1))bottom++;
        var b=Rectangle.FromLTRB(left,top,right+1,bottom+1);
        if(b.Height is <5 or >MaxHeight || b.Width*10<b.Height*18)return null;
        return Inspect(f,b,colour);
    }

    static Strip? Inspect(Frame f,Rectangle b,int colour)
    {
        Span<int> palette=stackalloc int[5];
        Span<int> counts=stackalloc int[5];
        counts.Clear();
        int n=0,ink=0,activeRows=0,runs=0,separators=0;
        for(int y=b.Top;y<b.Bottom;y++)
        {
            int strokes=0,run=0;
            for(int x=b.Left;x<b.Right;x++)
            {
                int c=f.At(x,y);
                if(c==colour)
                {
                    ink++;
                    if(run++==0)strokes++;
                    if(run>Math.Max(b.Height,9))return null;
                    continue;
                }
                run=0;
                int k=0;
                while(k<n&&palette[k]!=c)k++;
                if(k==n)
                {
                    if(n==palette.Length)return null;
                    palette[n++]=c;
                }
                counts[k]++;
            }
            if(strokes>=3)activeRows++;
            runs+=strokes;
        }
        int area=b.Width*b.Height;
        if(n==0||activeRows<3||ink*100<area*12||ink*100>area*66||runs*7<b.Width*2)return null;
        int primary=0;
        for(int k=1;k<n;k++)if(counts[k]>counts[primary])primary=k;
        int bg=palette[primary];
        if(Frame.Diff(bg,colour)<64 || counts[primary]*100<area*18)return null;
        bool blank=false;
        for(int x=b.Left;x<b.Right;x++)
        {
            bool any=false;
            for(int y=b.Top;y<b.Bottom&&!any;y++)any=f.At(x,y)==colour;
            if(!any&&!blank)separators++;
            blank=!any;
        }
        if(separators<2||separators*14<b.Width)return null;

        // A drop shadow consists mostly of the 1px displaced *exposed* edges
        // of the foreground, but is a poor OCR input on its own.
        int ahead=0,behind=0,exposed=0;
        for(int y=b.Top;y<b.Bottom;y++)
        for(int x=b.Left;x<b.Right;x++)
        {
            if(f.At(x,y)!=colour)continue;
            if(x+1<f.W&&y+1<f.H)
            {
                int c=f.At(x+1,y+1);
                if(c!=colour)
                {
                    exposed++;
                    if(c!=bg&&Frame.Diff(c,bg)>=32)ahead++;
                }
            }
            if(x>0&&y>0)
            {
                int c=f.At(x-1,y-1);
                if(c!=colour&&c!=bg&&Frame.Diff(c,bg)>=32)behind++;
            }
        }
        if(behind>ahead*2+3&&behind>ink/3)return null;
        bool shadow=ahead>=6 && ahead*2>exposed && ahead>behind+ink/10;
        int score=(shadow?70:0)+Math.Min(45,b.Width/2)+Math.Min(20,b.Height*2)
            +Math.Min(20,Frame.Diff(colour,bg)/10)-3*(n-1);
        return new Strip(b,colour,score,shadow);
    }

    static bool SameLine(Rectangle a,Rectangle b)
    {
        var i=Rectangle.Intersect(a,b);
        return i.Height*2>=Math.Min(a.Height,b.Height) && i.Width*2>=Math.Min(a.Width,b.Width);
    }

    internal static List<Strip> Find(Frame f,Func<bool> cancel)
    {
        var strips=new List<Strip>();
        if(f.W<SeedWidth || f.H<7 || (long)f.W*f.H>4_200_000 || Stop(cancel))return strips;
        Span<int> colours=stackalloc int[4],strokes=stackalloc int[4];
        int seeds=0;
        for(int y=0;y+1<f.H && seeds<MaxSeeds;y+=3)
        {
            if((y%12)==0&&Stop(cancel))return new();
            for(int x=0;x+SeedWidth<=f.W&&seeds<MaxSeeds;x+=11)
            {
                int n=Seed(f,x,y,colours,strokes);
                if(n<2)continue;
                int jump=x;
                for(int k=0;k<n;k++)
                {
                    if(strokes[k]<5)continue;
                    bool duplicate=false;
                    foreach(var seen in strips)
                        if(seen.Colour==colours[k]&&seen.Ink.Contains(x+SeedWidth/2,y))
                        {duplicate=true;jump=Math.Max(jump,seen.Ink.Right-SeedWidth/2);break;}
                    if(duplicate)continue;
                    seeds++;
                    if(Grow(f,x,y,colours[k]) is not Strip candidate)continue;
                    int match=-1,weakest=0;
                    for(int i=0;i<strips.Count;i++)
                    {
                        if(SameLine(candidate.Ink,strips[i].Ink)){match=i;break;}
                        if(strips[i].Score<strips[weakest].Score)weakest=i;
                    }
                    if(match<0 && strips.Count>=MaxStrips)match=weakest;
                    if(match<0)strips.Add(candidate);
                    else if(candidate.Score>strips[match].Score)strips[match]=candidate;
                    jump=Math.Max(jump,candidate.Ink.Right-SeedWidth/2);
                }
                x=jump;
            }
        }
        strips.Sort((a,b)=>b.Score.CompareTo(a.Score));
        return strips;
    }

    // Keep wide margins so WinRT does not merge separate labels. A second
    // style gives the recognizer thinner stems, with a different scale and
    // horizontal advance. Both variants travel in the same OCR request.
    static List<Slot> Slots(List<Strip> strips,out int width,out int height)
    {
        var slots=new List<Slot>();
        width=height=0;
        for(int variant=0;variant<2;variant++)
        for(int i=0;i<strips.Count;i++)
        {
            var b=strips[i].Ink;
            int sy=Math.Clamp((variant==0?34:27)/b.Height,2,6);
            int sx=Math.Min(sy+(variant==1?1:0),1280/b.Width);
            if(sx<2)continue;
            var bounds=new Rectangle(20,height+13,b.Width*sx,b.Height*sy);
            int w=Math.Max(width,bounds.Right+20),h=bounds.Bottom+13;
            if(h>1740||w*h>1_450_000)continue;
            slots.Add(new(i,bounds));
            width=w;height=h;
        }
        return slots;
    }

    // Rasterize the discrete ink mask, with gently rounded subpixel edges.
    // Avoid blending the plate colour, the shadow or other glyphs into it.
    static unsafe bool Fill(Bitmap bitmap,List<Slot> slots,List<Strip> strips,Frame f,Func<bool> cancel)
    {
        var bits=bitmap.LockBits(new Rectangle(0,0,bitmap.Width,bitmap.Height),ImageLockMode.WriteOnly,bitmap.PixelFormat);
        try
        {
            for(int y=0;y<bitmap.Height;y++)
                new Span<int>((byte*)bits.Scan0+(long)y*bits.Stride,bitmap.Width).Fill(-1);
            foreach(var slot in slots)
            {
                if(Stop(cancel))return false;
                var strip=strips[slot.Index];
                var b=strip.Ink;var r=slot.Bounds;
                int sx=r.Width/b.Width,sy=r.Height/b.Height;
                bool thin=sx>sy;
                for(int j=0;j<b.Height;j++)
                for(int i=0;i<b.Width;i++)
                {
                    int x=b.Left+i,y=b.Top+j;
                    if(f.At(x,y)!=strip.Colour)continue;
                    bool l=i==0||f.At(x-1,y)!=strip.Colour;
                    bool t=j==0||f.At(x,y-1)!=strip.Colour;
                    bool right=i+1==b.Width||f.At(x+1,y)!=strip.Colour;
                    bool bottom=j+1==b.Height||f.At(x,y+1)!=strip.Colour;
                    for(int yy=0;yy<sy;yy++)
                    {
                        int* row=(int*)((byte*)bits.Scan0+(long)(r.Top+j*sy+yy)*bits.Stride)+r.Left+i*sx;
                        int dy=(yy==0&&t || yy==sy-1&&bottom)?1:0;
                        for(int xx=0;xx<sx;xx++)
                        {
                            int dx=(xx==0&&l || xx==sx-1&&right)?1:0;
                            int v=dx+dy==2?112:(dx+dy)*(thin?65:24);
                            if(thin&&xx==sx-1&&right)v=160;
                            row[xx]=unchecked((int)0xff000000)|(v*65793);
                        }
                    }
                }
            }
            return true;
        }
        finally{bitmap.UnlockBits(bits);}
    }

    internal static string? Candidate(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw) || raw.Length is <3 or >72)return null;
        string s=WindowsText.RepairStems(raw.Trim());
        if(s.Any(c=>!char.IsAsciiLetterOrDigit(c)&&!" -/,:.()+%".Contains(c)) ||
            s.Contains("//")||s.Contains("..") || s.Count(char.IsAsciiLetter)<3 ||
            SourceLanguage.LooksGarbled(s))return null;
        int known=0,words=0;
        foreach(var word in s.Split([' ','-',',','/',':','(',')','.'],StringSplitOptions.RemoveEmptyEntries))
        {
            if(!word.Any(char.IsAsciiLetter))continue;
            if(word.Any(char.IsDigit))return null;
            if(word.Length<3)continue;
            words++;
            if(WindowsText.KnownUiWord(word))known++;
        }
        // A map full of arbitrary names is not a set of commands. No spelling
        // substitutions or expansion of clipped words on this recovery path.
        return known>=1 && known*2>=words?s:null;
    }

    static void Gather(List<(string Text,Rectangle Box)> words,List<Slot> slots,
        string?[] guesses,bool[] rejected,bool protect)
    {
        foreach(var (text,box) in words)
        {
            if(string.IsNullOrWhiteSpace(text))continue;
            for(int i=0;i<slots.Count;i++)
            {
                var slot=slots[i];
                var b=slot.Bounds;
                if(b.Top>=box.Bottom)break;
                if(b.Bottom<=box.Top||b.Left>=box.Right||box.Left>=b.Right)continue;
                if(protect && SourceLanguage.CountCyrillic(text)!=0)
                {
                    rejected[slot.Index]=true;
                    continue;
                }
                // Do not cover the whole caption if OCR has seen only part
                // of it. In particular, keep the trailing count or price.
                if(Math.Abs(b.Left-box.Left)>b.Height/3 || Math.Abs(b.Right-box.Right)>b.Height/3 ||
                    Math.Abs(b.Top-box.Top)>b.Height/2 || Math.Abs(b.Bottom-box.Bottom)>b.Height/2 ||
                    box.Height*2<b.Height)continue;
                guesses[i]=Candidate(text);
            }
        }
    }

    internal static string? Agree(string? a,string? b,string? c,string? d,bool rejected)
    {
        if(rejected)return null;
        static bool Equal(string s,string? other)=>other!=null &&
            s.Equals(other,StringComparison.OrdinalIgnoreCase);
        // Prefer agreement between the independent language packs. Two
        // consistent bilingual readings are sufficient on their own.
        if(a!=null&&(Equal(a,b)||Equal(a,c)||Equal(a,d)))return a;
        if(b!=null&&(Equal(b,c)||Equal(b,d)))return b;
        return null;
    }

    internal static List<(string Text,Rectangle Box)> Read(Frame f,WindowsText reader,Func<bool> cancel)
    {
        var empty=new List<(string Text,Rectangle Box)>();
        if(f==null||reader==null||Stop(cancel))return empty;
        try
        {
            var strips=Find(f,cancel);
            if(strips.Count==0||Stop(cancel))return empty;
            var slots=Slots(strips,out int width,out int height);
            if(slots.Count==0)return empty;
            using var sheet=new Bitmap(width,height,PixelFormat.Format32bppRgb);
            if(!Fill(sheet,slots,strips,f,cancel)||Stop(cancel))return empty;
            var first=reader.ReadBilingual(sheet);
            if(first==null||first.Count==0||Stop(cancel))return empty;
            var rejected=new bool[strips.Count];
            var bi=new string?[slots.Count];
            var en=new string?[slots.Count];
            Gather(first,slots,bi,rejected,true);
            if(Stop(cancel))return empty;
            bool needEnglish=false,any=false;
            for(int i=0;i<slots.Count;i++)
            {
                if(rejected[slots[i].Index]||bi[i]==null)continue;
                any=true;
                bool repeated=false;
                for(int j=0;j<slots.Count;j++)
                    if(i!=j && slots[i].Index==slots[j].Index &&
                       string.Equals(bi[i],bi[j],StringComparison.OrdinalIgnoreCase)){repeated=true;break;}
                if(!repeated)needEnglish=true;
            }
            if(!any)return empty;
            if(needEnglish&&!Stop(cancel))
            {
                var other=reader.Read(sheet);
                if(other!=null)Gather(other,slots,en,rejected,false);
            }
            if(Stop(cancel))return empty;
            var output=new List<(string Text,Rectangle Box)>();
            for(int k=0;k<strips.Count;k++)
            {
                int i=slots.FindIndex(s=>s.Index==k);
                if(i<0||rejected[k])continue;
                int j=slots.FindLastIndex(s=>s.Index==k);
                string? s=Agree(bi[i],i!=j?bi[j]:null,en[i],i!=j?en[j]:null,rejected[k]);
                if(s==null)continue;
                var strip=strips[k];
                var b=strip.Ink;
                if(strip.Shadow)
                {
                    if(b.Right<f.W)b.Width++;
                    if(b.Bottom<f.H)b.Height++;
                }
                if(b.Height==5&&b.Top>0){b.Y--;b.Height++;}
                if(b.Height<6||output.Exists(item=>item.Item2.IntersectsWith(b)))continue;
                output.Add((s,b));
            }
            output.Sort((a,b)=>a.Box.Top!=b.Box.Top?a.Box.Top.CompareTo(b.Box.Top):a.Box.Left.CompareTo(b.Box.Left));
            return output;
        }
        catch(Exception ex) when(ex is ArgumentException or ExternalException or InvalidOperationException)
        {return empty;}
    }
}
