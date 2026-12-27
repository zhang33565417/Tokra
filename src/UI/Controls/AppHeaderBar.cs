#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Theme;

namespace Tokra.UI.Controls;

/// <summary>
/// 原型同款无边框桌面双行顶栏：
/// 第 1 行：品牌 Logo + Tokra Pro + LOCAL 0 TELEMETRY 呼吸绿点 + 实时摘要徽章 | 5 套主题胶囊 + 迷你悬浮窗 + 窗口三键；
/// 第 2 行：4 大导航页签（总览 / 热力图 / 项目与会话 / 算力战绩卡） | 时间范围 + 工具筛选 + 单位切换 + 刷新按钮。
/// </summary>
public sealed class AppHeaderBar : Panel
{
    public const float LogicalHeight = 94f;

    private readonly ThemedToolTip _toolTip;
    private readonly System.Windows.Forms.Timer _pulseTimer;
    private float _pulsePhase;

    // 第 1 行右侧交互控件
    private readonly SegmentedPillBar<AppThemeSkin> _themeSelector;
    private readonly PillActionButton _miniHudButton;
    private readonly WindowChromeButton _minimizeButton;
    private readonly WindowChromeButton _maximizeButton;
    private readonly WindowChromeButton _closeButton;

    // 第 2 行交互控件
    private readonly SegmentedPillBar<DashboardTab> _tabSelector;
    private readonly SegmentedPillBar<TimeRangePreset> _rangeSelector;
    private readonly SegmentedPillBar<ToolFilterOption> _toolSelector;
    private readonly PillActionButton _unitButton;
    private readonly RefreshIconButton _refreshButton;

    private string _statusBadgeText = "同步本地日志...";
    private string _codexHealthBannerText = "Codex 模型目录就绪";
    private Color? _codexAlertColor;
    private bool _suppressEvents;
    private Rectangle _pulseInvalidateRect = Rectangle.Empty;
    private int _dividerX = -1;
    private int _dividerTop;
    private int _dividerBottom;

    public event Action<AppThemeSkin>? ThemeSkinChanged;
    public event Action? ToggleMiniHudRequested;
    public event Action? MinimizeRequested;
    public event Action? MaximizeToggleRequested;
    public event Action? CloseRequested;
    public event Action<DashboardTab>? TabChanged;
    public event Action<TimeRangePreset>? RangeChanged;
    public event Action<ToolSource?>? ToolFilterChanged;
    public event Action? UnitToggleRequested;
    public event Action? RefreshRequested;
    public event Action? TitleBarDragRequested;
    public event Action? TitleBarDoubleClicked;

    public DashboardTab SelectedTab => _tabSelector.SelectedValue;

