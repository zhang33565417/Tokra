#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TokenStatistic.Theme;

namespace TokenStatistic.UI.Controls;

/// <summary>
/// 独立顶层每像素 Alpha 透明 Toast 提示浮窗：
/// - 使用 Win32 UpdateLayeredWindow 永远浮于所有 WinForms 子控件之上，彻底解决父容器 OnPaint Toast 被按钮/分段胶囊压盖的问题；
/// - 共享全站 5 套主题悬浮卡视觉（7 层柔和投影、顶部微高光、Terminal 迷你 HUD 角标）；
/// - 内置 140ms 淡入微落 + 停留 + 180ms 淡出动效，自动停止计时器零空闲占用，鼠标完全穿透不抢焦点。
/// </summary>
public sealed class FloatingToastPopup : IDisposable
{
    private readonly LayeredToastForm _form;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly System.Windows.Forms.Timer _holdTimer;

    private Control? _anchorControl;
    private string _message = string.Empty;
    private bool _isWarning;
    private AnimPhase _phase = AnimPhase.Hidden;
    private float _progress;
    private bool _disposed;

    private enum AnimPhase
    {
        Hidden,
        FadingIn,
        Holding,
        FadingOut
    }

    public FloatingToastPopup()
    {
        _form = new LayeredToastForm();

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        _holdTimer = new System.Windows.Forms.Timer { Interval = 2200 };
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            if (_phase == AnimPhase.Holding)
            {
                _phase = AnimPhase.FadingOut;
                _progress = 1f;
                _animTimer.Start();
            }
        };
    }

    public void Show(Control anchorControl, string message, bool isWarning = false, int durationMs = 2200)
    {
        if (_disposed || anchorControl.IsDisposed || !anchorControl.Visible || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        Form? hostForm = anchorControl.FindForm();
        if (hostForm is null || hostForm.IsDisposed || !hostForm.Visible || hostForm.WindowState == FormWindowState.Minimized)
        {
            return;
        }

        _anchorControl = anchorControl;
        _message = message.Trim();
        _isWarning = isWarning;

        int dpi = anchorControl.DeviceDpi;
        Rectangle anchorScreen = anchorControl.RectangleToScreen(anchorControl.ClientRectangle);
        Point topCenter = new(anchorScreen.Left + anchorScreen.Width / 2, anchorScreen.Top + DarkPalette.S(8, dpi));

        _holdTimer.Stop();
        _holdTimer.Interval = Math.Max(800, durationMs);
        _form.PrepareSurface(_message, _isWarning, topCenter, dpi);

        _phase = AnimPhase.FadingIn;
        _progress = 0.08f;
        _form.ShowAnimated(_progress);
        _animTimer.Start();
    }

    public void HideImmediate()
    {
        _animTimer.Stop();
        _holdTimer.Stop();
        _phase = AnimPhase.Hidden;
        _form.HidePopup();
    }

    public void RefreshTheme()
    {
        if (_disposed || _phase == AnimPhase.Hidden || _anchorControl is null || _anchorControl.IsDisposed || !_anchorControl.Visible)
        {
            return;
        }

        int dpi = _anchorControl.DeviceDpi;
        Rectangle anchorScreen = _anchorControl.RectangleToScreen(_anchorControl.ClientRectangle);
        Point topCenter = new(anchorScreen.Left + anchorScreen.Width / 2, anchorScreen.Top + DarkPalette.S(8, dpi));
        _form.PrepareSurface(_message, _isWarning, topCenter, dpi);
        _form.ApplyProgress(_phase == AnimPhase.Holding ? 1f : _progress, fallingIn: _phase == AnimPhase.FadingIn);
    }

    /// <summary>
    /// 使用与真实浮窗完全一致的 GDI+ 渲染管线生成预览位图（供截图 QA 校验）。
    /// </summary>
    public static Bitmap RenderPreviewBitmap(string message, bool isWarning = false, int dpi = 96)
    {
        return RenderToastBitmap(message, isWarning, dpi, out _, out _);
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (_disposed || _anchorControl is null || _anchorControl.IsDisposed || !_anchorControl.Visible)
        {
            HideImmediate();
            return;
        }

        Form? hostForm = _anchorControl.FindForm();
        if (hostForm is null || hostForm.IsDisposed || !hostForm.Visible || hostForm.WindowState == FormWindowState.Minimized)
        {
            HideImmediate();
            return;
        }

        if (_phase == AnimPhase.FadingIn)
        {
            _progress = Math.Min(1f, _progress + 0.14f);
            _form.ApplyProgress(_progress, fallingIn: true);
            if (_progress >= 1f)
            {
                _animTimer.Stop();
                _phase = AnimPhase.Holding;
                _holdTimer.Start();
            }
        }
        else if (_phase == AnimPhase.FadingOut)
        {
            _progress = Math.Max(0f, _progress - 0.12f);
            _form.ApplyProgress(_progress, fallingIn: false);
            if (_progress <= 0f)
            {
                HideImmediate();
            }
        }
        else
        {
            _animTimer.Stop();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _animTimer.Stop();
        _animTimer.Dispose();
        _holdTimer.Stop();
        _holdTimer.Dispose();
        _form.Dispose();
    }

    private static Bitmap RenderToastBitmap(
        string message,
        bool isWarning,
        int dpi,
        out Size cardSize,
        out int shadowMarginPx)
    {
        var pal = DarkPalette.GetTooltipPalette();
        Color accentColor = isWarning ? Color.FromArgb(0xFB, 0xBF, 0x24) : Color.FromArgb(0x34, 0xD3, 0x99);

        float padLeft = DarkPalette.Sf(12f, dpi);
        float padRight = DarkPalette.Sf(15f, dpi);
        float padY = DarkPalette.Sf(8.5f, dpi);
        float iconD = DarkPalette.Sf(16f, dpi);
        float iconGap = DarkPalette.Sf(8f, dpi);

        using var font = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold);
        using var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };

        float textW;
        using (var tmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (var mg = Graphics.FromImage(tmp))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            textW = Math.Min(DarkPalette.Sf(420f, dpi), mg.MeasureString(message, font, 1200, sfMeasure).Width);
        }

        float cardW = MathF.Ceiling(padLeft + iconD + iconGap + textW + padRight);
        float cardH = MathF.Ceiling(Math.Max(DarkPalette.Sf(34f, dpi), DarkPalette.Sf(18f, dpi) + padY * 2f));
        cardSize = new Size((int)cardW, (int)cardH);

        shadowMarginPx = Math.Max(16, DarkPalette.S(18, dpi));
        var bmp = new Bitmap((int)cardW + shadowMarginPx * 2, (int)cardH + shadowMarginPx * 2, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        DarkPalette.ConfigureHighQuality(g);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var cardRect = new RectangleF(shadowMarginPx, shadowMarginPx, cardW - 1f, cardH - 1f);
        DarkPalette.PaintTooltipSurface(g, cardRect, dpi, drawSoftShadow: true);

        // 精致语义图标圆徽章（成功翠绿对勾 / 警示琥珀叹号）
        float ix = cardRect.X + padLeft;
        float iy = cardRect.Y + (cardRect.Height - iconD) * 0.5f;
        var iconRect = new RectangleF(ix, iy, iconD, iconD);
        using (var fill = new SolidBrush(Color.FromArgb(44, accentColor)))
        using (var ring = new Pen(Color.FromArgb(190, accentColor), 1.2f))
        {
            g.FillEllipse(fill, iconRect);
            g.DrawEllipse(ring, iconRect);
        }

        using var glyphPen = new Pen(accentColor, Math.Max(1.5f, DarkPalette.Sf(1.65f, dpi)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        if (isWarning)
        {
            float cx = iconRect.X + iconRect.Width * 0.5f;
            g.DrawLine(glyphPen, cx, iconRect.Y + iconD * 0.26f, cx, iconRect.Y + iconD * 0.56f);
            using var dotBrush = new SolidBrush(accentColor);
            float dotR = DarkPalette.Sf(1.15f, dpi);
            g.FillEllipse(dotBrush, cx - dotR, iconRect.Y + iconD * 0.72f - dotR, dotR * 2f, dotR * 2f);
        }
        else
        {
            PointF p1 = new(iconRect.X + iconD * 0.27f, iconRect.Y + iconD * 0.53f);
            PointF p2 = new(iconRect.X + iconD * 0.44f, iconRect.Y + iconD * 0.70f);
            PointF p3 = new(iconRect.X + iconD * 0.74f, iconRect.Y + iconD * 0.34f);
            g.DrawLines(glyphPen, [p1, p2, p3]);
        }

        using var textBrush = new SolidBrush(pal.TextPrimary);
        using var sfText = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        float tx = ix + iconD + iconGap;
        g.DrawString(message, font, textBrush, new RectangleF(tx, cardRect.Y, Math.Max(20f, cardRect.Right - padRight - tx + 4f), cardRect.Height), sfText);

        return bmp;
    }

    private sealed class LayeredToastForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_HIDE = 0;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        private Bitmap? _surfaceBitmap;
        private Point _targetLocation;
        private int _slidePx;
        private bool _isShown;

        public LayeredToastForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(1, 1);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }

            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = (IntPtr)HTTRANSPARENT;
                return;
            }

            base.WndProc(ref m);
        }

        public void PrepareSurface(string message, bool isWarning, Point anchorTopCenterScreen, int dpi)
        {
            if (!IsHandleCreated)
            {
                CreateHandle();
            }

            Bitmap bmp = RenderToastBitmap(message, isWarning, dpi, out Size cardSize, out int shadowMargin);
            _surfaceBitmap?.Dispose();
            _surfaceBitmap = bmp;
            _slidePx = Math.Max(4, DarkPalette.S(6, dpi));

            Rectangle work = Screen.FromPoint(anchorTopCenterScreen).WorkingArea;
            int edgePad = DarkPalette.S(8, dpi);
            int cardX = Math.Clamp(
                anchorTopCenterScreen.X - cardSize.Width / 2,
                work.Left + edgePad,
                Math.Max(work.Left + edgePad, work.Right - cardSize.Width - edgePad));
            int cardY = Math.Clamp(
                anchorTopCenterScreen.Y,
                work.Top + edgePad,
                Math.Max(work.Top + edgePad, work.Bottom - cardSize.Height - edgePad));

            _targetLocation = new Point(cardX - shadowMargin, cardY - shadowMargin);
        }

        public void ShowAnimated(float initialProgress)
        {
            ApplyProgress(initialProgress, fallingIn: true);
            if (!_isShown && IsHandleCreated)
            {
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
                _isShown = true;
            }
        }

        public void ApplyProgress(float progress, bool fallingIn)
        {
            if (_surfaceBitmap is null || !IsHandleCreated)
            {
                return;
            }

            float clamped = Math.Clamp(progress, 0f, 1f);
            float eased = fallingIn ? (1f - MathF.Pow(1f - clamped, 3f)) : clamped;
            byte alpha = (byte)Math.Clamp((int)MathF.Round(eased * 255f), 0, 255);
            int offsetY = fallingIn ? -(int)MathF.Round((1f - eased) * _slidePx) : 0;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                hBitmap = _surfaceBitmap.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                var size = new NativeSize(_surfaceBitmap.Width, _surfaceBitmap.Height);
                var srcPt = new NativePoint(0, 0);
                var dstPt = new NativePoint(_targetLocation.X, _targetLocation.Y + offsetY);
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

        public void HidePopup()
        {
            if (_isShown && IsHandleCreated)
            {
                ShowWindow(Handle, SW_HIDE);
            }

            _isShown = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _surfaceBitmap?.Dispose();
                _surfaceBitmap = null;
            }

            base.Dispose(disposing);
        }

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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
