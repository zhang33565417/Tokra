#nullable enable

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI;

public enum SettingsSection
{
    DataSources,
    Pricing,
    BudgetAndCache,
    FloatingHud,
    About
}

public sealed record SettingsDialogResult(
    AnalysisOptions UpdatedAnalysisOptions,
    bool AnalysisOptionsChanged,
    double DailyBudgetUsd,
    bool CapsuleVisible,
    HudPinMode HudPinMode,
    bool HudEdgeAutoHide,
    bool HudClickThrough,
    bool HudLockPosition,
    bool HudAutoHideFullscreen,
    double HudOpacity,
    bool StartWithWindows);

public sealed class SettingsDialog : Form
{
    private const float LogicalWidth = 888f;
    private const float LogicalHeight = 636f;
    private const float MinLogicalWidth = 760f;
    private const float MinLogicalHeight = 510f;
    private const float TitleBarHeight = 46f;
    private const float SidebarWidth = 178f;
    private const float FooterHeight = 56f;

    private readonly AnalysisOptions _initialAnalysis;
    private readonly AppSettings _initialAppSettings;
    private readonly Icon _appIcon; // 外部传入，绝不在此窗体中 Dispose
    private readonly bool _isCodexProbing;
    private readonly Action? _onRescanRequested;
    private readonly bool _saveAnalysisToDisk;
    private readonly string? _corruptConfigWarning;
    private readonly bool _hasCorruptedConfigWarning;
    private readonly string? _corruptSettingsWarning;
    private readonly bool _hasCorruptedSettingsWarning;

    private readonly ThemedToolTip _toolTip;
    private readonly List<Font> _ownedFonts = [];
    private readonly List<(Control Target, float LogicalSize, bool IsMono, FontStyle Style)> _dpiFontBindings = [];
    private readonly List<Action<int>> _dpiRelayoutCallbacks = [];
    private readonly DialogWheelFilter _wheelFilter;

    private TokenSnapshot? _latestSnapshot;
    private SettingsSection _activeSection;
    private bool _suppressUiEvents;

    // 壳体区域
    private readonly Panel _titleBar;
    private readonly WindowChromeButton _closeTitleBtn;
    private readonly AlertBannerPanel? _corruptBanner;
    private readonly Panel _bodyPanel;
    private readonly Panel _sidebarPanel;
    private readonly Panel _contentContainer;
    private readonly Panel _footerBar;
    private readonly Label _footerStatusLabel;
    private readonly ThemedActionButton _resetButton;
    private readonly ThemedActionButton _cancelButton;
    private readonly ThemedActionButton _saveButton;

    // 左侧导航与右侧五页
    private readonly Dictionary<SettingsSection, SectionNavButton> _navButtons = new();
    private readonly Dictionary<SettingsSection, ScrollableSectionHost> _sectionHosts = new();

    // ===== 分区 1：数据源 =====
    private readonly Dictionary<ToolSource, SourceDiagnosticCard> _diagCards = new();
    private ThemedActionButton _rescanButton = null!;
    private Label _diagSummaryLabel = null!;
    private AlertBannerPanel _diagWarningsBanner = null!;
    private Label _diagWarningsText = null!;
    private AlertBannerPanel _codexProbingBanner = null!;
    private AlertBannerPanel _codexChangedBanner = null!;
    private ThemedTextField _codexHomeField = null!;
    private ThemedActionButton _codexBrowseBtn = null!;
    private ThemedActionButton _codexAutoBtn = null!;
    private ThemedTextField _claudeHomeField = null!;
    private ThemedTextField _antigravityHomeField = null!;
    private ThemedTextField _dshLedgerField = null!;
    private ThemedTextField _magpieLogField = null!;
    private readonly Dictionary<ThemedTextField, Label> _pathHintLabels = new();

    // 复用型列表行字体（由 _ownedFonts 统一释放，支持跨显示器 DPI 变化时安全重建）
    private Font _rowMonoBoldFont;
    private Font _rowMonoRegFont;
    private Font _rowMonoSmallFont;
    private Font _rowUiRegFont;

    // ===== 分区 2：模型费率 =====
    private readonly Dictionary<string, ModelPriceDraft> _priceDrafts = new(StringComparer.OrdinalIgnoreCase);
    private FlowLayoutPanel _detectedModelsFlow = null!;
    private Label _detectedModelsEmptyLabel = null!;
    private Panel _customPricesListPanel = null!;
    private ThemedTextField _priceModelNameField = null!;
    private AlertBannerPanel _priceFreeModelWarningBanner = null!;
    private ThemedTextField _priceInputField = null!;
    private ThemedTextField _priceReadField = null!;
    private ThemedTextField _priceWriteField = null!;
    private ThemedTextField _priceOutputField = null!;
    private Label _priceEditorErrorLabel = null!;
    private ThemedActionButton _priceApplyBtn = null!;
    private ThemedActionButton _priceFillBuiltinBtn = null!;
    private ThemedActionButton _priceClearEditorBtn = null!;
    private Label _previewCostValueLabel = null!;
    private Label _previewSavedBadgeLabel = null!;
    private Label _previewDetailLabel = null!;
    private string? _editingPriceModelKey;

    // ===== 分区 3：预算及缓存 =====
    private ThemedTextField _dailyBudgetField = null!;
    private Label _dailyBudgetErrorLabel = null!;
    private ThemedToggleSwitch _budgetAlertsToggle = null!;
    private ThemedTextField _defaultCacheField = null!;
    private Label _defaultCacheHintLabel = null!;
    private readonly Dictionary<string, int> _cacheSecondsDrafts = new(StringComparer.OrdinalIgnoreCase);
    private Panel _cacheOverridesListPanel = null!;
    private ThemedTextField _cacheModelField = null!;
    private ThemedTextField _cacheSecondsField = null!;
    private Label _cacheEditorErrorLabel = null!;

    // ===== 分区 4：悬浮窗 =====
    private HudMetric _selectedHudMetric;
    private readonly Dictionary<HudMetric, HudMetricOptionCard> _hudMetricCards = new();
    private ThemedToggleSwitch _capsuleVisibleToggle = null!;
    private HudPinMode _selectedPinMode;
    private ThemedActionButton _pinAlwaysOnTopBtn = null!;
    private ThemedActionButton _pinToDesktopBtn = null!;
    private ThemedToggleSwitch _edgeAutoHideToggle = null!;
    private ThemedToggleSwitch _clickThroughToggle = null!;
    private ThemedToggleSwitch _lockPositionToggle = null!;
    private ThemedToggleSwitch _autoHideFullscreenToggle = null!;
    private ThemedToggleSwitch _startWithWindowsToggle = null!;
    private ThemedSlider _opacitySlider = null!;
    private Label _opacityValueLabel = null!;

    // ===== 分区 5：关于 =====
    private Label _aboutAnalysisPathLabel = null!;
    private Label _aboutSettingsPathLabel = null!;

    /// <summary>
    /// 供测试或隔离环境覆写 analysis.json 保存路径；为 null 时使用 AnalysisOptions.DefaultPath。
    /// </summary>
    public string? AnalysisOptionsPathOverride { get; set; }

    public SettingsDialogResult? Result { get; private set; }

    /// <summary>
    /// 若原 settings.json 损坏，用户是否在保存时明确二次确认备份并重建。
    /// </summary>
    public bool ConfirmedOverwriteCorruptedSettings { get; private set; }

    public SettingsDialog(
        AnalysisOptions currentAnalysis,
        AppSettings currentAppSettings,
        TokenSnapshot? latestSnapshot,
        Icon appIcon,
        SettingsSection initialSection = SettingsSection.DataSources,
        bool isCodexProbing = false,
        Action? onRescanRequested = null,
        bool saveAnalysisToDisk = true,
        string? settingsLoadWarning = null)
    {
        _initialAnalysis = currentAnalysis ?? new AnalysisOptions();
        _initialAppSettings = currentAppSettings ?? new AppSettings();
        _latestSnapshot = latestSnapshot;
        _appIcon = appIcon ?? throw new ArgumentNullException(nameof(appIcon));
        _isCodexProbing = isCodexProbing;
        _onRescanRequested = onRescanRequested;
        _saveAnalysisToDisk = saveAnalysisToDisk;
        _activeSection = initialSection;

        // 检查配置损坏警告（analysis.json 与 settings.json 分别追踪，互不静默覆盖）
        string? diskWarning = null;
        if (string.IsNullOrWhiteSpace(_initialAnalysis.Warning) && _saveAnalysisToDisk)
        {
            diskWarning = AnalysisOptions.Load().Warning;
        }
        _corruptConfigWarning = !string.IsNullOrWhiteSpace(_initialAnalysis.Warning)
            ? _initialAnalysis.Warning
            : diskWarning;
        _hasCorruptedConfigWarning = !string.IsNullOrWhiteSpace(_corruptConfigWarning);
        _corruptSettingsWarning = string.IsNullOrWhiteSpace(settingsLoadWarning) ? null : settingsLoadWarning.Trim();
        _hasCorruptedSettingsWarning = !string.IsNullOrWhiteSpace(_corruptSettingsWarning);

        _toolTip = new ThemedToolTip
        {
            AutoPopDelay = 10000,
            InitialDelay = 240,
            ReshowDelay = 100
        };

        Text = "偏好设置 · Tokra";
        Icon = _appIcon;
        FormBorderStyle = FormBorderStyle.None;
        DialogBackdrop.Attach(this);
        BackColor = DarkPalette.WindowBg;
        ForeColor = DarkPalette.TextPrimary;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Padding = new Padding(1);
        ShowInTaskbar = false;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);

        int dpi = DeviceDpi;
        _rowMonoBoldFont = TrackFont(DarkPalette.CreateMonoPixelFont(12.5f, dpi, FontStyle.Bold));
        _rowMonoRegFont = TrackFont(DarkPalette.CreateMonoPixelFont(12f, dpi));
        _rowMonoSmallFont = TrackFont(DarkPalette.CreateMonoPixelFont(11.5f, dpi));
        _rowUiRegFont = TrackFont(DarkPalette.CreateUiPixelFont(12f, dpi));

        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int initW = Math.Min(DarkPalette.S(LogicalWidth, dpi), (int)(work.Width * 0.92));
        int initH = Math.Min(DarkPalette.S(LogicalHeight, dpi), (int)(work.Height * 0.90));
        MinimumSize = new Size(DarkPalette.S(MinLogicalWidth, dpi), DarkPalette.S(MinLogicalHeight, dpi));
        Size = new Size(Math.Max(MinimumSize.Width, initW), Math.Max(MinimumSize.Height, initH));

        // 1. 顶部无边框标题栏
        _titleBar = new DoubleBufferedPanel
        {
            Dock = DockStyle.Top,
            Height = DarkPalette.S(TitleBarHeight, dpi),
            BackColor = DarkPalette.HeaderBg
        };
        _titleBar.Paint += PaintTitleBar;
        _titleBar.MouseDown += OnTitleBarMouseDown;

