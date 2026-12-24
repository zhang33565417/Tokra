#nullable enable

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace TokenStatistic.UI.Win32;

/// <summary>
/// 悬浮窗 Win32 底层互操作封装：窗口样式、桌面层定位（兼容 Win10 & Win11 24H2）、
/// WinEventHook、鼠标穿透、Alt 临时交互探测以及全屏避让判定。
/// </summary>
internal static class HudWindowNative
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int GWLP_HWNDPARENT = -8;

    public const int WS_MINIMIZEBOX = 0x00020000;
    public const int WS_MAXIMIZEBOX = 0x00010000;
    public const int WS_SYSMENU = 0x00080000;

    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_APPWINDOW = 0x00040000;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int SC_MINIMIZE = 0xF020;

    public static readonly IntPtr HWND_TOP = IntPtr.Zero;
    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;
    public const uint SWP_NOOWNERZORDER = 0x0200;

    public const int SW_HIDE = 0;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_RESTORE = 9;

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    public const int VK_MENU = 0x12; // Alt 键

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint GA_ROOT = 2;

    public delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    public readonly record struct DesktopHandles(IntPtr HostWindow, IntPtr DefView, IntPtr WorkerW);

    public static DesktopHandles FindDesktopHost()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            // Win10 默认 & Win11 24H2 (RaisedDesktop): SHELLDLL_DefView 直接位于 Progman 下
            IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr childWorker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
                return new DesktopHandles(progman, defView, childWorker);
            }
        }

        // Win10 / Win11 23H2 动态壁纸/幻灯片模式: SHELLDLL_DefView 位于某个顶级 WorkerW 下
        IntPtr foundHost = IntPtr.Zero;
        IntPtr foundDefView = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            IntPtr dv = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero)
            {
                foundHost = hwnd;
                foundDefView = dv;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        if (foundHost != IntPtr.Zero)
        {
            return new DesktopHandles(foundHost, foundDefView, foundHost);
        }

        return new DesktopHandles(progman, IntPtr.Zero, IntPtr.Zero);
    }

    public static string GetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    public static bool IsDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        string cls = GetWindowClassName(hwnd);
        if (cls.Equals("Progman", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (cls.Equals("SysListView32", StringComparison.OrdinalIgnoreCase))
        {
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root != IntPtr.Zero && root != hwnd)
            {
                string rootCls = GetWindowClassName(root);
                return rootCls.Equals("Progman", StringComparison.OrdinalIgnoreCase)
                    || rootCls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    public static bool IsTaskbarWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        string cls = GetWindowClassName(hwnd);
        return cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("TrayShowDesktopButtonWClass", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsShellOverlayWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        string cls = GetWindowClassName(hwnd);
        return cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase);
    }

    public static IntPtr SetOwnerWindow(IntPtr hwnd, IntPtr ownerHwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, ownerHwnd);
    }

    public static IntPtr GetOwnerWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return GetWindowLongPtr(hwnd, GWLP_HWNDPARENT);
    }

    public static void SetClickThroughExStyle(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        long nextStyle = enabled
            ? (exStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT)
            : ((exStyle | WS_EX_LAYERED) & ~WS_EX_TRANSPARENT);

        if (nextStyle != exStyle)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(nextStyle));
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
    }

    public static void EnsureToolWindowNoMinimize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        long cleanedStyle = style & ~(long)(WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
        if (cleanedStyle != style)
        {
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(cleanedStyle));
        }

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        long desiredEx = (exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED) & ~(long)WS_EX_APPWINDOW;
        if (desiredEx != exStyle)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(desiredEx));
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
    }

    public static bool IsAltKeyPressed()
    {
        return (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
    }

    public static bool TryGetWindowBounds(IntPtr hwnd, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
            {
                Rectangle r = dwmRect.ToRectangle();
                if (r.Width > 0 && r.Height > 0)
                {
                    bounds = r;
                    return true;
                }
            }
        }
        catch
        {
            // 回退到 GetWindowRect
        }

        if (GetWindowRect(hwnd, out RECT rect))
        {
            Rectangle r = rect.ToRectangle();
            if (r.Width > 0 && r.Height > 0)
            {
                bounds = r;
                return true;
            }
        }

        return false;
    }

    public static bool IsForegroundWindowFullscreen(IntPtr selfHwnd, uint selfProcessId)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd || !IsWindowVisible(fg) || IsIconic(fg))
        {
            return false;
        }

        GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid == selfProcessId)
        {
            return false;
        }

        if (IsDesktopWindow(fg) || IsTaskbarWindow(fg) || IsShellOverlayWindow(fg))
        {
            return false;
        }

        if (!TryGetWindowBounds(fg, out Rectangle fgRect))
        {
            return false;
        }

        Screen screen = Screen.FromHandle(fg);
        return HudLayoutMath.IsWindowCoveringMonitor(fgRect, screen.Bounds);
    }

    public static uint GetProcessId(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return 0;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    public static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));
    }

    public static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        return IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowTitle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
}
