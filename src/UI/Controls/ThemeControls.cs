#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;

namespace Tokra.UI.Controls;

internal sealed class HintTextBox : TextBox
{
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        const int wmPaint = 0x000F, wmPrintClient = 0x0318;
        if (m.Msg is not (wmPaint or wmPrintClient) || !IsHandleCreated || IsDisposed ||
            Focused || TextLength != 0 || !Enabled || PlaceholderText.Length == 0) return;

        // 系统默认的灰色占位符在深色输入框上太暗，按当前主题绘制；永远不写入 Text。
        using var g = m.Msg == wmPrintClient && m.WParam != IntPtr.Zero
            ? Graphics.FromHdc(m.WParam) : CreateGraphics();
        using var surface = new SolidBrush(BackColor);
        g.FillRectangle(surface, ClientRectangle);
        TextRenderer.DrawText(g, PlaceholderText, Font, ClientRectangle,
            DarkPalette.ReadableText(DarkPalette.TextMuted, BackColor),
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter
            | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}

public enum PillIconKind
{
    None,
    Overview,
    Heatmap,
    Projects,
    Share,
    ModelHealth,
    MiniHud,
    Calendar,
    Filter,
    Download,
    Settings,
    Theme,
    More,
    Alert,
    Check,
    ChevronDown,
    ChevronLeft,
    ChevronRight,
    Diagnostics
}

public enum WindowChromeKind
{
    Minimize,
    Maximize,
    Close
}

public enum PillDisplayDensity
{
    Full,
    Short,
    CompactDots
}

public sealed record SegmentItem<T>(
    T Value,
    string Label,
    string? ShortLabel = null,
    Func<Color>? DotColor = null,
    PillIconKind Icon = PillIconKind.None,
    string? ToolTipText = null,
    Func<Color?>? AlertDotColor = null);

/// <summary>
/// 主画布容器：离屏缓存应用底色、极光光晕与极客终端点阵背景，
/// 并向所有后代卡片提供零穿透 O(1) 像素级背景切片，彻底避免 WinForms Color.Transparent 递归重绘风暴。
/// </summary>
public sealed class AppCanvasPanel : Panel
{
    private Bitmap? _bgCache;
    private Size _bgCacheSize;
    private int _bgCacheDpi;
    private AppThemeSkin _bgCacheSkin;

    // 只限制面板排版，不改变滚轮作用范围、侧栏和窗口尺寸。
    internal static int ReadingInset(int width, int dpi)
        => Math.Max(0, (width - DarkPalette.S(1408, dpi)) / 2);

    public AppCanvasPanel()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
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

    public void InvalidateBackgroundCache()
    {
        DisposeBackgroundCache();
        Invalidate();
    }

    public static void PaintBackgroundFor(Control child, Graphics g, Rectangle clipRect)
    {
        if (clipRect.Width <= 0 || clipRect.Height <= 0)
        {
            return;
        }

        int offsetX = 0;
        int offsetY = 0;
        Control? cur = child;
        AppCanvasPanel? canvas = null;

        while (cur is not null)
        {
            if (cur is AppCanvasPanel found)
            {
                canvas = found;
                break;
            }

            offsetX += cur.Left;
            offsetY += cur.Top;
            cur = cur.Parent;
        }

        if (canvas is not null)
        {
            canvas.BlitBackgroundSlice(g, clipRect, offsetX, offsetY);
            return;
        }

        using var fallback = new SolidBrush(DarkPalette.WindowBg);
        g.FillRectangle(fallback, clipRect);
    }

    /// <summary>
    /// 通用高速不透明宿主背景填充：位于 AppCanvasPanel 内时直接 O(1) 切片贴图，
    /// 否则使用直接父容器底色（如 AppHeaderBar 或模态对话框），彻底取代低效的 WinForms 透明背景模拟。
    /// </summary>
    public static void PaintHostBackgroundFor(Control child, Graphics g, Rectangle clipRect)
    {
        if (clipRect.Width <= 0 || clipRect.Height <= 0)
        {
            return;
        }

        int offsetX = 0;
        int offsetY = 0;
        Control? cur = child;
        AppCanvasPanel? canvas = null;

        while (cur is not null)
        {
            if (cur is AppCanvasPanel found)
            {
                canvas = found;
                break;
            }

            offsetX += cur.Left;
            offsetY += cur.Top;
            cur = cur.Parent;
        }

        if (canvas is not null)
        {
            canvas.BlitBackgroundSlice(g, clipRect, offsetX, offsetY);
            return;
        }

        Color parentBg = child.Parent is { BackColor.A: > 0 } p ? p.BackColor : DarkPalette.WindowBg;
        using var fallback = new SolidBrush(parentBg);
        g.FillRectangle(fallback, clipRect);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        BlitBackgroundSlice(e.Graphics, e.ClipRectangle, 0, 0);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_bgCacheSize != ClientSize)
        {
            DisposeBackgroundCache();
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
            DisposeBackgroundCache();
        }

        base.Dispose(disposing);
    }

    private void BlitBackgroundSlice(Graphics g, Rectangle destClip, int offsetX, int offsetY)
    {
        if (destClip.Width <= 0 || destClip.Height <= 0)
        {
            return;
        }

        Bitmap? cache = EnsureBackgroundCache();
        if (cache is null)
        {
            using var fallback = new SolidBrush(DarkPalette.WindowBg);
            g.FillRectangle(fallback, destClip);
            return;
        }

        var srcRect = new Rectangle(offsetX + destClip.X, offsetY + destClip.Y, destClip.Width, destClip.Height);
        var cacheBounds = new Rectangle(0, 0, cache.Width, cache.Height);
        var validSrc = Rectangle.Intersect(srcRect, cacheBounds);

        if (validSrc != srcRect)
        {
            using var fallback = new SolidBrush(DarkPalette.WindowBg);
            g.FillRectangle(fallback, destClip);
        }

        if (validSrc.Width <= 0 || validSrc.Height <= 0)
        {
            return;
        }

        var validDest = new Rectangle(
            destClip.X + (validSrc.X - srcRect.X),
            destClip.Y + (validSrc.Y - srcRect.Y),
            validSrc.Width,
            validSrc.Height);

        GraphicsState state = g.Save();
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.None;
        g.SmoothingMode = SmoothingMode.None;
        g.DrawImage(cache, validDest, validSrc, GraphicsUnit.Pixel);
        g.Restore(state);
    }

    private Bitmap? EnsureBackgroundCache()
    {
        Size size = ClientSize;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return null;
        }

        int dpi = DeviceDpi;
        AppThemeSkin skin = DarkPalette.CurrentSkin;
        if (_bgCache is not null
            && _bgCacheSize == size
            && _bgCacheDpi == dpi
            && _bgCacheSkin == skin)
        {
            return _bgCache;
        }

        DisposeBackgroundCache();

        var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var bg = Graphics.FromImage(bmp))
        {
            DarkPalette.PaintAppBackground(bg, new Rectangle(0, 0, size.Width, size.Height), dpi);
        }

        _bgCache = bmp;
        _bgCacheSize = size;
        _bgCacheDpi = dpi;
        _bgCacheSkin = skin;
        return _bgCache;
    }

    private void DisposeBackgroundCache()
    {
        if (_bgCache is not null)
        {
            _bgCache.Dispose();
            _bgCache = null;
            _bgCacheSize = Size.Empty;
        }
    }
}

/// <summary>
/// WinForms 高帧率垂直滚动与原子位移辅助工具：
/// 1) BeginDeferWindowPos + WM_SETREDRAW 一次性移动所有卡片并同步单帧提交，根治滚动撕裂与残影；
/// 2) 按鼠标/触控板真实 wheelDelta 比例换算像素步进并累计余量；
/// 3) 为长列表提供可见裁剪区计算，跳过滚出视口的不可见行绘制。
/// </summary>
public static class ScrollPerformanceHelper
{
    public const int WsClipChildren = 0x02000000;

    private const int WM_SETREDRAW = 0x000B;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_UPDATENOW = 0x0100;

    /// <summary>
    /// 在控件尚处于隐藏状态时将其原生 Z-Order 调整至顶层（不触发重绘与 Dock 布局抖动）。
    /// </summary>
    public static void BringToTopWithoutRedraw(Control control)
    {
        if (!control.IsHandleCreated)
        {
            return;
        }

        SetWindowPos(
            control.Handle,
            IntPtr.Zero, // HWND_TOP
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW);
    }

