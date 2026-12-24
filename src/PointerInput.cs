using System.Runtime.InteropServices;

namespace LocalLens;

// Low-level mouse observation for two features that cannot rely on the
// click-through overlay receiving input:
//   * wheel deltas, to follow page scrolling with the learned per-page
//     sensitivity and to avoid OCR contention while the user scrolls;
//   * Alt + drag selection of translated labels (swallowing that gesture so the
//     underlying app selects neither its original text nor its own drag target).
// Callbacks run on the UI thread that installed the hook (the WinForms message
// loop); they must stay short and only update state / post work.
internal sealed class PointerHook : IDisposable
{
    const int WH_MOUSE_LL = 14;
    const int WM_MOUSEMOVE = 0x0200;
    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_LBUTTONUP = 0x0202;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_RBUTTONUP = 0x0205;
    const int WM_MOUSEWHEEL = 0x020A;
    const int VK_LBUTTON = 0x01;
    const int VK_MENU = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? lpModuleName);

    readonly LowLevelMouseProc _proc;
    IntPtr _hook;
    bool _disposed;

    public Func<Point, int, bool>? Wheel { get; set; }
    public Func<Point, bool>? LeftDown { get; set; }
    public Func<Point, bool>? LeftUp { get; set; }
    public Func<Point, bool>? RightDown { get; set; }
    public Func<Point, bool>? RightUp { get; set; }
    public Func<Point, bool>? MouseMove { get; set; }
    public bool Installed => _hook != IntPtr.Zero;

    public PointerHook()
    {
        _proc = HookProc;
        try
        {
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        }
        catch { _hook = IntPtr.Zero; }
    }

    public static bool AltDown => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
    public static bool LeftButtonDown => (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

    IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var pt = new Point(info.pt.X, info.pt.Y);
            int msg = wParam.ToInt32();
            try
            {
                switch (msg)
                {
                    case WM_MOUSEMOVE:
                        if (MouseMove != null && MouseMove(pt)) return (IntPtr)1;
                        break;
                    case WM_LBUTTONDOWN:
                        if (LeftDown != null && LeftDown(pt)) return (IntPtr)1;
                        break;
                    case WM_LBUTTONUP:
                        if (LeftUp != null && LeftUp(pt)) return (IntPtr)1;
                        break;
                    case WM_RBUTTONDOWN:
                        if (RightDown != null && RightDown(pt)) return (IntPtr)1;
                        break;
                    case WM_RBUTTONUP:
                        if (RightUp != null && RightUp(pt)) return (IntPtr)1;
                        break;
                    case WM_MOUSEWHEEL:
                        int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                        if (Wheel != null && Wheel(pt, delta)) return (IntPtr)1;
                        break;
                }
            }
            catch { /* never break the system hook chain */ }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_hook); } catch { }
            _hook = IntPtr.Zero;
        }
    }
}
