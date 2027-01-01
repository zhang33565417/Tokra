#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Theme;

namespace Tokra.UI.Controls;

/// <summary>窄窗用图标导航，完整名称和快捷键由悬浮提示提供。</summary>
public sealed class AppSidebarNav : Panel
{
    public const float ExpandedLogicalWidth = 168f;
    public const float CollapsedLogicalWidth = 60f;
    public const float AutoCollapseBreakpointLogicalWidth = 960f;
    public const float BrandHeaderLogicalHeight = AppHeaderBar.LogicalHeight;

    private sealed record NavEntry(
        DashboardTab Tab,
        string Label,
        string ShortcutHint,
        PillIconKind Icon,
        string ToolTipBody);

    private static readonly NavEntry[] NavEntries =
    [
        new(DashboardTab.Overview, "总览", "Ctrl+1", PillIconKind.Overview, "核心指标、趋势图与模型消耗明细"),
        new(DashboardTab.Heatmap, "热力图", "Ctrl+2", PillIconKind.Heatmap, "52 周全局活跃矩阵与 24 小时高峰分布"),
        new(DashboardTab.Projects, "项目与会话", "Ctrl+3", PillIconKind.Projects, "工作区算力归因、每日趋势与活跃 Agent 会话"),
        new(DashboardTab.Share, "算力战绩卡", "Ctrl+4", PillIconKind.Share, "生成、复制与导出本地 AI 算力战绩海报"),
        new(DashboardTab.ModelHealth, "模型体检", "Ctrl+5", PillIconKind.ModelHealth, "Codex / GPT 模型降智被动雷达与手动微探针体检")
    ];

    private readonly ThemedToolTip _toolTip;
    private readonly ThemedPopupMenu _themeMenu;

    private DashboardTab _selectedTab = DashboardTab.Overview;
    private bool _isCollapsed;
    private bool _miniHudActive;
    private Color? _codexAlertColor;
    private string? _codexAlertHint;
    private bool _settingsHasAlert;
    private string? _settingsAlertHint;

    private RectangleF _brandRect;
    private readonly RectangleF[] _navRects = new RectangleF[NavEntries.Length];
    private RectangleF _miniHudRect;
    private RectangleF _themeRect;
    private RectangleF _settingsRect;

    private int _hoveredZone = -1; // 0..4 nav, 100 miniHud, 101 theme, 102 settings
    private int _lastTipZone = -99;
    private bool _themeMenuOpen;

    public event Action<DashboardTab>? TabChanged;
    public event Action? ToggleMiniHudRequested;
    public event Action<AppThemeSkin>? ThemeSkinChanged;
    public event Action? SettingsRequested;
    public event Action? TitleBarDragRequested;
    public event Action? TitleBarDoubleClicked;

    public DashboardTab SelectedTab => _selectedTab;
    public bool IsCollapsed => _isCollapsed;
    public bool HasOpenPopup => _themeMenu.IsOpen;

    public AppSidebarNav(ThemedToolTip sharedToolTip)
    {
        _toolTip = sharedToolTip;
        _themeMenu = new ThemedPopupMenu();
        _themeMenu.Closed += () =>
        {
            _themeMenuOpen = false;
            Invalidate();
        };

        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.SidebarBg;
        Width = DarkPalette.S(ExpandedLogicalWidth, DeviceDpi);
    }

    public int UpdateResponsiveWidth(int hostClientWidth)
    {
        int dpi = DeviceDpi;
        bool shouldCollapse = hostClientWidth < DarkPalette.S(AutoCollapseBreakpointLogicalWidth, dpi);
        int targetW = DarkPalette.S(shouldCollapse ? CollapsedLogicalWidth : ExpandedLogicalWidth, dpi);

        if (_isCollapsed != shouldCollapse || Width != targetW)
        {
            _isCollapsed = shouldCollapse;
            Width = targetW;
            ComputeLayout();
            Invalidate();
        }

        return targetW;
    }

    public void SetTabWithoutNotify(DashboardTab tab)
    {
        if (_selectedTab != tab)
        {
            _selectedTab = tab;
            Invalidate();
        }
    }

