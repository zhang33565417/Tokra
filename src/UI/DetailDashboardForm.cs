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

public sealed class DetailDashboardForm : Form
{
    private const float DefaultLogicalWidth = 1200f;
    private const float DefaultLogicalHeight = 800f;
    private const float MinLogicalWidth = 840f;
    private const float MinLogicalHeight = 540f;

    private readonly Icon _appIcon;
    private readonly ThemedToolTip _toolTip;
    private readonly WheelScrollFilter _wheelFilter;

    // 无边框主壳：双行顶栏 + 极光/点阵画布内容区
    private readonly AppHeaderBar _headerBar;
    private readonly AppCanvasPanel _canvasHost;
    private readonly Panel _viewHost;

    // 5 个主导航页签视图
    private readonly OverviewPageView _overviewView;
    private readonly HeatmapPageView _heatmapView;
    private readonly ProjectsPageView _projectsView;
    private readonly ShareCardPageView _shareView;
    private readonly ModelHealthPageView _modelHealthView;

    private TokenSnapshot? _currentSnapshot;
    private TimeRangePreset _selectedRange;
    private TokenUnitMode _unitMode;
    private double _dailyBudgetUsd = 30.0;
    private DashboardTab _activeTab = DashboardTab.Overview;
    private ToolSource? _selectedToolFilter;
    private bool _isRefreshing;
    private bool _allowClose;
    private bool _suppressEvents;

    public event Action<TimeRangePreset>? RangeChanged;
    public event Action<ToolSource?>? ToolFilterChanged;
    public event Action<TokenUnitMode>? UnitModeChanged;
    public event Action<AppThemeSkin>? ThemeSkinChanged;
    public event Action<double>? DailyBudgetChanged;
    public event Action? ToggleCapsuleRequested;
    public event Action? RefreshRequested;
    public event Action? CloseRequested;
    public event Action<string, string>? CodexProbeRequested;
    public event Action? CodexProbeCancelRequested;
    public event Action<string, string>? CodexSetBaselineRequested;
    public event Action<string, string>? CodexClearBaselineRequested;
    public event Action? CodexClearProbeHistoryRequested;
    public event Action? CodexRefreshCatalogRequested;

    public TimeRangePreset SelectedRange => _selectedRange;
    public ToolSource? SelectedToolFilter => _selectedToolFilter;
    public TokenUnitMode UnitMode => _unitMode;
    public DashboardTab ActiveTab => _activeTab;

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
    {
        _selectedRange = initialRange;
        _unitMode = initialUnitMode;
        _dailyBudgetUsd = dailyBudgetUsd > 0 ? dailyBudgetUsd : 30.0;
        _appIcon = AppIconFactory.CreateAppIcon();
        _toolTip = new ThemedToolTip
        {
            AutoPopDelay = 12000,
            InitialDelay = 260,
            ReshowDelay = 110
        };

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

        // ========== 双行桌面顶栏 ==========
        _headerBar = new AppHeaderBar(_selectedRange, _unitMode, DarkPalette.CurrentSkin, _toolTip)
        {
            Dock = DockStyle.Top,
            Height = DarkPalette.S(AppHeaderBar.LogicalHeight, dpi)
        };
        _headerBar.ThemeSkinChanged += skin => ThemeSkinChanged?.Invoke(skin);
        _headerBar.ToggleMiniHudRequested += () => ToggleCapsuleRequested?.Invoke();
        _headerBar.MinimizeRequested += () => WindowState = FormWindowState.Minimized;
        _headerBar.MaximizeToggleRequested += ToggleMaximizeRestore;
        _headerBar.CloseRequested += RequestCloseOrHide;
        _headerBar.TabChanged += SelectTab;
        _headerBar.RangeChanged += range =>
        {
            if (_suppressEvents)
            {
                return;
            }

            _selectedRange = range;
            RangeChanged?.Invoke(range);
        };
        _headerBar.ToolFilterChanged += tool =>
        {
            if (_suppressEvents)
            {
                return;
            }

            _selectedToolFilter = tool;
            if (ToolFilterChanged is not null)
            {
                ToolFilterChanged.Invoke(tool);
            }
            else
            {
                RebindViewFromSnapshot();
            }
        };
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
        _headerBar.RefreshRequested += () =>
        {
            if (!_isRefreshing)
            {
                RefreshRequested?.Invoke();
            }
        };
        _headerBar.TitleBarDragRequested += BeginNativeWindowDrag;
        _headerBar.TitleBarDoubleClicked += ToggleMaximizeRestore;

        // ========== 主内容画布（极光 + Terminal 点阵背景） ==========
        _canvasHost = new AppCanvasPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(DarkPalette.S(20, dpi), DarkPalette.S(16, dpi), DarkPalette.S(16, dpi), DarkPalette.S(16, dpi))
        };