    public AppHeaderBar(
        TimeRangePreset initialRange,
        TokenUnitMode initialUnitMode,
        AppThemeSkin initialSkin,
        ThemedToolTip sharedToolTip)
    {
        _toolTip = sharedToolTip;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.HeaderBg;

        // 5 套主题切换胶囊（原型 3 套主打 + 完整保留青雾/暖沙）
        var themeItems = DarkPalette.AllThemes.Select(p =>
            new SegmentItem<AppThemeSkin>(
                Value: p.Skin,
                Label: p.DisplayName,
                ShortLabel: GetShortThemeLabel(p.Skin),
                DotColor: () => p.PreviewDot,
                ToolTipText: $"切换主题：{p.FullLabel}")).ToList();

        _themeSelector = new SegmentedPillBar<AppThemeSkin>(themeItems, initialSkin, _toolTip)
        {
            FontLogicalPx = 10.9f,
            HorizontalItemPadPx = 8.5f
        };
        _themeSelector.SelectionChanged += skin =>
        {
            if (!_suppressEvents)
            {
                ThemeSkinChanged?.Invoke(skin);
            }
        };

        _miniHudButton = new PillActionButton
        {
            Text = "迷你悬浮窗",
            Icon = PillIconKind.MiniHud,
            IconColor = () => DarkPalette.CyanAccent
        };
        _miniHudButton.Click += (_, _) => ToggleMiniHudRequested?.Invoke();
        _toolTip.SetToolTip(_miniHudButton, "显示或隐藏桌面迷你悬浮胶囊");

        _minimizeButton = new WindowChromeButton(WindowChromeKind.Minimize);
        _minimizeButton.Click += (_, _) => MinimizeRequested?.Invoke();
        _toolTip.SetToolTip(_minimizeButton, "最小化");

        _maximizeButton = new WindowChromeButton(WindowChromeKind.Maximize);
        _maximizeButton.Click += (_, _) => MaximizeToggleRequested?.Invoke();
        _toolTip.SetToolTip(_maximizeButton, "最大化 / 还原");

        _closeButton = new WindowChromeButton(WindowChromeKind.Close);
        _closeButton.Click += (_, _) => CloseRequested?.Invoke();
        _toolTip.SetToolTip(_closeButton, "关闭面板（继续托盘常驻）");

        // 5 个主导航页签
        _tabSelector = new SegmentedPillBar<DashboardTab>(
            [
                new SegmentItem<DashboardTab>(DashboardTab.Overview, "总览", "总览", Icon: PillIconKind.Overview, ToolTipText: "核心指标、趋势图与模型明细 (Ctrl+1)"),
                new SegmentItem<DashboardTab>(DashboardTab.Heatmap, "热力图", "热力图", Icon: PillIconKind.Heatmap, ToolTipText: "52 周算力贡献与 24 小时高峰分布 (Ctrl+2)"),
                new SegmentItem<DashboardTab>(DashboardTab.Projects, "项目与会话", "项目", Icon: PillIconKind.Projects, ToolTipText: "工作区算力归因与活跃 Agent 会话 (Ctrl+3)"),
                new SegmentItem<DashboardTab>(DashboardTab.Share, "算力战绩卡", "战绩卡", Icon: PillIconKind.Share, ToolTipText: "生成与复制本地 AI 算力战绩卡片 (Ctrl+4)"),
                new SegmentItem<DashboardTab>(DashboardTab.ModelHealth, "模型体检", "体检", Icon: PillIconKind.ModelHealth, ToolTipText: "手动选择 GPT / Codex 模型与思考档位进行降智检测与对比 (Ctrl+5)", AlertDotColor: () => _codexAlertColor)
            ],
            DashboardTab.Overview,
            _toolTip)
        {
            FontLogicalPx = 11.4f,
            HorizontalItemPadPx = 11f
        };
        _tabSelector.SelectionChanged += tab =>
        {
            SyncTabFilterVisibility();
            if (!_suppressEvents)
            {
                TabChanged?.Invoke(tab);
            }
        };

        // 时间范围
        _rangeSelector = new SegmentedPillBar<TimeRangePreset>(
            [
                new SegmentItem<TimeRangePreset>(TimeRangePreset.Today, "今日", "今日"),
                new SegmentItem<TimeRangePreset>(TimeRangePreset.Last7Days, "7天", "7天"),
                new SegmentItem<TimeRangePreset>(TimeRangePreset.Last30Days, "30天", "30天"),
                new SegmentItem<TimeRangePreset>(TimeRangePreset.AllTime, "全部", "全部")
            ],
            initialRange,
            _toolTip)
        {
            FontLogicalPx = 11f,
            HorizontalItemPadPx = 9f
        };
        _rangeSelector.SelectionChanged += range =>
        {
            if (!_suppressEvents)
            {
                RangeChanged?.Invoke(range);
            }
        };

        // 工具筛选
        _toolSelector = new SegmentedPillBar<ToolFilterOption>(
            [
                new SegmentItem<ToolFilterOption>(ToolFilterOption.All, "全部", "全部"),
                new SegmentItem<ToolFilterOption>(ToolFilterOption.Antigravity, "AGY", "AGY", () => DarkPalette.ToolAntigravity, ToolTipText: "仅查看 Antigravity"),
                new SegmentItem<ToolFilterOption>(ToolFilterOption.Codex, "Codex", "CDX", () => DarkPalette.ToolCodex, ToolTipText: "仅查看 Codex"),
                new SegmentItem<ToolFilterOption>(ToolFilterOption.Dsh, "DSH", "DSH", () => DarkPalette.ToolDsh, ToolTipText: "仅查看 DSH / Magpie"),
                new SegmentItem<ToolFilterOption>(ToolFilterOption.ClaudeCode, "Claude", "CLD", () => DarkPalette.ToolClaudeCode, ToolTipText: "仅查看 Claude Code")
            ],
            ToolFilterOption.All,
            _toolTip)
        {
            FontLogicalPx = 11f,
            HorizontalItemPadPx = 8.5f
        };
        _toolSelector.SelectionChanged += opt =>
        {
            if (_suppressEvents)
            {
                return;
            }

            ToolSource? tool = opt switch
            {
                ToolFilterOption.Antigravity => ToolSource.Antigravity,
                ToolFilterOption.Codex => ToolSource.Codex,
                ToolFilterOption.Dsh => ToolSource.Dsh,
                ToolFilterOption.ClaudeCode => ToolSource.ClaudeCode,
                _ => null
            };
            ToolFilterChanged?.Invoke(tool);
        };

        _unitButton = new PillActionButton
        {
            Text = GetUnitLabel(initialUnitMode),
            UseMonoFont = true
        };
        _unitButton.Click += (_, _) => UnitToggleRequested?.Invoke();
        _toolTip.SetToolTip(_unitButton, "点击切换数值单位（万/亿 ↔ K/M/B）");

        _refreshButton = new RefreshIconButton();
        _refreshButton.Click += (_, _) =>
        {
            if (_refreshButton.Enabled)
            {
                RefreshRequested?.Invoke();
            }
        };
        _toolTip.SetToolTip(_refreshButton, "立即刷新本地日志 (F5)");

        Controls.AddRange(
        [
            _themeSelector,
            _miniHudButton,
            _minimizeButton,
            _maximizeButton,
            _closeButton,
            _tabSelector,
            _rangeSelector,
            _toolSelector,
            _unitButton,
            _refreshButton
        ]);

        // 柔和呼吸绿点计时器（仅在主窗口未最小化且呼吸点可见时精确重绘绿点局部区域）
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
        _suppressEvents = true;
        try
        {
            _themeSelector.SelectedValue = DarkPalette.CurrentSkin;
        }
        finally
        {
            _suppressEvents = false;
        }

        LayoutChildren();
        Invalidate(true);
    }

