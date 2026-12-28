#nullable enable

using System.Drawing;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;

namespace Tokra.UI;

public readonly record struct TrayMenuState(
    bool DashboardVisible,
    bool CapsuleVisible,
    HudPinMode PinMode,
    bool EdgeAutoHide,
    bool ClickThrough,
    bool LockPosition,
    bool AutoHideFullscreen,
    bool AutoStartEnabled,
    TokenUnitMode UnitMode,
    AppThemeSkin ThemeSkin);

public sealed class TrayController : IDisposable
{
    private const int NotifyIconTextLimit = 63;

    private readonly Icon _appIcon;
    private readonly Font _menuFont;
    private readonly Font _boldItemFont;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _toggleDashboardItem;
    private readonly ToolStripMenuItem _toggleCapsuleItem;
    private readonly ToolStripMenuItem _pinToDesktopItem;
    private readonly ToolStripMenuItem _alwaysOnTopItem;
    private readonly ToolStripMenuItem _edgeAutoHideItem;
    private readonly ToolStripMenuItem _clickThroughItem;
    private readonly ToolStripMenuItem _lockPositionItem;
    private readonly ToolStripMenuItem _fullscreenAutoHideItem;
    private readonly ToolStripMenuItem _skinMenuItem;
    private readonly List<(AppThemeSkin Skin, ToolStripMenuItem Item, Bitmap Swatch)> _skinItems = [];
    private readonly ToolStripMenuItem _unitModeItem;
    private readonly ToolStripMenuItem _resetPositionItem;
    private readonly ToolStripMenuItem _refreshItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _diagnosticsItem;
    private readonly ToolStripMenuItem _exitItem;
    private bool _disposed;

    public event Action? ShowDashboardRequested;
    public event Action? ToggleDashboardRequested;
    public event Action? ToggleCapsuleRequested;
    public event Action<HudPinMode>? PinModeSelected;
    public event Action? ToggleEdgeAutoHideRequested;
    public event Action? ToggleClickThroughRequested;
    public event Action? ToggleLockPositionRequested;
    public event Action? ToggleFullscreenAutoHideRequested;
    public event Action? ResetPositionRequested;
    public event Action? RefreshRequested;
    public event Action? ToggleUnitModeRequested;
    public event Action<AppThemeSkin>? ThemeSkinSelected;
    public event Action? ToggleAutoStartRequested;
    public event Action? ShowDiagnosticsRequested;
    public event Action? ExitRequested;

    public ContextMenuStrip ContextMenu => _menu;

    public TrayController(TrayMenuState initialState)
    {
        _appIcon = AppIconFactory.CreateTrayIcon();
        _menuFont = DarkPalette.CreateControlFont(9f);
        _boldItemFont = DarkPalette.CreateControlFont(9f, FontStyle.Bold);

        _menu = new ContextMenuStrip
        {
            Renderer = new DarkToolStripRenderer(),
            BackColor = DarkPalette.Surface,
            ForeColor = DarkPalette.TextPrimary,
            Font = _menuFont,
            ShowImageMargin = true,
            ShowCheckMargin = false,
            Padding = new Padding(2, 4, 2, 4)
        };

        _toggleDashboardItem = new ToolStripMenuItem("打开主统计窗口")
        {
            Font = _boldItemFont
        };
        _toggleDashboardItem.Click += (_, _) => ToggleDashboardRequested?.Invoke();

        _toggleCapsuleItem = new ToolStripMenuItem("隐藏悬浮窗")
        {
            CheckOnClick = false
        };
        _toggleCapsuleItem.Click += (_, _) => ToggleCapsuleRequested?.Invoke();

        _pinToDesktopItem = new ToolStripMenuItem("贴在桌面（桌面挂件）")
        {
            CheckOnClick = false
        };
        _pinToDesktopItem.Click += (_, _) => PinModeSelected?.Invoke(HudPinMode.PinToDesktop);

        _alwaysOnTopItem = new ToolStripMenuItem("全局置顶（抗 Win+D）")
        {
            CheckOnClick = false
        };
        _alwaysOnTopItem.Click += (_, _) => PinModeSelected?.Invoke(HudPinMode.AlwaysOnTop);

        _edgeAutoHideItem = new ToolStripMenuItem("贴边自动隐藏")
        {
            CheckOnClick = false
        };
        _edgeAutoHideItem.Click += (_, _) => ToggleEdgeAutoHideRequested?.Invoke();

        _clickThroughItem = new ToolStripMenuItem("鼠标穿透（按住 Alt 临时拖拽）")
        {
            CheckOnClick = false
        };
        _clickThroughItem.Click += (_, _) => ToggleClickThroughRequested?.Invoke();

        _lockPositionItem = new ToolStripMenuItem("锁定位置")
        {
            CheckOnClick = false
        };
        _lockPositionItem.Click += (_, _) => ToggleLockPositionRequested?.Invoke();

        _fullscreenAutoHideItem = new ToolStripMenuItem("全屏自动避让")
        {
            CheckOnClick = false
        };
        _fullscreenAutoHideItem.Click += (_, _) => ToggleFullscreenAutoHideRequested?.Invoke();

        _skinMenuItem = new ToolStripMenuItem("切换主题");
        foreach (ThemePalette palette in DarkPalette.AllThemes)
        {
            Bitmap swatch = DarkPalette.CreateSwatchIcon(palette.PreviewDot, 12);
            var item = new ToolStripMenuItem(palette.FullLabel)
            {
                CheckOnClick = false,
                Checked = palette.Skin == initialState.ThemeSkin,
                Image = palette.Skin == initialState.ThemeSkin ? null : swatch
            };
            AppThemeSkin captured = palette.Skin;
            item.Click += (_, _) => ThemeSkinSelected?.Invoke(captured);
            _skinItems.Add((captured, item, swatch));
            _skinMenuItem.DropDownItems.Add(item);
        }

        _unitModeItem = new ToolStripMenuItem("中文单位（万/亿）")
        {
            CheckOnClick = false
        };
        _unitModeItem.Click += (_, _) => ToggleUnitModeRequested?.Invoke();

        _resetPositionItem = new ToolStripMenuItem("重置位置");
        _resetPositionItem.Click += (_, _) => ResetPositionRequested?.Invoke();

        _refreshItem = new ToolStripMenuItem("立即刷新");
        _refreshItem.Click += (_, _) => RefreshRequested?.Invoke();

        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = false
        };
        _autoStartItem.Click += (_, _) => ToggleAutoStartRequested?.Invoke();

