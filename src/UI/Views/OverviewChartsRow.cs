#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

public enum TrendChartMode
{
    HourlyLine,
    StackedBySource
}

/// <summary>
/// 总览页中部 65% / 35% 非对称可视化区：
/// 左侧：24 小时 / 趋势消耗监控（支持切换「按小时」折线面积图 / 「按来源堆叠」三色柱状图 + 悬停高精浮窗）；
/// 右侧：来源占比抗锯齿环形图 + 3 条真实状态条（近 5 小时窗口、基于最后活跃时间的 Prompt Cache 倒计时、日预算进度）。
/// 窄屏 (< 920px) 自动纵向堆叠为两张完整卡片，不挤压图例与文字。
/// </summary>
public sealed class OverviewChartsRow : Panel
{
    private readonly TrendMonitorCard _trendCard;
    private readonly SourceQuotaCard _sourceCard;

    public event Action? BudgetEditRequested;

    public OverviewChartsRow(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _trendCard = new TrendMonitorCard(sharedToolTip);
        _sourceCard = new SourceQuotaCard(sharedToolTip);
        _sourceCard.BudgetEditRequested += () => BudgetEditRequested?.Invoke();

        Controls.AddRange([_trendCard, _sourceCard]);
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

    public void SetChartMode(TrendChartMode mode)
    {
        _trendCard.SetChartMode(mode);
    }

    public int GetPreferredHeight(int availableWidth, int dpi)
    {
        bool stacked = availableWidth < DarkPalette.S(920f, dpi);
        int cardH = DarkPalette.S(306f, dpi);
        int gap = DarkPalette.S(12f, dpi);
        return stacked ? (cardH + DarkPalette.S(292f, dpi) + gap) : cardH;
    }

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, double dailyBudgetUsd)
    {
        _trendCard.UpdateData(snap, unitMode);
        _sourceCard.UpdateData(snap, unitMode, dailyBudgetUsd);
    }

    public void ApplyTheme()
    {
        _trendCard.ApplyTheme();
        _sourceCard.ApplyTheme();
        Invalidate(true);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutCards();
    }

    public void LayoutCards()
    {
        int w = ClientSize.Width;
        if (w <= 0)
        {
            return;
        }

        int dpi = DeviceDpi;
        int gap = DarkPalette.S(12f, dpi);
        bool stacked = w < DarkPalette.S(920f, dpi);

        if (stacked)
        {
            int topH = DarkPalette.S(306f, dpi);
            int botH = DarkPalette.S(292f, dpi);
            _trendCard.Bounds = new Rectangle(0, 0, w, topH);
            _sourceCard.Bounds = new Rectangle(0, topH + gap, w, botH);
        }
        else
        {
            int h = Math.Max(DarkPalette.S(280f, dpi), ClientSize.Height);
            int leftW = (int)Math.Round((w - gap) * 0.655f);
            int rightW = Math.Max(220, w - leftW - gap);
            _trendCard.Bounds = new Rectangle(0, 0, leftW, h);
            _sourceCard.Bounds = new Rectangle(leftW + gap, 0, rightW, h);
        }
    }

    // ==================== 左侧：24小时 / 趋势消耗监控卡 ====================

    private sealed class TrendMonitorCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private readonly SegmentedPillBar<TrendChartMode> _modeBar;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private TrendChartMode _chartMode = TrendChartMode.HourlyLine;
        private int _hoveredSlot = -1;
        private bool _cardHovered;
        private RectangleF _plotRect;

        public TrendMonitorCard(ThemedToolTip sharedToolTip)
        {
            _toolTip = sharedToolTip;
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.WindowBg;

            _modeBar = new SegmentedPillBar<TrendChartMode>(
                [
                    new SegmentItem<TrendChartMode>(TrendChartMode.HourlyLine, "趋势曲线"),
                    new SegmentItem<TrendChartMode>(TrendChartMode.StackedBySource, "按来源堆叠")
                ],
                _chartMode,
                sharedToolTip)
            {
                FontLogicalPx = 10.4f,
                HorizontalItemPadPx = 9f
            };
            _modeBar.SelectionChanged += mode =>
            {
                _chartMode = mode;
                Invalidate();
            };

            Controls.Add(_modeBar);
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

        public void SetChartMode(TrendChartMode mode)
        {
            _chartMode = mode;
            _modeBar.SelectedValue = mode;
            Invalidate();
        }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            Invalidate();
        }

