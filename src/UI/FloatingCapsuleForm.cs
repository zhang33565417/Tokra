#nullable enable

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Win32;

namespace Tokra.UI;

public enum HudVisualMode
{
    DockedStrip,
    CompactCapsule,
    ExpandedCard
}

public sealed class FloatingCapsuleForm : Form
{
    // 逻辑尺寸（96 DPI 基准，运行时随 DeviceDpi 动态缩放）
    private const float CompactLogicalWidth = 220f;
    private const float CompactLogicalHeight = 30f;
    private const float ExpandedLogicalWidth = 286f;
    private const float ExpandedLogicalHeight = 148f;
    private const float StripThicknessLogicalPx = 5f;
    private const float StripLengthVerticalLogicalPx = 68f;
    private const float StripLengthHorizontalLogicalPx = 86f;

    private const int DragThresholdPx = 5;
    private const float SnapDistanceLogicalPx = 16f;
    private HudMetric _metric = HudMetric.Tokens;

    public HudMetric Metric
    {
        get => _metric;
        set
        {
            if (_metric == value)
            {
                return;
            }

            _metric = value;
            if (!IsDisposed)
            {
                Invalidate();
            }
        }
    }

    public void SetMetric(HudMetric metric) => Metric = metric;

    private double PromptCacheTtlSeconds => _todaySnapshot?.CacheTtlSeconds ?? 300;

    private const int HoverExpandDelayMs = 250;
    private const int HoverLeaveDelayMs = 180;
    private const int EdgeAutoHideDelayMs = 2000;
    private const int WheelPreviewDurationMs = 950;
    private const double BoundsAnimDurationMs = 170.0;
    private const double PulseDurationMs = 2400.0;
    private const double RollDurationMs = 720.0;

    private readonly uint _taskbarCreatedMessage;
    private readonly HudDesktopGuard _desktopGuard;

    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly System.Windows.Forms.Timer _hoverExpandTimer;
    private readonly System.Windows.Forms.Timer _hoverLeaveTimer;
    private readonly System.Windows.Forms.Timer _edgeAutoHideTimer;
    private readonly System.Windows.Forms.Timer _ttlTimer;
    private readonly System.Windows.Forms.Timer _wheelPreviewTimer;
    private readonly System.Windows.Forms.Timer _guardPollTimer;

    private ContextMenuStrip? _sharedMenu;
    private TokenSnapshot? _todaySnapshot;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;

    // 持久化行为偏好
    private HudPinMode _pinMode = HudPinMode.AlwaysOnTop;
    private HudDockEdge _dockEdge = HudDockEdge.None;
    private bool _edgeAutoHide;
    private bool _clickThrough;
    private bool _lockPosition;
    private bool _autoHideFullscreen = true;
    private double _baseOpacity = HudLayoutMath.DefaultOpacity;

    // 运行时交互状态
    private HudVisualMode _visualMode = HudVisualMode.CompactCapsule;
    private Rectangle _anchorCapsuleBounds;
    private bool _expandsUpward;
    private bool _userIntendedVisible = true;
    private bool _hiddenByFullscreen;
    private bool _isHovered;
    private bool _isMenuOpen;
    private bool _isAltTemporaryInteractive;
    private bool _isWheelPreviewing;
    private bool _pointerDown;
    private bool _didDrag;
    private Point _dragStartScreen;
    private Point _dragAnchorStart;
    private bool _allowClose;
    private bool _captureMode;
    private int _fullscreenPollCounter;

    // 平滑边界与透明度动画
    private bool _boundsAnimating;
    private Rectangle _boundsAnimFrom;
    private Rectangle _boundsAnimTo;
    private long _boundsAnimStartTick;
    private double _currentOpacity = HudLayoutMath.DefaultOpacity;
    private double _targetOpacity = HudLayoutMath.DefaultOpacity;

    // 新数据实时脉冲与数值滚动动画
    private bool _hasInitialSnapshot;
    private long _lastSnapshotTotalTokens;
    private long _displayTokensFrom;
    private long _displayTokensTarget;
    private long _displayTokensCurrent;
    private double _displayCacheFrom;
    private double _displayCacheTarget;
    private double _displayCacheCurrent;
    private bool _rollAnimating;
    private long _rollStartTick;
    private bool _pulseAnimating;
    private long _pulseStartTick;
    private float _pulseStrength;
    private Bitmap? _layeredSurface;
    private CodexHudHealthIndicator _codexHealth = CodexHudHealthIndicator.None;

    public event Action? ShowDashboardRequested;
    public event Action<Point, HudDockEdge>? PositionCommitted;
    public event Action<double>? OpacityCommitted;

    public HudVisualMode VisualMode => _visualMode;
    public HudDockEdge DockEdge => _dockEdge;
    public double BaseOpacity => _baseOpacity;
    // 原生 SW_SHOWNOACTIVATE 展示的悬浮窗不在 Application.OpenForms 中。
    // 同一 UI 线程的看板只读取其屏幕位置，弱引用不延长窗口的生命期。
    [ThreadStatic] private static WeakReference<FloatingCapsuleForm>? _layoutSource;
    internal static FloatingCapsuleForm? LayoutSource =>
        _layoutSource is not null && _layoutSource.TryGetTarget(out var form) && !form.IsDisposed ? form : null;

    internal event EventHandler? OverlayLayoutChanged;
    internal bool OverlaysDashboard => _pinMode == HudPinMode.AlwaysOnTop && Visible && !_hiddenByFullscreen;

    public void UpdateCodexHealth(CodexHudHealthIndicator indicator)
    {
        var next = indicator ?? CodexHudHealthIndicator.None;
        if (next == _codexHealth)
        {
            return;
        }

        _codexHealth = next;
        if (!IsDisposed)
        {
            // OnInvalidated 已自动驱动 PresentLayeredSurface，此处仅需 Invalidate 避免双倍 GDI+ 重绘
            Invalidate();
        }
    }

    public Rectangle GetDesktopAnchorRect()
    {
        if (!IsDisposed && Visible && Bounds.Width > 0 && Bounds.Height > 0)
        {
            return Bounds;
        }

        // 悬浮窗隐藏时返回 Empty，让桌面 Toast 锚定到当前鼠标所在屏幕右下角（如托盘附近），避免弹去副屏旧位置
        return Rectangle.Empty;
    }

