namespace LocalLens;

internal sealed partial class Live
{
    internal static void VerifyExposedButton(Frame full,LabelPatch source,Action<bool,string> require)
    {
        var partialFrame=new Frame(full,new Rectangle(0,0,full.W,source.Box.Bottom+2));
        require(LabelLayout.FindButton(partialFrame,source)==default,"bounds stay narrow when the lower edge is missing");
        var shifted=Motion.Shift(source,6,24);
        var entry=new Entry(shifted,true){Translation="Загрузить",DetectedAt=40,LastMovedAt=60,
            Delta=new Point(-6,-24),Offset=-24,RecheckRoom=true};
        var id=entry.Id;
        require(entry.RecoverRoom(full,180)&&entry.Original.Layout==LabelLayout.FindButton(full,source)&&
            entry.Source.Layout.Right>40&&CurrentBox(entry)==source.Box,
            "a newly exposed button regains its full width after motion on both axes");
        require(entry.Id==id&&entry.Translation=="Загрузить"&&!entry.RecheckRoom&&!entry.RecoverRoom(full,320),
            "recovering button margins preserves translation and does not repeat");
    }

    internal static void VerifyFrameRules(Action<bool,string> require)
    {
        byte[] left=new byte[1283],right=new byte[1283];
        for(int i=0;i<left.Length;i++){
            left[i]=(byte)((i*233+31)&255);
            right[i]=(byte)((i*137+113)&255);
        }
        bool exact=true;
        for(int offset=0;offset<32;offset++){
            long sum=0;
            int length=1198+offset;
            for(int i=0;i<length;i++)sum+=Math.Abs(left[i+offset]-right[i+1]);
            exact&=ScrollProbe.Distance(left.AsSpan(offset,length),right.AsSpan(1,length))==sum;
        }
        require(exact,"scroll differences retain the exact scalar result at every offset and tail length");
        require(HoldWindowPixels(400,470,10,false,true,3)&&!HoldWindowPixels(400,470,10,true,true,3)&&
            !HoldWindowPixels(620,690,10,false,true,2)&&!HoldWindowPixels(480,470,10,false,true,3)&&
            HoldWindowPixels(2020,2060,10,false,true,3)&&!HoldWindowPixels(2420,2490,10,false,true,3)&&
            !HoldWindowPixels(2020,2060,10,true,true,3),
            "continuous window drag reuses its layer, wheel and timeout resume capture");
        require(HoldWindowPixels(65,90,10,false,true)&&!HoldWindowPixels(65,90,10,true,true)&&
            !HoldWindowPixels(65,90,10,false,false)&&!HoldWindowPixels(160,180,10,false,true)&&
            !HoldWindowPixels(92,90,10,false,true),"window drag coalescing expires, never suppresses first paint or wheel input");
        var fullRow=new Rectangle(66,203,100,23);
        require(RestoresHeight(fullRow,new Rectangle(66,203,96,14))&&
            RestoresHeight(fullRow,new Rectangle(67,212,98,14))&&
            !RestoresHeight(fullRow,new Rectangle(66,222,96,14))&&
            !RestoresHeight(fullRow,new Rectangle(66,203,52,14)),"full OCR row replaces clipped top or bottom only");
        require(WindowsText.RepairEnglishLabel("Мар",true)=="Map"&&WindowsText.RepairEnglishLabel("Мар",false)=="Мар"&&
            WindowsText.RepairEnglishLabel("Меню",true)=="Меню"&&WindowsText.RepairEnglishLabel("lnventory",false)=="Inventory",
            "English menu OCR repairs only dictionary-supported lookalikes in context");
        require(DamagedRow("Advanced 9p#ipgs")&&DamagedRow("Display t3x|ure"),
            "mixed symbol and digit corruption requires another scan");
        require(!DamagedRow("DirectX 12")&&!DamagedRow("C# 2026")&&!DamagedRow("Alt+F4")&&!DamagedRow("H.264"),
            "valid version and shortcut labels stay eligible");
        var line=new Rectangle(490,497,147,17);
        require(SameOcrBounds(line,new Rectangle(489,497,149,17))&&
            !SameOcrBounds(line,new Rectangle(490,497,70,17))&&!SameOcrBounds(line,new Rectangle(489,510,149,17)),
            "dictionary corrections target one complete line only");
        using var img=new Bitmap(330,76);
        using(var g=Graphics.FromImage(img)){
            g.Clear(Color.Navy);
            using var font=new Font("Segoe UI",24);
            g.DrawString("Settings",font,Brushes.White,20,10);
        }
        var frame=new Frame(img);
        var patch=LabelPatch.Extract(frame,new Rectangle(10,4,270,66),"Settings",false);
        require(patch!=null,"entry fixture");
        if(patch==null)return;
        var untouched=new Entry(patch,true);
        var other=new Entry(patch,true);
        var fragments=new List<Entry>{untouched,new(patch,true),other,new(patch,true),new(patch,true)};
        RemoveOverlaps(fragments,new List<int>{1,3,4});
        require(fragments.Count==2&&ReferenceEquals(fragments[0],untouched)&&ReferenceEquals(fragments[1],other),
            "replacing multiple OCR fragments preserves unrelated and pinned rows");
        var entry=new Entry(patch,true){DetectedAt=100};
        require(Pending(entry,100)&&!Pending(entry,100+PendingHighlightMs),"pending expiry");
        require(Pending(entry,100+PendingHighlightMs*3,true),"long running translation stays highlighted");
        var shortBar=Effects.PendingGeometry(new Rectangle(7,8,2,2),820,true);
        require(shortBar.Line==new Rectangle(7,9,2,1)&&shortBar.Glint==new Rectangle(7,8,2,2),
            "narrow pending strips stay inside the label");
        var label=new Rectangle(13,25,170,22);
        var barA=Effects.PendingGeometry(label,0,true);
        var barB=Effects.PendingGeometry(label,820,true);
        require(barA.Line==barB.Line&&barA.Glint.Size==barB.Glint.Size&&
            barA.Glint.Left==label.Left&&barB.Glint.Right==label.Right,"pending animation reuses surfaces");
        var flat=patch with {Mask=new (int X,int Y,int Background)[]{(1,1,7),(2,1,7)}};
        var testFill=new Entry(flat,true){Ready=105};
        require(testFill.Detail(105)==1,"solid button does not redraw its background");
        testFill.Original=flat with{Mask=new (int X,int Y,int Background)[]{(1,1,7),(2,1,9)}};
        require(testFill.Detail(105)==0&&testFill.Detail(175)==0.5f&&testFill.Detail(245)==1,
            "a newly tracked gradient still refines after the text appears");
        entry.Preview="Настройки";
        require(!Pending(entry,101),"no underline on preview");
        entry.Preview=null;entry.Attempts=1;
        require(!Pending(entry,102),"no underline after failed lookup");
        entry.Translation="Настройки";entry.Attempts=0;
        require(!Pending(entry,103),"immediate result skips highlight");
        entry.Delta=new Point(24,7);entry.Offset=7;
        entry.Source=Motion.ShiftX(patch,entry.Delta.X);
        var bounds=patch.Box;bounds.Offset(entry.Delta);
        require(CurrentBox(entry)==bounds,"both offsets applied exactly once");
        var translated=Motion.Shift(patch,11,3) with{Text="Меню"};
        require(translated.SourceGlyphs==patch.Text,"layout retains the source text across translation and movement");
        var tiles=new LineTiles();
        try{
            tiles.BeginFrame();
            bool a=tiles.Prepare(img.Size,patch,"Меню",Point.Empty,out _,out var p0,out ulong id0);
            tiles.EndFrame();tiles.BeginFrame();
            bool b=tiles.Prepare(img.Size,patch,"Меню",entry.Delta,out _,out var p1,out ulong id1);
            tiles.EndFrame();tiles.BeginFrame();
            bool c=tiles.Prepare(img.Size,patch,"Опции",entry.Delta,out _,out _,out ulong id2);
            tiles.EndFrame();
            require(a&&b&&c&&id0>0&&id0==id1&&id1!=id2&&
                p1.X-p0.X==24&&p1.Y-p0.Y==7,"retained tile identity only changes with content");
        }finally{tiles.Clear();}
    }
}