        _viewHost = new TransparentHostPanel
        {
            Dock = DockStyle.Fill
        };

        // ========== 页签 1：阶段 3 完整总览页（4 KPI + 65/35 图表 + 搜索排序与展开抽屉表） ==========
        _overviewView = new OverviewPageView(_toolTip)
        {
            Dock = DockStyle.Fill
        };
        _overviewView.BudgetEditRequested += OpenBudgetEditorDialog;
        _overviewView.CodexModelInspectRequested += NavigateToCodexModelHealth;

        // ========== 页签 2：阶段 4 完整 52 周热力图 + 24 小时高峰 + 个人纪录 ==========
        _heatmapView = new HeatmapPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        // ========== 页签 3：阶段 5 完整项目归因与活跃 Agent 会话视图 ==========
        _projectsView = new ProjectsPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        // ========== 页签 4：阶段 4 完整 AI 算力战绩卡（三套海报皮肤 + 全息光效 + 复制/导出 PNG） ==========
        _shareView = new ShareCardPageView(_toolTip)
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        // ========== 页签 5：GPT / Codex 模型降智体检工作台 ==========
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

        Controls.Add(_canvasHost);
        Controls.Add(_headerBar);

        _wheelFilter = new WheelScrollFilter(this, _overviewView, _heatmapView, _projectsView, _modelHealthView);
        Application.AddMessageFilter(_wheelFilter);

        ApplyDpiMetrics();
        ApplyTheme();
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
        _headerBar.SetMiniHudActive(visible);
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

    public void SelectTab(DashboardTab tab)
    {
        _activeTab = tab;
        _headerBar.SetTabWithoutNotify(tab);

        _toolTip.Hide();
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

        // 1. 在目标页尚处于隐藏态时完成句柄创建、满屏尺寸对齐、无重绘置顶与缓存预热（此时屏幕零变动）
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

        // 2. 先将已预热好的目标页无重绘置顶并显示、单帧覆盖绘制到位，再隐藏被完全遮盖的其余旧页
        //    （严禁对切换 Visible 的页面使用 WM_SETREDRAW，否则 WM_SETREDRAW(1) 会强制恢复 WS_VISIBLE 导致旧页复活遮挡）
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
        _suppressEvents = true;
        try
        {
            _selectedRange = range;
            _headerBar.SetRangeWithoutNotify(range);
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

        _canvasHost.InvalidateBackgroundCache();
        _headerBar.ApplyTheme();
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
        _toolTip.Hide();
        _projectsView.HideToast();
        _shareView.HideToast();
        _modelHealthView.HideToast();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _toolTip.Hide();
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
            _shareView.HideToast();
            _modelHealthView.HideToast();
        }
        else if (WindowState != FormWindowState.Minimized)
        {
            // 主窗体可见后利用空闲期静默预热战绩卡 3 套 1x 轻底图，让首次切到战绩卡 0ms 瞬开
            _shareView.ScheduleIdleWarmup1x(_viewHost.ClientSize);
        }
    }

    public void SetRefreshing(bool isRefreshing)
    {
        _isRefreshing = isRefreshing;
        _headerBar.SetRefreshing(isRefreshing);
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
        _headerBar.SetCodexHealthBanner(banner, alertCol);
    }

