using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
namespace LocalLens;

internal static class ScanFrameTests
{
    internal static void Run(Action<bool,string> require)
    {
        SnapshotIsolation(require);
        SharedSnapshotForBothWorkers(require);
        ScanBufferLifetime(require);
        ReadOnlyBitmapAcrossGc(require);
        NontrivialStride(require);
        RoiCompatibility(require);
        OddSizeAndColors(require);
    }

    static void ScanBufferLifetime(Action<bool,string> require)
    {
        var buffers=new Live.ScanBuffers();
        var uia=new Live.ScanState();
        var ocr=new Live.ScanState();
        var live=new Frame(new Size(1280,720),out var bitmap);
        using(bitmap){
            Array.Fill(live.Pixels,42);
            var a=buffers.Copy(live,uia,ocr);
            uia.Reading=ocr.Reading=a;
            uia.Reading=null;
            Array.Fill(live.Pixels,89);
            var b=buffers.Copy(live,uia,ocr);
            require(!ReferenceEquals(a,b)&&a.Pixels.All(p=>p==42)&&b.Pixels.All(p=>p==89),
                "slow OCR reader retains all pixels after UIA finishes");
            uia.Reading=b;ocr.Reading=null;
            Array.Fill(live.Pixels,17);
            var c=buffers.Copy(live,uia,ocr);
            require(ReferenceEquals(a,c)&&b.Pixels.All(p=>p==89)&&c.Pixels.All(p=>p==17),
                "slow UIA reader remains isolated while OCR reuses its previous slot");
            ocr.Reading=c;
            uia.Reading=null;
            long start=GC.GetAllocatedBytesForCurrentThread();
            bool exact=true;
            for(int i=0;i<32;i++){
                live.Pixels[^1]=i;
                var next=buffers.Copy(live,uia,ocr);
                exact&=ReferenceEquals(b,next)&&next.Pixels[^1]==i&&c.Pixels[^1]==17;
            }
            long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
            require(exact&&allocated<65536,
                $"32 warm 1280x720 scan copies preserve the other reader, allocated {allocated} bytes");
            buffers.Clear();
            var afterReset=buffers.Copy(live,uia,ocr);
            require(afterReset!=b&&afterReset!=a&&c.Pixels[^1]==17,
                "switching windows retires slots without rewriting an outstanding request");
            ocr.Reading=null;
            var smaller=new Frame(new Size(720,1280),out var portrait);
            using(portrait){
                var rotated=buffers.Copy(smaller,uia,ocr);
                require(rotated!=afterReset&&rotated.W==720&&rotated.H==1280,
                    "same pixel count at a new aspect ratio replaces the scan buffer");
            }
        }
    }

    static Color TestColor(int x,int y,int seed)=>Color.FromArgb(255,
        (31+x*37+y*17+seed)&255,(83+x*19+y*41+seed)&255,(149+x*7+y*29+seed)&255);

    static Color StrideColor(int x,int y)=>Color.FromArgb(255,10+x*7+y,20+x*3+y*11,30+x*5+y*13);

    static void Fill(Frame frame,Func<int,int,Color> color)
    {
        for(int y=0;y<frame.H;y++)
            for(int x=0;x<frame.W;x++)
                frame.Pixels[y*frame.W+x]=color(x,y).ToArgb();
    }

    static bool PixelsMatch(Frame frame,Func<int,int,Color> color)
    {
        for(int y=0;y<frame.H;y++)
            for(int x=0;x<frame.W;x++)
                if(frame.At(x,y)!=(color(x,y).ToArgb()&0xffffff))return false;
        return true;
    }

    static bool BitmapMatches(Bitmap bitmap,Func<int,int,Color> color)
    {
        if(bitmap.Width<1||bitmap.Height<1)return false;
        for(int y=0;y<bitmap.Height;y++)
            for(int x=0;x<bitmap.Width;x++){
                Color actual=bitmap.GetPixel(x,y),expected=color(x,y);
                if(actual.A!=255||actual.R!=expected.R||actual.G!=expected.G||actual.B!=expected.B)return false;
            }
        return true;
    }

    static int FrameChecksum(Frame frame)
    {
        int h=17;
        for(int y=0;y<frame.H;y++)
            for(int x=0;x<frame.W;x++)
                h=unchecked(h*31+frame.At(x,y));
        return h;
    }

