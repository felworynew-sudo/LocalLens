using System.Runtime.InteropServices;
namespace LocalLens;

internal static class MemoryPressure
{
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus {
        internal uint Length,Load;
        internal ulong Total,Available,TotalPage,AvailablePage,Virtual,AvailableVirtual,Extended;
    }
    [DllImport("kernel32.dll")]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    internal static bool Low => Below(512);
    // Avoid competing with the foreground app and Windows OCR at startup.
    internal static bool AllowPreload => EnoughFor(1024,896);
    // A second decoding process owns its own Wasm heap. Leave headroom for
    // newly opened windows and the original model, with a separate exit threshold.
    internal static bool AllowSparseRead => !Below(128);
    internal static bool StopSparseRead => Below(72);
    // AvailablePage is the remaining system commit budget. A machine can
    // have unused RAM yet refuse another model allocation (ERROR_COMMITMENT_LIMIT).
    internal static bool AllowCareful => Offline.UseOpus?EnoughFor(1200,1408):EnoughFor(1536,896);
    internal static bool DropCareful => !EnoughFor(800,256);
    internal static bool FitsBudget(ulong ram,ulong commit,uint minRam,uint minCommit)=>
        ram>=minRam*1048576UL&&FitsCommit(commit,minCommit);
    internal static bool FitsCommit(ulong commit,uint minCommit)=>
        commit>=minCommit*1048576UL;
    // A demand-driven foreground start only needs usable commit headroom;
    // the lower RAM preload threshold must not block an already visible game.
    internal static bool AllowForegroundModel => EnoughCommit(896);
    static bool EnoughFor(uint minRam,uint minCommit){
        var m=new MemoryStatus{Length=(uint)Marshal.SizeOf<MemoryStatus>()};
        return GlobalMemoryStatusEx(ref m)&&FitsBudget(m.Available,m.AvailablePage,minRam,minCommit);
    }
    static bool EnoughCommit(uint minCommit){
        var m=new MemoryStatus{Length=(uint)Marshal.SizeOf<MemoryStatus>()};
        return GlobalMemoryStatusEx(ref m)&&FitsCommit(m.AvailablePage,minCommit);
    }
    static bool Below(uint megabytes) {
        var m=new MemoryStatus{Length=(uint)Marshal.SizeOf<MemoryStatus>()};
        return GlobalMemoryStatusEx(ref m)&&m.Available<megabytes*1024UL*1024;
    }
}
