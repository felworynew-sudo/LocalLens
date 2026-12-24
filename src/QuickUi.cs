using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LocalLens;

// Shared chrome for the quick translation dialogs: borderless rounded plum
// window in the VETOR capsule style, manually laid out with the bundled Vetor
// Variable face and DPI-aware spacing.
internal abstract class VetorDialogBase : Form
{
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected float S = 1f;
    protected readonly List<Font> Fonts = new();
    bool _scaleApplied;

    protected VetorDialogBase()
    {
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = false;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Brand.Plum;
        ForeColor = Brand.Milk;
        DoubleBuffered = true;
        KeyPreview = true;
        Padding = Padding.Empty;
        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragWindow(); };
        DpiChanged += (_, _) => ApplyScale();
    }

    protected int P(float logical) => Math.Max(1, (int)Math.Round(logical * S));

    protected Font F(float logicalPx, FontStyle style = FontStyle.Regular)
    {
        var font = Brand.UiFontPx(logicalPx, style);
        Fonts.Add(font);
        return font;
    }

    protected abstract void BuildFonts();
    protected abstract void AssignFonts();
    protected abstract void Relayout();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int dark = 1;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
            int round = 2;
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        }
        catch { }
        if (!_scaleApplied || Math.Abs(DeviceDpi / 96f - S) > 0.001f) ApplyScale();
    }

    void ApplyScale()
    {
        float s = Math.Clamp(DeviceDpi / 96f, 1f, 3f);
        _scaleApplied = true;
        S = s;
        foreach (var font in Fonts) font.Dispose();
        Fonts.Clear();
        BuildFonts();
        AssignFonts();
        Relayout();
        ApplyShape();
    }

    protected void ApplyShape()
    {
        if (ClientSize.Width < 8 || ClientSize.Height < 8) return;
        using var path = RoundedRect(new RectangleF(0, 0, ClientSize.Width, ClientSize.Height), P(24));
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
        Invalidate();
    }

    protected static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Brand.Plum);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (ClientSize.Width < 4 || ClientSize.Height < 4) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundedRect(new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f), P(24));
        using var pen = new Pen(Brand.LineStrong, 1f);
        g.DrawPath(pen, path);
    }

    protected void DragWindow()
    {
        ReleaseCapture();
        SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
    }

    protected void MakeDraggable(params Control[] controls)
    {
        foreach (var c in controls)
            c.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragWindow(); };
    }

    protected static Size MeasureText(string text, Font font, int maxWidth, bool wrap)
    {
        if (string.IsNullOrEmpty(text)) text = " ";
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                    (wrap ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine);
        var s = TextRenderer.MeasureText(text, font, new Size(Math.Max(1, maxWidth), int.MaxValue), flags);
        return new Size(Math.Max(1, s.Width), Math.Max(1, s.Height));
    }

    protected static void SetBounds(Control c, int x, int y, int w, int h)
    {
        c.Location = new Point(x, y);
        c.Size = new Size(Math.Max(1, w), Math.Max(1, h));
    }

    protected static Label MakeLabel(Color back, Color fore)
    {
        return new Label
        {
            AutoSize = false,
            UseMnemonic = false,
            BackColor = back,
            ForeColor = fore,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        int x = work.Left + Math.Max(0, (work.Width - Width) / 2);
        int y = work.Top + Math.Max(0, (work.Height - Height) / 2);
        Location = new Point(x, y);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var f in Fonts) f.Dispose();
            Fonts.Clear();
        }
    }
}

