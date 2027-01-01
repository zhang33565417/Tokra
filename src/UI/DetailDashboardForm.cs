#nullable enable

using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;
using Tokra.UI.Views;

namespace Tokra.UI;

/// <summary>
/// 偏好设置目标分区标识（二期联调时与 SettingsDialog 的 SettingsSection 枚举一一映射，避免并发分支重名冲突）。
/// </summary>
public static class SettingsSectionKeys
{
    public const string DataSources = "DataSources";
    public const string Pricing = "Pricing";
    public const string BudgetAndCache = "BudgetAndCache";
    public const string FloatingHud = "FloatingHud";
    public const string About = "About";
}

public sealed class DetailDashboardForm : Form
{
    private const float DefaultLogicalWidth = 1200f;
    private const float DefaultLogicalHeight = 800f;
    private const float MinLogicalWidth = 840f;
    private const float MinLogicalHeight = 540f;

    private readonly Icon _appIcon;
    private readonly ThemedToolTip _toolTip;
    private readonly FloatingToastPopup _shellToast;
    private readonly WheelScrollFilter _wheelFilter;

    // 商业级无边框主壳：左侧自适应导航栏 + 右侧单行语境顶栏 + 顶部常驻状态横幅 + 极光/点阵主画布
    private readonly AppSidebarNav _sidebarNav;
    private readonly Panel _contentShell;
    private readonly AppHeaderBar _headerBar;
    private readonly StatusBannerBar _statusBanner;
    private readonly AppCanvasPanel _canvasHost;
    private readonly Panel _viewHost;

    // 5 个主导航页签视图
    private readonly OverviewPageView _overviewView;
    private readonly HeatmapPageView _heatmapView;
    private readonly ProjectsPageView _projectsView;
    private readonly ShareCardPageView _shareView;
    private readonly ModelHealthPageView _modelHealthView;

    private TokenSnapshot? _currentSnapshot;
    private PeriodComparison? _currentComparison;
    private Func<string, IReadOnlyList<ProjectDay>>? _projectTrendProvider;
    private DateRangeSelection _dateSelection;
    private DateOnly? _currentFrom;
    private DateOnly? _currentTo;
    private TokenUnitMode _unitMode;
    private double _dailyBudgetUsd = 30.0;
    private DashboardTab _activeTab = DashboardTab.Overview;
    private ToolSource? _selectedToolFilter;
    private bool _isRefreshing;
    private string? _activeRefreshIssue;
    private bool _activeRefreshFatal;
    private string? _settingsConfigWarning;
    private string? _lastBannerKey;
    private bool _allowClose;
    private bool _suppressEvents;

    // 统一筛选选择事件（日期或工具变化均通过此事件同步，携带最新成对筛选状态）
    public event Action<DateRangeSelection, ToolSource?>? FilterSelectionChanged;

    // 保留旧事件签名便于渐进兼容
    public event Action<TimeRangePreset>? RangeChanged;
    public event Action<ToolSource?>? ToolFilterChanged;
    public event Action<TokenUnitMode>? UnitModeChanged;
    public event Action<AppThemeSkin>? ThemeSkinChanged;
    public event Action<double>? DailyBudgetChanged;
    public event Action? ToggleCapsuleRequested;
    public event Action? RefreshRequested;
    public event Action? RescanRequested;
    public event Action? CloseRequested;

    // 壳层设置 / 诊断 / 导出钩子（第二阶段联调直接挂载 SettingsDialog 与 ExportDialog）
    public event Action<string?>? OpenSettingsRequested;
    public event Action? DiagnosticsRequested;
    public event Action? ExportRequested;

    // Codex / GPT 模型体检工作台事件
    public event Action<string, string>? CodexProbeRequested;
    public event Action? CodexProbeCancelRequested;
    public event Action<string, string>? CodexSetBaselineRequested;
    public event Action<string, string>? CodexClearBaselineRequested;
    public event Action? CodexClearProbeHistoryRequested;
    public event Action? CodexRefreshCatalogRequested;

    // 统一日期与筛选公开属性（供 Program 与第二阶段 Views 联调读取）
    public TimeRangePreset SelectedRange => _dateSelection.ToTimeRangePreset();
    public DateRangeSelection SelectedDateRange => _dateSelection;
    public DateOnly? CurrentFrom => _currentFrom;
    public DateOnly? CurrentTo => _currentTo;
    public string CurrentRangeDisplayLabel => _dateSelection.GetDisplayLabel(DateOnly.FromDateTime(DateTime.Today));
    public ToolSource? SelectedToolFilter => _selectedToolFilter;
    public TokenUnitMode UnitMode => _unitMode;
    public DashboardTab ActiveTab => _activeTab;
    public PeriodComparison? CurrentComparison => _currentComparison;
    public Func<string, IReadOnlyList<ProjectDay>>? ProjectTrendProvider => _projectTrendProvider;

    // 壳层子组件只读访问器（供回归验证与联调检查）
    public AppSidebarNav SidebarNav => _sidebarNav;
    public AppHeaderBar HeaderBar => _headerBar;
    public StatusBannerBar StatusBanner => _statusBanner;

    public double DailyBudgetUsd
    {
        get => _dailyBudgetUsd;
        set
        {
            _dailyBudgetUsd = value > 0 ? value : 30.0;
            RebindViewFromSnapshot();
        }
    }

    public DetailDashboardForm(
        TimeRangePreset initialRange = TimeRangePreset.Today,
        TokenUnitMode initialUnitMode = TokenUnitMode.Chinese,
        double dailyBudgetUsd = 30.0)
        : this(DateRangeSelection.FromPreset(initialRange), initialUnitMode, dailyBudgetUsd)
    {
    }

    public DetailDashboardForm(
        DateRangeSelection initialDateRange,
        TokenUnitMode initialUnitMode = TokenUnitMode.Chinese,
        double dailyBudgetUsd = 30.0)
    {
        _dateSelection = initialDateRange;
        var (initFrom, initTo) = initialDateRange.ResolveBounds(DateOnly.FromDateTime(DateTime.Today));
        _currentFrom = initFrom;
        _currentTo = initTo;
        _unitMode = initialUnitMode;
        _dailyBudgetUsd = dailyBudgetUsd > 0 ? dailyBudgetUsd : 30.0;
        _appIcon = AppIconFactory.CreateAppIcon();
        _toolTip = new ThemedToolTip
        {
            AutoPopDelay = 12000,
            InitialDelay = 260,
            ReshowDelay = 110
        };
        _shellToast = new FloatingToastPopup();

        Text = "Tokra Pro";
        Icon = _appIcon;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = DarkPalette.WindowBg;
        ForeColor = DarkPalette.TextPrimary;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Padding = new Padding(1);

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);

