namespace LocalLens;

// Only controls with surveyed interior margins supply additional space.
// Relative side bearings are invariant under shifting and local tile rendering.
internal readonly record struct LabelLayout(int Left,int Right,int Anchor)
{
    public int Above {get;init;}
    public int Below {get;init;}
    public int SolidGuard {get;init;}
    public Rectangle Bounds(Rectangle ink) =>
        Rectangle.FromLTRB(ink.Left-Left,ink.Top-Above,ink.Right+Right,ink.Bottom+Below);

    internal static LabelLayout FindRoom(Frame f,LabelPatch p,Point delta=default){
        var room=FindButton(f,p,delta);
        if(room!=default||p.Plane!=null||p.Mask.Length==0)return room;
        // Borderless captions and menu headings often have just one nearby
        // vertical edge. Only use unoccupied columns on a continuous flat fill.
        var b=p.Box;b.Offset(delta);
        if(b.Height is <12 or >72||b.Width<24||b.Left<3||b.Top<3||
           b.Bottom+3>f.H||b.Right+3>f.W)return default;
        int bg=p.Mask[p.Mask.Length/2].Background;
        int extra=Math.Clamp((b.Height+2)/3,3,12);
        int top=Math.Max(0,b.Top-extra),bottom=Math.Min(f.H,b.Bottom+extra);
        bool Flat(int x,int y)=>Frame.Diff(f.At(x,y),bg)<=9;
        for(int x=b.Left;x<b.Right;x++){
            for(int y=b.Top-1;y>=top;y--)if(!Flat(x,y)){top=y+1;break;}
            for(int y=b.Bottom;y<bottom;y++)if(!Flat(x,y)){bottom=y;break;}
        }
        if(b.Top-top<2||bottom-b.Bottom<2)return default;
        bool EmptyColumn(int x){
            for(int y=top;y<bottom;y++)if(!Flat(x,y))return false;
            return true;
        }
        int left=b.Left,right=b.Right,limit=Math.Clamp(b.Width*2,120,360);
        while(left>0&&b.Left-left<limit&&EmptyColumn(left-1))left--;
        while(right<f.W&&right-b.Right<limit&&EmptyColumn(right))right++;
        int before=b.Left-left,after=right-b.Right,margin=Math.Max(5,b.Height/2);
        if(Math.Min(before,after)<3||Math.Min(before,after)>b.Height*2||
           Math.Max(before,after)<Math.Max(b.Height,Math.Min(before,after)*2))return default;
        int available=Math.Min(b.Width*2,Math.Max(before,after)-margin);
        if(available<margin)return default;
        return new LabelLayout(before<after?2:available,before<after?available:2,before<after?-1:1)
            {Above=b.Top-top,Below=bottom-b.Bottom};
    }

    // Games often expose no control tree. Expand only inside a verified
    // rectangle with continuous edges and two empty side margins.
    internal static LabelLayout FindButton(Frame f,LabelPatch p,Point delta=default){
        var b=p.Box;
        b.Offset(delta);
        if(b.Height<7||b.Height>64||p.Plane!=null||b.Left<5||b.Right+5>=f.W||
           b.Top<4||b.Bottom+4>=f.H||p.Mask.Length==0)return default;
        int bg=p.Mask[p.Mask.Length/2].Background;
        bool Flat(int x,int y)=>Frame.Diff(f.At(x,y),bg)<=9;
        int left=b.Left-1,right=b.Right,mid=b.Top+b.Height/2;
        while(left>0&&b.Left-left<=512&&Flat(left,mid))left--;
        while(right<f.W-1&&right-b.Right<=512&&Flat(right,mid))right++;
        if(left==0||right==f.W-1||b.Left-left<5||right-b.Right<5||
            Flat(left,mid)||Flat(right,mid))return default;
        int top=b.Top-1,bottom=b.Bottom;
        while(top>0&&b.Top-top<=b.Height*2&&Flat(b.Left-3,top))top--;
        while(bottom<f.H-1&&bottom-b.Bottom<=b.Height*2&&Flat(b.Left-3,bottom))bottom++;
        if(top==0||bottom==f.H-1||b.Top-top<3||bottom-b.Bottom<3||
            Math.Abs((top+bottom+1)-(b.Top+b.Bottom))>b.Height)return default;
        for(int x=left+2;x<right-1;x+=3)
            if(Flat(x,top)||Flat(x,bottom)||!Flat(x,top+1)||!Flat(x,bottom-1))return default;
        for(int y=top+2;y<bottom-1;y++){
            if(Flat(left,y)||Flat(right,y))return default;
            for(int x=left+2;x<b.Left-1;x++)if(!Flat(x,y))return default;
            for(int x=b.Right+1;x<right-1;x++)if(!Flat(x,y))return default;
        }
        // Verify the narrow bands above and below the source before allowing
        // translated ascenders and descenders to extend beyond the original ink.
        int extra=Math.Clamp((b.Height+2)/3,3,12);
        int above=Math.Min(extra,b.Top-top-2),below=Math.Min(extra,bottom-b.Bottom-1);
        for(int x=b.Left;x<b.Right;x++){
            for(int y=1;y<=above;y++)if(!Flat(x,b.Top-y)){above=y-1;break;}
            for(int y=0;y<below;y++)if(!Flat(x,b.Bottom+y)){below=y;break;}
        }
        var room=Measure(Rectangle.FromLTRB(left+1,top+1,right,bottom),b,null,null);
        if(room==default)return default;
        // A mask following the glyph contours can reveal the original through
        // gaps between letters one refresh before the next capture. On solid
        // buttons only, extend restoration to the verified blank margins.
        bool solid=above>=2&&below>=2&&p.Mask.All(m=>m.Background==bg);
        for(int y=b.Top-above;solid&&y<b.Bottom+below;y++){
            if(f.At(b.Left-1,y)!=bg||f.At(b.Right,y)!=bg){solid=false;break;}
            if(y>=b.Top&&y<b.Bottom)continue;
            for(int x=b.Left;x<b.Right;x++)if(f.At(x,y)!=bg){solid=false;break;}
        }
        return room with{Above=above,Below=below,
            Left=room.Anchor==-1?2:room.Left,Right=room.Anchor==1?2:room.Right,
            SolidGuard=solid?bg|unchecked((int)0xff000000):0};
    }

    public static LabelLayout Measure(Rectangle inner, Rectangle ink,int? iconEnd,int? iconStart)
    {
        int pad=Math.Max(3,ink.Height/3);
        int left=Math.Max(inner.Left+pad,iconEnd.HasValue?iconEnd.Value+pad:inner.Left);
        int right=Math.Min(inner.Right-pad,iconStart.HasValue?iconStart.Value-pad:inner.Right);
        int before=ink.Left-left,after=right-ink.Right;
        if(before < -pad||after < -pad||ink.Height*4<inner.Height)return default;
        before=Math.Max(0,before);
        after=Math.Max(0,after);
        // Restrict labels with ambiguous alignment to their original ink.
        // Keep the original center even for buttons with an asymmetric icon.
        if(Math.Abs(before-after)<=ink.Height ||
            Math.Abs(inner.Left+inner.Right-ink.Left-ink.Right)<=ink.Height){
            int space=Math.Min(before,after);
            return new(space,space,0);
        }
        if(before<=ink.Height||before<=ink.Height*2&&after>=before*3)return new(0,after,-1);
        if(after<=ink.Height||after<=ink.Height*2&&before>=after*3)return new(before,0,1);
        return default;
    }
}