        _closeTitleBtn = new WindowChromeButton(WindowChromeKind.Close)
        {
            Size = new Size(DarkPalette.S(28, dpi), DarkPalette.S(28, dpi)),
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        };
        _closeTitleBtn.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };
        _toolTip.SetToolTip(_closeTitleBtn, "关闭设置窗口 (Esc)");
        _titleBar.Controls.Add(_closeTitleBtn);
        _titleBar.Resize += (_, _) => PositionTitleBarControls();

        // 2. 配置损坏防覆盖警示横幅（条件创建）
        if (_hasCorruptedConfigWarning || _hasCorruptedSettingsWarning)
        {
            _corruptBanner = BuildCorruptConfigBanner(dpi);
        }

        // 3. 底部固定操作栏
        _footerBar = new DoubleBufferedPanel
        {
            Dock = DockStyle.Bottom,
            Height = DarkPalette.S(FooterHeight, dpi),
            BackColor = DarkPalette.HeaderBg
        };
        _footerBar.Paint += (_, e) =>
        {
            using var line = new Pen(DarkPalette.Border, 1f);
            e.Graphics.DrawLine(line, 0, 0, _footerBar.Width, 0);
        };

        _footerStatusLabel = new Label
        {
            AutoSize = false,
            BackColor = Color.Transparent,
            ForeColor = DarkPalette.TextSecondary,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        BindDpiFont(_footerStatusLabel, 12f);

        _resetButton = new ThemedActionButton("撤销本次修改", ActionButtonStyle.Ghost)
        {
            Enabled = false
        };
        _resetButton.Click += (_, _) => ResetToInitialValues();
        _toolTip.SetToolTip(_resetButton, "将全部表单恢复为打开设置时的初始值");

        _cancelButton = new ThemedActionButton("取消", ActionButtonStyle.Secondary);
        _cancelButton.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        _saveButton = new ThemedActionButton("保存并应用", ActionButtonStyle.Primary);
        _saveButton.Click += (_, _) => TrySaveAndClose();

        _footerBar.Controls.AddRange([_footerStatusLabel, _resetButton, _cancelButton, _saveButton]);
        _footerBar.Resize += (_, _) => LayoutFooterControls();

        // 4. 中间双栏主体（左侧导航 + 右侧滚动区）
        _bodyPanel = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkPalette.WindowBg
        };

        _sidebarPanel = new DoubleBufferedPanel
        {
            Dock = DockStyle.Left,
            Width = DarkPalette.S(SidebarWidth, dpi),
            BackColor = DarkPalette.SurfaceAlt,
            Padding = new Padding(DarkPalette.S(10, dpi), DarkPalette.S(12, dpi), DarkPalette.S(10, dpi), DarkPalette.S(12, dpi))
        };
        _sidebarPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkPalette.Border, 1f);
            e.Graphics.DrawLine(pen, _sidebarPanel.Width - 1, 0, _sidebarPanel.Width - 1, _sidebarPanel.Height);
        };

        _contentContainer = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkPalette.WindowBg
        };

        BuildSidebarNavigation(dpi);
        BuildAllSectionPages(dpi);

        _bodyPanel.Controls.Add(_contentContainer);
        _bodyPanel.Controls.Add(_sidebarPanel);

        // WinForms Dock 添加顺序：Fill 最先，其次 Top/Bottom（倒序决定最外层）
        Controls.Add(_bodyPanel);
        if (_corruptBanner is not null)
        {
            Controls.Add(_corruptBanner);
        }
        Controls.Add(_footerBar);
        Controls.Add(_titleBar);

        // 加载初始数据并刷新诊断与状态
        LoadInitialStateIntoControls();
        UpdateSnapshotDiagnostics(_latestSnapshot);
        SelectSection(initialSection);
        PositionTitleBarControls();
        LayoutFooterControls();
        RefreshValidationAndFooter();

        _wheelFilter = new DialogWheelFilter(this, GetActiveScrollHost);
        Application.AddMessageFilter(_wheelFilter);
    }

    public void SelectSection(SettingsSection section)
    {
        if (!Enum.IsDefined(section))
        {
            section = SettingsSection.DataSources;
        }

        _activeSection = section;
        foreach (var (sec, btn) in _navButtons)
        {
            btn.IsSelected = sec == section;
        }

        foreach (var (sec, host) in _sectionHosts)
        {
            bool visible = sec == section;
            if (host.Visible != visible)
            {
                host.Visible = visible;
            }

            if (visible)
            {
                host.AutoScrollPosition = Point.Empty;
                host.PerformSectionLayout();
            }
        }
    }

    public void UpdateSnapshotDiagnostics(TokenSnapshot? snapshot)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => UpdateSnapshotDiagnostics(snapshot)));
            return;
        }

        _latestSnapshot = snapshot;
        RefreshDiagnosticsUi();
        RefreshDetectedModelsUi();
        RefreshValidationAndFooter();
    }

    // ==================== 壳体绘制与生命周期 ====================

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: false);
        foreach (var host in _sectionHosts.Values)
        {
            if (host.IsHandleCreated)
            {
                DarkPalette.ApplyDarkScrollBars(host.Handle);
            }
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        PerformLayout();
        PositionTitleBarControls();
        LayoutFooterControls();
        if (_sectionHosts.TryGetValue(_activeSection, out var host))
        {
            host.PerformSectionLayout();
        }
        Invalidate(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(DarkPalette.BorderApp, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        int dpi = DeviceDpi;
        MinimumSize = new Size(DarkPalette.S(MinLogicalWidth, dpi), DarkPalette.S(MinLogicalHeight, dpi));
        _titleBar.Height = DarkPalette.S(TitleBarHeight, dpi);
        _footerBar.Height = DarkPalette.S(FooterHeight, dpi);
        _sidebarPanel.Width = DarkPalette.S(SidebarWidth, dpi);
        _sidebarPanel.Padding = new Padding(DarkPalette.S(10, dpi), DarkPalette.S(12, dpi), DarkPalette.S(10, dpi), DarkPalette.S(12, dpi));
        if (_corruptBanner is not null)
        {
            _corruptBanner.Height = DarkPalette.S(60, dpi);
        }

        // 1. 重建全部已绑定标签字体与动态列表复用字体（先赋新字体再释放旧字体，且完整保留所有表单输入）
        RebuildAllDpiFonts(dpi);

        // 2. 更新侧栏导航按钮、自定义控件字体/高度与各分区子行布局
        LayoutSidebarNavigation(dpi);
        ApplyDpiToSubtree(this, dpi);
        foreach (Action<int> relayout in _dpiRelayoutCallbacks)
        {
            relayout(dpi);
        }

        // 3. 刷新动态列表与模型快捷胶囊（绝不重置输入框草稿）
        RebuildCustomPricesList();
        RebuildCacheOverridesList();
        RefreshDetectedModelsUi();

        // 4. 更新全部滚动宿主与当前布局
        foreach (var host in _sectionHosts.Values)
        {
            host.UpdateDpi(dpi);
        }

        PositionTitleBarControls();
        LayoutFooterControls();
        PerformLayout();
        Invalidate(true);
    }

    private void RebuildAllDpiFonts(int dpi)
    {
        var oldFonts = new List<Font>(_ownedFonts);
        _ownedFonts.Clear();

        _rowMonoBoldFont = TrackFont(DarkPalette.CreateMonoPixelFont(12.5f, dpi, FontStyle.Bold));
        _rowMonoRegFont = TrackFont(DarkPalette.CreateMonoPixelFont(12f, dpi));
        _rowMonoSmallFont = TrackFont(DarkPalette.CreateMonoPixelFont(11.5f, dpi));
        _rowUiRegFont = TrackFont(DarkPalette.CreateUiPixelFont(12f, dpi));

        for (int i = _dpiFontBindings.Count - 1; i >= 0; i--)
        {
            var (target, logicalSize, isMono, style) = _dpiFontBindings[i];
            if (target.IsDisposed)
            {
                _dpiFontBindings.RemoveAt(i);
                continue;
            }

            Font nextFont = isMono
                ? TrackFont(DarkPalette.CreateMonoPixelFont(logicalSize, dpi, style))
                : TrackFont(DarkPalette.CreateUiPixelFont(logicalSize, dpi, style));
            target.Font = nextFont;
        }

        foreach (Font oldFont in oldFonts)
        {
            oldFont.Dispose();
        }
    }

    private static void ApplyDpiToSubtree(Control root, int dpi)
    {
        foreach (Control child in root.Controls)
        {
            if (child.IsDisposed)
            {
                continue;
            }

            switch (child)
            {
                case ThemedTextField tf:
                    tf.UpdateDpiFont(dpi);
                    break;
                case ThemedToggleSwitch toggle:
                    toggle.UpdateDpi(dpi);
                    break;
                case ThemedCardPanel card:
                    card.Padding = new Padding(DarkPalette.S(16, dpi), DarkPalette.S(14, dpi), DarkPalette.S(16, dpi), DarkPalette.S(14, dpi));
                    break;
            }

            if (child.HasChildren)
            {
                ApplyDpiToSubtree(child, dpi);
            }
        }
    }

    private void LayoutSidebarNavigation(int dpi)
    {
        int y = DarkPalette.S(12, dpi);
        int x = DarkPalette.S(10, dpi);
        int w = DarkPalette.S(SidebarWidth - 20f, dpi);
        int h = DarkPalette.S(48, dpi);
        int gap = DarkPalette.S(6, dpi);

        SettingsSection[] order =
        [
            SettingsSection.DataSources,
            SettingsSection.Pricing,
            SettingsSection.BudgetAndCache,
            SettingsSection.FloatingHud,
            SettingsSection.About
        ];
        foreach (SettingsSection section in order)
        {
            if (_navButtons.TryGetValue(section, out var btn))
            {
                btn.Bounds = new Rectangle(x, y, w, h);
                y += h + gap;
            }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        if (e.Control && !e.Alt)
        {
            switch (e.KeyCode)
            {
                case Keys.D1: SelectSection(SettingsSection.DataSources); e.Handled = true; return;
                case Keys.D2: SelectSection(SettingsSection.Pricing); e.Handled = true; return;
                case Keys.D3: SelectSection(SettingsSection.BudgetAndCache); e.Handled = true; return;
                case Keys.D4: SelectSection(SettingsSection.FloatingHud); e.Handled = true; return;
                case Keys.D5: SelectSection(SettingsSection.About); e.Handled = true; return;
                case Keys.S: TrySaveAndClose(); e.Handled = true; return;
            }
        }

        base.OnKeyDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(_wheelFilter);
            _toolTip.Dispose();
        }

        base.Dispose(disposing);

        if (disposing)
        {
            foreach (Font f in _ownedFonts)
            {
                f.Dispose();
            }
            _ownedFonts.Clear();
        }
    }

    private Font TrackFont(Font font)
    {
        _ownedFonts.Add(font);
        return font;
    }

    private void BindDpiFont(Control target, float logicalSize, bool isMono = false, FontStyle style = FontStyle.Regular)
    {
        int dpi = DeviceDpi;
        Font font = isMono
            ? TrackFont(DarkPalette.CreateMonoPixelFont(logicalSize, dpi, style))
            : TrackFont(DarkPalette.CreateUiPixelFont(logicalSize, dpi, style));
        target.Font = font;
        _dpiFontBindings.Add((target, logicalSize, isMono, style));
    }

    private ScrollableSectionHost? GetActiveScrollHost()
    {
        return _sectionHosts.TryGetValue(_activeSection, out var host) ? host : null;
    }

    private void PositionTitleBarControls()
    {
        int dpi = DeviceDpi;
        int pad = DarkPalette.S(12, dpi);
        int btnSize = DarkPalette.S(28, dpi);
        _closeTitleBtn.Bounds = new Rectangle(
            _titleBar.ClientSize.Width - pad - btnSize,
            (_titleBar.ClientSize.Height - btnSize) / 2,
            btnSize,
            btnSize);
    }

    private void LayoutFooterControls()
    {
        int dpi = DeviceDpi;
        int padX = DarkPalette.S(18, dpi);
        int gap = DarkPalette.S(8, dpi);
        int btnH = DarkPalette.S(32, dpi);
        int btnY = (_footerBar.ClientSize.Height - btnH) / 2;

        int saveW = Math.Max(DarkPalette.S(106, dpi), _saveButton.GetPreferredWidth(dpi));
        int cancelW = DarkPalette.S(76, dpi);
        int resetW = DarkPalette.S(106, dpi);

        int right = _footerBar.ClientSize.Width - padX;
        _saveButton.Bounds = new Rectangle(right - saveW, btnY, saveW, btnH);
        right = _saveButton.Left - gap;

        _cancelButton.Bounds = new Rectangle(right - cancelW, btnY, cancelW, btnH);
        right = _cancelButton.Left - gap;

        _resetButton.Bounds = new Rectangle(right - resetW, btnY, resetW, btnH);

        int statusW = Math.Max(40, _resetButton.Left - padX - DarkPalette.S(12, dpi));
        _footerStatusLabel.Bounds = new Rectangle(padX, btnY, statusW, btnH);
    }

    private void PaintTitleBar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        using (var bg = new SolidBrush(DarkPalette.HeaderBg))
        {
            g.FillRectangle(bg, _titleBar.ClientRectangle);
        }

        using (var line = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(line, 0, _titleBar.Height - 1, _titleBar.Width, _titleBar.Height - 1);
        }

        float padX = DarkPalette.Sf(16f, dpi);
        float logoSize = DarkPalette.Sf(22f, dpi);
        var logoRect = new RectangleF(padX, (_titleBar.Height - logoSize) * 0.5f, logoSize, logoSize);
        DarkPalette.PaintAppLogo(g, logoRect, dpi);

        float curX = logoRect.Right + DarkPalette.Sf(10f, dpi);
        using var titleFont = DarkPalette.CreateUiPixelFont(13.5f, dpi, FontStyle.Bold);
        using var subFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
        using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var subBrush = new SolidBrush(DarkPalette.TextMuted);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        const string title = "偏好设置";
        float titleW = g.MeasureString(title, titleFont, 220, StringFormat.GenericTypographic).Width;
        g.DrawString(title, titleFont, titleBrush, new RectangleF(curX, 0, titleW + 6f, _titleBar.Height), sf);
        curX += titleW + DarkPalette.Sf(10f, dpi);

        string badge = $"Tokra · {DarkPalette.Current.DisplayName}";
        float badgeTextW = g.MeasureString(badge, subFont, 260, StringFormat.GenericTypographic).Width;
        float pillW = badgeTextW + DarkPalette.Sf(14f, dpi);
        float pillH = DarkPalette.Sf(20f, dpi);
        var pillRect = new RectangleF(curX, (_titleBar.Height - pillH) * 0.5f, pillW, pillH);
        using (var pBg = new SolidBrush(DarkPalette.SubtleBg))
        using (var pBd = new Pen(DarkPalette.Border, 1f))
        {
            DarkPalette.FillRoundedRect(g, pBg, pillRect, pillH * 0.5f);
            DarkPalette.DrawRoundedRect(g, pBd, pillRect, pillH * 0.5f);
        }
        using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(badge, subFont, subBrush, pillRect, sfC);
    }

    private void OnTitleBarMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !IsHandleCreated)
        {
            return;
        }

        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    private AlertBannerPanel BuildCorruptConfigBanner(int dpi)
    {
        var banner = new AlertBannerPanel(AlertSeverity.Danger, dockedFlat: true)
        {
            Dock = DockStyle.Top,
            Height = DarkPalette.S(60, dpi),
            Padding = new Padding(DarkPalette.S(16, dpi), DarkPalette.S(8, dpi), DarkPalette.S(16, dpi), DarkPalette.S(8, dpi))
        };

        var openDirBtn = new ThemedActionButton("打开配置目录", ActionButtonStyle.Secondary)
        {
            Dock = DockStyle.Right,
            Width = DarkPalette.S(102, dpi)
        };
        openDirBtn.Click += (_, _) => OpenConfigDirectory();

        var textPanel = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 0, DarkPalette.S(12, dpi), 0)
        };

        string bannerTitle;
        string bannerDetail;
        if (_hasCorruptedConfigWarning && _hasCorruptedSettingsWarning)
        {
            bannerTitle = "检测到 analysis.json 与 settings.json 解析异常，已临时使用默认值（未自动覆盖原文件）";
            bannerDetail = $"{_corruptConfigWarning}  |  {_corruptSettingsWarning}";
        }
        else if (_hasCorruptedConfigWarning)
        {
            bannerTitle = "检测到 analysis.json 解析异常，已使用默认值回退（未自动覆盖原文件）";
            bannerDetail = $"{_corruptConfigWarning}  仅当您主动修改配置并二次确认后才会覆盖原文件。";
        }
        else
        {
            bannerTitle = "检测到 settings.json 解析异常，已临时使用默认值（未自动覆盖原文件）";
            bannerDetail = $"{_corruptSettingsWarning}  在偏好设置中点击保存并二次确认后，将自动备份原文件并重建配置。";
        }

        var titleLbl = new Label
        {
            Text = bannerTitle,
            ForeColor = DarkPalette.DangerRed,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            Height = DarkPalette.S(20, dpi),
            AutoEllipsis = true
        };
        BindDpiFont(titleLbl, 13f, isMono: false, style: FontStyle.Bold);

        var detailLbl = new Label
        {
            Text = bannerDetail,
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill,
            AutoEllipsis = true
        };
        BindDpiFont(detailLbl, 12f);
        _toolTip.SetToolTip(detailLbl, bannerDetail);

        textPanel.Controls.Add(detailLbl);
        textPanel.Controls.Add(titleLbl);

        var btnWrap = new DoubleBufferedPanel
        {
            Dock = DockStyle.Right,
            Width = DarkPalette.S(108, dpi),
            BackColor = Color.Transparent,
            Padding = new Padding(0, DarkPalette.S(7, dpi), 0, DarkPalette.S(7, dpi))
        };
        openDirBtn.Dock = DockStyle.Fill;
        btnWrap.Controls.Add(openDirBtn);

        banner.Controls.Add(textPanel);
        banner.Controls.Add(btnWrap);
        return banner;
    }

    // ==================== 左侧导航 ====================

    private void BuildSidebarNavigation(int dpi)
    {
        (SettingsSection Section, string Title, string Sub, NavIconKind Icon)[] items =
        [
            (SettingsSection.DataSources, "数据源", "日志路径与扫描诊断", NavIconKind.DataSources),
            (SettingsSection.Pricing, "模型费率", "单价与费用试算", NavIconKind.Pricing),
            (SettingsSection.BudgetAndCache, "预算及缓存", "预算提醒与缓存", NavIconKind.Budget),
            (SettingsSection.FloatingHud, "悬浮窗", "悬浮指标与交互", NavIconKind.Hud),
            (SettingsSection.About, "关于与零遥测", "隐私承诺与快捷键", NavIconKind.About)
        ];

        int y = DarkPalette.S(12, dpi);
        int x = DarkPalette.S(10, dpi);
        int w = DarkPalette.S(SidebarWidth - 20f, dpi);
        int h = DarkPalette.S(48, dpi);
        int gap = DarkPalette.S(6, dpi);

        foreach (var (section, title, sub, icon) in items)
        {
            var btn = new SectionNavButton(title, sub, icon)
            {
                Location = new Point(x, y),
                Size = new Size(w, h)
            };
            SettingsSection captured = section;
            btn.Click += (_, _) => SelectSection(captured);
            _navButtons[section] = btn;
            _sidebarPanel.Controls.Add(btn);
            y += h + gap;
        }

        // 侧边栏底部零遥测微徽章
        var footNote = new Label
        {
            Text = "100% 本地解析 · 零遥测",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Bottom,
            Height = DarkPalette.S(28, dpi)
        };
        BindDpiFont(footNote, 12f);
        _sidebarPanel.Controls.Add(footNote);
    }

    // ==================== 构建 5 个右侧分区 ====================

    private void BuildAllSectionPages(int dpi)
    {
        foreach (SettingsSection sec in Enum.GetValues<SettingsSection>())
        {
            var host = new ScrollableSectionHost(dpi)
            {
                Dock = DockStyle.Fill,
                Visible = false
            };
            _sectionHosts[sec] = host;
            _contentContainer.Controls.Add(host);
        }

        BuildDataSourcesPage(_sectionHosts[SettingsSection.DataSources], dpi);
        BuildPricingPage(_sectionHosts[SettingsSection.Pricing], dpi);
        BuildBudgetAndCachePage(_sectionHosts[SettingsSection.BudgetAndCache], dpi);
        BuildFloatingHudPage(_sectionHosts[SettingsSection.FloatingHud], dpi);
        BuildAboutPage(_sectionHosts[SettingsSection.About], dpi);
    }

    // -------------------- 分区 1：数据源 --------------------

    private void BuildDataSourcesPage(ScrollableSectionHost host, int dpi)
    {
        host.AddHeader("数据源与本地诊断", "查看各工具的日志采集状态。可指定目录或文件路径，留空自动识别。");

        // 卡片 1：实时加载状态与 4 工具诊断卡
        var diagCard = CreateCard(dpi);
        var diagTop = new DoubleBufferedPanel { Height = DarkPalette.S(32, dpi), BackColor = Color.Transparent };
        var diagTitle = new Label
        {
            Text = "本次加载状态诊断",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, DarkPalette.S(4, dpi))
        };
        BindDpiFont(diagTitle, 13.5f, style: FontStyle.Bold);
        _diagSummaryLabel = new Label
        {
            Text = "尚未载入快照",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(DarkPalette.S(118, dpi), DarkPalette.S(6, dpi))
        };
        BindDpiFont(_diagSummaryLabel, 12.5f);

        _rescanButton = new ThemedActionButton("重新扫描", ActionButtonStyle.Secondary)
        {
            Size = new Size(DarkPalette.S(86, dpi), DarkPalette.S(28, dpi)),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Enabled = _onRescanRequested is not null
        };
        _rescanButton.Click += (_, _) =>
        {
            if (_onRescanRequested is null)
            {
                return;
            }

            _diagSummaryLabel.Text = "已触发重新扫描，等待更新...";
            _onRescanRequested.Invoke();
        };
        _toolTip.SetToolTip(_rescanButton, _onRescanRequested is not null
            ? "重新扫描全部已配置的本地数据源日志"
            : "当前打开方式未绑定实时重扫回调");

        diagTop.Controls.AddRange([diagTitle, _diagSummaryLabel, _rescanButton]);
        void LayoutDiagTop(int curDpi)
        {
            diagTop.Height = DarkPalette.S(32, curDpi);
            diagTitle.Location = new Point(0, DarkPalette.S(4, curDpi));
            _diagSummaryLabel.Location = new Point(diagTitle.Right + DarkPalette.S(10, curDpi), DarkPalette.S(6, curDpi));
            _rescanButton.Size = new Size(DarkPalette.S(86, curDpi), DarkPalette.S(28, curDpi));
            _rescanButton.Location = new Point(diagTop.Width - _rescanButton.Width, 0);
        }
        diagTop.Resize += (_, _) => LayoutDiagTop(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutDiagTop);

        var gridPanel = new DoubleBufferedPanel
        {
            Height = DarkPalette.S(198, dpi),
            BackColor = Color.Transparent
        };
        ToolSource[] tools = [ToolSource.Antigravity, ToolSource.Codex, ToolSource.Dsh, ToolSource.ClaudeCode];
        foreach (ToolSource tool in tools)
        {
            var card = new SourceDiagnosticCard(tool, _toolTip);
            _diagCards[tool] = card;
            gridPanel.Controls.Add(card);
        }
        gridPanel.Resize += (_, _) => LayoutDiagnosticGrid(gridPanel, DeviceDpi);
        _dpiRelayoutCallbacks.Add(d => LayoutDiagnosticGrid(gridPanel, d));

        _diagWarningsBanner = new AlertBannerPanel(AlertSeverity.Warning)
        {
            Visible = false,
            Padding = new Padding(DarkPalette.S(10, dpi), DarkPalette.S(8, dpi), DarkPalette.S(10, dpi), DarkPalette.S(8, dpi))
        };
        _diagWarningsText = new Label
        {
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill
        };
        BindDpiFont(_diagWarningsText, 12f);
        _diagWarningsBanner.Controls.Add(_diagWarningsText);

        AddVerticalStack(diagCard, dpi, [diagTop, gridPanel, _diagWarningsBanner], gap: 10);
        host.AddSectionItem(diagCard);

        // 卡片 2：路径配置与安全提醒
        var pathCard = CreateCard(dpi);
        var pathHeader = CreateSectionSubTitle("自定义数据源路径（可选）", "绝对路径，留空自动识别。只读识别登录方式，不显示、复制或上传明文密钥或令牌。", dpi);

        _codexProbingBanner = CreateAlertMessageBanner(
            AlertSeverity.Danger,
            "正在进行模型体检：当前已禁止切换 CodexHome 目录，请先等待或取消正在进行的模型体检。",
            dpi);
        _codexProbingBanner.Visible = _isCodexProbing;

        _codexChangedBanner = CreateAlertMessageBanner(
            AlertSeverity.Warning,
            "CodexHome 变更提示：该目录同时决定 Codex 日志读取、模型体检配置与手动 CLI 的登录环境。保存前将再次确认；Tokra 仅只读识别登录方式，绝不展示、复制或上传任何 API Key / Token 明文。",
            dpi);
        _codexChangedBanner.Visible = false;

        var defaultPaths = DataSourcePaths.CreateDefault();
        var codexRow = BuildPathRow(
            "CodexHome",
            "Codex 根目录（同时决定日志、体检配置与手动 CLI 登录环境）",
            $"自动识别：{DataSourcePaths.ResolveCodexHome()}",
            isFile: false,
            fileFilter: null,
            dpi,
            out _codexHomeField,
            out _codexBrowseBtn,
            out _codexAutoBtn);

        if (_isCodexProbing)
        {
            _codexHomeField.ReadOnly = true;
            _codexHomeField.Enabled = false;
            _codexBrowseBtn.Enabled = false;
            _codexAutoBtn.Enabled = false;
            _toolTip.SetToolTip(_codexBrowseBtn, "正在进行模型体检，禁止切换 CodexHome");
        }

        string claudeAutoRoot = Path.GetDirectoryName(defaultPaths.ClaudeProjectsDir) ?? defaultPaths.ClaudeProjectsDir;
        var claudeRow = BuildPathRow(
            "ClaudeHome",
            "Claude Code 根目录（包含 projects / sessions / history.jsonl）",
            $"自动识别：{claudeAutoRoot}",
            isFile: false,
            fileFilter: null,
            dpi,
            out _claudeHomeField,
            out _,
            out _);

        string agAutoRoot = Path.GetDirectoryName(defaultPaths.AntigravityConversationsDir) ?? defaultPaths.AntigravityConversationsDir;
        var agRow = BuildPathRow(
            "AntigravityHome",
            "含 conversations 和 conversation_summaries.db 的根目录",
            $"自动识别：{agAutoRoot}",
            isFile: false,
            fileFilter: null,
            dpi,
            out _antigravityHomeField,
            out _,
            out _);

        var dshRow = BuildPathRow(
            "DshLedger",
            "dsh 账本文件（ledger.json）",
            $"自动识别：{defaultPaths.DshLedgerPath}",
            isFile: true,
            fileFilter: "JSON 文件 (*.json;*.jsonl)|*.json;*.jsonl|所有文件 (*.*)|*.*",
            dpi,
            out _dshLedgerField,
            out _,
            out _);

        var magpieRow = BuildPathRow(
            "MagpieLog",
            "Magpie 用量日志文件（usage.jsonl）",
            $"自动识别：{defaultPaths.MagpieUsagePath}",
            isFile: true,
            fileFilter: "JSONL / JSON 文件 (*.jsonl;*.json)|*.jsonl;*.json|所有文件 (*.*)|*.*",
            dpi,
            out _magpieLogField,
            out _,
            out _);

        AddVerticalStack(pathCard, dpi,
            [pathHeader, _codexProbingBanner, _codexChangedBanner, codexRow, claudeRow, agRow, dshRow, magpieRow],
            gap: 10);
        host.AddSectionItem(pathCard);
    }

    private void LayoutDiagnosticGrid(Panel gridPanel, int dpi)
    {
        int gap = DarkPalette.S(10, dpi);
        int cellW = Math.Max(140, (gridPanel.ClientSize.Width - gap) / 2);
        int cellH = DarkPalette.S(120, dpi);

        ToolSource[] order = [ToolSource.Antigravity, ToolSource.Codex, ToolSource.Dsh, ToolSource.ClaudeCode];
        for (int i = 0; i < order.Length; i++)
        {
            if (!_diagCards.TryGetValue(order[i], out var card))
            {
                continue;
            }

            int col = i % 2;
            int row = i / 2;
            card.Bounds = new Rectangle(col * (cellW + gap), row * (cellH + gap), cellW, cellH);
        }

        int neededH = cellH * 2 + gap;
        if (gridPanel.Height != neededH)
        {
            gridPanel.Height = neededH;
        }
    }

    private Panel BuildPathRow(
        string labelText,
        string subtitle,
        string placeholder,
        bool isFile,
        string? fileFilter,
        int dpi,
        out ThemedTextField field,
        out ThemedActionButton browseBtn,
        out ThemedActionButton autoBtn)
    {
        var row = new DoubleBufferedPanel
        {
            Height = DarkPalette.S(70, dpi),
            BackColor = Color.Transparent
        };

        var titleLbl = new Label
        {
            Text = labelText,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, 0)
        };
        BindDpiFont(titleLbl, 13f, isMono: true, style: FontStyle.Bold);

        var subLbl = new Label
        {
            Text = subtitle,
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Height = DarkPalette.S(18, dpi)
        };
        BindDpiFont(subLbl, 12f);

        field = new ThemedTextField(placeholder, monoFont: true);
        ThemedTextField capturedField = field;
        field.ValueChanged += () =>
        {
            if (_suppressUiEvents)
            {
                return;
            }

            RefreshPathFieldValidation(capturedField);
            RefreshCodexChangedBanner();
            RefreshDiagnosticsUi();
            RefreshValidationAndFooter();
        };

        browseBtn = new ThemedActionButton(isFile ? "浏览文件" : "浏览目录", ActionButtonStyle.Secondary);
        browseBtn.Click += (_, _) =>
        {
            if (isFile)
            {
                using var dlg = new OpenFileDialog
                {
                    Title = $"选择 {labelText}",
                    Filter = fileFilter ?? "JSON 文件 (*.json;*.jsonl)|*.json;*.jsonl|所有文件 (*.*)|*.*",
                    CheckFileExists = true,
                    Multiselect = false
                };
                TrySetInitialDirectory(dlg, capturedField.Value);
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    if (IsDisallowedCredentialFilePath(dlg.FileName))
                    {
                        string blockedName = Path.GetFileName(dlg.FileName);
                        MessageBox.Show(
                            this,
                            $"已拦截敏感认证/凭据文件：{blockedName}\n\n{labelText} 仅用于指定用量日志文件，禁止选择 auth.json、credentials.json、.env、tokens.json、secrets.json 等认证文件。",
                            "Tokra · 禁止选择认证文件",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                        return;
                    }

                    capturedField.Value = dlg.FileName;
                }
            }
            else
            {
                using var dlg = new FolderBrowserDialog
                {
                    Description = $"选择 {labelText} 根目录",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false
                };
                if (!string.IsNullOrWhiteSpace(capturedField.Value) && Directory.Exists(capturedField.Value.Trim()))
                {
                    dlg.InitialDirectory = capturedField.Value.Trim();
                }
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    capturedField.Value = dlg.SelectedPath;
                }
            }
        };

        autoBtn = new ThemedActionButton("恢复自动", ActionButtonStyle.Ghost);
        autoBtn.Click += (_, _) => capturedField.Value = string.Empty;
        _toolTip.SetToolTip(autoBtn, "清空路径，保存为 null 以恢复自动识别");

        var hintLbl = new Label
        {
            Text = string.Empty,
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Height = DarkPalette.S(16, dpi)
        };
        BindDpiFont(hintLbl, 12f);
        _pathHintLabels[field] = hintLbl;

        ThemedActionButton capBrowse = browseBtn;
        ThemedActionButton capAuto = autoBtn;

        row.Controls.AddRange([titleLbl, subLbl, field, browseBtn, autoBtn, hintLbl]);
        row.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            int w = row.ClientSize.Width;
            int gap = DarkPalette.S(6, curDpi);
            int subX = titleLbl.Right + DarkPalette.S(8, curDpi);
            subLbl.Bounds = new Rectangle(subX, DarkPalette.S(1, curDpi), Math.Max(20, w - subX), DarkPalette.S(18, curDpi));

            int inputY = DarkPalette.S(23, curDpi);
            int inputH = DarkPalette.S(30, curDpi);
            int autoW = DarkPalette.S(74, curDpi);
            int browseW = DarkPalette.S(76, curDpi);

            capAuto.Bounds = new Rectangle(w - autoW, inputY, autoW, inputH);
            capBrowse.Bounds = new Rectangle(capAuto.Left - gap - browseW, inputY, browseW, inputH);
            capturedField.Bounds = new Rectangle(0, inputY, Math.Max(80, capBrowse.Left - gap), inputH);
            hintLbl.Bounds = new Rectangle(0, inputY + inputH + DarkPalette.S(3, curDpi), w, DarkPalette.S(19, curDpi));
            int neededH = inputY + inputH + DarkPalette.S(23, curDpi);
            if (row.Height != neededH)
            {
                row.Height = neededH;
            }
        };

        return row;
    }

    // -------------------- 分区 2：模型费率 --------------------

    private void BuildPricingPage(ScrollableSectionHost host, int dpi)
    {
        host.AddHeader("模型费率", "直接输入模型名，或在下方选择用过的模型。");

        var freeTip = CreateAlertMessageBanner(
            AlertSeverity.Info,
            "单价范围为 0 至 1,000,000。免费模型仍按原有规则计费，需要零单价时请明确填 0。",
            dpi);

        var detectedCard = CreateCard(dpi);
        var detectedHeader = CreateSectionSubTitle("当前用过的模型", "点选模型，将名称和费率填入上方编辑器。", dpi);

        _detectedModelsFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };

        _detectedModelsEmptyLabel = new Label
        {
            Text = "当前快照暂无模型统计记录，您也可以直接在上方手动输入模型名。",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            Height = DarkPalette.S(22, dpi)
        };
        BindDpiFont(_detectedModelsEmptyLabel, 12f);

        AddVerticalStack(detectedCard, dpi, [detectedHeader, _detectedModelsFlow, _detectedModelsEmptyLabel], gap: 8);

        var editorCard = CreateCard(dpi);
        var editorHeader = CreateSectionSubTitle("自定义单价（美元 / 百万 Token）", "填好四项单价后，点击「加入 / 更新覆盖」再保存。免费项填 0。", dpi);

        var modelRow = new DoubleBufferedPanel { Height = DarkPalette.S(32, dpi), BackColor = Color.Transparent };
        _priceModelNameField = new ThemedTextField("归一化名称，如 claude-sonnet-4", monoFont: true);
        _priceModelNameField.ValueChanged += () =>
        {
            if (_suppressUiEvents) return;
            UpdatePricingEditorStateAndPreview();
            RefreshValidationAndFooter();
        };

        _priceFillBuiltinBtn = new ThemedActionButton("填入内置参考价", ActionButtonStyle.Secondary);
        _priceFillBuiltinBtn.Click += (_, _) => FillEditorWithBuiltinRate();

        _priceClearEditorBtn = new ThemedActionButton("清空编辑", ActionButtonStyle.Ghost);
        _priceClearEditorBtn.Click += (_, _) => ClearPriceEditor();

        var modelLabel = new Label
        {
            Text = "模型名",
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft
        };
        BindDpiFont(modelLabel, 12.5f);
        modelRow.Controls.AddRange([modelLabel, _priceModelNameField, _priceFillBuiltinBtn, _priceClearEditorBtn]);
        modelRow.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            int gap = DarkPalette.S(6, curDpi);
            int clearW = DarkPalette.S(76, curDpi);
            int fillW = DarkPalette.S(112, curDpi);
            int h = DarkPalette.S(30, curDpi);
            _priceClearEditorBtn.Bounds = new Rectangle(modelRow.Width - clearW, 0, clearW, h);
            _priceFillBuiltinBtn.Bounds = new Rectangle(_priceClearEditorBtn.Left - gap - fillW, 0, fillW, h);
            modelLabel.Bounds = new Rectangle(0, 0, DarkPalette.S(50, curDpi), h);
            _priceModelNameField.Bounds = new Rectangle(modelLabel.Right, 0, Math.Max(100, _priceFillBuiltinBtn.Left - gap - modelLabel.Right), h);
            if (modelRow.Height != h + DarkPalette.S(2, curDpi))
            {
                modelRow.Height = h + DarkPalette.S(2, curDpi);
            }
        };

        _priceFreeModelWarningBanner = CreateAlertMessageBanner(
            AlertSeverity.Warning,
            "该模型在内置规则中为免费模型，自定义单价不会生效（dsh 归并规则模型除外）。",
            dpi);
        _priceFreeModelWarningBanner.Visible = false;

        // 四项单价 2x2 输入网格
        var ratesGrid = new DoubleBufferedPanel { Height = DarkPalette.S(108, dpi), BackColor = Color.Transparent };
        _priceInputField = new ThemedTextField("例如 2.00", monoFont: true);
        _priceReadField = new ThemedTextField("例如 0.20", monoFont: true);
        _priceWriteField = new ThemedTextField("例如 2.00", monoFont: true);
        _priceOutputField = new ThemedTextField("例如 8.00", monoFont: true);

        var inputCell = CreateLabeledInputCell("新输入 · 必填", _priceInputField, dpi);
        var readCell = CreateLabeledInputCell("缓存读取 · 必填", _priceReadField, dpi);
        var writeCell = CreateLabeledInputCell("缓存写入 · 必填", _priceWriteField, dpi);
        var outputCell = CreateLabeledInputCell("输出 · 必填", _priceOutputField, dpi);

        foreach (var tf in new[] { _priceInputField, _priceReadField, _priceWriteField, _priceOutputField })
        {
            tf.ValueChanged += () =>
            {
                if (_suppressUiEvents) return;
                UpdatePricingEditorStateAndPreview();
                RefreshValidationAndFooter();
            };
        }

        ratesGrid.Controls.AddRange([inputCell, readCell, writeCell, outputCell]);
        void LayoutRatesGrid(int curDpi)
        {
            int gapX = DarkPalette.S(12, curDpi);
            int gapY = DarkPalette.S(8, curDpi);
            int cellW = Math.Max(120, (ratesGrid.Width - gapX) / 2);
            int cellH = DarkPalette.S(53, curDpi);
            inputCell.Bounds = new Rectangle(0, 0, cellW, cellH);
            readCell.Bounds = new Rectangle(cellW + gapX, 0, cellW, cellH);
            writeCell.Bounds = new Rectangle(0, cellH + gapY, cellW, cellH);
            outputCell.Bounds = new Rectangle(cellW + gapX, cellH + gapY, cellW, cellH);
            ratesGrid.Height = cellH * 2 + gapY;
        }
        ratesGrid.Resize += (_, _) => LayoutRatesGrid(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutRatesGrid);

        var actionRow = new DoubleBufferedPanel { Height = DarkPalette.S(32, dpi), BackColor = Color.Transparent };
        _priceEditorErrorLabel = new Label
        {
            Text = string.Empty,
            ForeColor = DarkPalette.DangerRed,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        BindDpiFont(_priceEditorErrorLabel, 12f);
        _priceApplyBtn = new ThemedActionButton("加入 / 更新覆盖", ActionButtonStyle.Secondary);
        _priceApplyBtn.Click += (_, _) => CommitPriceEditorToDrafts();
        actionRow.Controls.AddRange([_priceEditorErrorLabel, _priceApplyBtn]);
        actionRow.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            int btnW = DarkPalette.S(124, curDpi);
            int h = DarkPalette.S(30, curDpi);
            _priceApplyBtn.Bounds = new Rectangle(actionRow.Width - btnW, 0, btnW, h);
            _priceEditorErrorLabel.Bounds = new Rectangle(0, 0, Math.Max(40, _priceApplyBtn.Left - DarkPalette.S(10, curDpi)), h);
        };

        // 示例费用预览小卡
        var previewBox = new DoubleBufferedPanel
        {
            Height = DarkPalette.S(80, dpi),
            BackColor = Color.Transparent,
            Padding = new Padding(DarkPalette.S(12, dpi), DarkPalette.S(10, dpi), DarkPalette.S(12, dpi), DarkPalette.S(10, dpi))
        };
        previewBox.Paint += (_, e) =>
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int curDpi = DeviceDpi;
            var rect = new RectangleF(0.5f, 0.5f, previewBox.Width - 1f, previewBox.Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, curDpi);
            using var bg = new SolidBrush(DarkPalette.SubtleBg);
            using var bd = new Pen(DarkPalette.Border, 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);
        };

        var previewCaption = new Label
        {
            Text = "实时示例账单试算（假设：100K 新输入 + 500K 缓存读 + 50K 缓存写 + 20K 输出）",
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(DarkPalette.S(12, dpi), DarkPalette.S(8, dpi)),
            Height = DarkPalette.S(18, dpi)
        };
        BindDpiFont(previewCaption, 12f);

        _previewCostValueLabel = new Label
        {
            Text = "--",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(DarkPalette.S(12, dpi), DarkPalette.S(29, dpi))
        };
        BindDpiFont(_previewCostValueLabel, 15.5f, isMono: true, style: FontStyle.Bold);

        _previewSavedBadgeLabel = new Label
        {
            Text = string.Empty,
            ForeColor = DarkPalette.CacheHigh,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(DarkPalette.S(150, dpi), DarkPalette.S(34, dpi))
        };
        BindDpiFont(_previewSavedBadgeLabel, 12f, isMono: true, style: FontStyle.Bold);

        _previewDetailLabel = new Label
        {
            Text = "在上方填写完整四项单价后自动实时计算。",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(DarkPalette.S(12, dpi), DarkPalette.S(55, dpi)),
            Height = DarkPalette.S(17, dpi)
        };
        BindDpiFont(_previewDetailLabel, 12f);

        previewBox.Controls.AddRange([previewCaption, _previewCostValueLabel, _previewSavedBadgeLabel, _previewDetailLabel]);
        previewBox.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            int innerW = Math.Max(40, previewBox.Width - DarkPalette.S(24, curDpi));
            previewCaption.Bounds = new Rectangle(DarkPalette.S(12, curDpi), DarkPalette.S(8, curDpi), innerW, DarkPalette.S(20, curDpi));
            _previewCostValueLabel.Location = new Point(DarkPalette.S(12, curDpi), DarkPalette.S(29, curDpi));
            _previewSavedBadgeLabel.Location = new Point(
                Math.Min(previewBox.Width - DarkPalette.S(140, curDpi), _previewCostValueLabel.Right + DarkPalette.S(14, curDpi)),
                DarkPalette.S(34, curDpi));
            _previewDetailLabel.Bounds = new Rectangle(DarkPalette.S(12, curDpi), DarkPalette.S(55, curDpi), innerW, DarkPalette.S(20, curDpi));
            int neededH = DarkPalette.S(84, curDpi);
            if (previewBox.Height != neededH)
            {
                previewBox.Height = neededH;
            }
        };

        AddVerticalStack(editorCard, dpi, [editorHeader, modelRow, _priceFreeModelWarningBanner, ratesGrid, actionRow, previewBox], gap: 10);
        host.AddSectionItem(editorCard);
        host.AddSectionItem(detectedCard);
        host.AddSectionItem(freeTip);

        // 卡片 3：已配置的自定义模型费率列表
        var listCard = CreateCard(dpi);
        var listHeader = CreateSectionSubTitle("已保存的自定义费率列表", "可随时点击「编辑」调整，或点击「删除」恢复内置模型估价。", dpi);
        _customPricesListPanel = new DoubleBufferedPanel { BackColor = Color.Transparent, Height = DarkPalette.S(48, dpi) };
        AddVerticalStack(listCard, dpi, [listHeader, _customPricesListPanel], gap: 8);
        host.AddSectionItem(listCard);
    }

    // -------------------- 分区 3：预算及缓存 --------------------

    private void BuildBudgetAndCachePage(ScrollableSectionHost host, int dpi)
    {
        host.AddHeader("预算与缓存估算", "设置每日预算、托盘提醒和各模型的缓存时长。");

        // 卡片 1：每日预算与托盘提醒
        var budgetCard = CreateCard(dpi);
        var budgetHeader = CreateSectionSubTitle("每日等效 API 预算上限", "金额须大于 0，最高 100,000 美元。", dpi);

        var budgetRow = new DoubleBufferedPanel { Height = DarkPalette.S(34, dpi), BackColor = Color.Transparent };
        var dollarLbl = new Label
        {
            Text = "$",
            ForeColor = DarkPalette.Accent,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter,
            Size = new Size(DarkPalette.S(20, dpi), DarkPalette.S(30, dpi)),
            Location = new Point(0, 0)
        };
        BindDpiFont(dollarLbl, 14f, isMono: true, style: FontStyle.Bold);

        _dailyBudgetField = new ThemedTextField("30", monoFont: true)
        {
            Location = new Point(DarkPalette.S(22, dpi), 0),
            Size = new Size(DarkPalette.S(140, dpi), DarkPalette.S(30, dpi))
        };
        _dailyBudgetField.ValueChanged += () =>
        {
            if (_suppressUiEvents) return;
            ValidateBudgetAndCacheFields();
            RefreshValidationAndFooter();
        };

        budgetRow.Controls.AddRange([dollarLbl, _dailyBudgetField]);
        double[] presets = [10, 30, 50, 100];
        var budgetPresetButtons = new List<ThemedActionButton>(presets.Length);
        foreach (double p in presets)
        {
            var pBtn = new ThemedActionButton($"${p:0}", ActionButtonStyle.Subtle);
            double val = p;
            pBtn.Click += (_, _) => _dailyBudgetField.Value = val.ToString("0", CultureInfo.InvariantCulture);
            budgetRow.Controls.Add(pBtn);
            budgetPresetButtons.Add(pBtn);
        }

        void LayoutBudgetRow(int curDpi)
        {
            budgetRow.Height = DarkPalette.S(34, curDpi);
            dollarLbl.Bounds = new Rectangle(0, 0, DarkPalette.S(20, curDpi), DarkPalette.S(30, curDpi));
            _dailyBudgetField.Bounds = new Rectangle(DarkPalette.S(22, curDpi), 0, DarkPalette.S(140, curDpi), DarkPalette.S(30, curDpi));
            int px = DarkPalette.S(174, curDpi);
            foreach (var pBtn in budgetPresetButtons)
            {
                pBtn.Bounds = new Rectangle(px, DarkPalette.S(2, curDpi), DarkPalette.S(52, curDpi), DarkPalette.S(26, curDpi));
                px += DarkPalette.S(58, curDpi);
            }
        }
        LayoutBudgetRow(dpi);
        budgetRow.Resize += (_, _) => LayoutBudgetRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutBudgetRow);

        _dailyBudgetErrorLabel = new Label
        {
            Text = string.Empty,
            ForeColor = DarkPalette.DangerRed,
            BackColor = Color.Transparent,
            Height = DarkPalette.S(18, dpi),
            Visible = false
        };
        BindDpiFont(_dailyBudgetErrorLabel, 12f);

        _budgetAlertsToggle = new ThemedToggleSwitch(
            "开启预算达标托盘提醒",
            "所有工具今日预估费用达 80% 和 100% 时各提醒一次，不受筛选影响。");
        _budgetAlertsToggle.Toggled += () =>
        {
            if (_suppressUiEvents) return;
            RefreshValidationAndFooter();
        };

        AddVerticalStack(budgetCard, dpi, [budgetHeader, budgetRow, _dailyBudgetErrorLabel, _budgetAlertsToggle], gap: 10);
        host.AddSectionItem(budgetCard);

        // 卡片 2：Prompt Cache 有效时长
        var cacheCard = CreateCard(dpi);
        var cacheHeader = CreateSectionSubTitle("缓存倒计时（Prompt Cache）",
            "可填 1 至 86,400 秒，默认 300 秒。仅作本地估算，云端时长受负载和路由影响。", dpi);

        var defaultCacheRow = new DoubleBufferedPanel { Height = DarkPalette.S(34, dpi), BackColor = Color.Transparent };
        var secLbl = new Label
        {
            Text = "默认时长（秒）",
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft,
            Size = new Size(DarkPalette.S(102, dpi), DarkPalette.S(30, dpi)),
            Location = new Point(0, 0)
        };
        BindDpiFont(secLbl, 12f);
        _defaultCacheField = new ThemedTextField("300", monoFont: true)
        {
            Location = new Point(DarkPalette.S(106, dpi), 0),
            Size = new Size(DarkPalette.S(104, dpi), DarkPalette.S(30, dpi))
        };
        _defaultCacheField.ValueChanged += () =>
        {
            if (_suppressUiEvents) return;
            ValidateBudgetAndCacheFields();
            RefreshValidationAndFooter();
        };

        defaultCacheRow.Controls.AddRange([secLbl, _defaultCacheField]);
        (string Label, int Sec)[] cachePresets = [("5 分钟", 300), ("15 分钟", 900), ("1 小时", 3600)];
        var cachePresetButtons = new List<ThemedActionButton>(cachePresets.Length);
        foreach (var (label, sec) in cachePresets)
        {
            var btn = new ThemedActionButton(label, ActionButtonStyle.Subtle);
            int captured = sec;
            btn.Click += (_, _) => _defaultCacheField.Value = captured.ToString(CultureInfo.InvariantCulture);
            defaultCacheRow.Controls.Add(btn);
            cachePresetButtons.Add(btn);
        }

        void LayoutDefaultCacheRow(int curDpi)
        {
            defaultCacheRow.Height = DarkPalette.S(34, curDpi);
            secLbl.Bounds = new Rectangle(0, 0, DarkPalette.S(102, curDpi), DarkPalette.S(30, curDpi));
            _defaultCacheField.Bounds = new Rectangle(DarkPalette.S(106, curDpi), 0, DarkPalette.S(104, curDpi), DarkPalette.S(30, curDpi));
            int cx = DarkPalette.S(222, curDpi);
            foreach (var btn in cachePresetButtons)
            {
                btn.Bounds = new Rectangle(cx, DarkPalette.S(2, curDpi), DarkPalette.S(64, curDpi), DarkPalette.S(26, curDpi));
                cx += DarkPalette.S(70, curDpi);
            }
        }
        LayoutDefaultCacheRow(dpi);
        defaultCacheRow.Resize += (_, _) => LayoutDefaultCacheRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutDefaultCacheRow);

        _defaultCacheHintLabel = new Label
        {
            Text = "当前等效：5 分钟",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            Height = DarkPalette.S(18, dpi)
        };
        BindDpiFont(_defaultCacheHintLabel, 12f);

        // 逐模型缓存时长覆盖编辑器
        var subOverrideTitle = new Label
        {
            Text = "为单个模型设置缓存时长",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            Height = DarkPalette.S(20, dpi)
        };
        BindDpiFont(subOverrideTitle, 13f, style: FontStyle.Bold);

        var addCacheRow = new DoubleBufferedPanel { Height = DarkPalette.S(32, dpi), BackColor = Color.Transparent };
        _cacheModelField = new ThemedTextField("归一化模型名，例如 claude-sonnet-4", monoFont: true);
        _cacheSecondsField = new ThemedTextField("1–86400 秒", monoFont: true);
        var addCacheBtn = new ThemedActionButton("添加 / 更新", ActionButtonStyle.Secondary);
        addCacheBtn.Click += (_, _) => CommitCacheOverrideFromEditor();

        _cacheModelField.ValueChanged += () => { if (!_suppressUiEvents) ClearCacheEditorError(); };
        _cacheSecondsField.ValueChanged += () => { if (!_suppressUiEvents) ClearCacheEditorError(); };

        addCacheRow.Controls.AddRange([_cacheModelField, _cacheSecondsField, addCacheBtn]);
        void LayoutAddCacheRow(int curDpi)
        {
            int gap = DarkPalette.S(6, curDpi);
            int btnW = DarkPalette.S(88, curDpi);
            int secW = DarkPalette.S(126, curDpi);
            int h = DarkPalette.S(30, curDpi);
            addCacheRow.Height = h + DarkPalette.S(2, curDpi);
            addCacheBtn.Bounds = new Rectangle(addCacheRow.Width - btnW, 0, btnW, h);
            _cacheSecondsField.Bounds = new Rectangle(addCacheBtn.Left - gap - secW, 0, secW, h);
            _cacheModelField.Bounds = new Rectangle(0, 0, Math.Max(100, _cacheSecondsField.Left - gap), h);
        }
        addCacheRow.Resize += (_, _) => LayoutAddCacheRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutAddCacheRow);

        _cacheEditorErrorLabel = new Label
        {
            Text = string.Empty,
            ForeColor = DarkPalette.DangerRed,
            BackColor = Color.Transparent,
            Height = DarkPalette.S(18, dpi),
            Visible = false
        };
        BindDpiFont(_cacheEditorErrorLabel, 12f);

        _cacheOverridesListPanel = new DoubleBufferedPanel { BackColor = Color.Transparent, Height = DarkPalette.S(44, dpi) };

        AddVerticalStack(cacheCard, dpi,
            [cacheHeader, defaultCacheRow, _defaultCacheHintLabel, subOverrideTitle, addCacheRow, _cacheEditorErrorLabel, _cacheOverridesListPanel],
            gap: 9);
        host.AddSectionItem(cacheCard);
    }

    // -------------------- 分区 4：悬浮窗 --------------------

    private void BuildFloatingHudPage(ScrollableSectionHost host, int dpi)
    {
        host.AddHeader("迷你悬浮窗", "自定义紧凑态悬浮胶囊主数值以及置顶、贴边隐藏、穿透和透明度等桌面体验。");

        // 卡片 1：HudMetric 4 张可视化选择卡片
        var metricCard = CreateCard(dpi);
        var metricHeader = CreateSectionSubTitle("悬浮窗主数字", "选择左侧显示的数字。右侧始终显示缓存命中率。", dpi);

        var metricGrid = new DoubleBufferedPanel { Height = DarkPalette.S(186, dpi), BackColor = Color.Transparent };
        (HudMetric Metric, string Title, string Desc, string SampleValue, string SampleUnit)[] metrics =
        [
            (HudMetric.Tokens, "今日总量", "显示今日累计消耗 Token 总量", "12.8万", "今日 Token"),
            (HudMetric.Cost, "预估费用", "显示今日等效 API 估算费用", "$4.62", "今日估价"),
            (HudMetric.Output, "今日输出", "聚焦模型今日实际生成输出量", "2.4万", "今日输出"),
            (HudMetric.Rate, "每分钟速率", "展示近期实时 Token 消耗速率", "1.8K/m", "消耗速率")
        ];

        foreach (var (metric, title, desc, sampleValue, sampleUnit) in metrics)
        {
            var card = new HudMetricOptionCard(metric, title, desc, sampleValue, sampleUnit);
            HudMetric captured = metric;
            card.Click += (_, _) =>
            {
                SelectHudMetric(captured);
                RefreshValidationAndFooter();
            };
            _hudMetricCards[metric] = card;
            metricGrid.Controls.Add(card);
        }

        void LayoutMetricGrid(int curDpi)
        {
            int gap = DarkPalette.S(10, curDpi);
            int cellW = Math.Max(140, (metricGrid.ClientSize.Width - gap) / 2);
            int cellH = DarkPalette.S(92, curDpi);
            HudMetric[] order = [HudMetric.Tokens, HudMetric.Cost, HudMetric.Output, HudMetric.Rate];
            for (int i = 0; i < order.Length; i++)
            {
                int col = i % 2;
                int row = i / 2;
                _hudMetricCards[order[i]].Bounds = new Rectangle(col * (cellW + gap), row * (cellH + gap), cellW, cellH);
            }
            metricGrid.Height = cellH * 2 + gap;
        }
        metricGrid.Resize += (_, _) => LayoutMetricGrid(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutMetricGrid);

        AddVerticalStack(metricCard, dpi, [metricHeader, metricGrid], gap: 10);
        host.AddSectionItem(metricCard);

        // 卡片 2：悬浮窗行为与外观体验
        var behaviorCard = CreateCard(dpi);
        var behaviorHeader = CreateSectionSubTitle("显示与桌面交互", "以下偏好立即同步到窗口配置（settings.json）。", dpi);

        _capsuleVisibleToggle = new ThemedToggleSwitch("显示迷你悬浮窗", "在桌面显示轻量级实时 Token 监控胶囊。");
        _capsuleVisibleToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        // 置顶模式分段选择行
        var pinRow = new DoubleBufferedPanel { Height = DarkPalette.S(42, dpi), BackColor = Color.Transparent };
        var pinTitle = new Label
        {
            Text = "置顶层级模式",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, DarkPalette.S(2, dpi))
        };
        BindDpiFont(pinTitle, 13f, style: FontStyle.Bold);
        var pinSub = new Label
        {
            Text = "悬浮在所有应用上方，或贴在桌面壁纸上。",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(0, DarkPalette.S(21, dpi)),
            Height = DarkPalette.S(18, dpi)
        };
        BindDpiFont(pinSub, 12f);

        _pinAlwaysOnTopBtn = new ThemedActionButton("全局置顶", ActionButtonStyle.Secondary);
        _pinAlwaysOnTopBtn.Click += (_, _) =>
        {
            SelectPinMode(HudPinMode.AlwaysOnTop);
            RefreshValidationAndFooter();
        };
        _toolTip.SetToolTip(_pinAlwaysOnTopBtn, "悬浮于普通窗口之上，且抗 Win+D 最小化");

        _pinToDesktopBtn = new ThemedActionButton("贴在桌面", ActionButtonStyle.Secondary);
        _pinToDesktopBtn.Click += (_, _) =>
        {
            SelectPinMode(HudPinMode.PinToDesktop);
            RefreshValidationAndFooter();
        };
        _toolTip.SetToolTip(_pinToDesktopBtn, "桌面挂件模式，不遮挡日常工作窗口");

        pinRow.Controls.AddRange([pinTitle, pinSub, _pinAlwaysOnTopBtn, _pinToDesktopBtn]);
        void LayoutPinRow(int curDpi)
        {
            pinRow.Height = DarkPalette.S(42, curDpi);
            int btnW = DarkPalette.S(84, curDpi);
            int btnH = DarkPalette.S(28, curDpi);
            int gap = DarkPalette.S(6, curDpi);
            int y = (pinRow.Height - btnH) / 2;
            pinTitle.Location = new Point(0, DarkPalette.S(2, curDpi));
            _pinToDesktopBtn.Bounds = new Rectangle(pinRow.Width - btnW, y, btnW, btnH);
            _pinAlwaysOnTopBtn.Bounds = new Rectangle(_pinToDesktopBtn.Left - gap - btnW, y, btnW, btnH);
            pinSub.Bounds = new Rectangle(0, DarkPalette.S(21, curDpi), Math.Max(60, _pinAlwaysOnTopBtn.Left - DarkPalette.S(12, curDpi)), DarkPalette.S(18, curDpi));
        }
        pinRow.Resize += (_, _) => LayoutPinRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutPinRow);

        _edgeAutoHideToggle = new ThemedToggleSwitch("贴边自动隐藏", "拖拽到屏幕左/右/上边缘后自动收起，鼠标移近平滑展开。");
        _edgeAutoHideToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        _clickThroughToggle = new ThemedToggleSwitch("鼠标穿透", "悬浮窗不拦截下方窗口点击；按住 Alt 键可临时拖动位置。");
        _clickThroughToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        _lockPositionToggle = new ThemedToggleSwitch("锁定位置", "防止误拖拽改变当前悬浮窗停留坐标。");
        _lockPositionToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        _autoHideFullscreenToggle = new ThemedToggleSwitch("全屏自动避让", "检测到全屏游戏、演示或视频播放时自动隐匿悬浮窗。");
        _autoHideFullscreenToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        // 不透明度滑块
        var opacityRow = new DoubleBufferedPanel { Height = DarkPalette.S(44, dpi), BackColor = Color.Transparent };
        var opacityTitle = new Label
        {
            Text = "悬浮窗不透明度",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, DarkPalette.S(2, dpi))
        };
        BindDpiFont(opacityTitle, 13f, style: FontStyle.Bold);
        var opacitySub = new Label
        {
            Text = "范围 30% - 100%，调整悬浮胶囊视觉通透度。",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, DarkPalette.S(22, dpi))
        };
        BindDpiFont(opacitySub, 12f);
        _opacitySlider = new ThemedSlider(30, 100, 72);
        _opacitySlider.ValueChanged += val =>
        {
            _opacityValueLabel.Text = $"{val}%";
            if (!_suppressUiEvents)
            {
                RefreshValidationAndFooter();
            }
        };
        _opacityValueLabel = new Label
        {
            Text = "72%",
            ForeColor = DarkPalette.Accent,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleRight
        };
        BindDpiFont(_opacityValueLabel, 12f, isMono: true, style: FontStyle.Bold);

        opacityRow.Controls.AddRange([opacityTitle, opacitySub, _opacitySlider, _opacityValueLabel]);
        void LayoutOpacityRow(int curDpi)
        {
            opacityRow.Height = DarkPalette.S(44, curDpi);
            opacityTitle.Location = new Point(0, DarkPalette.S(2, curDpi));
            opacitySub.Location = new Point(0, DarkPalette.S(22, curDpi));
            int valW = DarkPalette.S(46, curDpi);
            int sliderW = DarkPalette.S(164, curDpi);
            int y = (opacityRow.Height - DarkPalette.S(26, curDpi)) / 2;
            _opacityValueLabel.Bounds = new Rectangle(opacityRow.Width - valW, y, valW, DarkPalette.S(26, curDpi));
            _opacitySlider.Bounds = new Rectangle(_opacityValueLabel.Left - DarkPalette.S(8, curDpi) - sliderW, y, sliderW, DarkPalette.S(26, curDpi));
        }
        opacityRow.Resize += (_, _) => LayoutOpacityRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutOpacityRow);

        _startWithWindowsToggle = new ThemedToggleSwitch("开机自动启动", "随 Windows 登录自动在后台静默启动并驻留托盘。");
        _startWithWindowsToggle.Toggled += () => { if (!_suppressUiEvents) RefreshValidationAndFooter(); };

        AddVerticalStack(behaviorCard, dpi,
            [
                behaviorHeader,
                _capsuleVisibleToggle,
                pinRow,
                _edgeAutoHideToggle,
                _clickThroughToggle,
                _lockPositionToggle,
                _autoHideFullscreenToggle,
                opacityRow,
                _startWithWindowsToggle
            ],
            gap: 8);
        host.AddSectionItem(behaviorCard);
    }

    // -------------------- 分区 5：关于与零遥测 --------------------

    private void BuildAboutPage(ScrollableSectionHost host, int dpi)
    {
        host.AddHeader("关于与零遥测", "Tokra 坚持本机优先的离线统计原则，保障您的代码工作区与认证凭证隐私安全。");

        // 卡片 1：品牌与零遥测隐私架构
        var heroCard = CreateCard(dpi);
        Version? ver = typeof(SettingsDialog).Assembly.GetName().Version;
        string verText = ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";

        var brandHeader = new DoubleBufferedPanel { Height = DarkPalette.S(52, dpi), BackColor = Color.Transparent };
        _dpiRelayoutCallbacks.Add(d => brandHeader.Height = DarkPalette.S(52, d));
        brandHeader.Paint += (_, e) =>
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int curDpi = DeviceDpi;
            float logoS = DarkPalette.Sf(40f, curDpi);
            var logoRect = new RectangleF(0, (brandHeader.Height - logoS) * 0.5f, logoS, logoS);
            DarkPalette.PaintAppLogo(g, logoRect, curDpi);

            float tx = logoRect.Right + DarkPalette.Sf(12f, curDpi);
            using var nameFont = DarkPalette.CreateUiPixelFont(15.5f, curDpi, FontStyle.Bold);
            using var descFont = DarkPalette.CreateUiPixelFont(12f, curDpi);
            using var pillFont = DarkPalette.CreateMonoPixelFont(11.5f, curDpi, FontStyle.Bold);
            using var pBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var sBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };

            g.DrawString("Tokra Pro", nameFont, pBrush, tx, DarkPalette.Sf(4f, curDpi), sf);
            float nameW = g.MeasureString("Tokra Pro", nameFont, 220, sf).Width;

            // 版本胶囊
            float vx = tx + nameW + DarkPalette.Sf(8f, curDpi);
            float vw = g.MeasureString(verText, pillFont, 120, sf).Width + DarkPalette.Sf(12f, curDpi);
            var vRect = new RectangleF(vx, DarkPalette.Sf(6f, curDpi), vw, DarkPalette.Sf(19f, curDpi));
            using (var vb = new SolidBrush(DarkPalette.PillActiveBg))
            using (var vf = new SolidBrush(DarkPalette.PillActiveText))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                DarkPalette.FillRoundedRect(g, vb, vRect, DarkPalette.Sf(5f, curDpi));
                g.DrawString(verText, pillFont, vf, vRect, sfC);
            }

            // LOCAL 0 TELEMETRY 绿色胶囊
            const string zeroText = "LOCAL · 0 TELEMETRY";
            float zx = vRect.Right + DarkPalette.Sf(8f, curDpi);
            float zw = g.MeasureString(zeroText, pillFont, 220, sf).Width + DarkPalette.Sf(20f, curDpi);
            var zRect = new RectangleF(zx, DarkPalette.Sf(6f, curDpi), zw, DarkPalette.Sf(19f, curDpi));
            using (var zb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.LiveGreen, DarkPalette.Current.IsLight ? 24 : 32)))
            using (var zbd = new Pen(DarkPalette.WithAlpha(DarkPalette.LiveGreen, 110), 1f))
            using (var zf = new SolidBrush(DarkPalette.LiveGreen))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                DarkPalette.FillRoundedRect(g, zb, zRect, zRect.Height * 0.5f);
                DarkPalette.DrawRoundedRect(g, zbd, zRect, zRect.Height * 0.5f);
                g.DrawString(zeroText, pillFont, zf, zRect, sfC);
            }

            g.DrawString("本机 AI 编程工具 Token 消耗与 Prompt Cache 命中率实时监控工作台", descFont, sBrush, tx, DarkPalette.Sf(29f, curDpi), sf);
        };

        var privacyItems = new[]
        {
            CreatePrivacyBullet("100% 离线日志解析", "用量统计、缓存命中率、项目归因与报表导出全部在本机内存完成，绝不向外部服务器回传任何遥测、代码、提示词或目录信息。", dpi),
            CreatePrivacyBullet("认证凭证安全边界", "仅只读识别登录方式，绝不展示、复制或上传任何 API Key / Token 明文。", dpi),
            CreatePrivacyBullet("联网边界透明可控", "仅在您于「模型体检」页主动发起手动检测时，经本机 Codex CLI 执行连通验证；常规统计与报表命令全程零网络请求。", dpi)
        };

        AddVerticalStack(heroCard, dpi, [brandHeader, privacyItems[0], privacyItems[1], privacyItems[2]], gap: 8);
        host.AddSectionItem(heroCard);

        // 卡片 2：快捷键一览表
        var shortcutCard = CreateCard(dpi);
        var shortcutHeader = CreateSectionSubTitle("主看板快捷键一览", "快速在各分析视图与操作间切换。", dpi);
        var shortcutGrid = BuildShortcutsGrid(dpi);
        AddVerticalStack(shortcutCard, dpi, [shortcutHeader, shortcutGrid], gap: 10);
        host.AddSectionItem(shortcutCard);

        // 卡片 3：配置文件路径与打开目录
        var configCard = CreateCard(dpi);
        var configHeader = CreateSectionSubTitle("本机配置文件位置", "偏好配置与界面窗口配置分文件存储，互不覆盖。", dpi);

        string analysisPath = AnalysisOptionsPathOverride ?? AnalysisOptions.DefaultPath;
        string settingsPath = new AppSettingsStore().SettingsPath;

        var analysisRow = BuildConfigPathDisplayRow("分析配置 (analysis.json)", analysisPath, dpi, out _aboutAnalysisPathLabel);
        var settingsRow = BuildConfigPathDisplayRow("界面偏好 (settings.json)", settingsPath, dpi, out _aboutSettingsPathLabel);

        var openDirRow = new DoubleBufferedPanel { Height = DarkPalette.S(32, dpi), BackColor = Color.Transparent };
        var openBtn = new ThemedActionButton("打开配置目录", ActionButtonStyle.Secondary)
        {
            Size = new Size(DarkPalette.S(112, dpi), DarkPalette.S(30, dpi)),
            Location = new Point(0, 0)
        };
        openBtn.Click += (_, _) => OpenConfigDirectory();
        openDirRow.Controls.Add(openBtn);
        _dpiRelayoutCallbacks.Add(d =>
        {
            openDirRow.Height = DarkPalette.S(32, d);
            openBtn.Size = new Size(DarkPalette.S(112, d), DarkPalette.S(30, d));
        });

        AddVerticalStack(configCard, dpi, [configHeader, analysisRow, settingsRow, openDirRow], gap: 8);
        host.AddSectionItem(configCard);
    }

    private Panel CreatePrivacyBullet(string title, string detail, int dpi)
    {
        var panel = new DoubleBufferedPanel
        {
            Height = DarkPalette.S(58, dpi),
            BackColor = Color.Transparent
        };
        panel.Paint += (_, e) =>
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int curDpi = DeviceDpi;
            var rect = new RectangleF(0.5f, 0.5f, panel.Width - 1f, panel.Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, curDpi);
            using var bg = new SolidBrush(DarkPalette.SubtleBg);
            using var bd = new Pen(DarkPalette.BorderSubtle, 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);

            float dotD = DarkPalette.Sf(6.5f, curDpi);
            using var dotBrush = new SolidBrush(DarkPalette.LiveGreen);
            g.FillEllipse(dotBrush, DarkPalette.Sf(11f, curDpi), DarkPalette.Sf(11f, curDpi), dotD, dotD);
        };

        var titleLbl = new Label
        {
            Text = title,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(DarkPalette.S(25, dpi), DarkPalette.S(6, dpi))
        };
        BindDpiFont(titleLbl, 13f, style: FontStyle.Bold);
        var detailLbl = new Label
        {
            Text = detail,
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            AutoSize = false,
            Location = new Point(DarkPalette.S(25, dpi), DarkPalette.S(24, dpi)),
            Height = DarkPalette.S(30, dpi)
        };
        BindDpiFont(detailLbl, 12f);
        _toolTip.SetToolTip(detailLbl, detail);
        panel.Controls.AddRange([titleLbl, detailLbl]);
        void LayoutPrivacyBullet(int curDpi)
        {
            int x = DarkPalette.S(25, curDpi);
            int w = Math.Max(40, panel.Width - DarkPalette.S(36, curDpi));
            titleLbl.Location = new Point(x, DarkPalette.S(6, curDpi));
            int h = detailLbl.GetPreferredSize(new Size(w, 0)).Height;
            detailLbl.Bounds = new Rectangle(x, DarkPalette.S(28, curDpi), w, h);
            panel.Height = Math.Max(DarkPalette.S(50, curDpi), detailLbl.Bottom + DarkPalette.S(9, curDpi));
        }
        panel.Resize += (_, _) => LayoutPrivacyBullet(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutPrivacyBullet);
        return panel;
    }

    private Panel BuildShortcutsGrid(int dpi)
    {
        (string Keys, string Desc)[] shortcuts =
        [
            ("Ctrl + 1", "切换到「总览」"),
            ("Ctrl + 2", "切换到「热力图」"),
            ("Ctrl + 3", "切换到「项目与会话」"),
            ("Ctrl + 4", "切换到「算力战绩卡」"),
            ("Ctrl + 5", "切换到「模型体检」"),
            ("F5", "立即刷新本地日志"),
            ("Esc", "关闭当前弹窗 / 隐藏主看板")
        ];

        var grid = new DoubleBufferedPanel { BackColor = Color.Transparent };
        var rows = new List<Panel>(shortcuts.Length);
        foreach (var (key, desc) in shortcuts)
        {
            var item = new DoubleBufferedPanel { Height = DarkPalette.S(28, dpi), BackColor = Color.Transparent };
            string capturedKey = key;
            string capturedDesc = desc;
            item.Paint += (_, e) =>
            {
                var g = e.Graphics;
                DarkPalette.ConfigureHighQuality(g);
                int curDpi = DeviceDpi;
                using var kFont = DarkPalette.CreateMonoPixelFont(12f, curDpi, FontStyle.Bold);
                using var dFont = DarkPalette.CreateUiPixelFont(12f, curDpi);
                float kw = Math.Max(DarkPalette.Sf(66f, curDpi), g.MeasureString(capturedKey, kFont).Width + DarkPalette.Sf(14f, curDpi));
                var kRect = new RectangleF(0.5f, DarkPalette.Sf(3f, curDpi), kw, DarkPalette.Sf(22f, curDpi));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 1f))
                using (var kf = new SolidBrush(DarkPalette.Accent))
                using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    DarkPalette.FillRoundedRect(g, bg, kRect, DarkPalette.Sf(5f, curDpi));
                    DarkPalette.DrawRoundedRect(g, bd, kRect, DarkPalette.Sf(5f, curDpi));
                    g.DrawString(capturedKey, kFont, kf, kRect, sfC);
                }

                using var df = new SolidBrush(DarkPalette.TextSecondary);
                using var sfL = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(capturedDesc, dFont, df, new RectangleF(kRect.Right + DarkPalette.Sf(10f, curDpi), 0, Math.Max(40f, item.Width - kRect.Right - DarkPalette.Sf(12f, curDpi)), item.Height), sfL);
            };
            rows.Add(item);
            grid.Controls.Add(item);
        }

        void LayoutShortcutGrid(int curDpi)
        {
            int gapX = DarkPalette.S(14, curDpi);
            int gapY = DarkPalette.S(6, curDpi);
            int colW = Math.Max(140, (grid.ClientSize.Width - gapX) / 2);
            int rowH = DarkPalette.S(28, curDpi);
            for (int i = 0; i < rows.Count; i++)
            {
                int col = i % 2;
                int row = i / 2;
                rows[i].Bounds = new Rectangle(col * (colW + gapX), row * (rowH + gapY), colW, rowH);
            }
            int rowCount = (rows.Count + 1) / 2;
            grid.Height = rowCount * rowH + Math.Max(0, rowCount - 1) * gapY;
        }
        grid.Resize += (_, _) => LayoutShortcutGrid(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutShortcutGrid);
        grid.Height = ((shortcuts.Length + 1) / 2) * DarkPalette.S(34, dpi);
        return grid;
    }

    private Panel BuildConfigPathDisplayRow(string title, string path, int dpi, out Label pathLabel)
    {
        var row = new DoubleBufferedPanel { Height = DarkPalette.S(42, dpi), BackColor = Color.Transparent };
        var titleLbl = new Label
        {
            Text = title,
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, 0)
        };
        BindDpiFont(titleLbl, 12f, style: FontStyle.Bold);
        pathLabel = new Label
        {
            Text = path,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(0, DarkPalette.S(19, dpi)),
            Height = DarkPalette.S(20, dpi)
        };
        BindDpiFont(pathLabel, 12f, isMono: true);
        _toolTip.SetToolTip(pathLabel, path);

        var copyBtn = new ThemedActionButton("复制路径", ActionButtonStyle.Ghost);
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(path);
                copyBtn.Text = "已复制";
            }
            catch
            {
                // 剪贴板占用时忽略
            }
        };

        Label capPath = pathLabel;
        row.Controls.AddRange([titleLbl, pathLabel, copyBtn]);
        void LayoutPathRow(int curDpi)
        {
            row.Height = DarkPalette.S(42, curDpi);
            int btnW = DarkPalette.S(74, curDpi);
            copyBtn.Bounds = new Rectangle(row.Width - btnW, DarkPalette.S(11, curDpi), btnW, DarkPalette.S(26, curDpi));
            capPath.Bounds = new Rectangle(0, DarkPalette.S(19, curDpi), Math.Max(60, copyBtn.Left - DarkPalette.S(10, curDpi)), DarkPalette.S(20, curDpi));
        }
        row.Resize += (_, _) => LayoutPathRow(DeviceDpi);
        _dpiRelayoutCallbacks.Add(LayoutPathRow);
        return row;
    }

    // ==================== 数据绑定与状态同步 ====================

    private void LoadInitialStateIntoControls()
    {
        _suppressUiEvents = true;
        try
        {
            // 分区 1：数据源
            _codexHomeField.Value = _initialAnalysis.CodexHome ?? string.Empty;
            _claudeHomeField.Value = _initialAnalysis.ClaudeHome ?? string.Empty;
            _antigravityHomeField.Value = _initialAnalysis.AntigravityHome ?? string.Empty;
            _dshLedgerField.Value = _initialAnalysis.DshLedger ?? string.Empty;
            _magpieLogField.Value = _initialAnalysis.MagpieLog ?? string.Empty;
            foreach (var field in _pathHintLabels.Keys)
            {
                RefreshPathFieldValidation(field);
            }
            RefreshCodexChangedBanner();

            // 分区 2：模型费率
            _priceDrafts.Clear();
            foreach (var (model, rate) in _initialAnalysis.Prices)
            {
                _priceDrafts[model] = ModelPriceDraft.FromModelPrice(model, rate);
            }
            ClearPriceEditorInternal();
            RebuildCustomPricesList();

            // 分区 3：预算及缓存
            _dailyBudgetField.Value = FormatFullPrecisionNumber(_initialAppSettings.DailyBudgetUsd);
            _budgetAlertsToggle.Checked = _initialAnalysis.BudgetAlerts;
            _defaultCacheField.Value = _initialAnalysis.DefaultCacheSeconds.ToString(CultureInfo.InvariantCulture);
            _cacheSecondsDrafts.Clear();
            foreach (var (model, sec) in _initialAnalysis.CacheSeconds)
            {
                _cacheSecondsDrafts[model] = sec;
            }
            _cacheModelField.Value = string.Empty;
            _cacheSecondsField.Value = string.Empty;
            ClearCacheEditorError();
            ValidateBudgetAndCacheFields();
            RebuildCacheOverridesList();

            // 分区 4：悬浮窗
            SelectHudMetric(_initialAnalysis.HudMetric);
            _capsuleVisibleToggle.Checked = _initialAppSettings.CapsuleVisible;
            SelectPinMode(_initialAppSettings.HudPinMode);
            _edgeAutoHideToggle.Checked = _initialAppSettings.HudEdgeAutoHide;
            _clickThroughToggle.Checked = _initialAppSettings.HudClickThrough;
            _lockPositionToggle.Checked = _initialAppSettings.HudLockPosition;
            _autoHideFullscreenToggle.Checked = _initialAppSettings.HudAutoHideFullscreen;
            int opacityPct = (int)Math.Round(Math.Clamp(_initialAppSettings.HudOpacity, 0.30, 1.00) * 100.0);
            _opacitySlider.Value = opacityPct;
            _opacityValueLabel.Text = $"{opacityPct}%";
            _startWithWindowsToggle.Checked = _initialAppSettings.StartWithWindows;

            // 分区 5：路径展示
            _aboutAnalysisPathLabel.Text = AnalysisOptionsPathOverride ?? AnalysisOptions.DefaultPath;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ResetToInitialValues()
    {
        LoadInitialStateIntoControls();
        RefreshDiagnosticsUi();
        RefreshDetectedModelsUi();
        RefreshValidationAndFooter();
    }

    private void RefreshDiagnosticsUi()
    {
        AnalysisOptions previewOptions = TryBuildPreviewPathOptions();
        DataSourcePaths resolved = previewOptions.ResolvePaths();

        var diagMap = (_latestSnapshot?.Diagnostics ?? Array.Empty<SourceDiagnostic>())
            .ToDictionary(d => d.Tool, d => d);

        if (_latestSnapshot is not null)
        {
            _diagSummaryLabel.Text = $"最近刷新：{_latestSnapshot.RefreshedAt.ToLocalTime():HH:mm:ss} · 耗时 {_latestSnapshot.TotalElapsedMs} ms";
        }
        else
        {
            _diagSummaryLabel.Text = "尚无快照诊断（展示当前解析路径）";
        }

        foreach (var (tool, card) in _diagCards)
        {
            diagMap.TryGetValue(tool, out SourceDiagnostic? diag);
            string fallbackPath = tool switch
            {
                ToolSource.Antigravity => resolved.AntigravityConversationsDir,
                ToolSource.Codex => resolved.CodexSessionsDir,
                ToolSource.Dsh => resolved.DshLedgerPath,
                ToolSource.ClaudeCode => resolved.ClaudeProjectsDir,
                _ => string.Empty
            };
            card.UpdateData(diag, fallbackPath);
        }

        IReadOnlyList<string> warnings = _latestSnapshot?.Warnings ?? Array.Empty<string>();
        if (warnings.Count > 0)
        {
            var sb = new StringBuilder();
            sb.Append($"本次扫描告警 ({warnings.Count})：");
            int shown = Math.Min(3, warnings.Count);
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) sb.Append("  |  ");
                sb.Append(warnings[i]);
            }
            if (warnings.Count > shown)
            {
                sb.Append($"  … 另有 {warnings.Count - shown} 条");
            }
            _diagWarningsText.Text = sb.ToString();
            _toolTip.SetToolTip(_diagWarningsText, string.Join(Environment.NewLine, warnings));
            _diagWarningsBanner.Height = DarkPalette.S(54, DeviceDpi);
            _diagWarningsBanner.Visible = true;
        }
        else
        {
            _diagWarningsBanner.Visible = false;
        }

        _sectionHosts[SettingsSection.DataSources].PerformSectionLayout();
    }

    private void RefreshDetectedModelsUi()
    {
        int dpi = DeviceDpi;
        _detectedModelsFlow.SuspendLayout();
        try
        {
            foreach (Control c in _detectedModelsFlow.Controls)
            {
                c.Dispose();
            }
            _detectedModelsFlow.Controls.Clear();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<ModelUsageRow>();
            if (_latestSnapshot?.ByModel is not null)
            {
                foreach (var row in _latestSnapshot.ByModel.OrderByDescending(r => r.TotalTokens))
                {
                    if (!string.IsNullOrWhiteSpace(row.ModelName) && seen.Add(row.ModelName.Trim()))
                    {
                        rows.Add(row);
                    }
                }
            }

            _detectedModelsEmptyLabel.Visible = rows.Count == 0;
            _detectedModelsFlow.Visible = rows.Count > 0;

            foreach (var row in rows.Take(24))
            {
                string modelName = row.ModelName.Trim();
                bool hasCustom = _priceDrafts.ContainsKey(modelName);
                string tag = hasCustom
                    ? "自定义"
                    : row.IsFreeModel
                        ? "免费"
                        : row.PriceSource switch
                        {
                            PriceSource.Custom => "自定义",
                            PriceSource.Fallback => "默认估价",
                            PriceSource.Mixed => "混合",
                            _ => "系列估价"
                        };

                var chip = new ThemedActionButton(
                    $"{modelName} · {tag}",
                    hasCustom ? ActionButtonStyle.PrimarySoft : ActionButtonStyle.Subtle)
                {
                    Margin = new Padding(0, 0, DarkPalette.S(6, dpi), DarkPalette.S(6, dpi)),
                    Height = DarkPalette.S(27, dpi)
                };
                chip.Width = chip.GetPreferredWidth(dpi);

                var builtIn = ModelPricingService.ResolveRate(modelName, row.ProviderHint);
                _toolTip.SetToolTip(chip,
                    $"{modelName} ({row.ToolDisplayName})\n" +
                    $"内置估价：Input ${FormatPriceNumber(builtIn.InputPer1M)} / Read ${FormatPriceNumber(builtIn.CacheReadPer1M)} / Write ${FormatPriceNumber(builtIn.CacheWritePer1M)} / Output ${FormatPriceNumber(builtIn.OutputPer1M)}\n" +
                    "点击载入到上方编辑器");

                string capturedModel = modelName;
                string capturedProvider = row.ProviderHint;
                chip.Click += (_, _) => LoadModelIntoPriceEditor(capturedModel, capturedProvider);
                _detectedModelsFlow.Controls.Add(chip);
            }
        }
        finally
        {
            _detectedModelsFlow.ResumeLayout(true);
        }

        _sectionHosts[SettingsSection.Pricing].PerformSectionLayout();
    }

    private void LoadModelIntoPriceEditor(string modelName, string? providerHint = null)
    {
        _suppressUiEvents = true;
        try
        {
            _editingPriceModelKey = modelName;
            _priceModelNameField.Value = modelName;
            if (_priceDrafts.TryGetValue(modelName, out var existing))
            {
                _priceInputField.Value = existing.InputText;
                _priceReadField.Value = existing.ReadText;
                _priceWriteField.Value = existing.WriteText;
                _priceOutputField.Value = existing.OutputText;
            }
            else
            {
                var rate = ModelPricingService.ResolveRate(modelName, providerHint);
                _priceInputField.Value = FormatPriceNumber(rate.InputPer1M);
                _priceReadField.Value = FormatPriceNumber(rate.CacheReadPer1M);
                _priceWriteField.Value = FormatPriceNumber(rate.CacheWritePer1M);
                _priceOutputField.Value = FormatPriceNumber(rate.OutputPer1M);
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdatePricingEditorStateAndPreview();
        RefreshValidationAndFooter();
        if (_sectionHosts.TryGetValue(SettingsSection.Pricing, out var host))
            host.AutoScrollPosition = Point.Empty;
    }

    private void FillEditorWithBuiltinRate()
    {
        string model = _priceModelNameField.Value.Trim();
        var rate = ModelPricingService.ResolveRate(string.IsNullOrEmpty(model) ? null : model);
        _suppressUiEvents = true;
        try
        {
            _priceInputField.Value = FormatPriceNumber(rate.InputPer1M);
            _priceReadField.Value = FormatPriceNumber(rate.CacheReadPer1M);
            _priceWriteField.Value = FormatPriceNumber(rate.CacheWritePer1M);
            _priceOutputField.Value = FormatPriceNumber(rate.OutputPer1M);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdatePricingEditorStateAndPreview();
        RefreshValidationAndFooter();
    }

    private void ClearPriceEditor()
    {
        _suppressUiEvents = true;
        try
        {
            ClearPriceEditorInternal();
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdatePricingEditorStateAndPreview();
        RefreshValidationAndFooter();
    }

    private void ClearPriceEditorInternal()
    {
        _editingPriceModelKey = null;
        _priceModelNameField.Value = string.Empty;
        _priceInputField.Value = string.Empty;
        _priceReadField.Value = string.Empty;
        _priceWriteField.Value = string.Empty;
        _priceOutputField.Value = string.Empty;
        _priceModelNameField.HasError = false;
        _priceInputField.HasError = false;
        _priceReadField.HasError = false;
        _priceWriteField.HasError = false;
        _priceOutputField.HasError = false;
        _priceEditorErrorLabel.Text = string.Empty;
        if (_priceFreeModelWarningBanner is not null && _priceFreeModelWarningBanner.Visible)
        {
            _priceFreeModelWarningBanner.Visible = false;
            _sectionHosts[SettingsSection.Pricing].PerformSectionLayout();
        }
        UpdatePricePreviewDisplay(string.Empty, null);
    }

    private bool HasPendingPriceEditorInput()
    {
        return !string.IsNullOrWhiteSpace(_priceModelNameField.Value)
            || !string.IsNullOrWhiteSpace(_priceInputField.Value)
            || !string.IsNullOrWhiteSpace(_priceReadField.Value)
            || !string.IsNullOrWhiteSpace(_priceWriteField.Value)
            || !string.IsNullOrWhiteSpace(_priceOutputField.Value);
    }

    private bool ValidatePriceEditor(out string? modelName, out ModelPrice? parsed, out string? errorMessage)
    {
        modelName = _priceModelNameField.Value.Trim();
        parsed = null;
        errorMessage = null;

        bool hasAny = HasPendingPriceEditorInput();
        if (!hasAny)
        {
            _priceModelNameField.HasError = false;
            _priceInputField.HasError = false;
            _priceReadField.HasError = false;
            _priceWriteField.HasError = false;
            _priceOutputField.HasError = false;
            return true;
        }

        bool okModel = !string.IsNullOrWhiteSpace(modelName);
        _priceModelNameField.HasError = !okModel;

        bool okIn = TryParsePriceRate(_priceInputField.Value, out double inVal, out string? inErr);
        bool okRead = TryParsePriceRate(_priceReadField.Value, out double readVal, out string? readErr);
        bool okWrite = TryParsePriceRate(_priceWriteField.Value, out double writeVal, out string? writeErr);
        bool okOut = TryParsePriceRate(_priceOutputField.Value, out double outVal, out string? outErr);

        _priceInputField.HasError = !okIn;
        _priceReadField.HasError = !okRead;
        _priceWriteField.HasError = !okWrite;
        _priceOutputField.HasError = !okOut;

        if (!okModel)
        {
            errorMessage = "请输入归一化模型名称";
            return false;
        }

        if (!okIn || !okRead || !okWrite || !okOut)
        {
            errorMessage = inErr ?? readErr ?? writeErr ?? outErr ?? "费率格式无效（范围 0 - 1,000,000，不可留空）";
            return false;
        }

        parsed = new ModelPrice(inVal, readVal, writeVal, outVal);
        return true;
    }

    private void UpdatePricingEditorStateAndPreview()
    {
        bool valid = ValidatePriceEditor(out string? modelName, out ModelPrice? parsed, out string? err);
        _priceEditorErrorLabel.Text = valid ? string.Empty : (err ?? string.Empty);

        string trimmedModel = modelName?.Trim() ?? string.Empty;
        bool isBuiltinFree = IsBuiltinFreeModel(trimmedModel, parsed);
        if (_priceFreeModelWarningBanner.Visible != isBuiltinFree)
        {
            _priceFreeModelWarningBanner.Visible = isBuiltinFree;
            _sectionHosts[SettingsSection.Pricing].PerformSectionLayout();
        }

        UpdatePricePreviewDisplay(trimmedModel, parsed);
    }

    private Dictionary<string, ModelPrice> BuildTemporaryCustomPricesMap(string? editorModel, ModelPrice? editorPrice)
    {
        var map = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, draft) in _priceDrafts)
        {
            if (!string.IsNullOrWhiteSpace(k) && draft.ParsedPrice is { } p)
            {
                map[k.Trim()] = p;
            }
        }

        if (!string.IsNullOrWhiteSpace(editorModel) && editorPrice is not null)
        {
            map[editorModel.Trim()] = editorPrice;
        }

        return map;
    }

    private bool IsBuiltinFreeModel(string? modelName, ModelPrice? editorPrice = null)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        string trimmed = modelName.Trim();
        var customPrices = BuildTemporaryCustomPricesMap(trimmed, editorPrice ?? new ModelPrice(1.0, 0.1, 1.0, 4.0));
        customPrices.TryGetValue(trimmed, out ModelPrice? customPrice);
        var est = ModelPricingService.Estimate(trimmed, string.Empty, 100_000, 0, 0, 20_000, customPrice);
        return est.Source == PriceSource.Free && est.EstimatedCostUsd == 0.0;
    }

    private bool HasUncommittedPriceEditorChanges()
    {
        if (!HasPendingPriceEditorInput())
        {
            return false;
        }

        if (!ValidatePriceEditor(out string? model, out ModelPrice? parsed, out _) || parsed is null || string.IsNullOrWhiteSpace(model))
        {
            return true;
        }

        if (_priceDrafts.TryGetValue(model, out var existing) && existing.ParsedPrice is { } ex && ex.Equals(parsed))
        {
            return false;
        }

        return true;
    }

    private void UpdatePricePreviewDisplay(string? modelName, ModelPrice? rate)
    {
        string trimmedModel = modelName?.Trim() ?? string.Empty;
        if (rate is null)
        {
            if (IsBuiltinFreeModel(trimmedModel))
            {
                _previewCostValueLabel.Text = "等效费用 $0.00";
                _previewSavedBadgeLabel.Text = "内置免费模型 · 自定义单价不生效";
                _previewSavedBadgeLabel.ForeColor = DarkPalette.WarningAmber;
                _previewSavedBadgeLabel.Left = _previewCostValueLabel.Right + DarkPalette.S(14, DeviceDpi);
                _previewDetailLabel.Text = "该模型在内置规则中为免费模型，自定义单价不会生效（dsh 归并规则模型除外）。";
                return;
            }

            _previewCostValueLabel.Text = "--";
            _previewSavedBadgeLabel.Text = string.Empty;
            _previewDetailLabel.Text = HasPendingPriceEditorInput()
                ? "请补全四项合法单价（不可留空）以实时试算等效账单。"
                : "填写四项单价，或点选下方的模型，即可预览示例账单。";
            return;
        }

        const long sampleUncached = 100_000;
        const long sampleCacheRead = 500_000;
        const long sampleCacheWrite = 50_000;
        const long sampleOutput = 20_000;

        // 构造临时自定义价格映射并直接复用正式计费服务 ModelPricingService.Estimate，确保试算与总览 100% 一致
        var customPrices = BuildTemporaryCustomPricesMap(trimmedModel, rate);
        ModelPrice? effectiveCustom = !string.IsNullOrEmpty(trimmedModel) && customPrices.TryGetValue(trimmedModel, out var mapped)
            ? mapped
            : rate;

        var est = ModelPricingService.Estimate(
            trimmedModel,
            string.Empty,
            sampleUncached,
            sampleCacheRead,
            sampleCacheWrite,
            sampleOutput,
            effectiveCustom);

        if (est.Source == PriceSource.Free && est.EstimatedCostUsd == 0.0)
        {
            _previewCostValueLabel.Text = "等效费用 $0.00";
            _previewSavedBadgeLabel.Text = "内置免费模型 · 自定义单价不生效";
            _previewSavedBadgeLabel.ForeColor = DarkPalette.WarningAmber;
            _previewSavedBadgeLabel.Left = _previewCostValueLabel.Right + DarkPalette.S(14, DeviceDpi);
            _previewDetailLabel.Text = "实际计费按内置免费规则返回 $0.00（dsh 归并规则模型除外），与总览保持一致。";
            return;
        }

        double inCost = ModelPricingService.Estimate(trimmedModel, string.Empty, sampleUncached, 0, 0, 0, effectiveCustom).EstimatedCostUsd;
        double readCost = ModelPricingService.Estimate(trimmedModel, string.Empty, 0, sampleCacheRead, 0, 0, effectiveCustom).EstimatedCostUsd;
        double writeCost = ModelPricingService.Estimate(trimmedModel, string.Empty, 0, 0, sampleCacheWrite, 0, effectiveCustom).EstimatedCostUsd;
        double outCost = ModelPricingService.Estimate(trimmedModel, string.Empty, 0, 0, 0, sampleOutput, effectiveCustom).EstimatedCostUsd;

        _previewCostValueLabel.Text = $"等效费用 {FormatPreciseUsd(est.EstimatedCostUsd)}";
        _previewSavedBadgeLabel.Text = est.CacheSavedUsd > 0
            ? $"相对无缓存节省 {FormatPreciseUsd(est.CacheSavedUsd)}"
            : "无额外缓存价差节省";
        _previewSavedBadgeLabel.ForeColor = est.CacheSavedUsd > 0 ? DarkPalette.CacheHigh : DarkPalette.TextMuted;
        _previewSavedBadgeLabel.Left = _previewCostValueLabel.Right + DarkPalette.S(14, DeviceDpi);

        _previewDetailLabel.Text =
            $"拆分：新输入 {FormatPreciseUsd(inCost)} + 缓存读 {FormatPreciseUsd(readCost)} + 缓存写 {FormatPreciseUsd(writeCost)} + 输出 {FormatPreciseUsd(outCost)}";
    }

    private void CommitPriceEditorToDrafts()
    {
        if (!HasPendingPriceEditorInput())
        {
            _priceEditorErrorLabel.Text = "请先输入模型名与四项费率单价";
            return;
        }

        if (!ValidatePriceEditor(out string? modelName, out ModelPrice? parsed, out string? err) || parsed is null || string.IsNullOrWhiteSpace(modelName))
        {
            _priceEditorErrorLabel.Text = err ?? "请检查模型名与四项单价（不可留空）";
            RefreshValidationAndFooter();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_editingPriceModelKey)
            && !string.Equals(_editingPriceModelKey, modelName, StringComparison.OrdinalIgnoreCase))
        {
            _priceDrafts.Remove(_editingPriceModelKey);
        }

        _priceDrafts[modelName] = new ModelPriceDraft(
            modelName,
            _priceInputField.Value.Trim(),
            _priceReadField.Value.Trim(),
            _priceWriteField.Value.Trim(),
            _priceOutputField.Value.Trim(),
            parsed);

        _suppressUiEvents = true;
        try
        {
            ClearPriceEditorInternal();
        }
        finally
        {
            _suppressUiEvents = false;
        }

        RebuildCustomPricesList();
        RefreshDetectedModelsUi();
        RefreshValidationAndFooter();
    }

    private void RebuildCustomPricesList()
    {
        int dpi = DeviceDpi;
        _customPricesListPanel.SuspendLayout();
        try
        {
            foreach (Control c in _customPricesListPanel.Controls)
            {
                c.Dispose();
            }
            _customPricesListPanel.Controls.Clear();

            if (_priceDrafts.Count == 0)
            {
                var empty = new Label
                {
                    Text = "当前未配置自定义模型费率覆盖，全部模型使用内置公开 API 估价。",
                    ForeColor = DarkPalette.TextMuted,
                    BackColor = Color.Transparent,
                    Font = _rowUiRegFont,
                    AutoSize = false,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft
                };
                _customPricesListPanel.Controls.Add(empty);
                _customPricesListPanel.Height = DarkPalette.S(34, dpi);
            }
            else
            {
                int y = 0;
                int rowH = DarkPalette.S(46, dpi);
                int gap = DarkPalette.S(6, dpi);
                foreach (var item in _priceDrafts.Values.OrderBy(v => v.ModelName, StringComparer.OrdinalIgnoreCase))
                {
                    var row = BuildCustomPriceRow(item, dpi);
                    row.Location = new Point(0, y);
                    row.Height = rowH;
                    row.Width = Math.Max(200, _customPricesListPanel.ClientSize.Width);
                    row.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                    _customPricesListPanel.Controls.Add(row);
                    y += rowH + gap;
                }
                _customPricesListPanel.Height = Math.Max(rowH, y - gap);
            }
        }
        finally
        {
            _customPricesListPanel.ResumeLayout(true);
        }

        _sectionHosts[SettingsSection.Pricing].PerformSectionLayout();
    }

    private Panel BuildCustomPriceRow(ModelPriceDraft draft, int dpi)
    {
        var row = new DoubleBufferedPanel { BackColor = Color.Transparent };
        row.Paint += (_, e) =>
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            var rect = new RectangleF(0.5f, 0.5f, row.Width - 1f, row.Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using var bg = new SolidBrush(DarkPalette.SubtleBg);
            using var bd = new Pen(draft.ParsedPrice is null ? DarkPalette.DangerRed : DarkPalette.BorderSubtle, 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);
        };

        var nameLbl = new Label
        {
            Text = draft.ModelName,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            Font = _rowMonoBoldFont,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(DarkPalette.S(10, dpi), DarkPalette.S(4, dpi)),
            Height = DarkPalette.S(18, dpi)
        };

        bool rowIsBuiltinFree = draft.ParsedPrice is not null && IsBuiltinFreeModel(draft.ModelName, draft.ParsedPrice);
        string summary = draft.ParsedPrice is { } p
            ? (rowIsBuiltinFree
                ? $"Input ${FormatPriceNumber(p.Input)} · Read ${FormatPriceNumber(p.Read)} · Write ${FormatPriceNumber(p.Write)} · Output ${FormatPriceNumber(p.Output)} / 1M  [内置免费·不生效]"
                : $"Input ${FormatPriceNumber(p.Input)}  ·  Read ${FormatPriceNumber(p.Read)}  ·  Write ${FormatPriceNumber(p.Write)}  ·  Output ${FormatPriceNumber(p.Output)}  / 1M")
            : "存在空白或非法数值，请编辑补全";

        var detailLbl = new Label
        {
            Text = summary,
            ForeColor = draft.ParsedPrice is null
                ? DarkPalette.DangerRed
                : rowIsBuiltinFree
                    ? DarkPalette.WarningAmber
                    : DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            Font = _rowMonoSmallFont,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(DarkPalette.S(10, dpi), DarkPalette.S(22, dpi)),
            Height = DarkPalette.S(19, dpi)
        };

        var editBtn = new ThemedActionButton("编辑", ActionButtonStyle.Ghost);
        editBtn.Click += (_, _) => LoadModelIntoPriceEditor(draft.ModelName);

        var deleteBtn = new ThemedActionButton("恢复内置", ActionButtonStyle.DangerGhost);
        deleteBtn.Click += (_, _) =>
        {
            _priceDrafts.Remove(draft.ModelName);
            if (string.Equals(_editingPriceModelKey, draft.ModelName, StringComparison.OrdinalIgnoreCase))
            {
                ClearPriceEditor();
            }
            RebuildCustomPricesList();
            RefreshDetectedModelsUi();
            RefreshValidationAndFooter();
        };

        row.Controls.AddRange([nameLbl, detailLbl, editBtn, deleteBtn]);
        row.Resize += (_, _) =>
        {
            int padR = DarkPalette.S(8, dpi);
            int gap = DarkPalette.S(6, dpi);
            int delW = DarkPalette.S(74, dpi);
            int editW = DarkPalette.S(54, dpi);
            int btnH = DarkPalette.S(26, dpi);
            int btnY = (row.Height - btnH) / 2;

            deleteBtn.Bounds = new Rectangle(row.Width - padR - delW, btnY, delW, btnH);
            editBtn.Bounds = new Rectangle(deleteBtn.Left - gap - editW, btnY, editW, btnH);
            int textW = Math.Max(80, editBtn.Left - DarkPalette.S(18, dpi));
            nameLbl.Width = textW;
            detailLbl.Width = textW;
        };

        return row;
    }

    // -------------------- 预算与缓存校验和列表 --------------------

    private bool ValidateBudgetAndCacheFields()
    {
        bool ok = true;

        string budgetRaw = _dailyBudgetField.Value.Trim().TrimStart('$');
        bool budgetValid = double.TryParse(budgetRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double bVal)
            && double.IsFinite(bVal) && bVal > 0 && bVal <= 100_000;
        _dailyBudgetField.HasError = !budgetValid;
        if (!budgetValid)
        {
            _dailyBudgetErrorLabel.Text = string.IsNullOrWhiteSpace(budgetRaw)
                ? "每日预算不能为空，请输入大于 0 且不超过 100,000 的数值。"
                : "每日预算必须是大于 0 且不超过 100,000 的有效数字。";
            _dailyBudgetErrorLabel.Visible = true;
            ok = false;
        }
        else
        {
            _dailyBudgetErrorLabel.Visible = false;
        }

        string cacheRaw = _defaultCacheField.Value.Trim();
        bool cacheValid = int.TryParse(cacheRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cVal)
            && cVal is >= 1 and <= 86400;
        _defaultCacheField.HasError = !cacheValid;
        if (cacheValid)
        {
            _defaultCacheHintLabel.ForeColor = DarkPalette.TextMuted;
            _defaultCacheHintLabel.Text = $"当前等效：{FormatDuration(cVal)}";
        }
        else
        {
            _defaultCacheHintLabel.ForeColor = DarkPalette.DangerRed;
            _defaultCacheHintLabel.Text = "请输入 1 - 86400 之间的整数秒数。";
            ok = false;
        }

        _sectionHosts[SettingsSection.BudgetAndCache].PerformSectionLayout();
        return ok;
    }

    private void CommitCacheOverrideFromEditor()
    {
        string model = _cacheModelField.Value.Trim();
        string secRaw = _cacheSecondsField.Value.Trim();

        bool okModel = !string.IsNullOrWhiteSpace(model);
        bool okSec = int.TryParse(secRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec) && sec is >= 1 and <= 86400;
        _cacheModelField.HasError = !okModel;
        _cacheSecondsField.HasError = !okSec;

        if (!okModel || !okSec)
        {
            _cacheEditorErrorLabel.Text = !okModel
                ? "请输入要覆盖的模型名称。"
                : "缓存时长必须是 1 - 86400 之间的整数秒数（不可留空）。";
            _cacheEditorErrorLabel.Visible = true;
            _sectionHosts[SettingsSection.BudgetAndCache].PerformSectionLayout();
            return;
        }

        _cacheSecondsDrafts[model] = sec;
        _suppressUiEvents = true;
        try
        {
            _cacheModelField.Value = string.Empty;
            _cacheSecondsField.Value = string.Empty;
            ClearCacheEditorError();
        }
        finally
        {
            _suppressUiEvents = false;
        }

        RebuildCacheOverridesList();
        RefreshValidationAndFooter();
    }

    private void ClearCacheEditorError()
    {
        _cacheModelField.HasError = false;
        _cacheSecondsField.HasError = false;
        _cacheEditorErrorLabel.Visible = false;
        _cacheEditorErrorLabel.Text = string.Empty;
    }

    private void RebuildCacheOverridesList()
    {
        int dpi = DeviceDpi;
        _cacheOverridesListPanel.SuspendLayout();
        try
        {
            foreach (Control c in _cacheOverridesListPanel.Controls)
            {
                c.Dispose();
            }
            _cacheOverridesListPanel.Controls.Clear();

            if (_cacheSecondsDrafts.Count == 0)
            {
                var empty = new Label
                {
                    Text = "未设置逐模型缓存覆盖，所有模型共用上方默认缓存有效时长。",
                    ForeColor = DarkPalette.TextMuted,
                    BackColor = Color.Transparent,
                    Font = _rowUiRegFont,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft
                };
                _cacheOverridesListPanel.Controls.Add(empty);
                _cacheOverridesListPanel.Height = DarkPalette.S(32, dpi);
            }
            else
            {
                int y = 0;
                int rowH = DarkPalette.S(36, dpi);
                int gap = DarkPalette.S(6, dpi);
                foreach (var (model, sec) in _cacheSecondsDrafts.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var row = new DoubleBufferedPanel
                    {
                        Location = new Point(0, y),
                        Size = new Size(Math.Max(200, _cacheOverridesListPanel.ClientSize.Width), rowH),
                        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                        BackColor = Color.Transparent
                    };
                    row.Paint += (_, e) =>
                    {
                        var g = e.Graphics;
                        DarkPalette.ConfigureHighQuality(g);
                        var rect = new RectangleF(0.5f, 0.5f, row.Width - 1f, row.Height - 1f);
                        float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
                        using var bg = new SolidBrush(DarkPalette.SubtleBg);
                        using var bd = new Pen(DarkPalette.BorderSubtle, 1f);
                        DarkPalette.FillRoundedRect(g, bg, rect, r);
                        DarkPalette.DrawRoundedRect(g, bd, rect, r);
                    };

                    var textLbl = new Label
                    {
                        Text = $"{model}   →   {sec} 秒 ({FormatDuration(sec)})",
                        ForeColor = DarkPalette.TextPrimary,
                        BackColor = Color.Transparent,
                        Font = _rowMonoRegFont,
                        AutoSize = false,
                        AutoEllipsis = true,
                        TextAlign = ContentAlignment.MiddleLeft,
                        Location = new Point(DarkPalette.S(10, dpi), 0),
                        Height = rowH
                    };

                    string capturedModel = model;
                    int capturedSec = sec;
                    var editBtn = new ThemedActionButton("编辑", ActionButtonStyle.Ghost);
                    editBtn.Click += (_, _) =>
                    {
                        _cacheModelField.Value = capturedModel;
                        _cacheSecondsField.Value = capturedSec.ToString(CultureInfo.InvariantCulture);
                    };
                    var delBtn = new ThemedActionButton("删除", ActionButtonStyle.DangerGhost);
                    delBtn.Click += (_, _) =>
                    {
                        _cacheSecondsDrafts.Remove(capturedModel);
                        RebuildCacheOverridesList();
                        RefreshValidationAndFooter();
                    };

                    row.Controls.AddRange([textLbl, editBtn, delBtn]);
                    row.Resize += (_, _) =>
                    {
                        int padR = DarkPalette.S(8, dpi);
                        int btnGap = DarkPalette.S(6, dpi);
                        int delW = DarkPalette.S(54, dpi);
                        int editW = DarkPalette.S(54, dpi);
                        int btnH = DarkPalette.S(24, dpi);
                        int btnY = (row.Height - btnH) / 2;
                        delBtn.Bounds = new Rectangle(row.Width - padR - delW, btnY, delW, btnH);
                        editBtn.Bounds = new Rectangle(delBtn.Left - btnGap - editW, btnY, editW, btnH);
                        textLbl.Width = Math.Max(80, editBtn.Left - DarkPalette.S(16, dpi));
                    };

                    _cacheOverridesListPanel.Controls.Add(row);
                    y += rowH + gap;
                }
                _cacheOverridesListPanel.Height = Math.Max(rowH, y - gap);
            }
        }
        finally
        {
            _cacheOverridesListPanel.ResumeLayout(true);
        }

        _sectionHosts[SettingsSection.BudgetAndCache].PerformSectionLayout();
    }

    // -------------------- 悬浮窗辅助 --------------------

    private void SelectHudMetric(HudMetric metric)
    {
        _selectedHudMetric = Enum.IsDefined(metric) ? metric : HudMetric.Tokens;
        foreach (var (m, card) in _hudMetricCards)
        {
            card.IsSelected = m == _selectedHudMetric;
        }
    }

    private void SelectPinMode(HudPinMode mode)
    {
        _selectedPinMode = Enum.IsDefined(mode) ? mode : HudPinMode.AlwaysOnTop;
        _pinAlwaysOnTopBtn.ButtonStyle = _selectedPinMode == HudPinMode.AlwaysOnTop
            ? ActionButtonStyle.PrimarySoft
            : ActionButtonStyle.Secondary;
        _pinToDesktopBtn.ButtonStyle = _selectedPinMode == HudPinMode.PinToDesktop
            ? ActionButtonStyle.PrimarySoft
            : ActionButtonStyle.Secondary;
    }

    // ==================== 全局校验与保存逻辑 ====================

    private bool RefreshPathFieldValidation(ThemedTextField field)
    {
        string raw = field.Value.Trim();
        Label hint = _pathHintLabels[field];
        if (string.IsNullOrEmpty(raw))
        {
            field.HasError = false;
            hint.ForeColor = DarkPalette.TextMuted;
            hint.Text = "当前留空：使用自动识别路径";
            return true;
        }

        if (!IsValidAbsolutePath(raw))
        {
            field.HasError = true;
            hint.ForeColor = DarkPalette.DangerRed;
            hint.Text = "请输入合法的绝对路径（例如 D:\\Logs\\Codex），不可包含非法字符";
            return false;
        }

        bool isFileField = field == _dshLedgerField || field == _magpieLogField;
        if (isFileField && IsDisallowedCredentialFilePath(raw))
        {
            field.HasError = true;
            hint.ForeColor = DarkPalette.DangerRed;
            hint.Text = "已拦截：禁止将认证/凭据文件（如 auth.json、credentials.json、.env、tokens.json、secrets.json）设为日志路径";
            return false;
        }

        field.HasError = false;
        bool exists = isFileField ? File.Exists(raw) : Directory.Exists(raw);
        if (exists)
        {
            hint.ForeColor = DarkPalette.LiveGreen;
            hint.Text = isFileField ? "已定位到本机文件" : "已定位到本机目录";
        }
        else
        {
            hint.ForeColor = DarkPalette.WarningAmber;
            hint.Text = isFileField ? "提示：当前尚未找到该文件（仍可保存）" : "提示：当前尚未找到该目录（仍可保存）";
        }
        return true;
    }

    private void RefreshCodexChangedBanner()
    {
        string? currentCodex = NormalizeNullablePath(_codexHomeField.Value);
        bool changed = !string.Equals(currentCodex, _initialAnalysis.CodexHome, StringComparison.OrdinalIgnoreCase);
        _codexChangedBanner.Visible = !_isCodexProbing && changed;
        _sectionHosts[SettingsSection.DataSources].PerformSectionLayout();
    }

    private AnalysisOptions TryBuildPreviewPathOptions()
    {
        static string? SafePath(ThemedTextField f)
        {
            string? p = NormalizeNullablePath(f.Value);
            return p is not null && IsValidAbsolutePath(p) ? p : null;
        }

        return new AnalysisOptions
        {
            CodexHome = SafePath(_codexHomeField),
            ClaudeHome = SafePath(_claudeHomeField),
            AntigravityHome = SafePath(_antigravityHomeField),
            DshLedger = SafePath(_dshLedgerField),
            MagpieLog = SafePath(_magpieLogField)
        };
    }

    private ValidationReport ValidateAllSections()
    {
        // 1. 数据源路径
        ThemedTextField[] pathFields = [_codexHomeField, _claudeHomeField, _antigravityHomeField, _dshLedgerField, _magpieLogField];
        foreach (var f in pathFields)
        {
            if (!RefreshPathFieldValidation(f))
            {
                bool isCredentialBlocked = (f == _dshLedgerField || f == _magpieLogField)
                    && IsDisallowedCredentialFilePath(f.Value.Trim());
                string msg = isCredentialBlocked
                    ? "已拦截认证/凭据文件：DshLedger 与 MagpieLog 不可指向 auth.json、credentials.json、.env、tokens.json、secrets.json 等敏感文件。"
                    : "数据源路径无效：非空路径必须是合法的绝对路径。";
                return new ValidationReport(false, SettingsSection.DataSources, msg);
            }
        }

        // 2. 模型费率（检查所有已存草稿 + 检查编辑器中未提交/非法项）
        foreach (var draft in _priceDrafts.Values)
        {
            if (draft.ParsedPrice is null || !draft.ParsedPrice.Valid)
            {
                return new ValidationReport(false, SettingsSection.Pricing, $"模型「{draft.ModelName}」费率不完整或无效，请补全（不可留空）。");
            }
        }

        if (HasPendingPriceEditorInput())
        {
            if (!ValidatePriceEditor(out _, out _, out string? priceErr))
            {
                return new ValidationReport(false, SettingsSection.Pricing, $"模型费率编辑器存在错误：{priceErr}");
            }
        }

        // 3. 预算及缓存
        if (!ValidateBudgetAndCacheFields())
        {
            return new ValidationReport(false, SettingsSection.BudgetAndCache, "请检查每日预算（>0 且 <=100,000）及默认缓存时长（1 - 86400 秒）。");
        }

        if (!string.IsNullOrWhiteSpace(_cacheModelField.Value) || !string.IsNullOrWhiteSpace(_cacheSecondsField.Value))
        {
            bool okModel = !string.IsNullOrWhiteSpace(_cacheModelField.Value);
            bool okSec = int.TryParse(_cacheSecondsField.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s is >= 1 and <= 86400;
            if (!okModel || !okSec)
            {
                return new ValidationReport(false, SettingsSection.BudgetAndCache, "逐模型缓存覆盖输入不完整，请补全或清空后保存。");
            }
        }

        return new ValidationReport(true, null, null);
    }

    private bool TryBuildCandidateOptions(out AnalysisOptions? candidate, out double dailyBudget, out double hudOpacity)
    {
        candidate = null;
        dailyBudget = _initialAppSettings.DailyBudgetUsd;
        hudOpacity = Math.Clamp(_opacitySlider.Value / 100.0, 0.30, 1.00);

        string budgetRaw = _dailyBudgetField.Value.Trim().TrimStart('$');
        if (!double.TryParse(budgetRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double bVal)
            || !double.IsFinite(bVal) || bVal <= 0 || bVal > 100_000)
        {
            return false;
        }
        dailyBudget = bVal;

        if (!int.TryParse(_defaultCacheField.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int defCache)
            || defCache is < 1 or > 86400)
        {
            return false;
        }

        var prices = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in _priceDrafts)
        {
            if (v.ParsedPrice is null)
            {
                return false;
            }
            prices[k.Trim()] = v.ParsedPrice;
        }

        var cacheMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in _cacheSecondsDrafts)
        {
            cacheMap[k.Trim()] = v;
        }

        candidate = new AnalysisOptions
        {
            CodexHome = _isCodexProbing ? _initialAnalysis.CodexHome : NormalizeNullablePath(_codexHomeField.Value),
            ClaudeHome = NormalizeNullablePath(_claudeHomeField.Value),
            AntigravityHome = NormalizeNullablePath(_antigravityHomeField.Value),
            DshLedger = NormalizeNullablePath(_dshLedgerField.Value),
            MagpieLog = NormalizeNullablePath(_magpieLogField.Value),
            Prices = prices,
            CacheSeconds = cacheMap,
            DefaultCacheSeconds = defCache,
            BudgetAlerts = _budgetAlertsToggle.Checked,
            HudMetric = _selectedHudMetric
        };
        return true;
    }

    private (bool AnalysisChanged, bool AppChanged) ComputeDirtyFlags()
    {
        bool appChanged =
            Math.Abs(ParseBudgetOrDefault() - _initialAppSettings.DailyBudgetUsd) > 1e-12
            || _capsuleVisibleToggle.Checked != _initialAppSettings.CapsuleVisible
            || _selectedPinMode != _initialAppSettings.HudPinMode
            || _edgeAutoHideToggle.Checked != _initialAppSettings.HudEdgeAutoHide
            || _clickThroughToggle.Checked != _initialAppSettings.HudClickThrough
            || _lockPositionToggle.Checked != _initialAppSettings.HudLockPosition
            || _autoHideFullscreenToggle.Checked != _initialAppSettings.HudAutoHideFullscreen
            || Math.Abs((_opacitySlider.Value / 100.0) - Math.Clamp(_initialAppSettings.HudOpacity, 0.30, 1.00)) > 0.005
            || _startWithWindowsToggle.Checked != _initialAppSettings.StartWithWindows;

        if (!TryBuildCandidateOptions(out AnalysisOptions? cand, out _, out _) || cand is null)
        {
            return (true, appChanged);
        }

        bool analysisChanged = !AreAnalysisOptionsEqual(_initialAnalysis, cand) || HasUncommittedPriceEditorChanges();
        return (analysisChanged, appChanged);
    }

    private double ParseBudgetOrDefault()
    {
        string raw = _dailyBudgetField.Value.Trim().TrimStart('$');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : -1;
    }

    private void RefreshValidationAndFooter()
    {
        var report = ValidateAllSections();
        var (analysisChanged, appChanged) = ComputeDirtyFlags();
        bool anyChanged = analysisChanged || appChanged;

        // 左侧导航状态微标
        bool hasDiagProblem = _latestSnapshot?.Diagnostics.Any(d => !d.Available) == true
            || (_latestSnapshot?.Warnings.Count ?? 0) > 0;
        _navButtons[SettingsSection.DataSources].StatusDotColor = report.FirstErrorSection == SettingsSection.DataSources
            ? DarkPalette.DangerRed
            : hasDiagProblem
                ? DarkPalette.WarningAmber
                : null;
        _navButtons[SettingsSection.Pricing].StatusDotColor = report.FirstErrorSection == SettingsSection.Pricing
            ? DarkPalette.DangerRed
            : null;
        _navButtons[SettingsSection.BudgetAndCache].StatusDotColor = report.FirstErrorSection == SettingsSection.BudgetAndCache
            ? DarkPalette.DangerRed
            : null;

        _resetButton.Enabled = anyChanged;

        if ((_hasCorruptedConfigWarning && analysisChanged) || _hasCorruptedSettingsWarning)
        {
            _saveButton.Text = _hasCorruptedSettingsWarning && !(_hasCorruptedConfigWarning && analysisChanged)
                ? "备份并重建设置"
                : "保存覆盖配置文件";
            _saveButton.ButtonStyle = ActionButtonStyle.Danger;
        }
        else
        {
            _saveButton.Text = "保存并应用";
            _saveButton.ButtonStyle = ActionButtonStyle.Primary;
        }
        LayoutFooterControls();

        if (!report.IsValid)
        {
            _footerStatusLabel.ForeColor = DarkPalette.DangerRed;
            _footerStatusLabel.Text = report.ErrorMessage ?? "存在未通过校验的配置项";
        }
        else if (_hasCorruptedSettingsWarning)
        {
            _footerStatusLabel.ForeColor = DarkPalette.WarningAmber;
            _footerStatusLabel.Text = "原 settings.json 损坏，点击保存并确认后将自动备份并重建";
        }
        else if (_hasCorruptedConfigWarning && !analysisChanged)
        {
            _footerStatusLabel.ForeColor = DarkPalette.WarningAmber;
            _footerStatusLabel.Text = appChanged
                ? "已修改界面偏好（不会覆盖损坏的 analysis.json）"
                : "原 analysis.json 解析异常，未改动时绝不覆盖原文件";
        }
        else if (anyChanged)
        {
            _footerStatusLabel.ForeColor = DarkPalette.Accent;
            _footerStatusLabel.Text = analysisChanged && appChanged
                ? "有未保存的分析配置与悬浮窗修改"
                : analysisChanged
                    ? "有未保存的分析配置修改（analysis.json）"
                    : "有未保存的预算 / 悬浮窗偏好修改";
        }
        else
        {
            _footerStatusLabel.ForeColor = DarkPalette.TextMuted;
            _footerStatusLabel.Text = "所有配置均已同步";
        }
    }

    private void TrySaveAndClose()
    {
        var report = ValidateAllSections();
        if (!report.IsValid)
        {
            if (report.FirstErrorSection.HasValue)
            {
                SelectSection(report.FirstErrorSection.Value);
            }
            RefreshValidationAndFooter();
            MessageBox.Show(this, report.ErrorMessage ?? "请修正红色高亮的配置项后再保存。", "Tokra · 配置校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // 若模型费率编辑器中有合法且与列表不同的待提交项，先询问确认，避免静默忽略
        if (HasUncommittedPriceEditorChanges())
        {
            if (ValidatePriceEditor(out string? pendingModel, out ModelPrice? pendingPrice, out _))
            {
                var dr = MessageBox.Show(
                    this,
                    $"模型费率编辑器中还有「{pendingModel}」尚未加入到覆盖列表。\n\n选择「是」将该项加入覆盖并保存；选择「否」放弃该条草稿并继续保存；选择「取消」返回编辑。",
                    "Tokra · 确认未提交费率",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);
                if (dr == DialogResult.Cancel)
                {
                    SelectSection(SettingsSection.Pricing);
                    return;
                }
                if (dr == DialogResult.Yes && pendingPrice is not null && !string.IsNullOrWhiteSpace(pendingModel))
                {
                    CommitPriceEditorToDrafts();
                }
                else if (dr == DialogResult.No)
                {
                    ClearPriceEditor();
                }
            }
        }

        // 同样处理逐模型缓存覆盖编辑器中已填完整但未点「添加」的草稿
        if (!string.IsNullOrWhiteSpace(_cacheModelField.Value) && !string.IsNullOrWhiteSpace(_cacheSecondsField.Value))
        {
            CommitCacheOverrideFromEditor();
        }

        if (!TryBuildCandidateOptions(out AnalysisOptions? newOptions, out double dailyBudget, out double hudOpacity) || newOptions is null)
        {
            RefreshValidationAndFooter();
            MessageBox.Show(this, "请检查表单数值是否有效。", "Tokra · 配置校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        bool analysisChanged = !AreAnalysisOptionsEqual(_initialAnalysis, newOptions);

        // 二次确认 1：CodexHome 变更提示
        bool codexChanged = !string.Equals(newOptions.CodexHome, _initialAnalysis.CodexHome, StringComparison.OrdinalIgnoreCase);
        if (codexChanged)
        {
            string targetDesc = newOptions.CodexHome ?? "（恢复自动识别）";
            var confirmCodex = MessageBox.Show(
                this,
                $"您正在修改 CodexHome 为：\n{targetDesc}\n\nCodexHome 同时决定 Codex 日志目录、模型体检配置与手动 CLI 的登录环境。确认保存该更改？",
                "Tokra · 确认切换 CodexHome",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirmCodex != DialogResult.Yes)
            {
                return;
            }
        }

        // 二次确认 2：损坏配置文件防静默覆盖硬规则
        bool shouldWriteAnalysis = analysisChanged;
        if (_hasCorruptedConfigWarning)
        {
            if (!analysisChanged)
            {
                // 用户未主动修改分析配置：绝不覆盖原损坏文件！
                shouldWriteAnalysis = false;
            }
            else
            {
                var confirmOverwrite = MessageBox.Show(
                    this,
                    $"检测到原 analysis.json 文件存在解析异常：\n{_corruptConfigWarning}\n\n继续保存将使用您当前编辑的配置覆盖原文件。建议提前备份原文件。\n\n是否确认覆盖配置文件？",
                    "Tokra · 确认覆盖损坏配置",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (confirmOverwrite != DialogResult.Yes)
                {
                    return;
                }
            }
        }

        // 二次确认 3：损坏 settings.json 防静默覆盖，确认后先备份 .corrupt.<时间戳>.bak 再重建
        ConfirmedOverwriteCorruptedSettings = false;
        if (_hasCorruptedSettingsWarning)
        {
            var confirmRebuildSettings = MessageBox.Show(
                this,
                $"检测到原 settings.json 文件存在解析异常：\n{_corruptSettingsWarning}\n\n继续保存将先备份原损坏文件为 .corrupt.<时间戳>.bak，并重建新的 settings.json。\n\n是否确认备份并重建？",
                "Tokra · 确认重建界面配置",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirmRebuildSettings != DialogResult.Yes)
            {
                return;
            }

            ConfirmedOverwriteCorruptedSettings = true;
        }

        // 校验与落盘
        try
        {
            newOptions.Validate();
            if (shouldWriteAnalysis && _saveAnalysisToDisk)
            {
                newOptions.Save(AnalysisOptionsPathOverride);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"保存分析配置失败，窗口未关闭，请检查路径权限或内容后重试。\n\n错误详情：{ex.Message}",
                "Tokra · 保存失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        Result = new SettingsDialogResult(
            UpdatedAnalysisOptions: shouldWriteAnalysis ? newOptions : _initialAnalysis,
            AnalysisOptionsChanged: shouldWriteAnalysis,
            DailyBudgetUsd: dailyBudget,
            CapsuleVisible: _capsuleVisibleToggle.Checked,
            HudPinMode: _selectedPinMode,
            HudEdgeAutoHide: _edgeAutoHideToggle.Checked,
            HudClickThrough: _clickThroughToggle.Checked,
            HudLockPosition: _lockPositionToggle.Checked,
            HudAutoHideFullscreen: _autoHideFullscreenToggle.Checked,
            HudOpacity: hudOpacity,
            StartWithWindows: _startWithWindowsToggle.Checked);

        DialogResult = DialogResult.OK;
        Close();
    }

    // ==================== 通用辅助方法 ====================

    private ThemedCardPanel CreateCard(int dpi)
    {
        return new ThemedCardPanel
        {
            Padding = new Padding(DarkPalette.S(16, dpi), DarkPalette.S(14, dpi), DarkPalette.S(16, dpi), DarkPalette.S(14, dpi))
        };
    }

    private Panel CreateSectionSubTitle(string title, string subtitle, int dpi)
    {
        var panel = new DoubleBufferedPanel { Height = DarkPalette.S(38, dpi), BackColor = Color.Transparent };
        var t = new Label
        {
            Text = title,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, 0)
        };
        BindDpiFont(t, 13.5f, style: FontStyle.Bold);
        var s = new Label
        {
            Text = subtitle,
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(0, DarkPalette.S(20, dpi)),
            Height = DarkPalette.S(17, dpi)
        };
        BindDpiFont(s, 13f);
        _toolTip.SetToolTip(s, subtitle);
        panel.Controls.AddRange([t, s]);
        panel.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            int width = Math.Max(40, panel.Width);
            int height = Math.Max(DarkPalette.S(19, curDpi), s.GetPreferredSize(new Size(width, 0)).Height);
            s.Bounds = new Rectangle(0, DarkPalette.S(23, curDpi), width, height);
            int neededH = s.Bottom + DarkPalette.S(1, curDpi);
            if (panel.Height != neededH)
            {
                panel.Height = neededH;
            }
        };
        return panel;
    }

    private AlertBannerPanel CreateAlertMessageBanner(AlertSeverity severity, string message, int dpi)
    {
        var banner = new AlertBannerPanel(severity)
        {
            Height = DarkPalette.S(54, dpi),
            Padding = new Padding(DarkPalette.S(12, dpi), DarkPalette.S(8, dpi), DarkPalette.S(12, dpi), DarkPalette.S(8, dpi))
        };
        var lbl = new Label
        {
            Text = message,
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        BindDpiFont(lbl, 12f);
        banner.Controls.Add(lbl);
        return banner;
    }

    private Panel CreateLabeledInputCell(string caption, ThemedTextField field, int dpi)
    {
        var cell = new DoubleBufferedPanel { BackColor = Color.Transparent };
        var lbl = new Label
        {
            Text = caption,
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(0, 0)
        };
        BindDpiFont(lbl, 12.5f);
        cell.Controls.AddRange([lbl, field]);
        cell.Resize += (_, _) =>
        {
            int curDpi = DeviceDpi;
            field.Bounds = new Rectangle(0, DarkPalette.S(22, curDpi), cell.Width, DarkPalette.S(30, curDpi));
        };
        return cell;
    }

    private static void AddVerticalStack(ThemedCardPanel card, int dpi, IReadOnlyList<Control> children, int gap)
    {
        foreach (Control child in children)
        {
            card.Controls.Add(child);
        }

        void Relayout()
        {
            int curDpi = card.DeviceDpi > 0 ? card.DeviceDpi : dpi;
            int padL = card.Padding.Left;
            int padT = card.Padding.Top;
            int padR = card.Padding.Right;
            int padB = card.Padding.Bottom;
            int innerW = Math.Max(120, card.ClientSize.Width - padL - padR);
            int y = padT;
            int gapPx = DarkPalette.S(gap, curDpi);

            foreach (Control child in children)
            {
                if (!child.Visible)
                {
                    continue;
                }

                child.Location = new Point(padL, y);
                if (child is FlowLayoutPanel flp)
                {
                    flp.MaximumSize = new Size(innerW, 0);
                    flp.Width = innerW;
                    Size pref = flp.GetPreferredSize(new Size(innerW, 0));
                    flp.Height = Math.Max(DarkPalette.S(28, curDpi), pref.Height);
                }
                else
                {
                    child.Width = innerW;
                }
                y += child.Height + gapPx;
            }

            int targetH = (y > padT ? y - gapPx : padT) + padB;
            if (card.Height != targetH)
            {
                card.Height = targetH;
            }
        }

        card.LayoutCallback = Relayout;
        card.Resize += (_, _) => Relayout();
        Relayout();
    }

    private void OpenConfigDirectory()
    {
        try
        {
            string targetFile = AnalysisOptionsPathOverride ?? AnalysisOptions.DefaultPath;
            string dir = Path.GetDirectoryName(targetFile)
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tokra");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开配置目录：{ex.Message}", "Tokra", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void TrySetInitialDirectory(OpenFileDialog dlg, string currentValue)
    {
        string trimmed = currentValue.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                dlg.InitialDirectory = dir;
            }
        }
        catch
        {
            // 忽略非法路径
        }
    }

    private static string? NormalizeNullablePath(string raw)
    {
        string trimmed = raw.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool IsValidAbsolutePath(string path)
    {
        return Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;
    }

    private static readonly HashSet<string> DisallowedCredentialFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth.json",
        "credentials.json",
        ".credentials.json",
        ".env",
        "tokens.json",
        "token.json",
        "secrets.json",
        "secret.json",
        "api_key.json",
        "apikey.json",
        "oauth.json",
        "keychain.json",
        "id_rsa",
        "id_ed25519"
    };

    internal static bool IsDisallowedCredentialFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim();
        string fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (DisallowedCredentialFileNames.Contains(fileName))
        {
            return true;
        }

        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string ext = Path.GetExtension(fileName);
        return ext.Equals(".pem", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".key", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".p12", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParsePriceRate(string raw, out double value, out string? error)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            value = 0;
            error = "单价不可留空（免费请显式输入 0）";
            return false;
        }

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value)
            || value < 0
            || value > 1_000_000)
        {
            error = "单价必须是 0 至 1,000,000 之间的有限数值";
            return false;
        }

        error = null;
        return true;
    }

    private static bool AreAnalysisOptionsEqual(AnalysisOptions a, AnalysisOptions b)
    {
        if (!string.Equals(a.CodexHome, b.CodexHome, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.ClaudeHome, b.ClaudeHome, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.AntigravityHome, b.AntigravityHome, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.DshLedger, b.DshLedger, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.MagpieLog, b.MagpieLog, StringComparison.OrdinalIgnoreCase)
            || a.DefaultCacheSeconds != b.DefaultCacheSeconds
            || a.BudgetAlerts != b.BudgetAlerts
            || a.HudMetric != b.HudMetric)
        {
            return false;
        }

        if (a.Prices.Count != b.Prices.Count || a.CacheSeconds.Count != b.CacheSeconds.Count)
        {
            return false;
        }

        foreach (var (k, v) in a.Prices)
        {
            if (!b.Prices.TryGetValue(k, out var bv) || !v.Equals(bv))
            {
                return false;
            }
        }

        foreach (var (k, v) in a.CacheSeconds)
        {
            if (!b.CacheSeconds.TryGetValue(k, out int bv) || v != bv)
            {
                return false;
            }
        }

        return true;
    }

    private static string FormatFullPrecisionNumber(double value)
    {
        if (!double.IsFinite(value) || value == 0.0)
        {
            return "0";
        }

        string text = value.ToString("0.################", CultureInfo.InvariantCulture);
        if (text is "0" or "-0")
        {
            return value.ToString("G17", CultureInfo.InvariantCulture);
        }

        return text;
    }

    private static string FormatPriceNumber(double value)
    {
        return FormatFullPrecisionNumber(value);
    }

    private static string FormatPreciseUsd(double usd)
    {
        if (!double.IsFinite(usd) || usd <= 0)
        {
            return "$0.00";
        }

        if (usd < 0.01)
        {
            return "$" + usd.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        return "$" + usd.ToString("0.000", CultureInfo.InvariantCulture);
    }

    private static string FormatDuration(int seconds)
    {
        if (seconds < 60) return $"{seconds} 秒";
        if (seconds % 3600 == 0) return $"{seconds / 3600} 小时";
        if (seconds % 60 == 0) return $"{seconds / 60} 分钟";
        int mins = seconds / 60;
        int rem = seconds % 60;
        if (mins >= 60)
        {
            int hrs = mins / 60;
            mins %= 60;
            return $"{hrs} 小时 {mins} 分 {rem} 秒";
        }
        return $"{mins} 分 {rem} 秒";
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ==================== 内部数据模型与自绘控件 ====================

    private readonly record struct ValidationReport(bool IsValid, SettingsSection? FirstErrorSection, string? ErrorMessage);

    private sealed class ModelPriceDraft(
        string modelName,
        string inputText,
        string readText,
        string writeText,
        string outputText,
        ModelPrice? parsedPrice)
    {
        public string ModelName { get; } = modelName;
        public string InputText { get; set; } = inputText;
        public string ReadText { get; set; } = readText;
        public string WriteText { get; set; } = writeText;
        public string OutputText { get; set; } = outputText;
        public ModelPrice? ParsedPrice { get; set; } = parsedPrice;

        public static ModelPriceDraft FromModelPrice(string modelName, ModelPrice rate) => new(
            modelName,
            FormatPriceNumber(rate.Input),
            FormatPriceNumber(rate.Read),
            FormatPriceNumber(rate.Write),
            FormatPriceNumber(rate.Output),
            rate);
    }

    private enum NavIconKind { DataSources, Pricing, Budget, Hud, About }
    private enum AlertSeverity { Info, Warning, Danger }
    private enum ActionButtonStyle { Primary, PrimarySoft, Secondary, Ghost, Subtle, Danger, DangerGhost }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
    }

    private sealed class ThemedCardPanel : Panel
    {
        public Action? LayoutCallback { get; set; }

        public ThemedCardPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = DarkPalette.WindowBg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int dpi = DeviceDpi;
            using (var winBg = new SolidBrush(DarkPalette.WindowBg))
            {
                e.Graphics.FillRectangle(winBg, ClientRectangle);
            }

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2f, dpi) : 0f;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(2f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(e.Graphics, rect, dpi, hovered: false);
        }
    }

    private sealed class AlertBannerPanel : Panel
    {
        private readonly AlertSeverity _severity;
        private readonly bool _dockedFlat;

        public AlertBannerPanel(AlertSeverity severity, bool dockedFlat = false)
        {
            _severity = severity;
            _dockedFlat = dockedFlat;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = DarkPalette.WindowBg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            Color accent = _severity switch
            {
                AlertSeverity.Danger => DarkPalette.DangerRed,
                AlertSeverity.Warning => DarkPalette.WarningAmber,
                _ => DarkPalette.Accent
            };

            int bgAlpha = DarkPalette.Current.IsLight ? 24 : 30;
            Color bgCol = DarkPalette.Blend(accent, DarkPalette.Surface, bgAlpha / 255f);
            Color bdCol = DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 120 : 115);

            if (_dockedFlat)
            {
                using var bg = new SolidBrush(bgCol);
                using var bottom = new Pen(bdCol, 1f);
                g.FillRectangle(bg, ClientRectangle);
                g.DrawLine(bottom, 0, Height - 1, Width, Height - 1);
                return;
            }

            using (var parentBg = new SolidBrush(Parent?.BackColor ?? DarkPalette.WindowBg))
            {
                g.FillRectangle(parentBg, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using (var bg = new SolidBrush(bgCol))
            using (var bd = new Pen(bdCol, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);
            }
        }
    }

    private sealed class ScrollableSectionHost : Panel
    {
        private int _dpi;
        private readonly List<Control> _items = [];
        private readonly Label _titleLabel;
        private readonly Label _subLabel;
        private Font _titleFont;
        private Font _subFont;

        public ScrollableSectionHost(int dpi)
        {
            _dpi = dpi;
            DoubleBuffered = true;
            AutoScroll = true;
            BackColor = DarkPalette.WindowBg;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _titleFont = DarkPalette.CreateUiPixelFont(17f, dpi, FontStyle.Bold);
            _subFont = DarkPalette.CreateUiPixelFont(13f, dpi);

            _titleLabel = new Label
            {
                ForeColor = DarkPalette.TextPrimary,
                BackColor = Color.Transparent,
                Font = _titleFont,
                AutoSize = true
            };
            _subLabel = new Label
            {
                ForeColor = DarkPalette.TextSecondary,
                BackColor = Color.Transparent,
                Font = _subFont,
                AutoSize = false,
                Height = DarkPalette.S(20, dpi),
                AutoEllipsis = true
            };

            Controls.AddRange([_titleLabel, _subLabel]);
        }

        public void UpdateDpi(int dpi)
        {
            _dpi = dpi;
            Font oldTitle = _titleFont;
            Font oldSub = _subFont;
            _titleFont = DarkPalette.CreateUiPixelFont(17f, dpi, FontStyle.Bold);
            _subFont = DarkPalette.CreateUiPixelFont(13f, dpi);
            _titleLabel.Font = _titleFont;
            _subLabel.Font = _subFont;
            _subLabel.Height = DarkPalette.S(20, dpi);
            oldTitle.Dispose();
            oldSub.Dispose();
            PerformSectionLayout();
        }

        public void AddHeader(string title, string subtitle)
        {
            _titleLabel.Text = title;
            _subLabel.Text = subtitle;
        }

        public void AddSectionItem(Control control)
        {
            _items.Add(control);
            Controls.Add(control);
        }

        public void PerformSectionLayout()
        {
            if (IsDisposed || ClientSize.Width <= 0)
            {
                return;
            }

            // 若首次布局前后纵向滚动条状态变化，补跑一次以收敛内容宽度
            for (int pass = 0; pass < 2; pass++)
            {
                bool hadVScroll = VerticalScroll.Visible;
                int scrollX = AutoScrollPosition.X;
                int scrollY = AutoScrollPosition.Y;
                int padX = DarkPalette.S(20, _dpi);
                int padTop = DarkPalette.S(16, _dpi);
                int padBottom = DarkPalette.S(20, _dpi);
                int scrollReserve = hadVScroll ? SystemInformation.VerticalScrollBarWidth : DarkPalette.S(4, _dpi);
                int availW = Math.Max(220, Width - padX * 2 - scrollReserve);
                int gap = DarkPalette.S(12, _dpi);

                SuspendLayout();
                try
                {
                    int y = padTop;
                    _titleLabel.Location = new Point(padX + scrollX, y + scrollY);
                    y += DarkPalette.S(27, _dpi);

                int subHeight = Math.Max(DarkPalette.S(20, _dpi), _subLabel.GetPreferredSize(new Size(availW, 0)).Height);
                _subLabel.Bounds = new Rectangle(padX + scrollX, y + scrollY, availW, subHeight);
                y += subHeight + DarkPalette.S(10, _dpi);

                    foreach (Control item in _items)
                    {
                        if (!item.Visible)
                        {
                            continue;
                        }

                        item.Location = new Point(padX + scrollX, y + scrollY);
                        item.Width = availW;
                        if (item is ThemedCardPanel card)
                        {
                            card.LayoutCallback?.Invoke();
                        }
                        y += item.Height + gap;
                    }

                    AutoScrollMinSize = new Size(0, y + padBottom);
                }
                finally
                {
                    ResumeLayout(true);
                }

                // 从宽窗切换到窄窗时，曾隐藏的分区可能仍持有上一次的滚动范围。
                if (HorizontalScroll.Visible && _items.All(c => !c.Visible || c.Right - scrollX <= ClientSize.Width))
                    AdjustFormScrollbars(true);

                if (VerticalScroll.Visible == hadVScroll)
                {
                    break;
                }
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible && Width > 0)
            {
                PerformSectionLayout();
            }
        }

        public void ScrollByWheelDelta(int delta)
        {
            if (!VerticalScroll.Visible)
            {
                return;
            }

            int step = -(delta / 120) * DarkPalette.S(48, _dpi);
            int current = -AutoScrollPosition.Y;
            int max = Math.Max(0, AutoScrollMinSize.Height - ClientSize.Height);
            int next = Math.Clamp(current + step, 0, max);
            AutoScrollPosition = new Point(0, next);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DarkPalette.ApplyDarkScrollBars(Handle);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            PerformSectionLayout();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _titleFont.Dispose();
                _subFont.Dispose();
            }
        }
    }

    private sealed class SectionNavButton : Control
    {
        private readonly string _title;
        private readonly string _subtitle;
        private readonly NavIconKind _icon;
        private bool _hovered;
        private bool _selected;
        private Color? _statusDot;

        public bool IsSelected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public Color? StatusDotColor
        {
            get => _statusDot;
            set { if (_statusDot != value) { _statusDot = value; Invalidate(); } }
        }

        public SectionNavButton(string title, string subtitle, NavIconKind icon)
        {
            _title = title;
            _subtitle = subtitle;
            _icon = icon;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var parentBg = new SolidBrush(DarkPalette.SurfaceAlt))
            {
                g.FillRectangle(parentBg, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);

            if (_selected)
            {
                using var bg = new SolidBrush(DarkPalette.PillActiveBg);
                using var bd = new Pen(DarkPalette.PillActiveBorder, 1f);
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);

                var accentBar = new RectangleF(DarkPalette.Sf(3f, dpi), DarkPalette.Sf(10f, dpi), DarkPalette.Sf(3f, dpi), Height - DarkPalette.Sf(20f, dpi));
                using var barBrush = new SolidBrush(DarkPalette.Accent);
                DarkPalette.FillRoundedRect(g, barBrush, accentBar, DarkPalette.Sf(1.5f, dpi));
            }
            else if (_hovered)
            {
                using var bg = new SolidBrush(DarkPalette.SubtleHover);
                DarkPalette.FillRoundedRect(g, bg, rect, r);
            }

            Color iconCol = _selected ? DarkPalette.PillActiveText : _hovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary;
            float iconSize = DarkPalette.Sf(14f, dpi);
            var iconRect = new RectangleF(DarkPalette.Sf(12f, dpi), (Height - iconSize) * 0.5f, iconSize, iconSize);
            DrawNavIcon(g, _icon, iconRect, iconCol, dpi);

            float textX = iconRect.Right + DarkPalette.Sf(9f, dpi);
            float textW = Math.Max(30f, Width - textX - DarkPalette.Sf(14f, dpi));

            using var tFont = DarkPalette.CreateUiPixelFont(13.5f, dpi, _selected ? FontStyle.Bold : FontStyle.Regular);
            using var sFont = DarkPalette.CreateUiPixelFont(12f, dpi);
            using var tBrush = new SolidBrush(_selected ? DarkPalette.PillActiveText : _hovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
            using var sBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            g.DrawString(_title, tFont, tBrush, new RectangleF(textX, DarkPalette.Sf(6f, dpi), textW, DarkPalette.Sf(19f, dpi)), sf);
            g.DrawString(_subtitle, sFont, sBrush, new RectangleF(textX, DarkPalette.Sf(24f, dpi), textW, DarkPalette.Sf(18f, dpi)), sf);

            if (_statusDot.HasValue)
            {
                float d = DarkPalette.Sf(6.5f, dpi);
                using var db = new SolidBrush(_statusDot.Value);
                g.FillEllipse(db, Width - DarkPalette.Sf(12f, dpi), DarkPalette.Sf(10f, dpi), d, d);
            }
        }

        private static void DrawNavIcon(Graphics g, NavIconKind kind, RectangleF r, Color color, int dpi)
        {
            using var pen = new Pen(color, Math.Max(1.3f, DarkPalette.Sf(1.4f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            switch (kind)
            {
                case NavIconKind.DataSources:
                    g.DrawEllipse(pen, r.X, r.Y, r.Width, r.Height * 0.34f);
                    g.DrawLine(pen, r.X, r.Y + r.Height * 0.17f, r.X, r.Bottom - r.Height * 0.17f);
                    g.DrawLine(pen, r.Right, r.Y + r.Height * 0.17f, r.Right, r.Bottom - r.Height * 0.17f);
                    g.DrawArc(pen, r.X, r.Bottom - r.Height * 0.34f, r.Width, r.Height * 0.34f, 0f, 180f);
                    break;
                case NavIconKind.Pricing:
                    DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X + r.Width * 0.08f, r.Y + r.Height * 0.08f, r.Width * 0.84f, r.Height * 0.84f), DarkPalette.Sf(3f, dpi));
                    float cx = r.X + r.Width * 0.5f;
                    g.DrawLine(pen, cx, r.Y + r.Height * 0.24f, cx, r.Bottom - r.Height * 0.24f);
                    g.DrawLine(pen, r.X + r.Width * 0.32f, r.Y + r.Height * 0.38f, r.Right - r.Width * 0.32f, r.Y + r.Height * 0.38f);
                    g.DrawLine(pen, r.X + r.Width * 0.32f, r.Bottom - r.Height * 0.38f, r.Right - r.Width * 0.32f, r.Bottom - r.Height * 0.38f);
                    break;
                case NavIconKind.Budget:
                    g.DrawEllipse(pen, r);
                    float mx = r.X + r.Width * 0.5f;
                    float my = r.Y + r.Height * 0.5f;
                    g.DrawLine(pen, mx, my, mx, r.Y + r.Height * 0.24f);
                    g.DrawLine(pen, mx, my, r.Right - r.Width * 0.24f, my + r.Height * 0.12f);
                    break;
                case NavIconKind.Hud:
                    DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X, r.Y + r.Height * 0.18f, r.Width, r.Height * 0.64f), DarkPalette.Sf(4f, dpi));
                    g.DrawLine(pen, r.X + r.Width * 0.26f, r.Y + r.Height * 0.5f, r.X + r.Width * 0.54f, r.Y + r.Height * 0.5f);
                    break;
                case NavIconKind.About:
                    PointF[] shield =
                    [
                        new(r.X + r.Width * 0.5f, r.Y),
                        new(r.Right - r.Width * 0.08f, r.Y + r.Height * 0.24f),
                        new(r.Right - r.Width * 0.14f, r.Y + r.Height * 0.66f),
                        new(r.X + r.Width * 0.5f, r.Bottom),
                        new(r.X + r.Width * 0.14f, r.Y + r.Height * 0.66f),
                        new(r.X + r.Width * 0.08f, r.Y + r.Height * 0.24f)
                    ];
                    g.DrawPolygon(pen, shield);
                    break;
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }
    }

    private sealed class ThemedTextField : Panel
    {
        private readonly TextBox _inner;
        private readonly bool _monoFont;
        private Font _font;
        private bool _focused;
        private bool _hasError;

        public event Action? ValueChanged;

        public string Value
        {
            get => _inner.Text;
            set
            {
                if (!string.Equals(_inner.Text, value, StringComparison.Ordinal))
                {
                    _inner.Text = value;
                }
            }
        }

        public bool ReadOnly
        {
            get => _inner.ReadOnly;
            set
            {
                _inner.ReadOnly = value;
                UpdateInnerColors();
                Invalidate();
            }
        }

        public bool HasError
        {
            get => _hasError;
            set
            {
                if (_hasError != value)
                {
                    _hasError = value;
                    Invalidate();
                }
            }
        }

        public ThemedTextField(string placeholder, bool monoFont = false)
        {
            _monoFont = monoFont;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            int dpi = DeviceDpi;
            _font = monoFont
                ? DarkPalette.CreateMonoPixelFont(12f, dpi)
                : DarkPalette.CreateUiPixelFont(12f, dpi);

            _inner = new HintTextBox
            {
                BorderStyle = BorderStyle.None,
                Font = _font,
                PlaceholderText = placeholder
            };
            _inner.TextChanged += (_, _) => ValueChanged?.Invoke();
            _inner.GotFocus += (_, _) => { _focused = true; Invalidate(); };
            _inner.LostFocus += (_, _) => { _focused = false; Invalidate(); };

            UpdateInnerColors();
            Controls.Add(_inner);
            Click += (_, _) => { if (Enabled) _inner.Focus(); };
        }

        public void UpdateDpiFont(int dpi)
        {
            Font oldFont = _font;
            _font = _monoFont
                ? DarkPalette.CreateMonoPixelFont(12f, dpi)
                : DarkPalette.CreateUiPixelFont(12f, dpi);
            _inner.Font = _font;
            oldFont.Dispose();
            int padX = DarkPalette.S(9, dpi);
            int textH = _inner.PreferredHeight;
            int y = Math.Max(2, (Height - textH) / 2);
            _inner.Bounds = new Rectangle(padX, y, Math.Max(20, Width - padX * 2), textH);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            _inner.Enabled = Enabled;
            UpdateInnerColors();
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            int padX = DarkPalette.S(9, DeviceDpi);
            int textH = _inner.PreferredHeight;
            int y = Math.Max(2, (Height - textH) / 2);
            _inner.Bounds = new Rectangle(padX, y, Math.Max(20, Width - padX * 2), textH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var parentBg = new SolidBrush(DarkPalette.Surface))
            {
                g.FillRectangle(parentBg, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius - 1f, dpi);

            Color fill = ResolveFillColor();
            Color border = _hasError
                ? DarkPalette.DangerRed
                : _focused
                    ? DarkPalette.Accent
                    : DarkPalette.Border;

            using var bg = new SolidBrush(fill);
            using var bd = new Pen(border, _focused || _hasError ? 1.35f : 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);
        }

        private Color ResolveFillColor()
        {
            if (!Enabled || _inner.ReadOnly)
            {
                return DarkPalette.SubtleBg;
            }
            return DarkPalette.Current.IsLight ? DarkPalette.SurfaceAlt : DarkPalette.SurfaceElevated;
        }

        private void UpdateInnerColors()
        {
            _inner.BackColor = ResolveFillColor();
            _inner.ForeColor = Enabled ? DarkPalette.TextPrimary : DarkPalette.TextMuted;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _font.Dispose();
            }
        }
    }

    private sealed class ThemedActionButton : Control
    {
        private ActionButtonStyle _style;
        private bool _hovered;
        private bool _pressed;

        public ActionButtonStyle ButtonStyle
        {
            get => _style;
            set { if (_style != value) { _style = value; Invalidate(); } }
        }

        public ThemedActionButton(string text, ActionButtonStyle style)
        {
            Text = text;
            _style = style;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public int GetPreferredWidth(int dpi)
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            using var font = DarkPalette.CreateUiPixelFont(12f, dpi, _style is ActionButtonStyle.Primary or ActionButtonStyle.Danger ? FontStyle.Bold : FontStyle.Regular);
            float w = g.MeasureString(Text, font, 320, StringFormat.GenericTypographic).Width;
            return (int)Math.Ceiling(w + DarkPalette.Sf(22f, dpi));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            Color hostBg = Parent is { BackColor.A: > 0 } p ? p.BackColor : DarkPalette.Surface;
            using (var bgClear = new SolidBrush(hostBg))
            {
                g.FillRectangle(bgClear, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);

            (Color fill, Color border, Color fg) = ResolveColors();

            using (var bg = new SolidBrush(fill))
            using (var bd = new Pen(border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                if (border.A > 0)
                {
                    DarkPalette.DrawRoundedRect(g, bd, rect, r);
                }
            }

            using var font = DarkPalette.CreateUiPixelFont(
                12f,
                dpi,
                _style is ActionButtonStyle.Primary or ActionButtonStyle.PrimarySoft or ActionButtonStyle.Danger ? FontStyle.Bold : FontStyle.Regular);
            using var textBrush = new SolidBrush(fg);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(Text, font, textBrush, rect, sf);
        }

        private (Color Fill, Color Border, Color Fg) ResolveColors()
        {
            if (!Enabled)
            {
                return (DarkPalette.SubtleBg, DarkPalette.BorderSubtle, DarkPalette.TextMuted);
            }

            if (_style is ActionButtonStyle.Primary or ActionButtonStyle.Danger)
            {
                Color accent = _style == ActionButtonStyle.Primary ? DarkPalette.Accent : DarkPalette.DangerRed;
                Color fill = _pressed ? DarkPalette.Blend(Color.Black, accent, 0.18f)
                    : _hovered ? DarkPalette.Blend(Color.White, accent, 0.12f) : accent;
                return (fill, accent, DarkPalette.TextOnFill(fill));
            }

            return _style switch
            {

                ActionButtonStyle.PrimarySoft => (
                    _pressed ? DarkPalette.SurfacePressed : DarkPalette.PillActiveBg,
                    DarkPalette.PillActiveBorder,
                    DarkPalette.PillActiveText),

                ActionButtonStyle.DangerGhost => (
                    _hovered ? DarkPalette.WithAlpha(DarkPalette.DangerRed, 32) : Color.Transparent,
                    _hovered ? DarkPalette.WithAlpha(DarkPalette.DangerRed, 120) : Color.Transparent,
                    DarkPalette.DangerRed),

                ActionButtonStyle.Ghost => (
                    _pressed ? DarkPalette.SurfacePressed : _hovered ? DarkPalette.SubtleHover : Color.Transparent,
                    _hovered ? DarkPalette.Border : Color.Transparent,
                    _hovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary),

                ActionButtonStyle.Subtle => (
                    _pressed ? DarkPalette.SurfacePressed : _hovered ? DarkPalette.SubtleHover : DarkPalette.SubtleBg,
                    _hovered ? DarkPalette.BorderHover : DarkPalette.Border,
                    _hovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary),

                _ => (
                    _pressed ? DarkPalette.SurfacePressed : _hovered ? DarkPalette.SurfaceHover : DarkPalette.SurfaceElevated,
                    _hovered ? DarkPalette.BorderHover : DarkPalette.Border,
                    DarkPalette.TextPrimary)
            };
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    }

    private sealed class ThemedToggleSwitch : Control
    {
        private readonly string _title;
        private readonly string _subtitle;
        private bool _checked;
        private bool _hovered;

        public event Action? Toggled;

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    Invalidate();
                }
            }
        }

        public ThemedToggleSwitch(string title, string subtitle)
        {
            _title = title;
            _subtitle = subtitle;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            Height = DarkPalette.S(42, DeviceDpi);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public void UpdateDpi(int dpi)
        {
            Height = DarkPalette.S(42, dpi);
            Invalidate();
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (!Enabled) return;
            _checked = !_checked;
            Invalidate();
            Toggled?.Invoke();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var bg = new SolidBrush(DarkPalette.Surface))
            {
                g.FillRectangle(bg, ClientRectangle);
            }

            if (_hovered)
            {
                using var hoverBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleHover, 140));
                DarkPalette.FillRoundedRect(g, hoverBg, new RectangleF(0, 0, Width, Height), DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
            }

            float trackW = DarkPalette.Sf(40f, dpi);
            float trackH = DarkPalette.Sf(22f, dpi);
            var trackRect = new RectangleF(Width - trackW - DarkPalette.Sf(4f, dpi), (Height - trackH) * 0.5f, trackW, trackH);

            Color trackFill = _checked ? DarkPalette.Accent : DarkPalette.TrackBg;
            using (var tb = new SolidBrush(trackFill))
            using (var tp = new Pen(_checked ? DarkPalette.Accent : DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, tb, trackRect, trackH * 0.5f);
                DarkPalette.DrawRoundedRect(g, tp, trackRect, trackH * 0.5f);
            }

            float knobD = trackH - DarkPalette.Sf(6f, dpi);
            float knobX = _checked
                ? trackRect.Right - knobD - DarkPalette.Sf(3f, dpi)
                : trackRect.X + DarkPalette.Sf(3f, dpi);
            float knobY = trackRect.Y + DarkPalette.Sf(3f, dpi);
            using (var kb = new SolidBrush(Color.White))
            {
                g.FillEllipse(kb, knobX, knobY, knobD, knobD);
            }

            float textMaxW = Math.Max(60f, trackRect.Left - DarkPalette.Sf(14f, dpi));
            using var tFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            using var sFont = DarkPalette.CreateUiPixelFont(12.5f, dpi);
            using var tBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var sBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            g.DrawString(_title, tFont, tBrush, new RectangleF(DarkPalette.Sf(4f, dpi), DarkPalette.Sf(3f, dpi), textMaxW, DarkPalette.Sf(18f, dpi)), sf);
            g.DrawString(_subtitle, sFont, sBrush, new RectangleF(DarkPalette.Sf(4f, dpi), DarkPalette.Sf(22f, dpi), textMaxW, DarkPalette.Sf(19f, dpi)), sf);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }
    }

    private sealed class ThemedSlider : Control
    {
        private readonly int _min;
        private readonly int _max;
        private int _value;
        private bool _dragging;

        public event Action<int>? ValueChanged;

        public int Value
        {
            get => _value;
            set
            {
                int clamped = Math.Clamp(value, _min, _max);
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        public ThemedSlider(int min, int max, int initial)
        {
            _min = min;
            _max = max;
            _value = Math.Clamp(initial, min, max);
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var bg = new SolidBrush(DarkPalette.Surface))
            {
                g.FillRectangle(bg, ClientRectangle);
            }

            float pad = DarkPalette.Sf(8f, dpi);
            float trackH = DarkPalette.Sf(5f, dpi);
            float trackW = Math.Max(20f, Width - pad * 2f);
            float trackY = (Height - trackH) * 0.5f;
            var trackRect = new RectangleF(pad, trackY, trackW, trackH);

            float ratio = (float)(_value - _min) / Math.Max(1, _max - _min);
            float activeW = trackW * ratio;

            using (var tb = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, tb, trackRect, trackH * 0.5f);
            }

            if (activeW > 1f)
            {
                using var ab = new SolidBrush(DarkPalette.Accent);
                DarkPalette.FillRoundedRect(g, ab, new RectangleF(pad, trackY, activeW, trackH), trackH * 0.5f);
            }

            float knobD = DarkPalette.Sf(14f, dpi);
            float knobX = pad + activeW - knobD * 0.5f;
            float knobY = (Height - knobD) * 0.5f;
            using (var kb = new SolidBrush(Color.White))
            using (var kp = new Pen(DarkPalette.Accent, 2f))
            {
                g.FillEllipse(kb, knobX, knobY, knobD, knobD);
                g.DrawEllipse(kp, knobX, knobY, knobD, knobD);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                UpdateValueFromX(e.X);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                UpdateValueFromX(e.X);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
        }

        private void UpdateValueFromX(int x)
        {
            float pad = DarkPalette.Sf(8f, DeviceDpi);
            float trackW = Math.Max(1f, Width - pad * 2f);
            float ratio = Math.Clamp((x - pad) / trackW, 0f, 1f);
            int next = _min + (int)Math.Round(ratio * (_max - _min));
            if (next != _value)
            {
                _value = next;
                Invalidate();
                ValueChanged?.Invoke(_value);
            }
        }
    }

    private sealed class HudMetricOptionCard : Control
    {
        private readonly HudMetric _metric;
        private readonly string _title;
        private readonly string _desc;
        private readonly string _sampleValue;
        private readonly string _sampleUnit;
        private bool _selected;
        private bool _hovered;

        public bool IsSelected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public HudMetricOptionCard(HudMetric metric, string title, string desc, string sampleValue, string sampleUnit)
        {
            _metric = metric;
            _title = title;
            _desc = desc;
            _sampleValue = sampleValue;
            _sampleUnit = sampleUnit;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.Surface))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

            Color fill = _selected ? DarkPalette.PillActiveBg : _hovered ? DarkPalette.SubtleHover : DarkPalette.SubtleBg;
            Color border = _selected ? DarkPalette.Accent : _hovered ? DarkPalette.BorderHover : DarkPalette.Border;

            using (var bg = new SolidBrush(fill))
            using (var bd = new Pen(border, _selected ? 1.5f : 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);
            }

            // 顶部迷你悬浮胶囊预览条
            float pillX = DarkPalette.Sf(12f, dpi);
            float pillY = DarkPalette.Sf(10f, dpi);
            float pillH = DarkPalette.Sf(26f, dpi);
            float pillW = Math.Min(DarkPalette.Sf(150f, dpi), Width - DarkPalette.Sf(44f, dpi));
            var hudRect = new RectangleF(pillX, pillY, pillW, pillH);
            using (var hBg = new SolidBrush(DarkPalette.HudBg))
            using (var hBd = new Pen(DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, hBg, hudRect, pillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, hBd, hudRect, pillH * 0.5f);
            }

            using var valFont = DarkPalette.CreateMonoPixelFont(11.5f, dpi, FontStyle.Bold);
            using var hitFont = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Bold);
            using var valBrush = new SolidBrush(_selected ? DarkPalette.Accent : DarkPalette.TextPrimary);
            using var hitBrush = new SolidBrush(DarkPalette.CacheHigh);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            g.DrawString(_sampleValue, valFont, valBrush, new RectangleF(hudRect.X + DarkPalette.Sf(10f, dpi), hudRect.Y, hudRect.Width * 0.6f, hudRect.Height), sfL);
            g.DrawString("84%", hitFont, hitBrush, new RectangleF(hudRect.X, hudRect.Y, hudRect.Width - DarkPalette.Sf(10f, dpi), hudRect.Height), sfR);

            // 右上选中圆点
            float checkD = DarkPalette.Sf(16f, dpi);
            var checkRect = new RectangleF(Width - DarkPalette.Sf(12f, dpi) - checkD, DarkPalette.Sf(12f, dpi), checkD, checkD);
            if (_selected)
            {
                using var cb = new SolidBrush(DarkPalette.Accent);
                g.FillEllipse(cb, checkRect);
                using var cp = new Pen(DarkPalette.TextOnFill(DarkPalette.Accent), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(cp,
                [
                    new PointF(checkRect.X + checkD * 0.26f, checkRect.Y + checkD * 0.52f),
                    new PointF(checkRect.X + checkD * 0.44f, checkRect.Y + checkD * 0.70f),
                    new PointF(checkRect.X + checkD * 0.75f, checkRect.Y + checkD * 0.32f)
                ]);
            }
            else
            {
                using var cp = new Pen(DarkPalette.Border, 1.2f);
                g.DrawEllipse(cp, checkRect);
            }

            using var tFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            using var dFont = DarkPalette.CreateUiPixelFont(12f, dpi);
            using var tBrush = new SolidBrush(_selected ? DarkPalette.PillActiveText : DarkPalette.TextPrimary);
            using var dBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfClip = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            float textW = Math.Max(40f, Width - DarkPalette.Sf(24f, dpi));
            g.DrawString($"{_title} ({_metric})", tFont, tBrush, new RectangleF(pillX, DarkPalette.Sf(43f, dpi), textW, DarkPalette.Sf(18f, dpi)), sfClip);
            g.DrawString(_desc, dFont, dBrush, new RectangleF(pillX, DarkPalette.Sf(64f, dpi), textW, DarkPalette.Sf(19f, dpi)), sfClip);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }
    }

    private sealed class SourceDiagnosticCard : Control
    {
        private readonly ToolSource _tool;
        private readonly ThemedToolTip _toolTip;
        private SourceDiagnostic? _diagnostic;
        private string _displayPath = string.Empty;

        public SourceDiagnosticCard(ToolSource tool, ThemedToolTip toolTip)
        {
            _tool = tool;
            _toolTip = toolTip;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public void UpdateData(SourceDiagnostic? diagnostic, string fallbackPath)
        {
            _diagnostic = diagnostic;
            _displayPath = !string.IsNullOrWhiteSpace(diagnostic?.DataPath) ? diagnostic.DataPath : fallbackPath;

            var sb = new StringBuilder();
            sb.AppendLine(DarkPalette.GetToolDisplayName(_tool));
            sb.AppendLine($"路径：{_displayPath}");
            if (diagnostic is not null)
            {
                sb.AppendLine($"状态：{(diagnostic.Available ? "可用" : "不可用")}");
                sb.AppendLine($"扫描文件：{diagnostic.FilesScanned}  |  调用记录：{diagnostic.EventsLoaded}  |  耗时：{diagnostic.ElapsedMs} ms");
                if (!string.IsNullOrWhiteSpace(diagnostic.Note))
                {
                    sb.Append($"说明：{diagnostic.Note}");
                }
            }
            else
            {
                sb.Append("尚未完成首次扫描");
            }
            _toolTip.SetToolTip(this, sb.ToString());
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.Surface))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var bd = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);
            }

            float pad = DarkPalette.Sf(10f, dpi);
            float dotD = DarkPalette.Sf(7f, dpi);
            Color toolCol = DarkPalette.GetToolColor(_tool);
            using (var db = new SolidBrush(toolCol))
            {
                g.FillEllipse(db, pad, DarkPalette.Sf(12f, dpi), dotD, dotD);
            }

            using var nameFont = DarkPalette.CreateUiPixelFont(13.5f, dpi, FontStyle.Bold);
            using var statFont = DarkPalette.CreateMonoPixelFont(12f, dpi);
            using var pathFont = DarkPalette.CreateMonoPixelFont(12f, dpi);
            using var pillFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            string name = DarkPalette.GetToolDisplayName(_tool);
            using (var nb = new SolidBrush(DarkPalette.TextPrimary))
            {
                g.DrawString(name, nameFont, nb, new RectangleF(pad + dotD + DarkPalette.Sf(6f, dpi), DarkPalette.Sf(8f, dpi), Width * 0.55f, DarkPalette.Sf(18f, dpi)), sf);
            }

            // 状态胶囊
            (string statusText, Color statusCol) = _diagnostic switch
            {
                null => ("待扫描", DarkPalette.TextMuted),
                { Available: true, EventsLoaded: > 0 } => ("已就绪", DarkPalette.LiveGreen),
                { Available: true } => ("无记录", DarkPalette.WarningAmber),
                _ => ("不可用", DarkPalette.DangerRed)
            };

            float sw = g.MeasureString(statusText, pillFont, 120, sf).Width + DarkPalette.Sf(12f, dpi);
            float sh = DarkPalette.Sf(20f, dpi);
            var sRect = new RectangleF(Width - pad - sw, DarkPalette.Sf(8f, dpi), sw, sh);
            using (var sb = new SolidBrush(DarkPalette.WithAlpha(statusCol, DarkPalette.Current.IsLight ? 24 : 34)))
            using (var sp = new Pen(DarkPalette.WithAlpha(statusCol, 120), 1f))
            using (var sfg = new SolidBrush(statusCol))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                DarkPalette.FillRoundedRect(g, sb, sRect, sh * 0.5f);
                DarkPalette.DrawRoundedRect(g, sp, sRect, sh * 0.5f);
                g.DrawString(statusText, pillFont, sfg, sRect, sfC);
            }

            // 统计指标行
            string metrics = _diagnostic is not null
                ? $"文件 {_diagnostic.FilesScanned}  ·  调用 {_diagnostic.EventsLoaded:N0}  ·  {_diagnostic.ElapsedMs} ms"
                : "文件 --  ·  调用 --  ·  -- ms";
            using (var mb = new SolidBrush(DarkPalette.TextSecondary))
            {
                g.DrawString(metrics, statFont, mb, new RectangleF(pad, DarkPalette.Sf(33f, dpi), Width - pad * 2f, DarkPalette.Sf(18f, dpi)), sf);
            }

            // 路径行
            using (var pb = new SolidBrush(DarkPalette.TextMuted))
            {
                using var pathFormat = new StringFormat(sf) { Trimming = StringTrimming.EllipsisPath };
                g.DrawString(_displayPath, pathFont, pb, new RectangleF(pad, DarkPalette.Sf(54f, dpi), Width - pad * 2f, DarkPalette.Sf(18f, dpi)), pathFormat);
            }

            // 错误或备注行
            if (!string.IsNullOrWhiteSpace(_diagnostic?.Note))
            {
                Color noteCol = !_diagnostic.Available
                    ? DarkPalette.DangerRed
                    : IsDiagnosticNoteWarning(_diagnostic.Note)
                        ? DarkPalette.WarningAmber
                        : DarkPalette.TextSecondary;
                using var noteBrush = new SolidBrush(noteCol);
                using var noteFont = DarkPalette.CreateUiPixelFont(12f, dpi);
                using var noteFormat = new StringFormat(StringFormat.GenericTypographic)
                {
                    Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.LineLimit
                };
                g.DrawString(_diagnostic.Note, noteFont, noteBrush, new RectangleF(pad, DarkPalette.Sf(75f, dpi),
                    Width - pad * 2f, DarkPalette.Sf(38f, dpi)), noteFormat);
            }
        }

        private static readonly string[] WarningNoteKeywords =
        [
            ".jsonl.zst", "压缩归档", "跳过", "失败", "错误", "异常", "不可用", "未找到", "警告", "告警", "损坏", "超时", "受限",
            "skip", "fail", "error", "warn", "corrupt"
        ];

        private static bool IsDiagnosticNoteWarning(string note)
        {
            // 排除正常日志防重统计短语（如 Claude Code 的“去重跳过”与 dsh 的“反双算跳过”），仅对真实跳过归档/读取异常标黄
            string normalized = note
                .Replace("去重跳过", string.Empty, StringComparison.Ordinal)
                .Replace("反双算跳过", string.Empty, StringComparison.Ordinal)
                .Replace("反重跳过", string.Empty, StringComparison.Ordinal)
                .Replace("防重跳过", string.Empty, StringComparison.Ordinal);

            foreach (string kw in WarningNoteKeywords)
            {
                if (normalized.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class DialogWheelFilter(Form owner, Func<ScrollableSectionHost?> activeHostGetter) : IMessageFilter
    {
        private const int WM_MOUSEWHEEL = 0x020A;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL || owner.IsDisposed || !owner.Visible || Form.ActiveForm != owner)
            {
                return false;
            }

            ScrollableSectionHost? host = activeHostGetter();
            if (host is null || host.IsDisposed || !host.Visible || !host.IsHandleCreated)
            {
                return false;
            }

            Rectangle rect = host.RectangleToScreen(host.ClientRectangle);
            if (!rect.Contains(Cursor.Position))
            {
                return false;
            }

            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            host.ScrollByWheelDelta(delta);
            return true;
        }
    }
}