        int dpi = DeviceDpi;
        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int initW = Math.Min(DarkPalette.S(DefaultLogicalWidth, dpi), (int)(work.Width * 0.92));
        int initH = Math.Min(DarkPalette.S(DefaultLogicalHeight, dpi), (int)(work.Height * 0.90));
        int minW = DarkPalette.S(MinLogicalWidth, dpi);
        int minH = DarkPalette.S(MinLogicalHeight, dpi);
        MinimumSize = new Size(minW, minH);
        Size = new Size(Math.Max(minW, initW), Math.Max(minH, initH));

        // ========== 1. 左侧自适应导航栏（宽屏 196px / <960px 自动收折 58px） ==========
        _sidebarNav = new AppSidebarNav(_toolTip)
        {
            Dock = DockStyle.Left,
            Width = DarkPalette.S(AppSidebarNav.ExpandedLogicalWidth, dpi)
        };
        _sidebarNav.TabChanged += SelectTab;
        _sidebarNav.ToggleMiniHudRequested += () => ToggleCapsuleRequested?.Invoke();
        _sidebarNav.ThemeSkinChanged += skin => ThemeSkinChanged?.Invoke(skin);
        _sidebarNav.SettingsRequested += () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);
        _sidebarNav.TitleBarDragRequested += BeginNativeWindowDrag;
        _sidebarNav.TitleBarDoubleClicked += ToggleMaximizeRestore;

        // ========== 2. 右侧主内容壳（单行语境顶栏 + 常驻状态横幅 + 主画布） ==========
        _contentShell = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkPalette.WindowBg
        };

        _headerBar = new AppHeaderBar(_dateSelection, _unitMode, _toolTip)
        {
            Dock = DockStyle.Top,
            Height = DarkPalette.S(AppHeaderBar.LogicalHeight, dpi)
        };
        _headerBar.DateRangeChanged += OnHeaderDateRangeChanged;
        _headerBar.ToolFilterChanged += OnHeaderToolFilterChanged;
        _headerBar.UnitToggleRequested += () =>
        {
            TokenUnitMode next = _unitMode == TokenUnitMode.Chinese
                ? TokenUnitMode.English
                : TokenUnitMode.Chinese;
            _unitMode = next;
            _headerBar.SetUnitModeWithoutNotify(next);
            RebindViewFromSnapshot();
            UnitModeChanged?.Invoke(next);
        };
        _headerBar.ExportRequested += () => ExportRequested?.Invoke();
        _headerBar.RefreshRequested += () =>
        {
            if (!_isRefreshing)
            {
                RefreshRequested?.Invoke();
            }
        };
        _headerBar.StatusBadgeClicked += () =>
        {
            if (!string.IsNullOrWhiteSpace(_activeRefreshIssue) || (_currentSnapshot?.Warnings.Count ?? 0) > 0)
            {
                if (DiagnosticsRequested is not null)
                {
                    DiagnosticsRequested.Invoke();
                }
                else
                {
                    OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);
                }
            }
            else if (DiagnosticsRequested is not null)
            {
                DiagnosticsRequested.Invoke();
            }
        };
        _headerBar.DiagnosticsRequested += () => DiagnosticsRequested?.Invoke();
        _headerBar.SettingsRequested += () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);
        _headerBar.MinimizeRequested += () => WindowState = FormWindowState.Minimized;
        _headerBar.MaximizeToggleRequested += ToggleMaximizeRestore;
        _headerBar.CloseRequested += RequestCloseOrHide;
        _headerBar.TitleBarDragRequested += BeginNativeWindowDrag;
        _headerBar.TitleBarDoubleClicked += ToggleMaximizeRestore;

        _statusBanner = new StatusBannerBar(_toolTip)
        {
            Dock = DockStyle.Top,
            Visible = false
        };

        _canvasHost = new AppCanvasPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(DarkPalette.S(16, dpi), DarkPalette.S(12, dpi), DarkPalette.S(8, dpi), DarkPalette.S(6, dpi))
        };

        _viewHost = new TransparentHostPanel
        {
            Dock = DockStyle.Fill
        };

        // ========== 5 个主页面视图 ==========
        _overviewView = new OverviewPageView(_toolTip)
        {
            Dock = DockStyle.Fill
        };
        _overviewView.BudgetEditRequested += OpenBudgetEditorDialog;
        _overviewView.CodexModelInspectRequested += NavigateToCodexModelHealth;
        _overviewView.ExpandRangeRequested += ExpandDateRangeToAllTime;
        _overviewView.OpenDataSourcesRequested += () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);
        _overviewView.RescanRequested += () =>
        {
            if (!_isRefreshing)
            {
                if (RescanRequested is not null) RescanRequested.Invoke();
                else RefreshRequested?.Invoke();
            }
        };

        _heatmapView = new HeatmapPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };
        _heatmapView.OpenDataSourcesRequested += () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);

        _projectsView = new ProjectsPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };
        _projectsView.ExpandRangeRequested += ExpandDateRangeToAllTime;
        _projectsView.OpenDataSourcesRequested += () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.DataSources);

        _shareView = new ShareCardPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        _modelHealthView = new ModelHealthPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };
        _modelHealthView.ProbeRequested += (model, effort) => CodexProbeRequested?.Invoke(model, effort);
        _modelHealthView.ProbeCancelRequested += () => CodexProbeCancelRequested?.Invoke();
        _modelHealthView.SetBaselineRequested += (model, effort) => CodexSetBaselineRequested?.Invoke(model, effort);
        _modelHealthView.ClearBaselineRequested += (model, effort) => CodexClearBaselineRequested?.Invoke(model, effort);
        _modelHealthView.ClearProbeHistoryRequested += () => CodexClearProbeHistoryRequested?.Invoke();
        _modelHealthView.RefreshCatalogRequested += () => CodexRefreshCatalogRequested?.Invoke();

        _viewHost.Controls.Add(_modelHealthView);
        _viewHost.Controls.Add(_shareView);
        _viewHost.Controls.Add(_projectsView);
        _viewHost.Controls.Add(_heatmapView);
        _viewHost.Controls.Add(_overviewView);

        _canvasHost.Controls.Add(_viewHost);

        // WinForms Dock 优先级：后 Add 的先占位，确保顶栏居最顶、状态横幅紧随其下、画布填满余下区域
        _contentShell.Controls.Add(_canvasHost);
        _contentShell.Controls.Add(_statusBanner);
        _contentShell.Controls.Add(_headerBar);

        // 侧栏独占最左侧全高，右侧主壳 Fill 占满剩余宽度
        Controls.Add(_contentShell);
        Controls.Add(_sidebarNav);

        _wheelFilter = new WheelScrollFilter(this, _overviewView, _heatmapView, _projectsView, _modelHealthView);
        Application.AddMessageFilter(_wheelFilter);

        ApplyDpiMetrics();
        ApplyTheme();
    }

    private void OnHeaderDateRangeChanged(DateRangeSelection selection)
    {
        if (_suppressEvents)
        {
            return;
        }

        _dateSelection = selection;
        var (from, to) = selection.ResolveBounds(DateOnly.FromDateTime(DateTime.Today));
        _currentFrom = from;
        _currentTo = to;

        if (FilterSelectionChanged is not null)
        {
            FilterSelectionChanged.Invoke(selection, _selectedToolFilter);
        }
        else
        {
            RangeChanged?.Invoke(selection.ToTimeRangePreset());
        }
    }

    private void OnHeaderToolFilterChanged(ToolSource? tool)
    {
        if (_suppressEvents)
        {
            return;
        }

        _selectedToolFilter = tool;
        if (FilterSelectionChanged is not null)
        {
            FilterSelectionChanged.Invoke(_dateSelection, tool);
        }
        else if (ToolFilterChanged is not null)
        {
            ToolFilterChanged.Invoke(tool);
        }
        else
        {
            RebindViewFromSnapshot();
        }
    }

    /// <summary>
    /// 供空状态「扩大日期范围」按钮调用的便捷方法（切换到全部时间并触发统一缓存筛选）。
    /// </summary>
    public void ExpandDateRangeToAllTime()
    {
        if (_dateSelection.Kind == DateRangeKind.AllTime)
        {
            return;
        }

        SetDateSelectionWithoutNotify(DateRangeSelection.AllTime);
        if (FilterSelectionChanged is not null)
        {
            FilterSelectionChanged.Invoke(DateRangeSelection.AllTime, _selectedToolFilter);
        }
        else
        {
            RangeChanged?.Invoke(TimeRangePreset.AllTime);
        }
    }

    public static void ShowDiagnosticsDialog(TokenSnapshot? snapshot, Icon appIcon, IWin32Window? owner = null)
    {
        using var dlg = new DiagnosticsDialog(snapshot, appIcon);
        if (owner is not null)
        {
            dlg.ShowDialog(owner);
        }
        else
        {
            dlg.StartPosition = FormStartPosition.CenterScreen;
            dlg.ShowDialog();
        }
    }

    public void AllowCloseForShutdown()
    {
        _allowClose = true;
    }

    public void ApplySavedWindowGeometry(int? x, int? y, int? width, int? height, bool maximized)
    {
        if (width is > 0 && height is > 0)
        {
            int w = Math.Max(MinimumSize.Width, width.Value);
            int h = Math.Max(MinimumSize.Height, height.Value);
            Size = new Size(w, h);
        }

        if (x.HasValue && y.HasValue)
        {
            var candidate = new Rectangle(x.Value, y.Value, Size.Width, Size.Height);
            bool visibleOnAny = Screen.AllScreens.Any(s =>
            {
                Rectangle inter = Rectangle.Intersect(s.WorkingArea, candidate);
                return inter.Width >= 160 && inter.Height >= 100;
            });

            if (visibleOnAny)
            {
                Rectangle work = Screen.FromRectangle(candidate).WorkingArea;
                int clampedW = Math.Min(Size.Width, work.Width);
                int clampedH = Math.Min(Size.Height, work.Height);
                int clampedX = Math.Clamp(candidate.X, work.Left, Math.Max(work.Left, work.Right - clampedW));
                int clampedY = Math.Clamp(candidate.Y, work.Top, Math.Max(work.Top, work.Bottom - clampedH));
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(clampedX, clampedY, clampedW, clampedH);
            }
        }

        if (maximized)
        {
            WindowState = FormWindowState.Maximized;
        }

        _sidebarNav.UpdateResponsiveWidth(ClientSize.Width);
        _headerBar.LayoutChildren();
    }

    public (int X, int Y, int Width, int Height, bool Maximized) GetWindowGeometry()
    {
        Rectangle r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        return (r.X, r.Y, Math.Max(MinimumSize.Width, r.Width), Math.Max(MinimumSize.Height, r.Height), WindowState == FormWindowState.Maximized);
    }

    private void OpenBudgetEditorDialog()
    {
        using var dlg = new BudgetEditDialog(_dailyBudgetUsd, _appIcon);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.EnteredBudgetUsd > 0)
        {
            _dailyBudgetUsd = dlg.EnteredBudgetUsd;
            RebindViewFromSnapshot();
            DailyBudgetChanged?.Invoke(_dailyBudgetUsd);
        }
    }

    public void SetCapsuleVisibleState(bool visible)
    {
        _sidebarNav.SetMiniHudActive(visible);
        _headerBar.ObserveCapsule();
    }

    public void NavigateToCodexModelHealth(string modelName)
    {
        SelectTab(DashboardTab.ModelHealth);
        _modelHealthView.SelectModelAndFocus(modelName);
    }

    public void ShowModelHealthToast(string title, string detail, ToastSeverity severity = ToastSeverity.Info, int durationMs = 3400)
    {
        if (_activeTab == DashboardTab.ModelHealth && Visible && WindowState != FormWindowState.Minimized)
        {
            _modelHealthView.ShowInlineToast(title, detail, severity, durationMs);
        }
    }

    public void ShowShellToast(string title, string? subtitle = null, ToastSeverity severity = ToastSeverity.Info, int durationMs = 2800)
    {
        if (!IsDisposed && Visible && WindowState != FormWindowState.Minimized)
        {
            _shellToast.Show(_canvasHost, title, subtitle, severity, durationMs);
        }
    }

    public void ShowTransientNotice(
        string message,
        StatusBannerSeverity severity = StatusBannerSeverity.Info,
        string? primaryActionText = null,
        Action? onPrimaryAction = null)
    {
        if (IsDisposed)
        {
            return;
        }

        _statusBanner.ShowBanner(
            message,
            severity,
            primaryActionText,
            onPrimaryAction,
            secondaryActionText: null,
            onSecondaryAction: null,
            dismissible: true);
    }

    public void SetSettingsConfigWarning(string? warning)
    {
        string? normalized = string.IsNullOrWhiteSpace(warning) ? null : warning.Trim();
        if (string.Equals(_settingsConfigWarning, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _settingsConfigWarning = normalized;
        SyncIssueIndicators();
    }

    public void SetRefreshIssue(string? issue, bool isFatalError = false)
    {
        string? normalized = string.IsNullOrWhiteSpace(issue) ? null : issue.Trim();
        bool fatal = isFatalError && normalized is not null;
        bool changed = !string.Equals(_activeRefreshIssue, normalized, StringComparison.Ordinal) || _activeRefreshFatal != fatal;
        _activeRefreshIssue = normalized;
        _activeRefreshFatal = fatal;
        if (_currentSnapshot is not null)
        {
            SyncHeaderStatusFromSnapshot(_currentSnapshot);
        }
        else
        {
            _headerBar.UpdateRefreshStatus(fatal ? "读取失败" : "等待数据", "重新读取本地日志 (F5)",
                normalized, fatal ? StatusBannerSeverity.Danger : null);
        }
        SyncIssueIndicators();
        if (changed)
        {
            RebindViewFromSnapshot();
        }
    }

    public void SelectTab(DashboardTab tab)
    {
        _activeTab = tab;
        if (_activeRefreshFatal && _currentSnapshot is null) SyncIssueIndicators();
        _sidebarNav.SetTabWithoutNotify(tab);
        _headerBar.SetTabWithoutNotify(tab);

        _toolTip.Hide();
        _shellToast.HideImmediate();
        _projectsView.HideToast();
        _shareView.HideToast();
        _modelHealthView.HideToast();

        Control target = tab switch
        {
            DashboardTab.Heatmap => _heatmapView,
            DashboardTab.Projects => _projectsView,
            DashboardTab.Share => _shareView,
            DashboardTab.ModelHealth => _modelHealthView,
            _ => _overviewView
        };

        if (!target.IsHandleCreated)
        {
            _ = target.Handle;
        }

        Rectangle hostRect = _viewHost.ClientRectangle;
        if (hostRect.Width > 0 && hostRect.Height > 0 && target.Bounds != hostRect)
        {
            target.Bounds = hostRect;
        }

        switch (tab)
        {
            case DashboardTab.Overview:
                _overviewView.LayoutSections();
                break;
            case DashboardTab.Heatmap:
                _heatmapView.LayoutSections();
                break;
            case DashboardTab.Projects:
                _projectsView.LayoutSections();
                break;
            case DashboardTab.Share:
                _shareView.PrepareForReveal();
                break;
            case DashboardTab.ModelHealth:
                _modelHealthView.LayoutSections();
                break;
        }

        _viewHost.SuspendLayout();
        try
        {
            ScrollPerformanceHelper.BringToTopWithoutRedraw(target);
            if (!target.Visible)
            {
                target.Visible = true;
            }

            if (target.Visible && IsHandleCreated && Visible)
            {
                ScrollPerformanceHelper.PaintImmediatelyWithoutErase(target);
            }

            if (_overviewView != target && _overviewView.Visible) _overviewView.Visible = false;
            if (_heatmapView != target && _heatmapView.Visible) _heatmapView.Visible = false;
            if (_projectsView != target && _projectsView.Visible) _projectsView.Visible = false;
            if (_shareView != target && _shareView.Visible) _shareView.Visible = false;
            if (_modelHealthView != target && _modelHealthView.Visible) _modelHealthView.Visible = false;
        }
        finally
        {
            _viewHost.ResumeLayout(false);
        }
    }

    public void SetRangeWithoutNotify(TimeRangePreset range)
    {
        if (range == TimeRangePreset.Custom)
        {
            return;
        }

        SetDateSelectionWithoutNotify(DateRangeSelection.FromPreset(range));
    }

    public void SetDateSelectionWithoutNotify(DateRangeSelection selection)
    {
        _suppressEvents = true;
        try
        {
            _dateSelection = selection;
            var (from, to) = selection.ResolveBounds(DateOnly.FromDateTime(DateTime.Today));
            _currentFrom = from;
            _currentTo = to;
            _headerBar.SetDateSelectionWithoutNotify(selection);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void SetToolFilterWithoutNotify(ToolSource? toolFilter)
    {
        _suppressEvents = true;
        try
        {
            _selectedToolFilter = toolFilter;
            _headerBar.SetToolFilterWithoutNotify(toolFilter);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void SetUnitModeWithoutNotify(TokenUnitMode unitMode)
    {
        _suppressEvents = true;
        try
        {
            _unitMode = unitMode;
            _headerBar.SetUnitModeWithoutNotify(unitMode);
        }
        finally
        {
            _suppressEvents = false;
        }

        RebindViewFromSnapshot();
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
        ForeColor = DarkPalette.TextPrimary;
        _contentShell.BackColor = DarkPalette.WindowBg;

        _canvasHost.InvalidateBackgroundCache();
        _sidebarNav.ApplyTheme();
        _headerBar.ApplyTheme();
        _statusBanner.ApplyTheme();
        _overviewView.ApplyTheme();
        _heatmapView.ApplyTheme();
        _projectsView.ApplyTheme();
        _shareView.ApplyTheme();
        _modelHealthView.ApplyTheme();

        if (IsHandleCreated)
        {
            DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: false);
        }

        _toolTip.RefreshTheme();
        _shellToast.RefreshTheme();
        RebindViewFromSnapshot();
        Invalidate(true);
    }

    public Bitmap RenderToolTipPreviewForCapture(string caption)
    {
        return _toolTip.RenderPreviewBitmap(caption, DeviceDpi);
    }

    public void HideToolTip()
    {
        _toolTip.Hide();
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        _headerBar?.UpdateOccupiedArea();
        _toolTip.Hide();
        _shellToast.HideImmediate();
        _projectsView.HideToast();
        _shareView.HideToast();
        _modelHealthView.HideToast();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _toolTip.Hide();
        _shellToast.HideImmediate();
        _projectsView.HideToast();
        _shareView.HideToast();
        _modelHealthView.HideToast();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toolTip.Hide();
            _shellToast.HideImmediate();
            _shareView.HideToast();
            _modelHealthView.HideToast();
        }
        else if (WindowState != FormWindowState.Minimized)
        {
            _shareView.ScheduleIdleWarmup1x(_viewHost.ClientSize);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _headerBar.ObserveCapsule();
        _sidebarNav.UpdateResponsiveWidth(ClientSize.Width);
        PerformLayout();
        _headerBar.LayoutChildren();
        switch (_activeTab)
        {
            case DashboardTab.Overview:
                _overviewView.LayoutSections();
                break;
            case DashboardTab.Heatmap:
                _heatmapView.LayoutSections();
                break;
            case DashboardTab.Projects:
                _projectsView.LayoutSections();
                break;
            case DashboardTab.Share:
                _shareView.LayoutSections();
                break;
            case DashboardTab.ModelHealth:
                _modelHealthView.LayoutSections();
                break;
        }
    }

    public void SetRefreshing(bool isRefreshing)
    {
        bool changed = _isRefreshing != isRefreshing;
        _isRefreshing = isRefreshing;
        _headerBar.SetRefreshing(isRefreshing);
        if (changed && _currentSnapshot is null)
        {
            RebindViewFromSnapshot();
        }
    }

    public void UpdateCodexHealth(CodexHealthStateSnapshot healthState)
    {
        _overviewView.UpdateCodexHealth(healthState);
        _modelHealthView.UpdateCodexHealth(healthState);

        int count = healthState.Catalog.Count;
        string banner = count > 0
            ? $"{healthState.EffectiveConfig.ChannelDisplayLabel} · {count} 模型"
            : healthState.EffectiveConfig.ChannelDisplayLabel;
        Color? alertCol = healthState.HudIndicator.Level switch
        {
            CodexHealthLevel.Degraded => DarkPalette.DangerRed,
            CodexHealthLevel.Suspected => DarkPalette.WarningAmber,
            _ => null
        };
        string? alertHint = alertCol.HasValue
            ? (string.IsNullOrWhiteSpace(healthState.HudIndicator.HoverHint)
                ? $"{healthState.HudIndicator.ModelName} {healthState.HudIndicator.ShortTag}"
                : healthState.HudIndicator.HoverHint)
            : null;

        _sidebarNav.SetCodexAlert(alertCol, alertHint);
        _headerBar.SetCodexHealthBanner(banner, alertCol);
    }

    /// <summary>
    /// 保留原有单参快照绑定签名（向后兼容既有调用与截图/测试代码）。
    /// </summary>
    public void UpdateSnapshot(TokenSnapshot snapshot)
    {
        UpdateSnapshot(snapshot, comparison: null, projectTrendProvider: _projectTrendProvider);
    }

    /// <summary>
    /// 完整快照绑定：同步快照、上期环比比较结果、项目每日趋势委托以及当前有效日期区间。
    /// </summary>
    public void UpdateSnapshot(
        TokenSnapshot snapshot,
        PeriodComparison? comparison,
        Func<string, IReadOnlyList<ProjectDay>>? projectTrendProvider = null)
    {
        _currentSnapshot = snapshot;
        _currentComparison = comparison;
        if (projectTrendProvider is not null)
        {
            _projectTrendProvider = projectTrendProvider;
        }

        // 仅当外部直接推送非 Custom 预设快照且当前未处于细分日期预设时，同步顶栏预设显示
        if (snapshot.Range != TimeRangePreset.Custom && !_dateSelection.UsesQueryPeriod)
        {
            SetDateSelectionWithoutNotify(DateRangeSelection.FromPreset(snapshot.Range));
        }

        if (snapshot.From.HasValue && snapshot.To.HasValue)
        {
            _currentFrom = snapshot.From;
            _currentTo = snapshot.To;
        }
        else
        {
            var (resolvedFrom, resolvedTo) = _dateSelection.ResolveBounds(DateOnly.FromDateTime(DateTime.Today));
            _currentFrom = resolvedFrom;
            _currentTo = resolvedTo;
        }

        SyncHeaderStatusFromSnapshot(snapshot);
        SyncIssueIndicators();
        RebindViewFromSnapshot();
    }

    private void SyncHeaderStatusFromSnapshot(TokenSnapshot snapshot)
    {
        string timeText = snapshot.RefreshedAt.ToLocalTime().ToString("HH:mm:ss");
        string rangeLabel = CurrentRangeDisplayLabel;
        string? issueText = _activeRefreshIssue ?? snapshot.Warnings.FirstOrDefault();
        StatusBannerSeverity? severity = _activeRefreshFatal
            ? StatusBannerSeverity.Danger
            : (!string.IsNullOrWhiteSpace(issueText) ? StatusBannerSeverity.Warning : null);

        double burnRate = snapshot.Analytics?.RecentBurnRatePerMin ?? 0.0;
        string badgeText;
        if (_activeRefreshFatal)
        {
            badgeText = "刷新失败 · 查看";
        }
        else if (!string.IsNullOrWhiteSpace(issueText))
        {
            badgeText = "部分数据异常";
        }
        else if (burnRate >= 100.0)
        {
            badgeText = $"{TokenAggregatorService.FormatTokens((long)Math.Round(burnRate), _unitMode)} / 分钟";
        }
        else
        {
            badgeText = $"更新于 {snapshot.RefreshedAt.ToLocalTime():HH:mm}";
        }

        string refreshTip = $"立即刷新本地日志 (F5)\n最后成功：{timeText} · 耗时 {snapshot.TotalElapsedMs}ms";
        string statusTip = string.IsNullOrWhiteSpace(issueText)
            ? $"状态正常 · 最后成功 {timeText}（耗时 {snapshot.TotalElapsedMs}ms）\n当前范围：{rangeLabel} · {TokenAggregatorService.FormatTokens(snapshot.TotalTokens, _unitMode)} tokens / {snapshot.TotalCalls:N0} 次调用\n点击查看数据源诊断"
            : _activeRefreshFatal
                ? $"刷新失败：{issueText}\n最后成功：{timeText} · 已保留上次有效统计\n点击查看数据源诊断"
                : $"数据提醒：{issueText}\n最后刷新：{timeText} · 部分数据源读取受限，当前仅展示已成功读取的数据 · 点击查看诊断";

        _headerBar.UpdateRefreshStatus(badgeText, refreshTip, statusTip, severity);
    }

    private void SyncIssueIndicators()
    {
        string? warning = _activeRefreshIssue ?? _currentSnapshot?.Warnings.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(warning))
        {
            _sidebarNav.SetSettingsAlert(true, warning);
            if (_activeRefreshFatal && _currentSnapshot is null && _activeTab == DashboardTab.Overview)
            {
                // 首次失败时，总览的居中提示已提供诊断和重试入口。
                _lastBannerKey = null;
                _statusBanner.ClearBanner();
                return;
            }
            StatusBannerSeverity sev = _activeRefreshFatal ? StatusBannerSeverity.Danger : StatusBannerSeverity.Warning;
            string bannerText = _activeRefreshFatal
                ? (_currentSnapshot is null ? warning : $"刷新未完成，当前显示上次结果 · {_currentSnapshot.RefreshedAt.ToLocalTime():MM-dd HH:mm} · {warning}")
                : (warning.Contains("部分数据源读取受限", StringComparison.Ordinal) || warning.Contains("当前仅展示已成功读取的数据", StringComparison.Ordinal)
                    ? (warning.Contains("查看诊断", StringComparison.Ordinal) ? warning : $"{warning} · 点击查看诊断")
                    : $"部分数据源读取受限，当前仅展示已成功读取的数据：{warning} · 点击查看诊断");
            string bannerKey = $"refresh:{sev}:{bannerText}";
            if (!string.Equals(_lastBannerKey, bannerKey, StringComparison.Ordinal))
            {
                _lastBannerKey = bannerKey;
                _statusBanner.ShowBanner(
                    bannerText,
                    sev,
                    primaryActionText: "查看诊断",
                    onPrimaryAction: () => DiagnosticsRequested?.Invoke(),
                    secondaryActionText: "重新扫描",
                    onSecondaryAction: () =>
                    {
                        if (!_isRefreshing)
                        {
                            if (RescanRequested is not null) RescanRequested.Invoke();
                            else RefreshRequested?.Invoke();
                        }
                    },
                    dismissible: true);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_settingsConfigWarning))
        {
            _sidebarNav.SetSettingsAlert(true, _settingsConfigWarning);
            string bannerKey = $"settings:{_settingsConfigWarning}";
            if (!string.Equals(_lastBannerKey, bannerKey, StringComparison.Ordinal))
            {
                _lastBannerKey = bannerKey;
                _statusBanner.ShowBanner(
                    _settingsConfigWarning,
                    StatusBannerSeverity.Warning,
                    primaryActionText: "偏好设置",
                    onPrimaryAction: () => OpenSettingsRequested?.Invoke(SettingsSectionKeys.FloatingHud),
                    secondaryActionText: null,
                    onSecondaryAction: null,
                    dismissible: true);
            }
        }
        else
        {
            _sidebarNav.SetSettingsAlert(false);
            _lastBannerKey = null;
            _statusBanner.ClearBanner();
        }
    }

    public void PrepareForCapture(int logicalWidth, int logicalHeight)
    {
        int dpi = DeviceDpi;
        WindowState = FormWindowState.Normal;
        Size = new Size(DarkPalette.S(logicalWidth, dpi), DarkPalette.S(logicalHeight, dpi));
        ApplyDpiMetrics();
        ApplyTheme();
        PerformLayout();
        _sidebarNav.UpdateResponsiveWidth(ClientSize.Width);
        _headerBar.LayoutChildren();
        _overviewView.LayoutSections();
        _heatmapView.LayoutSections();
        _projectsView.LayoutSections();
        _shareView.LayoutSections();
        _modelHealthView.LayoutSections();
        Invalidate(true);
        Update();
    }

    public void SetDateSelectionForCapture(DateRangeSelection selection)
    {
        SetDateSelectionWithoutNotify(selection);
        _headerBar.LayoutChildren();
        Invalidate(true);
        Update();
    }

    public void SetRefreshIssueForCapture(string? issue, bool isFatal = false)
    {
        _lastBannerKey = null;
        SetRefreshIssue(issue, isFatal);
        PerformLayout();
        Invalidate(true);
        Update();
    }

    public void ScrollModelHealthForCapture(bool toBottom)
    {
        if (toBottom) _modelHealthView.ScrollToBottom();
        else _modelHealthView.ScrollToTop();
        Invalidate(true);
        Update();
    }

    public void SelectCodexModelForCapture(string modelSlug)
    {
        _modelHealthView.SelectModelAndFocus(modelSlug);
        Invalidate(true);
        Update();
    }

    public void ScrollModelHealthToTrendForCapture()
    {
        _modelHealthView.ScrollToTrendCard();
        Invalidate(true);
        Update();
    }

    public bool SelectProjectForCapture(string workspacePath)
    {
        bool ok = _projectsView.SelectProjectForCapture(workspacePath);
        Invalidate(true);
        Update();
        return ok;
    }

    public void ScrollProjectsToTrendForCapture()
    {
        _projectsView.ScrollToTrendCard();
        Invalidate(true);
        Update();
    }

    public void ClearSnapshotForCapture(bool isInitialLoading, string? refreshError = null)
    {
        _currentSnapshot = null;
        _currentComparison = null;
        _isRefreshing = isInitialLoading;
        _activeRefreshIssue = string.IsNullOrWhiteSpace(refreshError) ? null : refreshError.Trim();
        _activeRefreshFatal = !string.IsNullOrWhiteSpace(_activeRefreshIssue);
        SyncIssueIndicators();
        RebindViewFromSnapshot();
        Invalidate(true);
        Update();
    }

    public Bitmap RenderDatePickerPopupPreviewForCapture(DateRangeSelection selection, DateOnly today)
    {
        using var picker = new DateRangePickerPopup();
        return picker.RenderPreviewBitmap(selection, today, DeviceDpi);
    }

    public void ScrollProjectsForCapture(bool toSessions)
    {
        if (toSessions)
        {
            _projectsView.ScrollToSessionsTop();
        }
        else
        {
            _projectsView.ScrollToTop();
        }

        Invalidate(true);
        Update();
    }

    public void ScrollProjectsToBloatedForCapture()
    {
        _projectsView.ScrollToFirstBloatedSession();
        Invalidate(true);
        Update();
    }

    public void SetHeatmapMetricForCapture(HeatmapMetric metric)
    {
        _heatmapView.SetMetric(metric);
        _heatmapView.ScrollToTop();
        Invalidate(true);
        Update();
    }

    // The character tracks the same unfiltered daily snapshot as the HUD,
    // independently of the date range and tool selected for the poster.
    internal void UpdateShareCardToday(TokenSnapshot today) => _shareView.UpdateDailyUsage(today);

    public void SetSharePosterStyleForCapture(SharePosterStyle style)
    {
        _shareView.SetPosterStyle(style);
        Invalidate(true);
        Update();
    }

    public void SetShareTiltPreviewForCapture(float? normX, float? normY)
    {
        _shareView.SetTiltPreviewForCapture(normX, normY);
        Invalidate(true);
        Update();
    }

    public void SetOverviewChartModeForCapture(TrendChartMode mode)
    {
        _overviewView.SetChartMode(mode);
        Invalidate(true);
        Update();
    }

    public void ExpandFirstOverviewModelRowForCapture()
    {
        _overviewView.ExpandFirstModelRow();
        Invalidate(true);
        Update();
    }

    public void CollapseAllOverviewModelRowsForCapture()
    {
        _overviewView.CollapseAllModelRows();
        Invalidate(true);
        Update();
    }

    public void ScrollOverviewForCapture(bool toBottom)
    {
        if (toBottom)
        {
            _overviewView.ScrollToBottom();
        }
        else
        {
            _overviewView.ScrollToTop();
        }

        Invalidate(true);
        Update();
    }

    public void ScrollOverviewToModelTableForCapture()
    {
        _overviewView.ScrollToModelTableTop();
        Invalidate(true);
        Update();
    }

    public void ScrollOverviewToSourceQuotaForCapture()
    {
        _overviewView.ScrollToSourceQuotaCard();
        Invalidate(true);
        Update();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            const int WS_MINIMIZEBOX = 0x00020000;
            const int WS_MAXIMIZEBOX = 0x00010000;
            const int CS_DBLCLKS = 0x00000008;
            cp.Style |= WS_MINIMIZEBOX | WS_MAXIMIZEBOX | ScrollPerformanceHelper.WsClipChildren;
            cp.ClassStyle |= CS_DBLCLKS;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        const int HTCLIENT = 1;
        const int HTLEFT = 10;
        const int HTRIGHT = 11;
        const int HTTOP = 12;
        const int HTTOPLEFT = 13;
        const int HTTOPRIGHT = 14;
        const int HTBOTTOM = 15;
        const int HTBOTTOMLEFT = 16;
        const int HTBOTTOMRIGHT = 17;

        if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            if ((int)m.Result == HTCLIENT)
            {
                Point pt = PointToClient(Cursor.Position);
                int grip = DarkPalette.S(6f, DeviceDpi);
                bool left = pt.X <= grip;
                bool right = pt.X >= ClientSize.Width - grip;
                bool top = pt.Y <= grip;
                bool bottom = pt.Y >= ClientSize.Height - grip;

                if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (left) { m.Result = (IntPtr)HTLEFT; return; }
                if (right) { m.Result = (IntPtr)HTRIGHT; return; }
                if (top) { m.Result = (IntPtr)HTTOP; return; }
                if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
            }

            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var borderPen = new Pen(DarkPalette.BorderApp, 1f);
        e.Graphics.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: false);
        UpdateMaximizedBounds();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _headerBar?.SetMaximizedState(WindowState == FormWindowState.Maximized);
        Padding = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(1);
        _sidebarNav?.UpdateResponsiveWidth(ClientSize.Width);
        _headerBar?.LayoutChildren();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_headerBar is null)
        {
            return;
        }

        ApplyDpiMetrics();
        _sidebarNav.UpdateResponsiveWidth(ClientSize.Width);
        _headerBar.LayoutChildren();
        _overviewView.LayoutSections();
        _heatmapView.LayoutSections();
        _projectsView.LayoutSections();
        _modelHealthView.LayoutSections();
        UpdateMaximizedBounds();
        Invalidate(true);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F5 && !_isRefreshing)
        {
            e.Handled = true;
            RefreshRequested?.Invoke();
            return;
        }

        if (e.Control)
        {
            switch (e.KeyCode)
            {
                case Keys.D1: SelectTab(DashboardTab.Overview); e.Handled = true; return;
                case Keys.D2: SelectTab(DashboardTab.Heatmap); e.Handled = true; return;
                case Keys.D3: SelectTab(DashboardTab.Projects); e.Handled = true; return;
                case Keys.D4: SelectTab(DashboardTab.Share); e.Handled = true; return;
                case Keys.D5: SelectTab(DashboardTab.ModelHealth); e.Handled = true; return;
            }
        }

        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            if (_headerBar.HasOpenPopup || _sidebarNav.HasOpenPopup)
            {
                _headerBar.ClosePopups();
                _sidebarNav.ClosePopups();
                return;
            }

            RequestCloseOrHide();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            RequestCloseOrHide();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(_wheelFilter);
            _shellToast.Dispose();
            _toolTip.Dispose();
            _appIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private void RebindViewFromSnapshot()
    {
        string rangeLabel = CurrentRangeDisplayLabel;
        bool isInitialLoading = _isRefreshing && _currentSnapshot is null;
        // 有历史数据时异常常驻提示已由主壳 StatusBannerBar 统一展示，避免与总览页内警告条双层重复；
        // 仅在无历史快照时把错误信息传给总览页呈现全屏读取失败空状态。
        string? overviewError = _currentSnapshot is null ? _activeRefreshIssue : null;
        _overviewView.UpdateData(
            _currentSnapshot,
            _unitMode,
            _dailyBudgetUsd,
            _currentComparison,
            rangeLabel,
            isInitialLoading,
            overviewError);
        _heatmapView.UpdateData(_currentSnapshot, _unitMode, rangeLabel, _currentFrom, _currentTo);
        _projectsView.UpdateData(_currentSnapshot, _unitMode, rangeLabel, _currentFrom, _currentTo, _projectTrendProvider);
        _shareView.UpdateData(_currentSnapshot, _unitMode, rangeLabel);
    }

    private void ApplyDpiMetrics()
    {
        int dpi = DeviceDpi;
        MinimumSize = new Size(DarkPalette.S(MinLogicalWidth, dpi), DarkPalette.S(MinLogicalHeight, dpi));
        _sidebarNav.UpdateResponsiveWidth(ClientSize.Width);
        _headerBar.Height = DarkPalette.S(AppHeaderBar.LogicalHeight, dpi);
        _statusBanner.Height = DarkPalette.S(StatusBannerBar.LogicalHeight, dpi);
        _canvasHost.Padding = new Padding(DarkPalette.S(16, dpi), DarkPalette.S(12, dpi), DarkPalette.S(8, dpi), DarkPalette.S(6, dpi));
    }

    private void RequestCloseOrHide()
    {
        _headerBar.ClosePopups();
        _sidebarNav.ClosePopups();
        if (CloseRequested is not null)
        {
            CloseRequested.Invoke();
        }
        else
        {
            Hide();
        }
    }

    private void UpdateMaximizedBounds()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        Rectangle work = Screen.FromHandle(Handle).WorkingArea;
        Rectangle screen = Screen.FromHandle(Handle).Bounds;
        MaximizedBounds = new Rectangle(
            work.X - screen.X,
            work.Y - screen.Y,
            work.Width,
            work.Height);
    }

    private void ToggleMaximizeRestore()
    {
        UpdateMaximizedBounds();
        WindowState = WindowState == FormWindowState.Maximized
            ? FormWindowState.Normal
            : FormWindowState.Maximized;
        _headerBar.SetMaximizedState(WindowState == FormWindowState.Maximized);
    }

    private void BeginNativeWindowDrag()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ==================== 内部视图辅助组件 ====================

    private sealed class TransparentHostPanel : Panel
    {
        public TransparentHostPanel()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.WindowBg;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= ScrollPerformanceHelper.WsClipChildren;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }
    }

    private sealed class WheelScrollFilter(
        DetailDashboardForm owner,
        OverviewPageView overview,
        HeatmapPageView heatmap,
        ProjectsPageView projects,
        ModelHealthPageView modelHealth) : IMessageFilter
    {
        private const int WM_MOUSEWHEEL = 0x020A;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL || owner.IsDisposed || !owner.Visible || Form.ActiveForm != owner)
            {
                return false;
            }

            owner.HideToolTip();
            Point cursor = Cursor.Position;
            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);

            if (overview.Visible && overview.IsHandleCreated)
            {
                Rectangle screen = overview.RectangleToScreen(overview.ClientRectangle);
                if (screen.Contains(cursor))
                {
                    overview.HandleMouseWheelDelta(delta);
                    return true;
                }
            }

            if (heatmap.Visible && heatmap.IsHandleCreated)
            {
                Rectangle screen = heatmap.RectangleToScreen(heatmap.ClientRectangle);
                if (screen.Contains(cursor))
                {
                    heatmap.HandleMouseWheelDelta(delta);
                    return true;
                }
            }

            if (projects.Visible && projects.IsHandleCreated)
            {
                Rectangle screen = projects.RectangleToScreen(projects.ClientRectangle);
                if (screen.Contains(cursor))
                {
                    projects.HandleMouseWheelDelta(delta);
                    return true;
                }
            }

            if (modelHealth.Visible && modelHealth.IsHandleCreated)
            {
                Rectangle screen = modelHealth.RectangleToScreen(modelHealth.ClientRectangle);
                if (screen.Contains(cursor))
                {
                    modelHealth.HandleMouseWheelDelta(delta);
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class BudgetEditDialog : Form
    {
        private readonly Font _labelFont;
        private readonly Font _inputFont;
        private readonly TextBox _input;

        public double EnteredBudgetUsd { get; private set; }

        public BudgetEditDialog(double currentBudgetUsd, Icon appIcon)
        {
            EnteredBudgetUsd = currentBudgetUsd;
            Text = "修改每日预算上限 · Tokra";
            Icon = appIcon;
            BackColor = DarkPalette.WindowBg;
            ForeColor = DarkPalette.TextPrimary;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            DialogBackdrop.Attach(this);
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.None;

            int dpi = DeviceDpi;
            ClientSize = new Size(DarkPalette.S(340, dpi), DarkPalette.S(152, dpi));
            _labelFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular);
            _inputFont = DarkPalette.CreateMonoPixelFont(13f, dpi, FontStyle.Bold);

            var prompt = new Label
            {
                Text = "每日等效 API 预算上限（美元 USD）：",
                ForeColor = DarkPalette.TextSecondary,
                BackColor = DarkPalette.WindowBg,
                Font = _labelFont,
                AutoSize = true,
                Location = new Point(DarkPalette.S(18, dpi), DarkPalette.S(18, dpi))
            };

            _input = new TextBox
            {
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = DarkPalette.Surface,
                ForeColor = DarkPalette.TextPrimary,
                Font = _inputFont,
                Text = currentBudgetUsd.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture),
                Location = new Point(DarkPalette.S(18, dpi), DarkPalette.S(46, dpi)),
                Size = new Size(ClientSize.Width - DarkPalette.S(36, dpi), DarkPalette.S(30, dpi))
            };

            var okBtn = new PillActionButton
            {
                Text = "保存",
                IsActive = true,
                Size = new Size(DarkPalette.S(82, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(98, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
            };
            okBtn.Click += (_, _) => TryAccept();

            var cancelBtn = new PillActionButton
            {
                Text = "取消",
                Size = new Size(DarkPalette.S(80, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(186, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
            };
            cancelBtn.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.AddRange([prompt, _input, okBtn, cancelBtn]);
            KeyPreview = true;
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = true; TryAccept(); }
                else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
        }

        private void TryAccept()
        {
            string raw = _input.Text.Trim().TrimStart('$');
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val)
                && !double.IsNaN(val) && !double.IsInfinity(val) && val > 0 && val <= 100_000)
            {
                EnteredBudgetUsd = val;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            MessageBox.Show(this, "请输入大于 0 的有效美元数值（例如 30 或 50）。", "Tokra", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _input.Focus();
            _input.SelectAll();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: true);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _labelFont.Dispose();
                _inputFont.Dispose();
            }
        }
    }

    private sealed class DiagnosticsDialog : Form
    {
        private readonly Font _boxFont;

        public DiagnosticsDialog(TokenSnapshot? snapshot, Icon appIcon)
        {
            Text = "数据源诊断 · Tokra Pro";
            Icon = appIcon;
            BackColor = DarkPalette.WindowBg;
            ForeColor = DarkPalette.TextPrimary;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            DialogBackdrop.Attach(this);
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.None;

            int dpi = DeviceDpi;
            ClientSize = new Size(DarkPalette.S(640, dpi), DarkPalette.S(420, dpi));
            _boxFont = DarkPalette.CreateMonoPixelFont(11.3f, dpi, FontStyle.Regular);

            string reportText = BuildDiagnosticsReport(snapshot);

            var box = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = DarkPalette.Surface,
                ForeColor = DarkPalette.TextPrimary,
                Font = _boxFont,
                Text = reportText,
                Location = new Point(DarkPalette.S(16, dpi), DarkPalette.S(16, dpi)),
                Size = new Size(ClientSize.Width - DarkPalette.S(32, dpi), ClientSize.Height - DarkPalette.S(70, dpi)),
                SelectionStart = 0,
                SelectionLength = 0
            };

            var copyBtn = new PillActionButton
            {
                Text = "复制诊断信息",
                Size = new Size(DarkPalette.S(112, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(218, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
            };
            copyBtn.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(reportText);
                    copyBtn.Text = "已复制";
                    copyBtn.Invalidate();
                }
                catch
                {
                    // 剪贴板占用时静默忽略
                }
            };

            var closeBtn = new PillActionButton
            {
                Text = "关闭",
                Size = new Size(DarkPalette.S(80, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(96, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
            };
            closeBtn.Click += (_, _) => Close();

            Controls.AddRange([box, copyBtn, closeBtn]);
            KeyPreview = true;
            KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: true);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _boxFont.Dispose();
            }
        }

        private static string BuildDiagnosticsReport(TokenSnapshot? snap)
        {
            var sb = new StringBuilder();
            if (snap is null)
            {
                sb.AppendLine("暂无快照数据，请先执行一次刷新。");
                return sb.ToString();
            }

            sb.AppendLine($"刷新时间：{snap.RefreshedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"刷新耗时：{snap.TotalElapsedMs} ms");
            sb.AppendLine($"时间范围：{snap.Range} ({snap.From?.ToString("yyyy-MM-dd") ?? "-"} 至 {snap.To?.ToString("yyyy-MM-dd") ?? "-"})");
            sb.AppendLine($"汇总调用：{snap.TotalCalls:N0}");
            sb.AppendLine($"汇总消耗：{snap.TotalTokens:N0} tokens（缓存命中率 {TokenAggregatorService.FormatPercent(snap.CacheHitRate)}）");
            sb.AppendLine($"等效估算：{ModelPricingService.FormatUsd(snap.EstimatedCostUsd)}（缓存已省 {ModelPricingService.FormatUsd(snap.CacheSavedUsd)}）");
            sb.AppendLine();
            sb.AppendLine("=== 数据源状态 ===");
            foreach (SourceDiagnostic d in snap.Diagnostics)
            {
                sb.AppendLine($"[{DarkPalette.GetToolDisplayName(d.Tool)}] 可用：{(d.Available ? "是" : "否")}");
                sb.AppendLine($"  路径：{d.DataPath}");
                sb.AppendLine($"  扫描文件：{d.FilesScanned} | 记录数：{d.EventsLoaded} | 耗时：{d.ElapsedMs} ms");
                if (!string.IsNullOrWhiteSpace(d.Note))
                {
                    sb.AppendLine($"  说明：{d.Note}");
                }
                sb.AppendLine();
            }

            if (snap.Warnings.Count > 0)
            {
                sb.AppendLine("=== 告警信息 ===");
                foreach (string w in snap.Warnings)
                {
                    sb.AppendLine($"- {w}");
                }
            }
            else
            {
                sb.AppendLine("无告警。");
            }

            return sb.ToString();
        }
    }
}