// Floating LENS mark that appears above selected text. It never activates on
// show, so the selection in the foreground app stays intact until clicked.
internal sealed class QuickLogoForm : Form
{
    bool _hover;
    float _scale = 1f;
    public QuickLogoForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = false; // raised to topmost right after Show(), see QuickController.ShowLogo
        BackColor = Brand.Plum;
        DoubleBuffered = true;
        Padding = Padding.Empty;
        Size = new Size(46, 46);
        Cursor = Cursors.Hand;
        TabStop = false;
        AccessibleName = "Быстрый перевод выделенного текста";
        AccessibleDescription = "Нажмите, чтобы открыть перевод выделенного текста через OpenCode Go.";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = false; Invalidate(); };
        Click += (_, _) => Clicked?.Invoke();
    }

    public event Action? Clicked;
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return cp;
        }
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _scale = Math.Clamp(DeviceDpi / 96f, 1f, 3f);
        Size = new Size((int)Math.Round(46 * _scale), (int)Math.Round(46 * _scale));
        using var path = UiDraw.Capsule(new RectangleF(0, 0, Width, Height));
        Region = new Region(path);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Brand.Plum);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1f, 1f, Width - 2f, Height - 2f);
        UiDraw.FillCapsule(g, r, _hover ? Brand.Surface : Brand.Deep, _hover ? Brand.Acid : Brand.LineStrong, Math.Max(1.5f, 1.8f * _scale));
        float pad = 7f * _scale;
        var mark = new RectangleF(pad, pad, Width - pad * 2, Height - pad * 2);
        Brand.DrawMark(g, mark, _hover);
    }
}

internal sealed class QuickTranslateForm : VetorDialogBase
{
    const int LogicalWidth = 720;
    readonly string _initialSource;
    readonly string _initialTarget;
    readonly string _initialModel;

    BrandPlate _brand = null!;
    Label _title = null!, _subtitle = null!;
    Label _targetLabel = null!, _modelLabel = null!;
    Label _sourceLabel = null!, _resultLabel = null!, _status = null!, _hint = null!;
    CapsulePanel _sourceCard = null!, _resultCard = null!;
    TextBox _sourceBox = null!, _resultBox = null!;
    VetorSelect _targetSelect = null!, _modelSelect = null!;
    VetorButton _go = null!, _copy = null!, _close = null!;
    Font _fTitle = null!, _fSubtitle = null!, _fSection = null!, _fBody = null!,
         _fInput = null!, _fSmall = null!, _fTiny = null!, _fButton = null!;
    int _generation;
    CancellationTokenSource? _cts;
    bool _started;

    public string LoadedSource => _initialSource;

    public QuickTranslateForm(string sourceText, string initialTarget, string? initialModel = null)
    {
        _initialSource = sourceText ?? "";
        _initialTarget = NormalizeTarget(initialTarget);
        _initialModel = QuickSettings.NormalizeModel(initialModel ?? QuickSettings.Current.Model);
        Text = "LocalLens — быстрый перевод";
        AccessibleName = "LocalLens — быстрый перевод";
        BuildControls();
    }

