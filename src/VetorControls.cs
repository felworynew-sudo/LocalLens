using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LocalLens;

// Shared VETOR-style controls. Every card, row, select, button and list item is
// a true capsule (fully round ends), all interface text uses the bundled Vetor
// Variable face, and icons are drawn with vector primitives instead of Unicode
// symbol glyphs.

internal static class UiDraw
{
    public static GraphicsPath Capsule(RectangleF r) => Brand.CreateCapsulePath(r);

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return path;
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillCapsule(Graphics g, RectangleF r, Color fill, Color? border = null, float borderWidth = 1f)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var path = Capsule(r);
            using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
            if (border is Color b && b.A > 0)
            {
                using var pen = new Pen(b, borderWidth);
                g.DrawPath(pen, path);
            }
        }
        finally { g.Restore(state); }
    }
}

internal sealed class CapsulePanel : Panel
{
    Color _fillColor = Brand.Surface;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor
    {
        get => _fillColor;
        set { _fillColor = value; BackColor = value; Invalidate(); }
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Brand.Line;

    public CapsulePanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Brand.Surface;
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (Width > 2 && Height > 2)
        {
            using var path = UiDraw.Capsule(new RectangleF(0, 0, Width, Height));
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Brand.Plum);
        UiDraw.FillCapsule(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), FillColor, BorderColor, 1f);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { /* custom paint */ }
}

internal sealed class BrandPlate : Control
{
    bool _active;
    public BrandPlate()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.None;
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; Invalidate(); }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Brand.Plum);
        Brand.DrawMark(e.Graphics, new RectangleF(0, 0, Width, Height), _active);
    }
}

internal sealed class ArrowGlyph : Control
{
    public ArrowGlyph()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.None;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Brand.Plum);
        float t = Math.Max(2f, Height * 0.065f);
        var area = new RectangleF(Width * 0.08f, Height * 0.20f, Width * 0.84f, Height * 0.60f);
        Brand.DrawArrow(e.Graphics, area, Brand.Acid, t);
    }
}

internal enum RequirementState { Installed, Missing, Unavailable }

internal sealed class RequirementMark : Control
{
    RequirementState _state = RequirementState.Missing;
    public RequirementMark()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.None;
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RequirementState State
    {
        get => _state;
        set { if (_state == value) return; _state = value; Invalidate(); }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.SurfaceQuiet);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = Math.Min(Width, Height) * 0.66f;
        float x = (Width - d) / 2f, y = (Height - d) / 2f;
        float stroke = Math.Max(1.5f, d * 0.105f);
        switch (_state)
        {
            case RequirementState.Installed:
                using (var fill = new SolidBrush(Brand.Acid)) g.FillEllipse(fill, x, y, d, d);
                using (var dot = new SolidBrush(Brand.Plum)) g.FillEllipse(dot, x + d * 0.34f, y + d * 0.34f, d * 0.32f, d * 0.32f);
                break;
            case RequirementState.Unavailable:
                using (var pen = new Pen(Brand.Danger, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawEllipse(pen, x, y, d, d);
                    float pad = d * 0.25f;
                    g.DrawLine(pen, x + pad, y + pad, x + d - pad, y + d - pad);
                }
                break;
            default:
                using (var pen = new Pen(Brand.Muted, stroke)) g.DrawEllipse(pen, x, y, d, d);
                break;
        }
    }
}

internal enum StatusTone { Neutral, Active, Error }

