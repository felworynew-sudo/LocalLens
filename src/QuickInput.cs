using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace LocalLens;

// Orchestrates quick translation triggered by the user:
//   * selecting text in another app shows a floating LENS logo above it;
//     clicking the logo opens a dialog with source + OpenCode Go translation;
//   * right-click on an image (detected through UIA Image element hover cache)
//     opens a translated-image + mirrored-text-layout window.
// Only explicit gestures trigger network requests; nothing runs in the background.
internal sealed class QuickController : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT point);

    const byte VK_CONTROL = 0x11;
    const byte VK_MENU = 0x12;
    const byte VK_C = 0x43;
    const uint KEYUP = 0x0002;

    readonly Func<Action, bool> _post;
    readonly Func<bool> _active;
    readonly Func<string> _defaultTarget;
    readonly Action _openSettings;
    readonly Action _hideOverlay;
    readonly IntPtr _overlayHandle;
    readonly System.Windows.Forms.Timer _logoTimer = new() { Interval = 6000 };
    readonly QuickLogoForm _logo = new();
    readonly int _ownerPid = Environment.ProcessId;

    bool _disposed;
    string _logoText = "";
    Rectangle _logoAnchor;

    // Left-button selection gesture tracking.
    bool _down;
    bool _ownDown;
    Point _downPoint;
    long _maxDragSq;
    long _lastDownTicks;
    Point _lastDownPoint;
    bool _doubleClickDown;
    int _probeSeq;

    // Image hover cache (UIA probe on background thread, throttled).
    bool _imgProbeInFlight;
    long _lastImgProbeAt;
    Point _lastImgProbePoint;
    Point _imgCachePoint;
    Rectangle _imgCacheRect;
    long _imgCacheAt;
    bool _rightSwallow;

    QuickTranslateForm? _textWindow;
    ImageTranslateForm? _imageWindow;

    public QuickController(Func<Action, bool> post, Func<bool> active, Func<string> defaultTarget,
        Action openSettings, Action hideOverlay, IntPtr overlayHandle)
    {
        _post = post;
        _active = active;
        _defaultTarget = defaultTarget;
        _openSettings = openSettings;
        _hideOverlay = hideOverlay;
        _overlayHandle = overlayHandle;
        _logo.Clicked += OnLogoClicked;
        try { _ = _logo.Handle; } catch { }
        _logoTimer.Tick += (_, _) => HideLogo();
        QuickSettings.Changed += OnQuickSettingsChanged;
        Diag.Event("pointer_init", ("hook", true));
    }

    void OnQuickSettingsChanged()
    {
        if (_disposed) return;
        if (!QuickSettings.Current.Enabled) HideLogo();
    }

    bool QuickEnabled => QuickSettings.Current.Enabled && _active();

    public bool IsOwnPoint(Point screen)
    {
        try
        {
            var h = WindowFromPoint(new POINT { X = screen.X, Y = screen.Y });
            if (h == IntPtr.Zero || h == _overlayHandle) return false;
            GetWindowThreadProcessId(h, out uint pid);
            return pid == (uint)_ownerPid;
        }
        catch { return false; }
    }

    static bool ExternalForeground()
    {
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            GetWindowThreadProcessId(h, out uint pid);
            return pid != 0 && pid != (uint)Environment.ProcessId;
        }
        catch { return false; }
    }

    static long DistSq(Point a, Point b)
    {
        long dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    // ----- Left button selection gesture -----------------------------------
    public void OnLeftDown(Point screen, bool own)
    {
        if (_disposed) return;
        _down = true;
        _ownDown = own;
        _downPoint = screen;
        _maxDragSq = 0;
        _doubleClickDown = false;
        if (own || !QuickEnabled) { _down = false; return; }
        HideLogo();
        long now = Environment.TickCount64;
        if (now - _lastDownTicks <= 460 && DistSq(screen, _lastDownPoint) <= 25)
            _doubleClickDown = true;
        _lastDownTicks = now;
        _lastDownPoint = screen;
    }

    public void OnAppReset()
    {
        CancelLeftGesture();
        _probeSeq++;
        _rightSwallow = false;
        HideLogo();
    }

    public void CancelLeftGesture()
    {
        _down = false;
        _doubleClickDown = false;
        _probeSeq++;
    }

    public void OnMove(Point screen)
    {
        if (_disposed) return;
        if (_down && !_ownDown)
        {
            long d = DistSq(screen, _downPoint);
            if (d > _maxDragSq) _maxDragSq = d;
        }
        if (!_down && QuickEnabled)
            MaybeProbeImage(screen);
    }

    public void OnLeftUp(Point screen)
    {
        if (_disposed || !_down) return;
        bool wasOwn = _ownDown;
        bool wasDouble = _doubleClickDown;
        long maxDrag = _maxDragSq;
        _down = false;
        _doubleClickDown = false;
        if (wasOwn || !QuickEnabled || PointerHook.AltDown) return;
        long upDist = DistSq(screen, _downPoint);
        if (upDist > _maxDragSq) maxDrag = upDist;
        bool moved = maxDrag > 36; // > ~6 px drag
        bool doubleClick = wasDouble && upDist <= 36;
        if (!moved && !doubleClick) return;
        if (IsOwnPoint(screen)) return;
        if (!ExternalForeground()) return;
        Rectangle fallback;
        if (moved)
        {
            int cx = (_downPoint.X + screen.X) / 2;
            int top = Math.Min(_downPoint.Y, screen.Y) - 8;
            fallback = new Rectangle(cx - 2, top, 4, 16);
        }
        else fallback = new Rectangle(screen.X - 2, screen.Y - 8, 4, 16);
        ScheduleSelectionProbe(screen, fallback);
    }

    void ScheduleSelectionProbe(Point screen, Rectangle fallback)
    {
        int seq = ++_probeSeq;
        _post(() => { _ = ProbeSelectionAsync(seq, fallback); });
    }

    async Task ProbeSelectionAsync(int seq, Rectangle fallback)
    {
        // Clipboard-only probe: never call UIA TextPatternRange.GetText on an
        // arbitrary app's accessibility provider from a background thread (some
        // providers crash natively with an access violation). Ctrl+C with
        // backup/restore works for every text control and stays on safe paths.
        string? copied = await CopySelectionViaClipboardAsync(seq).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(copied)) return;
        _post(() => ApplySelectionProbe(seq, fallback, copied!));
    }

    void ApplySelectionProbe(int seq, Rectangle fallback, string text)
    {
        if (_disposed || seq != _probeSeq) return;
        if (!QuickEnabled) return;
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 6000) text = text[..6000];
        _logoText = text;
        _logoAnchor = fallback;
        ShowLogo(new Point(fallback.X + fallback.Width / 2, fallback.Y + fallback.Height / 2));
    }

    static readonly HashSet<string> RestorableClipboardFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "UnicodeText", "Text", "Locale", "OEMText", "System.String",
        "HTML Format", "Rich Text Format", "Csv"
    };

    async Task<string?> CopySelectionViaClipboardAsync(int seq)
    {
        if (!ExternalForeground()) return null;
        DataObject? backup = null;
        string? backupText = null;
        bool hadAny = false;
        bool skip = false;
        try
        {
            await InvokeUi(() =>
            {
                try
                {
                    var src = Clipboard.GetDataObject();
                    if (src != null)
                    {
                        var formats = src.GetFormats(false);
                        if (formats.Length > 0)
                        {
                            foreach (string format in formats)
                            {
                                if (!RestorableClipboardFormats.Contains(format))
                                {
                                    skip = true;
                                    return true;
                                }
                            }
                            backup = new DataObject();
                            foreach (string format in formats)
                            {
                                object? data = src.GetData(format, false);
                                if (data != null)
                                {
                                    backup.SetData(format, data);
                                    hadAny = true;
                                }
                            }
                            backupText = src.GetData(DataFormats.UnicodeText, false) as string;
                        }
                    }
                }
                catch { skip = true; }
                return true;
            }).ConfigureAwait(false);
        }
        catch { return null; }
        if (skip || seq != _probeSeq || _disposed || !QuickEnabled || !ExternalForeground()) return null;
        try
        {
            // Ctrl+C to the still-focused foreground application; no window of
            // ours was activated while probing, so the selection stays live.
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event(VK_C, 0, 0, UIntPtr.Zero);
            keybd_event(VK_C, 0, KEYUP, UIntPtr.Zero);
            keybd_event(VK_CONTROL, 0, KEYUP, UIntPtr.Zero);
        }
        catch { }
        await Task.Delay(120).ConfigureAwait(false);
        string? copied = null;
        try
        {
            await InvokeUi(() =>
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string current = Clipboard.GetText();
                        if (backupText == null || !string.Equals(current, backupText, StringComparison.Ordinal))
                            copied = current;
                    }
                    if (hadAny && backup != null) Clipboard.SetDataObject(backup, true);
                    else Clipboard.Clear();
                }
                catch { }
                return true;
            }).ConfigureAwait(false);
        }
        catch { }
        if (seq != _probeSeq) return null;
        return string.IsNullOrWhiteSpace(copied) ? null : copied;
    }

    Task<T> InvokeUi<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_post(() =>
        {
            try { tcs.TrySetResult(action()); }
            catch (Exception e) { tcs.TrySetException(e); }
        }))
            tcs.TrySetCanceled();
        return tcs.Task;
    }
    // ----- Floating logo ----------------------------------------------------
    void ShowLogo(Point fallbackPoint)
    {
        if (_disposed || !QuickEnabled || string.IsNullOrEmpty(_logoText)) return;
        Rectangle rect = _logoAnchor.Width > 4 && _logoAnchor.Height > 2
            ? _logoAnchor
            : new Rectangle(fallbackPoint.X - 2, fallbackPoint.Y - 2, 4, 4);
        var work = Screen.FromPoint(new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2)).WorkingArea;
        int lw = _logo.Width > 8 ? _logo.Width : 46;
        int lh = _logo.Height > 8 ? _logo.Height : 46;
        int x = rect.Left + rect.Width / 2 - lw / 2;
        int y = rect.Top - lh - 10;
        if (y < work.Top) y = Math.Min(work.Bottom - lh, rect.Bottom + 10);
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - lw));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - lh));
        _logo.Location = new Point(x, y);
        if (!_logo.Visible) _logo.Show();
        _logo.TopMost = true;
        // WinForms' TopMost property can be a no-op when the hidden NOACTIVATE
        // tool window is shown above another window; reassert HWND_TOPMOST.
        Layer.SetWindowPosPublic(_logo.Handle, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
        _logo.BringToFront();
        _logo.Invalidate();
        _logoTimer.Stop();
        _logoTimer.Start();
        Diag.Event("quick_logo", ("len", _logoText.Length), ("x", x), ("y", y), ("w", lw), ("h", lh));
    }

    void HideLogo()
    {
        try { _logoTimer.Stop(); } catch { }
        try { if (_logo.Visible) _logo.Hide(); } catch { }
    }

    void OnLogoClicked()
    {
        if (_disposed) return;
        string text = _logoText;
        HideLogo();
        if (string.IsNullOrWhiteSpace(text)) return;
        Diag.Event("quick_logo_click", ("len", text.Length));
        string target = ValidTarget(QuickSettings.Current.Target) ?? ValidTarget(_defaultTarget()) ?? "ru";
        if (_textWindow != null && !_textWindow.IsDisposed)
        {
            try { _textWindow.Close(); _textWindow.Dispose(); } catch { }
            _textWindow = null;
        }
        var window = new QuickTranslateForm(text, target, QuickSettings.Current.Model);
        _textWindow = window;
        window.FormClosed += (_, _) => { if (ReferenceEquals(_textWindow, window)) _textWindow = null; };
        window.Show();
        window.Activate();
        window.BringToFront();
    }

    static string? ValidTarget(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var targets = LanguagePacks.Targets();
        string? hit = targets.FirstOrDefault(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
        return hit?.ToLowerInvariant();
    }

    // ----- Right click on an image -----------------------------------------
    void MaybeProbeImage(Point p)
    {
        long now = Environment.TickCount64;
        if (_imgProbeInFlight || now - _lastImgProbeAt < 120 || DistSq(p, _lastImgProbePoint) < 36) return;
        _lastImgProbeAt = now;
        _lastImgProbePoint = p;
        _imgProbeInFlight = true;
        Task.Run(() => ProbeImageAt(p)).ContinueWith(t =>
        {
            Rectangle rect = t.IsCompletedSuccessfully ? t.Result : Rectangle.Empty;
            _post(() =>
            {
                _imgProbeInFlight = false;
                if (_disposed) return;
                if (!rect.IsEmpty)
                {
                    _imgCachePoint = p;
                    _imgCacheRect = rect;
                    _imgCacheAt = Environment.TickCount64;
                }
            });
        });
    }

    static Rectangle ProbeImageAt(Point p)
    {
        try
        {
            var element = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            var direct = ImageRectAt(element, p);
            if (!direct.IsEmpty) return direct;
            for (int level = 0; level < 5 && element != null; level++)
            {
                try
                {
                    var rect = ImageRectAt(element, p);
                    if (!rect.IsEmpty) return rect;
                    if (element.Current.ControlType == ControlType.Window) break;
                }
                catch { break; }
                try { element = TreeWalker.ControlViewWalker.GetParent(element); }
                catch { break; }
            }
        }
        catch { }
        return Rectangle.Empty;
    }

    static Rectangle ImageRectAt(AutomationElement? element, Point p)
    {
        if (element == null) return Rectangle.Empty;
        try
        {
            if (element.Current.ControlType == ControlType.Image)
                return NormalizeImageRect(element.Current.BoundingRectangle, p);
            // Web images are often wrapped in a link/group element; check a
            // bounded list of direct children for the image under the cursor.
            var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
            for (int i = 0; i < 24 && child != null; i++)
            {
                try
                {
                    if (child.Current.ControlType == ControlType.Image)
                    {
                        var rect = NormalizeImageRect(child.Current.BoundingRectangle, p);
                        if (!rect.IsEmpty) return rect;
                    }
                }
                catch { }
                try { child = TreeWalker.ControlViewWalker.GetNextSibling(child); }
                catch { break; }
            }
        }
        catch { }
        return Rectangle.Empty;
    }

    static Rectangle NormalizeImageRect(System.Windows.Rect raw, Point p)
    {
        if (raw.IsEmpty || raw.Width < 24 || raw.Height < 24 || raw.Width >= 12000 || raw.Height >= 12000 ||
            double.IsNaN(raw.X) || double.IsNaN(raw.Y))
            return Rectangle.Empty;
        var rect = new Rectangle((int)Math.Round(raw.X), (int)Math.Round(raw.Y),
            (int)Math.Round(raw.Width), (int)Math.Round(raw.Height));
        rect = Rectangle.Intersect(rect, Screen.FromPoint(p).Bounds);
        return rect.Width >= 24 && rect.Height >= 24 && rect.Contains(p) ? rect : Rectangle.Empty;
    }

    public bool OnRightDown(Point screen)
    {
        if (_disposed || !QuickEnabled || PointerHook.AltDown || IsOwnPoint(screen)) return false;
        long now = Environment.TickCount64;
        if (_imgCacheRect.IsEmpty || now - _imgCacheAt > 1500 || !_imgCacheRect.Contains(screen) ||
            DistSq(screen, _imgCachePoint) > 120 * 120) return false;
        Rectangle rect = _imgCacheRect;
        _rightSwallow = true;
        HideLogo();
        _post(() => OpenImageWindow(rect));
        return true;
    }

    public bool OnRightUp(Point screen)
    {
        if (!_rightSwallow) return false;
        _rightSwallow = false;
        return true;
    }

    void OpenImageWindow(Rectangle rect)
    {
        if (_disposed) return;
        rect = Rectangle.Intersect(rect, SystemInformation.VirtualScreen);
        if (rect.Width < 24 || rect.Height < 24) return;
        try
        {
            _hideOverlay();
            var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppPArgb);
            try
            {
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
            }
            catch { bmp.Dispose(); throw; }
            if (_imageWindow != null && !_imageWindow.IsDisposed)
            {
                try { _imageWindow.Close(); _imageWindow.Dispose(); } catch { }
                _imageWindow = null;
            }
            string target = ValidTarget(QuickSettings.Current.Target) ?? ValidTarget(_defaultTarget()) ?? "ru";
            var window = new ImageTranslateForm(bmp, target, QuickSettings.Current.Model, _openSettings);
            _imageWindow = window;
            window.FormClosed += (_, _) => { if (ReferenceEquals(_imageWindow, window)) _imageWindow = null; };
            window.Show();
            window.Activate();
            window.BringToFront();
            Diag.Event("quick_image_open", ("w", rect.Width), ("h", rect.Height));
        }
        catch (Exception ex)
        {
            Diag.Event("quick_image_error", ("msg", ex.GetBaseException().Message));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _probeSeq++;
        QuickSettings.Changed -= OnQuickSettingsChanged;
        try { _logoTimer.Stop(); _logoTimer.Dispose(); } catch { }
        try { _logo.Hide(); _logo.Dispose(); } catch { }
        try { _textWindow?.Dispose(); } catch { }
        try { _imageWindow?.Dispose(); } catch { }
        _textWindow = null;
        _imageWindow = null;
    }
}