        public void ApplyTheme()
        {
            LayoutModeBar();
            Invalidate(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutModeBar();
        }

        private void LayoutModeBar()
        {
            int dpi = DeviceDpi;
            int barH = DarkPalette.S(26f, dpi);
            Size sz = _modeBar.GetPreferredBarSize(barH);
            int padX = DarkPalette.S(18f, dpi);
            int topY = DarkPalette.S(16f, dpi);
            _modeBar.Bounds = new Rectangle(Math.Max(padX, Width - padX - sz.Width), topY, sz.Width, barH);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _cardHovered = true;
            Invalidate();
        }

        private bool IsMultiDayDailyMode(out IReadOnlyList<DailyBucketSummary> dailySlice)
        {
            if (_snapshot is not null
                && _snapshot.Range != TimeRangePreset.Today
                && _snapshot.Analytics?.RangeDailySeries is { Count: >= 2 } series)
            {
                const int maxDailyBars = 31;
                if (series.Count > maxDailyBars)
                {
                    var trimmed = new List<DailyBucketSummary>(maxDailyBars);
                    for (int i = series.Count - maxDailyBars; i < series.Count; i++)
                    {
                        trimmed.Add(series[i]);
                    }

                    dailySlice = trimmed;
                }
                else
                {
                    dailySlice = series;
                }

                return true;
            }

            dailySlice = Array.Empty<DailyBucketSummary>();
            return false;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool multiDay = IsMultiDayDailyMode(out var dailySlice);
            int slotCount = multiDay ? dailySlice.Count : 24;

            int nextSlot = -1;
            if (_plotRect.Width > 10f && slotCount > 0 && _plotRect.Contains(e.Location))
            {
                float step = _plotRect.Width / slotCount;
                nextSlot = Math.Clamp((int)((e.X - _plotRect.X) / step), 0, slotCount - 1);
            }

            if (nextSlot != _hoveredSlot)
            {
                _hoveredSlot = nextSlot;
                Invalidate();
            }

            if (multiDay)
            {
                if (nextSlot >= 0 && nextSlot < dailySlice.Count)
                {
                    _toolTip.ShowDynamic(this, BuildDayTipText(dailySlice[nextSlot]), Cursor.Position);
                }
                else
                {
                    _toolTip.HideDynamic(this);
                }

                return;
            }

            var hours = _snapshot?.Analytics?.ByHour;
            if (nextSlot >= 0 && nextSlot < 24 && hours is { Count: 24 })
            {
                _toolTip.ShowDynamic(this, BuildHourTipText(hours[nextSlot]), Cursor.Position);
            }
            else
            {
                _toolTip.HideDynamic(this);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _toolTip.HideDynamic(this);
            _cardHovered = false;
            _hoveredSlot = -1;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _cardHovered);

            float padX = DarkPalette.Sf(18f, dpi);
            float titleTop = card.Y + DarkPalette.Sf(15f, dpi);
            float maxTitleW = Math.Max(80f, _modeBar.Left - padX - DarkPalette.Sf(10f, dpi));

            bool multiDay = IsMultiDayDailyMode(out var dailySlice);
            string rangeHint = _snapshot?.Range switch
            {
                TimeRangePreset.Today => "今日 24 小时",
                TimeRangePreset.Last7Days => multiDay ? "近 7 天逐日" : "近 7 天分时",
                TimeRangePreset.Last30Days => multiDay ? "近 30 天逐日" : "近 30 天分时",
                TimeRangePreset.AllTime => multiDay ? "近期逐日" : "全历史分时",
                _ => "24 小时"
            };

            string subtitleText = multiDay
                ? $"悬停查看每日缓存读取、新输入与工具构成（共展示 {dailySlice.Count} 个活跃日）"
                : "悬停查看各时段缓存读取、新输入与输出分布（基于本地真实小时桶）";

            using (var titleFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString($"{rangeHint} / 趋势消耗监控", titleFont, titleBrush, new RectangleF(padX, titleTop, maxTitleW, DarkPalette.Sf(19f, dpi)), sfL);
            }

            using (var subFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(subtitleText, subFont, subBrush, new RectangleF(padX, titleTop + DarkPalette.Sf(20f, dpi), maxTitleW, DarkPalette.Sf(16f, dpi)), sfL);
            }

            // 绘图区域坐标（左侧为极简 Y 轴整洁刻度预留 48px）
            float yAxisW = DarkPalette.Sf(48f, dpi);
            float plotTop = card.Y + DarkPalette.Sf(62f, dpi);
            float footerH = DarkPalette.Sf(34f, dpi);
            float xAxisH = DarkPalette.Sf(22f, dpi);
            float plotBottom = card.Bottom - footerH - xAxisH;
            float plotH = Math.Max(40f, plotBottom - plotTop);
            _plotRect = new RectangleF(padX + yAxisW, plotTop, Math.Max(40f, card.Width - padX * 2f - yAxisW), plotH);

            var hours = _snapshot?.Analytics?.ByHour;
            long maxTokens = 0;
            if (multiDay)
            {
                for (int i = 0; i < dailySlice.Count; i++)
                {
                    if (dailySlice[i].TotalTokens > maxTokens) maxTokens = dailySlice[i].TotalTokens;
                }
            }
            else if (hours is { Count: 24 })
            {
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxTokens) maxTokens = hours[h].TotalTokens;
                }
            }

            // 采用整洁 Nice Ceiling 刻度（告别 4247.3万 这类难心算的小数刻度）
            double scaleMax = maxTokens > 0 ? ComputeNiceCeiling(maxTokens) : 1.0;