internal sealed class StatusBadge : Control
{
    StatusTone _tone = StatusTone.Neutral;
    bool _hasTone;
    public StatusBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
    }
    public string StatusText { get; private set; } = "";
    public StatusTone Tone => _tone;
    public bool SetStatus(string text, StatusTone tone)
    {
        bool changed = StatusText != text;
        bool toneChanged = !_hasTone || _tone != tone;
        if (!changed && !toneChanged) return false;
        StatusText = text;
        _hasTone = true;
        _tone = tone;
        Text = text;
        AccessibleName = "Состояние: " + text;
        UpdateRegion();
        Invalidate();
        return changed;
    }
    public void NotifyChanged()
    {
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
    }
    protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateRegion(); }
    void UpdateRegion()
    {
        if (Width <= 2 || Height <= 2) return;
        using var path = UiDraw.Capsule(new RectangleF(0, 0, Width, Height));
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.Surface);
        Color fill = _tone switch
        {
            StatusTone.Active => Brand.Acid,
            StatusTone.Error => Color.FromArgb(0x5A, 0x1D, 0x36),
            _ => Brand.SurfaceQuiet
        };
        Color ink = _tone switch
        {
            StatusTone.Active => Brand.Plum,
            StatusTone.Error => Brand.Danger,
            _ => Brand.Milk
        };
        UiDraw.FillCapsule(g, new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), fill, Color.Transparent);
        TextRenderer.DrawText(g, StatusText, Font, ClientRectangle, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class VetorButton : Button
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Brand.Acid;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color HoverColor { get; set; } = Brand.AcidSoft;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TextColor { get; set; } = Brand.Plum;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.Transparent;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DisabledFillColor { get; set; } = Brand.SurfaceQuiet;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DisabledTextColor { get; set; } = Brand.Muted;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float BorderWidth { get; set; } = 1f;
    bool _hover, _down;

    public VetorButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        BackColor = Color.Transparent;
        ForeColor = Brand.Milk;
        UseMnemonic = false;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
    }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { _down = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { _down = false; Invalidate(); base.OnMouseUp(mevent); }
    protected override void OnEnabledChanged(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.Plum);
        Color fill = !Enabled ? DisabledFillColor
            : _down ? ControlPaint.Dark(HoverColor, 0.08f)
            : _hover ? HoverColor : FillColor;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        Color border = Enabled ? BorderColor : Brand.Line;
        UiDraw.FillCapsule(g, r, fill, border, BorderWidth);
        Color ink = Enabled ? TextColor : DisabledTextColor;
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        var textRect = new Rectangle(Padding.Left + 4, 0, Math.Max(0, Width - Padding.Horizontal - 8), Height);
        TextRenderer.DrawText(g, Text, Font, textRect, ink, flags);
        if (Focused && ShowFocusCues)
        {
            var focus = RectangleF.Inflate(r, -4f, -4f);
            using var path = UiDraw.Capsule(focus);
            using var pen = new Pen(Color.FromArgb(170, Brand.Milk), 1f) { DashStyle = DashStyle.Dot };
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawPath(pen, path);
        }
    }
}

internal sealed class VetorSwitch : Control
{
    bool _checked;
    public event EventHandler? CheckedChanged;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
    }
    public VetorSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.CheckButton;
    }
    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter) { Checked = !Checked; e.Handled = true; }
        base.OnKeyDown(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float h = Height, w = Width;
        var track = new RectangleF(0.5f, 0.5f, w - 1f, h - 1f);
        UiDraw.FillCapsule(g, track, _checked ? Brand.Acid : Brand.SurfaceQuiet, _checked ? Brand.Acid : Brand.LineStrong, 1f);
        float knob = h - 6f;
        float kx = _checked ? w - knob - 3f : 3f;
        using (var knobBrush = new SolidBrush(_checked ? Brand.Plum : Brand.Muted))
            g.FillEllipse(knobBrush, kx, 3f, knob, knob);
        if (Focused && ShowFocusCues)
        {
            var focus = RectangleF.Inflate(track, -3f, -3f);
            using var path = UiDraw.Capsule(focus);
            using var pen = new Pen(Color.FromArgb(180, Brand.Milk), 1f) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, path);
        }
    }
}

internal sealed class VetorProgress : Control
{
    double _value;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 1); Invalidate(); }
    }
    public VetorProgress()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.Plum);
        if (Width < 4 || Height < 2) return;
        var track = new RectangleF(0, 0, Width, Height);
        UiDraw.FillCapsule(g, track, Brand.Deep, null);
        double w = Math.Max(0, (Width - 2) * _value);
        if (w >= 1)
            UiDraw.FillCapsule(g, new RectangleF(1, 1, (float)w, Height - 2), Brand.Acid, null);
    }
}

// Dropdown with an organic opening: the popup forms a stack of capsule rows, fades
// and slides in with an ease-out curve, keeps a smooth hover highlight and closes
// with a short fade. Keyboard, wheel and outside-click deactivation all supported.
internal sealed class VetorSelect : Control
{
    public sealed record Option(string Code, string Label);

    public const int ItemHeightLogical = 28;
    public const int ItemGapLogical = 2;
    public const int PadLogical = 6;
    public const int VisibleItemsMax = 8;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color IdleColor { get; set; } = Brand.Surface;
    readonly List<Option> _options = new();
    int _selected = -1;
    bool _hover, _open;
    Popup? _popup;
    public event EventHandler? SelectionChanged;