    public void SetMiniHudActive(bool active)
    {
        if (_miniHudActive != active)
        {
            _miniHudActive = active;
            Invalidate();
        }
    }

    public void SetCodexAlert(Color? alertColor, string? hint = null)
    {
        if (_codexAlertColor != alertColor || !string.Equals(_codexAlertHint, hint, StringComparison.Ordinal))
        {
            _codexAlertColor = alertColor;
            _codexAlertHint = hint;
            Invalidate();
        }
    }

    public void SetSettingsAlert(bool hasAlert, string? hint = null)
    {
        if (_settingsHasAlert != hasAlert || !string.Equals(_settingsAlertHint, hint, StringComparison.Ordinal))
        {
            _settingsHasAlert = hasAlert;
            _settingsAlertHint = hint;
            Invalidate();
        }
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.SidebarBg;
        ComputeLayout();
        Invalidate();
    }

    public void ClosePopups()
    {
        _themeMenu.Close();
    }

    public Rectangle GetNavItemBounds(DashboardTab tab)
    {
        for (int i = 0; i < NavEntries.Length; i++)
        {
            if (NavEntries[i].Tab == tab)
            {
                return Rectangle.Round(_navRects[i]);
            }
        }

        return Rectangle.Empty;
    }

    public Rectangle GetSettingsItemBounds() => Rectangle.Round(_settingsRect);
    public Rectangle GetThemeItemBounds() => Rectangle.Round(_themeRect);
    public Rectangle GetMiniHudItemBounds() => Rectangle.Round(_miniHudRect);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ComputeLayout();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ComputeLayout();
        Invalidate();
    }

    private void ComputeLayout()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        int dpi = DeviceDpi;
        float brandH = DarkPalette.Sf(BrandHeaderLogicalHeight, dpi);
        _brandRect = new RectangleF(0f, 0f, w - 1f, brandH);

        float padX = DarkPalette.Sf(_isCollapsed ? 9f : 10f, dpi);
        float itemW = Math.Max(20f, w - 1f - padX * 2f);
        float itemH = DarkPalette.Sf(38f, dpi);
        float itemGap = DarkPalette.Sf(4f, dpi);

        // 底部实用工具区（从下往上排布：设置 -> 主题 -> 悬浮窗）
        float footItemH = DarkPalette.Sf(36f, dpi);
        float footGap = DarkPalette.Sf(4f, dpi);
        float bottomPad = DarkPalette.Sf(12f, dpi);

        float settingsY = h - bottomPad - footItemH;
        float themeY = settingsY - footGap - footItemH;
        float miniHudY = themeY - footGap - footItemH;

        _settingsRect = new RectangleF(padX, settingsY, itemW, footItemH);
        _themeRect = new RectangleF(padX, themeY, itemW, footItemH);
        _miniHudRect = new RectangleF(padX, miniHudY, itemW, footItemH);

        // 中部导航区
        float navStartY = brandH + DarkPalette.Sf(12f, dpi);
        float maxNavBottom = miniHudY - DarkPalette.Sf(14f, dpi);
        float neededNavH = NavEntries.Length * itemH + (NavEntries.Length - 1) * itemGap;
        if (navStartY + neededNavH > maxNavBottom && maxNavBottom > navStartY + 120f)
        {
            itemH = Math.Max(DarkPalette.Sf(30f, dpi), (maxNavBottom - navStartY - (NavEntries.Length - 1) * itemGap) / NavEntries.Length);
        }

        float curY = navStartY;
        for (int i = 0; i < NavEntries.Length; i++)
        {
            _navRects[i] = new RectangleF(padX, curY, itemW, itemH);
            curY += itemH + itemGap;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        using (var bg = new SolidBrush(DarkPalette.SidebarBg))
        {
            g.FillRectangle(bg, ClientRectangle);
        }

        // 右侧全高精致分隔线
        using (var rightBorder = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(rightBorder, Width - 1, 0, Width - 1, Height);
        }

        // 顶部品牌区底部分隔线（与右侧 AppHeaderBar 54px 底边严格同色无缝衔接）
        using (var headLine = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(headLine, 0, _brandRect.Bottom - 1f, Width - 1, _brandRect.Bottom - 1f);
        }

        PaintBrandHeader(g, dpi);
        PaintNavSection(g, dpi);
        PaintFooterSection(g, dpi);
    }

    private void PaintBrandHeader(Graphics g, int dpi)
    {
        float logoS = DarkPalette.Sf(28f, dpi);
        float logoY = _brandRect.Y + (_brandRect.Height - logoS) * 0.5f;

        if (_isCollapsed)
        {
            var logoRect = new RectangleF((_brandRect.Width - logoS) * 0.5f, logoY, logoS, logoS);
            DarkPalette.PaintAppLogo(g, logoRect, dpi);
            return;
        }

        float padX = DarkPalette.Sf(14f, dpi);
        var wideLogoRect = new RectangleF(padX, logoY, logoS, logoS);
        DarkPalette.PaintAppLogo(g, wideLogoRect, dpi);

        float curX = wideLogoRect.Right + DarkPalette.Sf(9f, dpi);
        using var brandFont = DarkPalette.CreateUiPixelFont(14.8f, dpi, FontStyle.Bold);
        using var brandBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        const string brandText = "Tokra";
        float brandW = g.MeasureString(brandText, brandFont, 120, StringFormat.GenericTypographic).Width;
        g.DrawString(brandText, brandFont, brandBrush, new RectangleF(curX, _brandRect.Y, brandW + 4f, _brandRect.Height), sfL);
        curX += brandW + DarkPalette.Sf(6f, dpi);

        using var proFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Bold);
        float proW = g.MeasureString("Pro", proFont, 60, StringFormat.GenericTypographic).Width + DarkPalette.Sf(10f, dpi);
        float proH = DarkPalette.Sf(17f, dpi);
        var proRect = new RectangleF(curX, _brandRect.Y + (_brandRect.Height - proH) * 0.5f, proW, proH);
        using var proBg = new SolidBrush(DarkPalette.PillActiveBg);
        using var proBd = new Pen(DarkPalette.PillActiveBorder, 0.9f);
        using var proFg = new SolidBrush(DarkPalette.PillActiveText);
        using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        float proR = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 2.5f : 5f, dpi);
        DarkPalette.FillRoundedRect(g, proBg, proRect, proR);
        DarkPalette.DrawRoundedRect(g, proBd, proRect, proR);
        g.DrawString("Pro", proFont, proFg, proRect, sfC);
    }

    private void PaintNavSection(Graphics g, int dpi)
    {
        using var labelFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
        using var labelBold = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        float itemRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 3f : DarkPalette.ControlRadius, dpi);
        float iconS = DarkPalette.Sf(14f, dpi);

        for (int i = 0; i < NavEntries.Length; i++)
        {
            NavEntry entry = NavEntries[i];
            RectangleF rect = _navRects[i];
            bool selected = entry.Tab == _selectedTab;
            bool hovered = _hoveredZone == i;
            Color? badgeCol = entry.Tab == DashboardTab.ModelHealth ? _codexAlertColor : null;

            if (selected)
            {
                using var bg = new SolidBrush(DarkPalette.SidebarActiveBg);
                using var bd = new Pen(DarkPalette.WithAlpha(DarkPalette.PillActiveBorder, DarkPalette.Current.IsLight ? 210 : 175), 1f);
                DarkPalette.FillRoundedRect(g, bg, rect, itemRad);
                DarkPalette.DrawRoundedRect(g, bd, rect, itemRad);

                // 左侧 3px 主题色激活指示条
                float indW = DarkPalette.Sf(3f, dpi);
                float indH = rect.Height * 0.52f;
                var indRect = new RectangleF(rect.X + DarkPalette.Sf(2f, dpi), rect.Y + (rect.Height - indH) * 0.5f, indW, indH);
                using var indBrush = new SolidBrush(DarkPalette.Accent);
                DarkPalette.FillRoundedRect(g, indBrush, indRect, indW * 0.5f);
            }
            else if (hovered)
            {
                using var bg = new SolidBrush(DarkPalette.SidebarHoverBg);
                DarkPalette.FillRoundedRect(g, bg, rect, itemRad);
            }

            Color fg = selected
                ? DarkPalette.PillActiveText
                : hovered
                    ? DarkPalette.TextPrimary
                    : DarkPalette.TextSecondary;

            if (_isCollapsed)
            {
                var iconRect = new RectangleF(rect.X + (rect.Width - iconS) * 0.5f, rect.Y + (rect.Height - iconS) * 0.5f, iconS, iconS);
                PillIconRenderer.DrawIcon(g, entry.Icon, iconRect, fg, dpi);

                if (badgeCol.HasValue)
                {
                    PaintCornerAlertBadge(g, iconRect.Right - DarkPalette.Sf(1f, dpi), iconRect.Top - DarkPalette.Sf(2f, dpi), badgeCol.Value, dpi);
                }
            }
            else
            {
                float ix = rect.X + DarkPalette.Sf(12f, dpi);
                var iconRect = new RectangleF(ix, rect.Y + (rect.Height - iconS) * 0.5f, iconS, iconS);
                PillIconRenderer.DrawIcon(g, entry.Icon, iconRect, fg, dpi);

                float rightLimit = rect.Right - DarkPalette.Sf(10f, dpi);

                if (badgeCol.HasValue)
                {
                    float dotD = DarkPalette.Sf(6.6f, dpi);
                    float dx = rightLimit - dotD;
                    float dy = rect.Y + (rect.Height - dotD) * 0.5f;
                    float halo = dotD + DarkPalette.Sf(4f, dpi);
                    using (var hb = new SolidBrush(DarkPalette.WithAlpha(badgeCol.Value, 65)))
                    {
                        g.FillEllipse(hb, dx - DarkPalette.Sf(2f, dpi), dy - DarkPalette.Sf(2f, dpi), halo, halo);
                    }
                    using (var db = new SolidBrush(badgeCol.Value))
                    {
                        g.FillEllipse(db, dx, dy, dotD, dotD);
                    }
                    rightLimit = dx - DarkPalette.Sf(6f, dpi);
                }

                float tx = iconRect.Right + DarkPalette.Sf(10f, dpi);
                using var tb = new SolidBrush(fg);
                g.DrawString(entry.Label, selected ? labelBold : labelFont, tb, new RectangleF(tx, rect.Y, Math.Max(20f, rightLimit - tx), rect.Height), sfL);
            }
        }
    }

    private void PaintFooterSection(Graphics g, int dpi)
    {
        float sepY = _miniHudRect.Top - DarkPalette.Sf(9f, dpi);
        using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
        {
            g.DrawLine(sepPen, DarkPalette.Sf(10f, dpi), sepY, Width - DarkPalette.Sf(11f, dpi), sepY);
        }

        using var textFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
        using var textBold = DarkPalette.CreateUiPixelFont(11.0f, dpi, FontStyle.Bold);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };

        float itemRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 3f : DarkPalette.ControlRadius, dpi);
        float iconS = DarkPalette.Sf(13.5f, dpi);

        // 1. 悬浮窗开关行
        bool hudHover = _hoveredZone == 100;
        if (hudHover)
        {
            using var bg = new SolidBrush(DarkPalette.SidebarHoverBg);
            DarkPalette.FillRoundedRect(g, bg, _miniHudRect, itemRad);
        }
        else if (_isCollapsed && _miniHudActive)
        {
            using var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 22 : 28));
            using var bd = new Pen(DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 115 : 95), 1f);
            DarkPalette.FillRoundedRect(g, bg, _miniHudRect, itemRad);
            DarkPalette.DrawRoundedRect(g, bd, _miniHudRect, itemRad);
        }

        Color hudIconCol = _miniHudActive ? DarkPalette.CyanAccent : (hudHover ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
        if (_isCollapsed)
        {
            var ir = new RectangleF(_miniHudRect.X + (_miniHudRect.Width - iconS) * 0.5f, _miniHudRect.Y + (_miniHudRect.Height - iconS) * 0.5f, iconS, iconS);
            PillIconRenderer.DrawIcon(g, PillIconKind.MiniHud, ir, hudIconCol, dpi);
        }
        else
        {
            var ir = new RectangleF(_miniHudRect.X + DarkPalette.Sf(11f, dpi), _miniHudRect.Y + (_miniHudRect.Height - iconS) * 0.5f, iconS, iconS);
            PillIconRenderer.DrawIcon(g, PillIconKind.MiniHud, ir, hudIconCol, dpi);

            // 右侧自绘迷你滑动开关
            float swW = DarkPalette.Sf(28f, dpi);
            float swH = DarkPalette.Sf(15f, dpi);
            var swRect = new RectangleF(_miniHudRect.Right - DarkPalette.Sf(10f, dpi) - swW, _miniHudRect.Y + (_miniHudRect.Height - swH) * 0.5f, swW, swH);
            PaintMiniToggle(g, swRect, _miniHudActive, dpi);

            float tx = ir.Right + DarkPalette.Sf(9f, dpi);
            using var tb = new SolidBrush(_miniHudActive || hudHover ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
            g.DrawString("悬浮窗", textFont, tb, new RectangleF(tx, _miniHudRect.Y, Math.Max(20f, swRect.Left - tx - DarkPalette.Sf(6f, dpi)), _miniHudRect.Height), sfL);
        }

        // 2. 主题皮肤下拉行（带当前颜色圆点预览）
        bool themeHover = _hoveredZone == 101 || _themeMenuOpen;
        if (_themeMenuOpen)
        {
            using var bg = new SolidBrush(DarkPalette.PillActiveBg);
            using var bd = new Pen(DarkPalette.PillActiveBorder, 1f);
            DarkPalette.FillRoundedRect(g, bg, _themeRect, itemRad);
            DarkPalette.DrawRoundedRect(g, bd, _themeRect, itemRad);
        }
        else if (themeHover)
        {
            using var bg = new SolidBrush(DarkPalette.SidebarHoverBg);
            DarkPalette.FillRoundedRect(g, bg, _themeRect, itemRad);
        }

        Color skinDot = DarkPalette.Current.PreviewDot;
        if (_isCollapsed)
        {
            float dotD = DarkPalette.Sf(11f, dpi);
            float dx = _themeRect.X + (_themeRect.Width - dotD) * 0.5f;
            float dy = _themeRect.Y + (_themeRect.Height - dotD) * 0.5f;
            float ringD = dotD + DarkPalette.Sf(5f, dpi);
            using (var ring = new Pen(DarkPalette.WithAlpha(skinDot, 130), 1.2f))
            {
                g.DrawEllipse(ring, dx - DarkPalette.Sf(2.5f, dpi), dy - DarkPalette.Sf(2.5f, dpi), ringD, ringD);
            }
            using (var db = new SolidBrush(skinDot))
            {
                g.FillEllipse(db, dx, dy, dotD, dotD);
            }
        }
        else
        {
            float dotD = DarkPalette.Sf(9.5f, dpi);
            float dx = _themeRect.X + DarkPalette.Sf(13f, dpi);
            float dy = _themeRect.Y + (_themeRect.Height - dotD) * 0.5f;
            float haloD = dotD + DarkPalette.Sf(4.5f, dpi);
            using (var halo = new SolidBrush(DarkPalette.WithAlpha(skinDot, 55)))
            {
                g.FillEllipse(halo, dx - DarkPalette.Sf(2.25f, dpi), dy - DarkPalette.Sf(2.25f, dpi), haloD, haloD);
            }
            using (var db = new SolidBrush(skinDot))
            {
                g.FillEllipse(db, dx, dy, dotD, dotD);
            }
            if (DarkPalette.Current.IsLight)
            {
                using var ring = new Pen(DarkPalette.WithAlpha(Color.Black, 42), 0.9f);
                g.DrawEllipse(ring, dx, dy, dotD, dotD);
            }

            float chS = DarkPalette.Sf(9f, dpi);
            var chRect = new RectangleF(_themeRect.Right - DarkPalette.Sf(10f, dpi) - chS, _themeRect.Y + (_themeRect.Height - chS) * 0.5f, chS, chS);
            PillIconRenderer.DrawIcon(g, PillIconKind.ChevronDown, chRect, themeHover ? DarkPalette.TextPrimary : DarkPalette.TextMuted, dpi);

            float tx = dx + dotD + DarkPalette.Sf(10f, dpi);
            const string themeLabel = "主题";
            using var tb = new SolidBrush(_themeMenuOpen ? DarkPalette.PillActiveText : (themeHover ? DarkPalette.TextPrimary : DarkPalette.TextSecondary));
            g.DrawString(themeLabel, _themeMenuOpen ? textBold : textFont, tb, new RectangleF(tx, _themeRect.Y, Math.Max(20f, chRect.Left - tx - DarkPalette.Sf(4f, dpi)), _themeRect.Height), sfL);
        }

        // 3. 偏好设置入口行（带告警点）
        bool setHover = _hoveredZone == 102;
        if (setHover)
        {
            using var bg = new SolidBrush(DarkPalette.SidebarHoverBg);
            DarkPalette.FillRoundedRect(g, bg, _settingsRect, itemRad);
        }

        Color setFg = setHover ? DarkPalette.TextPrimary : DarkPalette.TextSecondary;
        if (_isCollapsed)
        {
            var ir = new RectangleF(_settingsRect.X + (_settingsRect.Width - iconS) * 0.5f, _settingsRect.Y + (_settingsRect.Height - iconS) * 0.5f, iconS, iconS);
            PillIconRenderer.DrawIcon(g, PillIconKind.Settings, ir, setFg, dpi);
            if (_settingsHasAlert)
            {
                PaintCornerAlertBadge(g, ir.Right - DarkPalette.Sf(1f, dpi), ir.Top - DarkPalette.Sf(2f, dpi), DarkPalette.WarningAmber, dpi);
            }
        }
        else
        {
            var ir = new RectangleF(_settingsRect.X + DarkPalette.Sf(11f, dpi), _settingsRect.Y + (_settingsRect.Height - iconS) * 0.5f, iconS, iconS);
            PillIconRenderer.DrawIcon(g, PillIconKind.Settings, ir, setFg, dpi);

            float rightLimit = _settingsRect.Right - DarkPalette.Sf(10f, dpi);
            if (_settingsHasAlert)
            {
                float dotD = DarkPalette.Sf(6.6f, dpi);
                float dx = rightLimit - dotD;
                float dy = _settingsRect.Y + (_settingsRect.Height - dotD) * 0.5f;
                using var hb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.WarningAmber, 65));
                g.FillEllipse(hb, dx - DarkPalette.Sf(2f, dpi), dy - DarkPalette.Sf(2f, dpi), dotD + DarkPalette.Sf(4f, dpi), dotD + DarkPalette.Sf(4f, dpi));
                using var db = new SolidBrush(DarkPalette.WarningAmber);
                g.FillEllipse(db, dx, dy, dotD, dotD);
                rightLimit = dx - DarkPalette.Sf(6f, dpi);
            }

            float tx = ir.Right + DarkPalette.Sf(9f, dpi);
            using var tb = new SolidBrush(setFg);
            g.DrawString("偏好设置", textFont, tb, new RectangleF(tx, _settingsRect.Y, Math.Max(20f, rightLimit - tx), _settingsRect.Height), sfL);
        }
    }

    private static void PaintMiniToggle(Graphics g, RectangleF rect, bool on, int dpi)
    {
        float r = rect.Height * 0.5f;
        using (var bg = new SolidBrush(on ? DarkPalette.Accent : DarkPalette.TrackBg))
        using (var bd = new Pen(on ? DarkPalette.Accent : DarkPalette.Border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);
        }

        float pad = DarkPalette.Sf(2f, dpi);
        float knobD = Math.Max(5f, rect.Height - pad * 2f);
        float kx = on ? (rect.Right - pad - knobD) : (rect.Left + pad);
        using var kb = new SolidBrush(on ? Color.White : DarkPalette.TextSecondary);
        g.FillEllipse(kb, kx, rect.Y + pad, knobD, knobD);
    }

    private static void PaintCornerAlertBadge(Graphics g, float x, float y, Color color, int dpi)
    {
        float d = DarkPalette.Sf(6.6f, dpi);
        using var cut = new SolidBrush(DarkPalette.SidebarBg);
        g.FillEllipse(cut, x - DarkPalette.Sf(1.5f, dpi), y - DarkPalette.Sf(1.5f, dpi), d + DarkPalette.Sf(3f, dpi), d + DarkPalette.Sf(3f, dpi));
        using var dot = new SolidBrush(color);
        g.FillEllipse(dot, x, y, d, d);
    }

    private void OpenThemePopupMenu()
    {
        var items = new List<ThemedMenuItem>(DarkPalette.AllThemes.Count);
        foreach (ThemePalette pal in DarkPalette.AllThemes)
        {
            AppThemeSkin captured = pal.Skin;
            items.Add(new ThemedMenuItem(
                Label: pal.DisplayName,
                Subtitle: pal.FullLabel,
                DotColor: pal.PreviewDot,
                IsChecked: pal.Skin == DarkPalette.CurrentSkin,
                OnClick: () => ThemeSkinChanged?.Invoke(captured)));
        }

        _themeMenuOpen = true;
        Invalidate();
        _themeMenu.ShowRightOfRect(this, Rectangle.Round(_themeRect), items, minWidthLogical: 196);
    }

    private int HitTestZone(Point pt)
    {
        for (int i = 0; i < _navRects.Length; i++)
        {
            if (_navRects[i].Contains(pt))
            {
                return i;
            }
        }

        if (_miniHudRect.Contains(pt)) return 100;
        if (_themeRect.Contains(pt)) return 101;
        if (_settingsRect.Contains(pt)) return 102;
        return -1;
    }

    private string BuildZoneTooltip(int zone)
    {
        if (zone >= 0 && zone < NavEntries.Length)
        {
            NavEntry e = NavEntries[zone];
            string tip = $"{e.Label} ({e.ShortcutHint})\n{e.ToolTipBody}";
            if (e.Tab == DashboardTab.ModelHealth && !string.IsNullOrWhiteSpace(_codexAlertHint))
            {
                tip += "\n告警：" + _codexAlertHint;
            }
            return tip;
        }

        return zone switch
        {
            100 => _miniHudActive
                ? "迷你悬浮窗：已显示\n点击隐藏桌面迷你悬浮胶囊"
                : "迷你悬浮窗：已隐藏\n点击显示桌面迷你悬浮胶囊",
            101 => $"切换主题皮肤\n当前：{DarkPalette.Current.FullLabel}",
            102 => _settingsHasAlert && !string.IsNullOrWhiteSpace(_settingsAlertHint)
                ? $"偏好设置与数据源诊断\n注意：{_settingsAlertHint}"
                : "偏好设置与数据源诊断\n配置数据源路径、模型费率、预算与缓存",
            _ => _isCollapsed ? "Tokra Pro · 本地零遥测算力监控" : string.Empty
        };
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int zone = HitTestZone(e.Location);
        if (zone != _hoveredZone)
        {
            _hoveredZone = zone;
            Cursor = zone >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        int tipZone = zone >= 0 ? zone : (_brandRect.Contains(e.Location) ? -2 : -1);
        if (tipZone != _lastTipZone)
        {
            _lastTipZone = tipZone;
            _toolTip.SetToolTip(this, BuildZoneTooltip(tipZone));
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredZone != -1)
        {
            _hoveredZone = -1;
            _lastTipZone = -99;
            Cursor = Cursors.Default;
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

        int zone = HitTestZone(e.Location);
        if (zone >= 0 && zone < NavEntries.Length)
        {
            DashboardTab picked = NavEntries[zone].Tab;
            if (picked != _selectedTab)
            {
                _selectedTab = picked;
                Invalidate();
                TabChanged?.Invoke(picked);
            }
            return;
        }

        if (zone == 100)
        {
            ToggleMiniHudRequested?.Invoke();
            return;
        }

        if (zone == 101)
        {
            OpenThemePopupMenu();
            return;
        }

        if (zone == 102)
        {
            SettingsRequested?.Invoke();
            return;
        }

        if (_brandRect.Contains(e.Location))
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
            _themeMenu.Dispose();
        }

        base.Dispose(disposing);
    }
}