    static string NormalizeTarget(string? code)
    {
        var targets = LanguagePacks.Targets();
        string? hit = targets.FirstOrDefault(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
        return hit?.ToLowerInvariant() ?? "ru";
    }

    protected override void BuildFonts()
    {
        _fTitle = F(24f);
        _fSubtitle = F(11.5f);
        _fSection = F(11f);
        _fBody = F(12.5f);
        _fInput = F(13f);
        _fSmall = F(11.5f);
        _fTiny = F(10.5f);
        _fButton = F(12.5f);
    }

    void BuildControls()
    {
        _brand = new BrandPlate { Active = true };
        _title = MakeLabel(Brand.Plum, Brand.Milk); _title.Text = "Быстрый перевод";
        _subtitle = MakeLabel(Brand.Plum, Brand.Muted); _subtitle.Text = "OpenCode Go · вставьте текст и выберите язык перевода";
        _targetLabel = MakeLabel(Brand.Plum, Brand.Acid); _targetLabel.Text = "ЯЗЫК ПЕРЕВОДА";
        _modelLabel = MakeLabel(Brand.Plum, Brand.Acid); _modelLabel.Text = "МОДЕЛЬ";
        _sourceLabel = MakeLabel(Brand.Plum, Brand.Acid); _sourceLabel.Text = "ИСХОДНЫЙ ТЕКСТ";
        _resultLabel = MakeLabel(Brand.Plum, Brand.Acid); _resultLabel.Text = "ПЕРЕВОД";
        _status = MakeLabel(Brand.Plum, Brand.Muted);
        _status.Text = "";
        _status.AutoEllipsis = false;
        _hint = MakeLabel(Brand.Plum, Brand.Muted);
        _hint.Text = "Ctrl+Enter — перевести · модель и язык сохраняются · ключ задаётся в настройках LocalLens";

        _sourceCard = new CapsulePanel { FillColor = Brand.SurfaceQuiet, BorderColor = Brand.Line };
        _sourceBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Brand.SurfaceQuiet,
            ForeColor = Brand.Milk,
            Multiline = true,
            AcceptsReturn = true,
            WordWrap = true,
            ScrollBars = ScrollBars.None,
            HideSelection = false,
            Text = _initialSource,
            AccessibleName = "Исходный текст"
        };
        _sourceBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && e.Control) { e.SuppressKeyPress = true; StartTranslate(); }
        };
        _sourceCard.Controls.Add(_sourceBox);

        _resultCard = new CapsulePanel { FillColor = Brand.SurfaceQuiet, BorderColor = Brand.Line };
        _resultBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Brand.SurfaceQuiet,
            ForeColor = Brand.Milk,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.None,
            HideSelection = false,
            TabStop = true,
            AccessibleName = "Перевод"
        };
        _resultCard.Controls.Add(_resultBox);

        _targetSelect = new VetorSelect { AccessibleName = "Язык перевода", TabIndex = 0 };
        var targetOptions = new List<VetorSelect.Option>();
        foreach (string code in LanguagePacks.Targets()) targetOptions.Add(new(code, LanguagePacks.LanguageName(code)));
        _targetSelect.SetItems(targetOptions, _initialTarget);
        _targetSelect.SelectionChanged += (_, _) =>
        {
            string target = NormalizeTarget(_targetSelect.SelectedCode);
            QuickSettings.Update(s => s.Target = target);
            if (_started) StartTranslate();
        };

        _modelSelect = new VetorSelect { AccessibleName = "Модель OpenCode Go", TabIndex = 1 };
        var modelOptions = new List<VetorSelect.Option>();
        foreach (var (code, label) in QuickSettings.ModelOptions) modelOptions.Add(new(code, label));
        _modelSelect.SetItems(modelOptions, _initialModel);
        _modelSelect.SelectionChanged += (_, _) =>
        {
            string model = QuickSettings.NormalizeModel(_modelSelect.SelectedCode);
            QuickSettings.Update(s => s.Model = model);
            if (_started) StartTranslate();
        };

        _go = new VetorButton
        {
            Text = "Перевести", FillColor = Brand.Acid, HoverColor = Brand.AcidSoft, TextColor = Brand.Plum, TabIndex = 2
        };
        _go.Click += (_, _) => StartTranslate();
        _copy = new VetorButton
        {
            Text = "Копировать перевод", FillColor = Brand.Surface, HoverColor = Brand.Violet,
            TextColor = Brand.Acid, BorderColor = Brand.Acid, Enabled = false, TabIndex = 3
        };
        _copy.Click += (_, _) => CopyResult();
        _close = new VetorButton
        {
            Text = "Закрыть", FillColor = Brand.Surface, HoverColor = Brand.SurfaceQuiet,
            TextColor = Brand.Milk, BorderColor = Brand.LineStrong, TabIndex = 4
        };
        _close.Click += (_, _) => Close();

        Controls.AddRange(new Control[]
        {
            _brand, _title, _subtitle, _targetLabel, _modelLabel, _sourceLabel, _resultLabel, _status, _hint,
            _targetSelect, _modelSelect, _sourceCard, _resultCard, _go, _copy, _close
        });
        MakeDraggable(_brand, _title, _subtitle, _targetLabel, _modelLabel, _sourceLabel, _resultLabel, _hint, _status);
        _sourceCard.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragWindow(); };
        _resultCard.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragWindow(); };
    }

    protected override void AssignFonts()
    {
        Font = _fBody;
        _title.Font = _fTitle; _subtitle.Font = _fSubtitle;
        _targetLabel.Font = _fSection; _modelLabel.Font = _fSection;
        _sourceLabel.Font = _fSection; _resultLabel.Font = _fSection;
        _status.Font = _fSmall; _hint.Font = _fTiny;
        _sourceBox.Font = _fInput; _resultBox.Font = _fInput;
        _targetSelect.Font = _fBody; _modelSelect.Font = _fBody;
        _go.Font = _fButton; _copy.Font = _fButton; _close.Font = _fButton;
    }

    protected override void Relayout()
    {
        if (_brand == null || _fBody == null) return;
        int W = P(LogicalWidth);
        int M = P(24);
        int CW = W - M * 2;
        int textX = M + P(22);
        int contentW = CW - P(44);
        int y = P(14);
        int brandSize = P(42);
        SetBounds(_brand, M, y, brandSize, brandSize);
        int tx = M + P(54);
        SetBounds(_title, tx, y - P(4), W - tx - M, P(32));
        SetBounds(_subtitle, tx, y + P(26), W - tx - M, P(17));
        y += P(42) + P(10);

        // Target / model / translate row
        int selH = P(36);
        SetBounds(_targetLabel, textX, y, P(220), P(15));
        SetBounds(_modelLabel, textX + P(228), y, P(220), P(15));
        y += P(15) + P(3);
        int targetW = P(216), modelW = P(216), gap = P(8);
        int goW = CW - targetW - modelW - gap * 2;
        SetBounds(_targetSelect, M, y, targetW, selH);
        SetBounds(_modelSelect, M + targetW + gap, y, modelW, selH);
        SetBounds(_go, M + targetW + modelW + gap * 2, y, goW, selH);
        y += selH + P(6);

        var statusSize = MeasureText(_status.Text.Length == 0 ? " " : _status.Text, _fSmall, contentW, wrap: true);
        int statusH = Math.Min(P(34), Math.Max(P(16), statusSize.Height));
        SetBounds(_status, textX, y, contentW, statusH);
        y += P(34) - P(16) + statusH; // reserve the usual status band without jumping
        y += P(8);

        SetBounds(_sourceLabel, textX, y, P(240), P(15));
        y += P(15) + P(4);
        int sourceH = P(136);
        SetBounds(_sourceCard, M, y, CW, sourceH);
        SetBounds(_sourceBox, P(40), P(14), CW - P(80), sourceH - P(28));
        y += sourceH + P(10);

        SetBounds(_resultLabel, textX, y, P(240), P(15));
        y += P(15) + P(4);
        int resultH = P(196);
        SetBounds(_resultCard, M, y, CW, resultH);
        SetBounds(_resultBox, P(48), P(16), CW - P(96), resultH - P(32));
        y += resultH + P(10);

        int btnH = P(36);
        SetBounds(_copy, M, y, P(230), btnH);
        SetBounds(_close, W - M - P(130), y, P(130), btnH);
        y += btnH + P(8);

        var hintSize = MeasureText(_hint.Text, _fTiny, contentW, wrap: false);
        SetBounds(_hint, textX, y, contentW, hintSize.Height);
        y += hintSize.Height + P(12);

        ClientSize = new Size(W, y);
    }

    void SetStatus(string text, bool ok)
    {
        _status.Text = text;
        _status.ForeColor = ok ? Brand.Muted : Brand.Danger;
        Relayout();
        ApplyShape();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _started = true;
        ActiveControl = _sourceBox;
        _sourceBox.Focus();
        _sourceBox.SelectionStart = 0;
        _sourceBox.SelectionLength = 0;
        StartTranslate();
    }

    void StartTranslate()
    {
        int gen = ++_generation;
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        string text = _sourceBox.Text.Trim();
        string target = NormalizeTarget(_targetSelect.SelectedCode);
        string model = QuickSettings.NormalizeModel(_modelSelect.SelectedCode);
        QuickSettings.Update(s => { s.Target = target; s.Model = model; });
        if (text.Length == 0)
        {
            _resultBox.Text = "";
            _copy.Enabled = false;
            _go.Enabled = true;
            SetStatus("Введите текст для перевода.", false);
            return;
        }
        _go.Enabled = false;
        _copy.Enabled = false;
        SetStatus("Перевод…", true);
        _ = TranslateAsync(gen, text, target, model, ct);
    }

    async Task TranslateAsync(int gen, string text, string target, string model, CancellationToken ct)
    {
        try
        {
            string apiKey = QuickSettings.Current.ApiKey ?? "";
            string result = await OpenCodeClient.TranslateTextAsync(apiKey, model, text, target, ct);
            if (IsDisposed || ct.IsCancellationRequested || gen != _generation) return;
            _resultBox.Text = result;
            _copy.Enabled = result.Length > 0;
            _go.Enabled = true;
            SetStatus("Готово · " + QuickSettings.ModelLabel(model) + " · " + LanguagePacks.LanguageName(target), true);
            Diag.Event("quick_text_done", ("len", result.Length), ("target", target), ("model", model));
        }
        catch (OperationCanceledException) { }
        catch (OpenCodeException ex)
        {
            if (IsDisposed || gen != _generation) return;
            _resultBox.Text = "";
            _copy.Enabled = false;
            _go.Enabled = true;
            SetStatus(ex.Message, false);
        }
        catch (Exception ex)
        {
            if (IsDisposed || gen != _generation) return;
            _resultBox.Text = "";
            _copy.Enabled = false;
            _go.Enabled = true;
            SetStatus("Ошибка: " + ex.GetBaseException().Message, false);
        }
    }

    void CopyResult()
    {
        string text = _resultBox.Text;
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetDataObject(text, true);
            SetStatus("Перевод скопирован в буфер обмена.", true);
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось скопировать: " + ex.GetBaseException().Message, false);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _cts?.Cancel(); _cts?.Dispose(); } catch { } _cts = null; }
        base.Dispose(disposing);
    }
}

