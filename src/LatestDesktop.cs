using System.Drawing;
using System.Runtime.InteropServices;

namespace LocalLens;

// Optional x64 Windows capture. The caller serializes Read/Dispose on its
// capture thread, and enables this only after WDA_EXCLUDEFROMCAPTURE succeeded
// for the overlay. Capture only the visible bounds of the foreground target.
// No frame queue: the staging texture is just the size of that rectangle.
internal sealed unsafe class LatestDesktop : IDisposable
{
    // ABI checked against Windows SDK 10.0.22621.0:
    // um/d3d11.h, shared/dxgi.h, dxgi1_2.h and dxgi1_6.h.
    static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static readonly Guid Output6 = new("068346e8-aaec-4b84-add7-137f513f77a1");
    static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    const int NotFound=unchecked((int)0x887A0002);
    const int WaitTimeout=unchecked((int)0x887A0027);
    const uint Bgra8=87, Staging=3, CpuRead=0x20000, MapRead=1;
    const uint Hardware=1, BgraSupport=0x20, Sdk=7;
    const int MaxPixels=16*1024*1024;

    [StructLayout(LayoutKind.Sequential)]
    struct OutputDesc1
    {
        public fixed ushort DeviceName[32];
        public int Left,Top,Right,Bottom,Attached,Rotation;
        public nint Monitor;
        public uint BitsPerColor,ColorSpace;
        public fixed float ChromaticityAndLuminance[11];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FrameInfo
    {
        public long LastPresentTime,LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced,ProtectedContentMaskedOut;
        public int PointerX,PointerY,PointerVisible;
        public uint MetadataBytes,PointerShapeBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TextureDesc
    {
        public uint Width,Height,MipLevels,ArraySize,Format,SampleCount,SampleQuality;
        public uint Usage,BindFlags,CpuAccessFlags,MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box { public uint Left,Top,Front,Right,Bottom,Back; }

    [StructLayout(LayoutKind.Sequential)]
    struct Mapped { public byte* Data; public uint RowPitch,DepthPitch; }

    [DllImport("d3d11.dll", ExactSpelling=true, CallingConvention=CallingConvention.StdCall)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int D3D11CreateDevice(nint adapter,uint driver,nint software,uint flags,
        uint* levels,uint levelCount,uint sdk,out nint device,uint* featureLevel,out nint context);

    nint device,context,duplication,staging;
    Rectangle desktop;
    Size stagingSize;
    bool disposed;
    // True only when the last Read received a real DXGI_WAIT_TIMEOUT. A
    // mouse-only notification also returns 0 from Read but never sets this.
    internal bool LastTimedOut { get; private set; }

    static nint Slot(nint obj,int slot) => (*(nint**)obj)[slot];
    static nint Query(nint obj,Guid iid)
    {
        nint result=0;
        var query=(delegate* unmanaged[Stdcall]<nint,Guid*,nint*,int>)Slot(obj,0);
        return query(obj,&iid,&result)==0?result:0;
    }
    static void Drop(ref nint obj)
    {
        nint p=obj;
        obj=0;
        if(p!=0)((delegate* unmanaged[Stdcall]<nint,uint>)Slot(p,2))(p);
    }

    bool Initialize(Rectangle area)
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)||IntPtr.Size!=8||
           sizeof(OutputDesc1)!=152||sizeof(FrameInfo)!=48||sizeof(TextureDesc)!=44||
           sizeof(Box)!=24||sizeof(Mapped)!=16)return false;
        // Default hardware adapter only. A window on another GPU falls back
        // to the existing reader instead of spawning additional devices.
        if(D3D11CreateDevice(0,Hardware,0,BgraSupport,null,0,Sdk,out device,null,out context)!=0||
           device==0||context==0)return false;

        nint dxgi=Query(device,DxgiDevice),adapter=0;
        try{
            if(dxgi==0)return false;
            var getAdapter=(delegate* unmanaged[Stdcall]<nint,nint*,int>)Slot(dxgi,7);
            if(getAdapter(dxgi,&adapter)!=0||adapter==0)return false;
            var enumerate=(delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Slot(adapter,7);
            for(uint i=0;i<32;i++){
                nint output=0,modern=0;
                try{
                    int hr=enumerate(adapter,i,&output);
                    if(hr==NotFound)break;
                    if(hr!=0||output==0)return false;
                    modern=Query(output,Output6);
                    if(modern==0)continue;
                    // IDXGIOutput6::GetDesc1. Use unrotated, attached SDR
                    // outputs only. Color conversion would change OCR samples.
                    OutputDesc1 d=default;
                    var describe=(delegate* unmanaged[Stdcall]<nint,OutputDesc1*,int>)Slot(modern,27);
                    if(describe(modern,&d)!=0||d.Attached==0||d.Monitor==0||
                       d.Rotation!=1||d.ColorSpace!=0)continue;
                    var bounds=Rectangle.FromLTRB(d.Left,d.Top,d.Right,d.Bottom);
                    if(!bounds.Contains(area))continue;
                    // IDXGIOutput1::DuplicateOutput inherited by IDXGIOutput6.
                    nint dup=0;
                    var duplicate=(delegate* unmanaged[Stdcall]<nint,nint,nint*,int>)Slot(modern,22);
                    if(duplicate(modern,device,&dup)!=0||dup==0)return false;
                    duplication=dup;
                    desktop=bounds;
                    return true;
                }finally{
                    Drop(ref modern);
                    Drop(ref output);
                }
            }
            return false;
        }finally{
            Drop(ref adapter);
            Drop(ref dxgi);
        }
    }

    bool EnsureStaging(Size size)
    {
        if(staging!=0&&stagingSize==size)return true;
        Drop(ref staging);
        var desc=new TextureDesc{
            Width=(uint)size.Width,Height=(uint)size.Height,MipLevels=1,ArraySize=1,
            Format=Bgra8,SampleCount=1,Usage=Staging,CpuAccessFlags=CpuRead
        };
        nint texture=0;
        var create=(delegate* unmanaged[Stdcall]<nint,TextureDesc*,nint,nint*,int>)Slot(device,5);
        if(create(device,&desc,0,&texture)!=0||texture==0)return false;
        staging=texture;
        stagingSize=size;
        return true;
    }

    bool CopyRegion(nint texture,Rectangle area,Frame f)
    {
        TextureDesc d=default;
        var describe=(delegate* unmanaged[Stdcall]<nint,TextureDesc*,void>)Slot(texture,10);
        describe(texture,&d);
        if(d.Format!=Bgra8||d.Width!=desktop.Width||d.Height!=desktop.Height||
           d.SampleCount!=1||d.MipLevels!=1||d.ArraySize!=1)return false;
        var source=new Box{
            Left=(uint)(area.Left-desktop.Left),Top=(uint)(area.Top-desktop.Top),
            Right=(uint)(area.Right-desktop.Left),Bottom=(uint)(area.Bottom-desktop.Top),Back=1
        };
        // CopySubresourceRegion is void; validate bounds and format before issuing it.
        if(source.Right>d.Width||source.Bottom>d.Height||source.Right<=source.Left||
           source.Bottom<=source.Top||!EnsureStaging(area.Size))return false;
        var copy=(delegate* unmanaged[Stdcall]<nint,nint,uint,uint,uint,uint,nint,uint,Box*,void>)Slot(context,46);
        copy(context,staging,0,0,0,0,texture,0,&source);

        // Map with flags=0 synchronizes this one GPU copy, without delaying
        // the result until the next UI tick. No extra Flush or v-sync wait.
        Mapped mapped=default;
        var map=(delegate* unmanaged[Stdcall]<nint,nint,uint,uint,uint,Mapped*,int>)Slot(context,14);
        if(map(context,staging,0,MapRead,0,&mapped)!=0)return false;
        try{
            int bytes=area.Width*4;
            if(mapped.Data==null||mapped.RowPitch<bytes||mapped.RowPitch>int.MaxValue/area.Height)return false;
            fixed(int* pixels=f.Pixels){
                if(mapped.RowPitch==bytes){
                    int total=bytes*area.Height;
                    Buffer.MemoryCopy(mapped.Data,pixels,total,total);
                }else{
                    for(int y=0;y<area.Height;y++)
                        Buffer.MemoryCopy(mapped.Data+y*(int)mapped.RowPitch,pixels+y*area.Width,bytes,bytes);
                }
            }
            return true;
        }finally{
            var unmap=(delegate* unmanaged[Stdcall]<nint,nint,uint,void>)Slot(context,15);
            unmap(context,staging,0);
        }
    }

    int Acquire(Rectangle area,Frame f,out long stamp,uint wait,out bool timedOut)
    {
        stamp=0;
        timedOut=false;
        FrameInfo info=default;
        nint resource=0,texture=0;
        var acquire=(delegate* unmanaged[Stdcall]<nint,uint,FrameInfo*,nint*,int>)Slot(duplication,8);
        int hr=acquire(duplication,wait,&info,&resource);
        if(hr!=0){
            Drop(ref resource);
            timedOut=hr==WaitTimeout;
            return timedOut?0:-1;
        }
        int result=-1;
        int released=0;
        try{
            if(info.LastPresentTime==0)result=0; // mouse-only notification
            else if(info.LastPresentTime>0&&resource!=0){
                texture=Query(resource,Texture2D);
                if(texture!=0&&CopyRegion(texture,area,f))result=1;
            }
        }finally{
            Drop(ref texture);
            Drop(ref resource);
            var releaseFrame=(delegate* unmanaged[Stdcall]<nint,int>)Slot(duplication,14);
            released=releaseFrame(duplication);
        }
        if(released!=0)return -1;
        if(result==1)stamp=info.LastPresentTime;
        return result;
    }

    // 1: a fresh CPU-readable frame, stamp in QueryPerformanceCounter ticks.
    // 0: no desktop update; f is untouched, including on the very first poll.
    // -1: discard the result and fall back to GDI for this target.
    internal int Read(Rectangle area,Frame f,out long stamp,uint wait)
    {
        stamp=0;
        LastTimedOut=false;
        int result=-1;
        bool timedOut=false;
        try{
            if(disposed||f==null||area.Width is <=0 or >16384||area.Height is <=0 or >16384||
               area.X>int.MaxValue-area.Width||area.Y>int.MaxValue-area.Height||
               area.Width*area.Height>MaxPixels||area.Width!=f.W||area.Height!=f.H||
               f.Pixels.Length<area.Width*area.Height)return -1;
            if(duplication==0&&!Initialize(area))return -1;
            if(!desktop.Contains(area))return -1;
            result=Acquire(area,f,out stamp,Math.Min(DesktopReader.CameraWaitMs,wait),out timedOut);
            return result;
        }catch(Exception){
            timedOut=false;
            return -1;
        }finally{
            if(result<0){stamp=0;timedOut=false;Reset();}
            LastTimedOut=result==0&&timedOut;
            GC.KeepAlive(this);
        }
    }

    void Reset()
    {
        Drop(ref staging);
        Drop(ref duplication);
        Drop(ref context);
        Drop(ref device);
        stagingSize=default;
        desktop=default;
        LastTimedOut=false;
    }
    public void Dispose()
    {
        disposed=true;
        Reset();
        GC.SuppressFinalize(this);
    }
    ~LatestDesktop()=>Reset();
}