    static void SnapshotIsolation(Action<bool,string> require)
    {
        var live=new Frame(new Size(13,7),out var capture);
        try{
            Fill(live,(x,y)=>TestColor(x,y,0));
            Frame? cache=null;
            require(cache==null,"tick snapshot starts absent until a scan is queued");
            var snapshot=Live.SnapshotForTick(ref cache,live);
            require(cache!=null&&ReferenceEquals(snapshot,cache),"tick snapshot is cached once created");
            require(!ReferenceEquals(snapshot,live)&&!ReferenceEquals(snapshot.Pixels,live.Pixels)&&
                snapshot.W==13&&snapshot.H==7,"snapshot copies frame dimensions and storage");
            require(PixelsMatch(snapshot,(x,y)=>TestColor(x,y,0)),"snapshot starts with captured pixels");

            // Simulate later captures rewriting the live frame while the scan snapshot lives on.
            Fill(live,(x,y)=>TestColor(x,y,97));
            require(PixelsMatch(snapshot,(x,y)=>TestColor(x,y,0)),"snapshot isolated from later input rewrites");
            require(PixelsMatch(live,(x,y)=>TestColor(x,y,97)),"live frame keeps its own new pixels");

            int before=snapshot.At(2,3);
            live.Pixels[3*13+2]=unchecked((int)0xFF00FF00);
            require(snapshot.At(2,3)==before,"live writes cannot leak into snapshot");

            Frame? nextCache=null;
            var next=Live.SnapshotForTick(ref nextCache,live);
            require(!ReferenceEquals(next,snapshot)&&next.At(2,3)==0x00ff00,
                "next tick takes a fresh copy from the live frame");
        }
        finally{capture.Dispose();}
    }

    static void SharedSnapshotForBothWorkers(Action<bool,string> require)
    {
        var live=new Frame(new Size(15,9),out var capture);
        try{
            Fill(live,(x,y)=>TestColor(x,y,5));
            Frame? tickSnapshot=null;
            var uia=Live.CreateScanRequest(new IntPtr(0x1234),new Rectangle(10,20,15,9),7,live,
                ref tickSnapshot,"auto","ru",0x123456789L);
            var ocr=Live.CreateScanRequest(new IntPtr(0x1234),new Rectangle(10,20,15,9),7,live,
                ref tickSnapshot,"en","ru",0x123456789L);
            require(tickSnapshot!=null&&ReferenceEquals(uia.Snapshot,ocr.Snapshot)&&
                ReferenceEquals(tickSnapshot,uia.Snapshot),
                "OCR and UIA requests reuse one snapshot per tick");
            require(tickSnapshot!=null&&!ReferenceEquals(tickSnapshot,live)&&!ReferenceEquals(tickSnapshot.Pixels,live.Pixels),
                "shared tick snapshot is a private copy");
            require(uia.Version==7&&ocr.Version==7&&uia.Signature==0x123456789L&&
                ocr.Signature==0x123456789L&&uia.H==new IntPtr(0x1234)&&
                uia.Area==new Rectangle(10,20,15,9),"scan request metadata preserved");
            Frame sharedSnapshot=tickSnapshot!;

            Fill(live,(x,y)=>TestColor(x,y,55));
            require(PixelsMatch(sharedSnapshot,(x,y)=>TestColor(x,y,5)),
                "shared snapshot stays immutable after input changes");

            int expected=FrameChecksum(sharedSnapshot);
            Func<int> readSnapshot=()=>sharedSnapshot.WithReadOnlyBitmap<int>(view=>{
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                int h=17;
                for(int y=0;y<view.Height;y++)
                    for(int x=0;x<view.Width;x++)
                        h=unchecked(h*31+(view.GetPixel(x,y).ToArgb()&0xffffff));
                return h;
            });
            using var gate=new ManualResetEventSlim(false);
            Func<int> gatedRead=()=>{
                gate.Wait(5000);
                return readSnapshot();
            };
            var workerA=Task.Run(gatedRead);
            var workerB=Task.Run(gatedRead);
            gate.Set();
            bool completed=Task.WhenAll(workerA,workerB).Wait(TimeSpan.FromSeconds(10));
            require(completed&&workerA.Status==TaskStatus.RanToCompletion&&
                workerB.Status==TaskStatus.RanToCompletion&&
                workerA.Result==expected&&workerB.Result==expected,
                "both workers read the shared snapshot concurrently");
        }
        finally{capture.Dispose();}
    }