    public void SetRangeWithoutNotify(TimeRangePreset range)
    {
        _suppressEvents = true;
        try
        {
            _rangeSelector.SelectedValue = range;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void SetTabWithoutNotify(DashboardTab tab)
    {
        _suppressEvents = true;
        try
        {
            _tabSelector.SelectedValue = tab;
        }
        finally
        {
            _suppressEvents = false;
        }

        SyncTabFilterVisibility();
    }

    public void SetCodexHealthBanner(string bannerText, Color? alertDotColor)
    {
        bool changed = !string.Equals(_codexHealthBannerText, bannerText, StringComparison.Ordinal)
            || _codexAlertColor != alertDotColor;
        _codexHealthBannerText = bannerText;
        _codexAlertColor = alertDotColor;
        if (changed)
        {
            LayoutChildren();
            _tabSelector.Invalidate();
            Invalidate();
        }
    }

    private void SyncTabFilterVisibility()
    {
        bool isHealthTab = _tabSelector.SelectedValue == DashboardTab.ModelHealth;
        bool showStatsFilters = !isHealthTab;
        if (_rangeSelector.Visible != showStatsFilters) _rangeSelector.Visible = showStatsFilters;
        if (_toolSelector.Visible != showStatsFilters) _toolSelector.Visible = showStatsFilters;
        if (_unitButton.Visible != showStatsFilters) _unitButton.Visible = showStatsFilters;
        LayoutChildren();
        Invalidate();
    }

    public void SetUnitModeWithoutNotify(TokenUnitMode mode)
    {
        _unitButton.Text = GetUnitLabel(mode);
        LayoutChildren();
        _unitButton.Invalidate();
    }

    public void SetMiniHudActive(bool visible)
    {
        _miniHudButton.IsActive = visible;
    }

    public void SetMaximizedState(bool maximized)
    {
        _maximizeButton.IsMaximized = maximized;
    }

    public void SetRefreshing(bool refreshing)
    {
        _refreshButton.Enabled = !refreshing;
        _refreshButton.IsSpinning = refreshing;
    }

    public void UpdateRefreshStatus(string statusText, string refreshTooltip)
    {
        _statusBadgeText = statusText;
        _toolTip.SetToolTip(_refreshButton, refreshTooltip);
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildren();
    }

    public void LayoutChildren()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        int dpi = DeviceDpi;
        int padX = DarkPalette.S(20f, dpi);
        int row1Top = DarkPalette.S(10f, dpi);
        int ctrlH1 = DarkPalette.S(28f, dpi);
        int gap = DarkPalette.S(8f, dpi);

        // ===== 第 1 行右侧：窗口三键 | 分隔线 | 迷你悬浮窗 | 5 套主题胶囊 =====
        int winBtnS = DarkPalette.S(26f, dpi);
        int winGap = DarkPalette.S(3f, dpi);
        int winY = row1Top + (ctrlH1 - winBtnS) / 2;

        int curRight = w - padX;
        _closeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);
        curRight = _closeButton.Left - winGap;
        _maximizeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);
        curRight = _maximizeButton.Left - winGap;
        _minimizeButton.Bounds = new Rectangle(curRight - winBtnS, winY, winBtnS, winBtnS);

