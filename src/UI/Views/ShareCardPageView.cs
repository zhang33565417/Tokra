#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TokenStatistic.Models;
using TokenStatistic.Services;
using TokenStatistic.Theme;
using TokenStatistic.UI.Controls;

namespace TokenStatistic.UI.Views;

public enum SharePosterStyle
{
    Cyber,
    Gold,
    Paper
}

/// <summary>
/// 页签 4：AI 算力战绩卡（Share Card）。
/// - 三套海报皮肤（赛博霓虹 / 极简黑金 / 晨纸清新）；
/// - 鼠标滑动全息高光追踪动效；
/// - 100% 绑定当前时间范围与工具筛选的真实本地统计；
/// - 一键复制文本战绩摘要（带浮层 Toast 反馈）与一键保存 2 倍高清 PNG 海报。
/// </summary>
public sealed class ShareCardPageView : Panel
{
    private readonly SegmentedPillBar<SharePosterStyle> _styleBar;
    private readonly PrimaryGradientButton _copyButton;
    private readonly PillActionButton _exportPngButton;
    private readonly HoloPosterCard _posterCard;
    private readonly FloatingToastPopup _toastPopup;

    private TokenSnapshot? _snapshot;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private SharePosterStyle _posterStyle = SharePosterStyle.Cyber;

    public ShareCardPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _posterCard = new HoloPosterCard();