    static void ReadOnlyBitmapAcrossGc(Action<bool,string> require)
    {
        var frame=new Frame(new Size(11,7),out var capture);
        try{
            Fill(frame,(x,y)=>TestColor(x,y,11));
            bool ok=false;
            frame.WithReadOnlyBitmap(view=>{
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var junk=new byte[256*1024];
                GC.Collect(GC.MaxGeneration,GCCollectionMode.Forced,true,true);
                GC.WaitForPendingFinalizers();
                GC.KeepAlive(junk);
                ok=view.Width==11&&view.Height==7&&view.PixelFormat==PixelFormat.Format32bppRgb&&
                    BitmapMatches(view,(x,y)=>TestColor(x,y,11));
            });
            require(ok,"read-only bitmap view stays valid across GC during callback");

            int returned=frame.WithReadOnlyBitmap<int>(view=>view.GetPixel(4,2).ToArgb()&0xffffff);
            require(returned==(TestColor(4,2,11).ToArgb()&0xffffff),
                "read-only bitmap view returns callback values");

            bool threw=false;
            Action<Bitmap> boom=view=>{throw new InvalidOperationException("expected");};
            try{frame.WithReadOnlyBitmap(boom);}
            catch(InvalidOperationException){threw=true;}
            require(threw,"read-only bitmap callback exception propagates");

            Bitmap? escaped=null;
            Action<Bitmap> holdReference=view=>{escaped=view;};
            frame.WithReadOnlyBitmap(holdReference);
            bool disposed=false;
            try{_ = escaped!.GetPixel(0,0);}
            catch(Exception){disposed=true;}
            require(escaped!=null&&disposed,"read-only bitmap view is disposed after callback");

            Bitmap? firstView=null,secondView=null;
            frame.WithReadOnlyBitmap(view=>{firstView=view;});
            frame.WithReadOnlyBitmap(view=>{secondView=view;});
            require(firstView!=null&&secondView!=null&&!ReferenceEquals(firstView,secondView),
                "each scoped read-only view is a fresh bitmap");

            bool again=frame.WithReadOnlyBitmap<bool>(view=>BitmapMatches(view,(x,y)=>TestColor(x,y,11)));
            require(again,"read-only bitmap view remains usable after an exception");
        }
        finally{capture.Dispose();}
    }

    static void NontrivialStride(Action<bool,string> require)
    {
        const int w=7,h=5,stride=40;
        int rowBytes=w*4,byteCount=rowBytes*h;
        IntPtr memory=Marshal.AllocHGlobal(stride*h);
        Bitmap? bitmap=null;
        try{
            byte[] raw=new byte[stride*h];
            Array.Fill(raw,(byte)0xEE);          // padding and alpha sentinel
            for(int y=0;y<h;y++)
                for(int x=0;x<w;x++){
                    var c=StrideColor(x,y);
                    int i=y*stride+x*4;
                    raw[i]=(byte)c.B;raw[i+1]=(byte)c.G;raw[i+2]=(byte)c.R;raw[i+3]=0xFF;
                }
            Marshal.Copy(raw,0,memory,raw.Length);
            var bmp=new Bitmap(w,h,stride,PixelFormat.Format32bppRgb,memory);
            bitmap=bmp;
            require(bmp.Width==w&&bmp.Height==h&&bmp.GetPixel(w-1,h-1)==StrideColor(w-1,h-1),
                "strided fixture bitmap readable");

            var frame=new Frame(bmp);
            require(frame.W==w&&frame.H==h&&PixelsMatch(frame,StrideColor),
                "frame import honors bitmap stride");

            byte[] tight=new byte[byteCount];
            Array.Fill(tight,(byte)0xEE);
            WindowsText.CopyBgraRows(bmp,w,h,tight);
            bool copied=true;
            for(int y=0;y<h&&copied;y++)
                for(int x=0;x<w;x++){
                    var c=StrideColor(x,y);
                    int i=(y*w+x)*4;
                    if(tight[i]!=c.B||tight[i+1]!=c.G||tight[i+2]!=c.R||tight[i+3]!=0xFF){
                        copied=false;break;
                    }
                }
            require(copied&&Array.IndexOf(tight,(byte)0xEE)<0,
                "OCR scratch copy honors nontrivial stride and excludes row padding");

            bool viewOk=frame.WithReadOnlyBitmap<bool>(view=>
                view.Width==w&&view.Height==h&&BitmapMatches(view,StrideColor));
            require(viewOk,"read-only view covers strided-source frame");
            using var snapshot=frame.Snapshot();
            require(BitmapMatches(snapshot,StrideColor),"snapshot preserves strided-source colors");
        }
        finally{
            bitmap?.Dispose();
            Marshal.FreeHGlobal(memory);
        }
    }