        // 分隔线位置
        _dividerX = _minimizeButton.Left - DarkPalette.S(8f, dpi);
        _dividerTop = row1Top + DarkPalette.S(5f, dpi);
        _dividerBottom = row1Top + ctrlH1 - DarkPalette.S(5f, dpi);
        curRight = _dividerX - DarkPalette.S(8f, dpi);

        // 迷你悬浮窗按钮（极窄屏自动隐藏文字只留图标）
        bool compactRow1 = w < DarkPalette.S(980f, dpi);
        _miniHudButton.Text = compactRow1 ? "悬浮窗" : "迷你悬浮窗";
        Size hudSize = _miniHudButton.GetPreferredButtonSize(ctrlH1);
        _miniHudButton.Bounds = new Rectangle(curRight - hudSize.Width, row1Top, hudSize.Width, ctrlH1);
        curRight = _miniHudButton.Left - gap;

        // 5 套主题胶囊（根据窗口宽度自适应全名 / 短名 / 色点折叠）
        if (w >= DarkPalette.S(1160f, dpi))
        {
            _themeSelector.Density = PillDisplayDensity.Full;
        }
        else if (w >= DarkPalette.S(930f, dpi))
        {
            _themeSelector.Density = PillDisplayDensity.Short;
        }
        else
        {
            _themeSelector.Density = PillDisplayDensity.CompactDots;
        }

        Size themeSize = _themeSelector.GetPreferredBarSize(ctrlH1);
        int themeMinLeft = padX + DarkPalette.S(210f, dpi);
        int themeX = Math.Max(themeMinLeft, curRight - themeSize.Width);
        _themeSelector.Bounds = new Rectangle(themeX, row1Top, Math.Max(40, curRight - themeX), ctrlH1);

