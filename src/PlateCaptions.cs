using System.Drawing;

namespace LocalLens;

// Small, opaque map captions. Probe only flat horizontal runs, then insist on
// closed, straight sides, clear margins and a single row of glyph strokes.
internal static class PlateCaptions
{
    const int MaxWidth=254, MaxHeight=26;

    internal static List<Rectangle> Find(Frame f)
    {
        var result=new List<Rectangle>(4);
        if(f==null||f.W<36||f.H<14||(long)f.W*f.H>8_500_000)return result;
        int budget=512;
        for(int y=1;y<f.H-10 && budget>0;y+=2)
        {
            for(int x=1;x+15<f.W-1 && budget>0;x+=16)
            {
                int bg=f.At(x,y);
                if(f.At(x+15,y)!=bg||f.At(x+8,y)!=bg)continue;
                int left=x,right=x+1;
                while(left>0 && x-left<=MaxWidth && f.At(left-1,y)==bg)left--;
                while(right<f.W && f.At(right,y)==bg)right++;
                if(right<=x+15)continue;
                x=right-16;
                if(left==0||right==f.W||right-left is <32 or >MaxWidth)continue;
                if(y>1 && Sides(f,left,right,y-2,bg))continue;
                budget--;
                var ink=Inspect(f,left,right,y,bg);
                if(ink.IsEmpty)continue;
                int k=0;
                while(k<result.Count && result[k].Width>=ink.Width)k++;
                if(k>=4)continue;
                if(result.Count==4)result.RemoveAt(3);
                result.Insert(k,ink);
            }
        }
        return result;
    }

    // Right edge is exclusive. A clipped plate could lose the start of the
    // place name, so neither of its sides may be the edge of the frame.
    static bool Sides(Frame f,int l,int r,int y,int c) =>
        f.At(l,y)==c && f.At(r-1,y)==c && f.At(l-1,y)!=c && f.At(r,y)!=c;

    static Rectangle Inspect(Frame f,int l,int r,int y,int bg)
    {
        int top=y,bottom=y+1;
        if(Sides(f,l,r,y-1,bg))top--;
        while(bottom<f.H && bottom-top<=MaxHeight && Sides(f,l,r,bottom,bg))bottom++;
        if(top==0 || bottom==f.H || bottom-top is <11 or >MaxHeight)return default;
        for(int x=l;x<r;x++)
            if(f.At(x,top)!=bg || f.At(x,top+1)!=bg || f.At(x,bottom-1)!=bg || f.At(x,bottom-2)!=bg)
                return default;

        int left=r,right=l,first=bottom,last=top,strong=0,light=0,dark=0,rows=0,edges=0;
        int baseY=Luma(bg),peak=0;
        for(int j=top+2;j<bottom-2;j++)
        {
            int flips=0,filled=0;
            bool prior=false;
            for(int x=l;x<r;x++)
            {
                int c=f.At(x,j),v=c==bg?0:Luma(c)-baseY;
                bool on=Math.Abs(v)>=32;
                if(on!=prior){flips++;prior=on;}
                if(!on)continue;
                if(v>0)light++;else dark++;
                peak=Math.Max(peak,Math.Abs(v));
                left=Math.Min(left,x);right=Math.Max(right,x);
                first=Math.Min(first,j);last=j;
                filled++;
            }
            if(filled==0)continue;
            if(filled*4>(r-l)*3)return default;
            rows++;
            if(flips>=Math.Max(6,(r-l)/6))strong++;
            edges+=flips;
        }
        int width=right-left+1,height=last-first+1;
        if(height is <7 or >13 || width<height*3 || rows<height-1 || strong<4 ||
           edges<width || peak<66 || Math.Min(light,dark)*15>light+dark ||
           (light+dark)*12<width*height || (light+dark)*10>width*height*6)return default;
        if(left-l>height || r-right-1>height || first-top>8 || bottom-last-1>8)return default;

        // Reject fences, stripe fills and regular checkerboard textures.
        int blank=0,spaces=0,partial=0;
        for(int x=left;x<=right;x++)
        {
            int count=0;
            for(int j=first;j<=last;j++)
                if(Math.Abs(Luma(f.At(x,j))-baseY)>=32)count++;
            if(count==0){spaces++;if(++blank>height)return default;}
            else{blank=0;if(count<height)partial++;}
        }
        if(partial*3<width || spaces==0)return default;
        return Rectangle.FromLTRB(left,first,right+1,last+1);
    }

