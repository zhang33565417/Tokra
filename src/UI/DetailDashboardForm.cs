#nullable enable

using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using TokenStatistic.Models;
using TokenStatistic.Services;
using TokenStatistic.Theme;
using TokenStatistic.UI.Controls;
using TokenStatistic.UI.Views;

namespace TokenStatistic.UI;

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

    // 4 个主导航页签视图
    private readonly OverviewPageView _overviewView;
    private readonly HeatmapPageView _heatmapView;
    private readonly ProjectsPageView _projectsView;
    private readonly ShareCardPageView _shareView;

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
    public event Action? ToggleCapsuleRequested;
    public event Action? RefreshRequested;
    public event Action? CloseRequested;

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

        _viewHost.Controls.Add(_shareView);
        _viewHost.Controls.Add(_projectsView);
        _viewHost.Controls.Add(_heatmapView);
        _viewHost.Controls.Add(_overviewView);

        _canvasHost.Controls.Add(_viewHost);

        Controls.Add(_canvasHost);
        Controls.Add(_headerBar);

        _wheelFilter = new WheelScrollFilter(this, _overviewView, _heatmapView, _projectsView);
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

    public void SetCapsuleVisibleState(bool visible)
    {
        _headerBar.SetMiniHudActive(visible);
    }

    public void SelectTab(DashboardTab tab)
    {
        _activeTab = tab;
        _headerBar.SetTabWithoutNotify(tab);

        _toolTip.Hide();
        _shareView.HideToast();

        _overviewView.Visible = tab == DashboardTab.Overview;
        _heatmapView.Visible = tab == DashboardTab.Heatmap;
        _projectsView.Visible = tab == DashboardTab.Projects;
        _shareView.Visible = tab == DashboardTab.Share;

        if (_overviewView.Visible)
        {
            _overviewView.LayoutSections();
        }
        else if (_heatmapView.Visible)
        {
            _heatmapView.LayoutSections();
        }
        else if (_projectsView.Visible)
        {
            _projectsView.LayoutSections();
        }

        _canvasHost.Invalidate(true);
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
        _shareView.HideToast();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _toolTip.Hide();
        _shareView.HideToast();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toolTip.Hide();
            _shareView.HideToast();
        }
    }

    public void SetRefreshing(bool isRefreshing)
    {
        _isRefreshing = isRefreshing;
        _headerBar.SetRefreshing(isRefreshing);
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
        ProjectsPageView projects) : IMessageFilter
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

            return false;
        }
    }

    private sealed class DiagnosticsDialog : Form
    {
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

            string reportText = BuildDiagnosticsReport(snapshot);

            var box = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = DarkPalette.Surface,
                ForeColor = DarkPalette.TextPrimary,
                Font = DarkPalette.CreateMonoPixelFont(11.3f, dpi, FontStyle.Regular),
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