    /// <summary>
    /// 同步完成指定控件及其子控件的立即重绘（不发 WM_SETREDRAW、不发 RDW_ERASE，避免闪烁或篡改 WS_VISIBLE）。
    /// </summary>
    public static void PaintImmediatelyWithoutErase(Control control)
    {
        if (!control.IsHandleCreated)
        {
            return;
        }

        RedrawWindow(control.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
    }

    public static int ComputeWheelStepPx(int wheelDelta, int dpi, ref double remainder, float pixelsPerNotch = 84f)
    {
        if (wheelDelta == 0)
        {
            return 0;
        }

        double raw = -(wheelDelta / 120.0) * DarkPalette.Sf(pixelsPerNotch, dpi) + remainder;
        int step = (int)Math.Truncate(raw);
        remainder = raw - step;
        return step;
    }

    public static void MoveChildrenAtomically(Control host, ReadOnlySpan<(Control Child, int Top)> moves)
    {
        if (moves.Length == 0)
        {
            return;
        }

        bool canUseNative = host.IsHandleCreated && host.Visible;
        if (canUseNative)
        {
            for (int i = 0; i < moves.Length; i++)
            {
                if (!moves[i].Child.IsHandleCreated)
                {
                    canUseNative = false;
                    break;
                }
            }
        }

        if (!canUseNative)
        {
            host.SuspendLayout();
            try
            {
                for (int i = 0; i < moves.Length; i++)
                {
                    if (moves[i].Child.Top != moves[i].Top)
                    {
                        moves[i].Child.Top = moves[i].Top;
                    }
                }
            }
            finally
            {
                host.ResumeLayout(false);
            }

            host.Invalidate(true);
            return;
        }

        SendMessage(host.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        try
        {
            IntPtr hdwp = BeginDeferWindowPos(moves.Length);
            if (hdwp != IntPtr.Zero)
            {
                for (int i = 0; i < moves.Length; i++)
                {
                    var (child, top) = moves[i];
                    if (child.Top == top)
                    {
                        continue;
                    }

                    IntPtr next = DeferWindowPos(
                        hdwp,
                        child.Handle,
                        IntPtr.Zero,
                        child.Left,
                        top,
                        0,
                        0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
                    if (next == IntPtr.Zero)
                    {
                        hdwp = IntPtr.Zero;
                        break;
                    }

                    hdwp = next;
                }

                if (hdwp != IntPtr.Zero)
                {
                    EndDeferWindowPos(hdwp);
                }
            }
            else
            {
                for (int i = 0; i < moves.Length; i++)
                {
                    if (moves[i].Child.Top != moves[i].Top)
                    {
                        moves[i].Child.Top = moves[i].Top;
                    }
                }
            }
        }
        finally
        {
            SendMessage(host.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
        }

        RedrawWindow(host.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
    }

    public static RectangleF GetVisibleLocalBounds(Control child, Rectangle paintClip)
    {
        Rectangle visible = paintClip;
        if (child.Parent is Control parent)
        {
            var parentRectInChild = new Rectangle(-child.Left, -child.Top, parent.ClientSize.Width, parent.ClientSize.Height);
            visible = Rectangle.Intersect(visible, parentRectInChild);
        }

        return visible;
    }

    /// <summary>
    /// 贴边子控件（顶栏 / 主画布）在紧贴无边框主窗体 6px 缩放边缘时向父窗体透传 WM_NCHITTEST，
    /// 避免子控件吞掉父窗体的四周/四角拖拽缩放热区。
    /// </summary>
    public static bool TryPassthroughFormResizeHitTest(Control child, ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;

        if (m.Msg != WM_NCHITTEST)
        {
            return false;
        }

        Form? form = child.FindForm();
        if (form is null || form.WindowState != FormWindowState.Normal || !form.IsHandleCreated)
        {
            return false;
        }

        long lp = m.LParam.ToInt64();
        int screenX = unchecked((short)(lp & 0xFFFF));
        int screenY = unchecked((short)((lp >> 16) & 0xFFFF));
        Point pt = form.PointToClient(new Point(screenX, screenY));
        int grip = DarkPalette.S(6f, form.DeviceDpi);

        bool nearEdge = pt.X <= grip
            || pt.X >= form.ClientSize.Width - grip
            || pt.Y <= grip
            || pt.Y >= form.ClientSize.Height - grip;
        if (!nearEdge)
        {
            return false;
        }

        m.Result = (IntPtr)HTTRANSPARENT;
        return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr BeginDeferWindowPos(int nNumWindows);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr DeferWindowPos(
        IntPtr hWinPosInfo,
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
}

/// <summary>
/// 透明双缓冲表格布局容器，确保内部 Bento 卡片四角自然透出主画布的极光与点阵底纹。
/// </summary>
public sealed class TransparentTableLayoutPanel : TableLayoutPanel
{
    public TransparentTableLayoutPanel()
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

/// <summary>
/// 通用 Bento 卡片容器：自动跟随 5 套主题圆角、描边、Hover 高亮与极客终端 HUD 四角角标。
/// </summary>
public class BentoCardPanel : Panel
{
    private bool _hovered;

    public bool EnableHoverBorder { get; set; } = true;
    public Color? CustomSurfaceColor { get; set; }

    public BentoCardPanel()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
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

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (EnableHoverBorder && !_hovered)
        {
            _hovered = true;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered && !ClientRectangle.Contains(PointToClient(Cursor.Position)))
        {
            _hovered = false;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int dpi = DeviceDpi;
        float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(2f, Height - 1f - shadowPad));
        DarkPalette.PaintBentoCard(e.Graphics, rect, dpi, hovered: EnableHoverBorder && _hovered, customBg: CustomSurfaceColor);
    }
}

/// <summary>
/// 多态胶囊分段条：支持普通文字、彩色圆点、矢量导航图标以及窄屏自缩略显示。
/// </summary>
public sealed class SegmentedPillBar<T> : Control where T : notnull
{
    private readonly IReadOnlyList<SegmentItem<T>> _items;
    private readonly List<RectangleF> _itemRects = [];
    private readonly ThemedToolTip? _toolTip;
    private T _selectedValue;
    private int _hoveredIndex = -1;
    private int _lastTipIndex = -1;

    public PillDisplayDensity Density { get; set; } = PillDisplayDensity.Full;
    public float FontLogicalPx { get; set; } = 11.4f;
    public float HorizontalItemPadPx { get; set; } = 10.5f;

    public event Action<T>? SelectionChanged;

    public T SelectedValue
    {
        get => _selectedValue;
        set
        {
            if (!EqualityComparer<T>.Default.Equals(_selectedValue, value))
            {
                _selectedValue = value;
                Invalidate();
            }
        }
    }

    public SegmentedPillBar(IReadOnlyList<SegmentItem<T>> items, T initialValue, ThemedToolTip? sharedToolTip = null)
    {
        _items = items;
        _selectedValue = initialValue;
        _toolTip = sharedToolTip;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = DarkPalette.WindowBg;
    }

    public bool OnCardSurface { get; init; }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (OnCardSurface) e.Graphics.Clear(DarkPalette.Surface);
        else AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    public Size GetPreferredBarSize(int height)
    {
        int dpi = DeviceDpi;
        float padOuter = DarkPalette.Sf(3.5f, dpi);
        float segGap = DarkPalette.Sf(2.5f, dpi);
        float totalW = padOuter * 2f;

        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var boldFont = DarkPalette.CreateUiPixelFont(FontLogicalPx, dpi, FontStyle.Bold);

        for (int i = 0; i < _items.Count; i++)
        {
            totalW += MeasureSegmentWidth(g, boldFont, _items[i], i, dpi);
            if (i > 0)
            {
                totalW += segGap;
            }
        }

        return new Size((int)Math.Ceiling(totalW), height);
    }

    private string ResolveLabel(SegmentItem<T> item, bool isSelected)
    {
        return Density switch
        {
            PillDisplayDensity.Short => item.ShortLabel ?? item.Label,
            PillDisplayDensity.CompactDots when item.DotColor is not null && !isSelected => string.Empty,
            PillDisplayDensity.CompactDots => item.ShortLabel ?? item.Label,
            _ => item.Label
        };
    }

    private float MeasureSegmentWidth(Graphics g, Font measureFont, SegmentItem<T> item, int index, int dpi)
    {
        bool isSelected = EqualityComparer<T>.Default.Equals(item.Value, _selectedValue);
        string text = ResolveLabel(item, isSelected);
        bool hasText = !string.IsNullOrEmpty(text);

        float padX = hasText
            ? DarkPalette.Sf(Density == PillDisplayDensity.Full ? HorizontalItemPadPx : Math.Max(4f, HorizontalItemPadPx - 2.2f), dpi)
            : DarkPalette.Sf(7.5f, dpi);

        float prefixW = 0f;
        if (item.Icon != PillIconKind.None)
        {
            prefixW = DarkPalette.Sf(12.5f, dpi) + (hasText ? DarkPalette.Sf(5.5f, dpi) : 0f);
        }
        else if (item.DotColor is not null)
        {
            prefixW = DarkPalette.Sf(6.5f, dpi) + (hasText ? DarkPalette.Sf(5f, dpi) : 0f);
        }

        float textW = hasText
            ? g.MeasureString(text, measureFont, 260, StringFormat.GenericTypographic).Width
            : 0f;

        float alertW = item.AlertDotColor?.Invoke().HasValue == true
            ? DarkPalette.Sf(10f, dpi)
            : 0f;

        return padX * 2f + prefixW + textW + alertW;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        var outer = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float outerR = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

        using (var bg = new SolidBrush(DarkPalette.SubtleBg))
        using (var border = new Pen(DarkPalette.Border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, outer, outerR);
            DarkPalette.DrawRoundedRect(g, border, outer, outerR);
        }

        float padOuter = DarkPalette.Sf(3.5f, dpi);
        float segGap = DarkPalette.Sf(2.5f, dpi);
        float innerH = Math.Max(14f, Height - padOuter * 2f);
        float innerR = Math.Max(2f, outerR - DarkPalette.Sf(2.8f, dpi));

        _itemRects.Clear();
        float curX = padOuter;

        using var regFont = DarkPalette.CreateUiPixelFont(FontLogicalPx, dpi, FontStyle.Regular);
        using var boldFont = DarkPalette.CreateUiPixelFont(FontLogicalPx, dpi, FontStyle.Bold);

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            bool isSelected = EqualityComparer<T>.Default.Equals(item.Value, _selectedValue);
            bool isHover = i == _hoveredIndex;
            string text = ResolveLabel(item, isSelected);
            bool hasText = !string.IsNullOrEmpty(text);

            float segW = MeasureSegmentWidth(g, boldFont, item, i, dpi);
            if (i == _items.Count - 1)
            {
                segW = Math.Max(segW, Width - padOuter - curX);
            }

            var rect = new RectangleF(curX, padOuter, segW, innerH);
            _itemRects.Add(rect);

            if (isSelected)
            {
                using var selBg = new SolidBrush(DarkPalette.PillActiveBg);
                using var selBorder = new Pen(DarkPalette.PillActiveBorder, 1f);
                DarkPalette.FillRoundedRect(g, selBg, rect, innerR);
                DarkPalette.DrawRoundedRect(g, selBorder, rect, innerR);
            }
            else if (isHover)
            {
                using var hovBg = new SolidBrush(DarkPalette.SubtleHover);
                DarkPalette.FillRoundedRect(g, hovBg, rect, innerR);
            }

            Color fg = isSelected
                ? DarkPalette.PillActiveText
                : isHover
                    ? DarkPalette.TextPrimary
                    : DarkPalette.TextSecondary;

            Font font = isSelected ? boldFont : regFont;
            float textW = hasText
                ? g.MeasureString(text, font, 260, StringFormat.GenericTypographic).Width
                : 0f;

            float iconSize = DarkPalette.Sf(12f, dpi);
            float dotSize = DarkPalette.Sf(6.5f, dpi);
            float gap = hasText ? DarkPalette.Sf(5.2f, dpi) : 0f;
            float visualW = item.Icon != PillIconKind.None
                ? iconSize + gap
                : item.DotColor is not null
                    ? dotSize + gap
                    : 0f;

            Color? alertColor = item.AlertDotColor?.Invoke();
            float alertDotD = DarkPalette.Sf(5.6f, dpi);
            float alertTailW = alertColor.HasValue ? (DarkPalette.Sf(4.5f, dpi) + alertDotD) : 0f;

            float contentW = visualW + textW + alertTailW;
            float startX = rect.X + (rect.Width - contentW) * 0.5f;

            if (item.Icon != PillIconKind.None)
            {
                var iconRect = new RectangleF(startX, rect.Y + (rect.Height - iconSize) * 0.5f, iconSize, iconSize);
                PillIconRenderer.DrawIcon(g, item.Icon, iconRect, fg, dpi);
                startX += iconSize + gap;
            }
            else if (item.DotColor is not null)
            {
                Color dot = item.DotColor();
                float dy = rect.Y + (rect.Height - dotSize) * 0.5f;
                if (isSelected)
                {
                    float halo = dotSize + DarkPalette.Sf(3f, dpi);
                    using var haloBrush = new SolidBrush(DarkPalette.WithAlpha(dot, 60));
                    g.FillEllipse(haloBrush, startX - DarkPalette.Sf(1.5f, dpi), dy - DarkPalette.Sf(1.5f, dpi), halo, halo);
                }

                using var dotBrush = new SolidBrush(dot);
                g.FillEllipse(dotBrush, startX, dy, dotSize, dotSize);
                if (DarkPalette.Current.IsLight)
                {
                    using var dotRing = new Pen(DarkPalette.WithAlpha(Color.Black, 38), 0.9f);
                    g.DrawEllipse(dotRing, startX, dy, dotSize, dotSize);
                }
                startX += dotSize + gap;
            }

            if (hasText)
            {
                using var textBrush = new SolidBrush(fg);
                using var sf = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(text, font, textBrush, new RectangleF(startX, rect.Y, Math.Max(4f, rect.Right - startX), rect.Height), sf);
                startX += textW;
            }

            if (alertColor.HasValue)
            {
                float adx = startX + DarkPalette.Sf(4.5f, dpi);
                float ady = rect.Y + (rect.Height - alertDotD) * 0.5f;
                float halo = alertDotD + DarkPalette.Sf(3.2f, dpi);
                using var hb = new SolidBrush(DarkPalette.WithAlpha(alertColor.Value, 65));
                g.FillEllipse(hb, adx - DarkPalette.Sf(1.6f, dpi), ady - DarkPalette.Sf(1.6f, dpi), halo, halo);
                using var ab = new SolidBrush(alertColor.Value);
                g.FillEllipse(ab, adx, ady, alertDotD, alertDotD);
            }

            curX += segW + segGap;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitTest(e.Location);
        if (idx != _hoveredIndex)
        {
            _hoveredIndex = idx;
            Invalidate();
        }

        if (_toolTip is not null && idx != _lastTipIndex)
        {
            _lastTipIndex = idx;
            string tip = (idx >= 0 && idx < _items.Count)
                ? (_items[idx].ToolTipText ?? _items[idx].Label)
                : string.Empty;
            _toolTip.SetToolTip(this, tip);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            _lastTipIndex = -1;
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

        int idx = HitTest(e.Location);
        if (idx >= 0 && idx < _items.Count)
        {
            T picked = _items[idx].Value;
            if (!EqualityComparer<T>.Default.Equals(picked, _selectedValue))
            {
                _selectedValue = picked;
                Invalidate();
                SelectionChanged?.Invoke(picked);
            }
        }
    }

    private int HitTest(Point pt)
    {
        for (int i = 0; i < _itemRects.Count; i++)
        {
            if (_itemRects[i].Contains(pt))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>
/// 顶栏胶囊按钮（支持前缀图标、色点与激活态高亮边框，例如「迷你悬浮窗」「万/亿」）。
/// </summary>
public sealed class PillActionButton : Control
{
    private bool _hovered;
    private bool _pressed;
    private bool _isActive;

    public PillIconKind Icon { get; set; } = PillIconKind.None;
    public Func<Color>? IconColor { get; set; }
    public bool UseMonoFont { get; set; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                Invalidate();
            }
        }
    }

    public PillActionButton()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = DarkPalette.WindowBg;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    public Size GetPreferredButtonSize(int height)
    {
        int dpi = DeviceDpi;
        float padX = DarkPalette.Sf(11f, dpi);
        float iconW = Icon != PillIconKind.None ? DarkPalette.Sf(13f, dpi) + DarkPalette.Sf(5.5f, dpi) : 0f;

        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var font = UseMonoFont
            ? DarkPalette.CreateMonoPixelFont(11.1f, dpi, FontStyle.Bold)
            : DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
        float textW = string.IsNullOrEmpty(Text)
            ? 0f
            : g.MeasureString(Text, font, 220, StringFormat.GenericTypographic).Width;

        return new Size((int)Math.Ceiling(padX * 2f + iconW + textW), height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

        Color fill = _pressed
            ? DarkPalette.SurfacePressed
            : _isActive
                ? DarkPalette.PillActiveBg
                : _hovered
                    ? DarkPalette.SubtleHover
                    : DarkPalette.SubtleBg;

        Color border = _isActive
            ? DarkPalette.PillActiveBorder
            : _hovered
                ? DarkPalette.BorderHover
                : DarkPalette.Border;

        using (var bg = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, pen, rect, r);
        }

        using var font = UseMonoFont
            ? DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Bold)
            : DarkPalette.CreateUiPixelFont(12f, dpi, _isActive ? FontStyle.Bold : FontStyle.Regular);

        float textW = string.IsNullOrEmpty(Text)
            ? 0f
            : g.MeasureString(Text, font, 220, StringFormat.GenericTypographic).Width;
        float iconSize = DarkPalette.Sf(12.5f, dpi);
        float iconGap = (Icon != PillIconKind.None && !string.IsNullOrEmpty(Text)) ? DarkPalette.Sf(5.5f, dpi) : 0f;
        float totalW = (Icon != PillIconKind.None ? iconSize : 0f) + iconGap + textW;
        float startX = (Width - totalW) * 0.5f;

        Color textFg = _isActive
            ? DarkPalette.PillActiveText
            : _hovered
                ? DarkPalette.TextPrimary
                : DarkPalette.TextSecondary;

        if (Icon != PillIconKind.None)
        {
            Color ic = IconColor?.Invoke() ?? textFg;
            var iconRect = new RectangleF(startX, (Height - iconSize) * 0.5f, iconSize, iconSize);
            PillIconRenderer.DrawIcon(g, Icon, iconRect, ic, dpi);
            startX += iconSize + iconGap;
        }

        if (!string.IsNullOrEmpty(Text))
        {
            using var textBrush = new SolidBrush(textFg);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(Text, font, textBrush, new RectangleF(startX, 0f, Math.Max(4f, Width - startX), Height), sf);
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
}

/// <summary>
/// 刷新图标按钮（支持刷新中旋转动画）。
/// </summary>
public sealed class RefreshIconButton : Control
{
    private readonly System.Windows.Forms.Timer _spinTimer;
    private float _spinAngle;
    private bool _hovered;
    private bool _pressed;
    private bool _isSpinning;

    public bool IsSpinning
    {
        get => _isSpinning;
        set
        {
            if (_isSpinning == value)
            {
                return;
            }

            _isSpinning = value;
            if (_isSpinning)
            {
                _spinTimer.Start();
            }
            else
            {
                _spinTimer.Stop();
                _spinAngle = 0f;
            }

            Invalidate();
        }
    }

    public RefreshIconButton()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.SupportsTransparentBackColor
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;

        _spinTimer = new System.Windows.Forms.Timer { Interval = 32 };
        _spinTimer.Tick += (_, _) =>
        {
            _spinAngle = (_spinAngle + 24f) % 360f;
            Invalidate();
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _spinTimer.Stop();
            _spinTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

        Color fill = !Enabled
            ? DarkPalette.SubtleBg
            : _pressed
                ? DarkPalette.SurfacePressed
                : _hovered
                    ? DarkPalette.SubtleHover
                    : DarkPalette.SubtleBg;
        Color border = _hovered && Enabled ? DarkPalette.BorderHover : DarkPalette.Border;

        using (var bg = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, pen, rect, r);
        }

        float cx = Width * 0.5f;
        float cy = Height * 0.5f;
        float iconSize = DarkPalette.Sf(12.5f, dpi);

        GraphicsState state = g.Save();
        if (_spinAngle > 0.1f)
        {
            g.TranslateTransform(cx, cy);
            g.RotateTransform(_spinAngle);
            g.TranslateTransform(-cx, -cy);
        }

        var arcRect = new RectangleF(cx - iconSize * 0.5f, cy - iconSize * 0.5f, iconSize, iconSize);
        Color glyphColor = _isSpinning
            ? DarkPalette.Accent
            : !Enabled
                ? DarkPalette.TextMuted
                : _hovered
                    ? DarkPalette.Accent
                    : DarkPalette.TextSecondary;

        using var iconPen = new Pen(glyphColor, Math.Max(1.4f, DarkPalette.Sf(1.6f, dpi)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(iconPen, arcRect, 35f, 275f);

        float ax = arcRect.Right - DarkPalette.Sf(1.2f, dpi);
        float ay = arcRect.Y + iconSize * 0.30f;
        float arrow = DarkPalette.Sf(3.1f, dpi);
        g.DrawLine(iconPen, ax, ay, ax - arrow, ay - DarkPalette.Sf(0.6f, dpi));
        g.DrawLine(iconPen, ax, ay, ax + DarkPalette.Sf(0.4f, dpi), ay - arrow);

        g.Restore(state);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
}

/// <summary>
/// 无边框桌面窗口控制按钮（最小化 / 最大化还原 / 关闭）。
/// </summary>
public sealed class WindowChromeButton : Control
{
    private readonly WindowChromeKind _kind;
    private bool _hovered;
    private bool _pressed;
    private bool _isMaximized;

    public bool IsMaximized
    {
        get => _isMaximized;
        set
        {
            if (_isMaximized != value)
            {
                _isMaximized = value;
                Invalidate();
            }
        }
    }

    public WindowChromeButton(WindowChromeKind kind)
    {
        _kind = kind;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = DarkPalette.WindowBg;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float r = DarkPalette.Sf(DarkPalette.ControlRadius - 1f, dpi);

        if (_hovered || _pressed)
        {
            Color bg = _kind == WindowChromeKind.Close
                ? DarkPalette.WithAlpha(DarkPalette.DangerRed, _pressed ? 75 : 46)
                : (_pressed ? DarkPalette.SurfacePressed : DarkPalette.SubtleHover);
            using var brush = new SolidBrush(bg);
            DarkPalette.FillRoundedRect(g, brush, rect, r);
        }

        Color fg = _kind == WindowChromeKind.Close && _hovered
            ? DarkPalette.DangerRed
            : _hovered
                ? DarkPalette.TextPrimary
                : DarkPalette.TextMuted;

        using var pen = new Pen(fg, Math.Max(1.3f, DarkPalette.Sf(1.45f, dpi)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        float cx = Width * 0.5f;
        float cy = Height * 0.5f;

        switch (_kind)
        {
            case WindowChromeKind.Minimize:
            {
                float half = DarkPalette.Sf(5f, dpi);
                g.DrawLine(pen, cx - half, cy, cx + half, cy);
                break;
            }
            case WindowChromeKind.Maximize:
            {
                if (_isMaximized)
                {
                    float s = DarkPalette.Sf(7.5f, dpi);
                    float off = DarkPalette.Sf(2.2f, dpi);
                    var front = new RectangleF(cx - s * 0.5f - off * 0.4f, cy - s * 0.5f + off * 0.4f, s, s);
                    DarkPalette.DrawRoundedRect(g, pen, front, DarkPalette.Sf(1.2f, dpi));
                    g.DrawLine(pen, front.Left + off, front.Top - off, front.Right + off, front.Top - off);
                    g.DrawLine(pen, front.Right + off, front.Top - off, front.Right + off, front.Bottom - off);
                }
                else
                {
                    float s = DarkPalette.Sf(9f, dpi);
                    var box = new RectangleF(cx - s * 0.5f, cy - s * 0.5f, s, s);
                    DarkPalette.DrawRoundedRect(g, pen, box, DarkPalette.Sf(1.8f, dpi));
                }
                break;
            }
            case WindowChromeKind.Close:
            {
                float half = DarkPalette.Sf(4.5f, dpi);
                g.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
                g.DrawLine(pen, cx + half, cy - half, cx - half, cy + half);
                break;
            }
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
}

/// <summary>
/// 极简矢量图标绘制器（对应原型顶栏 4 个导航图标与迷你悬浮窗图标）。
/// </summary>
public static class PillIconRenderer
{
    public static void DrawIcon(Graphics g, PillIconKind kind, RectangleF r, Color color, int dpi)
    {
        float stroke = Math.Max(1.25f, DarkPalette.Sf(1.35f, dpi));
        using var pen = new Pen(color, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        switch (kind)
        {
            case PillIconKind.Overview:
            {
                float gap = r.Width * 0.16f;
                float cell = (r.Width - gap) * 0.5f;
                float rad = DarkPalette.Sf(1.2f, dpi);
                DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X, r.Y, cell, cell), rad);
                DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X + cell + gap, r.Y, cell, cell), rad);
                DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X, r.Y + cell + gap, cell, cell), rad);
                DarkPalette.DrawRoundedRect(g, pen, new RectangleF(r.X + cell + gap, r.Y + cell + gap, cell, cell), rad);
                break;
            }
            case PillIconKind.Heatmap:
            {
                var box = new RectangleF(r.X, r.Y + r.Height * 0.14f, r.Width, r.Height * 0.84f);
                DarkPalette.DrawRoundedRect(g, pen, box, DarkPalette.Sf(1.6f, dpi));
                g.DrawLine(pen, r.X + r.Width * 0.30f, r.Y, r.X + r.Width * 0.30f, r.Y + r.Height * 0.24f);
                g.DrawLine(pen, r.X + r.Width * 0.70f, r.Y, r.X + r.Width * 0.70f, r.Y + r.Height * 0.24f);
                g.DrawLine(pen, box.Left, box.Top + box.Height * 0.36f, box.Right, box.Top + box.Height * 0.36f);
                break;
            }
            case PillIconKind.Projects:
            {
                float yTop = r.Y + r.Height * 0.12f;
                float yTab = r.Y + r.Height * 0.32f;
                PointF[] pts =
                [
                    new(r.X, yTop),
                    new(r.X + r.Width * 0.38f, yTop),
                    new(r.X + r.Width * 0.50f, yTab),
                    new(r.Right, yTab),
                    new(r.Right, r.Bottom - r.Height * 0.08f),
                    new(r.X, r.Bottom - r.Height * 0.08f)
                ];
                g.DrawPolygon(pen, pts);
                break;
            }
            case PillIconKind.Share:
            {
                float cx = r.X + r.Width * 0.5f;
                float cy = r.Y + r.Height * 0.52f;
                float outerR = r.Width * 0.48f;
                float innerR = outerR * 0.45f;
                var pts = new PointF[10];
                for (int i = 0; i < 10; i++)
                {
                    double angle = (-90.0 + i * 36.0) * Math.PI / 180.0;
                    float rad = (i % 2 == 0) ? outerR : innerR;
                    pts[i] = new PointF(cx + (float)(Math.Cos(angle) * rad), cy + (float)(Math.Sin(angle) * rad));
                }
                g.DrawPolygon(pen, pts);
                break;
            }
            case PillIconKind.ModelHealth:
            {
                // 极简脉搏心电波形图标（识别度高，与另外 4 个导航图标笔触统一）
                float midY = r.Y + r.Height * 0.54f;
                PointF[] pulse =
                [
                    new(r.X, midY),
                    new(r.X + r.Width * 0.24f, midY),
                    new(r.X + r.Width * 0.38f, r.Y + r.Height * 0.16f),
                    new(r.X + r.Width * 0.56f, r.Bottom - r.Height * 0.12f),
                    new(r.X + r.Width * 0.72f, r.Y + r.Height * 0.38f),
                    new(r.X + r.Width * 0.82f, midY),
                    new(r.Right, midY)
                ];
                g.DrawLines(pen, pulse);
                break;
            }
            case PillIconKind.MiniHud:
            {
                var screen = new RectangleF(r.X, r.Y + r.Height * 0.06f, r.Width, r.Height * 0.64f);
                DarkPalette.DrawRoundedRect(g, pen, screen, DarkPalette.Sf(1.6f, dpi));
                float midX = r.X + r.Width * 0.5f;
                g.DrawLine(pen, midX, screen.Bottom, midX, r.Bottom - r.Height * 0.06f);
                g.DrawLine(pen, r.X + r.Width * 0.25f, r.Bottom - r.Height * 0.06f, r.X + r.Width * 0.75f, r.Bottom - r.Height * 0.06f);
                break;
            }
            case PillIconKind.Calendar:
            {
                var box = new RectangleF(r.X + r.Width * 0.05f, r.Y + r.Height * 0.16f, r.Width * 0.90f, r.Height * 0.78f);
                DarkPalette.DrawRoundedRect(g, pen, box, DarkPalette.Sf(1.7f, dpi));
                g.DrawLine(pen, r.X + r.Width * 0.30f, r.Y + r.Height * 0.04f, r.X + r.Width * 0.30f, r.Y + r.Height * 0.26f);
                g.DrawLine(pen, r.X + r.Width * 0.70f, r.Y + r.Height * 0.04f, r.X + r.Width * 0.70f, r.Y + r.Height * 0.26f);
                g.DrawLine(pen, box.Left, box.Top + box.Height * 0.34f, box.Right, box.Top + box.Height * 0.34f);
                using var dotBrush = new SolidBrush(color);
                float d = Math.Max(1.6f, r.Width * 0.14f);
                g.FillEllipse(dotBrush, box.X + box.Width * 0.26f - d * 0.5f, box.Y + box.Height * 0.66f - d * 0.5f, d, d);
                g.FillEllipse(dotBrush, box.X + box.Width * 0.54f - d * 0.5f, box.Y + box.Height * 0.66f - d * 0.5f, d, d);
                break;
            }
            case PillIconKind.Filter:
            {
                PointF[] funnel =
                [
                    new(r.X + r.Width * 0.08f, r.Y + r.Height * 0.16f),
                    new(r.Right - r.Width * 0.08f, r.Y + r.Height * 0.16f),
                    new(r.X + r.Width * 0.60f, r.Y + r.Height * 0.54f),
                    new(r.X + r.Width * 0.60f, r.Bottom - r.Height * 0.12f),
                    new(r.X + r.Width * 0.40f, r.Bottom - r.Height * 0.20f),
                    new(r.X + r.Width * 0.40f, r.Y + r.Height * 0.54f)
                ];
                g.DrawPolygon(pen, funnel);
                break;
            }
            case PillIconKind.Download:
            {
                float cx = r.X + r.Width * 0.5f;
                g.DrawLine(pen, cx, r.Y + r.Height * 0.10f, cx, r.Y + r.Height * 0.68f);
                g.DrawLines(pen,
                [
                    new PointF(cx - r.Width * 0.24f, r.Y + r.Height * 0.46f),
                    new PointF(cx, r.Y + r.Height * 0.70f),
                    new PointF(cx + r.Width * 0.24f, r.Y + r.Height * 0.46f)
                ]);
                g.DrawLines(pen,
                [
                    new PointF(r.X + r.Width * 0.14f, r.Y + r.Height * 0.74f),
                    new PointF(r.X + r.Width * 0.14f, r.Bottom - r.Height * 0.10f),
                    new PointF(r.Right - r.Width * 0.14f, r.Bottom - r.Height * 0.10f),
                    new PointF(r.Right - r.Width * 0.14f, r.Y + r.Height * 0.74f)
                ]);
                break;
            }
            case PillIconKind.Settings:
            {
                float cx = r.X + r.Width * 0.5f;
                float cy = r.Y + r.Height * 0.5f;
                float outerR = r.Width * 0.44f;
                float innerR = r.Width * 0.18f;
                g.DrawEllipse(pen, cx - innerR, cy - innerR, innerR * 2f, innerR * 2f);
                float ringR = r.Width * 0.34f;
                g.DrawEllipse(pen, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);
                for (int i = 0; i < 6; i++)
                {
                    double a = i * Math.PI / 3.0;
                    float x1 = cx + (float)(Math.Cos(a) * (ringR - 0.5f));
                    float y1 = cy + (float)(Math.Sin(a) * (ringR - 0.5f));
                    float x2 = cx + (float)(Math.Cos(a) * (outerR + 0.6f));
                    float y2 = cy + (float)(Math.Sin(a) * (outerR + 0.6f));
                    g.DrawLine(pen, x1, y1, x2, y2);
                }
                break;
            }
            case PillIconKind.Theme:
            {
                float cx = r.X + r.Width * 0.5f;
                float cy = r.Y + r.Height * 0.5f;
                float rad = r.Width * 0.43f;
                g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                using var fill = new SolidBrush(color);
                g.FillPie(fill, cx - rad, cy - rad, rad * 2f, rad * 2f, -90f, 180f);
                break;
            }
            case PillIconKind.More:
            {
                using var dotBrush = new SolidBrush(color);
                float d = Math.Max(2.2f, DarkPalette.Sf(2.4f, dpi));
                float cy = r.Y + r.Height * 0.5f - d * 0.5f;
                g.FillEllipse(dotBrush, r.X + r.Width * 0.16f - d * 0.5f, cy, d, d);
                g.FillEllipse(dotBrush, r.X + r.Width * 0.50f - d * 0.5f, cy, d, d);
                g.FillEllipse(dotBrush, r.X + r.Width * 0.84f - d * 0.5f, cy, d, d);
                break;
            }
            case PillIconKind.Alert:
            {
                PointF[] tri =
                [
                    new(r.X + r.Width * 0.50f, r.Y + r.Height * 0.10f),
                    new(r.Right - r.Width * 0.06f, r.Bottom - r.Height * 0.10f),
                    new(r.X + r.Width * 0.06f, r.Bottom - r.Height * 0.10f)
                ];
                g.DrawPolygon(pen, tri);
                float cx = r.X + r.Width * 0.50f;
                g.DrawLine(pen, cx, r.Y + r.Height * 0.38f, cx, r.Y + r.Height * 0.62f);
                using var dot = new SolidBrush(color);
                float d = Math.Max(1.6f, DarkPalette.Sf(1.8f, dpi));
                g.FillEllipse(dot, cx - d * 0.5f, r.Y + r.Height * 0.76f - d * 0.5f, d, d);
                break;
            }
            case PillIconKind.Check:
            {
                g.DrawLines(pen,
                [
                    new PointF(r.X + r.Width * 0.16f, r.Y + r.Height * 0.54f),
                    new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.78f),
                    new PointF(r.X + r.Width * 0.84f, r.Y + r.Height * 0.24f)
                ]);
                break;
            }
            case PillIconKind.ChevronDown:
            {
                g.DrawLines(pen,
                [
                    new PointF(r.X + r.Width * 0.20f, r.Y + r.Height * 0.36f),
                    new PointF(r.X + r.Width * 0.50f, r.Y + r.Height * 0.66f),
                    new PointF(r.X + r.Width * 0.80f, r.Y + r.Height * 0.36f)
                ]);
                break;
            }
            case PillIconKind.ChevronLeft:
            {
                g.DrawLines(pen,
                [
                    new PointF(r.X + r.Width * 0.64f, r.Y + r.Height * 0.20f),
                    new PointF(r.X + r.Width * 0.34f, r.Y + r.Height * 0.50f),
                    new PointF(r.X + r.Width * 0.64f, r.Y + r.Height * 0.80f)
                ]);
                break;
            }
            case PillIconKind.ChevronRight:
            {
                g.DrawLines(pen,
                [
                    new PointF(r.X + r.Width * 0.36f, r.Y + r.Height * 0.20f),
                    new PointF(r.X + r.Width * 0.66f, r.Y + r.Height * 0.50f),
                    new PointF(r.X + r.Width * 0.36f, r.Y + r.Height * 0.80f)
                ]);
                break;
            }
            case PillIconKind.Diagnostics:
            {
                var box = new RectangleF(r.X + r.Width * 0.08f, r.Y + r.Height * 0.14f, r.Width * 0.84f, r.Height * 0.72f);
                DarkPalette.DrawRoundedRect(g, pen, box, DarkPalette.Sf(1.6f, dpi));
                g.DrawLines(pen,
                [
                    new PointF(box.X + box.Width * 0.18f, box.Y + box.Height * 0.38f),
                    new PointF(box.X + box.Width * 0.36f, box.Y + box.Height * 0.52f),
                    new PointF(box.X + box.Width * 0.18f, box.Y + box.Height * 0.66f)
                ]);
                g.DrawLine(pen, box.X + box.Width * 0.48f, box.Y + box.Height * 0.66f, box.X + box.Width * 0.78f, box.Y + box.Height * 0.66f);
                break;
            }
        }
    }
}

/// <summary>
/// 商业级语境下拉触发按钮（支持前置图标或品牌色点、展开翻转小箭头、超长省略与自适应尺寸）。
/// </summary>
public sealed class ThemedDropdownButton : Control
{
    private bool _hovered;
    private bool _pressed;
    private bool _isOpen;
    private bool _isActive;

    public PillIconKind Icon { get; set; } = PillIconKind.None;
    public Func<Color>? IconColor { get; set; }
    public Func<Color>? LeadingDotColor { get; set; }
    public bool ShowChevron { get; set; } = true;
    public bool UseMonoFont { get; set; }
    public bool IconOnly { get; set; }
    public float FontLogicalPx { get; set; } = 11.2f;
    public int MaxWidthLogical { get; set; } = 230;

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen != value)
            {
                _isOpen = value;
                Invalidate();
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                Invalidate();
            }
        }
    }

    public ThemedDropdownButton()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = DarkPalette.HeaderBg;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    public Size GetPreferredButtonSize(int height)
    {
        int dpi = DeviceDpi;
        if (IconOnly)
        {
            return new Size(height, height);
        }

        float padLeft = DarkPalette.Sf(10f, dpi);
        float padRight = DarkPalette.Sf(ShowChevron ? 8.5f : 10f, dpi);
        float leadingW = 0f;
        if (LeadingDotColor is not null)
        {
            leadingW = DarkPalette.Sf(7.2f, dpi) + DarkPalette.Sf(6f, dpi);
        }
        else if (Icon != PillIconKind.None)
        {
            leadingW = DarkPalette.Sf(12.5f, dpi) + DarkPalette.Sf(6f, dpi);
        }

        float chevronW = ShowChevron ? DarkPalette.Sf(5.5f, dpi) + DarkPalette.Sf(9f, dpi) : 0f;

        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var font = UseMonoFont
            ? DarkPalette.CreateMonoPixelFont(FontLogicalPx, dpi, FontStyle.Bold)
            : DarkPalette.CreateUiPixelFont(FontLogicalPx, dpi, FontStyle.Bold);
        float textW = string.IsNullOrEmpty(Text)
            ? 0f
            : g.MeasureString(Text, font, 320, StringFormat.GenericTypographic).Width;

        int rawW = (int)Math.Ceiling(padLeft + leadingW + textW + DarkPalette.Sf(3f, dpi) + chevronW + padRight);
        int maxW = DarkPalette.S(Math.Max(64, MaxWidthLogical), dpi);
        return new Size(Math.Min(rawW, maxW), height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);

        Color fill = !Enabled
            ? DarkPalette.SubtleBg
            : _pressed
                ? DarkPalette.SurfacePressed
                : (_isOpen || _isActive)
                    ? DarkPalette.PillActiveBg
                    : _hovered
                        ? DarkPalette.SubtleHover
                        : DarkPalette.SubtleBg;

        Color border = !Enabled
            ? DarkPalette.BorderSubtle
            : (_isOpen || _isActive)
                ? DarkPalette.PillActiveBorder
                : _hovered
                    ? DarkPalette.BorderHover
                    : DarkPalette.Border;

        using (var bg = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, pen, rect, r);
        }

        Color textFg = !Enabled
            ? DarkPalette.TextMuted
            : (_isOpen || _isActive)
                ? DarkPalette.PillActiveText
                : _hovered
                    ? DarkPalette.TextPrimary
                    : DarkPalette.TextSecondary;

        if (IconOnly)
        {
            float iconSize = DarkPalette.Sf(13.5f, dpi);
            var iconRect = new RectangleF((Width - iconSize) * 0.5f, (Height - iconSize) * 0.5f, iconSize, iconSize);
            PillIconRenderer.DrawIcon(g, Icon != PillIconKind.None ? Icon : PillIconKind.More, iconRect, IconColor?.Invoke() ?? textFg, dpi);
            return;
        }

        float padLeft = DarkPalette.Sf(10f, dpi);
        float padRight = DarkPalette.Sf(ShowChevron ? 8.5f : 10f, dpi);
        float curX = padLeft;

        if (LeadingDotColor is not null)
        {
            Color dotCol = LeadingDotColor();
            float dotD = DarkPalette.Sf(7.2f, dpi);
            float dy = (Height - dotD) * 0.5f;
            using var db = new SolidBrush(dotCol);
            g.FillEllipse(db, curX, dy, dotD, dotD);
            if (DarkPalette.Current.IsLight)
            {
                using var dr = new Pen(DarkPalette.WithAlpha(Color.Black, 36), 0.8f);
                g.DrawEllipse(dr, curX, dy, dotD, dotD);
            }
            curX += dotD + DarkPalette.Sf(6f, dpi);
        }
        else if (Icon != PillIconKind.None)
        {
            float iconSize = DarkPalette.Sf(12.2f, dpi);
            var iconRect = new RectangleF(curX, (Height - iconSize) * 0.5f, iconSize, iconSize);
            PillIconRenderer.DrawIcon(g, Icon, iconRect, IconColor?.Invoke() ?? textFg, dpi);
            curX += iconSize + DarkPalette.Sf(6f, dpi);
        }

        float chevronSize = ShowChevron ? DarkPalette.Sf(9f, dpi) : 0f;
        float rightEdge = Width - padRight - (ShowChevron ? chevronSize + DarkPalette.Sf(4f, dpi) : 0f);
        float textAvail = Math.Max(8f, rightEdge - curX);

        if (!string.IsNullOrEmpty(Text))
        {
            using var font = UseMonoFont
                ? DarkPalette.CreateMonoPixelFont(FontLogicalPx, dpi, FontStyle.Bold)
                : DarkPalette.CreateUiPixelFont(FontLogicalPx, dpi, (_isOpen || _isActive) ? FontStyle.Bold : FontStyle.Regular);
            using var tb = new SolidBrush(textFg);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(Text, font, tb, new RectangleF(curX, 0f, textAvail + 2f, Height), sf);
        }

        if (ShowChevron)
        {
            float cx = Width - padRight - chevronSize;
            float cy = (Height - chevronSize) * 0.5f;
            using var chPen = new Pen(DarkPalette.WithAlpha(textFg, 210), Math.Max(1.25f, DarkPalette.Sf(1.35f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            if (_isOpen)
            {
                g.DrawLines(chPen,
                [
                    new PointF(cx + chevronSize * 0.20f, cy + chevronSize * 0.64f),
                    new PointF(cx + chevronSize * 0.50f, cy + chevronSize * 0.34f),
                    new PointF(cx + chevronSize * 0.80f, cy + chevronSize * 0.64f)
                ]);
            }
            else
            {
                g.DrawLines(chPen,
                [
                    new PointF(cx + chevronSize * 0.20f, cy + chevronSize * 0.36f),
                    new PointF(cx + chevronSize * 0.50f, cy + chevronSize * 0.66f),
                    new PointF(cx + chevronSize * 0.80f, cy + chevronSize * 0.36f)
                ]);
            }
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
}

/// <summary>
/// 商业级自绘滑动开关控件（用于侧栏与偏好设置面板）。
/// </summary>
public sealed class ThemedToggleSwitch : Control
{
    private bool _checked;
    private bool _hovered;

    public event Action<bool>? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked != value)
            {
                _checked = value;
                Invalidate();
            }
        }
    }

    public ThemedToggleSwitch()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
        BackColor = DarkPalette.SidebarBg;
        Size = new Size(34, 18);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        float trackH = Math.Min(Height - 2f, DarkPalette.Sf(17f, dpi));
        float trackW = Math.Min(Width - 2f, DarkPalette.Sf(32f, dpi));
        float tx = (Width - trackW) * 0.5f;
        float ty = (Height - trackH) * 0.5f;
        var trackRect = new RectangleF(tx, ty, trackW, trackH);
        float radius = trackH * 0.5f;

        Color trackFill = _checked
            ? DarkPalette.Accent
            : (_hovered ? DarkPalette.SubtleHover : DarkPalette.TrackBg);
        Color trackBorder = _checked
            ? DarkPalette.Accent
            : (_hovered ? DarkPalette.BorderHover : DarkPalette.Border);

        using (var bg = new SolidBrush(trackFill))
        using (var bd = new Pen(trackBorder, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, trackRect, radius);
            DarkPalette.DrawRoundedRect(g, bd, trackRect, radius);
        }

        float pad = DarkPalette.Sf(2.2f, dpi);
        float knobD = Math.Max(6f, trackH - pad * 2f);
        float knobX = _checked ? (trackRect.Right - pad - knobD) : (trackRect.Left + pad);
        float knobY = trackRect.Y + pad;

        using var knobBrush = new SolidBrush(_checked ? Color.White : DarkPalette.TextSecondary);
        g.FillEllipse(knobBrush, knobX, knobY, knobD, knobD);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && Enabled)
        {
            _checked = !_checked;
            Invalidate();
            CheckedChanged?.Invoke(_checked);
        }
    }
}

public sealed record ThemedMenuItem(
    string Label,
    Action? OnClick = null,
    string? Subtitle = null,
    string? ShortcutText = null,
    bool IsChecked = false,
    bool Enabled = true,
    Color? DotColor = null,
    PillIconKind Icon = PillIconKind.None,
    bool IsSeparator = false)
{
    public static ThemedMenuItem Separator() => new(string.Empty, IsSeparator: true);
}

/// <summary>
/// 商业级主题自绘弹出菜单（基于 WinForms ToolStripDropDown 托管全自绘面板，自动处理点击外部关闭与焦点保持，零原生白底菜单感）。
/// </summary>
public sealed class ThemedPopupMenu : IDisposable
{
    private readonly ToolStripDropDown _dropDown;
    private readonly PopupMenuCanvas _canvas;
    private bool _disposed;

    public bool IsOpen => !_disposed && _dropDown.Visible;

    public event Action? Closed;

    public ThemedPopupMenu()
    {
        _canvas = new PopupMenuCanvas();

        var host = new ToolStripControlHost(_canvas)
        {
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            AutoSize = false
        };

        _dropDown = new ToolStripDropDown
        {
            AutoClose = true,
            AutoSize = true,
            DropShadowEnabled = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = DarkPalette.PopupSurfaceBg
        };
        _dropDown.Items.Add(host);
        _canvas.ItemActivated += () => _dropDown.Close(ToolStripDropDownCloseReason.ItemClicked);
        _dropDown.Opened += (_, _) =>
        {
            if (_dropDown.IsHandleCreated)
            {
                DarkPalette.ApplyDarkWindowFrame(_dropDown.Handle, roundedCorners: true, applyCaptionColors: false);
            }
            _canvas.Focus();
        };
        _dropDown.Closed += (_, _) => Closed?.Invoke();
    }

    public void ShowBelow(Control anchor, IReadOnlyList<ThemedMenuItem> items, bool alignRight = false, int minWidthLogical = 176)
    {
        ShowAnchored(anchor, items, alignRight, preferAbove: false, sidePopup: false, minWidthLogical);
    }

    public void ShowAbove(Control anchor, IReadOnlyList<ThemedMenuItem> items, bool alignRight = false, int minWidthLogical = 188)
    {
        ShowAnchored(anchor, items, alignRight, preferAbove: true, sidePopup: false, minWidthLogical);
    }

    public void ShowRightOf(Control anchor, IReadOnlyList<ThemedMenuItem> items, int minWidthLogical = 188)
    {
        if (_disposed || anchor.IsDisposed || items.Count == 0)
        {
            return;
        }

        Rectangle anchorScreen = anchor.RectangleToScreen(anchor.ClientRectangle);
        ShowAnchoredRect(anchorScreen, anchor.DeviceDpi, items, alignRight: false, preferAbove: false, sidePopup: true, minWidthLogical);
    }

    public void ShowRightOfRect(Control ownerControl, Rectangle localAnchorRect, IReadOnlyList<ThemedMenuItem> items, int minWidthLogical = 192)
    {
        if (_disposed || ownerControl.IsDisposed || items.Count == 0)
        {
            return;
        }

        Rectangle anchorScreen = ownerControl.RectangleToScreen(localAnchorRect);
        ShowAnchoredRect(anchorScreen, ownerControl.DeviceDpi, items, alignRight: false, preferAbove: false, sidePopup: true, minWidthLogical);
    }

    public void Close()
    {
        if (!_disposed && _dropDown.Visible)
        {
            _dropDown.Close(ToolStripDropDownCloseReason.CloseCalled);
        }
    }

    private void ShowAnchored(
        Control anchor,
        IReadOnlyList<ThemedMenuItem> items,
        bool alignRight,
        bool preferAbove,
        bool sidePopup,
        int minWidthLogical)
    {
        if (_disposed || anchor.IsDisposed || items.Count == 0)
        {
            return;
        }

        Rectangle anchorScreen = anchor.RectangleToScreen(anchor.ClientRectangle);
        ShowAnchoredRect(anchorScreen, anchor.DeviceDpi, items, alignRight, preferAbove, sidePopup, minWidthLogical);
    }

    private void ShowAnchoredRect(
        Rectangle anchorScreen,
        int deviceDpi,
        IReadOnlyList<ThemedMenuItem> items,
        bool alignRight,
        bool preferAbove,
        bool sidePopup,
        int minWidthLogical)
    {
        int dpi = deviceDpi > 0 ? deviceDpi : 96;
        _dropDown.BackColor = DarkPalette.PopupSurfaceBg;
        Size sz = _canvas.SetItems(items, dpi, minWidthLogical);
        _canvas.Size = sz;
        if (_dropDown.Items[0] is ToolStripControlHost host)
        {
            host.Size = sz;
        }

        Rectangle work = Screen.FromRectangle(anchorScreen).WorkingArea;
        int gap = DarkPalette.S(6f, dpi);

        int x;
        int y;
        if (sidePopup)
        {
            x = anchorScreen.Right + gap;
            if (x + sz.Width > work.Right - gap)
            {
                x = Math.Max(work.Left + gap, anchorScreen.Left - sz.Width - gap);
            }
            y = Math.Clamp(anchorScreen.Bottom - sz.Height, work.Top + gap, Math.Max(work.Top + gap, work.Bottom - sz.Height - gap));
        }
        else
        {
            x = alignRight ? (anchorScreen.Right - sz.Width) : anchorScreen.Left;
            x = Math.Clamp(x, work.Left + gap, Math.Max(work.Left + gap, work.Right - sz.Width - gap));

            bool openAbove = preferAbove
                ? (anchorScreen.Top - gap - sz.Height >= work.Top + gap || anchorScreen.Bottom + gap + sz.Height > work.Bottom - gap)
                : (anchorScreen.Bottom + gap + sz.Height > work.Bottom - gap && anchorScreen.Top - gap - sz.Height >= work.Top + gap);

            y = openAbove
                ? Math.Max(work.Top + gap, anchorScreen.Top - gap - sz.Height)
                : Math.Min(work.Bottom - sz.Height - gap, anchorScreen.Bottom + gap);
        }

        _dropDown.Show(new Point(x, y));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dropDown.Dispose();
        _canvas.Dispose();
    }

    private sealed class PopupMenuCanvas : Control
    {
        private IReadOnlyList<ThemedMenuItem> _items = Array.Empty<ThemedMenuItem>();
        private readonly List<RectangleF> _rowRects = [];
        private int _hoveredIndex = -1;
        private int _dpi = 96;

        public event Action? ItemActivated;

        public PopupMenuCanvas()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.Selectable,
                true);
            Cursor = Cursors.Hand;
        }

        public Size SetItems(IReadOnlyList<ThemedMenuItem> items, int dpi, int minWidthLogical)
        {
            _items = items;
            _dpi = dpi > 0 ? dpi : 96;
            _hoveredIndex = -1;
            _rowRects.Clear();

            float padX = DarkPalette.Sf(6f, _dpi);
            float padY = DarkPalette.Sf(6f, _dpi);
            float rowH = DarkPalette.Sf(32f, _dpi);
            float subRowH = DarkPalette.Sf(42f, _dpi);
            float sepH = DarkPalette.Sf(9f, _dpi);

            float maxRowW = DarkPalette.Sf(minWidthLogical, _dpi);
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var labelFont = DarkPalette.CreateUiPixelFont(12f, _dpi, FontStyle.Bold))
            using (var subFont = DarkPalette.CreateUiPixelFont(11.5f, _dpi, FontStyle.Regular))
            using (var keyFont = DarkPalette.CreateMonoPixelFont(9.5f, _dpi, FontStyle.Regular))
            {
                foreach (ThemedMenuItem item in items)
                {
                    if (item.IsSeparator)
                    {
                        continue;
                    }

                    float leadW = (item.DotColor.HasValue || item.Icon != PillIconKind.None) ? DarkPalette.Sf(22f, _dpi) : 0f;
                    float textW = g.MeasureString(item.Label, labelFont, 340, StringFormat.GenericTypographic).Width;
                    if (!string.IsNullOrWhiteSpace(item.Subtitle))
                    {
                        textW = Math.Max(textW, g.MeasureString(item.Subtitle, subFont, 340, StringFormat.GenericTypographic).Width);
                    }
                    float trailW = DarkPalette.Sf(24f, _dpi);
                    if (!string.IsNullOrWhiteSpace(item.ShortcutText))
                    {
                        trailW += g.MeasureString(item.ShortcutText, keyFont, 120, StringFormat.GenericTypographic).Width + DarkPalette.Sf(10f, _dpi);
                    }

                    maxRowW = Math.Max(maxRowW, padX * 2f + DarkPalette.Sf(20f, _dpi) + leadW + textW + trailW);
                }
            }

            float curY = padY;
            float innerW = maxRowW - padX * 2f;
            foreach (ThemedMenuItem item in items)
            {
                float h = item.IsSeparator
                    ? sepH
                    : (!string.IsNullOrWhiteSpace(item.Subtitle) ? subRowH : rowH);
                _rowRects.Add(new RectangleF(padX, curY, innerW, h));
                curY += h;
            }

            int totalW = (int)Math.Ceiling(maxRowW);
            int totalH = (int)Math.Ceiling(curY + padY);
            Invalidate();
            return new Size(totalW, totalH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = _dpi;

            var surface = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            DarkPalette.PaintPopupSurface(g, surface, dpi, drawBorder: true);

            using var labelFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var labelBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
            using var keyFont = DarkPalette.CreateMonoPixelFont(9.4f, dpi, FontStyle.Regular);
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfR = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Far,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            float rowRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 3f : 7f, dpi);

            for (int i = 0; i < _items.Count && i < _rowRects.Count; i++)
            {
                ThemedMenuItem item = _items[i];
                RectangleF rr = _rowRects[i];

                if (item.IsSeparator)
                {
                    float sy = rr.Y + rr.Height * 0.5f;
                    using var sepPen = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(sepPen, rr.X + DarkPalette.Sf(6f, dpi), sy, rr.Right - DarkPalette.Sf(6f, dpi), sy);
                    continue;
                }

                bool hovered = i == _hoveredIndex && item.Enabled;
                if (hovered)
                {
                    using var hb = new SolidBrush(DarkPalette.SurfaceHover);
                    DarkPalette.FillRoundedRect(g, hb, rr, rowRad);
                }
                else if (item.IsChecked)
                {
                    using var sb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.PillActiveBg, DarkPalette.Current.IsLight ? 210 : 165));
                    DarkPalette.FillRoundedRect(g, sb, rr, rowRad);
                }

                float curX = rr.X + DarkPalette.Sf(10f, dpi);
                Color fg = !item.Enabled
                    ? DarkPalette.TextMuted
                    : item.IsChecked
                        ? DarkPalette.PillActiveText
                        : hovered
                            ? DarkPalette.TextPrimary
                            : DarkPalette.TextPrimary;

                if (item.DotColor.HasValue)
                {
                    float dotD = DarkPalette.Sf(8f, dpi);
                    float dy = rr.Y + (rr.Height - dotD) * 0.5f;
                    if (item.IsChecked)
                    {
                        float halo = dotD + DarkPalette.Sf(4f, dpi);
                        using var hbr = new SolidBrush(DarkPalette.WithAlpha(item.DotColor.Value, 65));
                        g.FillEllipse(hbr, curX - DarkPalette.Sf(2f, dpi), dy - DarkPalette.Sf(2f, dpi), halo, halo);
                    }
                    using var dbr = new SolidBrush(item.DotColor.Value);
                    g.FillEllipse(dbr, curX, dy, dotD, dotD);
                    if (DarkPalette.Current.IsLight)
                    {
                        using var ring = new Pen(DarkPalette.WithAlpha(Color.Black, 38), 0.9f);
                        g.DrawEllipse(ring, curX, dy, dotD, dotD);
                    }
                    curX += dotD + DarkPalette.Sf(9f, dpi);
                }
                else if (item.Icon != PillIconKind.None)
                {
                    float isz = DarkPalette.Sf(12.5f, dpi);
                    var ir = new RectangleF(curX, rr.Y + (rr.Height - isz) * 0.5f, isz, isz);
                    PillIconRenderer.DrawIcon(g, item.Icon, ir, item.IsChecked ? DarkPalette.PillActiveText : DarkPalette.TextSecondary, dpi);
                    curX += isz + DarkPalette.Sf(8f, dpi);
                }

                float rightLimit = rr.Right - DarkPalette.Sf(10f, dpi);
                if (item.IsChecked)
                {
                    float chkS = DarkPalette.Sf(11.5f, dpi);
                    var chkRect = new RectangleF(rightLimit - chkS, rr.Y + (rr.Height - chkS) * 0.5f, chkS, chkS);
                    PillIconRenderer.DrawIcon(g, PillIconKind.Check, chkRect, DarkPalette.Accent, dpi);
                    rightLimit = chkRect.Left - DarkPalette.Sf(6f, dpi);
                }

                if (!string.IsNullOrWhiteSpace(item.ShortcutText))
                {
                    float kw = g.MeasureString(item.ShortcutText, keyFont, 100, StringFormat.GenericTypographic).Width + DarkPalette.Sf(4f, dpi);
                    using var kb = new SolidBrush(DarkPalette.TextMuted);
                    g.DrawString(item.ShortcutText, keyFont, kb, new RectangleF(rightLimit - kw, rr.Y, kw, rr.Height), sfR);
                    rightLimit -= kw + DarkPalette.Sf(6f, dpi);
                }

                float textW = Math.Max(20f, rightLimit - curX);
                using var tb = new SolidBrush(fg);
                if (!string.IsNullOrWhiteSpace(item.Subtitle))
                {
                    float topH = rr.Height * 0.54f;
                    g.DrawString(item.Label, item.IsChecked ? labelBold : labelFont, tb, new RectangleF(curX, rr.Y + DarkPalette.Sf(2f, dpi), textW, topH), sfL);
                    using var sb = new SolidBrush(DarkPalette.TextMuted);
                    g.DrawString(item.Subtitle, subFont, sb, new RectangleF(curX, rr.Y + topH - DarkPalette.Sf(1f, dpi), textW, rr.Height - topH), sfL);
                }
                else
                {
                    g.DrawString(item.Label, item.IsChecked ? labelBold : labelFont, tb, new RectangleF(curX, rr.Y, textW, rr.Height), sfL);
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitTest(e.Location);
            if (idx != _hoveredIndex)
            {
                _hoveredIndex = idx;
                Cursor = (idx >= 0 && !_items[idx].IsSeparator && _items[idx].Enabled) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredIndex != -1)
            {
                _hoveredIndex = -1;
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

            int idx = HitTest(e.Location);
            ActivateIndex(idx);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData is Keys.Up or Keys.Down or Keys.Enter or Keys.Space or Keys.Escape || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down)
            {
                MoveHighlight(1);
                e.Handled = true;
                return;
            }

            if (e.KeyCode == Keys.Up)
            {
                MoveHighlight(-1);
                e.Handled = true;
                return;
            }

            if (e.KeyCode is Keys.Enter or Keys.Space)
            {
                ActivateIndex(_hoveredIndex);
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        private void MoveHighlight(int delta)
        {
            if (_items.Count == 0)
            {
                return;
            }

            int idx = _hoveredIndex;
            for (int step = 0; step < _items.Count; step++)
            {
                idx = (idx + delta + _items.Count) % _items.Count;
                if (!_items[idx].IsSeparator && _items[idx].Enabled)
                {
                    _hoveredIndex = idx;
                    Invalidate();
                    return;
                }
            }
        }

        private void ActivateIndex(int idx)
        {
            if (idx < 0 || idx >= _items.Count)
            {
                return;
            }

            ThemedMenuItem item = _items[idx];
            if (item.IsSeparator || !item.Enabled)
            {
                return;
            }

            ItemActivated?.Invoke();
            item.OnClick?.Invoke();
        }

        private int HitTest(Point pt)
        {
            for (int i = 0; i < _rowRects.Count; i++)
            {
                if (_rowRects[i].Contains(pt))
                {
                    return i;
                }
            }

            return -1;
        }
    }
}

/// <summary>
/// 商业级双栏日期范围弹层：
/// 左栏 7 项快捷预设（今日 / 昨日 / 近 7 天 / 近 30 天 / 本月 / 上月 / 全部时间）+ 自定义区间；
/// 右栏全自绘本地自然日范围日历（含首尾、结束日不晚于今日、悬停区间预览、应用/取消且取消完整还原原选择）。
/// </summary>
public sealed class DateRangePickerPopup : IDisposable
{
    private readonly ToolStripDropDown _dropDown;
    private readonly DateRangePickerCanvas _canvas;
    private Action<DateRangeSelection>? _onApplied;
    private Action? _onClosed;
    private bool _disposed;

    public bool IsOpen => !_disposed && _dropDown.Visible;

    public DateRangePickerPopup()
    {
        _canvas = new DateRangePickerCanvas();

        var host = new ToolStripControlHost(_canvas)
        {
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            AutoSize = false
        };

        _dropDown = new ToolStripDropDown
        {
            AutoClose = true,
            AutoSize = true,
            DropShadowEnabled = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = DarkPalette.PopupSurfaceBg
        };
        _dropDown.Items.Add(host);
        _canvas.Applied += selection =>
        {
            var cb = _onApplied;
            _dropDown.Close(ToolStripDropDownCloseReason.ItemClicked);
            cb?.Invoke(selection);
        };
        _canvas.Cancelled += () => _dropDown.Close(ToolStripDropDownCloseReason.CloseCalled);
        _dropDown.Opened += (_, _) =>
        {
            if (_dropDown.IsHandleCreated)
            {
                DarkPalette.ApplyDarkWindowFrame(_dropDown.Handle, roundedCorners: true, applyCaptionColors: false);
            }
            _canvas.Focus();
        };
        _dropDown.Closed += (_, _) =>
        {
            var closed = _onClosed;
            _onApplied = null;
            _onClosed = null;
            closed?.Invoke();
        };
    }

    public void ShowBelow(
        Control anchor,
        DateRangeSelection currentSelection,
        DateOnly today,
        Action<DateRangeSelection> onApplied,
        Action? onClosed = null)
    {
        if (_disposed || anchor.IsDisposed)
        {
            return;
        }

        _onApplied = onApplied;
        _onClosed = onClosed;

        int dpi = anchor.DeviceDpi > 0 ? anchor.DeviceDpi : 96;
        _dropDown.BackColor = DarkPalette.PopupSurfaceBg;
        Size sz = _canvas.Configure(currentSelection, today, dpi);
        _canvas.Size = sz;
        if (_dropDown.Items[0] is ToolStripControlHost host)
        {
            host.Size = sz;
        }

        Rectangle anchorScreen = anchor.RectangleToScreen(anchor.ClientRectangle);
        Rectangle work = Screen.FromRectangle(anchorScreen).WorkingArea;
        int gap = DarkPalette.S(6f, dpi);

        int x = Math.Clamp(
            anchorScreen.Right - sz.Width,
            work.Left + gap,
            Math.Max(work.Left + gap, work.Right - sz.Width - gap));
        int y = anchorScreen.Bottom + gap + sz.Height <= work.Bottom - gap
            ? anchorScreen.Bottom + gap
            : Math.Max(work.Top + gap, anchorScreen.Top - gap - sz.Height);

        _dropDown.Show(new Point(x, y));
    }

    public void Close()
    {
        if (!_disposed && _dropDown.Visible)
        {
            _dropDown.Close(ToolStripDropDownCloseReason.CloseCalled);
        }
    }

    internal Bitmap RenderPreviewBitmap(DateRangeSelection selection, DateOnly today, int dpi)
    {
        using var preview = new DateRangePickerCanvas();
        Size sz = preview.Configure(selection, today, dpi);
        preview.Size = sz;
        preview.BackColor = DarkPalette.PopupSurfaceBg;
        var raw = new Bitmap(Math.Max(1, sz.Width), Math.Max(1, sz.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        preview.DrawToBitmap(raw, new Rectangle(Point.Empty, sz));

        // 裁切圆角外围像素为纯透明，防止合成截图时四角残留底色硬边
        var clipped = new Bitmap(raw.Width, raw.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(clipped))
        {
            DarkPalette.ConfigureHighQuality(g);
            g.Clear(Color.Transparent);
            float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 4f : 12f, dpi);
            using var path = DarkPalette.CreateRoundedRect(new RectangleF(0f, 0f, raw.Width, raw.Height), rad);
            g.SetClip(path);
            g.DrawImageUnscaled(raw, 0, 0);
        }
        raw.Dispose();
        return clipped;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dropDown.Dispose();
        _canvas.Dispose();
    }

    private sealed class DateRangePickerCanvas : Control
    {
        private static readonly (DateRangeKind Kind, string Label, string Hint)[] PresetEntries =
        [
            (DateRangeKind.Today, "今日", string.Empty),
            (DateRangeKind.Yesterday, "昨日", string.Empty),
            (DateRangeKind.Last7Days, "近 7 天", string.Empty),
            (DateRangeKind.Last30Days, "近 30 天", string.Empty),
            (DateRangeKind.ThisMonth, "本月", "月初至今"),
            (DateRangeKind.LastMonth, "上月", "整月"),
            (DateRangeKind.AllTime, "全部时间", string.Empty),
            (DateRangeKind.Custom, "自定义", "选起止日")
        ];

        private static readonly string[] WeekHeaders = ["一", "二", "三", "四", "五", "六", "日"];

        private int _dpi = 96;
        private DateOnly _today = DateOnly.FromDateTime(DateTime.Today);
        private DateRangeSelection _initialSelection = DateRangeSelection.Today;
        private DateRangeKind _activePresetHighlight = DateRangeKind.Today;
        private int _displayYear;
        private int _displayMonth;
        private DateOnly? _draftFrom;
        private DateOnly? _draftTo;
        private DateOnly? _hoverDay;
        private string? _validationNote;

        private readonly RectangleF[] _presetRects = new RectangleF[PresetEntries.Length];
        private readonly (RectangleF Rect, DateOnly Date, bool InCurrentMonth)[] _dayCells = new (RectangleF, DateOnly, bool)[42];
        private RectangleF _prevYearRect;
        private RectangleF _prevMonthRect;
        private RectangleF _nextMonthRect;
        private RectangleF _nextYearRect;
        private RectangleF _cancelBtnRect;
        private RectangleF _applyBtnRect;

        private int _hoverPresetIndex = -1;
        private int _hoverNavIndex = -1; // 0: prevY, 1: prevM, 2: nextM, 3: nextY
        private int _hoverFooterBtn = -1; // 0: cancel, 1: apply

        public event Action<DateRangeSelection>? Applied;
        public event Action? Cancelled;

        public DateRangePickerCanvas()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.Selectable,
                true);
        }

        public Size Configure(DateRangeSelection selection, DateOnly today, int dpi)
        {
            _dpi = dpi > 0 ? dpi : 96;
            _today = today;
            _initialSelection = selection;
            _activePresetHighlight = selection.Kind;
            _validationNote = null;
            _hoverDay = null;
            _hoverPresetIndex = -1;
            _hoverNavIndex = -1;
            _hoverFooterBtn = -1;

            var (from, to) = selection.ResolveBounds(today);
            if (from.HasValue && to.HasValue)
            {
                _draftFrom = from.Value;
                _draftTo = to.Value;
                _displayYear = to.Value.Year;
                _displayMonth = to.Value.Month;
            }
            else
            {
                _draftFrom = today.AddDays(-6);
                _draftTo = today;
                _displayYear = today.Year;
                _displayMonth = today.Month;
            }

            Size sz = new(DarkPalette.S(416f, _dpi), DarkPalette.S(338f, _dpi));
            ComputeLayout(sz);
            Invalidate();
            return sz;
        }

        private void ComputeLayout(Size sz)
        {
            int dpi = _dpi;
            float leftW = DarkPalette.Sf(138f, dpi);
            float pad = DarkPalette.Sf(10f, dpi);

            float presetY = pad + DarkPalette.Sf(4f, dpi);
            float presetH = DarkPalette.Sf(33f, dpi);
            for (int i = 0; i < PresetEntries.Length; i++)
            {
                if (i == PresetEntries.Length - 1)
                {
                    presetY += DarkPalette.Sf(10f, dpi);
                }

                _presetRects[i] = new RectangleF(pad, presetY, leftW - pad * 2f, presetH);
                presetY += presetH + DarkPalette.Sf(3f, dpi);
            }

            float calLeft = leftW + DarkPalette.Sf(12f, dpi);
            float calRight = sz.Width - DarkPalette.Sf(12f, dpi);
            float calW = calRight - calLeft;
            float navY = DarkPalette.Sf(12f, dpi);
            float navBtn = DarkPalette.Sf(24f, dpi);

            _prevYearRect = new RectangleF(calLeft, navY, navBtn, navBtn);
            _prevMonthRect = new RectangleF(calLeft + navBtn + DarkPalette.Sf(2f, dpi), navY, navBtn, navBtn);
            _nextYearRect = new RectangleF(calRight - navBtn, navY, navBtn, navBtn);
            _nextMonthRect = new RectangleF(calRight - navBtn * 2f - DarkPalette.Sf(2f, dpi), navY, navBtn, navBtn);

            float gridTop = navY + navBtn + DarkPalette.Sf(28f, dpi);
            float cellW = calW / 7f;
            float cellH = DarkPalette.Sf(29f, dpi);

            DateOnly firstOfMonth = new(_displayYear, _displayMonth, 1);
            int mondayOffset = ((int)firstOfMonth.DayOfWeek + 6) % 7;
            DateOnly gridStart = firstOfMonth.AddDays(-mondayOffset);

            for (int idx = 0; idx < 42; idx++)
            {
                int row = idx / 7;
                int col = idx % 7;
                DateOnly d = gridStart.AddDays(idx);
                bool inMonth = d.Year == _displayYear && d.Month == _displayMonth;
                _dayCells[idx] = (new RectangleF(calLeft + col * cellW, gridTop + row * cellH, cellW, cellH), d, inMonth);
            }

            float footerY = sz.Height - DarkPalette.Sf(42f, dpi);
            float btnH = DarkPalette.Sf(28f, dpi);
            float applyW = DarkPalette.Sf(68f, dpi);
            float cancelW = DarkPalette.Sf(62f, dpi);
            _applyBtnRect = new RectangleF(calRight - applyW, footerY, applyW, btnH);
            _cancelBtnRect = new RectangleF(_applyBtnRect.Left - DarkPalette.Sf(8f, dpi) - cancelW, footerY, cancelW, btnH);
        }

        private (DateOnly? Start, DateOnly? End, bool IsPreview) GetEffectiveVisualRange()
        {
            if (!_draftFrom.HasValue)
            {
                return (null, null, false);
            }

            if (_draftTo.HasValue)
            {
                return _draftFrom.Value <= _draftTo.Value
                    ? (_draftFrom.Value, _draftTo.Value, false)
                    : (_draftTo.Value, _draftFrom.Value, false);
            }

            if (_hoverDay.HasValue && _hoverDay.Value <= _today)
            {
                return _draftFrom.Value <= _hoverDay.Value
                    ? (_draftFrom.Value, _hoverDay.Value, true)
                    : (_hoverDay.Value, _draftFrom.Value, true);
            }

            return (_draftFrom.Value, _draftFrom.Value, false);
        }

        private bool CanNavigateNextMonth()
        {
            return _displayYear < _today.Year || (_displayYear == _today.Year && _displayMonth < _today.Month);
        }

        private bool CanNavigateNextYear()
        {
            return _displayYear < _today.Year;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = _dpi;

            var surface = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            DarkPalette.PaintPopupSurface(g, surface, dpi, drawBorder: true);

            float leftW = DarkPalette.Sf(138f, dpi);
            using (var divPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(divPen, leftW, DarkPalette.Sf(10f, dpi), leftW, Height - DarkPalette.Sf(10f, dpi));
            }

            using var presetFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var presetBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var hintFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
            using var monthFont = DarkPalette.CreateUiPixelFont(12.0f, dpi, FontStyle.Bold);
            using var weekFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold);
            using var dayFont = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Regular);
            using var dayBold = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Bold);
            using var footerFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float itemRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 3f : 7f, dpi);

            // 左栏：快捷预设
            for (int i = 0; i < PresetEntries.Length; i++)
            {
                var (kind, label, hint) = PresetEntries[i];
                RectangleF pr = _presetRects[i];
                if (i == PresetEntries.Length - 1)
                {
                    float sy = pr.Top - DarkPalette.Sf(5f, dpi);
                    using var sp = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(sp, pr.Left + DarkPalette.Sf(4f, dpi), sy, pr.Right - DarkPalette.Sf(4f, dpi), sy);
                }

                bool selected = _activePresetHighlight == kind;
                bool hovered = i == _hoverPresetIndex;
                if (selected)
                {
                    using var sb = new SolidBrush(DarkPalette.PillActiveBg);
                    using var sbd = new Pen(DarkPalette.PillActiveBorder, 1f);
                    DarkPalette.FillRoundedRect(g, sb, pr, itemRad);
                    DarkPalette.DrawRoundedRect(g, sbd, pr, itemRad);
                }
                else if (hovered)
                {
                    using var hb = new SolidBrush(DarkPalette.SurfaceHover);
                    DarkPalette.FillRoundedRect(g, hb, pr, itemRad);
                }

                using var lb = new SolidBrush(selected ? DarkPalette.PillActiveText : DarkPalette.TextPrimary);
                using var hbr = new SolidBrush(selected ? DarkPalette.WithAlpha(DarkPalette.PillActiveText, 195) : DarkPalette.TextMuted);
                float hintWidth = hint.Length == 0 ? 0 : g.MeasureString(hint, hintFont, int.MaxValue, sfR).Width + DarkPalette.Sf(8, dpi);
                g.DrawString(label, selected ? presetBold : presetFont, lb,
                    new RectangleF(pr.X + DarkPalette.Sf(9, dpi), pr.Y, pr.Width - DarkPalette.Sf(17, dpi) - hintWidth, pr.Height), sfL);
                if (hint.Length > 0)
                    g.DrawString(hint, hintFont, hbr, new RectangleF(pr.X, pr.Y, pr.Width - DarkPalette.Sf(8f, dpi), pr.Height), sfR);
            }

            // 右栏顶部：月份导航
            DrawNavGlyphButton(g, _prevYearRect, "«", enabled: _displayYear > 2000, hovered: _hoverNavIndex == 0, dpi, btnFont, sfC);
            DrawNavGlyphButton(g, _prevMonthRect, "‹", enabled: _displayYear > 2000 || _displayMonth > 1, hovered: _hoverNavIndex == 1, dpi, btnFont, sfC);
            DrawNavGlyphButton(g, _nextMonthRect, "›", enabled: CanNavigateNextMonth(), hovered: _hoverNavIndex == 2, dpi, btnFont, sfC);
            DrawNavGlyphButton(g, _nextYearRect, "»", enabled: CanNavigateNextYear(), hovered: _hoverNavIndex == 3, dpi, btnFont, sfC);

            var titleRect = new RectangleF(_prevMonthRect.Right + 2f, _prevMonthRect.Y, Math.Max(40f, _nextMonthRect.Left - _prevMonthRect.Right - 4f), _prevMonthRect.Height);
            using (var tb = new SolidBrush(DarkPalette.TextPrimary))
            {
                g.DrawString($"{_displayYear}年 {_displayMonth}月", monthFont, tb, titleRect, sfC);
            }

            // 星期表头
            float calLeft = leftW + DarkPalette.Sf(12f, dpi);
            float calW = Width - DarkPalette.Sf(12f, dpi) - calLeft;
            float cellW = calW / 7f;
            float weekY = _prevMonthRect.Bottom + DarkPalette.Sf(6f, dpi);
            using (var wb = new SolidBrush(DarkPalette.TextMuted))
            {
                for (int c = 0; c < 7; c++)
                {
                    g.DrawString(WeekHeaders[c], weekFont, wb, new RectangleF(calLeft + c * cellW, weekY, cellW, DarkPalette.Sf(18f, dpi)), sfC);
                }
            }

            // 6×7 日历网格
            var (rangeStart, rangeEnd, isPreview) = GetEffectiveVisualRange();
            float dayRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 3f : 6.5f, dpi);
            Color rangeBandCol = DarkPalette.WithAlpha(DarkPalette.Accent, isPreview ? (DarkPalette.Current.IsLight ? 24 : 36) : (DarkPalette.Current.IsLight ? 34 : 52));

            for (int i = 0; i < _dayCells.Length; i++)
            {
                var (rect, date, inMonth) = _dayCells[i];
                bool isFuture = date > _today;
                bool isToday = date == _today;
                bool isStart = rangeStart.HasValue && date == rangeStart.Value;
                bool isEnd = rangeEnd.HasValue && date == rangeEnd.Value;
                bool inRange = rangeStart.HasValue && rangeEnd.HasValue && date >= rangeStart.Value && date <= rangeEnd.Value;
                bool isHovered = !isFuture && _hoverDay.HasValue && _hoverDay.Value == date;

                float bandPadY = DarkPalette.Sf(2.5f, dpi);
                if (inRange && rangeStart != rangeEnd)
                {
                    var band = new RectangleF(rect.X, rect.Y + bandPadY, rect.Width, rect.Height - bandPadY * 2f);
                    if (isStart)
                    {
                        band = new RectangleF(rect.X + rect.Width * 0.5f, band.Y, rect.Width * 0.5f, band.Height);
                    }
                    else if (isEnd)
                    {
                        band = new RectangleF(rect.X, band.Y, rect.Width * 0.5f, band.Height);
                    }
                    using var bandBrush = new SolidBrush(rangeBandCol);
                    g.FillRectangle(bandBrush, band);
                }

                var inner = new RectangleF(rect.X + DarkPalette.Sf(2.5f, dpi), rect.Y + bandPadY, rect.Width - DarkPalette.Sf(5f, dpi), rect.Height - bandPadY * 2f);

                if (isStart || isEnd)
                {
                    using var selBrush = new SolidBrush(DarkPalette.Accent);
                    DarkPalette.FillRoundedRect(g, selBrush, inner, dayRad);
                }
                else if (isHovered)
                {
                    using var hovBrush = new SolidBrush(DarkPalette.SurfaceHover);
                    DarkPalette.FillRoundedRect(g, hovBrush, inner, dayRad);
                }

                if (isToday && !isStart && !isEnd)
                {
                    using var todayPen = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 185), 1.1f);
                    DarkPalette.DrawRoundedRect(g, todayPen, inner, dayRad);
                }

