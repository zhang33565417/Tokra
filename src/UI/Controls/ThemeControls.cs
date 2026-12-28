#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Theme;

namespace Tokra.UI.Controls;

public enum PillIconKind
{
    None,
    Overview,
    Heatmap,
    Projects,
    Share,
    ModelHealth,
    MiniHud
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

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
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
            : DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Bold);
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
            ? DarkPalette.CreateMonoPixelFont(11.1f, dpi, FontStyle.Bold)
            : DarkPalette.CreateUiPixelFont(11.3f, dpi, _isActive ? FontStyle.Bold : FontStyle.Regular);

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
        }
    }
}