            // 水平 4 条辅助虚线 + 左侧整洁 50% / 100% 量级刻度
            using (var gridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 68 : 40), 1f) { DashPattern = [3f, 4f] })
            using (var yFont = DarkPalette.CreateUiPixelFont(9.2f, dpi, FontStyle.Regular))
            using (var yBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfY = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float[] ratios = [0.25f, 0.50f, 0.75f, 1.0f];
                foreach (float r in ratios)
                {
                    float gy = _plotRect.Bottom - _plotRect.Height * r;
                    g.DrawLine(gridPen, _plotRect.Left, gy, _plotRect.Right, gy);

                    if (maxTokens > 0 && (Math.Abs(r - 0.50f) < 0.01f || Math.Abs(r - 1.0f) < 0.01f))
                    {
                        long tickVal = (long)Math.Round(scaleMax * r);
                        string tickLabel = FormatAxisTokens(tickVal, _unitMode);
                        g.DrawString(tickLabel, yFont, yBrush, new RectangleF(padX, gy - DarkPalette.Sf(7f, dpi), yAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfY);
                    }
                }

                g.DrawString("0", yFont, yBrush, new RectangleF(padX, _plotRect.Bottom - DarkPalette.Sf(7f, dpi), yAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfY);
            }

            // 底部基线
            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, _plotRect.Left, _plotRect.Bottom, _plotRect.Right, _plotRect.Bottom);
            }

            if (multiDay && maxTokens > 0)
            {
                float stepX = _plotRect.Width / dailySlice.Count;
                if (_chartMode == TrendChartMode.HourlyLine)
                {
                    PaintDailyAreaLine(g, dailySlice, scaleMax, stepX, dpi);
                }
                else
                {
                    PaintDailyStackedBars(g, dailySlice, scaleMax, stepX, dpi);
                }

                PaintDailyXAxis(g, dailySlice, stepX, dpi);
            }
            else if (!multiDay && hours is { Count: 24 } && maxTokens > 0)
            {
                float stepX = _plotRect.Width / 24f;
                if (_chartMode == TrendChartMode.HourlyLine)
                {
                    PaintHourlyAreaLine(g, hours, scaleMax, stepX, dpi);
                }
                else
                {
                    PaintStackedSourceBars(g, hours, scaleMax, stepX, dpi);
                }

                PaintHourlyXAxis(g, stepX, dpi);
            }
            else
            {
                using var emptyFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
                using var emptyBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("当前筛选范围暂无用量趋势记录", emptyFont, emptyBrush, _plotRect, sfC);
                PaintHourlyXAxis(g, _plotRect.Width / 24f, dpi);
            }

            // 底部分隔线与图例 + 峰值时段/峰值日
            float footerY = card.Bottom - footerH;
            using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sepPen, padX, footerY, card.Right - padX, footerY);
            }

            PaintChartFooter(g, card, padX, footerY, footerH, multiDay, dailySlice, dpi);
        }

        private static long ComputeNiceCeiling(long maxVal)
        {
            double target = Math.Max(1.0, maxVal * 1.12);
            double exp = Math.Floor(Math.Log10(target));
            double mag = Math.Pow(10.0, exp);
            double norm = target / mag;
            double nice = norm <= 1.0 ? 1.0
                : norm <= 1.2 ? 1.2
                : norm <= 1.5 ? 1.5
                : norm <= 2.0 ? 2.0
                : norm <= 2.5 ? 2.5
                : norm <= 3.0 ? 3.0
                : norm <= 4.0 ? 4.0
                : norm <= 5.0 ? 5.0
                : norm <= 6.0 ? 6.0
                : norm <= 8.0 ? 8.0 : 10.0;
            return (long)Math.Ceiling(nice * mag);
        }

        private static string FormatAxisTokens(long val, TokenUnitMode unitMode)
        {
            string raw = TokenAggregatorService.FormatTokens(val, unitMode);
            return raw.Replace(".0万", "万", StringComparison.Ordinal)
                .Replace(".00亿", "亿", StringComparison.Ordinal)
                .Replace(".0M", "M", StringComparison.Ordinal)
                .Replace(".0K", "K", StringComparison.Ordinal)
                .Replace(".00B", "B", StringComparison.Ordinal);
        }

        private void PaintHourlyXAxis(Graphics g, float stepX, int dpi)
        {
            int[] xTicks = [0, 4, 8, 12, 16, 20, 23];
            using var axisFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Regular);
            using var axisBrush = new SolidBrush(DarkPalette.TextMuted);
            using var tickPen = new Pen(DarkPalette.Border, 1f);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            float labelY = _plotRect.Bottom + DarkPalette.Sf(5f, dpi);
            foreach (int h in xTicks)
            {
                float cx = _plotRect.X + h * stepX + stepX * 0.5f;
                g.DrawLine(tickPen, cx, _plotRect.Bottom, cx, _plotRect.Bottom + DarkPalette.Sf(3f, dpi));
                g.DrawString($"{h:D2}:00", axisFont, axisBrush, new RectangleF(cx - DarkPalette.Sf(20f, dpi), labelY, DarkPalette.Sf(40f, dpi), DarkPalette.Sf(15f, dpi)), sfC);
            }
        }

        private void PaintDailyXAxis(Graphics g, IReadOnlyList<DailyBucketSummary> days, float stepX, int dpi)
        {
            int n = days.Count;
            if (n == 0) return;
            int maxLabels = Math.Min(n, 7);
            using var axisFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var axisBrush = new SolidBrush(DarkPalette.TextMuted);
            using var tickPen = new Pen(DarkPalette.Border, 1f);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            float labelY = _plotRect.Bottom + DarkPalette.Sf(5f, dpi);

            var picked = new HashSet<int>();
            for (int k = 0; k < maxLabels; k++)
            {
                int idx = maxLabels == 1 ? 0 : (int)Math.Round(k * (n - 1) / (double)(maxLabels - 1));
                if (!picked.Add(idx)) continue;
                float cx = _plotRect.X + idx * stepX + stepX * 0.5f;
                g.DrawLine(tickPen, cx, _plotRect.Bottom, cx, _plotRect.Bottom + DarkPalette.Sf(3f, dpi));
                string lbl = days[idx].DateKey.Length >= 10 ? days[idx].DateKey[5..] : days[idx].DateKey;
                g.DrawString(lbl, axisFont, axisBrush, new RectangleF(cx - DarkPalette.Sf(22f, dpi), labelY, DarkPalette.Sf(44f, dpi), DarkPalette.Sf(15f, dpi)), sfC);
            }
        }

        private void PaintDailyAreaLine(Graphics g, IReadOnlyList<DailyBucketSummary> days, double scaleMax, float stepX, int dpi)
        {
            int n = days.Count;
            var pts = new PointF[n];
            int peakIdx = 0;
            for (int i = 0; i < n; i++)
            {
                float x = _plotRect.X + i * stepX + stepX * 0.5f;
                float norm = (float)(days[i].TotalTokens / scaleMax);
                float y = _plotRect.Bottom - norm * (_plotRect.Height - DarkPalette.Sf(6f, dpi));
                pts[i] = new PointF(x, y);
                if (days[i].TotalTokens > days[peakIdx].TotalTokens) peakIdx = i;
            }

            Color lineColor = DarkPalette.Accent;
            using var areaPath = new GraphicsPath();
            areaPath.AddLines(pts);
            areaPath.AddLine(pts[^1].X, _plotRect.Bottom, pts[0].X, _plotRect.Bottom);
            areaPath.CloseFigure();

            using (var grad = new LinearGradientBrush(_plotRect, DarkPalette.WithAlpha(lineColor, DarkPalette.Current.IsLight ? 68 : 96), DarkPalette.WithAlpha(lineColor, 4), LinearGradientMode.Vertical))
            {
                g.FillPath(grad, areaPath);
            }

            using var linePen = new Pen(lineColor, Math.Max(2f, DarkPalette.Sf(2.3f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(linePen, pts);

            if (_hoveredSlot != peakIdx && days[peakIdx].TotalTokens > 0)
            {
                PointF pk = pts[peakIdx];
                float pkDot = DarkPalette.Sf(3.2f, dpi);
                using (var db = new SolidBrush(lineColor))
                {
                    g.FillEllipse(db, pk.X - pkDot, pk.Y - pkDot, pkDot * 2f, pkDot * 2f);
                }

                string pkLabel = TokenAggregatorService.FormatTokens(days[peakIdx].TotalTokens, _unitMode);
                using var pkFont = DarkPalette.CreateUiPixelFont(9.4f, dpi, FontStyle.Bold);
                using var pkBrush = new SolidBrush(lineColor);
                using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                float lw = g.MeasureString(pkLabel, pkFont, 200, StringFormat.GenericTypographic).Width + DarkPalette.Sf(10f, dpi);
                float lx = Math.Clamp(pk.X - lw * 0.5f, _plotRect.Left, Math.Max(_plotRect.Left, _plotRect.Right - lw));
                float ly = Math.Max(_plotRect.Top - DarkPalette.Sf(4f, dpi), pk.Y - DarkPalette.Sf(19f, dpi));
                g.DrawString(pkLabel, pkFont, pkBrush, new RectangleF(lx, ly, lw, DarkPalette.Sf(14f, dpi)), sfC);
            }

            if (_hoveredSlot >= 0 && _hoveredSlot < n)
            {
                PointF p = pts[_hoveredSlot];
                using var guide = new Pen(DarkPalette.WithAlpha(lineColor, 120), 1f) { DashPattern = [3f, 3f] };
                g.DrawLine(guide, p.X, _plotRect.Top, p.X, _plotRect.Bottom);

                float haloR = DarkPalette.Sf(7.5f, dpi);
                using var halo = new SolidBrush(DarkPalette.WithAlpha(lineColor, 55));
                g.FillEllipse(halo, p.X - haloR, p.Y - haloR, haloR * 2f, haloR * 2f);

                float dotR = DarkPalette.Sf(4f, dpi);
                using var inner = new SolidBrush(DarkPalette.WindowBg);
                using var ring = new Pen(lineColor, DarkPalette.Sf(2.2f, dpi));
                g.FillEllipse(inner, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
                g.DrawEllipse(ring, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
            }
        }

        private void PaintDailyStackedBars(Graphics g, IReadOnlyList<DailyBucketSummary> days, double scaleMax, float stepX, int dpi)
        {
            float barPad = Math.Max(2f, stepX * 0.16f);
            float barW = Math.Clamp(stepX - barPad * 2f, DarkPalette.Sf(5f, dpi), DarkPalette.Sf(28f, dpi));
            float drawH = _plotRect.Height - DarkPalette.Sf(4f, dpi);
            float rad = DarkPalette.Sf(2f, dpi);

            for (int i = 0; i < days.Count; i++)
            {
                var item = days[i];
                float x = _plotRect.X + i * stepX + (stepX - barW) * 0.5f;
                if (i == _hoveredSlot)
                {
                    using var hovCol = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 22 : 26));
                    g.FillRectangle(hovCol, _plotRect.X + i * stepX, _plotRect.Top, stepX, _plotRect.Height);
                }

                if (item.TotalTokens <= 0)
                {
                    using var zeroB = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 55 : 42));
                    DarkPalette.FillRoundedRect(g, zeroB, new RectangleF(x, _plotRect.Bottom - DarkPalette.Sf(2.5f, dpi), barW, DarkPalette.Sf(2.5f, dpi)), 1f);
                    continue;
                }

                PaintSingleStackedColumn(g, x, barW, drawH, rad, scaleMax, item.AntigravityTokens, item.CodexTokens, item.DshTokens, item.ClaudeCodeTokens, dpi);
            }
        }

        private void PaintHourlyAreaLine(Graphics g, IReadOnlyList<HourlyBucketSummary> hours, double scaleMax, float stepX, int dpi)
        {
            var pts = new PointF[24];
            for (int h = 0; h < 24; h++)
            {
                float x = _plotRect.X + h * stepX + stepX * 0.5f;
                float norm = (float)(hours[h].TotalTokens / scaleMax);
                float y = _plotRect.Bottom - norm * (_plotRect.Height - DarkPalette.Sf(4f, dpi));
                pts[h] = new PointF(x, y);
            }

            Color lineColor = DarkPalette.Accent;

            using var areaPath = new GraphicsPath();
            areaPath.AddLines(pts);
            areaPath.AddLine(pts[23].X, _plotRect.Bottom, pts[0].X, _plotRect.Bottom);
            areaPath.CloseFigure();

            using (var grad = new LinearGradientBrush(_plotRect, DarkPalette.WithAlpha(lineColor, DarkPalette.Current.IsLight ? 68 : 96), DarkPalette.WithAlpha(lineColor, 4), LinearGradientMode.Vertical))
            {
                g.FillPath(grad, areaPath);
            }

            using var linePen = new Pen(lineColor, Math.Max(2f, DarkPalette.Sf(2.3f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(linePen, pts);

            // 峰值点轻巧数值标注（不悬停也能一眼看清最高小时量级）
            int peakH = _snapshot?.Analytics?.PeakHour ?? -1;
            if (peakH >= 0 && peakH < 24 && hours[peakH].TotalTokens > 0 && _hoveredSlot != peakH)
            {
                PointF pk = pts[peakH];
                float pkDot = DarkPalette.Sf(3.2f, dpi);
                using (var db = new SolidBrush(lineColor))
                {
                    g.FillEllipse(db, pk.X - pkDot, pk.Y - pkDot, pkDot * 2f, pkDot * 2f);
                }

                string pkLabel = TokenAggregatorService.FormatTokens(hours[peakH].TotalTokens, _unitMode);
                using var pkFont = DarkPalette.CreateUiPixelFont(9.4f, dpi, FontStyle.Bold);
                using var pkBrush = new SolidBrush(lineColor);
                using var sfC = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                float lw = g.MeasureString(pkLabel, pkFont, 200, StringFormat.GenericTypographic).Width + DarkPalette.Sf(10f, dpi);
                float lx = Math.Clamp(pk.X - lw * 0.5f, _plotRect.Left, Math.Max(_plotRect.Left, _plotRect.Right - lw));
                float ly = Math.Max(_plotRect.Top - DarkPalette.Sf(4f, dpi), pk.Y - DarkPalette.Sf(19f, dpi));
                g.DrawString(pkLabel, pkFont, pkBrush, new RectangleF(lx, ly, lw, DarkPalette.Sf(14f, dpi)), sfC);
            }

            // 悬停垂直准星与发光圆点
            if (_hoveredSlot >= 0 && _hoveredSlot < 24)
            {
                PointF p = pts[_hoveredSlot];
                using var guide = new Pen(DarkPalette.WithAlpha(lineColor, 120), 1f) { DashPattern = [3f, 3f] };
                g.DrawLine(guide, p.X, _plotRect.Top, p.X, _plotRect.Bottom);

                float haloR = DarkPalette.Sf(7.5f, dpi);
                using var halo = new SolidBrush(DarkPalette.WithAlpha(lineColor, 55));
                g.FillEllipse(halo, p.X - haloR, p.Y - haloR, haloR * 2f, haloR * 2f);

                float dotR = DarkPalette.Sf(4f, dpi);
                using var inner = new SolidBrush(DarkPalette.WindowBg);
                using var ring = new Pen(lineColor, DarkPalette.Sf(2.2f, dpi));
                g.FillEllipse(inner, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
                g.DrawEllipse(ring, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
            }
        }

        private void PaintStackedSourceBars(Graphics g, IReadOnlyList<HourlyBucketSummary> hours, double scaleMax, float stepX, int dpi)
        {
            float barPad = Math.Max(2f, stepX * 0.16f);
            float barW = Math.Max(DarkPalette.Sf(5f, dpi), stepX - barPad * 2f);
            float drawH = _plotRect.Height - DarkPalette.Sf(4f, dpi);
            float rad = DarkPalette.Sf(2f, dpi);

            for (int h = 0; h < 24; h++)
            {
                var item = hours[h];
                float x = _plotRect.X + h * stepX + (stepX - barW) * 0.5f;
                bool isHov = h == _hoveredSlot;

                if (isHov)
                {
                    using var hovCol = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 22 : 26));
                    g.FillRectangle(hovCol, _plotRect.X + h * stepX, _plotRect.Top, stepX, _plotRect.Height);
                }

                if (item.TotalTokens <= 0)
                {
                    // 空时段保留极淡底座短条，消除左右死黑真空感
                    using var zeroB = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 52 : 40));
                    DarkPalette.FillRoundedRect(g, zeroB, new RectangleF(x, _plotRect.Bottom - DarkPalette.Sf(2.5f, dpi), barW, DarkPalette.Sf(2.5f, dpi)), 1f);
                    continue;
                }

                PaintSingleStackedColumn(g, x, barW, drawH, rad, scaleMax, item.AntigravityTokens, item.CodexTokens, item.DshTokens, item.ClaudeCodeTokens, dpi);
            }
        }

        private void PaintSingleStackedColumn(
            Graphics g,
            float x,
            float barW,
            float drawH,
            float rad,
            double scaleMax,
            long agyTokens,
            long cdxTokens,
            long dshTokens,
            long claudeTokens,
            int dpi)
        {
            float minVis = DarkPalette.Sf(2.8f, dpi);
            float hAgy = agyTokens > 0 ? Math.Max(minVis, (float)(agyTokens / scaleMax) * drawH) : 0f;
            float hCdx = cdxTokens > 0 ? Math.Max(minVis, (float)(cdxTokens / scaleMax) * drawH) : 0f;
            float hDsh = dshTokens > 0 ? Math.Max(minVis, (float)(dshTokens / scaleMax) * drawH) : 0f;
            float hCld = claudeTokens > 0 ? Math.Max(minVis, (float)(claudeTokens / scaleMax) * drawH) : 0f;

            float sumH = hAgy + hCdx + hDsh + hCld;
            if (sumH > drawH && sumH > 0f)
            {
                float sc = drawH / sumH;
                hAgy *= sc;
                hCdx *= sc;
                hDsh *= sc;
                hCld *= sc;
            }

            float curBottom = _plotRect.Bottom;
            if (hAgy > 0.6f)
            {
                var r = new RectangleF(x, curBottom - hAgy, barW, hAgy);
                using var b = new SolidBrush(DarkPalette.ToolAntigravity);
                DarkPalette.FillRoundedRect(g, b, r, rad);
                curBottom -= hAgy;
            }

            if (hCdx > 0.6f)
            {
                var r = new RectangleF(x, curBottom - hCdx, barW, hCdx);
                using var b = new SolidBrush(DarkPalette.ToolCodex);
                DarkPalette.FillRoundedRect(g, b, r, rad);
                curBottom -= hCdx;
            }

            if (hDsh > 0.6f)
            {
                var r = new RectangleF(x, curBottom - hDsh, barW, hDsh);
                using var b = new SolidBrush(DarkPalette.ToolDsh);
                DarkPalette.FillRoundedRect(g, b, r, rad);
                curBottom -= hDsh;
            }

            if (hCld > 0.6f)
            {
                var r = new RectangleF(x, curBottom - hCld, barW, hCld);
                using var b = new SolidBrush(DarkPalette.ToolClaudeCode);
                DarkPalette.FillRoundedRect(g, b, r, rad);
            }
        }

        private void PaintChartFooter(
            Graphics g,
            RectangleF card,
            float padX,
            float footerY,
            float footerH,
            bool multiDay,
            IReadOnlyList<DailyBucketSummary> dailySlice,
            int dpi)
        {
            using var font = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Regular);
            using var boldFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float curX = padX;
            float dotD = DarkPalette.Sf(7.5f, dpi);

            if (_chartMode == TrendChartMode.HourlyLine)
            {
                Color lineCol = DarkPalette.Accent;
                curX = DrawLegendItem(g, curX, footerY, footerH, dotD, lineCol, multiDay ? "逐日总消耗" : "分时总消耗", font, secBrush, sfL, dpi, circle: true);

                // 用柔和纯文本摘要替代原“无对应曲线的绿点伪图例”
                string rateStr = _snapshot is { TotalInputTokens: > 0 }
                    ? $"平均缓存命中 {TokenAggregatorService.FormatPercent(_snapshot.CacheHitRate)}"
                    : "缓存命中 --";
                float rw = g.MeasureString(rateStr, font, 160, StringFormat.GenericTypographic).Width;
                g.DrawString(rateStr, font, mutBrush, new RectangleF(curX, footerY, rw + 4f, footerH), sfL);
                curX += rw + DarkPalette.Sf(12f, dpi);
            }
            else
            {
                // 与顶栏筛选顺序统一：AGY -> Codex -> dsh -> Claude
                curX = DrawLegendItem(g, curX, footerY, footerH, dotD, DarkPalette.ToolAntigravity, "AGY", font, secBrush, sfL, dpi, circle: false);
                curX = DrawLegendItem(g, curX, footerY, footerH, dotD, DarkPalette.ToolCodex, "Codex", font, secBrush, sfL, dpi, circle: false);
                curX = DrawLegendItem(g, curX, footerY, footerH, dotD, DarkPalette.ToolDsh, "dsh", font, secBrush, sfL, dpi, circle: false);
                curX = DrawLegendItem(g, curX, footerY, footerH, dotD, DarkPalette.ToolClaudeCode, "Claude", font, secBrush, sfL, dpi, circle: false);
            }

            long unknownTokens = _snapshot?.Analytics?.UnknownHourTokens ?? 0;
            if (!multiDay && unknownTokens > 0 && (card.Right - padX - curX) > DarkPalette.S(250f, dpi))
            {
                string note = $"含日汇总 {TokenAggregatorService.FormatTokens(unknownTokens, _unitMode)}";
                g.DrawString(note, font, mutBrush, new RectangleF(curX + DarkPalette.Sf(4f, dpi), footerY, DarkPalette.Sf(140f, dpi), footerH), sfL);
            }

            // 右侧峰值时段 / 峰值日
            string peakPrefix;
            string peakValue;
            if (multiDay && dailySlice.Count > 0)
            {
                DailyBucketSummary best = dailySlice[0];
                for (int i = 1; i < dailySlice.Count; i++)
                {
                    if (dailySlice[i].TotalTokens > best.TotalTokens) best = dailySlice[i];
                }

                peakPrefix = "区间峰值日: ";
                peakValue = $"{best.DateKey[5..]} ({TokenAggregatorService.FormatTokens(best.TotalTokens, _unitMode)})";
            }
            else
            {
                int peak = _snapshot?.Analytics?.PeakHour ?? -1;
                peakPrefix = "峰值时段: ";
                peakValue = peak >= 0 ? $"{peak:D2}:00 - {(peak + 1) % 24:D2}:00" : "--";
            }

            float valW = g.MeasureString(peakValue, boldFont, 200, StringFormat.GenericTypographic).Width;
            using var accentBrush = new SolidBrush(DarkPalette.PillActiveText);
            g.DrawString(peakValue, boldFont, accentBrush, new RectangleF(card.Right - padX - valW - 4f, footerY, valW + 4f, footerH), sfR);

            float prefW = g.MeasureString(peakPrefix, font, 120, StringFormat.GenericTypographic).Width;
            g.DrawString(peakPrefix, font, mutBrush, new RectangleF(card.Right - padX - valW - prefW - DarkPalette.Sf(6f, dpi), footerY, prefW + 4f, footerH), sfR);
        }

        private static float DrawLegendItem(
            Graphics g,
            float x,
            float y,
            float h,
            float dotD,
            Color color,
            string label,
            Font font,
            Brush textBrush,
            StringFormat sf,
            int dpi,
            bool circle)
        {
            using var b = new SolidBrush(color);
            var markerRect = new RectangleF(x, y + (h - dotD) * 0.5f, dotD, dotD);
            if (circle)
            {
                g.FillEllipse(b, markerRect);
            }
            else
            {
                DarkPalette.FillRoundedRect(g, b, markerRect, DarkPalette.Sf(2f, dpi));
            }

            float tx = x + dotD + DarkPalette.Sf(5.5f, dpi);
            float tw = g.MeasureString(label, font, 160, StringFormat.GenericTypographic).Width;
            g.DrawString(label, font, textBrush, new RectangleF(tx, y, tw + 4f, h), sf);
            return tx + tw + DarkPalette.Sf(14f, dpi);
        }

        private string BuildDayTipText(DailyBucketSummary dData)
        {
            string title = dData.DateKey + (_chartMode == TrendChartMode.StackedBySource ? " · 来源分布" : "");
            if (_chartMode == TrendChartMode.HourlyLine)
            {
                return $"{title}\n"
                    + $"总计：{TokenAggregatorService.FormatTokens(dData.TotalTokens, _unitMode)}（{dData.Calls:N0} 次）\n"
                    + $"缓存：{TokenAggregatorService.FormatTokens(dData.CacheReadTokens, _unitMode)}（{TokenAggregatorService.FormatPercent(dData.CacheHitRate)}）\n"
                    + $"估算：{ModelPricingService.FormatUsd(dData.EstimatedCostUsd)} · 已省 {ModelPricingService.FormatUsd(dData.CacheSavedUsd)}";
            }

            return $"{title}\n"
                + $"总计：{TokenAggregatorService.FormatTokens(dData.TotalTokens, _unitMode)}（{dData.Calls:N0} 次）\n"
                + $"AGY：{TokenAggregatorService.FormatTokens(dData.AntigravityTokens, _unitMode)}\n"
                + $"Codex：{TokenAggregatorService.FormatTokens(dData.CodexTokens, _unitMode)}\n"
                + $"dsh：{TokenAggregatorService.FormatTokens(dData.DshTokens, _unitMode)}\n"
                + $"Claude Code：{TokenAggregatorService.FormatTokens(dData.ClaudeCodeTokens, _unitMode)}";
        }

        private string BuildHourTipText(HourlyBucketSummary hData)
        {
            string title = $"{hData.Hour:D2}:00 - {hData.Hour:D2}:59" + (_chartMode == TrendChartMode.StackedBySource ? " · 来源分布" : "");
            if (_chartMode == TrendChartMode.HourlyLine)
            {
                return $"{title}\n"
                    + $"总计：{TokenAggregatorService.FormatTokens(hData.TotalTokens, _unitMode)}（{hData.Calls:N0} 次）\n"
                    + $"缓存：{TokenAggregatorService.FormatTokens(hData.CacheReadTokens, _unitMode)}\n"
                    + $"新输入：{TokenAggregatorService.FormatTokens(hData.UncachedInputTokens, _unitMode)}\n"
                    + $"输出：{TokenAggregatorService.FormatTokens(hData.OutputTokens, _unitMode)}";
            }

            return $"{title}\n"
                + $"总计：{TokenAggregatorService.FormatTokens(hData.TotalTokens, _unitMode)}（{hData.Calls:N0} 次）\n"
                + $"AGY：{TokenAggregatorService.FormatTokens(hData.AntigravityTokens, _unitMode)}\n"
                + $"Codex：{TokenAggregatorService.FormatTokens(hData.CodexTokens, _unitMode)}\n"
                + $"dsh：{TokenAggregatorService.FormatTokens(hData.DshTokens, _unitMode)}\n"
                + $"Claude Code：{TokenAggregatorService.FormatTokens(hData.ClaudeCodeTokens, _unitMode)}";
        }
    }

    // ==================== 右侧：来源占比环形图 & 实时状态条 ====================

    private sealed class SourceQuotaCard : Control
    {
        private const int PromptCacheTtlSeconds = 300; // 5 分钟常见 Prompt Cache 有效期

        private readonly ThemedToolTip _toolTip;
        private readonly System.Windows.Forms.Timer _ttlTimer;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private double _dailyBudgetUsd = 30.0;
        private bool _hovered;
        private bool _budgetHovered;
        private RectangleF _budgetHitRect = RectangleF.Empty;
        private int _lastRenderedTtlSec = int.MinValue;

        public event Action? BudgetEditRequested;

        public SourceQuotaCard(ThemedToolTip sharedToolTip)
        {
            _toolTip = sharedToolTip;
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.WindowBg;

            _ttlTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _ttlTimer.Tick += (_, _) =>
            {
                if (!Visible || !IsHandleCreated)
                {
                    return;
                }

                Form? host = FindForm();
                if (host is null || host.WindowState == FormWindowState.Minimized)
                {
                    return;
                }

                int remainSec = ComputeCacheTtlRemainingSeconds(_snapshot?.Analytics?.LastActivityAt);
                if (remainSec != _lastRenderedTtlSec)
                {
                    _lastRenderedTtlSec = remainSec;
                    Invalidate();
                }
            };
            _ttlTimer.Start();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, double dailyBudgetUsd)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _dailyBudgetUsd = dailyBudgetUsd > 0 ? dailyBudgetUsd : 30.0;
            Invalidate();
        }

        public void ApplyTheme()
        {
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool overBudget = !_budgetHitRect.IsEmpty && _budgetHitRect.Contains(e.Location);
            if (overBudget != _budgetHovered)
            {
                _budgetHovered = overBudget;
                Cursor = overBudget ? Cursors.Hand : Cursors.Default;
                _toolTip.SetToolTip(this, overBudget ? $"当前每日预算上限：{ModelPricingService.FormatUsd(_dailyBudgetUsd)}\n点击修改每日预算上限" : string.Empty);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            if (_budgetHovered)
            {
                _budgetHovered = false;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
            }
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left && !_budgetHitRect.IsEmpty && _budgetHitRect.Contains(e.Location))
            {
                BudgetEditRequested?.Invoke();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ttlTimer.Stop();
                _ttlTimer.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _hovered);

            float padX = DarkPalette.Sf(18f, dpi);
            float topY = card.Y + DarkPalette.Sf(15f, dpi);

            using (var titleFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var mutFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("来源占比 & 实时额度", titleFont, titleBrush, new RectangleF(padX, topY, card.Width - padX * 2f - DarkPalette.Sf(60f, dpi), DarkPalette.Sf(19f, dpi)), sfL);
                g.DrawString("动态监听", mutFont, mutBrush, new RectangleF(card.Right - padX - DarkPalette.Sf(64f, dpi), topY, DarkPalette.Sf(64f, dpi), DarkPalette.Sf(19f, dpi)), sfR);
            }

            // 中上：Donut 环形图 + 右侧四工具图例
            long dshVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
            long cdxVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
            long agyVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
            long claudeVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.ClaudeCode)?.TotalTokens ?? 0;

            var slices = new (string Label, long Val, Color Color)[]
            {
                ("dsh", dshVal, DarkPalette.ToolDsh),
                ("Codex", cdxVal, DarkPalette.ToolCodex),
                ("AGY", agyVal, DarkPalette.ToolAntigravity),
                ("Claude", claudeVal, DarkPalette.ToolClaudeCode)
            }.OrderByDescending(x => x.Val).ToArray();

            long total = slices.Sum(x => x.Val);
            float donutD = DarkPalette.Sf(96f, dpi);
            float donutX = padX + DarkPalette.Sf(2f, dpi);
            float donutY = card.Y + DarkPalette.Sf(48f, dpi);
            float stroke = DarkPalette.Sf(11.5f, dpi);
            var ringRect = new RectangleF(donutX + stroke * 0.5f, donutY + stroke * 0.5f, donutD - stroke, donutD - stroke);

            using (var trackPen = new Pen(DarkPalette.TrackBg, stroke))
            {
                g.DrawEllipse(trackPen, ringRect);
            }

            if (total > 0)
            {
                var nonZero = slices.Where(s => s.Val > 0).ToArray();
                float gapDeg = nonZero.Length > 1 ? 2.2f : 0f;
                float startAngle = -90f;
                foreach (var slice in nonZero)
                {
                    float rawSweep = (float)(slice.Val * 360.0 / total);
                    float drawSweep = Math.Max(1.4f, rawSweep - gapDeg);
                    using var slicePen = new Pen(slice.Color, stroke);
                    g.DrawArc(slicePen, ringRect, startAngle + gapDeg * 0.5f, drawSweep);
                    startAngle += rawSweep;
                }
            }

            // 环心文字：主力来源 + 名称
            using (var capFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular))
            using (var mainFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var priBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("主力来源", capFont, mutBrush, new RectangleF(donutX, donutY + donutD * 0.30f, donutD, DarkPalette.Sf(14f, dpi)), sfC);
                string topLabel = total > 0 ? slices[0].Label : "-";
                g.DrawString(topLabel, mainFont, priBrush, new RectangleF(donutX, donutY + donutD * 0.48f, donutD, DarkPalette.Sf(18f, dpi)), sfC);
            }

            // 环形图右侧 4 行图例
            float legX = donutX + donutD + DarkPalette.Sf(20f, dpi);
            float legW = Math.Max(60f, card.Right - padX - legX);
            float legRowH = DarkPalette.Sf(22f, dpi);
            float legStartY = donutY + (donutD - legRowH * slices.Length) * 0.5f;
            float dotD = DarkPalette.Sf(7.5f, dpi);

            using (var nameFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Regular))
            using (var pctFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Bold))
            using (var secBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var priBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                for (int i = 0; i < slices.Length; i++)
                {
                    float ry = legStartY + i * legRowH;
                    using var db = new SolidBrush(slices[i].Color);
                    g.FillEllipse(db, legX, ry + (legRowH - dotD) * 0.5f, dotD, dotD);
                    g.DrawString(slices[i].Label, nameFont, secBrush, new RectangleF(legX + dotD + DarkPalette.Sf(8f, dpi), ry, legW * 0.52f, legRowH), sfL);
                    double pct = total > 0 ? slices[i].Val * 100.0 / total : 0.0;
                    g.DrawString($"{pct:0.0}%", pctFont, priBrush, new RectangleF(legX, ry, legW, legRowH), sfR);
                }
            }

            // 下半区：分隔线 + 3 条真实进度条
            float divY = donutY + donutD + DarkPalette.Sf(16f, dpi);
            using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sep, padX, divY, card.Right - padX, divY);
            }

            float barAreaW = card.Width - padX * 2f;
            float curY = divY + DarkPalette.Sf(12f, dpi);
            float blockStep = DarkPalette.Sf(38f, dpi);

            var a = _snapshot?.Analytics;

            // 1) 近 5 小时真实窗口消耗（分母始终对齐当前时间范围的真实总量）
            long win5h = a?.Rolling5HourTotalTokens ?? 0;
            long scopeTotal = Math.Max(1L, _snapshot?.TotalTokens ?? 0L);
            double rawWinPct = win5h > 0 ? Math.Clamp((double)win5h / scopeTotal, 0.0, 1.0) : 0.0;
            float winRatio = win5h > 0 ? Math.Clamp((float)rawWinPct, 0.03f, 1.0f) : 0f;
            string scopeTag = _snapshot?.Range == TimeRangePreset.Today ? "今日" : "当前范围";
            string pctText = rawWinPct > 0.0 && rawWinPct < 0.01 ? "<1%" : $"{rawWinPct * 100.0:0.0}%";
            string winRight = win5h > 0
                ? $"{TokenAggregatorService.FormatTokens(win5h, _unitMode)} · 占{scopeTag} {pctText}"
                : "近 5h 无消耗";
            PaintProgressItem(g, padX, curY, barAreaW, "近 5 小时窗口消耗", winRight, winRatio, DarkPalette.ToolCodex, DarkPalette.CyanAccent, dpi);
            curY += blockStep;

            // 2) 基于真实最后活跃时间的 Prompt Cache 5 分钟有效倒计时
            int remainSec = ComputeCacheTtlRemainingSeconds(a?.LastActivityAt);
            _lastRenderedTtlSec = remainSec;
            float ttlRatio = remainSec / (float)PromptCacheTtlSeconds;
            string ttlRight = remainSec > 0
                ? $"{remainSec / 60:D2}:{remainSec % 60:D2}"
                : (a?.LastActivityAt is not null ? "已冷 · 待预热" : "暂无活跃");
            PaintProgressItem(g, padX, curY, barAreaW, "Prompt Cache 有效倒计时", ttlRight, ttlRatio, DarkPalette.CyanAccent, DarkPalette.ToolAntigravity, dpi,
                rightColorOverride: remainSec > 0 ? DarkPalette.CyanAccent : DarkPalette.TextMuted);
            curY += blockStep;

            // 3) 预算进度（根据时间范围自动映射预算上限）
            double rangeBudget = _snapshot?.Range switch
            {
                TimeRangePreset.Today => _dailyBudgetUsd,
                TimeRangePreset.Last7Days => _dailyBudgetUsd * 7.0,
                TimeRangePreset.Last30Days => _dailyBudgetUsd * 30.0,
                _ => _dailyBudgetUsd * Math.Max(1, a?.DailyHistory.Count ?? 30)
            };
            double estCost = _snapshot?.EstimatedCostUsd ?? 0.0;
            double rawBudgetPct = rangeBudget > 0 ? estCost / rangeBudget : 0.0;
            bool overBudget = rawBudgetPct > 1.0;
            float budgetRatio = (float)Math.Clamp(rawBudgetPct, 0.0, 1.0);
            string budgetLabel = _snapshot?.Range == TimeRangePreset.Today
                ? $"日预算 ({ModelPricingService.FormatUsd(rangeBudget)} · 点击修改)"
                : $"周期预算 ({ModelPricingService.FormatUsd(rangeBudget)} · 点击修改)";
            string budgetRight = $"{ModelPricingService.FormatUsd(estCost)} / {ModelPricingService.FormatUsd(rangeBudget)} ({Math.Round(rawBudgetPct * 100)}%)";
            Color bStart = overBudget ? DarkPalette.DangerRed : DarkPalette.AccentThink;
            Color bEnd = overBudget ? Color.FromArgb(0xFB, 0x71, 0x85) : DarkPalette.Accent;
            _budgetHitRect = new RectangleF(padX - DarkPalette.Sf(4f, dpi), curY - DarkPalette.Sf(3f, dpi), barAreaW + DarkPalette.Sf(8f, dpi), DarkPalette.Sf(32f, dpi));
            if (_budgetHovered)
            {
                using var hb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 16 : 24));
                DarkPalette.FillRoundedRect(g, hb, _budgetHitRect, DarkPalette.Sf(6f, dpi));
            }
            PaintProgressItem(g, padX, curY, barAreaW, budgetLabel, budgetRight, budgetRatio, bStart, bEnd, dpi,
                rightColorOverride: overBudget ? DarkPalette.DangerRed : (DarkPalette.Current.IsLight ? DarkPalette.AccentThink : DarkPalette.PillActiveText));
        }

        private static int ComputeCacheTtlRemainingSeconds(DateTimeOffset? lastActivityAt)
        {
            if (!lastActivityAt.HasValue)
            {
                return 0;
            }

            double elapsed = (DateTimeOffset.Now - lastActivityAt.Value).TotalSeconds;
            if (elapsed < 0)
            {
                return PromptCacheTtlSeconds;
            }

            if (elapsed >= PromptCacheTtlSeconds)
            {
                return 0;
            }

            return (int)Math.Ceiling(PromptCacheTtlSeconds - elapsed);
        }

        private static void PaintProgressItem(
            Graphics g,
            float x,
            float y,
            float w,
            string leftLabel,
            string rightLabel,
            float ratio,
            Color startColor,
            Color endColor,
            int dpi,
            Color? rightColorOverride = null)
        {
            float labelH = DarkPalette.Sf(15f, dpi);
            using var lFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Regular);
            using var rFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var rBrush = new SolidBrush(rightColorOverride ?? startColor);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float rw = g.MeasureString(rightLabel, rFont, 220, StringFormat.GenericTypographic).Width + DarkPalette.Sf(4f, dpi);
            g.DrawString(leftLabel, lFont, secBrush, new RectangleF(x, y, Math.Max(40f, w - rw - DarkPalette.Sf(6f, dpi)), labelH), sfL);
            g.DrawString(rightLabel, rFont, rBrush, new RectangleF(x + w - rw, y, rw, labelH), sfR);

            float barH = DarkPalette.Sf(6f, dpi);
            var barRect = new RectangleF(x, y + labelH + DarkPalette.Sf(5f, dpi), w, barH);
            float rad = barH * 0.5f;

            using (var track = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, track, barRect, rad);
            }

            if (ratio > 0.004f)
            {
                float fillW = Math.Max(barH, w * Math.Clamp(ratio, 0f, 1f));
                var fillRect = new RectangleF(barRect.X, barRect.Y, Math.Min(w, fillW), barH);
                using var grad = new LinearGradientBrush(fillRect, startColor, endColor, 0f);
                DarkPalette.FillRoundedRect(g, grad, fillRect, rad);
            }
        }
    }
}