        // ===== 第 2 行：左侧 5 导航页签 | 右侧时间范围 + 工具筛选 + 单位 + 刷新（体检页自动切换轻量状态胶囊） =====
        int row2Top = DarkPalette.S(50f, dpi);
        int ctrlH2 = DarkPalette.S(32f, dpi);
        bool isHealthTab = _tabSelector.SelectedValue == DashboardTab.ModelHealth;
        bool compactRow2 = w < DarkPalette.S(1050f, dpi);

        _tabSelector.Density = compactRow2 ? PillDisplayDensity.Short : PillDisplayDensity.Full;
        _tabSelector.HorizontalItemPadPx = compactRow2 ? 8.2f : 10.6f;
        Size tabSize = _tabSelector.GetPreferredBarSize(ctrlH2);
        _tabSelector.Bounds = new Rectangle(padX, row2Top, tabSize.Width, ctrlH2);

        int r2Right = w - padX;
        int refreshS = ctrlH2;
        _refreshButton.Bounds = new Rectangle(r2Right - refreshS, row2Top, refreshS, ctrlH2);
        r2Right = _refreshButton.Left - DarkPalette.S(6f, dpi);

        if (!isHealthTab)
        {
            Size unitSize = _unitButton.GetPreferredButtonSize(ctrlH2);
            int unitW = Math.Max(DarkPalette.S(54f, dpi), unitSize.Width);
            _unitButton.Bounds = new Rectangle(r2Right - unitW, row2Top, unitW, ctrlH2);
            r2Right = _unitButton.Left - DarkPalette.S(6f, dpi);

            _toolSelector.Density = compactRow2 ? PillDisplayDensity.Short : PillDisplayDensity.Full;
            _toolSelector.HorizontalItemPadPx = compactRow2 ? 6.8f : 8.2f;
            Size toolSize = _toolSelector.GetPreferredBarSize(ctrlH2);
            _toolSelector.Bounds = new Rectangle(r2Right - toolSize.Width, row2Top, toolSize.Width, ctrlH2);
            r2Right = _toolSelector.Left - DarkPalette.S(6f, dpi);

            _rangeSelector.Density = compactRow2 ? PillDisplayDensity.Short : PillDisplayDensity.Full;
            _rangeSelector.HorizontalItemPadPx = compactRow2 ? 7.2f : 8.8f;
            Size rangeSize = _rangeSelector.GetPreferredBarSize(ctrlH2);
            int rangeX = Math.Max(_tabSelector.Right + DarkPalette.S(8f, dpi), r2Right - rangeSize.Width);
            _rangeSelector.Bounds = new Rectangle(rangeX, row2Top, Math.Max(60, r2Right - rangeX), ctrlH2);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        // 顶栏底色与底部细腻分隔线
        using (var bg = new SolidBrush(DarkPalette.HeaderBg))
        {
            g.FillRectangle(bg, ClientRectangle);
        }

        using (var bottomLine = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(bottomLine, 0, Height - 1, Width, Height - 1);
        }

        // 右上窗口控制键左侧竖线
        if (_dividerX > 0)
        {
            using var sepPen = new Pen(DarkPalette.Border, 1f);
            g.DrawLine(sepPen, _dividerX, _dividerTop, _dividerX, _dividerBottom);
        }

        // ===== 第 1 行左侧品牌区 =====
        float padX = DarkPalette.Sf(20f, dpi);
        float row1Y = DarkPalette.Sf(10f, dpi);
        float ctrlH = DarkPalette.Sf(28f, dpi);
        float maxBrandRight = _themeSelector.Left - DarkPalette.Sf(12f, dpi);

        // 1. 渐变圆角 Logo
        float logoS = DarkPalette.Sf(28f, dpi);
        var logoRect = new RectangleF(padX, row1Y + (ctrlH - logoS) * 0.5f, logoS, logoS);
        DarkPalette.PaintAppLogo(g, logoRect, dpi);

        float curX = logoRect.Right + DarkPalette.Sf(10f, dpi);

        // 2. 品牌名 Tokra
        using var brandFont = DarkPalette.CreateUiPixelFont(14.8f, dpi, FontStyle.Bold);
        using var brandBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        const string brandText = "Tokra";
        float brandW = g.MeasureString(brandText, brandFont, 240, StringFormat.GenericTypographic).Width;
        g.DrawString(brandText, brandFont, brandBrush, new RectangleF(curX, row1Y, brandW + 4f, ctrlH), sfL);
        curX += brandW + DarkPalette.Sf(6f, dpi);

        // 3. Pro 蓝色徽章
        using var proFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
        float proW = g.MeasureString("Pro", proFont, 80, StringFormat.GenericTypographic).Width + DarkPalette.Sf(11f, dpi);
        float proH = DarkPalette.Sf(18f, dpi);
        var proRect = new RectangleF(curX, row1Y + (ctrlH - proH) * 0.5f, proW, proH);
        using (var proBg = new SolidBrush(DarkPalette.PillActiveBg))
        using (var proFg = new SolidBrush(DarkPalette.PillActiveText))
        using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            DarkPalette.FillRoundedRect(g, proBg, proRect, DarkPalette.Sf(4.5f, dpi));
            g.DrawString("Pro", proFont, proFg, proRect, sfC);
        }
        curX = proRect.Right + DarkPalette.Sf(10f, dpi);

