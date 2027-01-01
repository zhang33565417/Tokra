#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;

namespace Tokra.UI.Controls;

/// <summary>
/// 商业级单行极简语境顶栏（约 54px 高度，与左侧 AppSidebarNav 顶部品牌区齐平）：
/// - 左侧：当前页面标题 + 实时速率 / 刷新状态脉冲胶囊（刷新中、最后成功时间、异常可点击）；
/// - 右侧（数据视图）：「日期范围 ▾」「工具来源 ▾」「万/亿」「导出」「刷新」与窗口三键，窄屏优先将次要按钮收入「⋯」溢出菜单；
/// - 右侧（模型体检页）：自动隐藏统计日期与工具筛选，展示通道与模型目录摘要胶囊；
/// - 严禁出现孤立的「全部」，始终明确写为「全部时间」「全部工具」。
/// </summary>
public sealed class AppHeaderBar : Panel
{
    public const float LogicalHeight = 52f;

    private readonly ThemedToolTip _toolTip;
    private readonly System.Windows.Forms.Timer _pulseTimer;
    private float _pulsePhase;

    // 数据视图交互控件
    private readonly ThemedDropdownButton _rangeSelector;
    private readonly ThemedDropdownButton _toolSelector;
    private readonly PillActionButton _unitButton;
    private readonly PillActionButton _exportButton;
    private readonly ThemedDropdownButton _overflowButton;
    private readonly RefreshIconButton _refreshButton;

    // 窗口三键
    private readonly WindowChromeButton _minimizeButton;
    private readonly WindowChromeButton _maximizeButton;
    private readonly WindowChromeButton _closeButton;

    // 自绘弹出浮层
    private readonly DateRangePickerPopup _datePickerPopup;
    private readonly ThemedPopupMenu _toolMenu;
    private readonly ThemedPopupMenu _overflowMenu;

    private DashboardTab _activeTab = DashboardTab.Overview;
    private DateRangeSelection _dateSelection = DateRangeSelection.Today;
    private ToolSource? _selectedTool;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private bool _isRefreshing;

    private string _statusBadgeText = "同步本地日志...";
    private string _statusBadgeTooltip = "正在同步本地 AI 工具用量日志";
    private StatusBannerSeverity? _statusIssueSeverity;
    private string _codexHealthBannerText = "Codex 模型目录就绪";
    private Color? _codexAlertColor;

    private RectangleF _statusBadgeRect = RectangleF.Empty;
    private Rectangle _pulseInvalidateRect = Rectangle.Empty;
    private bool _statusBadgeHovered;
    private bool _showingStatusTip;
    private int _dividerX = -1;
    private int _dividerTop;
    private int _dividerBottom;
    private bool _overflowHasExport;
    private bool _overflowHasUnit;
    private FloatingCapsuleForm? _capsule;
    private Rectangle _occupied;
    private int _titleInset;
    private bool _layingOut;
    private int FirstRowHeight => DarkPalette.S(LogicalHeight, DeviceDpi);

    // 只让看板控件避开置顶的迷你窗，不写回悬浮窗位置和用户偏好。
    internal void ObserveCapsule()
    {
        var next = Visible ? FloatingCapsuleForm.LayoutSource : null;
        if (_capsule != next)
        {
            DetachCapsule();
            _capsule = next;
            if (next is not null)
            {
                next.LocationChanged += CapsuleLayoutChanged;
                next.SizeChanged += CapsuleLayoutChanged;
                next.VisibleChanged += CapsuleLayoutChanged;
                next.OverlayLayoutChanged += CapsuleLayoutChanged;
            }
        }
        UpdateOccupiedArea();
    }

    private void DetachCapsule()
    {
        if (_capsule is null) return;
        _capsule.LocationChanged -= CapsuleLayoutChanged;
        _capsule.SizeChanged -= CapsuleLayoutChanged;
        _capsule.VisibleChanged -= CapsuleLayoutChanged;
        _capsule.OverlayLayoutChanged -= CapsuleLayoutChanged;
        _capsule = null;
    }

    private void CapsuleLayoutChanged(object? sender, EventArgs e) => UpdateOccupiedArea();

    private Rectangle CapsuleInHeader()
    {
        if (!IsHandleCreated || !Visible || _capsule is not { IsDisposed: false, OverlaysDashboard: true })
            return Rectangle.Empty;
        var rect = RectangleToClient(_capsule.GetDesktopAnchorRect());
        return new Rectangle(0, 0, ClientSize.Width, FirstRowHeight).IntersectsWith(rect)
            ? rect : Rectangle.Empty;
    }