    public void UpdateSnapshot(TokenSnapshot snapshot)
    {
        _currentSnapshot = snapshot;
        SetRangeWithoutNotify(snapshot.Range);

        string timeText = snapshot.RefreshedAt.ToLocalTime().ToString("HH:mm:ss");
        string rangeLabel = snapshot.Range switch
        {
            TimeRangePreset.Today => "今日",
            TimeRangePreset.Last7Days => "近7天",
            TimeRangePreset.Last30Days => "近30天",
            _ => "全部"
        };

        double burnRate = snapshot.Analytics?.RecentBurnRatePerMin ?? 0.0;
        string badgeText = burnRate >= 100.0
            ? $"{TokenAggregatorService.FormatTokens((long)Math.Round(burnRate), _unitMode)} tok/min"
            : $"{rangeLabel} {TokenAggregatorService.FormatTokens(snapshot.TotalTokens, _unitMode)} · {snapshot.TotalCalls:N0}次";
        string refreshTip = $"立即刷新本地日志 (F5)\n更新于 {timeText} · 耗时 {snapshot.TotalElapsedMs}ms";
        _headerBar.UpdateRefreshStatus(badgeText, refreshTip);

        RebindViewFromSnapshot();
    }

    public void PrepareForCapture(int logicalWidth, int logicalHeight)
    {
        int dpi = DeviceDpi;
        WindowState = FormWindowState.Normal;
        Size = new Size(DarkPalette.S(logicalWidth, dpi), DarkPalette.S(logicalHeight, dpi));
        ApplyDpiMetrics();
        ApplyTheme();
        PerformLayout();
        _headerBar.LayoutChildren();
        _overviewView.LayoutSections();
        _heatmapView.LayoutSections();
        _projectsView.LayoutSections();
        _shareView.LayoutSections();
        _modelHealthView.LayoutSections();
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
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_headerBar is null)
        {
            return;
        }

        ApplyDpiMetrics();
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
            _toolTip.Dispose();
            _appIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private void RebindViewFromSnapshot()
    {
        _overviewView.UpdateData(_currentSnapshot, _unitMode, _dailyBudgetUsd);
        _heatmapView.UpdateData(_currentSnapshot, _unitMode);
        _projectsView.UpdateData(_currentSnapshot, _unitMode);
        _shareView.UpdateData(_currentSnapshot, _unitMode);
    }

    private void ApplyDpiMetrics()
    {
        int dpi = DeviceDpi;
        MinimumSize = new Size(DarkPalette.S(MinLogicalWidth, dpi), DarkPalette.S(MinLogicalHeight, dpi));
        _headerBar.Height = DarkPalette.S(AppHeaderBar.LogicalHeight, dpi);
        _canvasHost.Padding = new Padding(DarkPalette.S(20, dpi), DarkPalette.S(16, dpi), DarkPalette.S(16, dpi), DarkPalette.S(16, dpi));
    }

    private void RequestCloseOrHide()
    {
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
                Text = currentBudgetUsd.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                Location = new Point(DarkPalette.S(18, dpi), DarkPalette.S(46, dpi)),
                Size = new Size(ClientSize.Width - DarkPalette.S(36, dpi), DarkPalette.S(30, dpi))
            };

            var okBtn = new PillActionButton
            {
                Text = "保存",
                IsActive = true,
                Size = new Size(DarkPalette.S(82, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(186, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
            };
            okBtn.Click += (_, _) => TryAccept();

            var cancelBtn = new PillActionButton
            {
                Text = "取消",
                Size = new Size(DarkPalette.S(80, dpi), DarkPalette.S(30, dpi)),
                Location = new Point(ClientSize.Width - DarkPalette.S(96, dpi), ClientSize.Height - DarkPalette.S(44, dpi))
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
                EnteredBudgetUsd = Math.Round(val, 2);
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
            sb.AppendLine($"时间范围：{snap.Range}");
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
