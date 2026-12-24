using System.Drawing.Drawing2D;
namespace LocalLens;
internal static class Effects
{
    internal static readonly Color VeilColor=Color.FromArgb(26,70,118,205);
    internal static void Veil(Graphics g,Size s){
        using var tint=new SolidBrush(VeilColor);
        g.FillRectangle(tint,0,0,s.Width,s.Height);
    }
    internal static void Blink(Graphics g,Size s,double progress){
        if(progress>=1)return;
        float t=(float)Math.Sin(Math.PI*Math.Clamp(progress,0,1));
        float w=s.Width,h=s.Height;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using var edge=new Pen(Color.FromArgb(115,152,229),2);
        for(int i=0;i<2;i++){
            if(i==1){g.TranslateTransform(0,h);g.ScaleTransform(1,-1);}
            using var lid=new GraphicsPath();
            float y=t*h*.53f;
            lid.AddLine(0,0,0,y);
            lid.AddBezier(0,y,w*.24f,y+h*.06f*t,w*.76f,y+h*.06f*t,w,y);
            lid.AddLine(w,y,w,0);
            lid.CloseFigure();
            using var shade=new LinearGradientBrush(new PointF(0,0),new PointF(0,h*.65f),Color.FromArgb(5,7,10),Color.FromArgb(16,25,42));
            g.FillPath(shade,lid);g.DrawPath(edge,lid);
        }
        g.ResetTransform();
    }
    // Detection state: only a thin translucent underline at the text baseline.
    // The original label stays readable and no plate is painted over it. While
    // the translation is queued or in flight a soft glint travels along the line.
    internal static readonly Color PendingColor=Color.FromArgb(105,96,170,255);
    internal static readonly Color GlintColor=Color.FromArgb(215,126,207,255);
    internal static (Rectangle Line,Rectangle Glint) PendingGeometry(Rectangle box,long now,bool translating){
        if(box.Width<2||box.Height<2)return default;
        var line=new Rectangle(box.Left,box.Bottom-1,box.Width,1);
        if(!translating)return (line,default);
        // A fixed width lets DirectComposition retain both strips. Only the
        // offset of the brighter one changes, even when it turns around.
        int len=Math.Min(box.Width,Math.Max(2,box.Width/4+2));
        double phase=(1-Math.Cos((now%1640)*Math.PI/820d))*0.5;
        int x=box.Left+(int)Math.Round((box.Width-len)*phase);
        return (line,new Rectangle(x,box.Bottom-2,len,2));
    }
    internal static void Pending(Graphics g,Rectangle box,long now,bool translating=false){
        var (line,glint)=PendingGeometry(box,now,translating);
        if(line.IsEmpty)return;
        using var baseBrush=new SolidBrush(PendingColor);
        g.FillRectangle(baseBrush,line);
        if(glint.IsEmpty)return;
        using var shine=new SolidBrush(GlintColor);
        g.FillRectangle(shine,glint);
    }
}