        // 4. LOCAL · 0 TELEMETRY 呼吸绿点胶囊（空间足够时显示）
        const string localText = "LOCAL · 0 TELEMETRY";
        using var pillFont = DarkPalette.CreateUiPixelFont(9.7f, dpi, FontStyle.Bold);
        float localTextW = g.MeasureString(localText, pillFont, 240, StringFormat.GenericTypographic).Width;
        float dotD = DarkPalette.Sf(6f, dpi);
        float localPillW = DarkPalette.Sf(20f, dpi) + dotD + localTextW;
        if (curX + localPillW <= maxBrandRight)
        {
            float pillH = DarkPalette.Sf(21f, dpi);
            var localRect = new RectangleF(curX, row1Y + (ctrlH - pillH) * 0.5f, localPillW, pillH);
            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var bd = new Pen(DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, localRect, pillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, bd, localRect, pillH * 0.5f);
            }

            float pulse = (float)((Math.Sin(_pulsePhase) + 1.0) * 0.5);
            int alpha = 135 + (int)(pulse * 120);
            float dx = localRect.X + DarkPalette.Sf(8f, dpi);
            float dy = localRect.Y + (pillH - dotD) * 0.5f;
            float haloPad = DarkPalette.Sf(2f, dpi);
            float hD = dotD + haloPad * 2f;
            _pulseInvalidateRect = Rectangle.Ceiling(new RectangleF(
                dx - haloPad - 2f,
                dy - haloPad - 2f,
                hD + 4f,
                hD + 4f));
            using (var halo = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.LiveGreen, (int)(35 + pulse * 45))))
            {
                g.FillEllipse(halo, dx - haloPad, dy - haloPad, hD, hD);
            }
            using (var dot = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.LiveGreen, alpha)))
            {
                g.FillEllipse(dot, dx, dy, dotD, dotD);
            }

            using var localBrush = new SolidBrush(DarkPalette.LiveGreen);
            g.DrawString(localText, pillFont, localBrush, new RectangleF(dx + dotD + DarkPalette.Sf(5.5f, dpi), localRect.Y, localTextW + 4f, pillH), sfL);
            curX = localRect.Right + DarkPalette.Sf(8f, dpi);
        }
        else
        {
            _pulseInvalidateRect = Rectangle.Empty;
        }

        // 5. 实时速率/本地状态琥珀徽章（空间足够时显示）
        if (!string.IsNullOrWhiteSpace(_statusBadgeText))
        {
            string badgeStr = "⚡  " + _statusBadgeText;
            using var statusFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
            float stW = g.MeasureString(badgeStr, statusFont, 260, StringFormat.GenericTypographic).Width + DarkPalette.Sf(18f, dpi);
            if (curX + stW <= maxBrandRight)
            {
                float pillH = DarkPalette.Sf(21f, dpi);
                var stRect = new RectangleF(curX, row1Y + (ctrlH - pillH) * 0.5f, stW, pillH);
                Color amber = DarkPalette.WarningAmber;
                using var bg = new SolidBrush(DarkPalette.WithAlpha(amber, DarkPalette.Current.IsLight ? 24 : 28));
                using var bd = new Pen(DarkPalette.WithAlpha(amber, DarkPalette.Current.IsLight ? 85 : 75), 1f);
                using var fg = new SolidBrush(amber);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                DarkPalette.FillRoundedRect(g, bg, stRect, pillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, bd, stRect, pillH * 0.5f);
                g.DrawString(badgeStr, statusFont, fg, stRect, sfC);
            }
        }

        // ===== 第 2 行右侧（仅在「模型体检」页签时绘制专属环境摘要胶囊） =====
        if (_tabSelector.SelectedValue == DashboardTab.ModelHealth && !string.IsNullOrWhiteSpace(_codexHealthBannerText))
        {
            float row2Y = DarkPalette.Sf(50f, dpi);
            float ctrlH2 = DarkPalette.Sf(32f, dpi);
            float availLeft = _tabSelector.Right + DarkPalette.Sf(12f, dpi);
            float availRight = _refreshButton.Left - DarkPalette.Sf(8f, dpi);
            float availW = availRight - availLeft;
            if (availW >= DarkPalette.Sf(110f, dpi))
            {
                using var bFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
                using var sfNoWrap = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
                float textW = g.MeasureString(_codexHealthBannerText, bFont, PointF.Empty, sfNoWrap).Width;
                float bannerDotD = DarkPalette.Sf(6.5f, dpi);
                float pillW = Math.Min(availW, textW + bannerDotD + DarkPalette.Sf(24f, dpi));
                float pillH = DarkPalette.Sf(26f, dpi);
                var pillRect = new RectangleF(availRight - pillW, row2Y + (ctrlH2 - pillH) * 0.5f, pillW, pillH);

                Color dotCol = _codexAlertColor ?? DarkPalette.ToolCodex;
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, pillRect, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, pillRect, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                }

                float dx = pillRect.X + DarkPalette.Sf(9f, dpi);
                float dy = pillRect.Y + (pillH - bannerDotD) * 0.5f;
                using (var db = new SolidBrush(dotCol))
                {
                    g.FillEllipse(db, dx, dy, bannerDotD, bannerDotD);
                }

                using var fg = new SolidBrush(DarkPalette.TextSecondary);
                using var sfClip = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(_codexHealthBannerText, bFont, fg, new RectangleF(dx + bannerDotD + DarkPalette.Sf(6f, dpi), pillRect.Y, Math.Max(20f, pillRect.Right - (dx + bannerDotD + DarkPalette.Sf(12f, dpi))), pillH), sfClip);
            }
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

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            if (e.Clicks >= 2)
            {
                TitleBarDoubleClicked?.Invoke();
            }
            else
            {
                TitleBarDragRequested?.Invoke();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pulseTimer.Stop();
            _pulseTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string GetShortThemeLabel(AppThemeSkin skin) => skin switch
    {
        AppThemeSkin.Obsidian => "曜石",
        AppThemeSkin.Terminal => "终端",
        AppThemeSkin.Paper => "晨纸",
        AppThemeSkin.SlateMist => "青雾",
        AppThemeSkin.WarmSand => "暖沙",
        _ => skin.ToString()
    };

    private static string GetUnitLabel(TokenUnitMode mode) =>
        mode == TokenUnitMode.Chinese ? "万/亿" : "K/M/B";

    private enum ToolFilterOption
    {
        All,
        Antigravity,
        Codex,
        Dsh,
        ClaudeCode
    }
}
