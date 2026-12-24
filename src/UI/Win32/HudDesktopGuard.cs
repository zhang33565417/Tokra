#nullable enable

using System;
using System.Windows.Forms;
using TokenStatistic.Models;

namespace TokenStatistic.UI.Win32;

/// <summary>
/// 悬浮窗层级与抗“显示桌面”守护器：
/// - 模式 A（贴在桌面）：定位 Progman / WorkerW 与 SHELLDLL_DefView，挂载桌面 Owner 并监听前台切换，
///   确保 Win+D / 显示桌面后留在壁纸与桌面图标之上、普通应用窗口之下（兼容 Win10 & Win11 24H2）；
/// - 模式 B（全局置顶）：启用 WS_EX_TOPMOST 并监听前台切换，桌面获焦时以 SWP_NOACTIVATE 立即拉回最顶层，
///   不消失、不闪烁、不抢占焦点。
/// </summary>
internal sealed class HudDesktopGuard : IDisposable
{
    private readonly Form _targetForm;
    private readonly uint _selfProcessId;
    private readonly HudWindowNative.WinEventDelegate _winEventCallback;
    private readonly System.Windows.Forms.Timer _reassertTimer;

    private IntPtr _foregroundHook;
    private IntPtr _minimizeHook;
    private IntPtr _boundDesktopHost;
    private HudPinMode _pinMode = HudPinMode.AlwaysOnTop;
    private bool _suppressedByFullscreen;
    private bool _isAttached;
    private bool _disposed;

    public HudPinMode PinMode => _pinMode;

    public HudDesktopGuard(Form targetForm)
    {
        _targetForm = targetForm ?? throw new ArgumentNullException(nameof(targetForm));
        _selfProcessId = (uint)Environment.ProcessId;
        _winEventCallback = OnWinEventReceived;

        _reassertTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _reassertTimer.Tick += (_, _) =>
        {
            _reassertTimer.Stop();
            if (!_disposed && _isAttached && !_suppressedByFullscreen)
            {
                ReconcileZOrder(fromDesktopEvent: false);
            }
        };
    }

    public void Attach(HudPinMode mode)
    {
        if (_disposed)
        {
            return;
        }

        _pinMode = mode;
        _isAttached = true;

        EnsureHooksInstalled();
        ApplyModeImmediate(mode);
    }

    public void SetMode(HudPinMode mode)
    {
        if (_disposed)
        {
            return;
        }

        _pinMode = mode;
        if (_isAttached)
        {
            EnsureHooksInstalled();
            ApplyModeImmediate(mode);
        }
    }

    public void SetFullscreenSuppressed(bool suppressed)
    {
        _suppressedByFullscreen = suppressed;
        if (!suppressed && _isAttached && !_disposed)
        {
            ApplyModeImmediate(_pinMode);
        }
    }

    /// <summary>
    /// Explorer 重启（TaskbarCreated）或显示配置变更后重新绑定桌面层与 Z 轴。
    /// </summary>
    public void HandleShellRestart()
    {
        if (_disposed || !_isAttached)
        {
            return;
        }

        _boundDesktopHost = IntPtr.Zero;
        if (!_suppressedByFullscreen)
        {
            ApplyModeImmediate(_pinMode);
            ScheduleReassert();
        }
    }

    /// <summary>
    /// 手动刷新一次当前模式的窗口层级（如窗口从隐藏恢复显示时调用）。
    /// </summary>
    public void ReapplyNow()
    {
        if (_disposed || !_isAttached || _suppressedByFullscreen)
        {
            return;
        }

        ApplyModeImmediate(_pinMode);
    }

    public bool IsForegroundWindowFullscreen()
    {
        if (_disposed || !_targetForm.IsHandleCreated)
        {
            return false;
        }

        return HudWindowNative.IsForegroundWindowFullscreen(_targetForm.Handle, _selfProcessId);
    }