        _styleBar = new SegmentedPillBar<SharePosterStyle>(
            [
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Cyber, "赛博霓虹"),
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Gold, "极简黑金"),
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Paper, "晨纸清新")
            ],
            _posterStyle,
            sharedToolTip)
        {
            FontLogicalPx = 10.6f,
            HorizontalItemPadPx = 9.5f
        };
        _styleBar.SelectionChanged += style =>
        {
            _posterStyle = style;
            _posterCard.SetStyle(style);
        };

        _copyButton = new PrimaryGradientButton { Text = "复制战绩摘要" };
        _copyButton.Click += (_, _) => CopySummaryToClipboard();
        sharedToolTip.SetToolTip(_copyButton, "将当前真实算力战绩摘要复制到剪贴板");

        _exportPngButton = new PillActionButton { Text = "保存 PNG" };
        _exportPngButton.Click += (_, _) => ExportPosterPng();
        sharedToolTip.SetToolTip(_exportPngButton, "将战绩海报以 2 倍高清 PNG 导出到本地");

        Controls.AddRange([_styleBar, _copyButton, _exportPngButton, _posterCard]);

        _toastPopup = new FloatingToastPopup();
    }

    public void SetPosterStyle(SharePosterStyle style)
    {
        _posterStyle = style;
        _styleBar.SelectedValue = style;
        _posterCard.SetStyle(style);
    }

    public void SetTiltPreviewForCapture(float? normX, float? normY)
    {
        _posterCard.SetImmediateTiltForCapture(normX, normY);
    }

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
    {
        _snapshot = snap;
        _unitMode = unitMode;
        _posterCard.UpdateData(snap, unitMode);
    }

    public void ApplyTheme()
    {
        LayoutControls();
        _toastPopup.RefreshTheme();
        Invalidate(true);
    }

    public void HideToast()
    {
        _toastPopup.HideImmediate();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toastPopup.HideImmediate();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutControls();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toastPopup.Dispose();
        }

        base.Dispose(disposing);
    }

    private void LayoutControls()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        int dpi = DeviceDpi;
        int padX = DarkPalette.S(12f, dpi);
        int maxContentW = Math.Min(w - padX * 2, DarkPalette.S(820f, dpi));
        int left = (w - maxContentW) / 2;
        int top = DarkPalette.S(8f, dpi);

        bool narrow = maxContentW < DarkPalette.S(710f, dpi);
        int ctrlH = DarkPalette.S(30f, dpi);
        int gap = DarkPalette.S(8f, dpi);

        Size copySz = _copyButton.GetPreferredSizePx(ctrlH);
        Size exportSz = _exportPngButton.GetPreferredButtonSize(ctrlH);
        Size styleSz = _styleBar.GetPreferredBarSize(ctrlH);

        int controlsY = narrow ? top + DarkPalette.S(42f, dpi) : top + DarkPalette.S(4f, dpi);
        int rightEdge = left + maxContentW;

        _copyButton.Bounds = new Rectangle(rightEdge - copySz.Width, controlsY, copySz.Width, ctrlH);
        _exportPngButton.Bounds = new Rectangle(_copyButton.Left - gap - exportSz.Width, controlsY, exportSz.Width, ctrlH);
        _styleBar.Bounds = new Rectangle(Math.Max(left, _exportPngButton.Left - gap - styleSz.Width), controlsY, styleSz.Width, ctrlH);

        int posterTop = controlsY + ctrlH + DarkPalette.S(10f, dpi);
        int stagePad = DarkPalette.S(HoloPosterCard.StagePaddingLogicalPx, dpi);
        int cardH = Math.Clamp(h - posterTop - stagePad * 2 - DarkPalette.S(6f, dpi), DarkPalette.S(328f, dpi), DarkPalette.S(360f, dpi));
        int stageW = Math.Min(w - DarkPalette.S(8f, dpi), maxContentW + stagePad * 2);
        int stageH = Math.Min(h - posterTop - DarkPalette.S(2f, dpi), cardH + stagePad * 2);
        int stageLeft = Math.Max(0, (w - stageW) / 2);
        _posterCard.Bounds = new Rectangle(stageLeft, posterTop, stageW, stageH);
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

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        int padX = DarkPalette.S(12f, dpi);
        int maxContentW = Math.Min(Width - padX * 2, DarkPalette.S(820f, dpi));
        int left = (Width - maxContentW) / 2;
        int top = DarkPalette.S(8f, dpi);
        bool narrow = maxContentW < DarkPalette.S(710f, dpi);
        float titleMaxW = narrow ? maxContentW : Math.Max(120f, _styleBar.Left - left - DarkPalette.Sf(14f, dpi));

        using (var tFont = DarkPalette.CreateUiPixelFont(13.5f, dpi, FontStyle.Bold))
        using (var tBrush = new SolidBrush(DarkPalette.TextPrimary))
        using (var sFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular))
        using (var sBrush = new SolidBrush(DarkPalette.TextMuted))
        using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString("AI 算力战绩海报", tFont, tBrush, new RectangleF(left, top, titleMaxW, DarkPalette.Sf(19f, dpi)), sfL);
            g.DrawString("移动鼠标体验全息光效，一键复制文本摘要或导出高清 PNG", sFont, sBrush, new RectangleF(left, top + DarkPalette.Sf(21f, dpi), titleMaxW, DarkPalette.Sf(16f, dpi)), sfL);
        }
    }

    private void CopySummaryToClipboard()
    {
        if (_snapshot is null)
        {
            ShowToast("暂无可复制的本地统计数据", isWarning: true);
            return;
        }

        string period = GetPeriodLabel(_snapshot.Range);
        string topModel = _snapshot.ByModel.FirstOrDefault()?.ModelName ?? "-";
        string text =
            $"Tokra Pro · {period}\n" +
            $"总消耗: {TokenAggregatorService.FormatTokens(_snapshot.TotalTokens, _unitMode)} ({_snapshot.TotalCalls:N0} 次调用)\n" +
            $"缓存命中率: {TokenAggregatorService.FormatPercent(_snapshot.CacheHitRate)} (缓存已省 {ModelPricingService.FormatUsd(_snapshot.CacheSavedUsd)})\n" +
            $"等效 API 账单: {ModelPricingService.FormatUsd(_snapshot.EstimatedCostUsd)}\n" +
            $"主力模型: {topModel}";
        try
        {
            Clipboard.SetText(text);
            ShowToast("已复制算力战绩摘要到剪贴板！", isWarning: false);
        }
        catch
        {
            ShowToast("剪贴板暂时被占用，请重试", isWarning: true);
        }
    }

    private void ExportPosterPng()
    {
        if (_snapshot is null)
        {
            ShowToast("暂无可导出的本地统计数据", isWarning: true);
            return;
        }

        using var dlg = new SaveFileDialog
        {
            Title = "保存 AI 算力战绩卡 (2x 高清 PNG)",
            Filter = "PNG 图像 (*.png)|*.png",
            FileName = $"Tokra-Card-{DateTime.Now:yyyyMMdd-HHmm}.png"
        };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        try
        {
            using Bitmap bmp = _posterCard.RenderHighResExport(scale: 2);
            bmp.Save(dlg.FileName, ImageFormat.Png);
            ShowToast("已保存 2x 高清战绩卡 PNG！", isWarning: false);
        }
        catch (Exception ex)
        {
            ShowToast($"导出失败：{ex.Message}", isWarning: true);
        }
    }

    private void ShowToast(string msg, bool isWarning = false)
    {
        _toastPopup.Show(this, msg, isWarning);
    }

    private static string GetPeriodLabel(TimeRangePreset range) => range switch
    {
        TimeRangePreset.Today => "今日算力账单",
        TimeRangePreset.Last7Days => "近 7 天算力账单",
        TimeRangePreset.Last30Days => "近 30 天算力账单",
        _ => "历史累计算力账单"
    };

    // ==================== 3D 透视全息战绩海报控件 ====================

    private sealed class HoloPosterCard : Control
    {
        public const float StagePaddingLogicalPx = 22f;
        private const float MaxTiltDeg = 7.5f; // 对齐并微强化原型 3D 晃动立体感（rotateX/rotateY）

        private readonly System.Windows.Forms.Timer _animTimer;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private SharePosterStyle _style = SharePosterStyle.Cyber;

        private bool _hovered;
        private PointF _mouseNorm = new(0.5f, 0.5f);
        private float _targetRx;
        private float _targetRy;
        private float _currentRx;
        private float _currentRy;
        private float _targetSheen;
        private float _currentSheen;

        // 缓存平坦基图与像素数组（含 1px 透明防锯齿外边），避免每帧重排文字
        private Bitmap? _baseBitmap;
        private int[]? _basePixels;
        private int _baseW;
        private int _baseH;
        private bool _baseDirty = true;

        // 复用 3D 透视输出帧缓冲，避免 60fps 交互期间产生 GC 分配
        private Bitmap? _warpBitmap;
        private int[]? _warpPixels;
        private int _warpW;
        private int _warpH;

        public HoloPosterCard()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.SupportsTransparentBackColor
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = Color.Transparent;

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += OnAnimationTick;
        }

        public void SetStyle(SharePosterStyle style)
        {
            _style = style;
            _baseDirty = true;
            Invalidate();
        }

        public void SetImmediateTiltForCapture(float? normX, float? normY)
        {
            _animTimer.Stop();
            if (normX.HasValue && normY.HasValue)
            {
                float nx = Math.Clamp(normX.Value, 0f, 1f);
                float ny = Math.Clamp(normY.Value, 0f, 1f);
                _hovered = true;
                _mouseNorm = new PointF(nx, ny);
                _targetRx = _currentRx = (0.5f - ny) * (MaxTiltDeg * 2f);
                _targetRy = _currentRy = (nx - 0.5f) * (MaxTiltDeg * 2f);
                _targetSheen = _currentSheen = 1f;
            }
            else
            {
                _hovered = false;
                _mouseNorm = new PointF(0.5f, 0.5f);
                _targetRx = _currentRx = 0f;
                _targetRy = _currentRy = 0f;
                _targetSheen = _currentSheen = 0f;
            }

            Invalidate();
        }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _baseDirty = true;
            Invalidate();
        }

        public Bitmap RenderHighResExport(int scale = 2)
        {
            RectangleF cardRect = GetLogicalCardRect();
            int w = Math.Max(640, (int)Math.Round(cardRect.Width)) * scale;
            int h = Math.Max(340, (int)Math.Round(cardRect.Height)) * scale;
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            PaintPoster(g, new RectangleF(0, 0, w, h), DeviceDpi * scale, drawInteractiveSheen: false);
            return bmp;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            _baseDirty = true;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            _targetSheen = 1f;
            EnsureAnimating();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            RectangleF card = GetLogicalCardRect();
            if (card.Width <= 1f || card.Height <= 1f)
            {
                return;
            }

            if (card.Contains(e.X, e.Y))
            {
                _hovered = true;
                float nx = Math.Clamp((e.X - card.X) / card.Width, 0f, 1f);
                float ny = Math.Clamp((e.Y - card.Y) / card.Height, 0f, 1f);
                _mouseNorm = new PointF(nx, ny);
                _targetRx = (0.5f - ny) * (MaxTiltDeg * 2f);
                _targetRy = (nx - 0.5f) * (MaxTiltDeg * 2f);
                _targetSheen = 1f;
            }
            else if (_hovered)
            {
                ResetTiltTarget();
            }

            EnsureAnimating();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            ResetTiltTarget();
            EnsureAnimating();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                _baseBitmap?.Dispose();
                _warpBitmap?.Dispose();
            }

            base.Dispose(disposing);
        }

        private void ResetTiltTarget()
        {
            _hovered = false;
            _targetRx = 0f;
            _targetRy = 0f;
            _targetSheen = 0f;
        }

        private void EnsureAnimating()
        {
            if (!_animTimer.Enabled)
            {
                _animTimer.Start();
            }
        }

        private void OnAnimationTick(object? sender, EventArgs e)
        {
            const float ease = 0.22f;
            _currentRx += (_targetRx - _currentRx) * ease;
            _currentRy += (_targetRy - _currentRy) * ease;
            _currentSheen += (_targetSheen - _currentSheen) * 0.20f;

            bool settled =
                Math.Abs(_targetRx - _currentRx) < 0.03f &&
                Math.Abs(_targetRy - _currentRy) < 0.03f &&
                Math.Abs(_targetSheen - _currentSheen) < 0.01f;

            if (settled)
            {
                _currentRx = _targetRx;
                _currentRy = _targetRy;
                _currentSheen = _targetSheen;
                if (!_hovered)
                {
                    _animTimer.Stop();
                }
            }

            Invalidate();
        }

        private RectangleF GetLogicalCardRect()
        {
            float pad = DarkPalette.Sf(StagePaddingLogicalPx, DeviceDpi);
            float cw = Math.Max(120f, Width - pad * 2f);
            float ch = Math.Max(120f, Height - pad * 2f);
            return new RectangleF((Width - cw) * 0.5f, (Height - ch) * 0.5f, cw, ch);
        }

        private void EnsureBaseBitmap(RectangleF cardRect)
        {
            int targetW = Math.Max(4, (int)Math.Round(cardRect.Width) + 2);
            int targetH = Math.Max(4, (int)Math.Round(cardRect.Height) + 2);
            if (!_baseDirty && _baseBitmap is not null && _basePixels is not null && _baseW == targetW && _baseH == targetH)
            {
                return;
            }

            _baseBitmap?.Dispose();
            _baseW = targetW;
            _baseH = targetH;
            _baseBitmap = new Bitmap(_baseW, _baseH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(_baseBitmap))
            {
                g.Clear(Color.Transparent);
                // 留 1px 透明防锯齿边距，供 3D 透视双线性采样产生平滑边缘
                PaintPoster(g, new RectangleF(1f, 1f, _baseW - 2f, _baseH - 2f), DeviceDpi, drawInteractiveSheen: false);
            }

            _basePixels = new int[_baseW * _baseH];
            var bd = _baseBitmap.LockBits(new Rectangle(0, 0, _baseW, _baseH), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                Marshal.Copy(bd.Scan0, _basePixels, 0, _basePixels.Length);
            }
            finally
            {
                _baseBitmap.UnlockBits(bd);
            }

            _baseDirty = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            RectangleF cardRect = GetLogicalCardRect();
            EnsureBaseBitmap(cardRect);
            if (_baseBitmap is null || _basePixels is null)
            {
                return;
            }

            bool isTilted = Math.Abs(_currentRx) > 0.04f || Math.Abs(_currentRy) > 0.04f || _currentSheen > 0.01f;

            // 1. 随 3D 倾斜反向偏移的立体悬浮投影
            PaintDynamicShadow(g, cardRect, dpi);

            if (!isTilted)
            {
                // 静止状态直接像素级 1:1 输出缓存基图，保持最高清晰度
                g.DrawImageUnscaled(_baseBitmap, (int)Math.Round(cardRect.X) - 1, (int)Math.Round(cardRect.Y) - 1);
                return;
            }

            // 2. 真 3D 透视投影计算四角（perspective: 1100px, rotateX, rotateY）
            float cx = cardRect.X + cardRect.Width * 0.5f;
            float cy = cardRect.Y + cardRect.Height * 0.5f;
            float hw = _baseW * 0.5f;
            float hh = _baseH * 0.5f;
            float perspD = DarkPalette.Sf(1100f, dpi);

            double radX = _currentRx * (Math.PI / 180.0);
            double radY = _currentRy * (Math.PI / 180.0);
            double cosX = Math.Cos(radX);
            double sinX = Math.Sin(radX);
            double cosY = Math.Cos(radY);
            double sinY = Math.Sin(radY);

            PointF ProjectCorner(float u0, float v0)
            {
                // 绕 X 轴旋转（上方压低、下方抬起）再绕 Y 轴旋转（右侧压低、左侧抬起）
                double x1 = u0;
                double y1 = v0 * cosX;
                double z1 = v0 * sinX;

                double x2 = x1 * cosY + z1 * sinY;
                double y2 = y1;
                double z2 = -x1 * sinY + z1 * cosY;

                double scale = perspD / Math.Max(200.0, perspD - z2);
                return new PointF((float)(cx + x2 * scale), (float)(cy + y2 * scale));
            }

            PointF p0 = ProjectCorner(-hw, -hh); // 左上
            PointF p1 = ProjectCorner(hw, -hh);  // 右上
            PointF p2 = ProjectCorner(hw, hh);   // 右下
            PointF p3 = ProjectCorner(-hw, hh);  // 左下

            if (RenderPerspectiveWarp(p0, p1, p2, p3))
            {
                g.DrawImageUnscaled(_warpBitmap!, 0, 0);
            }
            else
            {
                g.DrawImageUnscaled(_baseBitmap, (int)Math.Round(cardRect.X) - 1, (int)Math.Round(cardRect.Y) - 1);
            }
        }

        private void PaintDynamicShadow(Graphics g, RectangleF cardRect, int dpi)
        {
            float rad = DarkPalette.Sf(20f, dpi);
            // 卡片向右下按压时阴影向反方向收缩并微偏移，增强 3D 浮空立体感
            float shiftX = -_currentRy * DarkPalette.Sf(1.4f, dpi);
            float shiftY = DarkPalette.Sf(7f, dpi) + _currentRx * DarkPalette.Sf(1.1f, dpi);
            float baseAlpha = DarkPalette.Current.IsLight ? 24f : 56f;
            float liftBoost = _currentSheen * (DarkPalette.Current.IsLight ? 14f : 26f);

            for (int layer = 3; layer >= 1; layer--)
            {
                float inflate = DarkPalette.Sf(layer * 3.2f, dpi);
                var shRect = new RectangleF(
                    cardRect.X + shiftX - inflate * 0.5f,
                    cardRect.Y + shiftY - inflate * 0.25f,
                    cardRect.Width + inflate,
                    cardRect.Height + inflate * 0.7f);
                int alpha = Math.Clamp((int)Math.Round((baseAlpha + liftBoost) / (layer * 1.45f)), 4, 90);
                using var b = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
                DarkPalette.FillRoundedRect(g, b, shRect, rad + inflate * 0.3f);
            }
        }

        private bool RenderPerspectiveWarp(PointF p0, PointF p1, PointF p2, PointF p3)
        {
            int dstW = Width;
            int dstH = Height;
            if (dstW <= 2 || dstH <= 2 || _basePixels is null)
            {
                return false;
            }

            if (_warpBitmap is null || _warpPixels is null || _warpW != dstW || _warpH != dstH)
            {
                _warpBitmap?.Dispose();
                _warpW = dstW;
                _warpH = dstH;
                _warpBitmap = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                _warpPixels = new int[dstW * dstH];
            }

            // 1. 求单位正方形 [0,1]^2 -> 四边形 (p0, p1, p2, p3) 的正向单应性矩阵 H
            double dx1 = p1.X - p2.X;
            double dx2 = p3.X - p2.X;
            double sx = p0.X - p1.X + p2.X - p3.X;
            double dy1 = p1.Y - p2.Y;
            double dy2 = p3.Y - p2.Y;
            double sy = p0.Y - p1.Y + p2.Y - p3.Y;

            double denom = dx1 * dy2 - dx2 * dy1;
            if (Math.Abs(denom) < 1e-6)
            {
                return false;
            }

            double gCol = (sx * dy2 - dx2 * sy) / denom;
            double hCol = (dx1 * sy - sx * dy1) / denom;

            double a = p1.X - p0.X + gCol * p1.X;
            double b = p3.X - p0.X + hCol * p3.X;
            double c = p0.X;
            double d = p1.Y - p0.Y + gCol * p1.Y;
            double e = p3.Y - p0.Y + hCol * p3.Y;
            double f = p0.Y;

            // 2. 求 3x3 伴随矩阵（与逆矩阵成比例，齐次除法直接消去行列式常数）
            double i00 = e - f * hCol;
            double i01 = c * hCol - b;
            double i02 = b * f - c * e;
            double i10 = f * gCol - d;
            double i11 = a - c * gCol;
            double i12 = c * d - a * f;
            double i20 = d * hCol - e * gCol;
            double i21 = b * gCol - a * hCol;
            double i22 = a * e - b * d;

            Array.Clear(_warpPixels, 0, _warpPixels.Length);

            int minX = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X))) - 1, 0, dstW - 1);
            int maxX = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X))) + 1, 0, dstW - 1);
            int minY = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y))) - 1, 0, dstH - 1);
            int maxY = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y))) + 1, 0, dstH - 1);

            int srcW = _baseW;
            int srcH = _baseH;
            int srcMaxX = srcW - 2;
            int srcMaxY = srcH - 2;
            int[] src = _basePixels;
            int[] dst = _warpPixels;

            double mx = _mouseNorm.X;
            double my = _mouseNorm.Y;
            double sheenStrength = _currentSheen * (_style == SharePosterStyle.Paper ? 0.24 : 0.21);
            double tiltShadeX = _currentRy / MaxTiltDeg; // 随倾斜产生微弱受光面明暗变化
            double tiltShadeY = _currentRx / MaxTiltDeg;

            for (int y = minY; y <= maxY; y++)
            {
                double py = y + 0.5;
                double rowU = i01 * py + i02 + i00 * (minX + 0.5);
                double rowV = i11 * py + i12 + i10 * (minX + 0.5);
                double rowW = i21 * py + i22 + i20 * (minX + 0.5);
                int rowOffset = y * dstW;

                for (int x = minX; x <= maxX; x++)
                {
                    if (Math.Abs(rowW) > 1e-8)
                    {
                        double invW = 1.0 / rowW;
                        double uNorm = rowU * invW;
                        double vNorm = rowV * invW;

                        if (uNorm >= 0.0 && uNorm <= 1.0 && vNorm >= 0.0 && vNorm <= 1.0)
                        {
                            double sxPos = uNorm * (srcW - 1);
                            double syPos = vNorm * (srcH - 1);
                            int ix = (int)sxPos;
                            int iy = (int)syPos;
                            if (ix > srcMaxX) ix = srcMaxX;
                            if (iy > srcMaxY) iy = srcMaxY;

                            int fx = (int)((sxPos - ix) * 256.0);
                            int fy = (int)((syPos - iy) * 256.0);
                            int ifx = 256 - fx;
                            int ify = 256 - fy;

                            int idx = iy * srcW + ix;
                            int c00 = src[idx];
                            int c10 = src[idx + 1];
                            int c01 = src[idx + srcW];
                            int c11 = src[idx + srcW + 1];

                            int w00 = ifx * ify;
                            int w10 = fx * ify;
                            int w01 = ifx * fy;
                            int w11 = fx * fy;

                            int pa = ((c00 >>> 24) * w00 + (c10 >>> 24) * w10 + (c01 >>> 24) * w01 + (c11 >>> 24) * w11) >>> 16;
                            if (pa > 0)
                            {
                                int pr = (((c00 >> 16) & 0xFF) * w00 + ((c10 >> 16) & 0xFF) * w10 + ((c01 >> 16) & 0xFF) * w01 + ((c11 >> 16) & 0xFF) * w11) >>> 16;
                                int pg = (((c00 >> 8) & 0xFF) * w00 + ((c10 >> 8) & 0xFF) * w10 + ((c01 >> 8) & 0xFF) * w01 + ((c11 >> 8) & 0xFF) * w11) >>> 16;
                                int pb = ((c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 + (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11) >>> 16;

                                // 叠加原型鼠标跟随全息径向光泽 + 3D 倾斜受光面扫光
                                double du = (uNorm - mx) * 1.45;
                                double dv = vNorm - my;
                                double dist2 = du * du + dv * dv;
                                double spot = dist2 < 0.38 ? (1.0 - dist2 / 0.38) : 0.0;
                                double diagBand = 1.0 - Math.Min(1.0, Math.Abs((uNorm * 0.7 + vNorm * 0.5) - (mx * 0.7 + my * 0.5)) * 3.6);
                                double lightBoost = (spot * spot * 0.85 + diagBand * 0.25) * sheenStrength;

                                // 面向观察者抬起一侧略增亮，远离一侧略收敛，强化真实 3D 空间光影
                                double planeShade = 1.0 + (-(uNorm - 0.5) * tiltShadeX + (vNorm - 0.5) * tiltShadeY) * 0.09;
                                double addLight = lightBoost * pa;

                                // 轻微虹彩偏向（赛博/黑金下高光带一点冷青+暖紫全息感）
                                int nr = (int)(pr * planeShade + addLight * (_style == SharePosterStyle.Gold ? 1.08 : 0.96));
                                int ng = (int)(pg * planeShade + addLight * (_style == SharePosterStyle.Gold ? 0.96 : 1.02));
                                int nb = (int)(pb * planeShade + addLight * (_style == SharePosterStyle.Gold ? 0.78 : 1.12));

                                if (nr < 0) nr = 0; else if (nr > pa) nr = pa;
                                if (ng < 0) ng = 0; else if (ng > pa) ng = pa;
                                if (nb < 0) nb = 0; else if (nb > pa) nb = pa;

                                dst[rowOffset + x] = (pa << 24) | (nr << 16) | (ng << 8) | nb;
                            }
                        }
                    }

                    rowU += i00;
                    rowV += i10;
                    rowW += i20;
                }
            }

            var bd = _warpBitmap.LockBits(new Rectangle(0, 0, dstW, dstH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                Marshal.Copy(_warpPixels, 0, bd.Scan0, _warpPixels.Length);
            }
            finally
            {
                _warpBitmap.UnlockBits(bd);
            }

            return true;
        }

        private void PaintPoster(Graphics g, RectangleF rect, int dpi, bool drawInteractiveSheen)
        {
            DarkPalette.ConfigureHighQuality(g);
            float rad = DarkPalette.Sf(20f, dpi);

            // 1. 三套精美渐变背景与配套色板
            bool isLightPoster = _style == SharePosterStyle.Paper;
            Color bgStart, bgMid, bgEnd, textPri, textSub, textMut, borderCol, savedCol, badgeBg, badgeBd, badgeFg;
            switch (_style)
            {
                case SharePosterStyle.Gold:
                    bgStart = Color.FromArgb(0x09, 0x09, 0x0B);
                    bgMid = Color.FromArgb(0x18, 0x18, 0x1B);
                    bgEnd = Color.FromArgb(0x45, 0x22, 0x07);
                    textPri = Color.FromArgb(0xFE, 0xF3, 0xC7);
                    textSub = Color.FromArgb(0xD6, 0xC4, 0x9A);
                    textMut = Color.FromArgb(0x9E, 0x8C, 0x67);
                    borderCol = Color.FromArgb(100, 0xF5, 0x9E, 0x0B);
                    savedCol = Color.FromArgb(0xFB, 0xBF, 0x24);
                    badgeBg = Color.FromArgb(44, 0xF5, 0x9E, 0x0B);
                    badgeBd = Color.FromArgb(120, 0xFB, 0xBF, 0x24);
                    badgeFg = Color.FromArgb(0xFD, 0xE6, 0x8A);
                    break;
                case SharePosterStyle.Paper:
                    bgStart = Color.FromArgb(0xFF, 0xFF, 0xFF);
                    bgMid = Color.FromArgb(0xF1, 0xF5, 0xF9);
                    bgEnd = Color.FromArgb(0xE0, 0xF2, 0xFE);
                    textPri = Color.FromArgb(0x0F, 0x17, 0x2A);
                    textSub = Color.FromArgb(0x47, 0x55, 0x69);
                    textMut = Color.FromArgb(0x64, 0x74, 0x8B);
                    borderCol = Color.FromArgb(0xCB, 0xD5, 0xE1);
                    savedCol = Color.FromArgb(0x05, 0x96, 0x69);
                    badgeBg = Color.FromArgb(30, 0x10, 0xB9, 0x81);
                    badgeBd = Color.FromArgb(110, 0x10, 0xB9, 0x81);
                    badgeFg = Color.FromArgb(0x04, 0x78, 0x57);
                    break;
                default: // Cyber
                    bgStart = Color.FromArgb(0x0F, 0x17, 0x2A);
                    bgMid = Color.FromArgb(0x1E, 0x1B, 0x4B);
                    bgEnd = Color.FromArgb(0x06, 0x4E, 0x3B);
                    textPri = Color.FromArgb(0xF8, 0xFA, 0xFC);
                    textSub = Color.FromArgb(0xCB, 0xD5, 0xE1);
                    textMut = Color.FromArgb(0x94, 0xA3, 0xB8);
                    borderCol = Color.FromArgb(62, 0xFF, 0xFF, 0xFF);
                    savedCol = Color.FromArgb(0x34, 0xD3, 0x99);
                    badgeBg = Color.FromArgb(48, 0x10, 0xB9, 0x81);
                    badgeBd = Color.FromArgb(120, 0x34, 0xD3, 0x99);
                    badgeFg = Color.FromArgb(0x6E, 0xE7, 0xB7);
                    break;
            }

            // 投影与渐变底
            using (var bgGrad = new LinearGradientBrush(rect, bgStart, bgEnd, 35f))
            {
                bgGrad.InterpolationColors = new ColorBlend
                {
                    Colors = [bgStart, bgMid, bgEnd],
                    Positions = [0f, 0.50f, 1f]
                };
                DarkPalette.FillRoundedRect(g, bgGrad, rect, rad);
            }

            using var clip = DarkPalette.CreateRoundedRect(rect, rad);
            GraphicsState st = g.Save();
            g.SetClip(clip);

            // 环境装饰微光 + 鼠标跟随全息光泽（Holo Sheen）
            if (drawInteractiveSheen)
            {
                float sheenR = Math.Max(rect.Width, rect.Height) * 0.55f;
                float sx = rect.X + rect.Width * _mouseNorm.X;
                float sy = rect.Y + rect.Height * _mouseNorm.Y;
                var sheenBounds = new RectangleF(sx - sheenR, sy - sheenR, sheenR * 2f, sheenR * 2f);
                using var sheenPath = new GraphicsPath();
                sheenPath.AddEllipse(sheenBounds);
                using var pgb = new PathGradientBrush(sheenPath)
                {
                    CenterColor = Color.FromArgb(isLightPoster ? 65 : 44, 255, 255, 255),
                    SurroundColors = [Color.FromArgb(0, 255, 255, 255)],
                    FocusScales = new PointF(0.15f, 0.15f)
                };
                g.FillPath(pgb, sheenPath);
            }

            float pad = DarkPalette.Sf(30f, dpi);
            float contentW = Math.Max(120f, rect.Width - pad * 2f);
            float curY = rect.Y + pad;

            // ===== Top Header：品牌副标 + 大标题 | 缓存大师成就徽章 =====
            string periodLabel = _snapshot is not null ? GetPeriodLabel(_snapshot.Range) : "今日算力账单";
            double hitRate = _snapshot?.CacheHitRate ?? 0.0;
            string rankLabel = hitRate >= 0.92 ? "★ 缓存大师 · Top 1%"
                : hitRate >= 0.80 ? "★ 缓存达人 · 高效复用"
                : hitRate >= 0.50 ? "★ 算力极客 · 稳步进化"
                : "★ 本地算力先锋";

            using (var badgeFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Bold))
            {
                float bw = g.MeasureString(rankLabel, badgeFont, 240, StringFormat.GenericTypographic).Width + DarkPalette.Sf(22f, dpi);
                float bh = DarkPalette.Sf(28f, dpi);
                var bRect = new RectangleF(rect.Right - pad - bw, curY + DarkPalette.Sf(2f, dpi), bw, bh);
                using var bFill = new SolidBrush(badgeBg);
                using var bPen = new Pen(badgeBd, 1f);
                using var bFg = new SolidBrush(badgeFg);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                DarkPalette.FillRoundedRect(g, bFill, bRect, bh * 0.5f);
                DarkPalette.DrawRoundedRect(g, bPen, bRect, bh * 0.5f);
                g.DrawString(rankLabel, badgeFont, bFg, bRect, sfC);

                float titleMaxW = Math.Max(100f, bRect.Left - (rect.X + pad) - DarkPalette.Sf(12f, dpi));
                using var capFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold);
                using var capBrush = new SolidBrush(textSub);
                using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString($"TOKRA PRO  ·  {periodLabel}", capFont, capBrush, new RectangleF(rect.X + pad, curY, titleMaxW, DarkPalette.Sf(17f, dpi)), sfL);

                using var hFont = DarkPalette.CreateUiPixelFont(24f, dpi, FontStyle.Bold);
                using var hBrush = new SolidBrush(textPri);
                g.DrawString("AI 编码算力战绩卡", hFont, hBrush, new RectangleF(rect.X + pad, curY + DarkPalette.Sf(20f, dpi), titleMaxW, DarkPalette.Sf(34f, dpi)), sfL);
            }

            curY += DarkPalette.Sf(68f, dpi);

            // ===== Middle Hero 区（上下 1px 细线分隔）：总消耗 vs 缓存已省 =====
            Color lineCol = isLightPoster ? Color.FromArgb(40, 15, 23, 42) : Color.FromArgb(32, 255, 255, 255);
            using (var sep = new Pen(lineCol, 1f))
            {
                g.DrawLine(sep, rect.X + pad, curY, rect.Right - pad, curY);
            }

            float heroH = DarkPalette.Sf(114f, dpi);
            float heroY = curY + DarkPalette.Sf(14f, dpi);
            float colW = contentW * 0.5f;

            string totalStr = _snapshot is not null ? TokenAggregatorService.FormatTokens(_snapshot.TotalTokens, _unitMode) : "--";
            string callsSub = _snapshot is not null
                ? $"{_snapshot.TotalCalls:N0} 次调用 · 缓存命中 {TokenAggregatorService.FormatPercent(_snapshot.CacheHitRate)}"
                : "等待本地数据";
            string savedStr = _snapshot is not null ? ModelPricingService.FormatUsd(_snapshot.CacheSavedUsd) : "$0.00";
            string costSub = _snapshot is not null
                ? $"等效实际支出仅 {ModelPricingService.FormatUsd(_snapshot.EstimatedCostUsd)}"
                : "等效实际支出 $0.00";

            using (var lblFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular))
            using (var subFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular))
            using (var bigFontL = DarkPalette.CreateUiPixelFont(38f, dpi, FontStyle.Bold))
            using (var bigFontR = DarkPalette.CreateUiPixelFont(34f, dpi, FontStyle.Bold))
            using (var subBrush = new SolidBrush(textSub))
            using (var priBrush = new SolidBrush(textPri))
            using (var savBrush = new SolidBrush(savedCol))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                // 左列
                g.DrawString("总消耗 Token", lblFont, subBrush, new RectangleF(rect.X + pad, heroY, colW, DarkPalette.Sf(16f, dpi)), sfL);
                g.DrawString(totalStr, bigFontL, priBrush, new RectangleF(rect.X + pad - DarkPalette.Sf(2f, dpi), heroY + DarkPalette.Sf(22f, dpi), colW, DarkPalette.Sf(46f, dpi)), sfL);
                g.DrawString(callsSub, subFont, subBrush, new RectangleF(rect.X + pad, heroY + DarkPalette.Sf(72f, dpi), colW + DarkPalette.Sf(20f, dpi), DarkPalette.Sf(18f, dpi)), sfL);

                // 右列
                float rx = rect.X + pad + colW;
                g.DrawString("Prompt Cache 累计已省", lblFont, subBrush, new RectangleF(rx, heroY, colW, DarkPalette.Sf(16f, dpi)), sfR);
                g.DrawString(savedStr, bigFontR, savBrush, new RectangleF(rx, heroY + DarkPalette.Sf(24f, dpi), colW, DarkPalette.Sf(44f, dpi)), sfR);
                g.DrawString(costSub, subFont, subBrush, new RectangleF(rx, heroY + DarkPalette.Sf(72f, dpi), colW, DarkPalette.Sf(18f, dpi)), sfR);
            }

            curY += heroH;
            using (var sep = new Pen(lineCol, 1f))
            {
                g.DrawLine(sep, rect.X + pad, curY, rect.Right - pad, curY);
            }

            // ===== Bottom：本期主力模型 + 工具基因条 =====
            curY += DarkPalette.Sf(18f, dpi);
            string topModel = _snapshot?.ByModel.FirstOrDefault()?.ModelName ?? "-";

            using (var lblFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Regular))
            using (var valFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
            using (var subBrush = new SolidBrush(textSub))
            using (var priBrush = new SolidBrush(textPri))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("本期主力模型", lblFont, subBrush, new RectangleF(rect.X + pad, curY, DarkPalette.Sf(120f, dpi), DarkPalette.Sf(18f, dpi)), sfL);
                g.DrawString(topModel, valFont, priBrush, new RectangleF(rect.X + pad + DarkPalette.Sf(120f, dpi), curY, Math.Max(80f, contentW - DarkPalette.Sf(120f, dpi)), DarkPalette.Sf(18f, dpi)), sfR);

                curY += DarkPalette.Sf(28f, dpi);

                long dsh = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
                long cdx = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
                long agy = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
                long sum = dsh + cdx + agy;

                g.DrawString("工具基因 (Tool DNA)", lblFont, subBrush, new RectangleF(rect.X + pad, curY, DarkPalette.Sf(160f, dpi), DarkPalette.Sf(18f, dpi)), sfL);

                // 右侧带三色圆点的独立自明图例（导出 PNG 后无顶栏也能一眼看懂颜色映射）
                (Color Dot, string Text)[] dnaItems =
                [
                    (Color.FromArgb(0xF5, 0x9E, 0x0B), $"dsh {(sum > 0 ? dsh * 100.0 / sum : 0.0):0.0}%"),
                    (Color.FromArgb(0x10, 0xB9, 0x81), $"Codex {(sum > 0 ? cdx * 100.0 / sum : 0.0):0.0}%"),
                    (Color.FromArgb(0x4F, 0x8C, 0xFF), $"AGY {(sum > 0 ? agy * 100.0 / sum : 0.0):0.0}%")
                ];
                float dnaDot = DarkPalette.Sf(6.5f, dpi);
                float dnaDotGap = DarkPalette.Sf(4.5f, dpi);
                float dnaItemGap = DarkPalette.Sf(12f, dpi);
                float totalDnaW = 0f;
                var dnaWidths = new float[dnaItems.Length];
                for (int i = 0; i < dnaItems.Length; i++)
                {
                    dnaWidths[i] = g.MeasureString(dnaItems[i].Text, lblFont, 140, StringFormat.GenericTypographic).Width;
                    totalDnaW += dnaDot + dnaDotGap + dnaWidths[i] + (i > 0 ? dnaItemGap : 0f);
                }

                float dx = rect.Right - pad - totalDnaW;
                for (int i = 0; i < dnaItems.Length; i++)
                {
                    using var db = new SolidBrush(dnaItems[i].Dot);
                    g.FillEllipse(db, dx, curY + (DarkPalette.Sf(18f, dpi) - dnaDot) * 0.5f, dnaDot, dnaDot);
                    dx += dnaDot + dnaDotGap;
                    g.DrawString(dnaItems[i].Text, lblFont, priBrush, new RectangleF(dx, curY, dnaWidths[i] + 4f, DarkPalette.Sf(18f, dpi)), sfL);
                    dx += dnaWidths[i] + dnaItemGap;
                }

                curY += DarkPalette.Sf(24f, dpi);
                float barH = DarkPalette.Sf(10f, dpi);
                var barRect = new RectangleF(rect.X + pad, curY, contentW, barH);
                float br = barH * 0.5f;
                using (var track = new SolidBrush(isLightPoster ? Color.FromArgb(0xE2, 0xE8, 0xF0) : Color.FromArgb(32, 255, 255, 255)))
                {
                    DarkPalette.FillRoundedRect(g, track, barRect, br);
                }

                if (sum > 0)
                {
                    (Color Col, long Val)[] segs =
                    [
                        (Color.FromArgb(0xF5, 0x9E, 0x0B), dsh),
                        (Color.FromArgb(0x10, 0xB9, 0x81), cdx),
                        (Color.FromArgb(0x4F, 0x8C, 0xFF), agy)
                    ];
                    var active = segs.Where(s => s.Val > 0).ToArray();
                    using var barClip = DarkPalette.CreateRoundedRect(barRect, br);
                    GraphicsState bst = g.Save();
                    g.SetClip(barClip);
                    float gap = active.Length > 1 ? DarkPalette.Sf(2f, dpi) : 0f;
                    float avail = Math.Max(1f, contentW - gap * (active.Length - 1));
                    float cx = barRect.X;
                    for (int i = 0; i < active.Length; i++)
                    {
                        float sw = i == active.Length - 1 ? Math.Max(0f, barRect.Right - cx) : Math.Max(DarkPalette.Sf(4f, dpi), avail * (float)((double)active[i].Val / sum));
                        using var sb = new SolidBrush(active[i].Col);
                        g.FillRectangle(sb, cx, barRect.Y, sw, barRect.Height);
                        cx += sw + gap;
                    }
                    g.Restore(bst);
                }
            }

            // ===== Footer =====
            float footY = rect.Bottom - DarkPalette.Sf(34f, dpi);
            using (var fFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Regular))
            using (var fBrush = new SolidBrush(textMut))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("100% 本地统计 · 零云端遥测", fFont, fBrush, new RectangleF(rect.X + pad, footY, contentW * 0.55f, DarkPalette.Sf(18f, dpi)), sfL);
                g.DrawString($"{DateTime.Now:yyyy-MM-dd} · Localhost", fFont, fBrush, new RectangleF(rect.X + pad + contentW * 0.45f, footY, contentW * 0.55f, DarkPalette.Sf(18f, dpi)), sfR);
            }

            g.Restore(st);

            // 海报外描边
            using var borderPen = new Pen(borderCol, 1.2f);
            DarkPalette.DrawRoundedRect(g, borderPen, rect, rad);
        }
    }

    // ==================== 蓝紫渐变主行动按钮 ====================

    private sealed class PrimaryGradientButton : Control
    {
        private bool _hovered;
        private bool _pressed;

        public PrimaryGradientButton()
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
        }

        public Size GetPreferredSizePx(int height)
        {
            int dpi = DeviceDpi;
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            using var font = DarkPalette.CreateUiPixelFont(11.1f, dpi, FontStyle.Bold);
            float tw = g.MeasureString(Text, font, 200, StringFormat.GenericTypographic).Width;
            return new Size((int)Math.Ceiling(tw + DarkPalette.Sf(28f, dpi)), height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

            Color c1 = _pressed ? Color.FromArgb(0x25, 0x63, 0xEB) : (_hovered ? Color.FromArgb(0x60, 0x9C, 0xFF) : Color.FromArgb(0x3B, 0x82, 0xF6));
            Color c2 = _pressed ? Color.FromArgb(0x4F, 0x46, 0xE5) : (_hovered ? Color.FromArgb(0x81, 0x8C, 0xF8) : Color.FromArgb(0x63, 0x66, 0xF1));

            using (var grad = new LinearGradientBrush(rect, c1, c2, 0f))
            {
                DarkPalette.FillRoundedRect(g, grad, rect, r);
            }

            using var font = DarkPalette.CreateUiPixelFont(11.1f, dpi, FontStyle.Bold);
            using var brush = new SolidBrush(Color.White);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(Text, font, brush, rect, sfC);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    }
}
