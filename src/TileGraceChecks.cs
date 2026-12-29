namespace LocalLens;

internal static class TileGraceChecks
{
    static bool Released(Bitmap image){
        try{
            image.GetPixel(0,0);
            return false;
        }catch(ArgumentException){
            return true;
        }catch(ObjectDisposedException){
            return true;
        }
    }

    internal static void Run(Action<bool,string> require)
    {
        using var main=new Bitmap(340,120);
        using(var g=Graphics.FromImage(main)){
            g.Clear(Color.Navy);
            using var font=new Font("Segoe UI",24,GraphicsUnit.Pixel);
            g.DrawString("Settings",font,Brushes.White,80,54);
        }
        var mainFrame=new Frame(main);
        var p=LabelPatch.Extract(mainFrame,new Rectangle(72,49,175,45),"Settings",false);
        require(p!=null,"tile grace fixture");
        if(p!=null){
            var size=main.Size;

            var staged=new LineTiles();
            using(var slow=new ManualResetEventSlim(false)){
                var worker=Task.Run(()=>{slow.Wait();return LineTiles.Raster(p,"Settings");});
                bool moves=true;
                try{
                    for(int i=0;i<5;i++){
                        staged.BeginFrame();
                        moves&=staged.Prepare(size,p,"Options",new Point(i,0),out _,out _,out _);
                        staged.EndFrame();
                    }
                }finally{slow.Set();}
                var raster=worker.GetAwaiter().GetResult();
                require(moves&&staged.Accept(p,"Settings",raster)&&staged.Ready(p,"Settings")&&
                    !staged.Ready(p with{},"Settings")&&!staged.Ready(p,"Options")&&
                    staged.Prepare(size,p,"Settings",new Point(31,0),out var cached,out var pos,out _)&&
                    ReferenceEquals(cached,raster)&&pos.X==p.Layout.Bounds(p.Box).X+30,
                    "late raster keeps camera responsive and uses latest coordinates and exact patch");
            }
            staged.Clear();
            var small=p with{Box=new Rectangle(28,632,15,8),Text="Fall"};
            var longText=new string('Ж',48);
            require(!staged.Accept(small,longText,LineTiles.Raster(small,longText))&&
                staged.Ready(small,longText)&&!staged.Ready(small,"Осень")&&
                !staged.Prepare(new Size(720,656),small,longText,Point.Empty,out _,out _,out _)&&
                staged.FitMisses==1,"failed background fit of a 15x8 HUD label is not repeated on the UI");
            staged.Clear();

            var misses=new LineTiles();
            var tooLong=new string('Ж',240);
            bool suppressed=true;
            for(int i=0;i<30;i++){
                misses.BeginFrame();
                suppressed&=!misses.Prepare(size,p,tooLong,new Point(i,0),out _,out _,out _,i/29f);
                misses.EndFrame();
            }
            require(suppressed&&misses.FitMisses==1,
                "a label which cannot fit does not reshape on every camera frame");
            misses.BeginFrame();
            require(misses.Prepare(size,p,"Settings",Point.Empty,out _,out _,out _),
                "a shorter translation can draw immediately after a failed fit");
            misses.EndFrame();
            misses.BeginFrame();
            misses.Prepare(size,p,tooLong,Point.Empty,out _,out _,out _);
            misses.EndFrame();
            misses.Clear();
            misses.Prepare(size,p,tooLong,Point.Empty,out _,out _,out _);
            require(misses.FitMisses==3,"a cleared tile never carries a rejected fit to the next scene");
            misses.Clear();

            var tiles=new LineTiles();
            tiles.BeginFrame();
            bool made=tiles.Prepare(size,p,"Settings",Point.Empty,out var image,out _,out var id);
            bool drawnRejected=made&&!tiles.RetainHidden(p,"Settings");
            tiles.BeginFrame();
            bool retained=made&&tiles.RetainHidden(p,"Settings");
            tiles.EndFrame();
            bool alive=made&&!Released(image);
            Bitmap again=null!;ulong againId=0;
            bool recovered=false;
            if(made){
                tiles.BeginFrame();
                recovered=tiles.Prepare(size,p,"Settings",new Point(3,-2),out again,out _,out againId);
                tiles.EndFrame();
            }
            require(made&&drawnRejected&&retained&&alive&&recovered&&againId==id&&object.ReferenceEquals(image,again),
                "quick recovery reuses retained tile and keeps its serial");
            tiles.Clear();

            var clearTiles=new LineTiles();
            clearTiles.BeginFrame();
            bool clearMade=clearTiles.Prepare(size,p,"Settings",Point.Empty,out var clearImage,out _,out var clearId);
            clearTiles.BeginFrame();
            bool clearRetained=clearMade&&clearTiles.RetainHidden(p,"Settings");
            clearTiles.Clear();
            require(clearMade&&clearRetained&&Released(clearImage),
                "clear disposes a retained bitmap immediately");
            Bitmap clearAgain=null!;ulong clearAgainId=0;bool clearRemade=false;
            if(clearMade){
                clearTiles.BeginFrame();
                clearRemade=clearTiles.Prepare(size,p,"Settings",Point.Empty,out clearAgain,out _,out clearAgainId);
            }
            require(clearMade&&clearRemade&&clearAgainId!=clearId&&!Released(clearAgain),
                "clear removes cached identity so later paint regenerates");
            clearTiles.Clear();

            var changed=new LineTiles();
            changed.BeginFrame();
            bool oldMade=changed.Prepare(size,p,"Settings",Point.Empty,out var oldImage,out _,out var oldId);
            changed.BeginFrame();
            bool sameTextOther=changed.RetainHidden(p with{},"Settings");
            bool changedText=changed.RetainHidden(p,"General");
            changed.EndFrame();
            require(oldMade&&!sameTextOther&&!changedText&&Released(oldImage),
                "changed translation and different LabelPatch are rejected and released");
            if(oldMade){
                changed.BeginFrame();
                bool remade=changed.Prepare(size,p,"General",Point.Empty,out var newImage,out _,out var newId);
                require(remade&&newId!=oldId&&!Released(newImage),
                    "changed translation regenerates after rejected grace retention");
            }
            changed.Clear();
        }

        using(var small=new Bitmap(180,70)){
            using(var g=Graphics.FromImage(small)){
                g.Clear(Color.Navy);
                using var font=new Font("Segoe UI",20,GraphicsUnit.Pixel);
                g.DrawString("Hi",font,Brushes.White,20,20);
            }
            var smallFrame=new Frame(small);
            var sp=LabelPatch.Extract(smallFrame,new Rectangle(12,15,140,40),"Hi",false);
            require(sp!=null,"tile grace cap fixture");
            if(sp!=null){
                var tiles=new LineTiles();
                var sources=new LabelPatch[9];
                var images=new Bitmap[9];
                tiles.BeginFrame();
                bool prepared=true;
                for(int i=0;i<sources.Length;i++){
                    sources[i]=sp with{};
                    prepared&=tiles.Prepare(small.Size,sources[i],"Hi",Point.Empty,out images[i],out _,out _);
                }
                bool keptOk=false;
                if(prepared){
                    tiles.BeginFrame();
                    keptOk=true;
                    for(int i=0;i<sources.Length;i++){
                        bool kept=tiles.RetainHidden(sources[i],"Hi");
                        keptOk&=i<8?kept:!kept;
                    }
                    tiles.EndFrame();
                }
                require(prepared&&keptOk&&!Released(images[0])&&!Released(images[7])&&Released(images[8]),
                    "retention caps hidden tiles at eight per frame and evicts overflow");
                tiles.Clear();
            }
        }

        using(var largeImage=new Bitmap(520,200)){
            using(var g=Graphics.FromImage(largeImage)){
                g.Clear(Color.Navy);
                using var font=new Font("Segoe UI",96,GraphicsUnit.Pixel);
                g.DrawString("Wide",font,Brushes.White,30,30);
            }
            var largeFrame=new Frame(largeImage);
            var big=LabelPatch.Extract(largeFrame,new Rectangle(20,20,440,130),"Wide",false);
            require(big!=null,"tile grace byte-budget fixture");
            if(big!=null){
                var tiles=new LineTiles();
                // Extraction trims ink differently across Segoe UI revisions.
                // Fix the surveyed control size so its backing raster is always
                // 462 x 160 regardless of how tightly the letters were cropped.
                big=big with{ Layout=new LabelLayout(big.Box.Left-20,480-big.Box.Right,0){
                    Above=big.Box.Top-20,Below=180-big.Box.Bottom} };
                var probe=big with{};
                tiles.BeginFrame();
                bool probeMade=tiles.Prepare(largeImage.Size,probe,"Wide",Point.Empty,out var probeImage,out _,out _);
                require(probeMade,"tile grace byte-budget fixture prepares");
                if(probeMade){
                    long bytes=(long)probeImage.Width*probeImage.Height*4;
                    int fit=(int)Math.Min(8,512L*1024/bytes);
                    require(fit>=1&&fit<8,"byte-budget fixture spans less than eight hidden tiles");
                    if(fit>=1&&fit<8){
                        int count=fit+1;
                        var sources=new LabelPatch[count];
                        var images=new Bitmap[count];
                        sources[0]=probe;images[0]=probeImage;
                        bool prepared=true;
                        for(int i=1;i<count;i++){
                            sources[i]=big with{};
                            prepared&=tiles.Prepare(largeImage.Size,sources[i],"Wide",Point.Empty,out images[i],out _,out _);
                        }
                        bool keptOk=false;
                        if(prepared){
                            tiles.BeginFrame();
                            keptOk=true;
                            for(int i=0;i<count;i++){
                                bool kept=tiles.RetainHidden(sources[i],"Wide");
                                keptOk&=i<fit?kept:!kept;
                            }
                            tiles.EndFrame();
                            keptOk&=!Released(images[0])&&!Released(images[fit-1])&&Released(images[fit]);
                            tiles.BeginFrame();
                            tiles.EndFrame();
                            keptOk&=Released(images[0])&&Released(images[fit-1]);
                        }
                        require(prepared&&keptOk,
                            "pixel byte budget bounds retention and unrecovered tiles are evicted next frame");
                    }
                }
                tiles.Clear();
            }
        }
    }
}