    static void RoiCompatibility(Action<bool,string> require)
    {
        var source=new Frame(new Size(19,11),out var capture);
        try{
            Fill(source,(x,y)=>TestColor(x,y,31));
            var region=new Rectangle(3,2,9,7);
            var roi=new Frame(source,region);
            require(roi.W==region.Width&&roi.H==region.Height&&roi.Pixels.Length==region.Width*region.Height,
                "ROI frame dimensions");
            bool roiOk=true;
            for(int y=0;y<roi.H&&roiOk;y++)
                for(int x=0;x<roi.W;x++)
                    if(roi.At(x,y)!=source.At(region.X+x,region.Y+y)){roiOk=false;break;}
            require(roiOk,"ROI copy preserves source pixel mapping");

            bool viewOk=roi.WithReadOnlyBitmap<bool>(view=>{
                GC.Collect();
                if(view.Width!=region.Width||view.Height!=region.Height)return false;
                for(int y=0;y<view.Height;y++)
                    for(int x=0;x<view.Width;x++)
                        if((view.GetPixel(x,y).ToArgb()&0xffffff)!=source.At(region.X+x,region.Y+y))
                            return false;
                return true;
            });
            require(viewOk,"ROI read-only view exposes crop pixels");

            using var snapshot=roi.Snapshot();
            bool snapshotOk=true;
            for(int y=0;y<snapshot.Height&&snapshotOk;y++)
                for(int x=0;x<snapshot.Width;x++)
                    if((snapshot.GetPixel(x,y).ToArgb()&0xffffff)!=source.At(region.X+x,region.Y+y)){
                        snapshotOk=false;break;
                    }
            require(snapshotOk,"ROI Snapshot remains compatible");

            Fill(source,(x,y)=>TestColor(x,y,77));
            require(roi.At(0,0)==(TestColor(region.X,region.Y,31).ToArgb()&0xffffff),
                "ROI frame isolated from later source changes");
        }
        finally{capture.Dispose();}
    }

    static void OddSizeAndColors(Action<bool,string> require)
    {
        (int W,int H)[] sizes={(1,1),(3,1),(1,5),(7,3),(9,4),(17,9)};
        Color[] palette={
            Color.FromArgb(255,0,0,0),Color.FromArgb(255,255,255,255),
            Color.FromArgb(255,255,0,0),Color.FromArgb(255,0,255,0),
            Color.FromArgb(255,0,0,255),Color.FromArgb(255,0x12,0x34,0x56),
            Color.FromArgb(255,0xAB,0xCD,0xEF),Color.FromArgb(255,0x01,0x80,0xFE)
        };
        bool framesOk=true,snapshotsOk=true,viewsOk=true,copiesOk=true;
        foreach(var (w,h) in sizes){
            var frame=new Frame(new Size(w,h),out var capture);
            try{
                Color ColorAt(int x,int y)=>palette[(y*w+x)%palette.Length];
                Fill(frame,ColorAt);
                if(!PixelsMatch(frame,ColorAt))framesOk=false;

                using var snapshot=frame.Snapshot();
                if(!BitmapMatches(snapshot,ColorAt))snapshotsOk=false;

                bool viewOk=frame.WithReadOnlyBitmap<bool>(view=>{
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    return view.Width==w&&view.Height==h&&BitmapMatches(view,ColorAt);
                });
                if(!viewOk)viewsOk=false;

                Frame? shared=null;
                var copy=Live.SnapshotForTick(ref shared,frame);
                if(!PixelsMatch(copy,ColorAt))copiesOk=false;
            }
            finally{capture.Dispose();}
        }
        require(framesOk,"odd-size frames preserve exact colors");
        require(snapshotsOk,"odd-size Snapshot preserves exact colors");
        require(viewsOk,"odd-size read-only bitmap view preserves exact colors");
        require(copiesOk,"odd-size tick snapshot preserves exact colors");
    }
}