        _diagnosticsItem = new ToolStripMenuItem("数据源诊断...");
        _diagnosticsItem.Click += (_, _) => ShowDiagnosticsRequested?.Invoke();

        _exitItem = new ToolStripMenuItem("退出");
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.AddRange(
        [
            _toggleDashboardItem,
            _toggleCapsuleItem,
            new ToolStripSeparator(),
            _pinToDesktopItem,
            _alwaysOnTopItem,
            new ToolStripSeparator(),
            _edgeAutoHideItem,
            _clickThroughItem,
            _lockPositionItem,
            _fullscreenAutoHideItem,
            new ToolStripSeparator(),
            _skinMenuItem,
            _unitModeItem,
            _resetPositionItem,
            new ToolStripSeparator(),
            _refreshItem,
            _autoStartItem,
            _diagnosticsItem,
            new ToolStripSeparator(),
            _exitItem
        ]);

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = TruncateNotifyText("Tokra\n正在读取今日 Token..."),
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += OnNotifyIconMouseClick;

        SyncMenuState(initialState);
    }

    public void Notify(string title, string message, bool warning = false)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(5000, title, message.Length <= 240 ? message : message[..237] + "...",
                warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch (InvalidOperationException) { /* Explorer may be restarting. */ }
    }

    public void UpdateSummary(TokenSnapshot todaySnapshot, TokenUnitMode unitMode = TokenUnitMode.Chinese, bool clickThrough = false)
    {
        if (_disposed)
        {
            return;
        }

        string total = TokenAggregatorService.FormatTokens(todaySnapshot.TotalTokens, unitMode);
        string cache = todaySnapshot.TotalInputTokens > 0
            ? TokenAggregatorService.FormatPercent(todaySnapshot.CacheHitRate)
            : "--";

        string suffix = clickThrough ? " [穿透]" : string.Empty;
        string text = $"Tokra{suffix}\n今日 {total} | 缓存 {cache}";
        _notifyIcon.Text = TruncateNotifyText(text);
    }

    public void SyncTheme(AppThemeSkin themeSkin)
    {
        if (_disposed)
        {
            return;
        }

        _menu.BackColor = DarkPalette.Surface;
        _menu.ForeColor = DarkPalette.TextPrimary;
        if (_skinMenuItem.DropDown is not null)
        {
            _skinMenuItem.DropDown.BackColor = DarkPalette.Surface;
            _skinMenuItem.DropDown.ForeColor = DarkPalette.TextPrimary;
            _skinMenuItem.DropDown.Invalidate();
        }

        foreach (var (skin, item, swatch) in _skinItems)
        {
            bool selected = skin == themeSkin;
            item.Checked = selected;
            item.Image = selected ? null : swatch;
        }

        _menu.Invalidate();
    }

    public void SyncMenuState(TrayMenuState state)
    {
        if (_disposed)
        {
            return;
        }

        _toggleDashboardItem.Text = state.DashboardVisible ? "隐藏主统计窗口" : "打开主统计窗口";
        _toggleCapsuleItem.Checked = state.CapsuleVisible;
        _toggleCapsuleItem.Text = state.CapsuleVisible ? "隐藏悬浮窗" : "显示悬浮窗";
        _pinToDesktopItem.Checked = state.PinMode == HudPinMode.PinToDesktop;
        _alwaysOnTopItem.Checked = state.PinMode == HudPinMode.AlwaysOnTop;
        _edgeAutoHideItem.Checked = state.EdgeAutoHide;
        _clickThroughItem.Checked = state.ClickThrough;
        _clickThroughItem.Text = state.ClickThrough
            ? "取消鼠标穿透（当前穿透中）"
            : "鼠标穿透（按住 Alt 临时拖拽）";
        _lockPositionItem.Checked = state.LockPosition;
        _fullscreenAutoHideItem.Checked = state.AutoHideFullscreen;
        _unitModeItem.Checked = state.UnitMode == TokenUnitMode.Chinese;
        _autoStartItem.Checked = state.AutoStartEnabled;

        SyncTheme(state.ThemeSkin);
    }

    private void OnNotifyIconMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        ShowDashboardRequested?.Invoke();
    }

    private static string TruncateNotifyText(string text)
    {
        if (text.Length <= NotifyIconTextLimit)
        {
            return text;
        }

        return text[..(NotifyIconTextLimit - 1)] + "…";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
        _notifyIcon.Dispose();
        foreach (var (_, _, swatch) in _skinItems)
        {
            swatch.Dispose();
        }
        _skinItems.Clear();
        _menu.Dispose();
        _menuFont.Dispose();
        _boldItemFont.Dispose();
        _appIcon.Dispose();
    }
}
