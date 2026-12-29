using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LocalLens;

internal static class Typography
{
    // These are display variants of specific built-in answers, never a free
    // rewrite of a model result, custom wording, number, or keyboard shortcut.
    static string? Shorter(string source, string answer) => (source, answer) switch
    {
        ("about", "о программе") => "Сведения",
        ("about", "сведения") => "Инфо",
        ("options", "параметры") => "Опции",
        ("options", "настройки") => "Опции",
        ("preferences", "параметры") => "Опции",
        ("preferences", "настройки") => "Опции",
        ("multiplayer", "многопользовательский режим") => "Сетевая игра",
        ("next", "следующий") => "Далее",
        ("previous", "предыдущий") => "Назад",
        ("back", "вернуться") => "Назад",
        ("exit", "выйти из игры") => "Выйти",
        ("quit", "выйти из игры") => "Выйти",
        ("play", "начать игру") => "Играть",
        ("close", "закрыть окно") => "Закрыть",
        ("image resizer", "изменение размера") => "Размер фото",
        ("resize", "изм. размер") => "Размер",
        ("display and hide the desktop", "показать или скрыть рабочий стол") => "Показать/скрыть рабочий стол",
        ("mixed reality", "смешанная реальность") => "Смеш. реальность",
        _ => null
    };

    static RectangleF Bounds(string s, FontFamily face, FontStyle style)
    {
        using var path = new GraphicsPath();
        using var format = StringFormat.GenericTypographic;
        path.AddString(s, face, (int)style, 100, PointF.Empty, format);
        return path.GetBounds();
    }

    internal static string DisplayText(LabelPatch p, Rectangle room, FontFamily fallback)
    {
        string text = p.Text, source = p.SourceGlyphs;
        if (p.Plane != null || source.Length<2 || source.Length>(p.Micro?42:15) || text.Length is <4 or >36 ||
            p.Box.Height<(p.Micro?4:7) || p.Box.Height>64 || text == source || !char.IsAsciiLetter(source[0]) ||
            text[0] is <'А' or >'я') return text;
        string key = source.ToLowerInvariant();
        string? alternate = Shorter(key,text.ToLowerInvariant());
        if (alternate == null) return text;
        var face = FontHints.Resolve(p.FontHint, fallback);
        var style = p.Bold ? FontStyle.Bold : FontStyle.Regular;
        try
        {
            var src = Bounds(source,face,style);
            if (src.Width < 1 || src.Height < 1) return text;
            float em = p.MenuEm > 0 ? p.MenuEm :
                Math.Min(p.Box.Height / src.Height, p.Box.Width / src.Width * 1.12f) * 100;
            var full = Bounds(text,face,style);
            if (em < (p.Micro?3:8) || full.Width < 1 || full.Height < 1) return text;
            float Fit(RectangleF r) => Math.Min((room.Width-.5f)*100/r.Width, (room.Height-.5f)*100/r.Height);
            float best = Fit(full);
            // Keep the full form whenever modest tracking or condensation is sufficient.
            if (best >= em*.78f) return text;
            string result = text;
            for (int i=0; i<2 && alternate != null; i++)
            {
                string form = text.Any(char.IsLower) ? alternate : alternate.ToUpperInvariant();
                var ink = Bounds(form,face,style);
                if (ink.Width > 0 && ink.Height > 0 && Fit(ink) > best*1.08f)
                {
                    best = Fit(ink);
                    result = form;
                    if (best >= em*.79f) break;
                }
                alternate = Shorter(key,alternate.ToLowerInvariant());
            }
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException) { return text; }
    }

