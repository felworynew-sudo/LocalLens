using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalLens;

// Settings surface in the VETOR brand system: borderless rounded window, plum
// canvas, acid/milk typography in the bundled Vetor Variable face, and capsule
// (fully round-ended) rows/buttons/selects aligned on one 24px grid. The
// language selector and on-demand local pack downloader live here.
internal sealed partial class ControlPanel : Form
{
    const int LogicalWidth = 640;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetCursorPos(out Point point);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    const int WM_NCLBUTTONDOWN = 0xA1;
    const int HTCAPTION = 2;

    readonly Action _toggle;
    readonly Action<bool> _changeOcr;
    readonly Action _openDictionary;
    readonly Action<string, string>? _changeLanguages;
    readonly bool _hotkeyAvailable;
    readonly List<Font> _fonts = new();

    bool _enabled;
    bool _updating;
    IntPtr _returnFocusTo;
    Icon? _windowIcon;
    float _scale = 1f;
    bool _scaled;
    int _lastWidth;
    int _lastHeight;

    string _source = "auto";
    string _target = "ru";
    bool _downloading;
    CancellationTokenSource? _downloadCts;
    string _languageError = "";
    string _downloadNote = "";

    // Header + brand
    BrandPlate _brand = null!;
    Label _titleLabel = null!, _subtitleLabel = null!;

    // Status capsule
    CapsulePanel _statusCard = null!;
    StatusBadge _statusBadge = null!;
    Label _leadLabel = null!;
    VetorButton _primaryButton = null!;

    // Shortcut capsule
    CapsulePanel _shortcutCard = null!;
    Label _shortcutKey = null!, _shortcutCaption = null!;

    // OCR capsule
    CapsulePanel _ocrCard = null!;
    VetorSwitch _ocrSwitch = null!;
    Label _ocrTitle = null!, _ocrHint = null!;

    // Languages
    Label _langTitle = null!, _langNote = null!;
    VetorSelect _sourceSelect = null!, _targetSelect = null!;
    ArrowGlyph _arrow = null!;
    Label _pairHintLabel = null!;
    readonly List<ReqRow> _reqRows = new();

    // Neuro mode (OpenCode Go quick translation)
    Label _quickTitle = null!, _quickNote = null!, _quickCaption = null!;
    CapsulePanel _quickCard = null!, _quickOptionsCard = null!, _keyCard = null!;
    TextBox _keyBox = null!;
    VetorSelect _modelSelect = null!, _quickTargetSelect = null!;
    VetorSwitch _quickSwitch = null!;

    // Download feedback
    VetorButton _downloadAllButton = null!, _cancelButton = null!;
    VetorProgress _progress = null!;
    Label _downloadStatusLabel = null!;

    // Footer actions
    VetorButton _dictButton = null!, _hideButton = null!;
    Label _footer = null!;

    // Logical-pixel font sizes; GDI scales point fonts to the monitor DPI.
    Font _fontTitle = null!, _fontSubtitle = null!, _fontSection = null!, _fontBody = null!,
         _fontSmall = null!, _fontTiny = null!, _fontButton = null!, _fontSelect = null!,
         _fontKey = null!, _fontBadge = null!, _fontRowTitle = null!, _fontRowSub = null!,
         _fontInput = null!;

    sealed class ReqRow
    {
        public CapsulePanel Card = null!;
        public RequirementMark? Mark;
        public Label? Title;
        public Label? Subtitle;
        public VetorButton? Action;
        public PackRequirement? Requirement;
    }

    public ControlPanel(bool hotkeyAvailable, bool enabled, bool ocrEnabled, Action toggle,
        Action<bool> changeOcr, Action openDictionary,
        string source = "en", string target = "ru", Action<string, string>? changeLanguages = null)
    {
        _toggle = toggle ?? throw new ArgumentNullException(nameof(toggle));
        _changeOcr = changeOcr ?? throw new ArgumentNullException(nameof(changeOcr));
        _openDictionary = openDictionary ?? throw new ArgumentNullException(nameof(openDictionary));
        _changeLanguages = changeLanguages;
        _hotkeyAvailable = hotkeyAvailable;
        _enabled = enabled;
        _source = NormalizeSource(source);
        _target = NormalizeTarget(target);

        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = false;
        DoubleBuffered = true;
        BackColor = Brand.Plum;
        ForeColor = Brand.Milk;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        Text = "LocalLens — настройки";
        AccessibleName = "LocalLens — настройки";
        AccessibleDescription = "Настройки локального офлайн-переводчика экрана: языки, загрузка пакетов, OCR и горячая клавиша.";
        AllowDrop = false;
        KeyPreview = true;

        BuildControls();
        ApplyScale(force: true, relayout: false);
        RefreshRequirements(relayout: false);
        UpdateLanguageTexts(relayout: false);
        ApplyState(_enabled, ocrEnabled, string.Empty, notify: false, relayout: false);
        Relayout();
        ResumeLayout(true);

        DpiChanged += (_, _) => ApplyScale(force: true, relayout: true);
    }

    static string NormalizeSource(string? code)
    {
        if (string.Equals(code, "auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        var sources = LanguagePacks.Sources();
        string? hit = sources.FirstOrDefault(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
        return hit?.ToLowerInvariant() ?? "auto";
    }

    static string NormalizeTarget(string? code)
    {
        var targets = LanguagePacks.Targets();
        string? hit = targets.FirstOrDefault(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
        return hit?.ToLowerInvariant() ?? "ru";
    }

    public void RefreshState(bool enabled, bool ocrEnabled, string status)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<bool, bool, string>(RefreshState), enabled, ocrEnabled, status); }
            catch (InvalidOperationException) { }
            return;
        }
        ApplyState(enabled, ocrEnabled, status, notify: true, relayout: true);
    }

    public static Icon MakeIcon(bool active) => Brand.CreateIcon(active);

    int P(float logical) => Math.Max(1, (int)Math.Round(logical * _scale));

    Label MakeLabel(Color back, Color fore)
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

