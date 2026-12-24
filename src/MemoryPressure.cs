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
    internal static bool AllowPreload => !Below(1024);
    // A second decoding process owns its own Wasm heap. Leave headroom for
    // newly opened windows and the original model, with a separate exit threshold.
    internal static bool AllowCareful => !Below(1536);
    internal static bool DropCareful => Below(800);
    static bool Below(uint megabytes) {
        var m=new MemoryStatus{Length=(uint)Marshal.SizeOf<MemoryStatus>()};
        return GlobalMemoryStatusEx(ref m)&&m.Available<megabytes*1024UL*1024;
    }
}