    // Some games use a vertical gradient and place a small icon to the left
    // of the caption. Survey both margins against a PER-ROW background sample.
    // The first occupied column, including an icon fringe, ends the usable area.
    internal static LabelPatch SurveyButton(Frame frame, LabelPatch p)
    {
        var b = p.Box;
        if (p.Layout != default || p.Plane != null || p.Mask.Length == 0 ||
            b.Height is <9 or >36 || b.Width < 10 || b.Width > b.Height*9 ||
            b.X < 7 || b.Right+7 >= frame.W || b.Y < 5 || b.Bottom+5 >= frame.H ||
            p.SourceGlyphs.Length is <2 or >16 || !p.SourceGlyphs.All(c=>char.IsAsciiLetter(c)||c==' '||c=='-'))
            return p;
        int top = b.Top-2, bottom = b.Bottom+2;
        Span<int> rows = stackalloc int[40];
        int fg = p.Foreground.ToArgb() & 0xffffff;
        for (int y=top; y<bottom; y++)
        {
            int left = frame.At(b.Left-3,y), right = frame.At(b.Right+2,y);
            if (Frame.Diff(left,right)>6 || Frame.Diff(left,fg)<48 ||
                (y>top && Frame.Diff(left,rows[y-1-top])>12)) return p;
            rows[y-top] = left;
            if (y>=b.Top && y<b.Bottom) continue;
            for (int x=b.Left-2;x<b.Right+2;x++)
                if (Frame.Diff(frame.At(x,y),left)>8) return p;
        }
        int Space(int origin, int direction, ReadOnlySpan<int> colors)
        {
            int limit = Math.Min(112,b.Height*5);
            for (int dx=0;dx<limit;dx++)
            {
                int x = origin + dx*direction;
                if ((uint)x >= frame.W) return -1;
                for (int y=top;y<bottom;y++)
                    if (Frame.Diff(frame.At(x,y),colors[y-top])>7)
                        return dx;
            }
            return -1; // unbounded space is not evidence of a control
        }
        int before = Space(b.Left-1,-1,rows), after = Space(b.Right,1,rows);
        int guard = Math.Max(3,b.Height/4);
        int pad = Math.Min(before,after)-guard;
        if (pad < 5 || Math.Max(before,after)>Math.Min(before,after)*3) return p;
        // A button has a visible top and bottom edge spanning its label.
        bool Edge(int start, int direction)
        {
            int limit=Math.Min(b.Height*2,40);
            for (int i=1;i<=limit;i++)
            {
                int y=start+direction*i;
                if ((uint)y>=frame.H) return false;
                int votes=0;
                for(int k=0;k<5;k++)
                {
                    int x=b.Left-2+(b.Width+3)*k/4;
                    if(Frame.Diff(frame.At(x,y),frame.At(x,y-direction))>12) votes++;
                }
                if(votes==5)return true;
                if(votes!=0)return false;
            }
            return false;
        }
        if (!Edge(top,-1) || !Edge(bottom-1,1)) return p;
        return p with { Layout = new LabelLayout(pad,pad,0){ Above=2, Below=2 } };
    }

    // Restrict expensive raster comparisons to a few representative labels
    // per background OCR pass. The weak key retains no screenshots or strings.
    sealed class Budget { internal int Left=5; }
    static readonly ConditionalWeakTable<List<LabelPatch>,Budget> Budgets = new();
    static readonly Lazy<FontFamily> Fallback=new(()=>new FontFamily("Segoe UI"));

    // Never paint a small caption across a separator or over a shortcut.
    internal static LabelLayout SmallCaption(Frame f,LabelPatch p){
        var b=p.Box;
        if(p.Mask.Length==0||b.Width<12||b.Left<3||b.Top<3||b.Right+3>=f.W||b.Bottom+3>=f.H)return default;
        int bg=p.Mask[p.Mask.Length/2].Background;
        bool Empty(int x,int y)=>Frame.Diff(f.At(x,y),bg)<=12;
        for(int x=b.Left;x<b.Right;x++)
            if(!Empty(x,b.Top-1)||!Empty(x,b.Bottom)||!Empty(x,b.Top-2)||!Empty(x,b.Bottom+1))return default;
        int end=b.Right,limit=Math.Min(f.W-1,b.Right+Math.Min(60,b.Width));
        for(;end<limit;end++){
            int y=b.Top-2;
            for(;y<b.Bottom+2;y++)if(!Empty(end,y))break;
            if(y<b.Bottom+2)break;
        }
        return new LabelLayout(0,Math.Max(0,end-b.Right-5),-1){Above=2,Below=2};
    }

    static float CapHeight(LabelPatch p) =>
        p.Box.Height / (p.SourceGlyphs.Any(c=>c is 'p' or 'q' or 'g' or 'j' or 'y') ? 1.22f : 1f);