internal sealed class ImageCanvas : Control
{
    Bitmap? _image;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Bitmap? Image
    {
        get => _image;
        set { _image = value; Invalidate(); }
    }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Placeholder { get; set; } = "";
    public ImageCanvas()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Brand.Plum;
        TabStop = false;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Brand.Plum);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        if (_image == null)
        {
            if (!string.IsNullOrEmpty(Placeholder))
            {
                using var font = Brand.UiFontPx(12.5f);
                using var brush = new SolidBrush(Brand.Muted);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(Placeholder, font, brush, ClientRectangle, sf);
            }
            return;
        }
        var b = _image;
        float scale = Math.Min(Width / (float)b.Width, Height / (float)b.Height);
        if (scale <= 0) return;
        float w = b.Width * scale, h = b.Height * scale;
        var dest = new RectangleF((Width - w) / 2f, (Height - h) / 2f, w, h);
        using var pen = new Pen(Brand.LineStrong, 1f);
        g.DrawImage(b, dest);
        g.DrawRectangle(pen, dest.X, dest.Y, dest.Width, dest.Height);
    }
}

internal sealed class ImageTranslateForm : VetorDialogBase
{
    const int LogicalWidth = 960;
    readonly Bitmap _original;
    readonly string _initialTarget;
    readonly string _initialModel;

