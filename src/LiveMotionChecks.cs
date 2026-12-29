namespace LocalLens;

internal static class LiveMotionChecks
{
    internal static void Run(Action<bool,string> require)
    {
        require(LiveMotionTiming.Interval(60,4,15)==15 && LiveMotionTiming.Interval(144,3,15)==10 &&
                LiveMotionTiming.Interval(30,4,15)==33 && LiveMotionTiming.Interval(144,8,15)==15 &&
                LiveMotionTiming.Interval(0,0,15)==15,"display cadence bounds CPU time and handles missing metadata");
        Point velocity=new(38,-13);
        Point scaled=LiveMotionTiming.Step(velocity,15,45);
        require(scaled==new Point(114,-39) && LiveMotionTiming.Step(velocity,16,600)==velocity &&
                LiveMotionTiming.Step(velocity,0,18)==velocity,"timed prediction is bounded across dropped frames");

        using var bitmap=new Bitmap(330,180);
        var frame=new Frame(bitmap);
        const int bg=0x202020,fg=0xf0f0f0;
        var box=new Rectangle(50,90,77,14);
        var mask=new List<(int X,int Y,int Background)>();
        var samples=new List<(int X,int Y,int Value)>();
        for(int n=0;n<10;n++){
            int left=box.Left+8*n;
            for(int x=left;x<left+5;x++)
                for(int y=box.Top;y<box.Bottom;y++)
                    if(x==left||y==box.Top||y==box.Bottom-1||x==left+4&&y<box.Top+7)mask.Add((x,y,bg));
            samples.Add((left,box.Top+5,fg));samples.Add((left+3,box.Top,fg));
            samples.Add((left,box.Top-2,bg));
        }
        var p=new LabelPatch(box,"Test label",Color.FromArgb(unchecked((int)0xff000000)|fg),mask.ToArray(),samples.ToArray());
        void Draw(Point offset,int color){
            Array.Fill(frame.Pixels,bg);
            foreach(var m in p.Mask) frame.Pixels[(m.Y+offset.Y)*frame.W+m.X+offset.X]=color;
        }
        Live.VerifyMotionRecovery(p,frame,bg,fg,require);
        var stop=new Point(3,-2);
        Draw(stop,fg);
        require(Motion.Track(p,frame,Point.Empty,new Point(181,-32))==stop &&
                Motion.Track(p,frame,stop,new Point(-160,25))==stop &&
                Motion.Track(p,frame,Point.Empty,new Point(-185,70))==stop,
                "abrupt deceleration and reversals keep the nearby settled position");
        var topEdge=new Point(0,-box.Top);
        Draw(topEdge,fg);
        require(Motion.Follow(p,frame,Point.Empty,0,topEdge.Y)==topEdge,
                "missing exterior sample does not hide a fully visible top row");
        Array.Fill(frame.Pixels,fg);
        require(Motion.Follow(p,frame,Point.Empty,0,topEdge.Y)==null,
                "without an exterior sample a solid white page cannot pass for edge glyphs");
        var narrow=new Frame(frame,new Rectangle(0,0,28,frame.H));
        var shallow=new Frame(frame,new Rectangle(0,0,frame.W,8));
        require(Motion.Follow(p,narrow,Point.Empty,0,-box.Top)==null &&
                Motion.Follow(p,shallow,Point.Empty,0,-box.Top)==null &&
                Motion.ReturningRow(p,narrow,Point.Empty,-box.Top)==null,
                "invalid resize geometry never wraps across the frame stride");
        Draw(scaled,fg);
        require(Motion.Track(p,frame,Point.Empty,velocity,scaled)==scaled,"extra time-scaled diagonal displacement is verified");
        Draw(Point.Empty,fg);
        require(Motion.Track(p,frame,Point.Empty,velocity,scaled)==Point.Empty,"pinned controls ignore motion prediction");
        Draw(scaled,0xababab);
        require(LiveMotionEvidence.Confirms(p,frame,scaled)&&!LiveMotionEvidence.Confirms(p,frame,Point.Empty),
                "one-frame opacity change preserves glyph positions only at confirmed offset");
        frame.Pixels[(box.Y+scaled.Y+8)*frame.W+box.X+scaled.X+2]=fg;
        require(!LiveMotionEvidence.Confirms(p,frame,scaled),"new stroke inside old gap rejects transient bridge");
        Draw(scaled,0xababab);
        for(int y=0;y<frame.H;y++)Array.Fill(frame.Pixels,bg,y*frame.W+box.Left+scaled.X+30,17);
        require(!LiveMotionEvidence.Confirms(p,frame,scaled),"middle occlusion never leaves an old layer visible");
        Draw(scaled,bg);
        require(!LiveMotionEvidence.Confirms(p,frame,scaled)&&Motion.Track(p,frame,Point.Empty,velocity,scaled)==null,
                "blank scene rejects both extrapolation and bridge");
        var columns=new int[160];
        columns[3]=3;columns[155]=4;
        for(int i=30;i<130;i++)columns[i]=8;
        int first=3,last=155;
        SignFlow.TrimGlare(columns,30,100,ref first,ref last);
        require(first==30 && last==129,"perspective search excludes detached glints on both margins");
        first=3;last=155;columns[3]=60;columns[155]=60;
        SignFlow.TrimGlare(columns,30,100,ref first,ref last);
        require(first==3 && last==155,"perspective search keeps significant external ink for the rejection pass");
        var restored=p with{Restoration=new[]{(box.X-1,box.Y-2,bg)}};
        var moved=Motion.Shift(restored,10,-8);
        require(moved.Restoration![0]==(box.X+9,box.Y-10,bg)&&restored.Restoration![0]==(box.X-1,box.Y-2,bg),
                "expanded restoration follows a crop without mutating its parent");
    }
}