                Color fg = isStart || isEnd
                    ? DarkPalette.TextOnFill(DarkPalette.Accent)
                    : isFuture
                        ? DarkPalette.WithAlpha(DarkPalette.TextMuted, 95)
                        : !inMonth
                            ? DarkPalette.WithAlpha(DarkPalette.TextMuted, 165)
                            : isToday
                                ? DarkPalette.Accent
                                : DarkPalette.TextPrimary;

                using var db = new SolidBrush(fg);
                g.DrawString(date.Day.ToString(CultureInfo.InvariantCulture), (isStart || isEnd || isToday) ? dayBold : dayFont, db, inner, sfC);
            }

            // 底部摘要与 操作按钮（取消 / 应用）
            float sepY = _cancelBtnRect.Top - DarkPalette.Sf(30f, dpi);
            using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sepPen, calLeft, sepY, Width - DarkPalette.Sf(12f, dpi), sepY);
            }

            var summaryRect = new RectangleF(calLeft, sepY + DarkPalette.Sf(5f, dpi), calW, DarkPalette.Sf(20f, dpi));
            string summaryText;
            Color summaryColor;
            if (!string.IsNullOrWhiteSpace(_validationNote))
            {
                summaryText = _validationNote;
                summaryColor = DarkPalette.WarningAmber;
            }
            else if (rangeStart.HasValue && rangeEnd.HasValue)
            {
                int days = rangeEnd.Value.DayNumber - rangeStart.Value.DayNumber + 1;
                string span = rangeStart.Value == rangeEnd.Value
                    ? rangeStart.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : $"{rangeStart.Value:yyyy-MM-dd} 至 {rangeEnd.Value:yyyy-MM-dd}";
                summaryText = _draftTo.HasValue
                    ? $"{span}（共 {days} 天）"
                    : $"{span} · 点击结束日期或直接应用";
                summaryColor = DarkPalette.TextSecondary;
            }
            else
            {
                summaryText = "请选择起止日期（结束日不晚于今日）";
                summaryColor = DarkPalette.TextMuted;
            }

            using (var sbr = new SolidBrush(summaryColor))
            {
                g.DrawString(summaryText, footerFont, sbr, summaryRect, sfL);
            }

            // 取消按钮
            float btnRad = DarkPalette.Sf(DarkPalette.ControlRadius - 1f, dpi);
            using (var cBg = new SolidBrush(_hoverFooterBtn == 0 ? DarkPalette.SubtleHover : DarkPalette.SubtleBg))
            using (var cBd = new Pen(_hoverFooterBtn == 0 ? DarkPalette.BorderHover : DarkPalette.Border, 1f))
            using (var cFg = new SolidBrush(DarkPalette.TextSecondary))
            {
                DarkPalette.FillRoundedRect(g, cBg, _cancelBtnRect, btnRad);
                DarkPalette.DrawRoundedRect(g, cBd, _cancelBtnRect, btnRad);
                g.DrawString("取消", btnFont, cFg, _cancelBtnRect, sfC);
            }

            // 应用按钮
            bool canApply = TryResolveDraftSelection(out _);
            Color applyBgCol = !canApply
                ? DarkPalette.SubtleBg
                : (_hoverFooterBtn == 1 ? DarkPalette.Blend(Color.White, DarkPalette.Accent, 0.12f) : DarkPalette.Accent);
            using (var aBg = new SolidBrush(applyBgCol))
            using (var aFg = new SolidBrush(canApply ? DarkPalette.TextOnFill(applyBgCol) : DarkPalette.TextMuted))
            {
                DarkPalette.FillRoundedRect(g, aBg, _applyBtnRect, btnRad);
                g.DrawString("应用", btnFont, aFg, _applyBtnRect, sfC);
            }
        }

        private static void DrawNavGlyphButton(Graphics g, RectangleF rect, string glyph, bool enabled, bool hovered, int dpi, Font font, StringFormat sf)
        {
            if (hovered && enabled)
            {
                using var bg = new SolidBrush(DarkPalette.SurfaceHover);
                DarkPalette.FillRoundedRect(g, bg, rect, DarkPalette.Sf(6f, dpi));
            }

            Color fg = !enabled
                ? DarkPalette.WithAlpha(DarkPalette.TextMuted, 90)
                : hovered
                    ? DarkPalette.TextPrimary
                    : DarkPalette.TextSecondary;
            using var br = new SolidBrush(fg);
            g.DrawString(glyph, font, br, rect, sf);
        }

        private bool TryResolveDraftSelection(out DateRangeSelection selection)
        {
            if (_draftFrom.HasValue)
            {
                DateOnly a = _draftFrom.Value;
                DateOnly b = _draftTo ?? a;
                DateOnly from = a <= b ? a : b;
                DateOnly to = a <= b ? b : a;
                if (DateRangeSelection.IsValidCustomRange(from, to, _today))
                {
                    selection = DateRangeSelection.FromCustom(from, to);
                    return true;
                }
            }

            selection = _initialSelection;
            return false;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF pt = e.Location;
            int prevPreset = _hoverPresetIndex;
            int prevNav = _hoverNavIndex;
            int prevBtn = _hoverFooterBtn;
            DateOnly? prevDay = _hoverDay;

            _hoverPresetIndex = -1;
            for (int i = 0; i < _presetRects.Length; i++)
            {
                if (_presetRects[i].Contains(pt))
                {
                    _hoverPresetIndex = i;
                    break;
                }
            }

            _hoverNavIndex = _prevYearRect.Contains(pt) ? 0
                : _prevMonthRect.Contains(pt) ? 1
                : _nextMonthRect.Contains(pt) ? 2
                : _nextYearRect.Contains(pt) ? 3
                : -1;

            _hoverFooterBtn = _cancelBtnRect.Contains(pt) ? 0
                : _applyBtnRect.Contains(pt) ? 1
                : -1;

            _hoverDay = null;
            for (int i = 0; i < _dayCells.Length; i++)
            {
                if (_dayCells[i].Rect.Contains(pt))
                {
                    if (_dayCells[i].Date <= _today)
                    {
                        _hoverDay = _dayCells[i].Date;
                    }
                    break;
                }
            }

            bool interactive = _hoverPresetIndex >= 0 || _hoverNavIndex >= 0 || _hoverFooterBtn >= 0 || _hoverDay.HasValue;
            Cursor = interactive ? Cursors.Hand : Cursors.Default;

            if (prevPreset != _hoverPresetIndex || prevNav != _hoverNavIndex || prevBtn != _hoverFooterBtn || prevDay != _hoverDay)
            {
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverPresetIndex = -1;
            _hoverNavIndex = -1;
            _hoverFooterBtn = -1;
            _hoverDay = null;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            PointF pt = e.Location;

            // 1. 左栏预设点击
            for (int i = 0; i < _presetRects.Length; i++)
            {
                if (!_presetRects[i].Contains(pt))
                {
                    continue;
                }

                DateRangeKind kind = PresetEntries[i].Kind;
                _validationNote = null;
                if (kind == DateRangeKind.Custom)
                {
                    _activePresetHighlight = DateRangeKind.Custom;
                    Invalidate();
                    return;
                }

                Applied?.Invoke(new DateRangeSelection(kind));
                return;
            }

            // 2. 月份导航点击
            if (_prevYearRect.Contains(pt) && _displayYear > 2000)
            {
                _displayYear--;
                ComputeLayout(Size);
                Invalidate();
                return;
            }

            if (_prevMonthRect.Contains(pt) && (_displayYear > 2000 || _displayMonth > 1))
            {
                if (_displayMonth == 1)
                {
                    _displayMonth = 12;
                    _displayYear--;
                }
                else
                {
                    _displayMonth--;
                }
                ComputeLayout(Size);
                Invalidate();
                return;
            }

            if (_nextMonthRect.Contains(pt) && CanNavigateNextMonth())
            {
                if (_displayMonth == 12)
                {
                    _displayMonth = 1;
                    _displayYear++;
                }
                else
                {
                    _displayMonth++;
                }
                ComputeLayout(Size);
                Invalidate();
                return;
            }

            if (_nextYearRect.Contains(pt) && CanNavigateNextYear())
            {
                _displayYear++;
                if (_displayYear == _today.Year && _displayMonth > _today.Month)
                {
                    _displayMonth = _today.Month;
                }
                ComputeLayout(Size);
                Invalidate();
                return;
            }

            // 3. 日历单元格点击
            for (int i = 0; i < _dayCells.Length; i++)
            {
                if (!_dayCells[i].Rect.Contains(pt))
                {
                    continue;
                }

                DateOnly clicked = _dayCells[i].Date;
                if (clicked > _today)
                {
                    _validationNote = "结束日期不得晚于今天";
                    Invalidate();
                    return;
                }

                _validationNote = null;
                _activePresetHighlight = DateRangeKind.Custom;

                if (!_draftFrom.HasValue || _draftTo.HasValue)
                {
                    _draftFrom = clicked;
                    _draftTo = null;
                }
                else
                {
                    if (clicked < _draftFrom.Value)
                    {
                        _draftTo = _draftFrom.Value;
                        _draftFrom = clicked;
                    }
                    else
                    {
                        _draftTo = clicked;
                    }
                }

                if (!_dayCells[i].InCurrentMonth)
                {
                    _displayYear = clicked.Year;
                    _displayMonth = clicked.Month;
                    ComputeLayout(Size);
                }

                Invalidate();
                return;
            }

            // 4. 取消 / 应用按钮
            if (_cancelBtnRect.Contains(pt))
            {
                Cancelled?.Invoke();
                return;
            }

            if (_applyBtnRect.Contains(pt))
            {
                if (TryResolveDraftSelection(out DateRangeSelection customSel))
                {
                    Applied?.Invoke(customSel);
                }
                else
                {
                    _validationNote = "请选择合法的起止日期（结束日不晚于今天）";
                    Invalidate();
                }
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData is Keys.Enter or Keys.Escape || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                Cancelled?.Invoke();
                return;
            }

            if (e.KeyCode == Keys.Enter && TryResolveDraftSelection(out DateRangeSelection sel))
            {
                e.Handled = true;
                Applied?.Invoke(sel);
                return;
            }

            base.OnKeyDown(e);
        }
    }
}

