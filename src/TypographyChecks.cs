using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LocalLens;
internal static class TypographyChecks
{
    internal static void Run(Action<bool,string> require)
    {
        using var fallback=new FontFamily("Segoe UI");
        using var canvas=new Bitmap(180,90,PixelFormat.Format32bppRgb);
        using(var g=Graphics.FromImage(canvas))
        {
            g.Clear(Color.Black);
            using var brush=new LinearGradientBrush(new Rectangle(26,18,119,32),
                Color.FromArgb(50,85,110),Color.FromArgb(15,35,60),90f);
            g.FillRectangle(brush,26,18,119,32);
            g.FillRectangle(Brushes.Yellow,35,28,14,12);
            g.FillRectangle(Brushes.White,72,27,43,14);
        }
        var frame=new Frame(canvas);
        var b=new Rectangle(72,27,43,14);
        var original=new LabelPatch(b,"About",Color.White,[(78,32,frame.At(64,32))],[(78,32,0xffffff)]);
        var button=Typography.SurveyButton(frame,original);
        var room=button.Layout.Bounds(b);
        require(room.Left>=52 && room.Right<=142 && room.Width>b.Width+20,
            "gradient button preserves the icon and the far border");
        require(ReferenceEquals(button.Mask,original.Mask) && ReferenceEquals(button.Samples,original.Samples)
            && button.Box==original.Box,"survey retains tracking inputs");
        var translated=original with{Text="О программе"};
        require(Typography.DisplayText(translated,b,fallback) is "Инфо" or "Сведения",
            "short control prefers compact wording over tiny text");
        require(Typography.DisplayText(translated,new Rectangle(2,2,170,30),fallback)==translated.Text,
            "wide button keeps full answer");
        var small=new LabelPatch(new Rectangle(11,7,16,5),"Resize",Color.White,[],[]){Micro=true};
        var tiny=small with{Text="Изм. размер"};
        require(Typography.DisplayText(tiny,tiny.Box,fallback)=="Размер"&&
            Typography.DisplayText(tiny,new Rectangle(11,7,110,12),fallback)==tiny.Text,
            "compact built-in wording only in a narrow micro label");
        var custom=translated with{Text="О программе F2"};
        require(Typography.DisplayText(custom,b,fallback)==custom.Text,
            "custom wording and shortcut preserved");
        using(var overlay=new Bitmap(180,90,PixelFormat.Format32bppPArgb))
        {
            require(translated.Paint(overlay,0),"About draws in the measured 43 by 14 game slot");
            require((button with{Text=translated.Text}).Paint(overlay,0) && overlay.GetPixel(48,33).A==0,
                "translation leaves the icon untouched");
        }
        var entry=original with{Layout=new LabelLayout(1,1,0)};
        require(ReferenceEquals(Typography.SurveyButton(frame,entry),entry),
            "verified room is never enlarged a second time");
        using(var g=Graphics.FromImage(canvas))g.FillRectangle(Brushes.Yellow,66,30,3,7);
        require(ReferenceEquals(Typography.SurveyButton(new Frame(canvas),original),original),
            "adjacent icon blocks unsafe expansion");

        using var panel=new Bitmap(420,420,PixelFormat.Format32bppRgb);
        var dark=new Frame(panel);
        using var family=new FontFamily("Tahoma");
        LabelPatch Row(string text,int top,int em,bool heading=false)
        {
            using var path=new GraphicsPath();
            using var format=StringFormat.GenericTypographic;
            path.AddString(text,family,(int)FontStyle.Bold,em,PointF.Empty,format);
            var bb=path.GetBounds();
            var rect=new Rectangle(210-(int)Math.Round(bb.Width)/2,top,(int)Math.Round(bb.Width),(int)Math.Round(bb.Height));
            return new LabelPatch(rect,text,Color.White,[(rect.Left,rect.Top,0)],[],!heading)
                {FontHint=heading?"Times New Roman":"Tahoma"};
        }
        var unknown=Row("Status",95,24) with{FontHint=null,Bold=false};
        var header=Row("Status",30,38,true);
        var peers=new List<LabelPatch>{header,unknown,Row("Status",140,24),Row("Status",185,24),Row("Status",230,24)};
        var result=Typography.MenuStyle(dark,unknown,peers);
        require(result.FontHint=="Tahoma" && result.Bold && Math.Abs(result.MenuEm-24)<2,
            "consensus uses adjacent native family, weight and point size");
        var title=Typography.MenuStyle(dark,header,peers);
        require(title.FontHint==header.FontHint && title.Bold==header.Bold && title.MenuEm==0,
            "larger heading remains separate from the body");
        require(result.ShadowAlpha==0,"flat panel does not invent a shadow");
    }
}