    void BuildControls()
    {
        _brand = new BrandPlate { TabStop = false };
        _titleLabel = MakeLabel(Brand.Plum, Brand.Milk);
        _titleLabel.Text = "LocalLens";
        _subtitleLabel = MakeLabel(Brand.Plum, Brand.Muted);
        Controls.AddRange(new Control[] { _brand, _titleLabel, _subtitleLabel });

        // ---- Status capsule ----
        _statusCard = new CapsulePanel { FillColor = Brand.Surface, BorderColor = Brand.Line };
        _statusBadge = new StatusBadge { BackColor = Brand.Surface };
        _leadLabel = MakeLabel(Brand.Surface, Brand.Milk);
        _leadLabel.AutoEllipsis = false;
        _primaryButton = new VetorButton
        {
            FillColor = Brand.Acid,
            HoverColor = Brand.AcidSoft,
            TextColor = Brand.Plum,
            Text = "Включить перевод",
            TabIndex = 0
        };
        _primaryButton.Click += (_, _) => OnPrimaryClick();
        _statusCard.Controls.AddRange(new Control[] { _statusBadge, _leadLabel, _primaryButton });
        Controls.Add(_statusCard);

        // ---- Shortcut capsule ----
        _shortcutCard = new CapsulePanel { FillColor = Brand.Deep, BorderColor = Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF) };
        _shortcutKey = MakeLabel(Brand.Deep, Brand.Acid);
        _shortcutKey.Text = "Ctrl + Alt + Shift + T";
        _shortcutCaption = MakeLabel(Brand.Deep, Brand.Muted);
        _shortcutCaption.AutoEllipsis = true;
        _shortcutCard.Controls.AddRange(new Control[] { _shortcutKey, _shortcutCaption });
        Controls.Add(_shortcutCard);

        // ---- OCR capsule ----
        _ocrCard = new CapsulePanel { FillColor = Brand.Surface, BorderColor = Brand.Line };
        _ocrSwitch = new VetorSwitch
        {
            Checked = true,
            AccessibleName = "Распознавать текст на изображениях (OCR)",
            AccessibleDescription = "Распознаёт текст на картинках и в приложениях без доступа к тексту. Распознавание выполняется локально."
        };
        _ocrSwitch.CheckedChanged += (_, _) => OnOcrChanged();
        _ocrTitle = MakeLabel(Brand.Surface, Brand.Milk);
        _ocrTitle.Text = "Распознавание изображений (OCR)";
        _ocrHint = MakeLabel(Brand.Surface, Brand.Muted);
        _ocrHint.Text = "Локально читает текст на картинках и в приложениях без доступа к тексту.";
        _ocrHint.AutoEllipsis = false;
        _ocrCard.Controls.AddRange(new Control[] { _ocrSwitch, _ocrTitle, _ocrHint });
        Controls.Add(_ocrCard);

        // ---- Languages ----
        _langTitle = MakeLabel(Brand.Plum, Brand.Acid);
        _langTitle.Text = "ЯЗЫКИ";
        _langNote = MakeLabel(Brand.Plum, Brand.Muted);
        _langNote.Text = "пакеты скачиваются здесь же";
        _langNote.TextAlign = ContentAlignment.MiddleRight;
        Controls.AddRange(new Control[] { _langTitle, _langNote });

        _sourceSelect = new VetorSelect { AccessibleName = "Исходный язык", TabIndex = 1 };
        _targetSelect = new VetorSelect { AccessibleName = "Целевой язык", TabIndex = 2 };
        var sourceOptions = new List<VetorSelect.Option> { new("auto", "Все языки (авто)") };
        foreach (string code in LanguagePacks.Sources()) sourceOptions.Add(new(code, LanguagePacks.LanguageName(code)));
        var targetOptions = new List<VetorSelect.Option>();
        foreach (string code in LanguagePacks.Targets()) targetOptions.Add(new(code, LanguagePacks.LanguageName(code)));
        _sourceSelect.SetItems(sourceOptions, _source);
        _targetSelect.SetItems(targetOptions, _target);
        _sourceSelect.SelectionChanged += (_, _) => OnLanguageSelectionChanged();
        _targetSelect.SelectionChanged += (_, _) => OnLanguageSelectionChanged();
        _arrow = new ArrowGlyph { TabStop = false };
        _pairHintLabel = MakeLabel(Brand.Plum, Brand.Muted);
        _pairHintLabel.AutoEllipsis = false;
        Controls.AddRange(new Control[] { _sourceSelect, _targetSelect, _arrow, _pairHintLabel });

        // ---- Neuro mode (OpenCode Go quick translation) ----
        var quickSettings = QuickSettings.Current;
        _quickTitle = MakeLabel(Brand.Plum, Brand.Acid);
        _quickTitle.Text = "НЕЙРОРЕЖИМ · OPENCODE GO";
        _quickNote = MakeLabel(Brand.Plum, Brand.Muted);
        _quickNote.TextAlign = ContentAlignment.MiddleRight;
        Controls.AddRange(new Control[] { _quickTitle, _quickNote });

        _quickCard = new CapsulePanel { FillColor = Brand.Surface, BorderColor = Brand.Line };
        _quickSwitch = new VetorSwitch
        {
            Checked = quickSettings.Enabled,
            AccessibleName = "Нейрорежим OpenCode Go",
            AccessibleDescription = "Включает быстрый перевод выделенного текста и перевод изображений по правому клику через OpenCode Go. При включении ниже раскрываются ключ и настройки моделей."
        };
        _quickSwitch.CheckedChanged += (_, _) =>
        {
            if (_updating) return;
            bool enabled = _quickSwitch.Checked;
            QuickSettings.Update(s => s.Enabled = enabled);
            RefreshQuickOptions(relayout: true);
        };
        _quickCaption = MakeLabel(Brand.Surface, Brand.Muted);
        _quickCaption.Text = "Нейрорежим · перевод выделенного текста и картинок";
        _quickCaption.TextAlign = ContentAlignment.MiddleLeft;
        _quickCaption.AutoEllipsis = true;
        _quickCard.Controls.AddRange(new Control[] { _quickSwitch, _quickCaption });
        Controls.Add(_quickCard);