    private void EnsureHooksInstalled()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = HudWindowNative.SetWinEventHook(
                HudWindowNative.EVENT_SYSTEM_FOREGROUND,
                HudWindowNative.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                HudWindowNative.WINEVENT_OUTOFCONTEXT | HudWindowNative.WINEVENT_SKIPOWNPROCESS);
        }

        if (_minimizeHook == IntPtr.Zero)
        {
            _minimizeHook = HudWindowNative.SetWinEventHook(
                HudWindowNative.EVENT_SYSTEM_MINIMIZESTART,
                HudWindowNative.EVENT_SYSTEM_MINIMIZESTART,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                HudWindowNative.WINEVENT_OUTOFCONTEXT | HudWindowNative.WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void ApplyModeImmediate(HudPinMode mode)
    {
        if (_disposed || _targetForm.IsDisposed || !_targetForm.IsHandleCreated)
        {
            return;
        }

        IntPtr hwnd = _targetForm.Handle;
        HudWindowNative.EnsureToolWindowNoMinimize(hwnd);

        if (mode == HudPinMode.AlwaysOnTop)
        {
            if (_boundDesktopHost != IntPtr.Zero || HudWindowNative.GetOwnerWindow(hwnd) != IntPtr.Zero)
            {
                HudWindowNative.SetOwnerWindow(hwnd, IntPtr.Zero);
                _boundDesktopHost = IntPtr.Zero;
            }

            if (_targetForm.Visible && !_suppressedByFullscreen)
            {
                RaiseTopMostNoActivate(hwnd);
            }
            return;
        }

        // 模式 A：贴在桌面（桌面挂件模式）
        EnsureDesktopOwnerBound(hwnd);

        // 先移除 TOPMOST 标记，再按当前前台窗口决定是浮在桌面之上还是压在普通窗口之下
        HudWindowNative.SetWindowPos(
            hwnd,
            HudWindowNative.HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            HudWindowNative.SWP_NOMOVE | HudWindowNative.SWP_NOSIZE | HudWindowNative.SWP_NOACTIVATE);

        if (_targetForm.Visible && !_suppressedByFullscreen)
        {
            ReconcileDesktopWidgetZOrder(hwnd, forceDesktopFront: false);
        }
    }

    private void EnsureDesktopOwnerBound(IntPtr hwnd)
    {
        var desktop = HudWindowNative.FindDesktopHost();
        if (desktop.HostWindow == IntPtr.Zero || !HudWindowNative.IsWindow(desktop.HostWindow))
        {
            return;
        }

        if (_boundDesktopHost != desktop.HostWindow || HudWindowNative.GetOwnerWindow(hwnd) != desktop.HostWindow)
        {
            HudWindowNative.SetOwnerWindow(hwnd, desktop.HostWindow);
            _boundDesktopHost = desktop.HostWindow;
        }
    }

    private void OnWinEventReceived(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwndEvent,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || !_isAttached || _suppressedByFullscreen || _targetForm.IsDisposed || !_targetForm.IsHandleCreated)
        {
            return;
        }

        if (!_targetForm.Visible)
        {
            return;
        }

        if (eventType == HudWindowNative.EVENT_SYSTEM_MINIMIZESTART)
        {
            // Win+D / Win+M 触发批量最小化时，做防消失校验与延时复核
            ReconcileZOrder(fromDesktopEvent: true);
            ScheduleReassert();
            return;
        }

        if (eventType == HudWindowNative.EVENT_SYSTEM_FOREGROUND)
        {
            IntPtr fg = hwndEvent != IntPtr.Zero ? hwndEvent : HudWindowNative.GetForegroundWindow();
            if (fg != IntPtr.Zero && HudWindowNative.GetProcessId(fg) == _selfProcessId)
            {
                return;
            }

            bool isDesktop = HudWindowNative.IsDesktopWindow(fg);
            bool isTaskbar = HudWindowNative.IsTaskbarWindow(fg);

            if (_pinMode == HudPinMode.AlwaysOnTop)
            {
                if (isDesktop || isTaskbar)
                {
                    RaiseTopMostNoActivate(_targetForm.Handle);
                    ScheduleReassert();
                }
            }
            else
            {
                if (isDesktop || isTaskbar)
                {
                    ReconcileZOrder(fromDesktopEvent: isDesktop);
                    ScheduleReassert();
                }
                else
                {
                    // 普通应用获焦：确保桌面挂件安静退居普通窗口之下、桌面图标之上
                    ReconcileZOrder(fromDesktopEvent: false);
                }
            }
        }
    }

    private void ReconcileZOrder(bool fromDesktopEvent)
    {
        if (_disposed || _targetForm.IsDisposed || !_targetForm.IsHandleCreated || !_targetForm.Visible || _suppressedByFullscreen)
        {
            return;
        }

        IntPtr hwnd = _targetForm.Handle;

        // 防止被异常最小化（如 Win+M / 某些第三方窗口管理器）
        if (HudWindowNative.IsIconic(hwnd))
        {
            HudWindowNative.ShowWindow(hwnd, HudWindowNative.SW_SHOWNOACTIVATE);
        }

        if (_pinMode == HudPinMode.AlwaysOnTop)
        {
            RaiseTopMostNoActivate(hwnd);
        }
        else
        {
            EnsureDesktopOwnerBound(hwnd);
            ReconcileDesktopWidgetZOrder(hwnd, forceDesktopFront: fromDesktopEvent);
        }
    }

    private void ReconcileDesktopWidgetZOrder(IntPtr hwnd, bool forceDesktopFront)
    {
        IntPtr fg = HudWindowNative.GetForegroundWindow();
        bool desktopActive = forceDesktopFront || HudWindowNative.IsDesktopWindow(fg);

        if (desktopActive)
        {
            // 桌面处于前景（点击桌面 / Win+D / 显示桌面）：
            // 先确保处于非 TOPMOST 层，再以 HWND_TOP + SWP_NOACTIVATE 浮于壁纸与桌面图标之上
            HudWindowNative.SetWindowPos(
                hwnd,
                HudWindowNative.HWND_NOTOPMOST,
                0,
                0,
                0,
                0,
                HudWindowNative.SWP_NOMOVE | HudWindowNative.SWP_NOSIZE | HudWindowNative.SWP_NOACTIVATE);

            HudWindowNative.SetWindowPos(
                hwnd,
                HudWindowNative.HWND_TOP,
                0,
                0,
                0,
                0,
                HudWindowNative.SWP_NOMOVE | HudWindowNative.SWP_NOSIZE | HudWindowNative.SWP_NOACTIVATE | HudWindowNative.SWP_SHOWWINDOW);
        }
        else if (!HudWindowNative.IsTaskbarWindow(fg) && !HudWindowNative.IsShellOverlayWindow(fg) && fg != IntPtr.Zero)
        {
            // 普通应用窗口在前台：因为 hwnd 是 desktopHost 的 Owned Window，
            // HWND_BOTTOM 会将其精准定位于普通应用窗口之下、壁纸与桌面图标之上
            HudWindowNative.SetWindowPos(
                hwnd,
                HudWindowNative.HWND_BOTTOM,
                0,
                0,
                0,
                0,
                HudWindowNative.SWP_NOMOVE | HudWindowNative.SWP_NOSIZE | HudWindowNative.SWP_NOACTIVATE);
        }
    }

    private static void RaiseTopMostNoActivate(IntPtr hwnd)
    {
        HudWindowNative.SetWindowPos(
            hwnd,
            HudWindowNative.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            HudWindowNative.SWP_NOMOVE | HudWindowNative.SWP_NOSIZE | HudWindowNative.SWP_NOACTIVATE | HudWindowNative.SWP_SHOWWINDOW);
    }

    private void ScheduleReassert()
    {
        if (_disposed)
        {
            return;
        }

        _reassertTimer.Stop();
        _reassertTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isAttached = false;
        _reassertTimer.Stop();
        _reassertTimer.Dispose();

        if (_foregroundHook != IntPtr.Zero)
        {
            HudWindowNative.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        if (_minimizeHook != IntPtr.Zero)
        {
            HudWindowNative.UnhookWinEvent(_minimizeHook);
            _minimizeHook = IntPtr.Zero;
        }

        if (!_targetForm.IsDisposed && _targetForm.IsHandleCreated && _boundDesktopHost != IntPtr.Zero)
        {
            HudWindowNative.SetOwnerWindow(_targetForm.Handle, IntPtr.Zero);
        }

        _boundDesktopHost = IntPtr.Zero;
    }
}
