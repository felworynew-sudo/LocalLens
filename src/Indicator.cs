using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LocalLens;

internal enum IndicatorState { Hidden, Active, Scanning, Translating, Error }

// Small always-on-top, click-through capsule in the corner of the screen that
// shows whether LocalLens is active and what it is doing (steady acid dot when
// active, pulsing when scanning/translating, red on a language issue/error).
// It is excluded from screen capture so it never appears in translated scenes
// or leaks into the captured frame.
internal sealed class StatusIndicator : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint flags);
    const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const int WLogical = 168, HLogical = 36;

    readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
    readonly Stopwatch _pulse = new();
    readonly List<Font> _fonts = new();
    IndicatorState _state = IndicatorState.Hidden;
    float _scale = 1f;
    Font _fontBrand = null!, _fontState = null!;

    public StatusIndicator()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Brand.Deep;
        DoubleBuffered = true;
        Padding = Padding.Empty;
        Opacity = 0.95;
        AccessibleRole = AccessibleRole.StatusBar;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        _timer.Tick += (_, _) =>
        {
            if (IsDisposed) return;
            if (_state is IndicatorState.Scanning or IndicatorState.Translating) Invalidate();
            else _timer.Stop();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    int P(float logical) => Math.Max(1, (int)Math.Round(logical * _scale));

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { SetWindowDisplayAffinity(Handle, 0x11); } catch { }
        _scale = Math.Clamp(DeviceDpi / 96f, 1f, 3f);
        BuildFonts();
        Size = new Size(P(WLogical), P(HLogical));
        ApplyRegion();
        Position();
    }

    void BuildFonts()
    {
        foreach (var f in _fonts) f.Dispose();
        _fonts.Clear();
        _fontBrand = Brand.UiFontPx(11.5f);
        _fontState = Brand.UiFontPx(9.5f);
        _fonts.Add(_fontBrand);
        _fonts.Add(_fontState);
    }

    void ApplyRegion()
    {
        if (Width < 2 || Height < 2) return;
        using var path = UiDraw.Capsule(new RectangleF(0, 0, Width, Height));
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    void Position()
    {
        var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int x = work.Right - Width - P(14);
        int y = work.Bottom - Height - P(14);
        Location = new Point(x, y);
    }

    public IndicatorState State => _state;

    public void SetState(IndicatorState state)
    {
        if (IsDisposed) return;
        if (state == IndicatorState.Hidden)
        {
            if (_state == IndicatorState.Hidden && !Visible) return;
            _state = IndicatorState.Hidden;
            _timer.Stop();
            if (Visible) Hide();
            return;
        }
        bool changed = _state != state || !Visible;
        if (!changed) return;
        _state = state;
        if (!Visible)
        {
            Position();
            Show();
            Layer.SetWindowPosPublic(Handle, new IntPtr(-1), Left, Top, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
        }
        else Position();
        if (state is IndicatorState.Scanning or IndicatorState.Translating)
        {
            if (!_timer.Enabled) { _pulse.Restart(); _timer.Start(); }
        }
        else
        {
            _timer.Stop();
            _pulse.Reset();
        }
        AccessibleName = "LocalLens: " + StateText(state);
        Invalidate();
    }

    public static string StateText(IndicatorState state) => state switch
    {
        IndicatorState.Active => "включён",
        IndicatorState.Scanning => "поиск…",
        IndicatorState.Translating => "перевод…",
        IndicatorState.Error => "ошибка",
        _ => ""
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Brand.Deep);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        bool animated = _state is IndicatorState.Scanning or IndicatorState.Translating;
        bool error = _state == IndicatorState.Error;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        Color border = error ? Color.FromArgb(190, Brand.Danger)
            : animated ? Color.FromArgb(205, Brand.Acid)
            : Brand.LineStrong;
        UiDraw.FillCapsule(g, r, Brand.Deep, border, 1.25f);

        float dot = P(8f);
        float dx = P(15f);
        float dy = (Height - dot) / 2f;
        float pulse = 1f;
        if (animated)
        {
            double t = _pulse.Elapsed.TotalSeconds;
            pulse = 0.55f + 0.45f * (0.5f + 0.5f * (float)Math.Sin(t * Math.PI * 2 * 0.9));
            if (pulse > 0.72f)
            {
                using var halo = new SolidBrush(Color.FromArgb((int)(70 * pulse), Brand.Acid));
                g.FillEllipse(halo, dx - P(3.5f), dy - P(3.5f), dot + P(7f), dot + P(7f));
            }
        }
        Color dotColor = error ? Brand.Danger
            : animated ? Color.FromArgb((int)(110 + 145 * pulse), Brand.Acid)
            : Brand.Acid;
        using (var brush = new SolidBrush(dotColor)) g.FillEllipse(brush, dx, dy, dot, dot);

        int textX = (int)(dx + dot + P(8f));
        int brandW = P(72);
        TextRenderer.DrawText(g, "LocalLens", _fontBrand, new Rectangle(textX, 0, brandW, Height), Brand.Milk,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        string state = StateText(_state);
        if (state.Length > 0)
        {
            var size = TextRenderer.MeasureText(g, state, _fontState, new Size(P(80), Height),
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int sx = Width - P(14) - size.Width;
            Color ink = error ? Brand.Danger : animated ? Brand.Acid : Brand.Muted;
            TextRenderer.DrawText(g, state, _fontState, new Rectangle(sx, 0, size.Width, Height), ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
            foreach (var f in _fonts) f.Dispose();
            _fonts.Clear();
        }
        base.Dispose(disposing);
    }
}
