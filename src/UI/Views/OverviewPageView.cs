#nullable enable

using System.Drawing;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>
/// 总览页（Overview）垂直平滑滚动容器：
/// 依次排布 4 张 Bento KPI 卡、65%/35% 联动可视化区与底部可搜索/可展开明细抽屉模型表，
/// 并配备自绘极细滚动条，彻底规避双层滚动条打架，支持宽屏与 840px 窄屏无缝自适应。
/// </summary>
public sealed class OverviewPageView : Panel
{
    private readonly OverviewKpiStrip _kpiStrip;
    private readonly OverviewChartsRow _chartsRow;
    private readonly ModelBreakdownCard _modelTableCard;
    private readonly SlimPageScrollBar _scrollBar;

    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;

    public event Action? BudgetEditRequested;
    public event Action<string>? CodexModelInspectRequested;

    public OverviewPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _kpiStrip = new OverviewKpiStrip(sharedToolTip);
        _chartsRow = new OverviewChartsRow(sharedToolTip);
        _chartsRow.BudgetEditRequested += () => BudgetEditRequested?.Invoke();
        _modelTableCard = new ModelBreakdownCard(sharedToolTip);
        _modelTableCard.PreferredHeightChanged += () => LayoutSections();
        _modelTableCard.CodexModelInspectRequested += model => CodexModelInspectRequested?.Invoke(model);

        _scrollBar = new SlimPageScrollBar
        {
            Visible = false
        };
        _scrollBar.ScrollChanged += offset =>
        {
            SetScrollOffset(offset);
        };