    public FloatingCapsuleForm(ContextMenuStrip? sharedMenu = null)
    {
        _taskbarCreatedMessage = HudWindowNative.RegisterWindowMessage("TaskbarCreated");
        _desktopGuard = new HudDesktopGuard(this);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        ControlBox = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkPalette.HudBg;
        ForeColor = DarkPalette.TextPrimary;
        Cursor = Cursors.Hand;
        Text = "Tokra HUD";

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        _hoverExpandTimer = new System.Windows.Forms.Timer { Interval = HoverExpandDelayMs };
        _hoverExpandTimer.Tick += OnHoverExpandTick;

        _hoverLeaveTimer = new System.Windows.Forms.Timer { Interval = HoverLeaveDelayMs };
        _hoverLeaveTimer.Tick += OnHoverLeaveTick;

        _edgeAutoHideTimer = new System.Windows.Forms.Timer { Interval = EdgeAutoHideDelayMs };
        _edgeAutoHideTimer.Tick += OnEdgeAutoHideTick;

        _ttlTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _ttlTimer.Tick += (_, _) =>
        {
            if (!Visible || GetRemainingTtlSeconds() <= 0)
            {
                _ttlTimer.Stop();
            }

            Invalidate();
        };

        _wheelPreviewTimer = new System.Windows.Forms.Timer { Interval = WheelPreviewDurationMs };
        _wheelPreviewTimer.Tick += (_, _) =>
        {
            _wheelPreviewTimer.Stop();
            _isWheelPreviewing = false;
            OpacityCommitted?.Invoke(_baseOpacity);
            RefreshTargetOpacity(immediate: false);
            Invalidate();
        };

        _guardPollTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _guardPollTimer.Tick += OnGuardPollTick;

        if (sharedMenu is not null)
        {
            AttachContextMenu(sharedMenu);
        }

        Size compactSize = GetCompactSize();
        _anchorCapsuleBounds = new Rectangle(Point.Empty, compactSize);
        Size = compactSize;
        _currentOpacity = _baseOpacity;
        _targetOpacity = _baseOpacity;
        _layoutSource = new WeakReference<FloatingCapsuleForm>(this);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.Style &= ~(HudWindowNative.WS_MINIMIZEBOX | HudWindowNative.WS_MAXIMIZEBOX | HudWindowNative.WS_SYSMENU);
            cp.ExStyle |= HudWindowNative.WS_EX_TOOLWINDOW | HudWindowNative.WS_EX_NOACTIVATE | HudWindowNative.WS_EX_LAYERED;
            cp.ExStyle &= ~HudWindowNative.WS_EX_APPWINDOW;
            if (_pinMode == HudPinMode.AlwaysOnTop && !_captureMode)
            {
                cp.ExStyle |= HudWindowNative.WS_EX_TOPMOST;
            }
            if (_clickThrough && !_isAltTemporaryInteractive)
            {
                cp.ExStyle |= HudWindowNative.WS_EX_TRANSPARENT;
            }
            return cp;
        }
    }

    public void AttachContextMenu(ContextMenuStrip menu)
    {
        if (_sharedMenu is not null)
        {
            _sharedMenu.Opening -= OnMenuOpening;
            _sharedMenu.Closed -= OnMenuClosed;
        }

        _sharedMenu = menu;
        _sharedMenu.Opening += OnMenuOpening;
        _sharedMenu.Closed += OnMenuClosed;
    }

    public void AllowCloseForShutdown()
    {
        _allowClose = true;
    }

    public void EnableCaptureMode()
    {
        _captureMode = true;
        _guardPollTimer.Stop();
        _edgeAutoHideTimer.Stop();
        _hoverExpandTimer.Stop();
        _hoverLeaveTimer.Stop();
    }

    public Point GetAnchorLocation() => _anchorCapsuleBounds.Location;

    public void ApplyPreferences(
        HudPinMode pinMode,
        bool edgeAutoHide,
        bool clickThrough,
        bool lockPosition,
        bool autoHideFullscreen,
        double baseOpacity,
        HudDockEdge savedDockEdge)
    {
        _pinMode = pinMode;
        _edgeAutoHide = edgeAutoHide;
        _clickThrough = clickThrough;
        _lockPosition = lockPosition;
        _autoHideFullscreen = autoHideFullscreen;
        _baseOpacity = Math.Clamp(baseOpacity, HudLayoutMath.MinOpacity, HudLayoutMath.MaxOpacity);
        _dockEdge = savedDockEdge;

        if (!_clickThrough)
        {
            _isAltTemporaryInteractive = false;
        }

        if (IsHandleCreated)
        {
            if (!_captureMode)
            {
                _desktopGuard.Attach(_pinMode);
            }
            ApplyClickThroughStyle();
        }

        if (!_edgeAutoHide && _visualMode == HudVisualMode.DockedStrip)
        {
            TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
        }

        RefreshTargetOpacity(immediate: !Visible);
        UpdateGuardPollInterval();
        ScheduleEdgeAutoHideIfNeeded();
        Invalidate();
        OverlayLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPinMode(HudPinMode pinMode)
    {
        _pinMode = pinMode;
        if (IsHandleCreated && !_captureMode)
        {
            _desktopGuard.SetMode(pinMode);
        }
        OverlayLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetEdgeAutoHide(bool enabled)
    {
        _edgeAutoHide = enabled;
        if (!enabled)
        {
            _edgeAutoHideTimer.Stop();
            if (_visualMode == HudVisualMode.DockedStrip)
            {
                TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
            }
        }
        else
        {
            ScheduleEdgeAutoHideIfNeeded();
        }

        UpdateGuardPollInterval();
    }

    public void SetClickThrough(bool enabled)
    {
        _clickThrough = enabled;
        if (!enabled)
        {
            _isAltTemporaryInteractive = false;
        }
        else if (_visualMode == HudVisualMode.ExpandedCard)
        {
            TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
        }

        ApplyClickThroughStyle();
        RefreshTargetOpacity(immediate: false);
        UpdateGuardPollInterval();
        Invalidate();
    }

    public void SetLockPosition(bool locked)
    {
        _lockPosition = locked;
        Cursor = _lockPosition ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    public void SetAutoHideFullscreen(bool enabled)
    {
        _autoHideFullscreen = enabled;
        if (!enabled && _hiddenByFullscreen)
        {
            _hiddenByFullscreen = false;
            _desktopGuard.SetFullscreenSuppressed(false);
            if (_userIntendedVisible && !Visible)
            {
                ShowNoActivateSafe();
            }
        }

        UpdateGuardPollInterval();
    }

    public void SetUserVisible(bool visible)
    {
        _userIntendedVisible = visible;
        if (visible)
        {
            _hiddenByFullscreen = false;
            _desktopGuard.SetFullscreenSuppressed(false);
            if (!Visible)
            {
                ShowNoActivateSafe();
            }
            else if (!_captureMode)
            {
                _desktopGuard.ReapplyNow();
            }

            ScheduleEdgeAutoHideIfNeeded();
        }
        else
        {
            _hoverExpandTimer.Stop();
            _hoverLeaveTimer.Stop();
            _edgeAutoHideTimer.Stop();
            Hide();
        }

        UpdateGuardPollInterval();
    }

    public void ResetToDefaultPosition()
    {
        _edgeAutoHideTimer.Stop();
        _hoverExpandTimer.Stop();
        _hoverLeaveTimer.Stop();
        _boundsAnimating = false;
        _visualMode = HudVisualMode.CompactCapsule;
        _dockEdge = HudDockEdge.None;

        Size compactSize = GetCompactSize();
        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int margin = DarkPalette.S(20f, DeviceDpi);
        var defaultLoc = new Point(
            workArea.Right - compactSize.Width - margin,
            workArea.Bottom - compactSize.Height - margin);

        _anchorCapsuleBounds = new Rectangle(defaultLoc, compactSize);
        Bounds = _anchorCapsuleBounds;
        ApplyRoundedRegion();

        if (!_userIntendedVisible)
        {
            SetUserVisible(true);
        }
        else if (!Visible && !_hiddenByFullscreen)
        {
            ShowNoActivateSafe();
        }
        else if (!_captureMode)
        {
            _desktopGuard.ReapplyNow();
        }

        PositionCommitted?.Invoke(_anchorCapsuleBounds.Location, _dockEdge);
        Invalidate();
    }

    public void ApplySavedPositionOrDefault(int? savedX, int? savedY, HudDockEdge savedEdge = HudDockEdge.None)
    {
        Size compactSize = GetCompactSize();

        if (savedX.HasValue && savedY.HasValue)
        {
            var candidate = new Rectangle(savedX.Value, savedY.Value, compactSize.Width, compactSize.Height);
            bool visibleOnAnyScreen = Screen.AllScreens.Any(s =>
            {
                Rectangle inter = Rectangle.Intersect(s.WorkingArea, candidate);
                return inter.Width >= Math.Min(36, compactSize.Width)
                    && inter.Height >= Math.Min(20, compactSize.Height);
            });

            if (visibleOnAnyScreen)
            {
                Rectangle work = Screen.FromRectangle(candidate).WorkingArea;
                var snapped = HudLayoutMath.ClampAndSnapCapsule(
                    candidate.Location,
                    compactSize,
                    work,
                    DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
                    allowSnap: false);

                _anchorCapsuleBounds = new Rectangle(snapped.Location, compactSize);
                _dockEdge = snapped.DockEdge != HudDockEdge.None ? snapped.DockEdge : savedEdge;
                if (_dockEdge != HudDockEdge.None)
                {
                    // 确保贴边标记与实际边界吻合
                    var recheck = HudLayoutMath.ClampAndSnapCapsule(
                        _anchorCapsuleBounds.Location,
                        compactSize,
                        work,
                        DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
                        allowSnap: true);
                    _anchorCapsuleBounds = new Rectangle(recheck.Location, compactSize);
                    _dockEdge = recheck.DockEdge;
                }

                _visualMode = HudVisualMode.CompactCapsule;
                Bounds = _anchorCapsuleBounds;
                ApplyRoundedRegion();
                return;
            }
        }

        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int margin = DarkPalette.S(20f, DeviceDpi);
        var loc = new Point(
            workArea.Right - compactSize.Width - margin,
            workArea.Bottom - compactSize.Height - margin);
        _anchorCapsuleBounds = new Rectangle(loc, compactSize);
        _dockEdge = HudDockEdge.None;
        _visualMode = HudVisualMode.CompactCapsule;
        Bounds = _anchorCapsuleBounds;
        ApplyRoundedRegion();
    }

    public void UpdateSnapshot(TokenSnapshot todaySnapshot)
    {
        bool dataIncreased = _hasInitialSnapshot && todaySnapshot.TotalTokens > _lastSnapshotTotalTokens;
        _todaySnapshot = todaySnapshot;

        if (!_hasInitialSnapshot || _captureMode)
        {
            _hasInitialSnapshot = true;
            _lastSnapshotTotalTokens = todaySnapshot.TotalTokens;
            _displayTokensFrom = todaySnapshot.TotalTokens;
            _displayTokensTarget = todaySnapshot.TotalTokens;
            _displayTokensCurrent = todaySnapshot.TotalTokens;
            _displayCacheFrom = todaySnapshot.CacheHitRate;
            _displayCacheTarget = todaySnapshot.CacheHitRate;
            _displayCacheCurrent = todaySnapshot.CacheHitRate;
        }
        else if (dataIncreased)
        {
            _lastSnapshotTotalTokens = todaySnapshot.TotalTokens;
            _displayTokensFrom = _displayTokensCurrent;
            _displayTokensTarget = todaySnapshot.TotalTokens;
            _displayCacheFrom = _displayCacheCurrent;
            _displayCacheTarget = todaySnapshot.CacheHitRate;
            long nowTick = Stopwatch.GetTimestamp();
            _rollStartTick = nowTick;
            _rollAnimating = true;
            _pulseStartTick = nowTick;
            _pulseAnimating = true;
            _pulseStrength = 1f;
            EnsureAnimTimerRunning();
        }
        else
        {
            _lastSnapshotTotalTokens = todaySnapshot.TotalTokens;
            _displayTokensFrom = todaySnapshot.TotalTokens;
            _displayTokensTarget = todaySnapshot.TotalTokens;
            _displayTokensCurrent = todaySnapshot.TotalTokens;
            _displayCacheFrom = todaySnapshot.CacheHitRate;
            _displayCacheTarget = todaySnapshot.CacheHitRate;
            _displayCacheCurrent = todaySnapshot.CacheHitRate;
        }

        SyncTtlTimer();
        Invalidate();
    }

    public void SetUnitMode(TokenUnitMode unitMode)
    {
        _unitMode = unitMode;
        Invalidate();
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.HudBg;
        ForeColor = DarkPalette.TextPrimary;
        if (IsHandleCreated)
        {
            ApplyDarkSurfaceAttributes();
            ApplyRoundedRegion();
        }

        Invalidate();
    }

    public Bitmap RenderCleanBitmap()
    {
        return RenderStateBitmap(HudVisualMode.CompactCapsule);
    }

    public Bitmap RenderStateBitmap(
        HudVisualMode mode,
        HudDockEdge dockEdge = HudDockEdge.Right,
        bool expandsUpward = true,
        bool simulatePulse = false)
    {
        HudVisualMode prevMode = _visualMode;
        HudDockEdge prevEdge = _dockEdge;
        bool prevUpward = _expandsUpward;
        float prevPulse = _pulseStrength;

        try
        {
            _visualMode = mode;
            _dockEdge = dockEdge;
            _expandsUpward = expandsUpward;
            _pulseStrength = simulatePulse ? 0.85f : 0f;

            Size renderSize = mode switch
            {
                HudVisualMode.ExpandedCard => GetExpandedSize(),
                HudVisualMode.DockedStrip => dockEdge == HudDockEdge.Top
                    ? new Size(DarkPalette.S(StripLengthHorizontalLogicalPx, DeviceDpi), Math.Max(4, DarkPalette.S(StripThicknessLogicalPx, DeviceDpi)))
                    : new Size(Math.Max(4, DarkPalette.S(StripThicknessLogicalPx, DeviceDpi)), DarkPalette.S(StripLengthVerticalLogicalPx, DeviceDpi)),
                _ => GetCompactSize()
            };

            var bmp = new Bitmap(renderSize.Width, renderSize.Height, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            PaintHudSurface(g, new Rectangle(0, 0, renderSize.Width, renderSize.Height));
            return bmp;
        }
        finally
        {
            _visualMode = prevMode;
            _dockEdge = prevEdge;
            _expandsUpward = prevUpward;
            _pulseStrength = prevPulse;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        HudWindowNative.EnsureToolWindowNoMinimize(Handle);
        ApplyDarkSurfaceAttributes();
        ApplyRoundedRegion();
        ApplyClickThroughStyle();

        if (!_captureMode)
        {
            _desktopGuard.Attach(_pinMode);
            UpdateGuardPollInterval();
            PresentLayeredSurface();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncTtlTimer();
        UpdateGuardPollInterval();

        if (Visible && !_captureMode && !_hiddenByFullscreen)
        {
            PresentLayeredSurface();
            _desktopGuard.ReapplyNow();
        }
    }

    protected override void OnInvalidated(InvalidateEventArgs e)
    {
        base.OnInvalidated(e);
        if (!_captureMode && IsHandleCreated && Visible)
        {
            PresentLayeredSurface();
        }
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (!_captureMode && IsHandleCreated && Visible)
        {
            PresentLayeredSurface();
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Size compactSize = GetCompactSize();
        Rectangle work = Screen.FromRectangle(new Rectangle(_anchorCapsuleBounds.Location, compactSize)).WorkingArea;
        var snapped = HudLayoutMath.ClampAndSnapCapsule(
            _anchorCapsuleBounds.Location,
            compactSize,
            work,
            DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
            allowSnap: _dockEdge != HudDockEdge.None);
        _anchorCapsuleBounds = new Rectangle(snapped.Location, compactSize);
        _dockEdge = snapped.DockEdge;

        _boundsAnimating = false;
        _visualMode = HudVisualMode.CompactCapsule;
        Bounds = _anchorCapsuleBounds;
        ApplyRoundedRegion();
        ScheduleEdgeAutoHideIfNeeded();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated)
        {
            ApplyRoundedRegion();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            SetUserVisible(false);
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HudWindowNative.WM_SYSCOMMAND)
        {
            int cmd = (int)(m.WParam.ToInt64() & 0xFFF0);
            if (cmd == HudWindowNative.SC_MINIMIZE)
            {
                m.Result = IntPtr.Zero;
                return;
            }
        }
        else if (m.Msg == HudWindowNative.WM_MOUSEWHEEL)
        {
            if (!_clickThrough || _isAltTemporaryInteractive)
            {
                short wheelDelta = unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                HandleOpacityWheel(wheelDelta);
                m.Result = IntPtr.Zero;
                return;
            }
        }
        else if (m.Msg == HudWindowNative.WM_DISPLAYCHANGE)
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                {
                    ApplySavedPositionOrDefault(_anchorCapsuleBounds.X, _anchorCapsuleBounds.Y, _dockEdge);
                    if (!_captureMode)
                    {
                        _desktopGuard.HandleShellRestart();
                    }
                }
            });
        }
        else if (_taskbarCreatedMessage != 0 && m.Msg == (int)_taskbarCreatedMessage)
        {
            if (!_captureMode)
            {
                _desktopGuard.HandleShellRestart();
            }
        }

        base.WndProc(ref m);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (_clickThrough && !_isAltTemporaryInteractive)
        {
            return;
        }

        _isHovered = true;
        _hoverLeaveTimer.Stop();
        _edgeAutoHideTimer.Stop();

        if (_visualMode == HudVisualMode.DockedStrip)
        {
            TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
        }

        if (_visualMode == HudVisualMode.CompactCapsule && !_pointerDown && !_isMenuOpen)
        {
            _hoverExpandTimer.Stop();
            _hoverExpandTimer.Start();
        }

        RefreshTargetOpacity(immediate: false);
        UpdateGuardPollInterval();
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pointerDown || _isMenuOpen)
        {
            return;
        }

        _hoverExpandTimer.Stop();
        _hoverLeaveTimer.Stop();
        _hoverLeaveTimer.Start();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_clickThrough && !_isAltTemporaryInteractive)
        {
            return;
        }

        if (e.Button == MouseButtons.Left)
        {
            _hoverExpandTimer.Stop();
            _edgeAutoHideTimer.Stop();
            _pointerDown = true;
            _didDrag = false;
            _dragStartScreen = Cursor.Position;
            _dragAnchorStart = _anchorCapsuleBounds.Location;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_pointerDown || (e.Button & MouseButtons.Left) == 0 || _lockPosition)
        {
            return;
        }

        Point current = Cursor.Position;
        int dx = current.X - _dragStartScreen.X;
        int dy = current.Y - _dragStartScreen.Y;

        if (!_didDrag && (Math.Abs(dx) >= DragThresholdPx || Math.Abs(dy) >= DragThresholdPx))
        {
            _didDrag = true;
            _hoverExpandTimer.Stop();
            _hoverLeaveTimer.Stop();
            _edgeAutoHideTimer.Stop();
            Cursor = Cursors.SizeAll;

            if (_visualMode != HudVisualMode.CompactCapsule || _boundsAnimating)
            {
                _boundsAnimating = false;
                _visualMode = HudVisualMode.CompactCapsule;
                Size compactSize = GetCompactSize();
                Rectangle work = Screen.FromPoint(current).WorkingArea;
                // 保持胶囊尽量贴近原位置且稳稳握在鼠标下，避免向上/向左展开或贴边态拖拽时 Clamp 区间倒置
                _dragAnchorStart = HudLayoutMath.ComputeDragCollapseAnchor(
                    current,
                    _dragAnchorStart,
                    compactSize,
                    work,
                    DarkPalette.S(16f, DeviceDpi),
                    DarkPalette.S(10f, DeviceDpi));
                _dragStartScreen = current;
                dx = 0;
                dy = 0;
                _anchorCapsuleBounds = new Rectangle(_dragAnchorStart, compactSize);
                Bounds = _anchorCapsuleBounds;
                ApplyRoundedRegion();
            }
        }

        if (_didDrag)
        {
            Size compactSize = GetCompactSize();
            var proposed = new Point(_dragAnchorStart.X + dx, _dragAnchorStart.Y + dy);
            Rectangle work = Screen.FromPoint(current).WorkingArea;
            var snapped = HudLayoutMath.ClampAndSnapCapsule(
                proposed,
                compactSize,
                work,
                DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
                allowSnap: true);

            _dockEdge = snapped.DockEdge;
            _anchorCapsuleBounds = new Rectangle(snapped.Location, compactSize);
            Location = snapped.Location;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button == MouseButtons.Right)
        {
            ShowContextMenuAtCursor();
            return;
        }

        if (e.Button != MouseButtons.Left || !_pointerDown)
        {
            return;
        }

        _pointerDown = false;
        Capture = false;
        Cursor = _lockPosition ? Cursors.Default : Cursors.Hand;

        Point releaseScreen = Cursor.Position;
        Point clientPt = PointToClient(releaseScreen);
        bool wasDrag = _didDrag;
        _didDrag = false;

        if (wasDrag)
        {
            Size compactSize = GetCompactSize();
            Rectangle work = Screen.FromPoint(releaseScreen).WorkingArea;
            var snapped = HudLayoutMath.ClampAndSnapCapsule(
                _anchorCapsuleBounds.Location,
                compactSize,
                work,
                DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
                allowSnap: true);

            _dockEdge = snapped.DockEdge;
            _anchorCapsuleBounds = new Rectangle(snapped.Location, compactSize);
            Bounds = _anchorCapsuleBounds;
            PositionCommitted?.Invoke(_anchorCapsuleBounds.Location, _dockEdge);
            ScheduleEdgeAutoHideIfNeeded();
        }
        else
        {
            bool withinClickThreshold =
                Math.Abs(releaseScreen.X - _dragStartScreen.X) < DragThresholdPx
                && Math.Abs(releaseScreen.Y - _dragStartScreen.Y) < DragThresholdPx;
            if (withinClickThreshold && ClientRectangle.Contains(clientPt))
            {
                _hoverExpandTimer.Stop();
                _isHovered = true;
                RefreshTargetOpacity(immediate: false);
                Invalidate();
                ShowDashboardRequested?.Invoke();
                return;
            }
        }

        _isHovered = ClientRectangle.Contains(clientPt);
        if (!_isHovered)
        {
            _hoverLeaveTimer.Start();
        }
        else if (_visualMode == HudVisualMode.CompactCapsule && !_isMenuOpen)
        {
            _hoverExpandTimer.Start();
        }

        RefreshTargetOpacity(immediate: false);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        PaintHudSurface(e.Graphics, ClientRectangle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_sharedMenu is not null)
            {
                _sharedMenu.Opening -= OnMenuOpening;
                _sharedMenu.Closed -= OnMenuClosed;
            }

            _animTimer.Stop();
            _animTimer.Dispose();
            _hoverExpandTimer.Stop();
            _hoverExpandTimer.Dispose();
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Dispose();
            _edgeAutoHideTimer.Stop();
            _edgeAutoHideTimer.Dispose();
            _ttlTimer.Stop();
            _ttlTimer.Dispose();
            _wheelPreviewTimer.Stop();
            _wheelPreviewTimer.Dispose();
            _guardPollTimer.Stop();
            _guardPollTimer.Dispose();
            _desktopGuard.Dispose();
            _layeredSurface?.Dispose();
            _layeredSurface = null;
        }

        base.Dispose(disposing);
    }

    private void ShowContextMenuAtCursor()
    {
        if (_sharedMenu is null)
        {
            return;
        }

        _hoverExpandTimer.Stop();
        _hoverLeaveTimer.Stop();
        _edgeAutoHideTimer.Stop();

        // 让菜单点击外部时能由 Windows 正常自动关闭
        if (IsHandleCreated)
        {
            HudWindowNative.SetForegroundWindow(Handle);
        }

        _sharedMenu.Show(Cursor.Position);
    }

    private void OnMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isMenuOpen = true;
        _hoverExpandTimer.Stop();
        _hoverLeaveTimer.Stop();
        _edgeAutoHideTimer.Stop();
    }

    private void OnMenuClosed(object? sender, ToolStripDropDownClosedEventArgs e)
    {
        _isMenuOpen = false;
        if (!Bounds.Contains(Cursor.Position))
        {
            _isHovered = false;
            if (_visualMode == HudVisualMode.ExpandedCard)
            {
                TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
            }
            RefreshTargetOpacity(immediate: false);
            ScheduleEdgeAutoHideIfNeeded();
        }
    }

    private void HandleOpacityWheel(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        double next = HudLayoutMath.AdjustOpacity(_baseOpacity, wheelDelta, step: 0.05);
        if (Math.Abs(next - _baseOpacity) < 0.001 && _isWheelPreviewing)
        {
            _wheelPreviewTimer.Stop();
            _wheelPreviewTimer.Start();
            return;
        }

        _baseOpacity = next;
        _isWheelPreviewing = true;
        _wheelPreviewTimer.Stop();
        _wheelPreviewTimer.Start();

        RefreshTargetOpacity(immediate: true);
        Invalidate();
    }

    private void OnHoverExpandTick(object? sender, EventArgs e)
    {
        _hoverExpandTimer.Stop();
        if (_pointerDown || _isMenuOpen || !Visible || (_clickThrough && !_isAltTemporaryInteractive))
        {
            return;
        }

        if (!Bounds.Contains(Cursor.Position))
        {
            _isHovered = false;
            RefreshTargetOpacity(immediate: false);
            ScheduleEdgeAutoHideIfNeeded();
            return;
        }

        if (_visualMode == HudVisualMode.CompactCapsule)
        {
            TransitionToMode(HudVisualMode.ExpandedCard, animate: true);
        }
    }

    private void OnHoverLeaveTick(object? sender, EventArgs e)
    {
        _hoverLeaveTimer.Stop();
        if (_pointerDown || _isMenuOpen)
        {
            return;
        }

        if (Bounds.Contains(Cursor.Position))
        {
            return;
        }

        _isHovered = false;
        if (_visualMode == HudVisualMode.ExpandedCard)
        {
            TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
        }

        RefreshTargetOpacity(immediate: false);
        ScheduleEdgeAutoHideIfNeeded();
        UpdateGuardPollInterval();
        Invalidate();
    }

    private void OnEdgeAutoHideTick(object? sender, EventArgs e)
    {
        _edgeAutoHideTimer.Stop();
        if (!_edgeAutoHide || _dockEdge == HudDockEdge.None || _isHovered || _pointerDown || _isMenuOpen || _isAltTemporaryInteractive || !Visible)
        {
            return;
        }

        if (Bounds.Contains(Cursor.Position) && (!_clickThrough || _isAltTemporaryInteractive))
        {
            ScheduleEdgeAutoHideIfNeeded();
            return;
        }

        TransitionToMode(HudVisualMode.DockedStrip, animate: true);
        UpdateGuardPollInterval();
    }

    private void OnGuardPollTick(object? sender, EventArgs e)
    {
        if (_captureMode || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        // 1. 穿透模式：按住 Alt 键临时恢复交互/拖拽
        if (_clickThrough && _userIntendedVisible && !_hiddenByFullscreen)
        {
            bool altDown = HudWindowNative.IsAltKeyPressed();
            if (altDown != _isAltTemporaryInteractive)
            {
                if (!altDown && (_pointerDown || _isMenuOpen))
                {
                    // 正在拖拽或菜单打开期间保持临时交互直到释放
                }
                else
                {
                    _isAltTemporaryInteractive = altDown;
                    ApplyClickThroughStyle();
                    if (altDown && _visualMode == HudVisualMode.DockedStrip)
                    {
                        TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
                    }
                    else if (!altDown && _visualMode == HudVisualMode.ExpandedCard)
                    {
                        TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
                    }

                    RefreshTargetOpacity(immediate: false);
                    Invalidate();
                }
            }
        }

        // 2. 贴边细光条态：光标滑过屏幕边缘热区立即滑出
        if (_visualMode == HudVisualMode.DockedStrip && Visible && (!_clickThrough || _isAltTemporaryInteractive))
        {
            Rectangle hotzone = HudLayoutMath.ComputeDockRevealHotzone(Bounds, _dockEdge, DarkPalette.S(6f, DeviceDpi));
            if (hotzone.Contains(Cursor.Position))
            {
                _isHovered = true;
                _edgeAutoHideTimer.Stop();
                TransitionToMode(HudVisualMode.CompactCapsule, animate: true);
                RefreshTargetOpacity(immediate: false);
                _hoverExpandTimer.Stop();
                _hoverExpandTimer.Start();
            }
        }

        // 3. 兜底检测展开态鼠标是否已离开（防止高速移出窗口时丢 WM_MOUSELEAVE）
        if (_visualMode == HudVisualMode.ExpandedCard && !_pointerDown && !_isMenuOpen && !Bounds.Contains(Cursor.Position))
        {
            if (!_hoverLeaveTimer.Enabled)
            {
                _hoverLeaveTimer.Start();
            }
        }

        // 4. 全屏自动避让检测（每 ~440-480ms 测一次）
        if (_autoHideFullscreen && _userIntendedVisible)
        {
            int divider = _guardPollTimer.Interval <= 100 ? 6 : (_guardPollTimer.Interval <= 260 ? 2 : 1);
            _fullscreenPollCounter = (_fullscreenPollCounter + 1) % divider;
            if (_fullscreenPollCounter == 0)
            {
                bool isFullscreen = _desktopGuard.IsForegroundWindowFullscreen();
                if (isFullscreen && !_hiddenByFullscreen)
                {
                    _hiddenByFullscreen = true;
                    _desktopGuard.SetFullscreenSuppressed(true);
                    _hoverExpandTimer.Stop();
                    _hoverLeaveTimer.Stop();
                    _edgeAutoHideTimer.Stop();
                    if (Visible)
                    {
                        Hide();
                    }
                }
                else if (!isFullscreen && _hiddenByFullscreen)
                {
                    _hiddenByFullscreen = false;
                    _desktopGuard.SetFullscreenSuppressed(false);
                    if (_userIntendedVisible && !Visible)
                    {
                        ShowNoActivateSafe();
                        ScheduleEdgeAutoHideIfNeeded();
                    }
                }
            }
        }

        // 5. 根据光标距离动态升降轮询频率：靠近 HUD 时 70ms 高响应，远离时降频至 220ms 省电
        UpdateGuardPollInterval();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        bool keepRunning = false;
        bool needPaint = false;

        // 1. 窗口尺寸与位置平滑过渡
        if (_boundsAnimating)
        {
            double elapsedMs = (now - _boundsAnimStartTick) * 1000.0 / Stopwatch.Frequency;
            float rawT = (float)Math.Clamp(elapsedMs / BoundsAnimDurationMs, 0.0, 1.0);
            float eased = HudLayoutMath.EaseOutCubic(rawT);
            Rectangle stepRect = HudLayoutMath.LerpRectangle(_boundsAnimFrom, _boundsAnimTo, eased);

            if (Bounds != stepRect)
            {
                Bounds = stepRect;
            }

            if (rawT >= 1f)
            {
                _boundsAnimating = false;
                Bounds = _boundsAnimTo;
                ApplyRoundedRegion();
            }
            else
            {
                keepRunning = true;
            }

            needPaint = true;
        }

        // 2. 透明度平滑过渡
        if (Math.Abs(_targetOpacity - _currentOpacity) > 0.008)
        {
            _currentOpacity += (_targetOpacity - _currentOpacity) * 0.24;
            if (Math.Abs(_targetOpacity - _currentOpacity) <= 0.008)
            {
                _currentOpacity = _targetOpacity;
            }
            else
            {
                keepRunning = true;
            }

            if (IsHandleCreated && !_captureMode)
            {
                needPaint = true;
            }
        }

        // 3. 新数据数值平滑滚动递增
        if (_rollAnimating)
        {
            double elapsedMs = (now - _rollStartTick) * 1000.0 / Stopwatch.Frequency;
            float rawT = (float)Math.Clamp(elapsedMs / RollDurationMs, 0.0, 1.0);
            float eased = HudLayoutMath.EaseOutCubic(rawT);

            _displayTokensCurrent = _displayTokensFrom + (long)Math.Round((_displayTokensTarget - _displayTokensFrom) * eased);
            _displayCacheCurrent = _displayCacheFrom + (_displayCacheTarget - _displayCacheFrom) * eased;

            if (rawT >= 1f)
            {
                _rollAnimating = false;
                _displayTokensCurrent = _displayTokensTarget;
                _displayCacheCurrent = _displayCacheTarget;
            }
            else
            {
                keepRunning = true;
            }

            needPaint = true;
        }

        // 4. 状态点呼吸脉冲发光
        if (_pulseAnimating)
        {
            double elapsedMs = (now - _pulseStartTick) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= PulseDurationMs)
            {
                _pulseAnimating = false;
                _pulseStrength = 0f;
            }
            else
            {
                double decay = 1.0 - elapsedMs / PulseDurationMs;
                double wave = 0.5 + 0.5 * Math.Sin(elapsedMs / 1000.0 * Math.PI * 3.4);
                _pulseStrength = (float)(wave * decay);
                keepRunning = true;
            }

            needPaint = true;
        }

        if (needPaint)
        {
            Invalidate();
        }

        if (!keepRunning)
        {
            _animTimer.Stop();
        }
    }

    private void TransitionToMode(HudVisualMode nextMode, bool animate)
    {
        Rectangle work = Screen.FromRectangle(_anchorCapsuleBounds).WorkingArea;
        Rectangle target;

        switch (nextMode)
        {
            case HudVisualMode.ExpandedCard:
            {
                var expanded = HudLayoutMath.ComputeExpandedBounds(_anchorCapsuleBounds, GetExpandedSize(), work);
                _expandsUpward = expanded.ExpandsUpward;
                target = expanded.TargetBounds;
                break;
            }
            case HudVisualMode.DockedStrip:
            {
                if (_dockEdge == HudDockEdge.None)
                {
                    return;
                }

                int thickness = Math.Max(4, DarkPalette.S(StripThicknessLogicalPx, DeviceDpi));
                int length = _dockEdge == HudDockEdge.Top
                    ? DarkPalette.S(StripLengthHorizontalLogicalPx, DeviceDpi)
                    : DarkPalette.S(StripLengthVerticalLogicalPx, DeviceDpi);
                target = HudLayoutMath.ComputeDockedStripBounds(_anchorCapsuleBounds, _dockEdge, work, thickness, length);
                break;
            }
            default:
            {
                Size compactSize = GetCompactSize();
                var clamped = HudLayoutMath.ClampAndSnapCapsule(
                    _anchorCapsuleBounds.Location,
                    compactSize,
                    work,
                    DarkPalette.S(SnapDistanceLogicalPx, DeviceDpi),
                    allowSnap: _dockEdge != HudDockEdge.None);
                _anchorCapsuleBounds = new Rectangle(clamped.Location, compactSize);
                target = _anchorCapsuleBounds;
                break;
            }
        }

        _visualMode = nextMode;

        if (!animate || !Visible || _captureMode)
        {
            _boundsAnimating = false;
            Bounds = target;
            ApplyRoundedRegion();
            Invalidate();
            return;
        }

        _boundsAnimFrom = Bounds;
        _boundsAnimTo = target;
        _boundsAnimStartTick = Stopwatch.GetTimestamp();
        _boundsAnimating = true;
        EnsureAnimTimerRunning();
    }

    private void ScheduleEdgeAutoHideIfNeeded()
    {
        _edgeAutoHideTimer.Stop();
        if (_captureMode || !_edgeAutoHide || _dockEdge == HudDockEdge.None || !_userIntendedVisible || !Visible)
        {
            return;
        }

        if (_visualMode == HudVisualMode.CompactCapsule && !_isHovered && !_pointerDown && !_isMenuOpen && !_isAltTemporaryInteractive)
        {
            _edgeAutoHideTimer.Interval = EdgeAutoHideDelayMs;
            _edgeAutoHideTimer.Start();
        }
    }

    private void RefreshTargetOpacity(bool immediate)
    {
        _targetOpacity = HudLayoutMath.ComputeEffectiveOpacity(
            _baseOpacity,
            isHovered: _isHovered || _visualMode == HudVisualMode.ExpandedCard || _isMenuOpen,
            isClickThrough: _clickThrough,
            isAltTemporaryInteractive: _isAltTemporaryInteractive,
            isWheelPreviewing: _isWheelPreviewing);

        if (_visualMode == HudVisualMode.DockedStrip && !_isHovered && !_isWheelPreviewing)
        {
            _targetOpacity = Math.Max(_targetOpacity, 0.88);
        }

        if (immediate || _captureMode)
        {
            _currentOpacity = _targetOpacity;
            if (IsHandleCreated && !_captureMode && Visible)
            {
                PresentLayeredSurface();
            }
            return;
        }

        EnsureAnimTimerRunning();
    }

    private void ApplyClickThroughStyle()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        bool effectiveTransparent = _clickThrough && !_isAltTemporaryInteractive;
        HudWindowNative.SetClickThroughExStyle(Handle, effectiveTransparent);
    }

    private void UpdateGuardPollInterval()
    {
        if (_captureMode || IsDisposed)
        {
            _guardPollTimer.Stop();
            return;
        }

        bool needActiveWatch = (_clickThrough && _userIntendedVisible && !_hiddenByFullscreen)
            || (_visualMode == HudVisualMode.DockedStrip && Visible)
            || (_visualMode == HudVisualMode.ExpandedCard && Visible);

        bool needSlowPoll = _autoHideFullscreen && _userIntendedVisible;

        if (!needActiveWatch && !needSlowPoll)
        {
            _guardPollTimer.Stop();
            return;
        }

        int desiredInterval;
        if (!needActiveWatch)
        {
            desiredInterval = 480;
        }
        else if (_visualMode == HudVisualMode.ExpandedCard || _isAltTemporaryInteractive)
        {
            desiredInterval = 70;
        }
        else
        {
            int proximity = DarkPalette.S(120f, DeviceDpi);
            Rectangle nearRect = Rectangle.Inflate(Visible ? Bounds : _anchorCapsuleBounds, proximity, proximity);
            desiredInterval = nearRect.Contains(Cursor.Position) ? 70 : 220;
        }

        if (_guardPollTimer.Interval != desiredInterval)
        {
            _guardPollTimer.Interval = desiredInterval;
        }

        if (!_guardPollTimer.Enabled)
        {
            _guardPollTimer.Start();
        }
    }

    private void ShowNoActivateSafe()
    {
        if (!IsHandleCreated)
        {
            CreateHandle();
        }

        RefreshTargetOpacity(immediate: true);
        PresentLayeredSurface();
        HudWindowNative.ShowWindow(Handle, HudWindowNative.SW_SHOWNOACTIVATE);
        if (!Visible)
        {
            Visible = true;
        }

        PresentLayeredSurface();
        if (!_captureMode)
        {
            _desktopGuard.ReapplyNow();
        }
    }

    private void EnsureAnimTimerRunning()
    {
        if (!_captureMode && !_animTimer.Enabled)
        {
            _animTimer.Start();
        }
    }

    private void SyncTtlTimer()
    {
        if (Visible && !_captureMode && GetRemainingTtlSeconds() > 0)
        {
            if (!_ttlTimer.Enabled)
            {
                _ttlTimer.Start();
            }
        }
        else if (_ttlTimer.Enabled)
        {
            _ttlTimer.Stop();
        }
    }

    private Size GetCompactSize() => new(
        DarkPalette.S(CompactLogicalWidth, DeviceDpi),
        DarkPalette.S(CompactLogicalHeight, DeviceDpi));

    private Size GetExpandedSize() => new(
        DarkPalette.S(ExpandedLogicalWidth, DeviceDpi),
        DarkPalette.S(ExpandedLogicalHeight, DeviceDpi));

    private void ApplyDarkSurfaceAttributes()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        // Win11 下禁用 DWM 强制系统细边，统一交给自绘圆角与毛玻璃高光描边
        const int DWMWA_BORDER_COLOR = 34;
        const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        try
        {
            int none = DWMWA_COLOR_NONE;
            DwmSetWindowAttributeLocal(Handle, DWMWA_BORDER_COLOR, ref none, sizeof(int));
        }
        catch
        {
            // 低版本 Windows 静默忽略
        }
    }

    private void ApplyRoundedRegion()
    {
        // 每像素 Alpha 分层窗口无需 1-bit Win32 Region 硬裁剪，彻底消除圆角阶梯锯齿
        if (Region is not null)
        {
            Region old = Region;
            Region = null;
            old.Dispose();
        }

        if (!_captureMode && IsHandleCreated && Visible)
        {
            PresentLayeredSurface();
        }
    }

    private void PresentLayeredSurface()
    {
        if (_captureMode || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        int w = Width;
        int h = Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        if (_layeredSurface is null || _layeredSurface.Width != w || _layeredSurface.Height != h)
        {
            _layeredSurface?.Dispose();
            _layeredSurface = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        }

        using (var g = Graphics.FromImage(_layeredSurface))
        {
            g.Clear(Color.Transparent);
            PaintHudSurface(g, new Rectangle(0, 0, w, h));
        }

        byte alpha = (byte)Math.Clamp((int)Math.Round(Math.Clamp(_currentOpacity, 0.20, 1.0) * 255.0), 1, 255);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            hBitmap = _layeredSurface.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new NativeSize(w, h);
            var srcPt = new NativePoint(0, 0);
            var dstPt = new NativePoint(Left, Top);
            var blend = new BlendFunction
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private double GetRemainingTtlSeconds()
    {
        DateTimeOffset? last = ResolveLatestActivityTime(_todaySnapshot);
        if (!last.HasValue)
        {
            return 0.0;
        }

        double elapsed = (DateTimeOffset.Now - last.Value.ToLocalTime()).TotalSeconds;
        if (elapsed < 0)
        {
            elapsed = 0;
        }

        return Math.Max(0.0, PromptCacheTtlSeconds - elapsed);
    }

    private static DateTimeOffset? ResolveLatestActivityTime(TokenSnapshot? snap)
    {
        if (snap?.Analytics is null)
        {
            return null;
        }

        DateTimeOffset? globalAct = snap.Analytics.LastActivityAt;
        DateTimeOffset? sessionAct = snap.Analytics.SessionList.Count > 0
            ? snap.Analytics.SessionList[0].LastActivityAt
            : null;

        if (globalAct.HasValue && sessionAct.HasValue)
        {
            return globalAct.Value >= sessionAct.Value ? globalAct : sessionAct;
        }

        return globalAct ?? sessionAct;
    }

    private static (ToolSource Tool, string ModelName, bool IsActiveNow) ResolveActiveModel(TokenSnapshot? snap)
    {
        if (snap?.Analytics is { } a)
        {
            SessionSummary? latestSession = a.SessionList.Count > 0 ? a.SessionList[0] : null;
            DateTimeOffset? globalAct = a.LastActivityAt;
            bool globalIsNewer = globalAct.HasValue
                && a.LastActivityTool.HasValue
                && !string.IsNullOrWhiteSpace(a.LastActivityModelName)
                && (latestSession is null || globalAct.Value >= latestSession.LastActivityAt);

            if (globalIsNewer)
            {
                double diffMin = (DateTimeOffset.Now - globalAct!.Value.ToLocalTime()).TotalMinutes;
                bool activeNow = diffMin <= 5.0 && diffMin >= -5.0;
                return (a.LastActivityTool!.Value, a.LastActivityModelName!, activeNow);
            }

            if (latestSession is not null)
            {
                string model = string.IsNullOrWhiteSpace(latestSession.ModelName) ? "未知模型" : latestSession.ModelName;
                return (latestSession.Tool, model, latestSession.IsActiveNow);
            }
        }

        if (snap?.ByModel is { Count: > 0 } models)
        {
            ModelUsageRow top = models[0];
            return (top.Tool, top.ModelName, false);
        }

        return (ToolSource.Antigravity, "等待会话数据", false);
    }

    // ==================== GDI+ 高质量三态绘制 ====================

    private void PaintHudSurface(Graphics g, Rectangle bounds)
    {
        DarkPalette.ConfigureHighQuality(g);
        // PArgb 透明位图上使用 AntiAliasGridFit，防止 ClearTypeGridFit 清零文字子像素 Alpha
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        if (bounds.Width <= 2 || bounds.Height <= 2)
        {
            return;
        }

        if (_visualMode == HudVisualMode.DockedStrip && !_boundsAnimating)
        {
            PaintDockedStrip(g, bounds);
            return;
        }

        int dpi = DeviceDpi;
        bool isCompactHeight = bounds.Height <= DarkPalette.S(CompactLogicalHeight + 16f, dpi);
        float radius = DarkPalette.Current.ShowHudCorners
            ? DarkPalette.Sf(3f, dpi)
            : isCompactHeight
                ? (bounds.Height - 2f) * 0.5f
                : DarkPalette.Sf(DarkPalette.CardRadius, dpi);

        // 内缩 1px 留出完整抗锯齿边缘，杜绝圆弧外沿被窗口边界截断出毛边
        var cardRect = new RectangleF(bounds.X + 1f, bounds.Y + 1f, bounds.Width - 2f, bounds.Height - 2f);

        // 1. 毛玻璃层次背景底色 + 细腻玻璃光泽描边（浅色模式强化边界辨识度）
        Color bgFill = _isHovered ? DarkPalette.SurfaceElevated : DarkPalette.HudBg;
        Color baseBorder = DarkPalette.Current.IsLight
            ? DarkPalette.BorderApp
            : DarkPalette.Border;
        Color borderColor = _isAltTemporaryInteractive
            ? DarkPalette.CyanAccent
            : _pulseStrength > 0.08f
                ? HudLayoutMath.LerpColor(baseBorder, DarkPalette.LiveGreen, _pulseStrength * 0.75f)
                : _isHovered
                    ? DarkPalette.BorderHover
                    : baseBorder;

        using (var bgBrush = new SolidBrush(bgFill))
        {
            DarkPalette.FillRoundedRect(g, bgBrush, cardRect, radius);
        }

        // 顶部柔和毛玻璃高光反射层（亮暗主题自适应）
        using (var clipPath = DarkPalette.CreateRoundedRect(cardRect, radius))
        {
            GraphicsState st = g.Save();
            g.SetClip(clipPath);

            Color sheenTop = DarkPalette.Current.IsLight
                ? Color.FromArgb(30, 255, 255, 255)
                : Color.FromArgb(14, 255, 255, 255);
            var sheenRect = new RectangleF(cardRect.X, cardRect.Y, cardRect.Width, Math.Min(DarkPalette.Sf(22f, dpi), Math.Max(8f, cardRect.Height * 0.28f)));
            using (var sheenBrush = new LinearGradientBrush(
                new PointF(sheenRect.X, sheenRect.Y),
                new PointF(sheenRect.X, sheenRect.Bottom),
                sheenTop,
                Color.FromArgb(0, 255, 255, 255)))
            {
                g.FillRectangle(sheenBrush, sheenRect);
            }

            if (!DarkPalette.Current.ShowHudCorners)
            {
                using var topEdgePen = new Pen(Color.FromArgb(DarkPalette.Current.IsLight ? 95 : 42, 255, 255, 255), 1f);
                g.DrawLine(topEdgePen, cardRect.Left + radius * 0.55f, cardRect.Top + 1f, cardRect.Right - radius * 0.55f, cardRect.Top + 1f);
            }

            // 底边 2px Prompt Cache 倒计时进度条（紧贴胶囊/卡片最底边圆角内缘）
            PaintBottomCacheTtlBar(g, cardRect, dpi);

            g.Restore(st);
        }

        using (var borderPen = new Pen(borderColor, Math.Max(1f, DarkPalette.Sf(_isAltTemporaryInteractive ? 1.5f : 1f, dpi))))
        {
            DarkPalette.DrawRoundedRect(g, borderPen, cardRect, radius);
        }

        if (DarkPalette.Current.ShowHudCorners)
        {
            float ttlBarClearance = Math.Max(2f, DarkPalette.Sf(2f, dpi)) + DarkPalette.Sf(3f, dpi);
            var hudRect = new RectangleF(cardRect.X, cardRect.Y, cardRect.Width, Math.Max(8f, cardRect.Height - ttlBarClearance));
            DarkPalette.PaintHudCorners(g, hudRect, dpi);
        }

        // 2. 内容层绘制（极简胶囊行 + 若展开则绘制详情区）
        int compactH = DarkPalette.S(CompactLogicalHeight, dpi);
        if (isCompactHeight)
        {
            PaintCompactRow(g, new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height - DarkPalette.Sf(2f, dpi)), dpi);
        }
        else
        {
            float detailAlpha = Math.Clamp(
                (float)(bounds.Height - compactH) / Math.Max(1f, DarkPalette.S(ExpandedLogicalHeight - CompactLogicalHeight, dpi)),
                0f,
                1f);

            RectangleF capsuleStripRect;
            RectangleF detailRect;
            if (_expandsUpward)
            {
                capsuleStripRect = new RectangleF(bounds.X, bounds.Bottom - compactH, bounds.Width, compactH - DarkPalette.Sf(2f, dpi));
                detailRect = new RectangleF(bounds.X, bounds.Y, bounds.Width, Math.Max(0f, bounds.Height - compactH));
            }
            else
            {
                capsuleStripRect = new RectangleF(bounds.X, bounds.Y, bounds.Width, compactH);
                detailRect = new RectangleF(bounds.X, bounds.Y + compactH, bounds.Width, Math.Max(0f, bounds.Height - compactH - DarkPalette.Sf(2f, dpi)));
            }

            PaintCompactRow(g, capsuleStripRect, dpi);

            if (detailRect.Height >= DarkPalette.Sf(26f, dpi) && detailAlpha > 0.12f)
            {
                PaintExpandedDetails(g, detailRect, dpi, _expandsUpward, detailAlpha);
            }
        }
    }

    private void PaintDockedStrip(Graphics g, Rectangle bounds)
    {
        int dpi = DeviceDpi;
        float radius = Math.Min(bounds.Width, bounds.Height) * 0.5f;
        var rect = new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        using var path = CreateStripPath(rect, _dockEdge, radius);

        bool vertical = _dockEdge != HudDockEdge.Top;
        Color c1 = DarkPalette.ToolAntigravity;
        Color c2 = DarkPalette.ToolCodex;
        Color c3 = DarkPalette.ToolDsh;
        Color c4 = DarkPalette.ToolClaudeCode;

        if (_pulseStrength > 0.05f)
        {
            c1 = HudLayoutMath.LerpColor(c1, Color.White, _pulseStrength * 0.45f);
            c2 = HudLayoutMath.LerpColor(c2, Color.White, _pulseStrength * 0.45f);
            c3 = HudLayoutMath.LerpColor(c3, Color.White, _pulseStrength * 0.45f);
            c4 = HudLayoutMath.LerpColor(c4, Color.White, _pulseStrength * 0.45f);
        }

        PointF pStart = vertical ? new PointF(rect.X, rect.Top) : new PointF(rect.Left, rect.Y);
        PointF pEnd = vertical ? new PointF(rect.X, rect.Bottom) : new PointF(rect.Right, rect.Y);

        using (var grad = new LinearGradientBrush(pStart, pEnd, c1, c4))
        {
            grad.InterpolationColors = new ColorBlend
            {
                Colors = [c1, c2, c3, c4],
                Positions = [0f, 0.34f, 0.68f, 1f]
            };
            g.FillPath(grad, path);
        }

        // 内侧 1px 高光条增强光条质感
        using var glowPen = new Pen(Color.FromArgb(110, 255, 255, 255), Math.Max(1f, DarkPalette.Sf(1f, dpi)));
        g.DrawPath(glowPen, path);
    }

    private void PaintCompactRow(Graphics g, RectangleF rowRect, int dpi)
    {
        float padX = DarkPalette.Sf(11f, dpi);
        float centerY = rowRect.Y + rowRect.Height * 0.5f;

        TokenSnapshot? snap = _todaySnapshot;
        long showTokens = _rollAnimating ? _displayTokensCurrent : (snap?.TotalTokens ?? 0);
        double showCache = _rollAnimating ? _displayCacheCurrent : (snap?.CacheHitRate ?? 0.0);
        bool hasInput = snap is not null && snap.TotalInputTokens > 0;
        double ttlRem = GetRemainingTtlSeconds();

        // 1. 实时呼吸状态点（脉冲发光 + 在线呼吸态；Codex 被动/实测异常时静默切为极简只读琥珀/红点，绝不打断写代码）
        float dotD = DarkPalette.Sf(6.8f, dpi);
        Color dotColor = snap is null
            ? DarkPalette.TextMuted
            : _isAltTemporaryInteractive
                ? DarkPalette.CyanAccent
                : _codexHealth.Level == CodexHealthLevel.Degraded
                    ? DarkPalette.DangerRed
                    : _codexHealth.Level == CodexHealthLevel.Suspected
                        ? DarkPalette.WarningAmber
                        : ttlRem > 0
                            ? DarkPalette.LiveGreen
                            : DarkPalette.Accent;

        float haloScale = 1.55f + _pulseStrength * 0.72f;
        int haloAlpha = Math.Clamp((int)(46 + _pulseStrength * 118), 35, 180);
        float haloD = dotD * haloScale;
        float dotCenterX = rowRect.Left + padX + dotD * 0.5f;

        using (var haloBrush = new SolidBrush(DarkPalette.WithAlpha(dotColor, haloAlpha)))
        {
            g.FillEllipse(haloBrush, dotCenterX - haloD * 0.5f, centerY - haloD * 0.5f, haloD, haloD);
        }

        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, dotCenterX - dotD * 0.5f, centerY - dotD * 0.5f, dotD, dotD);
        }

        // 滚轮调节透明度时：简洁内联提示当前默认透明度
        if (_isWheelPreviewing)
        {
            int pct = (int)Math.Round(_baseOpacity * 100.0);
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var tipFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Bold);
            using var tipBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString(
                $"默认透明度  {pct}%",
                tipFont,
                tipBrush,
                new RectangleF(dotCenterX + dotD, rowRect.Y, rowRect.Width - padX * 2f - dotD, rowRect.Height),
                sfC);
            return;
        }

        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        using var sfR = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        // 2. 右侧：缓存命中率（动态测量紧凑贴合，消除标签与数值之间松散空白）
        string cacheText = hasInput ? TokenAggregatorService.FormatPercent(showCache) : "--";
        Color cacheCol = DarkPalette.GetCacheRateColor(showCache, hasInput);

        float valW;
        using (var cacheFont = DarkPalette.CreateMonoPixelFont(11.8f, dpi, FontStyle.Bold))
        using (var cacheBrush = new SolidBrush(cacheCol))
        {
            valW = Math.Max(DarkPalette.Sf(22f, dpi), g.MeasureString(cacheText, cacheFont, 120, StringFormat.GenericTypographic).Width + DarkPalette.Sf(2f, dpi));
            g.DrawString(cacheText, cacheFont, cacheBrush, new RectangleF(rowRect.Right - padX - valW, rowRect.Y, valW, rowRect.Height), sfR);
        }

        float cacheTagGap = DarkPalette.Sf(4.5f, dpi);
        float cacheTagW = DarkPalette.Sf(24f, dpi);
        float cacheTagX = rowRect.Right - padX - valW - cacheTagGap - cacheTagW;
        using (var lblFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular))
        using (var mutBrush = new SolidBrush(DarkPalette.TextSecondary))
        {
            g.DrawString("命中", lblFont, mutBrush, new RectangleF(cacheTagX, rowRect.Y + DarkPalette.Sf(0.4f, dpi), cacheTagW, rowRect.Height), sfR);
        }

        // 中间清晰分隔竖线
        float sepX = cacheTagX - DarkPalette.Sf(7.5f, dpi);
        float sepHalfH = DarkPalette.Sf(5.8f, dpi);
        using (var sepPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 140 : 125), 1f))
        {
            g.DrawLine(sepPen, sepX, centerY - sepHalfH, sepX, centerY + sepHalfH);
        }

        // 3. 左侧：今日总消耗（自适应字号防截断 + 增量高光脉冲）
        float textLeft = dotCenterX + dotD * 0.5f + DarkPalette.Sf(7f, dpi);
        float textMaxW = Math.Max(DarkPalette.Sf(44f, dpi), sepX - DarkPalette.Sf(6f, dpi) - textLeft);
        string heroText = snap is null ? "--" : Metric switch
        {
            HudMetric.Cost => ModelPricingService.FormatUsd(snap.EstimatedCostUsd),
            HudMetric.Output => TokenAggregatorService.FormatTokens(snap.OutputTokens, _unitMode),
            HudMetric.Rate => TokenAggregatorService.FormatTokens((long)(snap.Analytics?.RecentBurnRatePerMin ?? 0), _unitMode) + "/m",
            _ => TokenAggregatorService.FormatTokens(showTokens, _unitMode)
        };
        string metricLabel = Metric switch
        {
            HudMetric.Cost => "费用",
            HudMetric.Output => "输出",
            HudMetric.Rate => "速率",
            _ => "总量"
        };
        using (var tagFont = DarkPalette.CreateUiPixelFont(10.5f, dpi))
        using (var tagBrush = new SolidBrush(DarkPalette.TextSecondary))
        using (var number = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Bold))
        {
            float tagW = DarkPalette.Sf(27, dpi);
            float numberW = g.MeasureString(heroText, number, int.MaxValue, sfL).Width;
            if (numberW + tagW <= textMaxW)
            {
                g.DrawString(metricLabel, tagFont, tagBrush, new RectangleF(textLeft, rowRect.Y, tagW, rowRect.Height), sfL);
                textLeft += tagW;
                textMaxW -= tagW;
            }
            else if (Metric == HudMetric.Output) heroText = "出 " + heroText;
        }
        bool heroCjk = ContainsCjk(heroText);
        float heroPx = heroCjk ? 12.6f : 13.0f;

        using (var probe = heroCjk
            ? DarkPalette.CreateUiPixelFont(heroPx, dpi, FontStyle.Bold)
            : DarkPalette.CreateMonoPixelFont(heroPx, dpi, FontStyle.Bold))
        {
            float measured = g.MeasureString(heroText, probe, 260, StringFormat.GenericTypographic).Width;
            if (measured > textMaxW)
            {
                heroPx = Math.Max(9.8f, heroPx * (textMaxW / measured));
            }
        }

        Color heroColor = _pulseStrength > 0.08f
            ? HudLayoutMath.LerpColor(DarkPalette.TextPrimary, DarkPalette.LiveGreen, _pulseStrength * 0.55f)
            : DarkPalette.TextPrimary;

        using (var heroFont = heroCjk
            ? DarkPalette.CreateUiPixelFont(heroPx, dpi, FontStyle.Bold)
            : DarkPalette.CreateMonoPixelFont(heroPx, dpi, FontStyle.Bold))
        using (var heroBrush = new SolidBrush(heroColor))
        {
            g.DrawString(heroText, heroFont, heroBrush, new RectangleF(textLeft, rowRect.Y, textMaxW + DarkPalette.Sf(2f, dpi), rowRect.Height), sfL);
        }
    }

    private void PaintExpandedDetails(Graphics g, RectangleF area, int dpi, bool aboveCapsule, float alphaFactor)
    {
        float padX = DarkPalette.Sf(12f, dpi);
        float contentW = area.Width - padX * 2f;
        int alpha255 = (int)Math.Clamp(alphaFactor * 255f, 0f, 255f);

        // 胶囊栏与详情区之间的极细分隔线
        float dividerY = aboveCapsule ? area.Bottom - 0.5f : area.Top + 0.5f;
        using (var sepPen = new Pen(DarkPalette.WithAlpha(DarkPalette.BorderSubtle, alpha255), 1f))
        {
            g.DrawLine(sepPen, padX, dividerY, area.Right - padX, dividerY);
        }

        TokenSnapshot? snap = _todaySnapshot;
        var (activeTool, activeModel, isActiveNow) = ResolveActiveModel(snap);
        double estCostUsd = snap?.EstimatedCostUsd ?? 0.0;
        double savedUsd = snap?.CacheSavedUsd ?? 0.0;
        double burnRate = snap?.Analytics?.RecentBurnRatePerMin ?? 0.0;
        double ttlRem = GetRemainingTtlSeconds();

        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };
        using var sfR = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        float y = area.Top + DarkPalette.Sf(8f, dpi);

        // ==================== 详情行 1：最近使用的模型 ====================
        float row1H = DarkPalette.Sf(20f, dpi);
        string toolCode = DarkPalette.GetToolShortCode(activeTool);
        Color toolColor = DarkPalette.GetToolColor(activeTool);
        float badgeW = DarkPalette.Sf(32f, dpi);
        float badgeH = DarkPalette.Sf(15f, dpi);
        var badgeRect = new RectangleF(padX, y + (row1H - badgeH) * 0.5f, badgeW, badgeH);

        using (var badgeBg = new SolidBrush(DarkPalette.WithAlpha(toolColor, Math.Min(alpha255, DarkPalette.Current.IsLight ? 36 : 48))))
        using (var badgePen = new Pen(DarkPalette.WithAlpha(toolColor, Math.Min(alpha255, 165)), 1f))
        {
            float br = DarkPalette.Sf(4f, dpi);
            DarkPalette.FillRoundedRect(g, badgeBg, badgeRect, br);
            DarkPalette.DrawRoundedRect(g, badgePen, badgeRect, br);
        }

        using (var codeFont = DarkPalette.CreateMonoPixelFont(10.5f, dpi, FontStyle.Bold))
        using (var codeBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.ReadableText(toolColor,
            DarkPalette.Blend(toolColor, DarkPalette.HudBg, DarkPalette.Current.IsLight ? .14f : .19f)), alpha255)))
        using (var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.DrawString(toolCode, codeFont, codeBrush, badgeRect, sfC);
        }

        bool hasCodexAlert = _codexHealth.Level is CodexHealthLevel.Degraded or CodexHealthLevel.Suspected;
        string statusText = isActiveNow || ttlRem > 0 ? "最近使用" : "暂无活动";
        Color statusCol = isActiveNow || ttlRem > 0
            ? (DarkPalette.Current.IsLight ? DarkPalette.CacheHigh : DarkPalette.LiveGreen)
            : DarkPalette.TextMuted;

        float statusW = DarkPalette.Sf(48f, dpi);
        using (var stFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Regular))
        using (var stBrush = new SolidBrush(DarkPalette.WithAlpha(statusCol, alpha255)))
        {
            g.DrawString(statusText, stFont, stBrush, new RectangleF(area.Right - padX - statusW, y, statusW, row1H), sfR);
        }

        // 仅在 Codex 出现被动/实测异常时，在状态文字左侧点亮一颗极简只读红/琥珀小圆点
        if (hasCodexAlert)
        {
            Color alertCol = _codexHealth.Level == CodexHealthLevel.Degraded
                ? DarkPalette.DangerRed
                : DarkPalette.WarningAmber;
            float aDot = DarkPalette.Sf(5.8f, dpi);
            float aX = area.Right - padX - statusW - DarkPalette.Sf(3f, dpi) - aDot;
            float aY = y + (row1H - aDot) * 0.5f;
            using (var aHalo = new SolidBrush(DarkPalette.WithAlpha(alertCol, Math.Min(alpha255, 65))))
            {
                float hd = aDot + DarkPalette.Sf(3.4f, dpi);
                g.FillEllipse(aHalo, aX - DarkPalette.Sf(1.7f, dpi), aY - DarkPalette.Sf(1.7f, dpi), hd, hd);
            }
            using (var aBrush = new SolidBrush(DarkPalette.WithAlpha(alertCol, alpha255)))
            {
                g.FillEllipse(aBrush, aX, aY, aDot, aDot);
            }
            statusW += aDot + DarkPalette.Sf(6f, dpi);
        }

        float modelX = badgeRect.Right + DarkPalette.Sf(6f, dpi);
        float modelW = Math.Max(DarkPalette.Sf(60f, dpi), area.Right - padX - statusW - DarkPalette.Sf(4f, dpi) - modelX);
        using (var modelFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
        using (var modelBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextPrimary, alpha255)))
        {
            g.DrawString(activeModel, modelFont, modelBrush, new RectangleF(modelX, y, modelW, row1H), sfL);
        }

        // ==================== 详情行 2：等效费用 & 缓存节省 / TTL ====================
        float row2Y = y + row1H + DarkPalette.Sf(6f, dpi);
        float lblH = DarkPalette.Sf(14f, dpi);
        float ttlW = DarkPalette.Sf(62f, dpi);
        float savedRight = area.Right - padX - ttlW - DarkPalette.Sf(12f, dpi);
        float savedLeft = padX + contentW * .36f;
        float valH = DarkPalette.Sf(17f, dpi);

        using (var lblFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Regular))
        using (var mutBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextSecondary, alpha255)))
        {
            g.DrawString("等效费用", lblFont, mutBrush, new RectangleF(padX, row2Y, contentW * 0.45f, lblH), sfL);
            g.DrawString("缓存节省", lblFont, mutBrush, new RectangleF(savedLeft, row2Y, savedRight - savedLeft, lblH), sfR);
            g.DrawString("预计剩余", lblFont, mutBrush, new RectangleF(area.Right - padX - ttlW, row2Y, ttlW, lblH), sfR);
        }

        string costText = ModelPricingService.FormatUsd(estCostUsd);
        using (var costFont = DarkPalette.CreateMonoPixelFont(13.2f, dpi, FontStyle.Bold))
        using (var costBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextPrimary, alpha255)))
        {
            g.DrawString(costText, costFont, costBrush, new RectangleF(padX, row2Y + lblH + DarkPalette.Sf(1f, dpi), contentW * .38f, valH), sfL);
        }

        string ttlShort = ttlRem > 0
            ? $"{(int)Math.Ceiling(ttlRem) / 60:D2}:{(int)Math.Ceiling(ttlRem) % 60:D2}"
            : "—";
        Color ttlCol = ttlRem > 60 ? DarkPalette.CyanAccent : ttlRem > 0 ? DarkPalette.WarningAmber : DarkPalette.TextMuted;
        float valRowY = row2Y + lblH + DarkPalette.Sf(1f, dpi);
        using (var ttlFont = DarkPalette.CreateMonoPixelFont(11f, dpi, FontStyle.Bold))
        {
            float tw = g.MeasureString(ttlShort, ttlFont, int.MaxValue, StringFormat.GenericTypographic).Width;
            float ttlPillW = Math.Max(DarkPalette.Sf(44f, dpi), tw + DarkPalette.Sf(8f, dpi));
            float ttlPillH = DarkPalette.Sf(14.5f, dpi);
            var ttlRect = new RectangleF(area.Right - padX - ttlPillW, valRowY + (valH - ttlPillH) * 0.5f, ttlPillW, ttlPillH);
            using var tBg = new SolidBrush(DarkPalette.WithAlpha(ttlCol, Math.Min(alpha255, DarkPalette.Current.IsLight ? 24 : 34)));
            using var tPen = new Pen(DarkPalette.WithAlpha(ttlCol, Math.Min(alpha255, 130)), 0.9f);
            var pillBg = DarkPalette.Blend(ttlCol, DarkPalette.HudBg, tBg.Color.A / 255f);
            using var tFg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.ReadableText(ttlCol, pillBg), alpha255));
            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            DarkPalette.FillRoundedRect(g, tBg, ttlRect, ttlPillH * 0.5f);
            DarkPalette.DrawRoundedRect(g, tPen, ttlRect, ttlPillH * 0.5f);
            g.DrawString(ttlShort, ttlFont, tFg, ttlRect, sfC);
        }

        string savedOnly = ModelPricingService.FormatUsd(savedUsd);
        Color savedCol = savedUsd > 0.004 ? DarkPalette.CacheHigh : DarkPalette.TextSecondary;
        using (var saveFont = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Bold))
        using (var saveBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.ReadableText(savedCol, DarkPalette.HudBg), alpha255)))
        {
            g.DrawString(savedOnly, saveFont, saveBrush, new RectangleF(savedLeft, valRowY, savedRight - savedLeft, valH), sfR);
        }

        // ==================== 详情行 3：实时速率 + 24h 趋势微折线 ====================
        float boxY = row2Y + lblH + valH + DarkPalette.Sf(7f, dpi);
        float boxH = Math.Max(DarkPalette.Sf(34f, dpi), area.Bottom - DarkPalette.Sf(8f, dpi) - boxY);
        if (boxH < DarkPalette.Sf(22f, dpi))
        {
            return;
        }

        var sparkBox = new RectangleF(padX, boxY, contentW, boxH);
        float boxRad = DarkPalette.Current.ShowHudCorners ? DarkPalette.Sf(3f, dpi) : DarkPalette.Sf(8f, dpi);

        using (var boxBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleBg, alpha255)))
        using (var boxPen = new Pen(DarkPalette.WithAlpha(DarkPalette.BorderSubtle, alpha255), 1f))
        {
            DarkPalette.FillRoundedRect(g, boxBg, sparkBox, boxRad);
            DarkPalette.DrawRoundedRect(g, boxPen, sparkBox, boxRad);
        }

        float boxPadX = DarkPalette.Sf(8f, dpi);
        float burnW = DarkPalette.Sf(112f, dpi);
        using (var tinyFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Regular))
        using (var mutBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextSecondary, alpha255)))
        {
            g.DrawString("实时速率", tinyFont, mutBrush, new RectangleF(sparkBox.X + boxPadX, sparkBox.Y + DarkPalette.Sf(2.0f, dpi), burnW, DarkPalette.Sf(14f, dpi)), sfL);
        }

        bool isBurning = burnRate >= 100.0;
        string burnText = isBurning
            ? $"{TokenAggregatorService.FormatTokens((long)Math.Round(burnRate), _unitMode)} tok/min"
            : snap?.Analytics is null ? "—" : burnRate > 0 ? "<100 tok/min" : "0 tok/min";
        Color burnCol = isBurning ? DarkPalette.WarningAmber : DarkPalette.TextSecondary;
        using (var burnFont = ContainsCjk(burnText)
            ? DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Bold)
            : DarkPalette.CreateMonoPixelFont(11f, dpi, FontStyle.Bold))
        using (var burnBrush = new SolidBrush(DarkPalette.WithAlpha(burnCol, alpha255)))
        {
            g.DrawString(burnText, burnFont, burnBrush, new RectangleF(sparkBox.X + boxPadX, sparkBox.Y + DarkPalette.Sf(15f, dpi), burnW + DarkPalette.Sf(12f, dpi), DarkPalette.Sf(15f, dpi)), sfL);
        }

        float sparkX = sparkBox.X + boxPadX + burnW + DarkPalette.Sf(8f, dpi);
        float sparkW = Math.Max(DarkPalette.Sf(44f, dpi), sparkBox.Right - boxPadX - sparkX);
        var sparkRect = new RectangleF(sparkX, sparkBox.Y + DarkPalette.Sf(6f, dpi), sparkW, boxH - DarkPalette.Sf(11f, dpi));
        PaintHourlySparkline(g, sparkRect, snap?.Analytics?.ByHour, dpi, alpha255);
    }

    private void PaintBottomCacheTtlBar(Graphics g, RectangleF cardRect, int dpi)
    {
        float barH = Math.Max(2f, DarkPalette.Sf(2f, dpi));
        float barY = cardRect.Bottom - barH;
        double remaining = GetRemainingTtlSeconds();
        double ratio = Math.Clamp(remaining / PromptCacheTtlSeconds, 0.0, 1.0);

        // 极淡底槽
        using (var trackBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 40 : 34)))
        {
            g.FillRectangle(trackBrush, cardRect.Left, barY, cardRect.Width, barH);
        }

        if (ratio <= 0.001)
        {
            return;
        }

        Color barColor = HudLayoutMath.ComputeCacheTtlBarColor(
            ratio,
            DarkPalette.LiveGreen,
            DarkPalette.WarningAmber,
            DarkPalette.TextMuted);

        float fillW = Math.Max(DarkPalette.Sf(4f, dpi), cardRect.Width * (float)ratio);
        using var fillBrush = new SolidBrush(barColor);
        g.FillRectangle(fillBrush, cardRect.Left, barY, fillW, barH);
    }

    private static GraphicsPath CreateStripPath(RectangleF rect, HudDockEdge edge, float radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return path;
        }

        float maxRadius = Math.Max(0f, Math.Min(rect.Width, rect.Height) * 0.5f);
        float r = Math.Clamp(radius, 0f, maxRadius);
        if (r <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }

        float d = r * 2f;
        switch (edge)
        {
            case HudDockEdge.Left:
                // 左侧平贴屏边，右侧上下圆角
                path.AddLine(rect.Left, rect.Top, rect.Right - r, rect.Top);
                path.AddArc(rect.Right - d, rect.Top, d, d, 270f, 90f);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
                path.AddLine(rect.Right - r, rect.Bottom, rect.Left, rect.Bottom);
                path.CloseFigure();
                return path;

            case HudDockEdge.Right:
                // 右侧平贴屏边，左侧上下圆角
                path.AddLine(rect.Right, rect.Bottom, rect.Left + r, rect.Bottom);
                path.AddArc(rect.Left, rect.Bottom - d, d, d, 90f, 90f);
                path.AddArc(rect.Left, rect.Top, d, d, 180f, 90f);
                path.AddLine(rect.Left + r, rect.Top, rect.Right, rect.Top);
                path.CloseFigure();
                return path;

            case HudDockEdge.Top:
                // 顶边平贴屏顶，底部左右圆角
                path.AddLine(rect.Left, rect.Top, rect.Right, rect.Top);
                path.AddLine(rect.Right, rect.Top, rect.Right, rect.Bottom - r);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
                path.AddArc(rect.Left, rect.Bottom - d, d, d, 90f, 90f);
                path.CloseFigure();
                return path;

            default:
                return DarkPalette.CreateRoundedRect(rect, r);
        }
    }

    private static void PaintHourlySparkline(
        Graphics g,
        RectangleF rect,
        IReadOnlyList<HourlyBucketSummary>? hours,
        int dpi,
        int alpha255)
    {
        if (hours is null || hours.Count == 0 || rect.Width <= 8f || rect.Height <= 6f)
        {
            using var flatPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, Math.Min(alpha255, 70)), 1.2f);
            g.DrawLine(flatPen, rect.Left, rect.Bottom - 2f, rect.Right, rect.Bottom - 2f);
            return;
        }

        int n = Math.Min(24, hours.Count);
        long maxVal = 0;
        int lastActiveIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (hours[i].TotalTokens > maxVal)
            {
                maxVal = hours[i].TotalTokens;
            }

            if (hours[i].TotalTokens > 0)
            {
                lastActiveIdx = i;
            }
        }

        Color lineColor = DarkPalette.Current.ShowHudCorners ? DarkPalette.Accent : DarkPalette.WarningAmber;
        if (maxVal <= 0)
        {
            using var flatPen = new Pen(DarkPalette.WithAlpha(lineColor, Math.Min(alpha255, 90)), 1.2f);
            g.DrawLine(flatPen, rect.Left, rect.Bottom - 2f, rect.Right, rect.Bottom - 2f);
            return;
        }

        var pts = new PointF[n];
        float stepX = n > 1 ? rect.Width / (n - 1) : rect.Width;
        float topPad = DarkPalette.Sf(5.0f, dpi);
        float bottomPad = DarkPalette.Sf(3.5f, dpi);
        float usableH = Math.Max(3f, rect.Height - topPad - bottomPad);

        for (int i = 0; i < n; i++)
        {
            float px = rect.Left + i * stepX;
            float ratio = (float)((double)hours[i].TotalTokens / maxVal);
            float py = rect.Bottom - bottomPad - ratio * usableH;
            pts[i] = new PointF(px, py);
        }

        using (var areaPath = new GraphicsPath())
        {
            areaPath.AddLine(pts[0].X, rect.Bottom, pts[0].X, pts[0].Y);
            if (pts.Length >= 3)
            {
                areaPath.AddCurve(pts, 0.35f);
            }
            else
            {
                areaPath.AddLines(pts);
            }

            areaPath.AddLine(pts[^1].X, pts[^1].Y, pts[^1].X, rect.Bottom);
            areaPath.CloseFigure();

            using var fill = new LinearGradientBrush(
                new PointF(rect.Left, rect.Top),
                new PointF(rect.Left, rect.Bottom),
                DarkPalette.WithAlpha(lineColor, Math.Min(alpha255, 72)),
                DarkPalette.WithAlpha(lineColor, 4));
            g.FillPath(fill, areaPath);
        }

        using (var pen = new Pen(DarkPalette.WithAlpha(lineColor, alpha255), DarkPalette.Sf(1.5f, dpi)) { LineJoin = LineJoin.Round })
        {
            if (pts.Length >= 3)
            {
                g.DrawCurve(pen, pts, 0.35f);
            }
            else
            {
                g.DrawLines(pen, pts);
            }
        }

        if (lastActiveIdx >= 0)
        {
            PointF endPt = pts[lastActiveIdx];
            float dotR = DarkPalette.Sf(2.2f, dpi);
            using var glow = new SolidBrush(DarkPalette.WithAlpha(lineColor, Math.Min(alpha255, 75)));
            using var core = new SolidBrush(DarkPalette.WithAlpha(lineColor, alpha255));
            g.FillEllipse(glow, endPt.X - dotR * 1.9f, endPt.Y - dotR * 1.9f, dotR * 3.8f, dotR * 3.8f);
            g.FillEllipse(core, endPt.X - dotR, endPt.Y - dotR, dotR * 2f, dotR * 2f);
        }
    }

    internal static void DrawSegmentedToolBar(
        Graphics g,
        RectangleF barRect,
        long agyTokens,
        long cdxTokens,
        long dshTokens,
        int dpi,
        long claudeCodeTokens = 0)
    {
        float radius = barRect.Height * 0.5f;
        using (var trackBrush = new SolidBrush(DarkPalette.TrackBg))
        {
            DarkPalette.FillRoundedRect(g, trackBrush, barRect, radius);
        }

        long sum = agyTokens + cdxTokens + dshTokens + claudeCodeTokens;
        if (sum <= 0 || barRect.Width <= 1f)
        {
            return;
        }

        (Color Color, long Value)[] rawSegments =
        [
            (DarkPalette.ToolAntigravity, agyTokens),
            (DarkPalette.ToolCodex, cdxTokens),
            (DarkPalette.ToolDsh, dshTokens),
            (DarkPalette.ToolClaudeCode, claudeCodeTokens)
        ];

        var active = rawSegments.Where(s => s.Value > 0).ToArray();
        if (active.Length == 0)
        {
            return;
        }

        float gap = active.Length > 1 ? DarkPalette.Sf(1.8f, dpi) : 0f;
        float availableW = Math.Max(1f, barRect.Width - gap * (active.Length - 1));
        float minSegW = Math.Min(DarkPalette.Sf(4f, dpi), availableW / active.Length);

        float[] widths = new float[active.Length];
        float totalAssigned = 0f;
        for (int i = 0; i < active.Length; i++)
        {
            float rawW = availableW * (float)((double)active[i].Value / sum);
            widths[i] = Math.Max(minSegW, rawW);
            totalAssigned += widths[i];
        }

        if (totalAssigned > availableW && totalAssigned > 0f)
        {
            float scale = availableW / totalAssigned;
            for (int i = 0; i < widths.Length; i++)
            {
                widths[i] *= scale;
            }
        }

        using var clipPath = DarkPalette.CreateRoundedRect(barRect, radius);
        GraphicsState state = g.Save();
        g.SetClip(clipPath);

        float curX = barRect.X;
        for (int i = 0; i < active.Length; i++)
        {
            float segW = i == active.Length - 1
                ? Math.Max(0f, barRect.Right - curX)
                : widths[i];

            using var segBrush = new SolidBrush(active[i].Color);
            g.FillRectangle(segBrush, curX, barRect.Y, segW, barRect.Height);
            curX += segW + gap;
        }

        g.Restore(state);
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char ch in text)
        {
            if (ch > 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private const int ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize(int cx, int cy)
    {
        public int Cx = cx;
        public int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref NativePoint pptDst,
        ref NativeSize psize,
        IntPtr hdcSrc,
        ref NativePoint pptSrc,
        int crKey,
        ref BlendFunction pblend,
        int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int DwmSetWindowAttributeLocal(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