    public string SelectedCode => _selected >= 0 && _selected < _options.Count ? _options[_selected].Code : "";
    public string SelectedLabel => _selected >= 0 && _selected < _options.Count ? _options[_selected].Label : "";
    public int SelectedIndex => _selected;
    public bool IsOpen => _open;

    public VetorSelect()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.ComboBox;
    }

    public void SetItems(IEnumerable<Option> options, string selectedCode)
    {
        ClosePopup(immediate: true);
        _options.Clear();
        _options.AddRange(options);
        _selected = _options.FindIndex(o => string.Equals(o.Code, selectedCode, StringComparison.OrdinalIgnoreCase));
        if (_selected < 0 && _options.Count > 0) _selected = 0;
        Invalidate();
    }

    public void SelectCode(string code)
    {
        int index = _options.FindIndex(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index != _selected) { _selected = index; Invalidate(); }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left) OpenPopup();
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter or Keys.Down)
        {
            OpenPopup();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { if (!Enabled) ClosePopup(true); Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Brand.Plum);
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        Color fill = !Enabled ? Brand.SurfaceQuiet : _open || _hover ? Brand.Violet : IdleColor;
        Color border = !Enabled ? Brand.Line : Focused || _open ? Brand.Acid : Brand.LineStrong;
        UiDraw.FillCapsule(g, r, fill, border, Focused || _open ? 1.5f : 1f);
        float scale = DeviceDpi / 96f;
        int padLeft = (int)Math.Round(18 * scale);
        int rightPad = (int)Math.Round(40 * scale);
        var textRect = new Rectangle(padLeft, 0, Math.Max(0, Width - padLeft - rightPad), Height);
        TextRenderer.DrawText(g, SelectedLabel, Font, textRect, Enabled ? Brand.Milk : Brand.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = Width - 20f * scale, cy = Height / 2f;
        float w = 5f * scale, h = 3.2f * scale;
        using var chevron = new Pen(Enabled ? Brand.Acid : Brand.Muted, Math.Max(1.6f, 1.8f * scale))
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
        };
        if (_open)
            g.DrawLines(chevron, new[] { new PointF(cx - w, cy + h * 0.8f), new PointF(cx, cy - h * 0.8f), new PointF(cx + w, cy + h * 0.8f) });
        else
            g.DrawLines(chevron, new[] { new PointF(cx - w, cy - h * 0.8f), new PointF(cx, cy + h * 0.8f), new PointF(cx + w, cy - h * 0.8f) });
    }

    public bool OpenForTest() { OpenPopup(); return _open; }
    public void CloseAnimatedForTest() => ClosePopup(immediate: false);

    void OpenPopup()
    {
        if (!Enabled || _options.Count == 0) return;
        ClosePopup(immediate: true);
        if (_options.Count == 0) return;

        float scale = DeviceDpi / 96f;
        var popup = new Popup(_options, _selected, Width, scale, DeviceDpi) { Font = Font };
        popup.Chosen += index =>
        {
            if (index >= 0 && index < _options.Count && index != _selected)
            {
                _selected = index;
                Invalidate();
                AccessibleName = AccessibleName;
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        popup.Dismissed += () =>
        {
            _open = false;
            if (ReferenceEquals(_popup, popup)) _popup = null;
            Invalidate();
            if (IsHandleCreated && Enabled && Visible) Focus();
        };
        Point below = PointToScreen(new Point(0, Height + (int)Math.Round(6 * scale)));
        Rectangle work = Screen.FromControl(this).WorkingArea;
        var desired = new Point(below.X, below.Y);
        if (desired.Y + popup.Height > work.Bottom)
        {
            int above = PointToScreen(Point.Empty).Y - popup.Height - (int)Math.Round(6 * scale);
            if (above >= work.Top) desired.Y = above;
            else desired.Y = Math.Max(work.Top, work.Bottom - popup.Height);
        }
        desired.X = Math.Clamp(desired.X, work.Left, Math.Max(work.Left, work.Right - popup.Width));
        popup.Location = desired;
        _popup = popup;
        _open = true;
        Invalidate();
        popup.StartOpen();
        popup.Show();
    }

    void ClosePopup(bool immediate)
    {
        var p = _popup;
        _popup = null;
        _open = false;
        if (p != null && !p.IsDisposed)
        {
            try { if (immediate) p.Close(); else p.CloseAnimated(); } catch { }
        }
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ClosePopup(immediate: true);
        base.Dispose(disposing);
    }

    sealed class Popup : Form
    {
        readonly List<Option> _options;
        readonly float _scale;
        readonly int _itemH, _gap, _pad, _radius, _scrollW;
        readonly int _fullWidth, _fullHeight, _minHeight;
        readonly int _visibleCount;
        int _selected;
        int _hoverIndex = -1;
        int _top;
        float _hoverAnim = 1f;
        int _animHoverRow = -1;
        readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
        readonly Stopwatch _windowClock = new();
        readonly Stopwatch _hoverClock = new();
        bool _opening, _closing, _chosen;
        public event Action<int>? Chosen;
        public event Action? Dismissed;

        public Popup(List<Option> options, int selected, int controlWidth, float scale, int dpi)
        {
            _options = options;
            _selected = selected;
            _scale = scale;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = Brand.Deep;
            Padding = Padding.Empty;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _itemH = (int)Math.Round(ItemHeightLogical * scale);
            _gap = (int)Math.Round(ItemGapLogical * scale);
            _pad = (int)Math.Round(PadLogical * scale);
            _radius = (int)Math.Round(16 * scale);
            var screen = Screen.FromPoint(Cursor.Position);
            int maxVisibleByScreen = Math.Max(3, (screen.WorkingArea.Height - _pad * 2 - 20) / Math.Max(1, _itemH + _gap));
            _visibleCount = Math.Max(1, Math.Min(Math.Min(options.Count, VisibleItemsMax), maxVisibleByScreen));
            _scrollW = options.Count > _visibleCount ? (int)Math.Round(8 * scale) : 0;
            _fullWidth = Math.Max(controlWidth, (int)Math.Round(210 * scale));
            _fullHeight = _pad * 2 + _visibleCount * _itemH + (_visibleCount - 1) * _gap;
            _minHeight = _pad * 2 + _itemH;
            MinimumSize = Size.Empty;
            MaximumSize = Size.Empty;
            ClientSize = new Size(_fullWidth, _fullHeight);
            if (_selected >= 0)
            {
                _top = Math.Clamp(_selected - _visibleCount / 2, 0, Math.Max(0, options.Count - _visibleCount));
                _hoverIndex = _selected;
            }
            UpdateRegionShape();
            _timer.Tick += (_, _) => OnAnimationTick();
            Deactivate += (_, _) => { if (!_chosen && !_closing) CloseAnimated(); };
            FormClosed += (_, _) => { _timer.Stop(); _timer.Dispose(); Dismissed?.Invoke(); };
        }

        public void StartOpen()
        {
            if (IsDisposed) return;
            _opening = true;
            _closing = false;
            _windowClock.Restart();
            SetAnimatedHeight(_minHeight);
            try { Opacity = 0.04; } catch { }
            _timer.Start();
        }

        public void CloseAnimated()
        {
            if (_closing || IsDisposed) return;
            _closing = true;
            _opening = false;
            _windowClock.Restart();
            _timer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Focus();
            BestFitHover();
            if (_opening) _windowClock.Restart();
        }

        void SetAnimatedHeight(int height)
        {
            height = Math.Clamp(height, _minHeight, _fullHeight);
            if (ClientSize.Width != _fullWidth || ClientSize.Height != height)
            {
                ClientSize = new Size(_fullWidth, height);
                UpdateRegionShape();
            }
        }

        void UpdateRegionShape()
        {
            float w = Math.Max(2, ClientSize.Width), h = Math.Max(2, ClientSize.Height);
            float radius = Math.Min(_radius, h / 2f);
            using var path = UiDraw.Rounded(new RectangleF(0, 0, w, h), radius);
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }

        static float EaseOutCubic(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0, 1), 3f);

        void OnAnimationTick()
        {
            if (IsDisposed) return;
            bool keep = false;
            if (_opening)
            {
                float p = (float)Math.Clamp(_windowClock.Elapsed.TotalMilliseconds / 210.0, 0, 1);
                float e = EaseOutCubic(p);
                int h = _minHeight + (int)Math.Round((_fullHeight - _minHeight) * e);
                SetAnimatedHeight(h);
                try { Opacity = Math.Min(1f, 0.08f + Math.Min(1f, p * 1.45f) * 0.92f); } catch { }
                if (p < 1f) keep = true;
                else
                {
                    _opening = false;
                    SetAnimatedHeight(_fullHeight);
                    try { Opacity = 1; } catch { }
                }
            }
            if (_closing)
            {
                float p = (float)Math.Clamp(_windowClock.Elapsed.TotalMilliseconds / 150.0, 0, 1);
                float e = p * p;
                int h = _fullHeight - (int)Math.Round((_fullHeight - _minHeight) * e);
                SetAnimatedHeight(h);
                try { Opacity = Math.Max(0f, 1f - e); } catch { }
                if (p < 1f) keep = true;
                else
                {
                    _timer.Stop();
                    Close();
                    return;
                }
            }
            if (!_opening && !_closing && _hoverAnim < 1f)
            {
                float p = (float)Math.Clamp(_hoverClock.Elapsed.TotalMilliseconds / 90.0, 0, 1);
                _hoverAnim = p;
                Invalidate();
                if (p < 1f) keep = true;
            }
            if (!keep && !_opening && !_closing) _timer.Stop();
        }

        void BeginHoverAnimation()
        {
            _hoverAnim = 0f;
            _hoverClock.Restart();
            Invalidate();
            _timer.Start();
        }

        RectangleF RowRect(int slot)
            => new(_pad, _pad + slot * (_itemH + _gap), _fullWidth - _pad * 2 - _scrollW, _itemH);

        int SlotAt(Point client)
        {
            if (client.Y < _pad || client.X < _pad || client.X >= _fullWidth - _pad - _scrollW) return -1;
            int slot = (client.Y - _pad) / Math.Max(1, _itemH + _gap);
            if (slot < 0 || slot >= _visibleCount) return -1;
            var row = RowRect(slot);
            return row.Contains(client) ? slot : -1;
        }

        int IndexAt(Point client)
        {
            int slot = SlotAt(client);
            if (slot < 0) return -1;
            int index = _top + slot;
            return index >= 0 && index < _options.Count ? index : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = IndexAt(e.Location);
            if (index != _hoverIndex)
            {
                _hoverIndex = index;
                if (index >= 0) { _animHoverRow = index; BeginHoverAnimation(); }
                else { _animHoverRow = -1; Invalidate(); }
            }
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex >= 0) { _hoverIndex = -1; _animHoverRow = -1; Invalidate(); }
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                int index = IndexAt(e.Location);
                if (index >= 0) Choose(index);
            }
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_closing) return;
            int maxTop = Math.Max(0, _options.Count - _visibleCount);
            if (maxTop == 0) return;
            int step = e.Delta > 0 ? -2 : 2;
            int next = Math.Clamp(_top + step, 0, maxTop);
            if (next != _top)
            {
                _top = next;
                if (_hoverIndex >= 0) _hoverIndex = Math.Clamp(_hoverIndex, _top, _top + _visibleCount - 1);
                Invalidate();
            }
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_closing) { e.Handled = true; return; }
            int maxTop = Math.Max(0, _options.Count - _visibleCount);
            if (e.KeyCode == Keys.Escape) { e.Handled = true; CloseAnimated(); return; }
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                if (_hoverIndex >= 0) Choose(_hoverIndex);
                return;
            }
            if (e.KeyCode == Keys.Home)
            {
                _hoverIndex = 0;
                _top = 0;
                BeginHoverAnimation();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.End)
            {
                _hoverIndex = _options.Count - 1;
                _top = maxTop;
                BeginHoverAnimation();
                e.Handled = true;
                return;
            }
            int step = 0;
            if (e.KeyCode == Keys.Down) step = 1;
            else if (e.KeyCode == Keys.Up) step = -1;
            else if (e.KeyCode == Keys.PageDown) step = _visibleCount;
            else if (e.KeyCode == Keys.PageUp) step = -_visibleCount;
            if (step != 0)
            {
                int start = _hoverIndex >= 0 ? _hoverIndex : _top;
                int next = Math.Clamp(start + step, 0, _options.Count - 1);
                _hoverIndex = next;
                if (_hoverIndex < _top) _top = _hoverIndex;
                else if (_hoverIndex >= _top + _visibleCount) _top = _hoverIndex - _visibleCount + 1;
                _top = Math.Clamp(_top, 0, maxTop);
                BeginHoverAnimation();
                e.Handled = true;
            }
        }

        void BestFitHover()
        {
            if (_hoverIndex < 0 && _selected >= 0) _hoverIndex = _selected;
        }

        void Choose(int index)
        {
            if (_chosen || _closing || index < 0 || index >= _options.Count) return;
            _chosen = true;
            _selected = index;
            Chosen?.Invoke(index);
            Invalidate();
            _hoverAnim = 1f;
            _hoverClock.Restart();
            _windowClock.Restart();
            var settle = new System.Windows.Forms.Timer { Interval = 55 };
            settle.Tick += (_, _) =>
            {
                settle.Stop(); settle.Dispose();
                if (!IsDisposed) CloseAnimated();
            };
            settle.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Brand.Deep);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int width = _fullWidth, height = ClientSize.Height;
            float radius = Math.Min(_radius, height / 2f);
            var plate = new RectangleF(0.5f, 0.5f, width - 1f, height - 1f);
            using (var platePath = UiDraw.Rounded(plate, radius))
            using (var plateBrush = new SolidBrush(Brand.Deep))
            using (var border = new Pen(Brand.LineStrong, 1f))
            {
                g.FillPath(plateBrush, platePath);
                g.DrawPath(border, platePath);
            }
            var clip = g.Save();
            try
            {
                using (var platePath = UiDraw.Rounded(new RectangleF(1, 1, width - 2, height - 2), Math.Max(1f, radius - 1f)))
                    g.SetClip(platePath, CombineMode.Intersect);
                for (int slot = 0; slot < _visibleCount; slot++)
                {
                    int index = _top + slot;
                    if (index < 0 || index >= _options.Count) continue;
                    var row = RowRect(slot);
                    if (row.Top >= height) break;
                    bool selected = index == _selected;
                    bool hovered = index == _hoverIndex;
                    Color fill = selected ? Brand.Acid : Brand.Surface;
                    Color ink = selected ? Brand.Plum : Brand.Milk;
                    if (hovered && !selected)
                    {
                        float a = _animHoverRow == index ? _hoverAnim : 1f;
                        fill = Blend(Brand.Surface, Brand.Violet, Math.Clamp(a, 0, 1) * 0.92f);
                    }
                    else if (hovered && selected && _animHoverRow == index && _hoverAnim < 1f)
                    {
                        fill = Blend(Brand.Acid, Brand.AcidSoft, _hoverAnim);
                    }
                    UiDraw.FillCapsule(g, row, fill, selected ? Brand.Acid : Brand.Line, 1f);
                    int textPad = (int)Math.Round(12 * _scale);
                    var tr = new Rectangle((int)row.X + textPad, (int)row.Y, (int)Math.Max(0, row.Width - textPad - (int)(10 * _scale)), (int)row.Height);
                    TextRenderer.DrawText(g, _options[index].Label, Font ?? SystemFonts.MessageBoxFont, tr, ink,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                if (_options.Count > _visibleCount)
                {
                    float trackW = Math.Max(2f, 2.4f * _scale);
                    float trackX = width - _pad - _scrollW + Math.Max(1f, _scrollW * 0.35f);
                    float trackTop = _pad + 3 * _scale, trackBottom = Math.Max(trackTop + 8 * _scale, height - _pad - 3 * _scale);
                    float fullTrackTop = _pad + 3 * _scale;
                    float fullTrackBottom = _fullHeight - _pad - 3 * _scale;
                    float thumbH = Math.Max(14 * _scale, (fullTrackBottom - fullTrackTop) * _visibleCount / _options.Count);
                    int maxTop = _options.Count - _visibleCount;
                    float t = maxTop <= 0 ? 0 : (float)_top / maxTop;
                    float thumbY = fullTrackTop + (fullTrackBottom - fullTrackTop - thumbH) * t;
                    if (thumbY < trackBottom)
                    {
                        using var brush = new SolidBrush(Color.FromArgb(150, Brand.Acid));
                        g.FillPath(brush, UiDraw.Capsule(new RectangleF(trackX - trackW, thumbY, trackW * 2f, thumbH)));
                    }
                }
            }
            finally { g.Restore(clip); }
        }

        static Color Blend(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { try { _timer.Stop(); _timer.Dispose(); } catch { } }
            base.Dispose(disposing);
        }
    }
}