        Controls.AddRange([_scrollBar, _kpiStrip, _chartsRow, _modelTableCard]);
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

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, double dailyBudgetUsd)
    {
        _layoutSuspended = true;
        try
        {
            _kpiStrip.UpdateData(snap, unitMode);
            _chartsRow.UpdateData(snap, unitMode, dailyBudgetUsd);
            _modelTableCard.UpdateData(snap, unitMode);
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    public void UpdateCodexHealth(CodexHealthStateSnapshot healthState)
    {
        _modelTableCard.UpdateCodexHealth(healthState);
        LayoutSections();
    }

    public void ApplyTheme()
    {
        _kpiStrip.ApplyTheme();
        _chartsRow.ApplyTheme();
        _modelTableCard.ApplyTheme();
        _scrollBar.Invalidate();
        Invalidate(true);
    }

    public void SetChartMode(TrendChartMode mode)
    {
        _chartsRow.SetChartMode(mode);
    }

    public void ExpandFirstModelRow()
    {
        _modelTableCard.ExpandFirstRow();
        LayoutSections();
    }

    public void CollapseAllModelRows()
    {
        _modelTableCard.CollapseAllRows();
        LayoutSections();
    }

    public void ScrollToBottom()
    {
        int maxScroll = Math.Max(0, _contentHeight - ClientSize.Height);
        SetScrollOffset(maxScroll);
    }

    public void ScrollToTop()
    {
        SetScrollOffset(0);
    }

    public void ScrollToSourceQuotaCard()
    {
        int dpi = DeviceDpi;
        int gap = DarkPalette.S(14f, dpi);
        int target = _kpiStrip.Height + gap + DarkPalette.S(306f + 12f, dpi);
        SetScrollOffset(target);
    }

    public void ScrollToModelTableTop()
    {
        int dpi = DeviceDpi;
        int gap = DarkPalette.S(14f, dpi);
        int target = _kpiStrip.Height + gap + _chartsRow.Height + gap;
        SetScrollOffset(target);
    }

    public void HandleMouseWheelDelta(int delta)
    {
        if (!Visible || _contentHeight <= ClientSize.Height)
        {
            return;
        }

        int deltaPx = ScrollPerformanceHelper.ComputeWheelStepPx(delta, DeviceDpi, ref _wheelRemainder, pixelsPerNotch: 84f);
        if (deltaPx != 0)
        {
            SetScrollOffset(_scrollOffset + deltaPx);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutSections();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        HandleMouseWheelDelta(e.Delta);
    }

    private void SetScrollOffset(int target)
    {
        int maxScroll = Math.Max(0, _contentHeight - ClientSize.Height);
        int clamped = Math.Clamp(target, 0, maxScroll);
        if (clamped == _scrollOffset)
        {
            return;
        }

        _scrollOffset = clamped;
        _scrollBar.Configure(_contentHeight, ClientSize.Height, _scrollOffset);
        PositionChildrenOnly();
    }

    public void LayoutSections()
    {
        if (_layoutSuspended)
        {
            return;
        }

        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        int dpi = DeviceDpi;
        int gap = DarkPalette.S(14f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);

        // 先试算不带滚动条的内容高度，决定是否显示细滚动条
        int testW = w;
        int kpiH = _kpiStrip.GetPreferredHeight(testW, dpi);
        int chartsH = _chartsRow.GetPreferredHeight(testW, dpi);
        int tableH = _modelTableCard.GetPreferredHeight(testW, dpi);
        int totalH = kpiH + gap + chartsH + gap + tableH;

        bool needScroll = totalH > h;
        int contentW = needScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;

        // 扣完滚动条宽度后重新获取精准高度（防止临界宽度切换 4 列 <-> 2x2）
        if (needScroll)
        {
            kpiH = _kpiStrip.GetPreferredHeight(contentW, dpi);
            chartsH = _chartsRow.GetPreferredHeight(contentW, dpi);
            tableH = _modelTableCard.GetPreferredHeight(contentW, dpi);
            totalH = kpiH + gap + chartsH + gap + tableH;
        }

        _contentHeight = totalH;
        int maxScroll = Math.Max(0, _contentHeight - h);
        if (_scrollOffset > maxScroll)
        {
            _scrollOffset = maxScroll;
        }

        _scrollBar.Visible = needScroll;
        if (needScroll)
        {
            _scrollBar.Bounds = new Rectangle(w - scrollW, 0, scrollW, h);
            _scrollBar.Configure(_contentHeight, h, _scrollOffset);
            _scrollBar.BringToFront();
        }

        int y = -_scrollOffset;
        _kpiStrip.Bounds = new Rectangle(0, y, contentW, kpiH);
        _kpiStrip.LayoutCards();
        y += kpiH + gap;

        _chartsRow.Bounds = new Rectangle(0, y, contentW, chartsH);
        _chartsRow.LayoutCards();
        y += chartsH + gap;

        _modelTableCard.Bounds = new Rectangle(0, y, contentW, tableH);
    }

    private void PositionChildrenOnly()
    {
        int dpi = DeviceDpi;
        int gap = DarkPalette.S(14f, dpi);
        int y0 = -_scrollOffset;
        int y1 = y0 + _kpiStrip.Height + gap;
        int y2 = y1 + _chartsRow.Height + gap;

        Span<(Control Child, int Top)> moves =
        [
            (_kpiStrip, y0),
            (_chartsRow, y1),
            (_modelTableCard, y2)
        ];
        ScrollPerformanceHelper.MoveChildrenAtomically(this, moves);
    }

    // ==================== 极细主题自适应垂直滚动条 ====================

    private sealed class SlimPageScrollBar : Control
    {
        private int _contentHeight;
        private int _viewportHeight;
        private int _scrollOffset;
        private RectangleF _thumbRect;
        private bool _hovered;
        private bool _dragging;
        private float _dragGrabOffset;

        public event Action<int>? ScrollChanged;

        public SlimPageScrollBar()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.WindowBg;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void Configure(int contentHeight, int viewportHeight, int scrollOffset)
        {
            _contentHeight = Math.Max(1, contentHeight);
            _viewportHeight = Math.Max(1, viewportHeight);
            _scrollOffset = Math.Clamp(scrollOffset, 0, Math.Max(0, _contentHeight - _viewportHeight));
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
            if (maxScroll <= 0)
            {
                _thumbRect = RectangleF.Empty;
                return;
            }

            float padY = DarkPalette.Sf(4f, dpi);
            float trackH = Math.Max(20f, Height - padY * 2f);
            float thumbW = DarkPalette.Sf(5.5f, dpi);
            float thumbX = (Width - thumbW) * 0.5f;

            float ratio = (float)_viewportHeight / _contentHeight;
            float minThumbH = Math.Min(trackH, DarkPalette.Sf(34f, dpi));
            float thumbH = Math.Clamp(trackH * ratio, minThumbH, trackH);
            float progress = (float)_scrollOffset / maxScroll;
            float thumbY = padY + (trackH - thumbH) * progress;

            _thumbRect = new RectangleF(thumbX, thumbY, thumbW, thumbH);
            Color color = _dragging
                ? DarkPalette.Accent
                : _hovered
                    ? DarkPalette.BorderHover
                    : DarkPalette.Current.ShowHudCorners
                        ? DarkPalette.WithAlpha(DarkPalette.Accent, 130)
                        : DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 125 : 105);

            using var brush = new SolidBrush(color);
            DarkPalette.FillRoundedRect(g, brush, _thumbRect, thumbW * 0.5f);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (!_dragging) { _hovered = false; Invalidate(); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _thumbRect.IsEmpty)
            {
                return;
            }

            if (_thumbRect.Contains(e.Location))
            {
                _dragging = true;
                _dragGrabOffset = e.Y - _thumbRect.Y;
                Capture = true;
                Invalidate();
            }
            else
            {
                JumpToThumbTop(e.Y - _thumbRect.Height * 0.5f);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                JumpToThumbTop(e.Y - _dragGrabOffset);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                _hovered = ClientRectangle.Contains(e.Location);
                Invalidate();
            }
        }

        private void JumpToThumbTop(float desiredTop)
        {
            int dpi = DeviceDpi;
            int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
            if (maxScroll <= 0)
            {
                return;
            }

            float padY = DarkPalette.Sf(4f, dpi);
            float trackH = Math.Max(20f, Height - padY * 2f);
            float travel = Math.Max(1f, trackH - _thumbRect.Height);
            float norm = Math.Clamp((desiredTop - padY) / travel, 0f, 1f);
            int target = (int)Math.Round(norm * maxScroll);
            if (target != _scrollOffset)
            {
                _scrollOffset = target;
                Invalidate();
                ScrollChanged?.Invoke(target);
            }
        }
    }
}