    internal static LabelPatch MenuStyle(Frame frame, LabelPatch p, List<LabelPatch> labels)
    {
        int center=p.Box.Left+p.Box.Width/2;
        float cap=CapHeight(p);
        var peers=new List<LabelPatch>();
        foreach(var t in labels)
        {
            if(t==null || t.Plane!=null || t.Mask.Length==0 || t.Box.Height is <10 or >50 ||
               t.Box.Width>t.Box.Height*12 || t.SourceGlyphs.Length is <2 or >32 ||
               Math.Abs(t.Box.Left+t.Box.Width/2-center)>Math.Max(4,p.Box.Height/3) ||
               Math.Abs(p.Box.Top-t.Box.Top)>p.Box.Height*15 ||
               Math.Abs(CapHeight(t)-cap)>cap*.15f) continue;
            if(Frame.Diff(t.Foreground.ToArgb()&0xffffff,p.Foreground.ToArgb()&0xffffff)>52)continue;
            peers.Add(t);
        }
        if(peers.Count<3)return p;
        var samples=peers.OrderByDescending(t=>t.FontHint!=null)
            .ThenByDescending(t=>Math.Min(13,t.SourceGlyphs.Length)).ThenBy(t=>t.Box.Top).Take(3).ToArray();
        var budget=Budgets.GetValue(labels, _=>new Budget());
        var matches=new List<(string Name,bool Bold)>();
        foreach(var t in samples)
        {
            if(t.FontHint!=null){matches.Add((t.FontHint,t.Bold));continue;}
            if(t.SourceGlyphs.Length<5)continue;
            var pick=FaceMatcher.MenuMatch(t,ref budget.Left);
            if(pick.Name!=null)matches.Add((pick.Name,pick.Bold));
        }
        var votes=matches.GroupBy(x=>x.Name).OrderByDescending(g=>g.Count()).ToArray();
        var consensus=votes.Length>0&&(votes.Length==1||votes[0].Count()>votes[1].Count()) ? votes[0] : null;
        string? name=p.FontHint??consensus?.Key;
        bool weight=p.Bold;
        if(p.FontHint==null)
        {
            int n=consensus?.Count()??peers.Count;
            int bold=consensus?.Count(x=>x.Bold)??peers.Count(x=>x.Bold);
            if(2*bold!=n)weight=2*bold>n;
        }
        float em=0;
        try
        {
            var face=FontHints.Resolve(name,Fallback.Value);
            var sizes=new List<float>(3);
            foreach(var t in samples)
            {
                var outline=Bounds(t.SourceGlyphs,face,weight?FontStyle.Bold:FontStyle.Regular);
                if(outline.Width<=1||outline.Height<=1)continue;
                float w=t.Box.Width*100f/outline.Width,h=t.Box.Height*100f/outline.Height;
                if(w<h*.74f||w>h*1.25f)continue;
                sizes.Add(Math.Clamp(w,h*.90f,h*1.05f));
            }
            if(sizes.Count>=2)
            {
                sizes.Sort();
                em=(sizes[(sizes.Count-1)/2]+sizes[sizes.Count/2])*.5f;
            }
        }
        catch(Exception ex) when(ex is ArgumentException or ExternalException) { }
        return p with{FontHint=name,Bold=weight,MenuEm=em,ShadowAlpha=Shadow(frame,p)};
    }

    static int Shadow(Frame f,LabelPatch p)
    {
        // Only a consistently darker lower-right edge of bright glyphs
        // justifies a shadow. Never infer effects from the theme alone.
        if(p.Foreground.GetBrightness()<.62f||p.Mask.Length<24)return 0;
        int compared=0, dark=0;
        int fg=p.Foreground.ToArgb()&0xffffff;
        for(int i=0;i<p.Mask.Length;i+=Math.Max(1,p.Mask.Length/180))
        {
            var m=p.Mask[i];
            if(m.X<2||m.Y<2||m.X+2>=f.W||m.Y+2>=f.H||Frame.Diff(f.At(m.X,m.Y),fg)>65)continue;
            int bg=m.Background&0xffffff, near=f.At(m.X+1,m.Y+1);
            if(Frame.Diff(near,fg)<60)continue;
            compared++;
            static int Luma(int c)=>((c>>16)+2*((c>>8)&255)+(c&255))>>2;
            if(Luma(bg)-Luma(near)>9 && Luma(f.At(m.X-1,m.Y-1))-Luma(near)>9)dark++;
        }
        return compared>=10 && dark*100>=compared*38 ? 70 : 0;
    }
}