    static int Luma(int c)=>((c>>16)*77+((c>>8)&255)*150+(c&255)*29)>>8;

    internal static string? Translate(string s)
    {
        if(string.IsNullOrWhiteSpace(s)||s.Length>58)return null;
        s=s.Trim(' ');
        if(s.Length<4 || s.Contains("  ",StringComparison.Ordinal))return null;
        var common=s.ToLowerInvariant() switch
        {
            "bus stop"=>"Автобусная остановка", "tram stop"=>"Трамвайная остановка",
            "bus station"=>"Автовокзал", "train station" or "railway station"=>"Ж/д станция",
            "metro station" or "subway station"=>"Станция метро",
            "freight station"=>"Грузовая станция", "passenger station"=>"Пассажирская станция",
            "power station"=>"Электростанция", "post office"=>"Почта",
            "town hall"=>"Ратуша", "city hall"=>"Мэрия",
            "bus depot"=>"Автобусный парк", "train depot" or "rail depot"=>"Ж/д депо",
            "tram depot"=>"Трамвайное депо", "airport"=>"Аэропорт", "harbour" or "harbor"=>"Порт",
            _=>null
        };
        if(common!=null)return common;
        var parts=s.Split(' ');
        if(parts.Length is <2 or >5)return null;
        string? kind=parts[^1].ToLowerInvariant() switch
        {
            "stop"=>"остановка", "station"=>"станция", _=>null
        };
        if(kind==null)return null;
        int n=parts.Length-1;
        string? modifier=parts[n-1].ToLowerInvariant() switch
        {
            "north"=>"Северная", "south"=>"Южная", "east"=>"Восточная", "west"=>"Западная",
            "northeast" or "north-east"=>"Северо-восточная",
            "northwest" or "north-west"=>"Северо-западная",
            "southeast" or "south-east"=>"Юго-восточная",
            "southwest" or "south-west"=>"Юго-западная",
            "central"=>"Центральная", "main"=>"Главная",
            "upper"=>"Верхняя", "lower"=>"Нижняя", _=>null
        };
        if(modifier!=null)n--;
        if(n==0||n>3)return null;
        for(int i=0;i<n;i++)
        {
            var word=parts[i];
            if(word.Length is <2 or >25 || !char.IsAsciiLetterUpper(word[0]))return null;
            if(word.ToLowerInvariant() is "next" or "last" or "please" or "non" or "do" or "no" or
                "start" or "don't" or "press" or "click" or "to" or "the" or "stop" or "station" or
                "can" or "cannot" or "must" or "add" or "remove" or "select" or "loading" or "open" or "close")
                return null;
            for(int j=1;j<word.Length;j++)
            {
                if(char.IsAsciiLetterLower(word[j]))continue;
                if((word[j]=='-'||word[j]=='\'')&&j+2<word.Length&&char.IsAsciiLetterUpper(word[j+1]))
                {j++;continue;}
                return null;
            }
        }
        // Never reconstruct a clipped name or transliterate an OCR guess.
        string name=string.Join(" ",parts,0,n);
        if(name.Length<3)return null;
        return (modifier!=null?modifier+" "+kind:kind=="станция"?"Станция":"Остановка")+" "+name;
    }

    internal static void Tests(Action<bool,string> require)
    {
        MapPlateRead.VerifyColumns(require);
        require(Translate("Greenford North stop")=="Северная остановка Greenford","plate north");
        require(Translate("New Park central station")=="Центральная станция New Park","plate central");
        require(Translate("Bridgefield station")=="Станция Bridgefield","plate station");
        require(Translate("Bus stop")=="Автобусная остановка","plate generic");
        foreach(var s in new[]{"Hillgate","ington station","Stop","Please stop","Depot_01 station",
            "Camden 10 stop","Press to stop","Город station","JOIN station","Open Station"})
            require(Translate(s)==null,"plate reject "+s);
    }
}