    internal void UpdateOccupiedArea()
    {
        if (!IsDisposed && !Disposing && _occupied != CapsuleInHeader())
            LayoutChildren();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Disposing && !IsDisposed) ObserveCapsule();
    }

    public event Action<DateRangeSelection>? DateRangeChanged;
    public event Action<ToolSource?>? ToolFilterChanged;
    public event Action? UnitToggleRequested;
    public event Action? ExportRequested;
    public event Action? RefreshRequested;
    public event Action? StatusBadgeClicked;
    public event Action? DiagnosticsRequested;
    public event Action? SettingsRequested;
    public event Action? MinimizeRequested;
    public event Action? MaximizeToggleRequested;
    public event Action? CloseRequested;
    public event Action? TitleBarDragRequested;
    public event Action? TitleBarDoubleClicked;

    public DashboardTab SelectedTab => _activeTab;
    public DateRangeSelection SelectedDateRange => _dateSelection;
    public ToolSource? SelectedToolFilter => _selectedTool;
    public bool HasOpenPopup => _datePickerPopup.IsOpen || _toolMenu.IsOpen || _overflowMenu.IsOpen;

    // 公开只读访问器，便于布局检查与回归测试核验按钮可点击区域
    public Control RangeTriggerControl => _rangeSelector;
    public Control ToolTriggerControl => _toolSelector;
    public Control UnitTriggerControl => _unitButton;
    public Control ExportTriggerControl => _exportButton;
    public Control OverflowTriggerControl => _overflowButton;
    public Control RefreshTriggerControl => _refreshButton;

    public AppHeaderBar(
        DateRangeSelection initialDateRange,
        TokenUnitMode initialUnitMode,
        ThemedToolTip sharedToolTip)
    {
        _toolTip = sharedToolTip;
        _dateSelection = initialDateRange;
        _unitMode = initialUnitMode;

        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.HeaderBg;

        _datePickerPopup = new DateRangePickerPopup();
        _toolMenu = new ThemedPopupMenu();
        _overflowMenu = new ThemedPopupMenu();

        // 1. 日期范围下拉按钮
        _rangeSelector = new ThemedDropdownButton
        {
            Icon = PillIconKind.Calendar,
            ShowChevron = true,
            MaxWidthLogical = 216
        };
        _rangeSelector.Click += (_, _) => OpenDatePickerPopup();

        // 2. 工具来源下拉按钮
        _toolSelector = new ThemedDropdownButton
        {
            Icon = PillIconKind.Filter,
            ShowChevron = true,
            MaxWidthLogical = 136
        };
        _toolSelector.Click += (_, _) => OpenToolFilterPopup();
        _toolMenu.Closed += () => _toolSelector.IsOpen = false;

        // 3. 单位切换按钮
        _unitButton = new PillActionButton
        {
            Text = GetUnitLabel(initialUnitMode),
            UseMonoFont = true
        };
        _unitButton.Click += (_, _) => UnitToggleRequested?.Invoke();
        _toolTip.SetToolTip(_unitButton, "点击切换数值单位（万/亿 ↔ K/M/B）");

        // 4. 导出报表按钮
        _exportButton = new PillActionButton
        {
            Text = "导出",
            Icon = PillIconKind.Download
        };
        _exportButton.Click += (_, _) => ExportRequested?.Invoke();
        _toolTip.SetToolTip(_exportButton, "导出本地用量报表（CSV / Excel 工作簿）");

        // 5. 窄屏溢出菜单按钮
        _overflowButton = new ThemedDropdownButton
        {
            Icon = PillIconKind.More,
            IconOnly = true,
            ShowChevron = false,
            Visible = false
        };
        _overflowButton.Click += (_, _) => OpenOverflowMenu();
        _overflowMenu.Closed += () => _overflowButton.IsOpen = false;
        _toolTip.SetToolTip(_overflowButton, "更多操作（导出、单位切换、数据源诊断）");

        // 6. 刷新按钮
        _refreshButton = new RefreshIconButton();
        _refreshButton.Click += (_, _) =>
        {
            if (_refreshButton.Enabled)
            {
                RefreshRequested?.Invoke();
            }
        };
        _toolTip.SetToolTip(_refreshButton, "立即刷新本地日志 (F5)");

        // 7. 窗口三键
        _minimizeButton = new WindowChromeButton(WindowChromeKind.Minimize);
        _minimizeButton.Click += (_, _) => MinimizeRequested?.Invoke();
        _toolTip.SetToolTip(_minimizeButton, "最小化");

        _maximizeButton = new WindowChromeButton(WindowChromeKind.Maximize);
        _maximizeButton.Click += (_, _) => MaximizeToggleRequested?.Invoke();
        _toolTip.SetToolTip(_maximizeButton, "最大化 / 还原");

        _closeButton = new WindowChromeButton(WindowChromeKind.Close);
        _closeButton.Click += (_, _) => CloseRequested?.Invoke();
        _toolTip.SetToolTip(_closeButton, "关闭面板（继续托盘常驻）");

        Controls.AddRange(
        [
            _rangeSelector,
            _toolSelector,
            _unitButton,
            _exportButton,
            _overflowButton,
            _refreshButton,
            _minimizeButton,
            _maximizeButton,
            _closeButton
        ]);

        UpdateDateButtonVisual(compact: false);
        UpdateToolButtonVisual();

        _pulseTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _pulseTimer.Tick += (_, _) =>
        {
            if (!Visible || !IsHandleCreated || _pulseInvalidateRect.IsEmpty)
            {
                return;
            }

            Form? host = FindForm();
            if (host is null || host.WindowState == FormWindowState.Minimized)
            {
                return;
            }

            _pulsePhase = (_pulsePhase + 0.24f) % (float)(Math.PI * 2.0);
            Invalidate(_pulseInvalidateRect);
        };
        _pulseTimer.Start();
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.HeaderBg;
        UpdateToolButtonVisual();
        LayoutChildren();
        Invalidate(true);
    }

    public void ClosePopups()
    {
        _datePickerPopup.Close();
        _toolMenu.Close();
        _overflowMenu.Close();
    }

    public void SetTabWithoutNotify(DashboardTab tab)
    {
        if (_activeTab != tab)
        {
            _activeTab = tab;
            ClosePopups();
            LayoutChildren();
            Invalidate();
        }
    }

    public void SetDateSelectionWithoutNotify(DateRangeSelection selection)
    {
        _dateSelection = selection;
        LayoutChildren();
        Invalidate();
    }

    public void SetToolFilterWithoutNotify(ToolSource? tool)
    {
        _selectedTool = tool;
        UpdateToolButtonVisual();
        LayoutChildren();
        Invalidate();
    }

    public void SetUnitModeWithoutNotify(TokenUnitMode mode)
    {
        _unitMode = mode;
        _unitButton.Text = GetUnitLabel(mode);
        LayoutChildren();
        _unitButton.Invalidate();
    }

    public void SetMaximizedState(bool maximized)
    {
        _maximizeButton.IsMaximized = maximized;
    }

    public void SetRefreshing(bool refreshing)
    {
        _isRefreshing = refreshing;
        _refreshButton.Enabled = !refreshing;
        _refreshButton.IsSpinning = refreshing;
        Invalidate();
    }

    public void UpdateRefreshStatus(
        string statusText,
        string refreshTooltip,
        string? statusBadgeTooltip = null,
        StatusBannerSeverity? issueSeverity = null)
    {
        _statusBadgeText = statusText;
        _statusBadgeTooltip = string.IsNullOrWhiteSpace(statusBadgeTooltip) ? refreshTooltip : statusBadgeTooltip;
        _statusIssueSeverity = issueSeverity;
        _toolTip.SetToolTip(_refreshButton, refreshTooltip);
        Invalidate();
    }

    public void SetCodexHealthBanner(string bannerText, Color? alertDotColor)
    {
        bool changed = !string.Equals(_codexHealthBannerText, bannerText, StringComparison.Ordinal)
            || _codexAlertColor != alertDotColor;
        _codexHealthBannerText = bannerText;
        _codexAlertColor = alertDotColor;
        if (changed)
        {
            Invalidate();
        }
    }

    private void OpenDatePickerPopup()
    {
        if (_datePickerPopup.IsOpen)
        {
            _datePickerPopup.Close();
            return;
        }

        _toolMenu.Close();
        _overflowMenu.Close();
        _rangeSelector.IsOpen = true;
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        _datePickerPopup.ShowBelow(
            _rangeSelector,
            _dateSelection,
            today,
            onApplied: picked =>
            {
                _dateSelection = picked;
                LayoutChildren();
                DateRangeChanged?.Invoke(picked);
            },
            onClosed: () => _rangeSelector.IsOpen = false);
    }

    private void OpenToolFilterPopup()
    {
        if (_toolMenu.IsOpen)
        {
            _toolMenu.Close();
            return;
        }

        _datePickerPopup.Close();
        _overflowMenu.Close();

        var items = new List<ThemedMenuItem>
        {
            new(
                Label: "全部工具",
                Subtitle: "合并展示本机全部 4 个 AI 编程来源",
                Icon: PillIconKind.Filter,
                IsChecked: _selectedTool is null,
                OnClick: () => SelectToolFromMenu(null)),
            ThemedMenuItem.Separator(),
            BuildToolMenuItem(ToolSource.Antigravity, "Antigravity"),
            BuildToolMenuItem(ToolSource.Codex, "Codex"),
            BuildToolMenuItem(ToolSource.Dsh, "dsh / Magpie"),
            BuildToolMenuItem(ToolSource.ClaudeCode, "Claude Code")
        };

        _toolSelector.IsOpen = true;
        _toolMenu.ShowBelow(_toolSelector, items, alignRight: true, minWidthLogical: 186);
    }

    private ThemedMenuItem BuildToolMenuItem(ToolSource tool, string label)
    {
        return new ThemedMenuItem(
            Label: label,
            DotColor: DarkPalette.GetToolColor(tool),
            IsChecked: _selectedTool == tool,
            OnClick: () => SelectToolFromMenu(tool));
    }

    private void SelectToolFromMenu(ToolSource? tool)
    {
        if (_selectedTool == tool)
        {
            return;
        }

        _selectedTool = tool;
        UpdateToolButtonVisual();
        LayoutChildren();
        ToolFilterChanged?.Invoke(tool);
    }

    private void OpenOverflowMenu()
    {
        if (_overflowMenu.IsOpen)
        {
            _overflowMenu.Close();
            return;
        }

        _datePickerPopup.Close();
        _toolMenu.Close();

        var items = new List<ThemedMenuItem>();
        if (_overflowHasExport)
        {
            items.Add(new ThemedMenuItem(
                Label: "导出报表...",
                Subtitle: "导出当前筛选范围的 CSV 或 Excel",
                Icon: PillIconKind.Download,
                OnClick: () => ExportRequested?.Invoke()));
        }

        if (_overflowHasUnit)
        {
            string unitText = _unitMode == TokenUnitMode.Chinese ? "当前：万/亿（切换至 K/M/B）" : "当前：K/M/B（切换至 万/亿）";
            items.Add(new ThemedMenuItem(
                Label: "切换数值单位",
                Subtitle: unitText,
                Icon: PillIconKind.Overview,
                OnClick: () => UnitToggleRequested?.Invoke()));
        }

        if (items.Count > 0)
        {
            items.Add(ThemedMenuItem.Separator());
        }

        items.Add(new ThemedMenuItem(
            Label: "数据源诊断...",
            Icon: PillIconKind.Diagnostics,
            OnClick: () => DiagnosticsRequested?.Invoke()));
        items.Add(new ThemedMenuItem(
            Label: "偏好设置...",
            Icon: PillIconKind.Settings,
            OnClick: () => SettingsRequested?.Invoke()));

        _overflowButton.IsOpen = true;
        _overflowMenu.ShowBelow(_overflowButton, items, alignRight: true, minWidthLogical: 204);
    }

    private void UpdateDateButtonVisual(bool compact)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        string fullLabel = _dateSelection.GetDisplayLabel(today);
        string displayLabel = compact ? _dateSelection.GetCompactLabel(today) : fullLabel;

        _rangeSelector.Text = displayLabel;
        _rangeSelector.IsActive = _dateSelection.Kind == DateRangeKind.Custom;
        _rangeSelector.MaxWidthLogical = compact ? 162 : 238;

        string tip = $"时间范围：{fullLabel}\n点击选择预设区间或自定义起止自然日";
        if (_activeTab == DashboardTab.Heatmap)
        {
            tip += "\n（热力图矩阵固定展示近 52 周，此范围用于下方 24 小时时段统计）";
        }
        _toolTip.SetToolTip(_rangeSelector, tip);
        _rangeSelector.Invalidate();
    }

    private void UpdateToolButtonVisual()
    {
        if (_selectedTool is { } tool)
        {
            string name = DarkPalette.GetToolDisplayName(tool);
            _toolSelector.Text = name;
            _toolSelector.Icon = PillIconKind.None;
            _toolSelector.LeadingDotColor = () => DarkPalette.GetToolColor(tool);
            _toolSelector.IsActive = true;
            _toolTip.SetToolTip(_toolSelector, $"当前工具筛选：{name}\n点击切换工具来源或恢复「全部工具」");
        }
        else
        {
            _toolSelector.Text = "全部工具";
            _toolSelector.Icon = PillIconKind.Filter;
            _toolSelector.LeadingDotColor = null;
            _toolSelector.IsActive = false;
            _toolTip.SetToolTip(_toolSelector, "当前工具筛选：全部工具\n点击可单独筛选 Antigravity、Codex、dsh 或 Claude Code");
        }

        _toolSelector.Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildren();
    }

    public void LayoutChildren()
    {
        if (_layingOut || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        _layingOut = true;
        try
        {
            ArrangeControls();
        }
        finally
        {
            _layingOut = false;
        }
    }

    private void ArrangeControls()
    {
        int w = ClientSize.Width;
        int h = FirstRowHeight;
        int dpi = DeviceDpi;
        int padX = DarkPalette.S(16f, dpi);
        int ctrlH = DarkPalette.S(30f, dpi);
        int ctrlY = (h - ctrlH) / 2;
        int gap = DarkPalette.S(6f, dpi);

        // 1. 最右侧：窗口三键 + 竖向分隔线 + 刷新按钮（始终固定外露）
        int winBtnS = DarkPalette.S(26f, dpi);
        int winGap = DarkPalette.S(3f, dpi);
        int winY = (h - winBtnS) / 2;

        _occupied = CapsuleInHeader();
        var exclusion = _occupied.IsEmpty ? Rectangle.Empty : Rectangle.Inflate(_occupied, gap * 2, 0);
        if (exclusion.Bottom <= ctrlY || exclusion.Top >= ctrlY + ctrlH)
            exclusion = Rectangle.Empty;
        int reserve = MeasureLeftTitleReserve(dpi, w, !exclusion.IsEmpty);
        _titleInset = !exclusion.IsEmpty && exclusion.Left < reserve ? exclusion.Right : 0;
        int curRight = w - padX;
        int chromeWidth = winBtnS * 3 + winGap * 2 + DarkPalette.S(16, dpi) + ctrlH;
        if (exclusion.Right > curRight - chromeWidth && exclusion.Left < curRight && exclusion.Left > chromeWidth)
            curRight = exclusion.Left;
        _closeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);
        curRight = _closeButton.Left - winGap;
        _maximizeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);
        curRight = _maximizeButton.Left - winGap;
        _minimizeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);

        _dividerX = _minimizeButton.Left - DarkPalette.S(8f, dpi);
        _dividerTop = ctrlY + DarkPalette.S(5f, dpi);
        _dividerBottom = ctrlY + ctrlH - DarkPalette.S(5f, dpi);
        curRight = _dividerX - DarkPalette.S(8f, dpi);

        _refreshButton.Bounds = new Rectangle(curRight - ctrlH, ctrlY, ctrlH, ctrlH);
        curRight = _refreshButton.Left - gap;

        bool isHealthTab = _activeTab == DashboardTab.ModelHealth;
        if (isHealthTab)
        {
            _rangeSelector.Visible = false;
            _toolSelector.Visible = false;
            _unitButton.Visible = false;
            _exportButton.Visible = false;
            _overflowButton.Visible = false;
            _overflowHasExport = false;
            _overflowHasUnit = false;
            if (Height != h) Height = h;
            Invalidate();
            return;
        }

        // 2. 预留左侧页面标题与最小状态区，防止筛选区在窄屏时压盖页面标题
        int minLeftReserve = reserve + _titleInset;

        bool compactDate = w < DarkPalette.S(exclusion.IsEmpty ? 880 : 1080, dpi);
        UpdateDateButtonVisual(compactDate);

        Size rangeSz = _rangeSelector.GetPreferredButtonSize(ctrlH);
        Size toolSz = _toolSelector.GetPreferredButtonSize(ctrlH);
        Size unitSz = _unitButton.GetPreferredButtonSize(ctrlH);
        int unitW = Math.Max(DarkPalette.S(54f, dpi), unitSz.Width);
        Size exportSz = _exportButton.GetPreferredButtonSize(ctrlH);
        int overflowW = ctrlH;

        int needAll = rangeSz.Width + gap + toolSz.Width + gap + unitW + gap + exportSz.Width;
        int needNoExport = rangeSz.Width + gap + toolSz.Width + gap + unitW + gap + overflowW;

        // 找到一个能容纳完整筛选组的连续区段。选较宽的一侧，尽量保留单位与导出。
        int requiredHeight = h;
        if (!exclusion.IsEmpty)
        {
            int minimum = rangeSz.Width + toolSz.Width + overflowW + 2 * gap;
            int before = Math.Min(curRight, exclusion.Left) - minLeftReserve;
            int after = curRight - Math.Max(minLeftReserve, exclusion.Right);
            if (after >= needAll || (after >= minimum && after >= before))
            {
                minLeftReserve = Math.Max(minLeftReserve, exclusion.Right);
            }
            else if (before >= minimum)
            {
                curRight = Math.Min(curRight, exclusion.Left);
            }
            else
            {
                // 窄窗中间放着悬浮窗时，给筛选器单独一行。原来的按钮和点击区域一起移动。
                minLeftReserve = padX;
                curRight = w - padX;
                ctrlY = Math.Max(h, exclusion.Bottom + gap);
                if (ctrlY > h + ctrlH)
                {
                    // 悬浮窗临时展开，第二行优先利用它两侧的空位。
                    int leftSpace = exclusion.Left - padX;
                    int rightSpace = w - padX - exclusion.Right;
                    if (Math.Max(leftSpace, rightSpace) >= minimum)
                    {
                        ctrlY = h;
                        if (leftSpace > rightSpace) curRight = exclusion.Left;
                        else minLeftReserve = exclusion.Right;
                    }
                }
                requiredHeight = ctrlY + ctrlH + DarkPalette.S(10, dpi);
            }
        }
        if (Height != requiredHeight) Height = requiredHeight;
        int availRightW = Math.Max(120, curRight - minLeftReserve);

        bool showExport;
        bool showUnit;
        bool showOverflow;

        if (needAll <= availRightW)
        {
            showExport = true;
            showUnit = true;
            showOverflow = false;
        }
        else if (needNoExport <= availRightW)
        {
            showExport = false;
            showUnit = true;
            showOverflow = true;
        }
        else
        {
            showExport = false;
            showUnit = false;
            showOverflow = true;
        }

        _overflowHasExport = !showExport;
        _overflowHasUnit = !showUnit;

        if (showOverflow)
        {
            _overflowButton.Visible = true;
            _overflowButton.Bounds = new Rectangle(curRight - overflowW, ctrlY, overflowW, ctrlH);
            curRight = _overflowButton.Left - gap;
        }
        else
        {
            _overflowButton.Visible = false;
        }

        if (showExport)
        {
            _exportButton.Visible = true;
            _exportButton.Bounds = new Rectangle(curRight - exportSz.Width, ctrlY, exportSz.Width, ctrlH);
            curRight = _exportButton.Left - gap;
        }
        else
        {
            _exportButton.Visible = false;
        }

        if (showUnit)
        {
            _unitButton.Visible = true;
            _unitButton.Bounds = new Rectangle(curRight - unitW, ctrlY, unitW, ctrlH);
            curRight = _unitButton.Left - gap;
        }
        else
        {
            _unitButton.Visible = false;
        }

        _toolSelector.Visible = true;
        int toolW = toolSz.Width;
        _toolSelector.Bounds = new Rectangle(curRight - toolW, ctrlY, toolW, ctrlH);
        curRight = _toolSelector.Left - gap;

        _rangeSelector.Visible = true;
        int maxRangeW = Math.Max(DarkPalette.S(78f, dpi), curRight - minLeftReserve);
        int rangeW = Math.Min(rangeSz.Width, maxRangeW);
        _rangeSelector.Bounds = new Rectangle(curRight - rangeW, ctrlY, rangeW, ctrlH);

        Invalidate();
    }

    private int MeasureLeftTitleReserve(int dpi, int headerWidth, bool avoidCapsule)
    {
        string title = GetTabTitle(_activeTab);
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var titleFont = DarkPalette.CreateUiPixelFont(16f, dpi, FontStyle.Bold);
        float titleW = g.MeasureString(title, titleFont, 220, StringFormat.GenericTypographic).Width;
        float padLeft = DarkPalette.Sf(18f, dpi);
        // 宽屏为状态胶囊留足空间，窄屏至少保障标题清晰完整 + 紧凑状态徽章
        float badgeMin = avoidCapsule || headerWidth < DarkPalette.S(820f, dpi)
            ? DarkPalette.Sf(38f, dpi) : DarkPalette.Sf(118f, dpi);
        return (int)Math.Ceiling(padLeft + titleW + DarkPalette.Sf(12f, dpi) + badgeMin);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        using (var bg = new SolidBrush(DarkPalette.HeaderBg))
        {
            g.FillRectangle(bg, ClientRectangle);
        }

        using (var bottomLine = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(bottomLine, 0, Height - 1, Width, Height - 1);
        }

        if (_dividerX > 0)
        {
            using var sepPen = new Pen(DarkPalette.Border, 1f);
            g.DrawLine(sepPen, _dividerX, _dividerTop, _dividerX, _dividerBottom);
        }

        // 左侧：页面标题
        float padX = DarkPalette.Sf(18f, dpi) + _titleInset;
        string title = GetTabTitle(_activeTab);
        using var titleFont = DarkPalette.CreateUiPixelFont(16f, dpi, FontStyle.Bold);
        using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        float titleW = g.MeasureString(title, titleFont, 240, StringFormat.GenericTypographic).Width;
        g.DrawString(title, titleFont, titleBrush, new RectangleF(padX, 0f, titleW + 4f, FirstRowHeight), sfL);

        // 右侧最左控件边界（防止状态胶囊与筛选器碰撞）
        int rightBlockLeft = _activeTab == DashboardTab.ModelHealth || _rangeSelector.Top >= FirstRowHeight
            ? _refreshButton.Left
            : (_rangeSelector.Visible ? _rangeSelector.Left : _refreshButton.Left);

        float curX = padX + titleW + DarkPalette.Sf(12f, dpi);
        float maxStatusRight = rightBlockLeft - DarkPalette.Sf(12f, dpi);
        if (!_occupied.IsEmpty && _occupied.Left > curX)
            maxStatusRight = Math.Min(maxStatusRight, _occupied.Left - DarkPalette.Sf(10, dpi));

        // 模型体检页：右侧展示通道与模型目录摘要胶囊
        if (_activeTab == DashboardTab.ModelHealth && !string.IsNullOrWhiteSpace(_codexHealthBannerText))
        {
            float availRight = _refreshButton.Left - DarkPalette.Sf(10f, dpi);
            float availLeft = curX + DarkPalette.Sf(10f, dpi);
            if (!_occupied.IsEmpty && _occupied.Right > availLeft && _occupied.Left < availRight)
            {
                float buffer = DarkPalette.Sf(10, dpi);
                if (availRight - _occupied.Right > _occupied.Left - availLeft)
                    availLeft = _occupied.Right + buffer;
                else
                    availRight = _occupied.Left - buffer;
            }
            float maxBannerW = Math.Max(0f, availRight - availLeft);
            if (maxBannerW >= DarkPalette.Sf(120f, dpi))
            {
                using var bFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Bold);
                using var sfNoWrap = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
                float textW = g.MeasureString(_codexHealthBannerText, bFont, PointF.Empty, sfNoWrap).Width;
                float dotD = DarkPalette.Sf(6.8f, dpi);
                float preferred = textW + dotD + DarkPalette.Sf(24f, dpi);
                float pillW = Math.Min(maxBannerW, preferred);
                float pillH = DarkPalette.Sf(28f, dpi);
                var pillRect = new RectangleF(availRight - pillW, (FirstRowHeight - pillH) * 0.5f, pillW, pillH);

                Color dotCol = _codexAlertColor ?? DarkPalette.ToolCodex;
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 1f))
                {
                    float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
                    DarkPalette.FillRoundedRect(g, bg, pillRect, r);
                    DarkPalette.DrawRoundedRect(g, bd, pillRect, r);
                }

                float dx = pillRect.X + DarkPalette.Sf(9f, dpi);
                float dy = pillRect.Y + (pillH - dotD) * 0.5f;
                using (var db = new SolidBrush(dotCol))
                {
                    g.FillEllipse(db, dx, dy, dotD, dotD);
                }

                using var fg = new SolidBrush(DarkPalette.TextSecondary);
                using var sfClip = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(
                    _codexHealthBannerText,
                    bFont,
                    fg,
                    new RectangleF(dx + dotD + DarkPalette.Sf(6f, dpi), pillRect.Y, Math.Max(20f, pillRect.Right - (dx + dotD + DarkPalette.Sf(12f, dpi))), pillH),
                    sfClip);

                maxStatusRight = Math.Min(maxStatusRight, pillRect.Left - DarkPalette.Sf(10f, dpi));
            }
        }

        // 实时速率 / 刷新状态脉冲胶囊（可点击）
        PaintStatusPulseCapsule(g, curX, maxStatusRight, dpi);
    }

    private void PaintStatusPulseCapsule(Graphics g, float leftX, float maxRightX, int dpi)
    {
        float availW = maxRightX - leftX;
        if (availW < DarkPalette.Sf(26f, dpi))
        {
            _statusBadgeRect = RectangleF.Empty;
            _pulseInvalidateRect = Rectangle.Empty;
            return;
        }

        string displayText = _isRefreshing
            ? "同步中..."
            : string.IsNullOrWhiteSpace(_statusBadgeText) ? "就绪" : _statusBadgeText;

        Color dotColor = _isRefreshing
            ? DarkPalette.Accent
            : _statusIssueSeverity switch
            {
                StatusBannerSeverity.Danger => DarkPalette.DangerRed,
                StatusBannerSeverity.Warning => DarkPalette.WarningAmber,
                _ => DarkPalette.LiveGreen
            };

        bool hasIssue = !_isRefreshing && _statusIssueSeverity.HasValue;
        bool dotOnly = availW < DarkPalette.Sf(78f, dpi);

        using var pillFont = DarkPalette.CreateUiPixelFont(12f, dpi, hasIssue ? FontStyle.Bold : FontStyle.Regular);
        float dotD = DarkPalette.Sf(6.2f, dpi);
        float pillH = DarkPalette.Sf(24f, dpi);
        float pillW;
        if (dotOnly)
        {
            pillW = DarkPalette.Sf(24f, dpi);
        }
        else
        {
            float textW = g.MeasureString(displayText, pillFont, 260, StringFormat.GenericTypographic).Width;
            pillW = Math.Min(availW, DarkPalette.Sf(18f, dpi) + dotD + DarkPalette.Sf(6f, dpi) + textW);
        }

        var rect = new RectangleF(leftX, (FirstRowHeight - pillH) * 0.5f, pillW, pillH);
        _statusBadgeRect = rect;

        Color bgFill = hasIssue
            ? DarkPalette.WithAlpha(dotColor, _statusBadgeHovered ? 42 : (DarkPalette.Current.IsLight ? 24 : 28))
            : (_statusBadgeHovered ? DarkPalette.SubtleHover : DarkPalette.SubtleBg);
        Color bdCol = hasIssue
            ? DarkPalette.WithAlpha(dotColor, _statusBadgeHovered ? 185 : 115)
            : (_statusBadgeHovered ? DarkPalette.BorderHover : DarkPalette.Border);

        float rad = DarkPalette.Current.ShowHudCorners ? DarkPalette.Sf(3f, dpi) : pillH * 0.5f;
        using (var bg = new SolidBrush(bgFill))
        using (var bd = new Pen(bdCol, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, rad);
            DarkPalette.DrawRoundedRect(g, bd, rect, rad);
        }

        // 呼吸脉冲点
        float pulse = (float)((Math.Sin(_pulsePhase) + 1.0) * 0.5);
        int dotAlpha = 150 + (int)(pulse * 105);
        float dx = dotOnly ? (rect.X + (rect.Width - dotD) * 0.5f) : (rect.X + DarkPalette.Sf(8.5f, dpi));
        float dy = rect.Y + (pillH - dotD) * 0.5f;
        float haloPad = DarkPalette.Sf(2.2f, dpi);
        float haloD = dotD + haloPad * 2f;

        _pulseInvalidateRect = Rectangle.Ceiling(new RectangleF(dx - haloPad - 2f, dy - haloPad - 2f, haloD + 4f, haloD + 4f));

        using (var halo = new SolidBrush(DarkPalette.WithAlpha(dotColor, (int)(32 + pulse * 48))))
        {
            g.FillEllipse(halo, dx - haloPad, dy - haloPad, haloD, haloD);
        }
        using (var dot = new SolidBrush(DarkPalette.WithAlpha(dotColor, dotAlpha)))
        {
            g.FillEllipse(dot, dx, dy, dotD, dotD);
        }

        if (!dotOnly)
        {
            Color textCol = hasIssue
                ? (DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : dotColor)
                : (_statusBadgeHovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
            using var tb = new SolidBrush(textCol);
            using var sfClip = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            float tx = dx + dotD + DarkPalette.Sf(6f, dpi);
            g.DrawString(displayText, pillFont, tb, new RectangleF(tx, rect.Y, Math.Max(12f, rect.Right - DarkPalette.Sf(8f, dpi) - tx), pillH), sfClip);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool overBadge = !_statusBadgeRect.IsEmpty && _statusBadgeRect.Contains(e.Location);
        if (overBadge != _statusBadgeHovered)
        {
            _statusBadgeHovered = overBadge;
            Cursor = overBadge ? Cursors.Hand : Cursors.Default;
            Invalidate(Rectangle.Inflate(Rectangle.Ceiling(_statusBadgeRect), 2, 2));
        }

        if (overBadge && !_showingStatusTip)
        {
            _showingStatusTip = true;
            _toolTip.SetToolTip(this, _statusBadgeTooltip);
        }
        else if (!overBadge && _showingStatusTip)
        {
            _showingStatusTip = false;
            _toolTip.SetToolTip(this, string.Empty);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_statusBadgeHovered || _showingStatusTip)
        {
            _statusBadgeHovered = false;
            _showingStatusTip = false;
            Cursor = Cursors.Default;
            _toolTip.SetToolTip(this, string.Empty);
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        if (!_statusBadgeRect.IsEmpty && _statusBadgeRect.Contains(e.Location))
        {
            StatusBadgeClicked?.Invoke();
            return;
        }

        if (e.Clicks >= 2)
        {
            TitleBarDoubleClicked?.Invoke();
        }
        else
        {
            TitleBarDragRequested?.Invoke();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (ScrollPerformanceHelper.TryPassthroughFormResizeHitTest(this, ref m))
        {
            return;
        }

        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pulseTimer.Stop();
            DetachCapsule();
            _pulseTimer.Dispose();
            _datePickerPopup.Dispose();
            _toolMenu.Dispose();
            _overflowMenu.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string GetTabTitle(DashboardTab tab) => tab switch
    {
        DashboardTab.Overview => "总览",
        DashboardTab.Heatmap => "热力图",
        DashboardTab.Projects => "项目与会话",
        DashboardTab.Share => "算力战绩卡",
        DashboardTab.ModelHealth => "模型体检",
        _ => "总览"
    };

    private static string GetUnitLabel(TokenUnitMode mode) =>
        mode == TokenUnitMode.Chinese ? "万/亿" : "K/M/B";
}