public enum StatusBannerSeverity
{
    Info = 0,
    Warning = 1,
    Danger = 2
}

/// <summary>
/// 顶部常驻异常与提示状态横幅：用于展示刷新异常、数据源部分缺失或暂缓切换目录提示，保留当前已加载数据并提供快捷入口。
/// </summary>
public sealed class StatusBannerBar : Panel
{
    public const float LogicalHeight = 36f;

    private readonly ThemedToolTip _toolTip;
    private string _message = string.Empty;
    private StatusBannerSeverity _severity = StatusBannerSeverity.Warning;
    private string? _primaryActionText;
    private Action? _primaryAction;
    private string? _secondaryActionText;
    private Action? _secondaryAction;
    private bool _dismissible = true;

    private RectangleF _primaryBtnRect;
    private RectangleF _secondaryBtnRect;
    private RectangleF _closeBtnRect;
    private int _hoverZone = -1; // 0: primary, 1: secondary, 2: close

    public StatusBannerBar(ThemedToolTip sharedToolTip)
    {
        _toolTip = sharedToolTip;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        Visible = false;
        BackColor = DarkPalette.HeaderBg;
    }

    public bool IsShowing => Visible && !string.IsNullOrWhiteSpace(_message);

    public void ShowBanner(
        string message,
        StatusBannerSeverity severity = StatusBannerSeverity.Warning,
        string? primaryActionText = null,
        Action? onPrimaryAction = null,
        string? secondaryActionText = null,
        Action? onSecondaryAction = null,
        bool dismissible = true)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            ClearBanner();
            return;
        }

        _message = message.Trim();
        _severity = severity;
        _primaryActionText = primaryActionText;
        _primaryAction = onPrimaryAction;
        _secondaryActionText = secondaryActionText;
        _secondaryAction = onSecondaryAction;
        _dismissible = dismissible;
        _hoverZone = -1;
        Height = DarkPalette.S(LogicalHeight, DeviceDpi);
        _toolTip.SetToolTip(this, _message);

        if (!Visible)
        {
            Visible = true;
        }

        Invalidate();
    }

    public void ClearBanner()
    {
        _message = string.Empty;
        _primaryActionText = null;
        _primaryAction = null;
        _secondaryActionText = null;
        _secondaryAction = null;
        _hoverZone = -1;
        _toolTip.SetToolTip(this, string.Empty);
        if (Visible)
        {
            Visible = false;
        }
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.HeaderBg;
        Height = DarkPalette.S(LogicalHeight, DeviceDpi);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        Color accent = _severity switch
        {
            StatusBannerSeverity.Danger => DarkPalette.DangerRed,
            StatusBannerSeverity.Info => DarkPalette.CyanAccent,
            _ => DarkPalette.WarningAmber
        };

        Color bg = DarkPalette.Blend(accent, DarkPalette.HeaderBg, DarkPalette.Current.IsLight ? 0.10f : 0.14f);
        using (var bgBrush = new SolidBrush(bg))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        // 左侧 3px 语义色条 + 底部极细分隔线
        using (var leftBar = new SolidBrush(accent))
        {
            g.FillRectangle(leftBar, 0, 0, DarkPalette.S(3f, dpi), Height);
        }
        using (var bottomPen = new Pen(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 85 : 65), 1f))
        {
            g.DrawLine(bottomPen, 0, Height - 1, Width, Height - 1);
        }

        float padX = DarkPalette.Sf(16f, dpi);
        float rightEdge = Width - padX;
        float btnH = DarkPalette.Sf(22f, dpi);
        float btnY = (Height - btnH) * 0.5f;

        _closeBtnRect = RectangleF.Empty;
        _secondaryBtnRect = RectangleF.Empty;
        _primaryBtnRect = RectangleF.Empty;

        using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
        using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        if (_dismissible)
        {
            float cs = DarkPalette.Sf(22f, dpi);
            _closeBtnRect = new RectangleF(rightEdge - cs, btnY, cs, cs);
            if (_hoverZone == 2)
            {
                using var hbg = new SolidBrush(DarkPalette.WithAlpha(accent, 34));
                DarkPalette.FillRoundedRect(g, hbg, _closeBtnRect, DarkPalette.Sf(5f, dpi));
            }
            float half = DarkPalette.Sf(3.8f, dpi);
            float cx = _closeBtnRect.X + cs * 0.5f;
            float cy = _closeBtnRect.Y + cs * 0.5f;
            using var xp = new Pen(DarkPalette.TextSecondary, Math.Max(1.2f, DarkPalette.Sf(1.3f, dpi))) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(xp, cx - half, cy - half, cx + half, cy + half);
            g.DrawLine(xp, cx + half, cy - half, cx - half, cy + half);
            rightEdge = _closeBtnRect.Left - DarkPalette.Sf(6f, dpi);
        }

        if (!string.IsNullOrWhiteSpace(_secondaryActionText) && _secondaryAction is not null)
        {
            float w = g.MeasureString(_secondaryActionText, btnFont, 160, StringFormat.GenericTypographic).Width + DarkPalette.Sf(16f, dpi);
            _secondaryBtnRect = new RectangleF(rightEdge - w, btnY, w, btnH);
            DrawActionChip(g, _secondaryBtnRect, _secondaryActionText, accent, primary: false, hovered: _hoverZone == 1, dpi, btnFont, sfC);
            rightEdge = _secondaryBtnRect.Left - DarkPalette.Sf(6f, dpi);
        }

        if (!string.IsNullOrWhiteSpace(_primaryActionText) && _primaryAction is not null)
        {
            float w = g.MeasureString(_primaryActionText, btnFont, 160, StringFormat.GenericTypographic).Width + DarkPalette.Sf(16f, dpi);
            _primaryBtnRect = new RectangleF(rightEdge - w, btnY, w, btnH);
            DrawActionChip(g, _primaryBtnRect, _primaryActionText, accent, primary: true, hovered: _hoverZone == 0, dpi, btnFont, sfC);
            rightEdge = _primaryBtnRect.Left - DarkPalette.Sf(10f, dpi);
        }

        float iconS = DarkPalette.Sf(13f, dpi);
        var iconRect = new RectangleF(padX, (Height - iconS) * 0.5f, iconS, iconS);
        PillIconRenderer.DrawIcon(g, PillIconKind.Alert, iconRect, accent, dpi);

        float textLeft = iconRect.Right + DarkPalette.Sf(8f, dpi);
        float textW = Math.Max(40f, rightEdge - textLeft);
        using var msgFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
        using var msgBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(_message, msgFont, msgBrush, new RectangleF(textLeft, 0f, textW, Height), sfL);
    }

    private static void DrawActionChip(Graphics g, RectangleF rect, string text, Color accent, bool primary, bool hovered, int dpi, Font font, StringFormat sf)
    {
        float r = DarkPalette.Sf(6f, dpi);
        Color fill = primary
            ? DarkPalette.WithAlpha(accent, hovered ? 64 : 42)
            : (hovered ? DarkPalette.SubtleHover : DarkPalette.WithAlpha(DarkPalette.Surface, 180));
        Color border = primary
            ? DarkPalette.WithAlpha(accent, hovered ? 210 : 150)
            : DarkPalette.Border;
        Color fg = primary ? (DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : accent) : DarkPalette.TextSecondary;

        using var bg = new SolidBrush(fill);
        using var bd = new Pen(border, 1f);
        using var tb = new SolidBrush(fg);
        DarkPalette.FillRoundedRect(g, bg, rect, r);
        DarkPalette.DrawRoundedRect(g, bd, rect, r);
        g.DrawString(text, font, tb, rect, sf);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        PointF pt = e.Location;
        int next = _primaryBtnRect.Contains(pt) ? 0
            : _secondaryBtnRect.Contains(pt) ? 1
            : _closeBtnRect.Contains(pt) ? 2
            : -1;
        if (next != _hoverZone)
        {
            _hoverZone = next;
            Cursor = next >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverZone != -1)
        {
            _hoverZone = -1;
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

        PointF pt = e.Location;
        if (_primaryBtnRect.Contains(pt))
        {
            _primaryAction?.Invoke();
        }
        else if (_secondaryBtnRect.Contains(pt))
        {
            _secondaryAction?.Invoke();
        }
        else if (_closeBtnRect.Contains(pt))
        {
            ClearBanner();
        }
    }
}