        // Expanded block: only visible after neuro mode is switched on.
        _quickOptionsCard = new CapsulePanel { FillColor = Brand.Surface, BorderColor = Brand.LineStrong };
        _keyCard = new CapsulePanel { FillColor = Brand.SurfaceQuiet, BorderColor = Brand.Line };
        _keyBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Brand.SurfaceQuiet,
            ForeColor = Brand.Milk,
            PlaceholderText = "Ключ OpenCode Go (sk-…)",
            UseSystemPasswordChar = true,
            AutoSize = false,
            TabIndex = 3,
            AccessibleName = "Ключ OpenCode Go",
            Text = quickSettings.ApiKey ?? ""
        };
        _keyBox.TextChanged += (_, _) =>
        {
            if (_updating) return;
            string key = _keyBox.Text.Trim();
            QuickSettings.Update(s => s.ApiKey = key);
        };
        _keyCard.Controls.Add(_keyBox);
        _keyCard.MouseDown += (_, _) => _keyBox.Focus();

        _modelSelect = new VetorSelect { AccessibleName = "Модель OpenCode Go", TabIndex = 4, IdleColor = Brand.SurfaceQuiet };
        var modelOptions = new List<VetorSelect.Option>();
        foreach (var (code, label) in QuickSettings.ModelOptions) modelOptions.Add(new(code, label));
        _modelSelect.SetItems(modelOptions, quickSettings.Model);
        _modelSelect.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            string model = QuickSettings.NormalizeModel(_modelSelect.SelectedCode);
            QuickSettings.Update(s => s.Model = model);
        };

        _quickTargetSelect = new VetorSelect { AccessibleName = "Язык перевода по умолчанию", TabIndex = 5, IdleColor = Brand.SurfaceQuiet };
        var quickTargetOptions = new List<VetorSelect.Option>();
        foreach (string code in LanguagePacks.Targets()) quickTargetOptions.Add(new(code, LanguagePacks.LanguageName(code)));
        _quickTargetSelect.SetItems(quickTargetOptions, QuickSettings.Current.Target);
        _quickTargetSelect.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            string target = _quickTargetSelect.SelectedCode;
            if (!string.IsNullOrWhiteSpace(target)) QuickSettings.Update(s => s.Target = target);
        };

        _quickOptionsCard.Controls.AddRange(new Control[] { _keyCard, _modelSelect, _quickTargetSelect });
        Controls.Add(_quickOptionsCard);
        RefreshQuickOptions(relayout: false);

        // ---- Downloads ----
        _downloadAllButton = new VetorButton
        {
            Text = "Скачать всё",
            FillColor = Brand.Surface,
            HoverColor = Brand.Violet,
            TextColor = Brand.Acid,
            BorderColor = Brand.Acid,
            BorderWidth = 1.25f,
            TabIndex = 3
        };
        _downloadAllButton.Click += (_, _) => StartDownload(MissingRequirements());
        _cancelButton = new VetorButton
        {
            Text = "Отмена",
            FillColor = Brand.SurfaceQuiet,
            HoverColor = Brand.Violet,
            TextColor = Brand.Milk,
            BorderColor = Brand.LineStrong,
            TabIndex = 4
        };
        _cancelButton.Click += (_, _) => { try { _downloadCts?.Cancel(); } catch { } };
        _progress = new VetorProgress { Visible = false };
        _downloadStatusLabel = MakeLabel(Brand.Plum, Brand.Muted);
        _downloadStatusLabel.AutoEllipsis = false;
        Controls.AddRange(new Control[] { _downloadAllButton, _cancelButton, _progress, _downloadStatusLabel });

        // ---- Footer actions ----
        _dictButton = new VetorButton
        {
            Text = "Редактировать словарь",
            FillColor = Brand.Surface,
            HoverColor = Brand.SurfaceQuiet,
            TextColor = Brand.Milk,
            BorderColor = Brand.LineStrong,
            TabIndex = 5,
            AccessibleDescription = "Открывает файл личного словаря LocalLens в текстовом редакторе."
        };
        _dictButton.Click += (_, _) => OnOpenDictionaryClick();
        _hideButton = new VetorButton
        {
            Text = "Скрыть",
            FillColor = Brand.Surface,
            HoverColor = Brand.SurfaceQuiet,
            TextColor = Brand.Milk,
            BorderColor = Brand.LineStrong,
            TabIndex = 6
        };
        _hideButton.Click += (_, _) => HidePanel();
        _footer = MakeLabel(Brand.Plum, Brand.Muted);
        _footer.AutoEllipsis = false;
        _footer.Text = "Локально, сеть — только для пакетов и быстрого перевода OpenCode Go. Alt + перетаскивание по переводу копирует именно перевод. Закрытие панели оставляет LocalLens в трее.";
        Controls.AddRange(new Control[] { _dictButton, _hideButton, _footer });

        EnableDrag(_brand, _titleLabel, _subtitleLabel, _langTitle, _langNote, _pairHintLabel, _footer,
            _leadLabel, _shortcutCard, _shortcutKey, _shortcutCaption, _ocrTitle, _ocrHint, _downloadStatusLabel,
            _quickTitle, _quickNote, _quickCaption, _quickCard);
        _statusCard.MouseDown += DragMouseDown;
        _ocrCard.MouseDown += DragMouseDown;
        MouseDown += DragMouseDown;
    }

    void EnableDrag(params Control[] controls)
    {
        foreach (var c in controls) c.MouseDown += DragMouseDown;
    }

    void DragMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    void BuildFonts()
    {
        foreach (var f in _fonts) f.Dispose();
        _fonts.Clear();
        Font F(float px, FontStyle style = FontStyle.Regular)
        {
            var font = Brand.UiFontPx(px, style);
            _fonts.Add(font);
            return font;
        }
        _fontTitle = F(27f);
        _fontSubtitle = F(12.5f);
        _fontSection = F(11f);
        _fontBody = F(13f);
        _fontSmall = F(11.5f);
        _fontTiny = F(10.5f);
        _fontButton = F(12.5f);
        _fontSelect = F(13f);
        _fontKey = F(12.5f);
        _fontBadge = F(11f);
        _fontRowTitle = F(12.5f);
        _fontRowSub = F(10.5f);
        _fontInput = F(12f);
    }

    void AssignFonts()
    {
        Font = _fontBody;
        _titleLabel.Font = _fontTitle;
        _subtitleLabel.Font = _fontSubtitle;
        _langTitle.Font = _fontSection;
        _langNote.Font = _fontSmall;
        _statusBadge.Font = _fontBadge;
        _leadLabel.Font = _fontBody;
        _primaryButton.Font = _fontButton;
        _shortcutKey.Font = _fontKey;
        _shortcutCaption.Font = _fontSmall;
        _ocrSwitch.Font = _fontBody;
        _ocrTitle.Font = _fontBody;
        _ocrHint.Font = _fontSmall;
        _sourceSelect.Font = _fontSelect;
        _targetSelect.Font = _fontSelect;
        _pairHintLabel.Font = _fontSmall;
        _quickTitle.Font = _fontSection;
        _quickNote.Font = _fontTiny;
        _keyBox.Font = _fontInput;
        _modelSelect.Font = _fontSelect;
        _quickTargetSelect.Font = _fontSelect;
        _quickSwitch.Font = _fontSmall;
        _quickCaption.Font = _fontSmall;
        _downloadAllButton.Font = _fontButton;
        _cancelButton.Font = _fontButton;
        _downloadStatusLabel.Font = _fontSmall;
        _dictButton.Font = _fontButton;
        _hideButton.Font = _fontButton;
        _footer.Font = _fontTiny;
    }

    void ApplyScale(bool force, bool relayout)
    {
        float next = Math.Clamp(DeviceDpi / 96f, 1f, 3f);
        if (!force && _scaled && Math.Abs(next - _scale) < 0.001f) return;
        _scale = next;
        _scaled = true;
        BuildFonts();
        AssignFonts();
        RefreshRequirements(relayout: false);
        UpdateLanguageTexts(relayout: false);
        ApplyState(_enabled, _ocrSwitch.Checked, CurrentStatusText(), notify: false, relayout: false);
        if (relayout) Relayout();
    }

    string CurrentStatusText()
    {
        string text = _statusBadge.StatusText;
        return text;
    }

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
        if (!_scaled || Math.Abs(DeviceDpi / 96f - _scale) > 0.001f)
            ApplyScale(force: true, relayout: false);
        ApplyWindowShape();
        Relayout();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Brand.Plum);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (ClientSize.Width < 4 || ClientSize.Height < 4) return;
        float r = P(26);
        using var path = RoundedRect(new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f), r);
        using var pen = new Pen(Brand.LineStrong, 1f);
        g.DrawPath(pen, path);
    }

    void ApplyWindowShape()
    {
        if (ClientSize.Width < 8 || ClientSize.Height < 8) return;
        float r = P(26);
        using var path = RoundedRect(new RectangleF(0, 0, ClientSize.Width, ClientSize.Height), r);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    static GraphicsPath RoundedRect(RectangleF r, float radius)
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

    Size Measure(string text, Font font, int maxWidth, bool wrap)
    {
        if (string.IsNullOrEmpty(text)) text = " ";
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                    (wrap ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine);
        var s = TextRenderer.MeasureText(text, font, new Size(Math.Max(1, maxWidth), int.MaxValue), flags);
        return new Size(Math.Max(1, s.Width), Math.Max(1, s.Height));
    }

    void SetBounds(Control c, int x, int y, int w, int h)
    {
        c.Location = new Point(x, y);
        c.Size = new Size(Math.Max(1, w), Math.Max(1, h));
    }

    void Relayout()
    {
        if (IsDisposed || _fontBody == null) return;
        SuspendLayout();
        try
        {
            int W = P(LogicalWidth);
            int M = P(24);
            int CW = W - M * 2;
            int IN = P(24);
            int textX = M + IN;
            int contentW = CW - IN * 2;
            int rightX = W - M - IN;
            int y = P(10);

            // ---------- Header ----------
            int brandSize = P(44);
            SetBounds(_brand, M, y, brandSize, brandSize);
            int titleX = M + P(56);
            SetBounds(_titleLabel, titleX, y - P(5), W - titleX - M, P(32));
            SetBounds(_subtitleLabel, titleX, y + P(27), W - titleX - M, P(17));
            y += P(44) + P(8);

            // ---------- Status capsule ----------
            int buttonW = P(164);
            int buttonH = P(40);
            int cardPadV = P(12);
            int pillH = P(22);
            int textW = contentW - buttonW - P(16);
            var leadSize = Measure(_leadLabel.Text, _fontBody, textW, wrap: true);
            int pillW = Math.Min(textW, Measure(_statusBadge.StatusText, _fontBadge, textW, false).Width + P(22));
            pillW = Math.Max(P(70), pillW);
            int leftBlockH = pillH + P(6) + leadSize.Height;
            int cardH = Math.Max(leftBlockH, buttonH) + cardPadV * 2;
            SetBounds(_statusCard, M, y, CW, cardH);
            SetBounds(_statusBadge, IN, cardPadV, pillW, pillH);
            SetBounds(_leadLabel, IN, cardPadV + pillH + P(6), textW, leadSize.Height);
            SetBounds(_primaryButton, CW - IN - buttonW, (cardH - buttonH) / 2, buttonW, buttonH);
            _statusBadge.AccessibleName = "Состояние: " + _statusBadge.StatusText;
            y += cardH + P(8);

            // ---------- Shortcut capsule ----------
            int shortcutH = P(32);
            SetBounds(_shortcutCard, M, y, CW, shortcutH);
            var keySize = Measure(_shortcutKey.Text, _fontKey, contentW, false);
            int keyW = keySize.Width + P(18);
            int keyH = Math.Min(shortcutH - P(4), keySize.Height);
            SetBounds(_shortcutKey, IN, (shortcutH - keyH) / 2, keyW, keyH);
            _shortcutKey.TextAlign = ContentAlignment.MiddleLeft;
            int capX = IN + keyW + P(12);
            SetBounds(_shortcutCaption, capX, (shortcutH - keyH) / 2, Math.Max(P(40), CW - IN - capX), keyH);
            _shortcutCaption.TextAlign = ContentAlignment.MiddleLeft;
            y += shortcutH + P(6);

            // ---------- OCR capsule ----------
            int switchW = P(42), switchH = P(24);
            int ocrTextW = contentW - switchW - P(14);
            var ocrTitleSize = Measure(_ocrTitle.Text, _fontBody, ocrTextW, false);
            var ocrHintSize = Measure(_ocrHint.Text, _fontSmall, ocrTextW, wrap: true);
            int ocrTextH = ocrTitleSize.Height + P(1) + ocrHintSize.Height;
            int ocrH = Math.Max(switchH, ocrTextH) + P(9) * 2;
            SetBounds(_ocrCard, M, y, CW, ocrH);
            SetBounds(_ocrSwitch, IN, (ocrH - switchH) / 2, switchW, switchH);
            int ocrTextX = IN + switchW + P(14);
            int ocrTop = (ocrH - ocrTextH) / 2;
            SetBounds(_ocrTitle, ocrTextX, ocrTop, ocrTextW, ocrTitleSize.Height);
            SetBounds(_ocrHint, ocrTextX, ocrTop + ocrTitleSize.Height + P(1), ocrTextW, ocrHintSize.Height);
            y += ocrH + P(10);

            // ---------- Language header ----------
            var langTitleSize = Measure(_langTitle.Text, _fontSection, contentW, false);
            var langNoteSize = Measure(_langNote.Text, _fontSmall, contentW, false);
            int headerH = Math.Max(langTitleSize.Height, langNoteSize.Height);
            SetBounds(_langTitle, textX, y, contentW - langNoteSize.Width - P(12), headerH);
            _langTitle.TextAlign = ContentAlignment.MiddleLeft;
            SetBounds(_langNote, rightX - langNoteSize.Width, y, langNoteSize.Width, headerH);
            y += headerH + P(6);

            // ---------- Select row ----------
            int arrowGap = P(40);
            int selW = (CW - arrowGap) / 2;
            int selH = P(40);
            SetBounds(_sourceSelect, M, y, selW, selH);
            SetBounds(_arrow, M + selW, y, arrowGap, selH);
            SetBounds(_targetSelect, M + selW + arrowGap, y, selW, selH);
            y += selH + P(6);

            // ---------- Pair hint ----------
            var hintSize = Measure(_pairHintLabel.Text, _fontSmall, contentW, wrap: true);
            SetBounds(_pairHintLabel, textX, y, contentW, hintSize.Height);
            y += hintSize.Height + P(7);

            // ---------- Requirement rows ----------
            int rowH = P(44);
            foreach (var row in _reqRows)
            {
                SetBounds(row.Card, M, y, CW, rowH);
                if (row.Requirement == null)
                {
                    if (row.Title != null)
                    {
                        var ts = Measure(row.Title.Text, _fontRowTitle, contentW, false);
                        SetBounds(row.Title, IN, (rowH - ts.Height) / 2, contentW, ts.Height);
                    }
                }
                else
                {
                    if (row.Mark != null) SetBounds(row.Mark, IN - P(2), 0, P(16), rowH);
                    int textLeft = IN + P(22);
                    int reserve = IN;
                    if (row.Action != null)
                    {
                        var labelSize = Measure(row.Action.Text, _fontButton, P(200), false);
                        int bw = labelSize.Width + P(30);
                        int bh = P(30);
                        SetBounds(row.Action, CW - IN - bw, (rowH - bh) / 2, bw, bh);
                        reserve = IN + bw + P(12);
                    }
                    int rowTextW = Math.Max(P(40), CW - textLeft - reserve);
                    int titleY = rowH / 2 - P(16);
                    SetBounds(row.Title!, textLeft, titleY, rowTextW, P(17));
                    row.Title!.TextAlign = ContentAlignment.MiddleLeft;
                    SetBounds(row.Subtitle!, textLeft, titleY + P(17), rowTextW, P(15));
                    row.Subtitle!.TextAlign = ContentAlignment.MiddleLeft;
                }
                y += rowH + P(5);
            }

            // ---------- Download area ----------
            var missing = MissingRequirements();
            bool showAll = !_downloading && missing.Count > 0;
            _downloadAllButton.Visible = showAll;
            if (showAll)
            {
                long total = 0;
                foreach (var m in missing) total += m.SizeBytes;
                string text = missing.Count > 1
                    ? "Скачать всё · " + LanguagePacks.FormatSize(total)
                    : "Скачать · " + LanguagePacks.FormatSize(total);
                if (_downloadAllButton.Text != text) _downloadAllButton.Text = text;
                int h = P(36);
                SetBounds(_downloadAllButton, M, y, CW, h);
                y += h + P(6);
            }
            bool showProgress = _downloading;
            _cancelButton.Visible = showProgress;
            _progress.Visible = showProgress;
            if (showProgress)
            {
                int cancelW = P(124), rowH2 = P(36);
                SetBounds(_cancelButton, W - M - cancelW, y, cancelW, rowH2);
                int statusW = Math.Max(P(80), W - M - cancelW - P(12) - textX);
                var ss = Measure(_downloadStatusLabel.Text, _fontSmall, statusW, false);
                SetBounds(_downloadStatusLabel, textX, y + (rowH2 - ss.Height) / 2, statusW, ss.Height);
                _downloadStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
                y += rowH2 + P(8);
                int ph = P(7);
                SetBounds(_progress, M, y, CW, ph);
                y += ph + P(8);
            }
            else
            {
                bool hasStatus = _downloadStatusLabel.Text.Length > 0;
                _downloadStatusLabel.Visible = hasStatus;
                if (hasStatus)
                {
                    var ss = Measure(_downloadStatusLabel.Text, _fontSmall, contentW, wrap: true);
                    SetBounds(_downloadStatusLabel, textX, y, contentW, ss.Height);
                    y += ss.Height + P(8);
                }
            }

            // ---------- Neuro mode (OpenCode Go) ----------
            y += P(8);
            bool quickOn = QuickSettings.Current.Enabled;
            _quickOptionsCard.Visible = quickOn;
            var quickTitleSize = Measure(_quickTitle.Text, _fontSection, contentW, false);
            var quickNoteSize = Measure(_quickNote.Text, _fontTiny, contentW, false);
            int quickHeaderH = Math.Max(quickTitleSize.Height, quickNoteSize.Height);
            SetBounds(_quickTitle, textX, y, contentW - quickNoteSize.Width - P(12), quickHeaderH);
            _quickTitle.TextAlign = ContentAlignment.MiddleLeft;
            SetBounds(_quickNote, rightX - quickNoteSize.Width, y, quickNoteSize.Width, quickHeaderH);
            _quickNote.TextAlign = ContentAlignment.MiddleRight;
            y += quickHeaderH + P(6);

            int quickToggleH = P(28);
            SetBounds(_quickCard, M, y, CW, quickToggleH);
            int qSwitchW = P(38), qSwitchH = P(22);
            SetBounds(_quickSwitch, IN, (quickToggleH - qSwitchH) / 2, qSwitchW, qSwitchH);
            int qTextW = Math.Max(P(80), CW - IN * 2 - qSwitchW - P(10));
            SetBounds(_quickCaption, IN + qSwitchW + P(10), 0, qTextW, quickToggleH);
            _quickCaption.TextAlign = ContentAlignment.MiddleLeft;
            y += quickToggleH + P(6);

            if (quickOn)
            {
                int optionsH = P(34) + P(12) * 2;
                SetBounds(_quickOptionsCard, M, y, CW, optionsH);
                int padIn = P(12);
                int innerW = CW - padIn * 2;
                int optRowH = P(34);
                int modelW = P(200), targetW = P(114), optGap = P(8);
                int optKeyW = innerW - modelW - targetW - optGap * 2;
                int rowY = P(12);
                SetBounds(_keyCard, padIn, rowY, optKeyW, optRowH);
                int keyPad = P(13);
                int keyTextH = P(17);
                SetBounds(_keyBox, keyPad, (optRowH - keyTextH) / 2, optKeyW - keyPad * 2, keyTextH);
                _keyBox.BackColor = Brand.SurfaceQuiet;
                SetBounds(_modelSelect, padIn + optKeyW + optGap, rowY, modelW, optRowH);
                SetBounds(_quickTargetSelect, padIn + optKeyW + optGap + modelW + optGap, rowY, targetW, optRowH);
                y += optionsH + P(10);
            }
            else
            {
                y += P(4);
            }

            // ---------- Footer actions ----------
            int actionH = P(36), gap = P(12);
            int actionW = (CW - gap) / 2;
            SetBounds(_dictButton, M, y, actionW, actionH);
            SetBounds(_hideButton, M + actionW + gap, y, actionW, actionH);
            y += actionH + P(8);

            // ---------- Footer note ----------
            var footSize = Measure(_footer.Text, _fontTiny, contentW, wrap: true);
            SetBounds(_footer, textX, y, contentW, footSize.Height);
            y += footSize.Height + P(12);

            int newW = W, newH = y;
            if (ClientSize.Width != newW || ClientSize.Height != newH)
            {
                int oldH = _lastHeight > 0 ? _lastHeight : ClientSize.Height;
                Size = new Size(newW, newH);
                ClientSize = new Size(newW, newH);
                if (Visible && oldH > 0 && oldH != newH)
                {
                    int top = Top - (newH - oldH) / 2;
                    var work = Screen.FromControl(this).WorkingArea;
                    top = Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - newH));
                    Top = top;
                }
                _lastWidth = newW;
                _lastHeight = newH;
                ApplyWindowShape();
            }
            PerformLayout();
        }
        finally { ResumeLayout(true); }
        Invalidate();
    }

    List<PackRequirement> MissingRequirements()
        => LanguagePacks.Plan(_source, _target).Where(r => !r.Installed && !r.Unavailable).ToList();

    void RefreshQuickOptions(bool relayout)
    {
        if (_quickOptionsCard == null) return;
        bool on = QuickSettings.Current.Enabled;
        _updating = true;
        try
        {
            if (_quickSwitch.Checked != on) _quickSwitch.Checked = on;
        }
        finally { _updating = false; }
        _quickOptionsCard.Visible = on;
        _quickCaption.ForeColor = on ? Brand.Milk : Brand.Muted;
        string note = on ? "ключ хранится локально" : "выключен";
        if (_quickNote.Text != note) _quickNote.Text = note;
        if (relayout) Relayout();
    }

    void UpdateLanguageTexts(bool relayout = true)
    {
        string pair = _source == "auto" ? "Авто / " + LanguagePacks.LanguageName(_target)
            : LanguagePacks.PairLabel(_source, _target);
        _subtitleLabel.Text = "Локальный экранный переводчик · " + pair;
        if (_source == "auto")
            _pairHintLabel.Text = "«Все языки» определяют язык по тексту; текст на целевом языке не переводится.";
        else if (_source == _target)
            _pairHintLabel.Text = "Исходный и целевой языки совпадают — перевод не требуется.";
        else
            _pairHintLabel.Text = "Недостающие компоненты можно скачать здесь.";
        if (relayout) Relayout();
    }

    void OnLanguageSelectionChanged()
    {
        if (_updating) return;
        string src = _sourceSelect.SelectedCode;
        string dst = _targetSelect.SelectedCode;
        if (src == _source && dst == _target) return;
        try { _downloadCts?.Cancel(); } catch { }
        _source = NormalizeSource(src);
        _target = NormalizeTarget(dst);
        _languageError = "";
        _downloadNote = "";
        _downloading = false;
        _progress.Visible = false;
        RefreshRequirements(relayout: false);
        UpdateLanguageTexts(relayout: false);
        Relayout();
        _changeLanguages?.Invoke(_source, _target);
    }

    string RequirementTitle(PackRequirement req)
    {
        if (req.Kind == PackKind.Model)
            return (req.Bundled ? "Модель · " + req.Label + " · встроенная" : "Модель · " + req.Label);
        string name = req.Label;
        if (name.StartsWith("OCR:", StringComparison.OrdinalIgnoreCase)) name = name[4..].Trim();
        else if (name.StartsWith("OCR", StringComparison.OrdinalIgnoreCase)) name = name[3..].TrimStart(':', ' ');
        return "OCR · " + name;
    }

    string RequirementStateText(PackRequirement req)
    {
        if (req.Installed)
            return req.Bundled ? "установлено · входит в сборку" : "установлено · готово к работе";
        if (req.Unavailable) return "нет в каталоге для этой пары";
        return "не установлено · " + LanguagePacks.FormatSize(req.SizeBytes);
    }

    void RefreshRequirements(bool relayout = true)
    {
        if (_fontRowTitle == null) return;
        foreach (var row in _reqRows)
        {
            row.Card.Parent?.Controls.Remove(row.Card);
            row.Card.Dispose();
        }
        _reqRows.Clear();

        var reqs = LanguagePacks.Plan(_source, _target);
        if (reqs.Count == 0)
        {
            var card = new CapsulePanel { FillColor = Brand.SurfaceQuiet, BorderColor = Brand.Line };
            var title = MakeLabel(Brand.SurfaceQuiet, Brand.Milk);
            title.Font = _fontRowTitle;
            title.Text = "Перевод не требуется: исходный и целевой языки совпадают.";
            title.AutoEllipsis = true;
            card.Controls.Add(title);
            Controls.Add(card);
            _reqRows.Add(new ReqRow { Card = card, Title = title });
        }
        else
        {
            foreach (var req in reqs)
            {
                var card = new CapsulePanel { FillColor = Brand.SurfaceQuiet, BorderColor = Brand.Line };
                var mark = new RequirementMark
                {
                    State = req.Installed ? RequirementState.Installed
                        : req.Unavailable ? RequirementState.Unavailable
                        : RequirementState.Missing
                };
                var title = MakeLabel(Brand.SurfaceQuiet, Brand.Milk);
                title.Font = _fontRowTitle;
                title.Text = RequirementTitle(req);
                title.AutoEllipsis = true;
                var sub = MakeLabel(Brand.SurfaceQuiet,
                    req.Installed ? Brand.Muted : req.Unavailable ? Brand.Danger : Brand.Acid);
                sub.Font = _fontRowSub;
                sub.Text = RequirementStateText(req);
                sub.AutoEllipsis = true;
                card.Controls.AddRange(new Control[] { mark, title, sub });
                VetorButton? action = null;
                if (!req.Installed && !req.Unavailable)
                {
                    action = new VetorButton
                    {
                        Text = "Скачать",
                        FillColor = Brand.Surface,
                        HoverColor = Brand.Violet,
                        TextColor = Brand.Acid,
                        BorderColor = Brand.Acid,
                        Font = _fontButton,
                        Enabled = !_downloading,
                        TabIndex = 3,
                        AccessibleName = "Скачать: " + title.Text
                    };
                    var captured = req;
                    action.Click += (_, _) => StartDownload(new[] { captured });
                    card.Controls.Add(action);
                }
                Controls.Add(card);
                _reqRows.Add(new ReqRow
                {
                    Card = card, Mark = mark, Title = title, Subtitle = sub, Action = action, Requirement = req
                });
            }
        }
        UpdateDownloadStatusText();
        if (relayout) Relayout();
    }

    void UpdateDownloadStatusText()
    {
        if (_downloading) return;
        if (_languageError.Length > 0)
        {
            _downloadStatusLabel.Text = "Ошибка: " + _languageError;
            _downloadStatusLabel.ForeColor = Brand.Danger;
        }
        else if (_downloadNote.Length > 0)
        {
            _downloadStatusLabel.Text = _downloadNote;
            _downloadStatusLabel.ForeColor = Brand.Muted;
        }
        else
        {
            _downloadStatusLabel.Text = "";
        }
    }

    void ApplyState(bool enabled, bool ocrEnabled, string? status, bool notify, bool relayout)
    {
        bool enabledChanged = _enabled != enabled;
        _enabled = enabled;

        _updating = true;
        try
        {
            if (_ocrSwitch.Checked != ocrEnabled) _ocrSwitch.Checked = ocrEnabled;
        }
        finally { _updating = false; }

        _brand.Active = enabled;
        if (enabledChanged || _windowIcon is null) SetWindowIcon(enabled);

        string leadText = LeadText(enabled);
        if (_leadLabel.Text != leadText) _leadLabel.Text = leadText;

        string switchText = enabled ? "Выключить перевод" : "Включить перевод";
        if (_primaryButton.Text != switchText)
        {
            _primaryButton.Text = switchText;
            _primaryButton.AccessibleName = switchText;
        }
        _primaryButton.AccessibleDescription = enabled
            ? "Останавливает перевод и скрывает панель."
            : "Запускает перевод, скрывает панель и возвращает фокус в нужное приложение.";

        _shortcutKey.ForeColor = _hotkeyAvailable ? Brand.Acid : Brand.Danger;
        _shortcutCaption.Text = _hotkeyAvailable
            ? "горячая клавиша · включает и выключает перевод"
            : "сочетание занято · включайте кнопкой";
        _shortcutCaption.ForeColor = _hotkeyAvailable ? Brand.Muted : Brand.Danger;
        _shortcutCaption.TextAlign = ContentAlignment.MiddleLeft;

        string text = NormalizeStatus(status);
        if (text.Length == 0) text = enabled ? "Перевод включён" : "Перевод выключен";
        if (!enabled && _languageError.Length > 0) text = _languageError;
        if (_statusBadge.SetStatus(text, ToneFor(text, enabled)) && notify && Visible)
            _statusBadge.NotifyChanged();

        if (relayout) Relayout();
    }

    string LeadText(bool enabled)
    {
        if (enabled)
            return "Перейдите в нужное окно. LocalLens подсветит надписи и покажет перевод, как только он будет готов.";
        if (_hotkeyAvailable)
            return "Выберите языки и нажмите сочетание клавиш в нужном окне. Повторное нажатие вернёт оригинал.";
        return "Нажмите «Включить перевод» и перейдите в нужное окно. Для выключения откройте LocalLens из трея.";
    }

    void SetWindowIcon(bool active)
    {
        Icon next = MakeIcon(active);
        Icon? previous = _windowIcon;
        _windowIcon = next;
        Icon = next;
        previous?.Dispose();
    }

    async void StartDownload(IReadOnlyList<PackRequirement> reqs)
    {
        if (_downloading || reqs.Count == 0 || IsDisposed) return;
        _downloading = true;
        _languageError = "";
        _downloadNote = "";
        try { _downloadCts?.Dispose(); } catch { }
        _downloadCts = new CancellationTokenSource();
        var cts = _downloadCts;
        _progress.Value = 0;
        _progress.Visible = true;
        _downloadStatusLabel.Visible = true;
        _downloadStatusLabel.ForeColor = Brand.Muted;
        _downloadStatusLabel.Text = "Подготовка загрузки…";
        RefreshRequirements(relayout: false);
        Relayout();
        try
        {
            int n = reqs.Count;
            for (int i = 0; i < n; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var req = reqs[i];
                int idx = i;
                var progress = new Progress<double>(v =>
                {
                    if (IsDisposed || !_downloading) return;
                    double total = Math.Clamp((idx + Math.Clamp(v, 0, 1)) / n, 0, 1);
                    _progress.Value = total;
                    _downloadStatusLabel.Text = $"Загрузка · {(int)Math.Round(total * 100)}%";
                });
                await LanguagePacks.EnsureAsync(req, progress, cts.Token);
            }
            if (IsDisposed) return;
            _progress.Value = 1;
            _downloadNote = "Готово: пакет установлен";
            _downloading = false;
            _progress.Visible = false;
            RefreshRequirements(relayout: false);
            UpdateLanguageTexts(relayout: false);
            Relayout();
            _changeLanguages?.Invoke(_source, _target);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
            {
                _downloading = false;
                _downloadNote = "Загрузка отменена";
                _progress.Visible = false;
                RefreshRequirements(relayout: false);
                UpdateLanguageTexts(relayout: false);
                Relayout();
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _downloading = false;
                _languageError = ex.GetBaseException().Message;
                _progress.Visible = false;
                RefreshRequirements(relayout: false);
                UpdateLanguageTexts(relayout: false);
                Relayout();
            }
        }
    }

    void OnPrimaryClick()
    {
        _toggle();
        HidePanel();
    }

    void OnOcrChanged()
    {
        if (_updating) return;
        _changeOcr(_ocrSwitch.Checked);
    }

    void OnOpenDictionaryClick() => _openDictionary();

    void HidePanel()
    {
        IntPtr returnTo = _returnFocusTo;
        _returnFocusTo = IntPtr.Zero;
        Hide();
        if (IsExternalAppWindow(returnTo)) SetForegroundWindow(returnTo);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && !Visible)
        {
            IntPtr foreground = GetForegroundWindow();
            _returnFocusTo = IsExternalAppWindow(foreground) ? foreground : IntPtr.Zero;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ActiveControl = _primaryButton;
        _primaryButton.Focus();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            HidePanel();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HidePanel();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try { _downloadCts?.Cancel(); _downloadCts?.Dispose(); } catch { }
            _downloadCts = null;
            _windowIcon?.Dispose();
            _windowIcon = null;
            foreach (Font font in _fonts) font.Dispose();
            _fonts.Clear();
        }
    }

    static bool IsExternalAppWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;
        GetWindowThreadProcessId(hWnd, out uint processId);
        if (processId == 0 || processId == (uint)Environment.ProcessId) return false;
        var className = new StringBuilder(64);
        if (GetClassName(hWnd, className, className.Capacity) > 0)
        {
            string cls = className.ToString();
            if (cls.StartsWith("Shell_", StringComparison.Ordinal) || cls is "Progman" or "WorkerW") return false;
        }
        return true;
    }

    static string NormalizeStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return string.Empty;
        var builder = new StringBuilder(status.Length);
        bool pendingSpace = false;
        foreach (char ch in status.Trim())
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            builder.Append(ch);
        }
        string text = builder.ToString();
        const int maxLength = 180;
        return text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
    }

    static StatusTone ToneFor(string status, bool enabled)
    {
        if (status.StartsWith("Сбой", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Ошибка", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Перевод ·", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("OCR ·", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("UIA ·", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Нужен", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Нет офлайн", StringComparison.OrdinalIgnoreCase))
            return StatusTone.Error;
        return enabled ? StatusTone.Active : StatusTone.Neutral;
    }

    // Test hooks for the visual verification harness; not used at runtime.
    internal bool OpenSourceListForTest() => _sourceSelect.OpenForTest();
    internal bool OpenTargetListForTest() => _targetSelect.OpenForTest();
    internal void CloseOpenListForTest() => _sourceSelect.CloseAnimatedForTest();
    internal void ToggleNeuroForTest() => _quickSwitch.Checked = !_quickSwitch.Checked;
    internal string PrimaryFontNameForTest() => _fontBody.Name;
    internal IEnumerable<string> VisibleTextFragmentsForTest()
    {
        foreach (Control c in Controls)
            if (!string.IsNullOrEmpty(c.Text)) yield return c.Text;
    }
}