    BrandPlate _brand = null!;
    Label _title = null!, _subtitle = null!, _status = null!, _leftLabel = null!, _rightLabel = null!, _hint = null!;
    VetorSelect _targetSelect = null!, _modelSelect = null!;
    VetorButton _retry = null!, _copy = null!, _close = null!;
    ImageCanvas _leftCanvas = null!, _rightCanvas = null!;
    Font _fTitle = null!, _fSubtitle = null!, _fSection = null!, _fBody = null!, _fSmall = null!, _fTiny = null!, _fButton = null!;
    int _generation;
    CancellationTokenSource? _cts;
    bool _loading, _started;
    List<ImageTranslationBlock> _blocks = new();
    Bitmap? _renderedLeft, _renderedRight;

    public ImageTranslateForm(Bitmap original, string initialTarget, string? initialModel = null, Action? openSettings = null)
    {
        _original = original;
        _initialTarget = NormalizeTarget(initialTarget);
        _initialModel = QuickSettings.NormalizeModel(initialModel ?? QuickSettings.Current.Model);
        _ = openSettings;
        Text = "LocalLens — перевод изображения";
        AccessibleName = "LocalLens — перевод изображения";
        BuildControls();
    }

    static string NormalizeTarget(string? code)
    {
        var targets = LanguagePacks.Targets();
        string? hit = targets.FirstOrDefault(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
        return hit?.ToLowerInvariant() ?? "ru";
    }

    protected override void BuildFonts()
    {
        _fTitle = F(23f);
        _fSubtitle = F(11.5f);
        _fSection = F(11f);
        _fBody = F(12.5f);
        _fSmall = F(11.5f);
        _fTiny = F(10.5f);
        _fButton = F(12f);
    }

    void BuildControls()
    {
        _brand = new BrandPlate { Active = true };
        _title = MakeLabel(Brand.Plum, Brand.Milk); _title.Text = "Перевод изображения";
        _subtitle = MakeLabel(Brand.Plum, Brand.Muted); _subtitle.Text = "OpenCode Go · слева переведённая картинка, справа текст с той же вёрсткой";
        _targetSelect = new VetorSelect { AccessibleName = "Язык перевода", TabIndex = 0 };
        var targetOptions = new List<VetorSelect.Option>();
        foreach (string code in LanguagePacks.Targets()) targetOptions.Add(new(code, LanguagePacks.LanguageName(code)));
        _targetSelect.SetItems(targetOptions, _initialTarget);
        _targetSelect.SelectionChanged += (_, _) => { if (!_loading && _started) { PersistChoices(); StartTranslate(); } };
        _modelSelect = new VetorSelect { AccessibleName = "Модель OpenCode Go", TabIndex = 1 };
        var modelOptions = new List<VetorSelect.Option>();
        foreach (var (code, label) in QuickSettings.ModelOptions) modelOptions.Add(new(code, label));
        _modelSelect.SetItems(modelOptions, _initialModel);
        _modelSelect.SelectionChanged += (_, _) => { if (!_loading && _started) { PersistChoices(); StartTranslate(); } };
        _retry = new VetorButton
        {
            Text = "Перевести снова", FillColor = Brand.Acid, HoverColor = Brand.AcidSoft, TextColor = Brand.Plum, TabIndex = 2
        };
        _retry.Click += (_, _) => StartTranslate();
        _copy = new VetorButton
        {
            Text = "Копировать текст", FillColor = Brand.Surface, HoverColor = Brand.Violet, TextColor = Brand.Acid,
            BorderColor = Brand.Acid, Enabled = false, TabIndex = 3
        };
        _copy.Click += (_, _) => CopyText();
        _close = new VetorButton
        {
            Text = "Закрыть", FillColor = Brand.Surface, HoverColor = Brand.SurfaceQuiet, TextColor = Brand.Milk,
            BorderColor = Brand.LineStrong, TabIndex = 4
        };
        _close.Click += (_, _) => Close();
        _status = MakeLabel(Brand.Plum, Brand.Muted); _status.AutoEllipsis = true;
        _leftLabel = MakeLabel(Brand.Plum, Brand.Acid); _leftLabel.Text = "ПЕРЕВЕДЁННОЕ ИЗОБРАЖЕНИЕ";
        _rightLabel = MakeLabel(Brand.Plum, Brand.Acid); _rightLabel.Text = "ТЕКСТ С ИЗОБРАЖЕНИЯ · ТА ЖЕ ВЁРСТКА";
        _leftCanvas = new ImageCanvas { Placeholder = "Распознаём изображение…" };
        _rightCanvas = new ImageCanvas { Placeholder = "Текст появится после распознавания" };
        _hint = MakeLabel(Brand.Plum, Brand.Muted);
        _hint.Text = "Ключ и модель OpenCode Go задаются в настройках LocalLens. Для перевода используется только это изображение.";

        Controls.AddRange(new Control[]
        {
            _brand, _title, _subtitle, _targetSelect, _modelSelect, _retry, _copy, _close, _status,
            _leftLabel, _rightLabel, _leftCanvas, _rightCanvas, _hint
        });
        MakeDraggable(_brand, _title, _subtitle, _leftLabel, _rightLabel, _hint, _status);
    }

    protected override void AssignFonts()
    {
        Font = _fBody;
        _title.Font = _fTitle; _subtitle.Font = _fSubtitle;
        _targetSelect.Font = _fBody; _modelSelect.Font = _fBody;
        _retry.Font = _fButton; _copy.Font = _fButton; _close.Font = _fButton;
        _status.Font = _fSmall; _leftLabel.Font = _fSection; _rightLabel.Font = _fSection; _hint.Font = _fTiny;
    }

    protected override void Relayout()
    {
        if (_brand == null || _fBody == null) return;
        int W = P(LogicalWidth), M = P(24), CW = W - M * 2, textX = M + P(22), contentW = CW - P(44);
        int y = P(14);
        int brandSize = P(42);
        SetBounds(_brand, M, y, brandSize, brandSize);
        int tx = M + P(54);
        SetBounds(_title, tx, y - P(4), W - tx - M, P(32));
        SetBounds(_subtitle, tx, y + P(26), W - tx - M, P(17));
        y += P(42) + P(10);

        int targetW = P(212), modelW = P(212), retryW = P(156), copyW = P(168), closeW = P(120), gap = P(8);
        int rowH = P(36);
        int remaining = CW - targetW - modelW - retryW - copyW - closeW - gap * 4;
        if (remaining > 0) copyW += remaining;
        int x = M;
        SetBounds(_targetSelect, x, y, targetW, rowH); x += targetW + gap;
        SetBounds(_modelSelect, x, y, modelW, rowH); x += modelW + gap;
        SetBounds(_retry, x, y, retryW, rowH); x += retryW + gap;
        SetBounds(_copy, x, y, copyW, rowH); x += copyW + gap;
        SetBounds(_close, x, y, Math.Max(P(80), W - M - x), rowH);
        y += rowH + P(6);

        SetBounds(_status, textX, y, contentW, P(18));
        y += P(18) + P(8);

        int colGap = P(12);
        int colW = (CW - colGap) / 2;
        SetBounds(_leftLabel, textX, y, colW - P(44), P(15));
        SetBounds(_rightLabel, M + colW + colGap + P(22), y, colW - P(44), P(15));
        y += P(15) + P(4);
        int canvasH = P(340);
        // Keep a canonical aspect ratio close to 450x404 per panel; if the display
        // is narrower the form still fits because width is fixed and height modest.
        SetBounds(_leftCanvas, M, y, colW, canvasH);
        SetBounds(_rightCanvas, M + colW + colGap, y, colW, canvasH);
        y += canvasH + P(8);

        var hintSize = MeasureText(_hint.Text, _fTiny, contentW, wrap: false);
        SetBounds(_hint, textX, y, contentW, hintSize.Height);
        y += hintSize.Height + P(12);
        ClientSize = new Size(W, y);
    }

    void PersistChoices()
    {
        string target = NormalizeTarget(_targetSelect.SelectedCode);
        string model = QuickSettings.NormalizeModel(_modelSelect.SelectedCode);
        QuickSettings.Update(s => { s.Target = target; s.Model = model; });
    }

    void SetStatus(string text, bool ok)
    {
        _status.Text = text;
        _status.ForeColor = ok ? Brand.Muted : Brand.Danger;
        _status.AccessibleName = text;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _started = true;
        StartTranslate();
    }

    void StartTranslate()
    {
        _loading = true;
        try
        {
            _targetSelect.SelectCode(NormalizeTarget(_targetSelect.SelectedCode));
            _modelSelect.SelectCode(QuickSettings.NormalizeModel(_modelSelect.SelectedCode));
        }
        finally { _loading = false; }
        int gen = ++_generation;
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        string target = NormalizeTarget(_targetSelect.SelectedCode);
        string model = QuickSettings.NormalizeModel(_modelSelect.SelectedCode);
        PersistChoices();
        _retry.Enabled = false;
        _copy.Enabled = false;
        SetStatus("Анализируем изображение…", true);
        _leftCanvas.Placeholder = "Распознаём изображение…";
        _rightCanvas.Placeholder = "Текст появится после распознавания";
        _leftCanvas.Image = null;
        _rightCanvas.Image = null;
        _ = TranslateAsync(gen, target, model, ct);
    }

    async Task TranslateAsync(int gen, string target, string model, CancellationToken ct)
    {
        try
        {
            // Encode once with dimensions matching the boxes returned for pixel
            // coordinates (normalized boxes are unaffected by downscaling).
            var encoded = await Task.Run(() =>
            {
                byte[] bytes = EncodeForApi(_original, out int w, out int h);
                return (Bytes: bytes, Width: w, Height: h);
            }, ct);
            if (IsDisposed || gen != _generation) return;
            string key = QuickSettings.Current.ApiKey ?? "";
            var blocks = await OpenCodeClient.TranslateImageAsync(key, model, encoded.Bytes, encoded.Width, encoded.Height, target, ct);
            if (IsDisposed || ct.IsCancellationRequested || gen != _generation) return;
            var rendered = await Task.Run(() =>
            {
                var left = ImageTranslationRenderer.RenderTranslatedImage(_original, blocks);
                var right = ImageTranslationRenderer.RenderTextLayout(_original, blocks);
                return (left, right);
            }, ct);
            if (IsDisposed || ct.IsCancellationRequested || gen != _generation)
            {
                rendered.left.Dispose(); rendered.right.Dispose();
                return;
            }
            var oldLeft = _renderedLeft; var oldRight = _renderedRight;
            _renderedLeft = rendered.left; _renderedRight = rendered.right;
            _blocks = blocks;
            _leftCanvas.Image = _renderedLeft;
            _rightCanvas.Image = _renderedRight;
            oldLeft?.Dispose(); oldRight?.Dispose();
            _copy.Enabled = blocks.Count > 0;
            _retry.Enabled = true;
            SetStatus($"Готово · блоков: {blocks.Count} · {QuickSettings.ModelLabel(model)} · {LanguagePacks.LanguageName(target)}", true);
            Diag.Event("quick_image_done", ("blocks", blocks.Count), ("target", target), ("model", model), ("w", _original.Width), ("h", _original.Height));
        }
        catch (OperationCanceledException) { }
        catch (OpenCodeException ex)
        {
            if (IsDisposed || gen != _generation) return;
            _blocks = new();
            _retry.Enabled = true;
            _copy.Enabled = false;
            _leftCanvas.Image = null; _rightCanvas.Image = null;
            _leftCanvas.Placeholder = "Перевод изображения недоступен";
            _rightCanvas.Placeholder = "Исправьте ошибку и нажмите «Перевести снова»";
            SetStatus(ex.Message, false);
        }
        catch (Exception ex)
        {
            if (IsDisposed || gen != _generation) return;
            _retry.Enabled = true;
            _copy.Enabled = false;
            SetStatus("Ошибка: " + ex.GetBaseException().Message, false);
        }
    }

    static byte[] EncodeForApi(Bitmap source, out int width, out int height)
    {
        int max = Math.Max(source.Width, source.Height);
        Bitmap? scaled = null;
        try
        {
            Bitmap use = source;
            if (max > 1400)
            {
                float k = 1400f / max;
                int w = Math.Max(1, (int)Math.Round(source.Width * k));
                int h = Math.Max(1, (int)Math.Round(source.Height * k));
                scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(source, 0, 0, w, h);
                }
                use = scaled;
            }
            width = use.Width;
            height = use.Height;
            using var ms = new MemoryStream();
            use.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        finally { scaled?.Dispose(); }
    }

    void CopyText()
    {
        string text = ImageTranslationRenderer.JoinText(_blocks);
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetDataObject(text, true);
            SetStatus("Текст с изображения скопирован в буфер обмена.", true);
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось скопировать: " + ex.GetBaseException().Message, false);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
            _cts = null;
            _renderedLeft?.Dispose(); _renderedRight?.Dispose();
            _renderedLeft = _renderedRight = null;
            _original.Dispose();
        }
        base.Dispose(disposing);
    }
}