internal static class LayoutTests
{
    public static void Run(Action<bool,string> require)
    {
        using(var custom=new Bitmap(320,86)){
            using(var g=Graphics.FromImage(custom)){
                g.Clear(Color.Black);
                g.FillRectangle(Brushes.MidnightBlue,18,14,284,58);
                using var font=new Font("Segoe UI",24,FontStyle.Bold,GraphicsUnit.Pixel);
                using var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
                g.DrawString("Load",font,Brushes.White,new PointF(160,43),fmt);
            }
            var frame=new Frame(custom);
            var ink=LabelPatch.Extract(frame,new Rectangle(110,24,100,38),"Load",false);
            require(ink!=null&&LabelLayout.FindButton(frame,ink).Right>40,"game button inferred from visible margins");
            if(ink!=null)Live.VerifyExposedButton(frame,ink,require);
            using(var g=Graphics.FromImage(custom))g.FillRectangle(Brushes.Yellow,250,33,12,12);
            require(ink!=null&&LabelLayout.FindButton(new Frame(custom),ink)==default,"game button never expands through an icon");
        }
        var r=new Rectangle(10,10,260,50);
        using var img=new Bitmap(310,100);
        using(var g=Graphics.FromImage(img)){
            g.Clear(Color.Navy);
            g.DrawRectangle(Pens.White,r);
            g.FillRectangle(Brushes.White,23,26,17,17);
            using var font=new Font("Segoe UI",18f,GraphicsUnit.Pixel);
            using var sf=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
            g.DrawString("Save",font,Brushes.White,r,sf);
        }
        var p=MaskRefiner.Extract(new Frame(img),r,"Save",true);
        require(p!=null&&p.Layout.Left>30&&p.Layout.Left==p.Layout.Right,"layout centered expansion");
        if(p==null)return;
        var bounds=p.Layout.Bounds(p.Box);
        require(r.Contains(bounds)&&bounds.Left>40,"layout preserves icon and border");
        using var overlay=new Bitmap(img.Width,img.Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var tiles=new LineTiles();
        bool ok=tiles.Draw(overlay,p,"Сохранить игру",new Point(9,8));
        tiles.Clear();
        int first=img.Width,last=-1,escaped=0;
        for(int y=0;y<img.Height;y++)for(int x=0;x<img.Width;x++){
            var pixel=overlay.GetPixel(x,y);
            if(pixel.A==0)continue;
            if(!bounds.Contains(x-9,y-8))escaped++;
            if(pixel.R>130){first=Math.Min(first,x);last=Math.Max(last,x);}
        }
        require(ok&&escaped==0&&last-first>p.Box.Width&&
            Math.Abs(first+last-18-p.Box.Left-p.Box.Right)<5,"layout translated tile follows padded button");
        require(LabelLayout.Measure(r,new Rectangle(18,20,45,20),null,null).Anchor==-1&&
            LabelLayout.Measure(r,new Rectangle(217,20,45,20),null,null).Anchor==1,"layout retains edge anchors");
    }
}
