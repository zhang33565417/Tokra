#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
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

/// <summary>仅用于两张分时图的刻度、悬停提示与背景。时间以画面对应的快照为准。</summary>
internal static class ChartPresentation
{
    // 先按绘图时的字体测量两条刻度。小数位及中英文单位的宽度并不相同。
    internal static float AxisWidth(Graphics g, Font font, int dpi, string top, string middle)
    {
        float Measure(string s) => g.MeasureString(s, font, int.MaxValue, StringFormat.GenericTypographic).Width;
        return Math.Max(DarkPalette.Sf(42, dpi),
            MathF.Ceiling(Math.Max(Measure(top), Measure(middle))) + DarkPalette.Sf(10, dpi));
    }

    internal static int VisibleHours(TokenSnapshot? snapshot, IReadOnlyList<HourlyBucketSummary> hours)
    {
        if (snapshot?.Range != TimeRangePreset.Today) return hours.Count;
        int last = snapshot.RefreshedAt.ToLocalTime().Hour;
        for (int h = hours.Count - 1; h > last; h--)
            if (hours[h].TotalTokens > 0 || hours[h].Calls > 0) return h + 1;
        return Math.Min(last + 1, hours.Count);
    }

    internal static string FutureTip(int hour) => $"{hour:D2}:00–{hour:D2}:59 · 未到时段";

    internal static void DrawFuture(Graphics g, RectangleF plot, int visible, int hover, int dpi)
    {
        if (visible >= 24) return;
        // 把分界、提示与小时命中格的边缘对齐。当前小时仍按已有记录显示。
        float slot = plot.Width / 24f;
        var area = RectangleF.FromLTRB(plot.Left + slot * visible, plot.Top, plot.Right, plot.Bottom);
        using var fill = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Surface, 180));
        g.FillRectangle(fill, area);
        using var edge = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 148), DarkPalette.Sf(1, dpi))
            { DashPattern = [3, 4] };
        g.DrawLine(edge, area.Left, area.Top, area.Left, area.Bottom);
        if (hover >= visible && hover < 24)
        {
            using var tint = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, 18));
            g.FillRectangle(tint, plot.Left + slot * hover, area.Top, slot, area.Height);
        }
        if (area.Width < DarkPalette.Sf(84, dpi)) return;
        using var font = DarkPalette.CreateUiPixelFont(12, dpi);
        using var ink = new SolidBrush(DarkPalette.TextSecondary);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        // 将字置于两条网格线之间，窄图也不让横线穿字。
        var label = new RectangleF(area.Left, area.Top, area.Width, area.Height * .64f);
        g.DrawString("未到时段", font, ink, label, center);
    }
}

/// <summary>分时或逐日趋势、来源占比与预算。高度随可用视口变化。</summary>
public sealed class OverviewChartsRow : Panel
{
    private const float StackedTrendLogicalHeight = 264f;
    private const float StackedSourceLogicalHeight = 254f;

    internal int SourceTop => _sourceCard.Top;

    private static bool Stacked(int width, int dpi) => width < DarkPalette.S(700, dpi);

    private readonly TrendMonitorCard _trendCard;
    private readonly SourceQuotaCard _sourceCard;
    private bool _emptyRange;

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
        bool stacked = Stacked(availableWidth, dpi);
        if (!stacked && _emptyRange) return DarkPalette.S(176, dpi);
        int gap = DarkPalette.S(12f, dpi);
        return stacked
            ? (DarkPalette.S(StackedTrendLogicalHeight, dpi) + DarkPalette.S(StackedSourceLogicalHeight, dpi) + gap)
            : DarkPalette.S(Math.Clamp(236f + ((Parent?.ClientSize.Height ?? Height) * 96f / dpi - 468f) * .26f, 236f, 302f), dpi);
    }

    public void UpdateData(
        TokenSnapshot? snap,
        TokenUnitMode unitMode,
        double dailyBudgetUsd,
        string? rangeDisplayLabel = null)
    {
        _emptyRange = snap is { TotalTokens: 0, TotalCalls: 0 };
        _trendCard.UpdateData(snap, unitMode, rangeDisplayLabel);
        _sourceCard.UpdateData(snap, dailyBudgetUsd);
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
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
        bool stacked = Stacked(w, dpi);

        if (stacked)
        {
            int topH = DarkPalette.S(StackedTrendLogicalHeight, dpi);
            int botH = DarkPalette.S(StackedSourceLogicalHeight, dpi);
            _trendCard.Bounds = new Rectangle(0, 0, w, topH);
            _sourceCard.Bounds = new Rectangle(0, topH + gap, w, botH);
        }
        else
        {
            int h = ClientSize.Height;
            int rightW = Math.Clamp((int)Math.Round((w - gap) * .33f), DarkPalette.S(268, dpi), DarkPalette.S(392, dpi));
            int leftW = w - gap - rightW;
            _trendCard.Bounds = new Rectangle(0, 0, leftW, h);
            _sourceCard.Bounds = new Rectangle(leftW + gap, 0, rightW, h);
        }
    }

    // ==================== 左侧：24小时 / 自然日趋势消耗监控卡 ====================

    private sealed class TrendMonitorCard : Control
    {
        private const int MaxDailyBars = 31;

        private readonly ThemedToolTip _toolTip;
        private readonly SegmentedPillBar<TrendChartMode> _modeBar;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string? _rangeDisplayLabel;
        private TrendChartMode _chartMode = TrendChartMode.HourlyLine;

        private bool _isMultiDayMode;
        private bool _dailySeriesTruncated;
        private bool _crossYearDailySeries;
        private int _totalActiveDaysInRange;
        private int _totalSpanDaysInRange;
        private DailyBucketSummary? _rangePeakDay;
        private DailyBucketSummary? _visiblePeakDay;
        private bool _rangePeakOutsideWindow;
        private IReadOnlyList<DailyBucketSummary> _dailySeries = Array.Empty<DailyBucketSummary>();

        private int _hoveredSlot = -1;
        private bool _cardHovered;
        private RectangleF _plotRect;
        private RectangleF _windowInfoRect;

        private int VisibleHours(IReadOnlyList<HourlyBucketSummary> hours)
            => ChartPresentation.VisibleHours(_snapshot, hours);

        private string WindowInfoTip()
        {
            var a = _snapshot?.Analytics;
            long scopeTotal = _snapshot?.TotalTokens ?? 0L;
            long win5h = scopeTotal > 0 ? Math.Min(a?.Rolling5HourTotalTokens ?? 0L, scopeTotal) : 0L;
            double pct = (scopeTotal > 0 && win5h > 0) ? Math.Clamp((double)win5h / scopeTotal * 100.0, 0.0, 100.0) : 0.0;
            string scopeTag = _snapshot?.Range == TimeRangePreset.Today ? "今日" : OverviewFormatHelper.ResolveRangeDisplayLabel(_snapshot, _rangeDisplayLabel);
            return $"近 5 个整点时段消耗：{win5h:N0} tokens（占{scopeTag} {OverviewFormatHelper.FormatShare(pct / 100.0)}）\n"
                + $"Antigravity：{(a?.Rolling5HourAntigravityTokens ?? 0):N0}\n"
                + $"Codex：{(a?.Rolling5HourCodexTokens ?? 0):N0}\n"
                + $"dsh：{(a?.Rolling5HourDshTokens ?? 0):N0}\n"
                + $"Claude Code：{(a?.Rolling5HourClaudeCodeTokens ?? 0):N0}\n"
                + "口径：当前小时及之前 4 个整点小时，并与所选日期范围取交集";
        }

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
                    new SegmentItem<TrendChartMode>(TrendChartMode.HourlyLine, "折线"),
                    new SegmentItem<TrendChartMode>(TrendChartMode.StackedBySource, "按来源堆叠")
                ],
                _chartMode,
                sharedToolTip)
            {
                OnCardSurface = true,
                FontLogicalPx = 12f,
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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, string? rangeDisplayLabel)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _rangeDisplayLabel = rangeDisplayLabel;
            _hoveredSlot = -1;
            RebuildDailySeriesCache();
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = DarkPalette.WindowBg;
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
            int barH = DarkPalette.S(30f, dpi);
            Size sz = _modeBar.GetPreferredBarSize(barH);
            int padX = DarkPalette.S(14f, dpi);
            int topY = DarkPalette.S(Height < DarkPalette.S(270, dpi) ? 7 : 11, dpi);
            _modeBar.Bounds = new Rectangle(Math.Max(padX, Width - padX - sz.Width), topY, sz.Width, barH);
        }

        private void RebuildDailySeriesCache()
        {
            _isMultiDayMode = false;
            _dailySeriesTruncated = false;
            _crossYearDailySeries = false;
            _totalActiveDaysInRange = 0;
            _totalSpanDaysInRange = 1;
            _rangePeakDay = null;
            _visiblePeakDay = null;
            _rangePeakOutsideWindow = false;
            _dailySeries = Array.Empty<DailyBucketSummary>();

            if (_snapshot is null || _snapshot.Range == TimeRangePreset.Today)
            {
                return;
            }

            IReadOnlyList<DailyBucketSummary>? rawSeries = _snapshot.Analytics?.RangeDailySeries;

            // 先从完整未截断的 RangeDailySeries 计算真实区间峰值日与活跃天数，绝不以末尾 31 天峰值冒充全区间峰值
            DateOnly? rawMinDate = null;
            DateOnly? rawMaxDate = null;
            if (rawSeries is { Count: > 0 })
            {
                for (int i = 0; i < rawSeries.Count; i++)
                {
                    DailyBucketSummary item = rawSeries[i];
                    if (item.TotalTokens > 0)
                    {
                        _totalActiveDaysInRange++;
                        if (_rangePeakDay is null || item.TotalTokens > _rangePeakDay.TotalTokens)
                        {
                            _rangePeakDay = item;
                        }
                    }

                    if (TryDateFromYmd(item.DateYmd, out DateOnly d))
                    {
                        if (!rawMinDate.HasValue || d < rawMinDate.Value) rawMinDate = d;
                        if (!rawMaxDate.HasValue || d > rawMaxDate.Value) rawMaxDate = d;
                    }
                }
            }

            DateOnly rangeStart;
            DateOnly rangeEnd;
            if (_snapshot.From is { } from && _snapshot.To is { } to)
            {
                rangeStart = from <= to ? from : to;
                rangeEnd = from <= to ? to : from;
                if (_snapshot.Range == TimeRangePreset.AllTime && rawMinDate.HasValue && rawMaxDate.HasValue)
                {
                    if (rawMinDate.Value < rangeStart) rangeStart = rawMinDate.Value;
                    if (rawMaxDate.Value > rangeEnd) rangeEnd = rawMaxDate.Value;
                }
            }
            else if (rawMinDate.HasValue && rawMaxDate.HasValue)
            {
                rangeStart = rawMinDate.Value;
                rangeEnd = rawMaxDate.Value;
            }
            else
            {
                return;
            }

            int spanDays = rangeEnd.DayNumber - rangeStart.DayNumber + 1;
            _totalSpanDaysInRange = Math.Max(1, spanDays);
            if (spanDays <= 1)
            {
                // 单日（昨日 / 自定义单日）：展示 24 小时
                return;
            }

            // 全部时间及任意跨度超过 31 天的多日模式，统一按连续自然日补零展示末尾 31 天，绝不拼接稀疏活跃日
            DateOnly windowStart = spanDays > MaxDailyBars
                ? rangeEnd.AddDays(-(MaxDailyBars - 1))
                : rangeStart;
            _dailySeriesTruncated = spanDays > MaxDailyBars;
            _dailySeries = BuildZeroFilledCalendarSeries(windowStart, rangeEnd, rawSeries);
            _isMultiDayMode = _dailySeries.Count >= 2;
            _crossYearDailySeries = HasCrossYearDates(_dailySeries);

            if (_dailySeries.Count > 0)
            {
                for (int i = 0; i < _dailySeries.Count; i++)
                {
                    if (_dailySeries[i].TotalTokens > 0
                        && (_visiblePeakDay is null || _dailySeries[i].TotalTokens > _visiblePeakDay.TotalTokens))
                    {
                        _visiblePeakDay = _dailySeries[i];
                    }
                }

                if (_rangePeakDay is not null)
                {
                    int winStartYmd = _dailySeries[0].DateYmd;
                    int winEndYmd = _dailySeries[^1].DateYmd;
                    _rangePeakOutsideWindow = _rangePeakDay.DateYmd < winStartYmd || _rangePeakDay.DateYmd > winEndYmd;
                }
            }
        }

        private static bool TryDateFromYmd(int ymd, out DateOnly date)
        {
            int y = ymd / 10000;
            int m = (ymd / 100) % 100;
            int d = ymd % 100;
            if (y >= 1970 && y <= 2100 && m >= 1 && m <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m))
            {
                date = new DateOnly(y, m, d);
                return true;
            }

            date = default;
            return false;
        }

        private static List<DailyBucketSummary> BuildZeroFilledCalendarSeries(
            DateOnly start,
            DateOnly end,
            IReadOnlyList<DailyBucketSummary>? rawSeries)
        {
            var map = new Dictionary<int, DailyBucketSummary>();
            if (rawSeries is not null)
            {
                for (int i = 0; i < rawSeries.Count; i++)
                {
                    map[rawSeries[i].DateYmd] = rawSeries[i];
                }
            }

            int totalDays = Math.Max(1, end.DayNumber - start.DayNumber + 1);
            var list = new List<DailyBucketSummary>(totalDays);
            for (DateOnly d = start; d <= end; d = d.AddDays(1))
            {
                int ymd = d.Year * 10000 + d.Month * 100 + d.Day;
                if (map.TryGetValue(ymd, out var existing))
                {
                    list.Add(existing);
                }
                else
                {
                    string key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    list.Add(new DailyBucketSummary(
                        DateYmd: ymd,
                        DateKey: key,
                        Calls: 0,
                        UncachedInputTokens: 0,
                        CacheReadTokens: 0,
                        CacheWriteTokens: 0,
                        OutputTokens: 0,
                        ReasoningTokens: 0,
                        AntigravityTokens: 0,
                        CodexTokens: 0,
                        DshTokens: 0,
                        EstimatedCostUsd: 0.0,
                        CacheSavedUsd: 0.0,
                        ClaudeCodeTokens: 0));
                }
            }

            return list;
        }

        private static bool HasCrossYearDates(IReadOnlyList<DailyBucketSummary> days)
        {
            if (days.Count < 2)
            {
                return false;
            }

            int firstYear = days[0].DateYmd / 10000;
            int lastYear = days[^1].DateYmd / 10000;
            return firstYear != lastYear;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _cardHovered = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int slotCount = _isMultiDayMode ? _dailySeries.Count : 24;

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
            if (_windowInfoRect.Contains(e.Location))
            {
                _toolTip.ShowDynamic(this, WindowInfoTip(), Cursor.Position);
                return;
            }

            if (_isMultiDayMode)
            {
                if (nextSlot >= 0 && nextSlot < _dailySeries.Count)
                {
                    _toolTip.ShowDynamic(this, BuildDayTipText(_dailySeries[nextSlot]), Cursor.Position);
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
                string tip = nextSlot >= VisibleHours(hours)
                    ? ChartPresentation.FutureTip(nextSlot) : BuildHourTipText(hours[nextSlot]);
                _toolTip.ShowDynamic(this, tip, Cursor.Position);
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

            float padX = DarkPalette.Sf(14, dpi);
            float header = _modeBar.Top * 2 + _modeBar.Height;
            float maxTitleW = Math.Max(80f, _modeBar.Left - padX * 1.5f);
            string rangeLabel = OverviewFormatHelper.ResolveRangeDisplayLabel(_snapshot, _rangeDisplayLabel);
            string title = _isMultiDayMode ? "逐日趋势" : "消耗趋势";
            string caption = _isMultiDayMode
                ? (_dailySeriesTruncated ? $"末 {_dailySeries.Count} 天 / 共 {_totalSpanDaysInRange} 天" : $"{_dailySeries.Count} 天 · 活跃 {_totalActiveDaysInRange} 天")
                : _snapshot is { Range: TimeRangePreset.Today } today
                    ? $"{rangeLabel} · 截至 {today.RefreshedAt.ToLocalTime():HH:mm}" : rangeLabel;
            using (var titleFont = DarkPalette.CreateUiPixelFont(15, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var subFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi))
            using (var subBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic)
                { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float tw = g.MeasureString(title, titleFont, int.MaxValue, fmt).Width + DarkPalette.Sf(10, dpi);
                g.DrawString(title, titleFont, titleBrush, new RectangleF(padX, 0, tw, header), fmt);
                if (g.MeasureString(caption, subFont, int.MaxValue, fmt).Width <= maxTitleW - tw)
                    g.DrawString(caption, subFont, subBrush, new RectangleF(padX + tw, 0, maxTitleW - tw, header), fmt);
            }

            float plotTop = header + DarkPalette.Sf(17, dpi);
            float footerH = DarkPalette.Sf(Height < DarkPalette.S(270, dpi) ? 36 : 44, dpi);
            float xAxisH = DarkPalette.Sf(30, dpi);
            float plotBottom = card.Bottom - footerH - xAxisH;
            float plotH = Math.Max(40f, plotBottom - plotTop);

            var hours = _snapshot?.Analytics?.ByHour;
            long maxTokens = 0;
            if (_isMultiDayMode)
            {
                for (int i = 0; i < _dailySeries.Count; i++)
                {
                    if (_dailySeries[i].TotalTokens > maxTokens) maxTokens = _dailySeries[i].TotalTokens;
                }
            }
            else if (hours is { Count: 24 })
            {
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxTokens) maxTokens = hours[h].TotalTokens;
                }
            }

            double scaleMax = maxTokens > 0 ? ComputeNiceCeiling(maxTokens) : 1.0;
            using var yFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13f : 12.5f, dpi);
            string highTick = FormatAxisTokens((long)Math.Round(scaleMax), _unitMode);
            string midTick = FormatAxisTokens((long)Math.Round(scaleMax * .5), _unitMode);
            float yAxisW = ChartPresentation.AxisWidth(g, yFont, dpi, highTick, midTick);
            _plotRect = new RectangleF(padX + yAxisW, plotTop, Math.Max(40f, card.Width - padX * 2.7f - yAxisW), plotH);

            // 细腻水平网格线 + 等宽 Y 轴刻度
            using (var majorGridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 58 : 38), 1f) { DashPattern = [2.5f, 4f] })
            using (var minorGridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 32 : 20), 1f) { DashPattern = [2f, 5f] })
            using (var yBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfY = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float[] ratios = maxTokens > 0 ? [0.25f, 0.50f, 0.75f, 1.0f] : [];
                foreach (float r in ratios)
                {
                    float gy = _plotRect.Bottom - _plotRect.Height * r;
                    bool isMajor = Math.Abs(r - 0.50f) < 0.01f || Math.Abs(r - 1.0f) < 0.01f;
                    g.DrawLine(isMajor ? majorGridPen : minorGridPen, _plotRect.Left, gy, _plotRect.Right, gy);

                    if (isMajor)
                    {
                    string tickLabel = r == 1f ? highTick : midTick;
                        g.DrawString(tickLabel, yFont, yBrush, new RectangleF(padX, gy - DarkPalette.Sf(10f, dpi), yAxisW - DarkPalette.Sf(7f, dpi), DarkPalette.Sf(20f, dpi)), sfY);
                    }
                }

                g.DrawString("0", yFont, yBrush, new RectangleF(padX, _plotRect.Bottom - DarkPalette.Sf(10f, dpi), yAxisW - DarkPalette.Sf(7f, dpi), DarkPalette.Sf(20f, dpi)), sfY);
            }

            if (!_isMultiDayMode && maxTokens > 0 && hours is { Count: 24 })
                ChartPresentation.DrawFuture(g, _plotRect, VisibleHours(hours), _hoveredSlot, dpi);

            // 底部基线
            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, _plotRect.Left, _plotRect.Bottom, _plotRect.Right, _plotRect.Bottom);
            }

            if (_isMultiDayMode && maxTokens > 0)
            {
                float stepX = _plotRect.Width / _dailySeries.Count;
                if (_chartMode == TrendChartMode.HourlyLine)
                {
                    PaintDailyAreaLine(g, _dailySeries, scaleMax, stepX, dpi);
                }
                else
                {
                    PaintDailyStackedBars(g, _dailySeries, scaleMax, stepX, dpi);
                }

                PaintDailyXAxis(g, _dailySeries, stepX, dpi);
            }
            else if (!_isMultiDayMode && hours is { Count: 24 } && maxTokens > 0)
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
                using var emptyFont = DarkPalette.CreateUiPixelFont(11.4f, dpi, FontStyle.Regular);
                using var emptyBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("当前筛选范围暂无用量趋势记录", emptyFont, emptyBrush, _plotRect, sfC);

                if (_isMultiDayMode && _dailySeries.Count > 0)
                {
                    PaintDailyXAxis(g, _dailySeries, _plotRect.Width / _dailySeries.Count, dpi);
                }
                else
                {
                    PaintHourlyXAxis(g, _plotRect.Width / 24f, dpi);
                }
            }

            // 底部分隔线与图例 + 峰值时段/峰值日
            float footerY = card.Bottom - footerH;
            using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sepPen, padX, footerY, card.Right - padX, footerY);
            }

            PaintChartFooter(g, card, padX, footerY, footerH, dpi);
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
            int[] xTicks = _plotRect.Width < DarkPalette.S(450, dpi) ? [0, 6, 12, 18, 23] : [0, 4, 8, 12, 16, 20, 23];
            using var axisFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi, FontStyle.Regular);
            using var axisBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var tickPen = new Pen(DarkPalette.Border, 1f);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            float labelY = _plotRect.Bottom + DarkPalette.Sf(5f, dpi);
            foreach (int h in xTicks)
            {
                float cx = _plotRect.X + h * stepX + stepX * 0.5f;
                g.DrawLine(tickPen, cx, _plotRect.Bottom, cx, _plotRect.Bottom + DarkPalette.Sf(3f, dpi));
                g.DrawString($"{h:D2}:00", axisFont, axisBrush, new RectangleF(cx - DarkPalette.Sf(23f, dpi), labelY, DarkPalette.Sf(46f, dpi), DarkPalette.Sf(18f, dpi)), sfC);
            }
        }

        private void PaintDailyXAxis(Graphics g, IReadOnlyList<DailyBucketSummary> days, float stepX, int dpi)
        {
            int n = days.Count;
            if (n == 0) return;
            int maxLabels = Math.Min(n, Math.Clamp((int)(_plotRect.Width / DarkPalette.Sf(_crossYearDailySeries ? 86 : 62, dpi)), 2, 7));
            using var axisFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi, FontStyle.Regular);
            using var axisBrush = new SolidBrush(DarkPalette.TextSecondary);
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

                string key = days[idx].DateKey;
                string lbl;
                if (_crossYearDailySeries && key.Length >= 10)
                {
                    lbl = $"{key[2..4]}/{key[5..7]}/{key[8..10]}";
                }
                else
                {
                    lbl = key.Length >= 10 ? key[5..] : key;
                }

                float boxW = DarkPalette.Sf(_crossYearDailySeries ? 76f : 52f, dpi);
                float left = Math.Clamp(cx - boxW * 0.5f, _plotRect.Left - DarkPalette.Sf(10f, dpi), Math.Max(_plotRect.Left, _plotRect.Right - boxW + DarkPalette.Sf(10f, dpi)));
                g.DrawString(lbl, axisFont, axisBrush, new RectangleF(left, labelY, boxW, DarkPalette.Sf(18f, dpi)), sfC);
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

            PaintSmoothAreaAndLine(g, pts, DarkPalette.Accent, dpi);

            if (_hoveredSlot != peakIdx && days[peakIdx].TotalTokens > 0)
            {
                string visLabel = TokenAggregatorService.FormatTokens(days[peakIdx].TotalTokens, _unitMode);
                if (_rangePeakOutsideWindow)
                {
                    visLabel = "图内 " + visLabel;
                }

                PaintPeakBadge(g, pts[peakIdx], visLabel, DarkPalette.Accent, dpi);
            }

            if (_hoveredSlot >= 0 && _hoveredSlot < n)
            {
                PaintHoverCrosshair(g, pts[_hoveredSlot], days[_hoveredSlot].TotalTokens, DarkPalette.Accent, dpi);
            }
        }

        private void PaintHourlyAreaLine(Graphics g, IReadOnlyList<HourlyBucketSummary> hours, double scaleMax, float stepX, int dpi)
        {
            var pts = new PointF[VisibleHours(hours)];
            for (int h = 0; h < pts.Length; h++)
            {
                float x = _plotRect.X + h * stepX + stepX * 0.5f;
                float norm = (float)(hours[h].TotalTokens / scaleMax);
                float y = _plotRect.Bottom - norm * (_plotRect.Height - DarkPalette.Sf(6f, dpi));
                pts[h] = new PointF(x, y);
            }

            PaintSmoothAreaAndLine(g, pts, DarkPalette.Accent, dpi);

            int peakH = _snapshot?.Analytics?.PeakHour ?? -1;
            if (peakH >= 0 && peakH < pts.Length && hours[peakH].TotalTokens > 0 && _hoveredSlot != peakH)
            {
                PaintPeakBadge(g, pts[peakH], TokenAggregatorService.FormatTokens(hours[peakH].TotalTokens, _unitMode), DarkPalette.Accent, dpi);
            }

            if (_hoveredSlot >= 0 && _hoveredSlot < pts.Length)
            {
                PaintHoverCrosshair(g, pts[_hoveredSlot], hours[_hoveredSlot].TotalTokens, DarkPalette.Accent, dpi);
            }
        }

        private void PaintSmoothAreaAndLine(Graphics g, PointF[] pts, Color lineColor, int dpi)
        {
            if (pts.Length < 2)
            {
                return;
            }

            using var areaPath = new GraphicsPath();
            areaPath.AddLines(pts);
            areaPath.AddLine(pts[^1].X, _plotRect.Bottom, pts[0].X, _plotRect.Bottom);
            areaPath.CloseFigure();

            using (var grad = new LinearGradientBrush(
                _plotRect,
                DarkPalette.WithAlpha(lineColor, DarkPalette.Current.IsLight ? 62 : 92),
                DarkPalette.WithAlpha(lineColor, 3),
                LinearGradientMode.Vertical))
            {
                g.FillPath(grad, areaPath);
            }

            using var linePen = new Pen(lineColor, Math.Max(1.9f, DarkPalette.Sf(2.2f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(linePen, pts);
        }

        private void PaintPeakBadge(Graphics g, PointF pk, string pkLabel, Color lineColor, int dpi)
        {
            float pkDot = DarkPalette.Sf(3.2f, dpi);
            using (var halo = new SolidBrush(DarkPalette.WithAlpha(lineColor, 48)))
            using (var db = new SolidBrush(lineColor))
            {
                g.FillEllipse(halo, pk.X - pkDot * 1.8f, pk.Y - pkDot * 1.8f, pkDot * 3.6f, pkDot * 3.6f);
                g.FillEllipse(db, pk.X - pkDot, pk.Y - pkDot, pkDot * 2f, pkDot * 2f);
            }

            using var pkFont = DarkPalette.CreateMonoPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi, FontStyle.Bold);
            using var pkBrush = new SolidBrush(DarkPalette.PillActiveText);
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };
            float lw = g.MeasureString(pkLabel, pkFont, 200, StringFormat.GenericTypographic).Width + DarkPalette.Sf(10f, dpi);
            float lx = Math.Clamp(pk.X - lw * 0.5f, _plotRect.Left, Math.Max(_plotRect.Left, _plotRect.Right - lw));
            float ly = Math.Max(_plotRect.Top - DarkPalette.Sf(15f, dpi), pk.Y - DarkPalette.Sf(22f, dpi));
            var badge = new RectangleF(lx, ly, lw, DarkPalette.Sf(16f, dpi));
            using var backdrop = new SolidBrush(DarkPalette.Surface);
            DarkPalette.FillRoundedRect(g, backdrop, badge, DarkPalette.Sf(4f, dpi));
            g.DrawString(pkLabel, pkFont, pkBrush, badge, sfC);
        }

        private void PaintHoverCrosshair(Graphics g, PointF p, long slotTokens, Color lineColor, int dpi)
        {
            using var vGuide = new Pen(DarkPalette.WithAlpha(lineColor, 130), 1f) { DashPattern = [3f, 3f] };
            using var hGuide = new Pen(DarkPalette.WithAlpha(lineColor, 72), 1f) { DashPattern = [2.5f, 3.5f] };
            g.DrawLine(vGuide, p.X, _plotRect.Top, p.X, _plotRect.Bottom);
            g.DrawLine(hGuide, _plotRect.Left, p.Y, _plotRect.Right, p.Y);

            // 左侧 Y 轴高亮实时读数小胶囊
            if (slotTokens > 0)
            {
                string valLabel = FormatAxisTokens(slotTokens, _unitMode);
                using var vFont = DarkPalette.CreateMonoPixelFont(11f, dpi, FontStyle.Bold);
                float pillH = DarkPalette.Sf(19f, dpi);
                float pillW = Math.Min(_plotRect.Left - DarkPalette.Sf(10f, dpi), g.MeasureString(valLabel, vFont, 120, StringFormat.GenericTypographic).Width + DarkPalette.Sf(8f, dpi));
                var pillRect = new RectangleF(_plotRect.Left - pillW - DarkPalette.Sf(4f, dpi), Math.Clamp(p.Y - pillH * 0.5f, _plotRect.Top, _plotRect.Bottom - pillH), pillW, pillH);
                using var pillBg = new SolidBrush(DarkPalette.PillActiveBg);
                using var pillBd = new Pen(DarkPalette.PillActiveBorder, 0.9f);
                using var pillFg = new SolidBrush(DarkPalette.PillActiveText);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, pillBg, pillRect, DarkPalette.Sf(4f, dpi));
                DarkPalette.DrawRoundedRect(g, pillBd, pillRect, DarkPalette.Sf(4f, dpi));
                g.DrawString(valLabel, vFont, pillFg, pillRect, sfC);
            }

            float haloR = DarkPalette.Sf(7.5f, dpi);
            using var halo = new SolidBrush(DarkPalette.WithAlpha(lineColor, 55));
            g.FillEllipse(halo, p.X - haloR, p.Y - haloR, haloR * 2f, haloR * 2f);

            float dotR = DarkPalette.Sf(4f, dpi);
            using var inner = new SolidBrush(DarkPalette.Surface);
            using var ring = new Pen(lineColor, DarkPalette.Sf(2.2f, dpi));
            g.FillEllipse(inner, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
            g.DrawEllipse(ring, p.X - dotR, p.Y - dotR, dotR * 2f, dotR * 2f);
        }

        private void PaintDailyStackedBars(Graphics g, IReadOnlyList<DailyBucketSummary> days, double scaleMax, float stepX, int dpi)
        {
            float barPad = Math.Max(1.8f, stepX * 0.16f);
            float barW = Math.Clamp(stepX - barPad * 2f, DarkPalette.Sf(4.5f, dpi), DarkPalette.Sf(28f, dpi));
            float drawH = _plotRect.Height - DarkPalette.Sf(4f, dpi);
            float rad = DarkPalette.Sf(2.2f, dpi);

            for (int i = 0; i < days.Count; i++)
            {
                var item = days[i];
                float x = _plotRect.X + i * stepX + (stepX - barW) * 0.5f;
                if (i == _hoveredSlot)
                {
                    using var hovCol = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 20 : 26));
                    g.FillRectangle(hovCol, _plotRect.X + i * stepX, _plotRect.Top, stepX, _plotRect.Height);
                }

                if (item.TotalTokens <= 0)
                {
                    using var zeroB = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 50 : 38));
                    DarkPalette.FillRoundedRect(g, zeroB, new RectangleF(x, _plotRect.Bottom - DarkPalette.Sf(2.2f, dpi), barW, DarkPalette.Sf(2.2f, dpi)), 1f);
                    continue;
                }

                PaintSingleStackedColumn(g, x, barW, drawH, rad, scaleMax, item.AntigravityTokens, item.CodexTokens, item.DshTokens, item.ClaudeCodeTokens, dpi);
            }
        }

        private void PaintStackedSourceBars(Graphics g, IReadOnlyList<HourlyBucketSummary> hours, double scaleMax, float stepX, int dpi)
        {
            float barPad = Math.Max(2f, stepX * 0.16f);
            float barW = Math.Max(DarkPalette.Sf(5f, dpi), stepX - barPad * 2f);
            float drawH = _plotRect.Height - DarkPalette.Sf(4f, dpi);
            float rad = DarkPalette.Sf(2.2f, dpi);

            for (int h = 0, count = VisibleHours(hours); h < count; h++)
            {
                var item = hours[h];
                float x = _plotRect.X + h * stepX + (stepX - barW) * 0.5f;

                if (h == _hoveredSlot)
                {
                    using var hovCol = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 20 : 26));
                    g.FillRectangle(hovCol, _plotRect.X + h * stepX, _plotRect.Top, stepX, _plotRect.Height);
                }

                if (item.TotalTokens <= 0)
                {
                    using var zeroB = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 50 : 38));
                    DarkPalette.FillRoundedRect(g, zeroB, new RectangleF(x, _plotRect.Bottom - DarkPalette.Sf(2.2f, dpi), barW, DarkPalette.Sf(2.2f, dpi)), 1f);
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
            (Color Color, long Val)[] parts =
            [
                (DarkPalette.ToolAntigravity, agyTokens),
                (DarkPalette.ToolCodex, cdxTokens),
                (DarkPalette.ToolDsh, dshTokens),
                (DarkPalette.ToolClaudeCode, claudeTokens)
            ];

            var active = parts.Where(p => p.Val > 0).ToArray();
            if (active.Length == 0)
            {
                return;
            }

            float segGap = active.Length > 1 ? DarkPalette.Sf(1.1f, dpi) : 0f;
            var heights = new float[active.Length];
            float sumH = segGap * (active.Length - 1);
            for (int i = 0; i < active.Length; i++)
            {
                heights[i] = Math.Max(minVis, (float)(active[i].Val / scaleMax) * drawH);
                sumH += heights[i];
            }

            if (sumH > drawH && sumH > 0f)
            {
                float usable = Math.Max(1f, drawH - segGap * (active.Length - 1));
                float rawSum = heights.Sum();
                float sc = usable / Math.Max(1f, rawSum);
                for (int i = 0; i < heights.Length; i++)
                {
                    heights[i] *= sc;
                }
            }

            float curBottom = _plotRect.Bottom;
            for (int i = 0; i < active.Length; i++)
            {
                float h = heights[i];
                if (h <= 0.5f) continue;
                var r = new RectangleF(x, curBottom - h, barW, h);
                using var b = new SolidBrush(active[i].Color);
                float segRad = i == active.Length - 1 ? rad : Math.Min(rad * 0.65f, h * 0.35f);
                DarkPalette.FillRoundedRect(g, b, r, segRad);
                curBottom -= h + segGap;
            }
        }

        private void PaintChartFooter(
            Graphics g,
            RectangleF card,
            float padX,
            float footerY,
            float footerH,
            int dpi)
        {
            using var font = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi, FontStyle.Regular);
            using var boldFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(600, dpi) ? 13 : 12, dpi, FontStyle.Bold);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float curX = padX;
            _windowInfoRect = RectangleF.Empty;
            if (_snapshot is not { TotalTokens: > 0 }) return;

            // 右侧峰值时段 / 峰值日（严格使用完整未截断 RangeDailySeries 计算的真实区间峰值，若落在图外明确区分）
            string peakPrefix;
            string peakValue;
            if (_isMultiDayMode && _dailySeries.Count > 0)
            {
                string FormatPeakDate(DailyBucketSummary b, bool includeYear)
                {
                    if (b.DateKey.Length >= 10)
                    {
                        return includeYear ? b.DateKey[2..] : b.DateKey[5..];
                    }

                    return b.DateKey;
                }

                if (_rangePeakDay is { TotalTokens: > 0 } rangePeak)
                {
                    int winLastYear = _dailySeries[^1].DateYmd / 10000;
                    int peakYear = rangePeak.DateYmd / 10000;
                    bool showRangeYear = _crossYearDailySeries || peakYear != winLastYear;
                    string rangeDateDisp = FormatPeakDate(rangePeak, showRangeYear);
                    string rangeTokDisp = TokenAggregatorService.FormatTokens(rangePeak.TotalTokens, _unitMode);

                    if (_rangePeakOutsideWindow)
                    {
                        peakPrefix = "区间峰值(图外): ";
                        string baseVal = $"{rangeDateDisp} ({rangeTokDisp})";
                        if (_visiblePeakDay is { TotalTokens: > 0 } visPeak)
                        {
                            string visDateDisp = FormatPeakDate(visPeak, _crossYearDailySeries);
                            string visTokDisp = TokenAggregatorService.FormatTokens(visPeak.TotalTokens, _unitMode);
                            string combinedVal = $"{baseVal} · 图内 {visDateDisp} ({visTokDisp})";
                            float availRightW = card.Right - padX - curX - DarkPalette.Sf(10f, dpi);
                            float neededW = g.MeasureString(peakPrefix, font, 160, StringFormat.GenericTypographic).Width
                                + g.MeasureString(combinedVal, boldFont, 340, StringFormat.GenericTypographic).Width
                                + DarkPalette.Sf(12f, dpi);
                            peakValue = neededW <= availRightW ? combinedVal : baseVal;
                        }
                        else
                        {
                            peakValue = baseVal;
                        }
                    }
                    else
                    {
                        peakPrefix = "区间峰值日: ";
                        peakValue = $"{rangeDateDisp} ({rangeTokDisp})";
                    }
                }
                else
                {
                    peakPrefix = "区间峰值日: ";
                    peakValue = "--";
                }
            }
            else
            {
                int peak = _snapshot?.Analytics?.PeakHour ?? -1;
                peakPrefix = "峰值时段: ";
                peakValue = peak >= 0 ? $"{peak:D2}:00 - {(peak + 1) % 24:D2}:00" : "--";
            }

            string peakText = peakPrefix.Replace(": ", "  ") + peakValue;
            float peakWidth = g.MeasureString(peakText, font, int.MaxValue, sfL).Width + DarkPalette.Sf(5, dpi);
            g.DrawString(peakText, font, secBrush, new RectangleF(curX, footerY, peakWidth, footerH), sfL);

            var a = _snapshot?.Analytics;
            long scopeTotal = _snapshot?.TotalTokens ?? 0L;
            long rawWin5h = a?.Rolling5HourTotalTokens ?? 0L;
            long win5h = scopeTotal > 0 ? Math.Min(rawWin5h, scopeTotal) : 0L;
            double rawWinPct = (scopeTotal > 0 && win5h > 0)
                ? Math.Clamp((double)win5h / scopeTotal, 0.0, 1.0)
                : 0.0;
            string pctText = OverviewFormatHelper.FormatShare(rawWinPct);
            string win = $"{OverviewFormatHelper.FormatDisplayTokens(win5h, _unitMode)} · {pctText}";
            string label = $"近 5 个整点时段  {win}";
            float room = card.Right - padX - curX - peakWidth;
            if (g.MeasureString(label, font, int.MaxValue, sfR).Width > room) label = $"近 5 小时  {win}";
            if (g.MeasureString(label, font, int.MaxValue, sfR).Width <= room)
            {
                _windowInfoRect = new RectangleF(curX + peakWidth, footerY, room, footerH);
                g.DrawString(label, font, secBrush, _windowInfoRect, sfR);
            }
            long unknown = a?.UnknownHourTokens ?? 0;
            if (!_isMultiDayMode && unknown > 0)
            {
                string note = $"含日汇总 {TokenAggregatorService.FormatTokens(unknown, _unitMode)}";
                float spare = room - g.MeasureString(label, font, int.MaxValue, sfR).Width;
                if (spare > g.MeasureString(note, font, int.MaxValue, sfL).Width + DarkPalette.Sf(10, dpi))
                    g.DrawString(note, font, mutBrush, new RectangleF(curX + peakWidth, footerY, spare, footerH), sfL);
            }
        }

        private string BuildDayTipText(DailyBucketSummary dData)
        {
            string title = dData.DateKey + (_chartMode == TrendChartMode.StackedBySource ? " · 四来源分布" : "");
            if (_chartMode == TrendChartMode.HourlyLine)
            {
                string costStr = dData.EstimatedCostUsd is > 0.0 and < 0.01
                    ? $"< $0.01（{OverviewFormatHelper.FormatPreciseUsd(dData.EstimatedCostUsd)}）"
                    : OverviewFormatHelper.FormatDisplayUsd(dData.EstimatedCostUsd);
                string savedStr = OverviewFormatHelper.FormatDisplayUsd(dData.CacheSavedUsd);
                return $"{title}\n"
                    + $"总计：{OverviewFormatHelper.FormatDisplayTokens(dData.TotalTokens, _unitMode)}（{dData.Calls:N0} 次）\n"
                    + $"缓存：{OverviewFormatHelper.FormatDisplayTokens(dData.CacheReadTokens, _unitMode)}（{TokenAggregatorService.FormatPercent(dData.CacheHitRate)}）\n"
                    + $"预估费用：{costStr} · 缓存已省 {savedStr}";
            }

            return $"{title}\n"
                + $"总计：{OverviewFormatHelper.FormatDisplayTokens(dData.TotalTokens, _unitMode)}（{dData.Calls:N0} 次）\n"
                + $"Antigravity：{OverviewFormatHelper.FormatDisplayTokens(dData.AntigravityTokens, _unitMode)}\n"
                + $"Codex：{OverviewFormatHelper.FormatDisplayTokens(dData.CodexTokens, _unitMode)}\n"
                + $"dsh：{OverviewFormatHelper.FormatDisplayTokens(dData.DshTokens, _unitMode)}\n"
                + $"Claude Code：{OverviewFormatHelper.FormatDisplayTokens(dData.ClaudeCodeTokens, _unitMode)}";
        }

        private string BuildHourTipText(HourlyBucketSummary hData)
        {
            string title = $"{hData.Hour:D2}:00 - {hData.Hour:D2}:59" + (_chartMode == TrendChartMode.StackedBySource ? " · 四来源分布" : "");
            if (_chartMode == TrendChartMode.HourlyLine)
            {
                return $"{title}\n"
                    + $"总计：{OverviewFormatHelper.FormatDisplayTokens(hData.TotalTokens, _unitMode)}（{hData.Calls:N0} 次）\n"
                    + $"缓存：{OverviewFormatHelper.FormatDisplayTokens(hData.CacheReadTokens, _unitMode)}（{TokenAggregatorService.FormatPercent(hData.CacheHitRate)}）\n"
                    + $"新输入：{OverviewFormatHelper.FormatDisplayTokens(hData.UncachedInputTokens, _unitMode)}\n"
                    + $"输出：{OverviewFormatHelper.FormatDisplayTokens(hData.OutputTokens, _unitMode)}";
            }

            return $"{title}\n"
                + $"总计：{OverviewFormatHelper.FormatDisplayTokens(hData.TotalTokens, _unitMode)}（{hData.Calls:N0} 次）\n"
                + $"Antigravity：{OverviewFormatHelper.FormatDisplayTokens(hData.AntigravityTokens, _unitMode)}\n"
                + $"Codex：{OverviewFormatHelper.FormatDisplayTokens(hData.CodexTokens, _unitMode)}\n"
                + $"dsh：{OverviewFormatHelper.FormatDisplayTokens(hData.DshTokens, _unitMode)}\n"
                + $"Claude Code：{OverviewFormatHelper.FormatDisplayTokens(hData.ClaudeCodeTokens, _unitMode)}";
        }
    }

    // ==================== 右侧：工具占比条形图、预算和缓存状态 ====================

    private sealed class SourceQuotaCard : Control
    {
        private int PromptCacheTtlSeconds => Math.Max(1, _snapshot?.CacheTtlSeconds ?? 300);

        private readonly ThemedToolTip _toolTip;
        private readonly System.Windows.Forms.Timer _ttlTimer;
        private TokenSnapshot? _snapshot;
        private double _dailyBudgetUsd = 30.0;
        private bool _hovered;
        private bool _budgetHovered;
        private int _hoveredLegendIndex = -1;
        private string _lastHoverZone = string.Empty;

        private readonly List<(ToolSource Tool, string Label, RectangleF Rect)> _legendHits = [];
        private RectangleF _ttlHitRect = RectangleF.Empty;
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

        public void UpdateData(TokenSnapshot? snap, double dailyBudgetUsd)
        {
            _snapshot = snap;
            _dailyBudgetUsd = dailyBudgetUsd > 0 ? dailyBudgetUsd : 30.0;
            _lastHoverZone = string.Empty;
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = DarkPalette.WindowBg;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool overBudget = !_budgetHitRect.IsEmpty && _budgetHitRect.Contains(e.Location);
            bool overTtl = !overBudget && !_ttlHitRect.IsEmpty && _ttlHitRect.Contains(e.Location);

            int nextLegend = -1;
            if (!overBudget && !overTtl)
            {
                for (int i = 0; i < _legendHits.Count; i++)
                {
                    if (_legendHits[i].Rect.Contains(e.Location))
                    {
                        nextLegend = i;
                        break;
                    }
                }
            }

            if (overBudget != _budgetHovered || nextLegend != _hoveredLegendIndex)
            {
                _budgetHovered = overBudget;
                _hoveredLegendIndex = nextLegend;
                Cursor = overBudget ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            string zone = overBudget ? "budget"
                : overTtl ? "ttl"
                : nextLegend >= 0 ? $"leg:{_legendHits[nextLegend].Tool}"
                : string.Empty;

            if (!string.Equals(zone, _lastHoverZone, StringComparison.Ordinal))
            {
                _lastHoverZone = zone;
                _toolTip.SetToolTip(this, BuildHoverTip(zone));
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            _budgetHovered = false;
            _hoveredLegendIndex = -1;
            _lastHoverZone = string.Empty;
            Cursor = Cursors.Default;
            _toolTip.SetToolTip(this, string.Empty);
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

        private string BuildHoverTip(string zone)
        {
            if (string.IsNullOrEmpty(zone))
            {
                return string.Empty;
            }

            if (zone == "budget")
            {
                int days = Math.Max(1, _snapshot?.BudgetDays ?? 1);
                double rangeBudget = _dailyBudgetUsd * days;
                double est = _snapshot?.EstimatedCostUsd ?? 0.0;
                double pct = rangeBudget > 0 ? est / rangeBudget * 100.0 : 0.0;
                return $"预估费用进度：{OverviewFormatHelper.FormatPreciseUsd(est)} / {ModelPricingService.FormatUsd(rangeBudget)}（{OverviewFormatHelper.FormatShare(pct / 100)}）\n"
                    + $"日预算上限：{ModelPricingService.FormatUsd(_dailyBudgetUsd)} × {days} 个自然日\n"
                    + "点击修改每日预算上限";
            }

            if (zone == "ttl")
            {
                int ttlSec = PromptCacheTtlSeconds;
                var a = _snapshot?.Analytics;
                int remain = ComputeCacheTtlRemainingSeconds(a?.LastActivityAt);
                string modelDesc = string.IsNullOrWhiteSpace(a?.LastActivityModelName) ? "默认模型配置" : a.LastActivityModelName!;
                string actDesc = a?.LastActivityAt is { } at ? at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "暂无活跃记录";
                string remainDesc = remain > 0 ? $"约剩 {remain / 60:D2}:{remain % 60:D2}" : (a?.LastActivityAt is not null ? "预计已过期" : "暂无活跃");
                return $"Prompt Cache 倒计时：{remainDesc}\n"
                    + $"配置 TTL：{OverviewFormatHelper.FormatCacheTtlDuration(ttlSec)}（最近活跃：{modelDesc} @ {actDesc}）\n"
                    + "按模型配置的缓存时间估算，不能保证服务器缓存仍在";
            }

            if (zone.StartsWith("leg:", StringComparison.Ordinal) && Enum.TryParse<ToolSource>(zone[4..], out var tool))
            {
                ToolSummary? ts = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == tool);
                long total = _snapshot?.TotalTokens ?? 0L;
                long val = ts?.TotalTokens ?? 0L;
                double pct = total > 0 ? val * 100.0 / total : 0.0;
                string cost = OverviewFormatHelper.FormatPreciseUsd(ts?.EstimatedCostUsd ?? 0.0);
                return $"{DataSourcePaths.GetToolDisplayName(tool)}（占比 {OverviewFormatHelper.FormatShare(pct / 100.0)}）\n"
                    + $"总消耗：{val:N0} tokens（{(ts?.Calls ?? 0):N0} 次调用）\n"
                    + $"预估费用：{cost} · 缓存命中率 {TokenAggregatorService.FormatPercent(ts?.CacheHitRate ?? 0.0)}";
            }

            return string.Empty;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _hovered);

            float padX = DarkPalette.Sf(14f, dpi);
            float topY = card.Y + DarkPalette.Sf(Height < DarkPalette.S(270, dpi) ? 11 : 15, dpi);

            using (var titleFont = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var mutFont = DarkPalette.CreateUiPixelFont(Width >= DarkPalette.S(312, dpi) ? 13 : 12, dpi, FontStyle.Regular))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                string monitorTag = _snapshot?.ToolFilter is ToolSource tf
                    ? $"已筛选 · {DarkPalette.GetToolDisplayName(tf)}"
                    : "按 Token 计";
                float monitorW = Math.Min(card.Width * 0.64f, g.MeasureString(monitorTag, mutFont, 220, StringFormat.GenericTypographic).Width + DarkPalette.Sf(6f, dpi));
                g.DrawString("工具占比", titleFont, titleBrush, new RectangleF(padX, topY, Math.Max(80f, card.Width - padX * 2f - monitorW - DarkPalette.Sf(6f, dpi)), DarkPalette.Sf(19f, dpi)), sfL);
                g.DrawString(monitorTag, mutFont, mutBrush, new RectangleF(card.Right - padX - monitorW, topY, monitorW, DarkPalette.Sf(19f, dpi)), sfR);
            }

            long agyVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
            long cdxVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
            long dshVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
            long claudeVal = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.ClaudeCode)?.TotalTokens ?? 0;

            var slices = OverviewFormatHelper.ToolSlices(agyVal, cdxVal, dshVal, claudeVal);
            long total = slices.Sum(x => x.Val);
            float S(float v) => DarkPalette.Sf(v, dpi);
            float barAreaW = card.Width - padX * 2;
            float listTop = topY * 2 + S(16);
            bool singleSource = total > 0 && slices[0].Val == total;
            float infoHeight = S(78) + Math.Max(0, (card.Height - S(236)) * .22f);
            if (singleSource)
                infoHeight = Math.Max(infoHeight, Math.Min(S(144) + Math.Max(0, card.Height - S(320)) * .30f, card.Height - listTop - S(100)));
            float divY = card.Bottom - infoHeight;
            float rowHeight = (divY - listTop - S(3)) / slices.Length;
            using var label = DarkPalette.CreateUiPixelFont(Width >= S(312) ? 13 : 12, dpi);
            using var bold = DarkPalette.CreateUiPixelFont(Width >= S(312) ? 13 : 12, dpi, FontStyle.Bold);
            using var text = new SolidBrush(DarkPalette.TextPrimary);
            using var dim = new SolidBrush(DarkPalette.TextSecondary);
            using var left = new StringFormat(StringFormat.GenericTypographic)
                { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var right = new StringFormat(left) { Alignment = StringAlignment.Far };
            using var track = new SolidBrush(DarkPalette.TrackBg);
            _legendHits.Clear();
            if (total == 0)
            {
                g.DrawString("暂无工具用量记录", label, dim, new RectangleF(padX, listTop, barAreaW, divY - listTop), left);
            }
            else if (singleSource)
            {
                // 单来源时聚焦当前工具。其余工具共用一行，仍可单独悬停查看原有明细。
                var one = slices[0];
                float areaH = divY - listTop;
                bool filtered = _snapshot?.ToolFilter.HasValue == true;
                float compactH = Math.Min(S(36) + Math.Max(0, card.Height - S(320)) * .075f, areaH * .30f);
                var focus = new RectangleF(padX, listTop, barAreaW, areaH - compactH);
                _legendHits.Add((one.Tool, one.Label, focus));
                if (_hoveredLegendIndex == 0)
                {
                    using var tint = new SolidBrush(DarkPalette.WithAlpha(one.Color, 22));
                    DarkPalette.FillRoundedRect(g, tint, RectangleF.Inflate(focus, S(4), 0), S(6));
                }
                using var dot = new SolidBrush(one.Color);
                using var nameFont = DarkPalette.CreateUiPixelFont(Height >= S(374) ? 18 : 15, dpi, FontStyle.Bold);
                using var shareFont = DarkPalette.CreateUiPixelFont(Height >= S(374) ? 24 : 19, dpi, FontStyle.Bold);
                bool showDetail = focus.Height >= S(114);
                float cy = focus.Y + focus.Height * (showDetail ? .32f : .40f);
                g.FillEllipse(dot, padX, cy - S(4), S(8), S(8));
                var words = new RectangleF(padX + S(15), cy - S(15), barAreaW - S(15), S(30));
                g.DrawString(one.Label, nameFont, text, words, left);
                g.DrawString("100%", shareFont, text, words, right);
                var meterRect = new RectangleF(padX, Math.Min(cy + S(22), focus.Bottom - S(10)), barAreaW, S(Height >= S(374) ? 8 : 6));
                DarkPalette.FillRoundedRect(g, dot, meterRect, S(3));
                if (filtered || showDetail)
                {
                    var item = _snapshot?.ByTool.FirstOrDefault(t => t.Tool == one.Tool);
                    string summary = $"{item?.Calls ?? 0:N0} 次调用  ·  {one.Val:N0} Token";
                    var details = showDetail
                        ? new RectangleF(padX, meterRect.Bottom + S(8), barAreaW, S(26))
                        : new RectangleF(padX, focus.Bottom, barAreaW, compactH);
                    if (g.MeasureString(summary, label, int.MaxValue, left).Width <= details.Width)
                        g.DrawString(summary, label, dim, details, left);
                    else
                    {
                        using var compact = DarkPalette.CreateUiPixelFont(12, dpi);
                        g.DrawString(summary, compact, dim, details, left);
                    }
                }
                if (!filtered)
                {
                    // 次要行保留三个独立的悬停区域。分隔点避免相邻的英文名称连在一起。
                    var line = new RectangleF(padX, focus.Bottom, barAreaW, compactH);
                    using var small = DarkPalette.CreateUiPixelFont(11, dpi);
                    float NamesWidth(Font f) => slices.Skip(1).Sum(t => g.MeasureString(t.Label, f, int.MaxValue, left).Width);
                    var font = NamesWidth(label) + S(77) <= barAreaW ? label : small;
                    float prefix = g.MeasureString("无用量", font, int.MaxValue, left).Width + S(5);
                    float gap = (barAreaW - prefix - NamesWidth(font)) / 3;
                    float cursor = padX + prefix;
                    g.DrawString("无用量", font, dim, line, left);
                    using var separator = new SolidBrush(DarkPalette.TextMuted);
                    for (int i = 1; i < slices.Length; i++)
                    {
                        var item = slices[i];
                        float w = g.MeasureString(item.Label, font, int.MaxValue, left).Width + gap;
                        var hit = new RectangleF(cursor, line.Y, w, compactH);
                        _legendHits.Add((item.Tool, item.Label, hit));
                        if (i > 1 && gap > S(6))
                            g.FillEllipse(separator, cursor + gap / 2 - S(1), line.Y + line.Height / 2 - S(1), S(2), S(2));
                        g.DrawString(item.Label, font, i == _hoveredLegendIndex ? text : dim, hit, right);
                        cursor += w;
                    }
                }
            }
            else
            {
                for (int i = 0; i < slices.Length; i++)
                {
                    var item = slices[i];
                    double fraction = item.Val / (double)total;
                    var row = new RectangleF(padX, listTop + i * rowHeight, barAreaW, rowHeight);
                    _legendHits.Add((item.Tool, item.Label, row));
                    if (i == _hoveredLegendIndex)
                    {
                        using var tint = new SolidBrush(DarkPalette.WithAlpha(item.Color, 26));
                        DarkPalette.FillRoundedRect(g, tint, RectangleF.Inflate(row, S(5), 0), S(5));
                    }
                    g.DrawString(item.Label, label, text, row, left);
                    g.DrawString(OverviewFormatHelper.FormatShare(fraction), bold, text, row, right);
                    var bar = new RectangleF(row.Left + S(Width >= S(312) ? 94 : 86), row.Y + (rowHeight - S(6)) / 2, Math.Max(1, barAreaW - S(Width >= S(312) ? 158 : 145)), S(6));
                    DarkPalette.FillRoundedRect(g, track, bar, S(3));
                    if (fraction > 0)
                    {
                        bar.Width = Math.Max(1, bar.Width * (float)fraction);
                        using var fill = new SolidBrush(item.Color);
                        DarkPalette.FillRoundedRect(g, fill, bar, Math.Min(bar.Width / 2, S(3)));
                    }
                }
            }
            using var rule = new Pen(DarkPalette.Border);
            g.DrawLine(rule, padX, divY, card.Right - padX, divY);
            float sectionGap = singleSource ? S(8) + Math.Max(0, infoHeight - S(100)) * .22f : 0;
        float curY = divY + (singleSource ? sectionGap : S(5));
            var a = _snapshot?.Analytics;

            // 2) 基于真实最后活跃时间与 CacheTtlSeconds 的 Prompt Cache 有效倒计时（明确标注估算）
            int ttlSec = PromptCacheTtlSeconds;
            int remainSec = ComputeCacheTtlRemainingSeconds(a?.LastActivityAt);
            _lastRenderedTtlSec = remainSec;
            string ttlRight = remainSec > 0
                ? $"{remainSec / 60:D2}:{remainSec % 60:D2}"
                : (a?.LastActivityAt is not null ? "预计已过期" : "暂无活跃");
            // 3) 预算进度（按自然日预算 dailyBudgetUsd * BudgetDays 计算）
            int budgetDays = Math.Max(1, _snapshot?.BudgetDays ?? 1);
            double rangeBudget = _dailyBudgetUsd * budgetDays;
            double estCost = _snapshot?.EstimatedCostUsd ?? 0.0;
            double rawBudgetPct = rangeBudget > 0 ? estCost / rangeBudget : 0.0;
            bool overBudget = rawBudgetPct > 1.0;
            float budgetRatio = (float)Math.Clamp(rawBudgetPct, 0.0, 1.0);
            string budgetLabel = budgetDays == 1 ? "日预算" : $"{budgetDays} 天预算";
            string costDisp = OverviewFormatHelper.FormatDisplayUsd(estCost);
            string amounts = $"{costDisp} / {ModelPricingService.FormatUsd(rangeBudget)}";
            string percent = rawBudgetPct switch
            {
                > 0 and <= .005 => "<1%",
                >= .995 and < 1 => "<100%",
                > 1 and <= 1.005 => ">100%",
                _ => $"{Math.Round(rawBudgetPct * 100)}%"
            };
            string budgetRight = $"{amounts} ({percent})";
            _budgetHitRect = new RectangleF(padX, curY, barAreaW, S(38));
            if (_budgetHovered)
            {
                using var hb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 16 : 24));
                DarkPalette.FillRoundedRect(g, hb, _budgetHitRect, DarkPalette.Sf(6f, dpi));
            }
            var titleRow = new RectangleF(padX, curY, barAreaW, S(24));
            using var budgetInk = new SolidBrush(overBudget ? DarkPalette.DangerRed : DarkPalette.TextPrimary);
            // 金额很长时给标题保留独立空间。悬停仍可查看完整金额、天数和百分比。
            float TextWidth(string value) => g.MeasureString(value, label, int.MaxValue, left).Width;
            if (TextWidth(budgetRight) + TextWidth(budgetLabel) + S(18) > barAreaW)
                budgetLabel = "预算";
            float labelW = TextWidth(budgetLabel);
            var amountRow = RectangleF.FromLTRB(padX + labelW + S(8), titleRow.Top, titleRow.Right, titleRow.Bottom);
            if (TextWidth(budgetRight) > amountRow.Width)
                budgetRight = TextWidth(amounts) <= amountRow.Width ? amounts : percent;
            float amountW = TextWidth(budgetRight);
            g.DrawString(budgetLabel, label, text, titleRow, left);
            float iconX = padX + labelW + S(6);
            if (iconX + S(14) < titleRow.Right - amountW)
            {
                using var pencil = new Pen(DarkPalette.TextSecondary, S(1.2f));
                float y = titleRow.Y + S(16);
                g.DrawPolygon(pencil, new PointF[] { new(iconX, y), new(iconX + S(1), y-S(3)),
                    new(iconX+S(7), y-S(9)), new(iconX+S(9), y-S(7)), new(iconX+S(3), y-S(1)) });
            }
            g.DrawString(budgetRight, label, budgetInk, amountRow, right);
            var meter = new RectangleF(padX, curY + S(27), barAreaW, S(6));
            DarkPalette.FillRoundedRect(g, track, meter, S(3));
            if (budgetRatio > 0)
            {
                meter.Width = Math.Max(1, meter.Width * budgetRatio);
                using var color = new SolidBrush(overBudget ? DarkPalette.DangerRed : DarkPalette.Accent);
                DarkPalette.FillRoundedRect(g, color, meter, Math.Min(meter.Width / 2, S(3)));
            }

            float cacheTop = _budgetHitRect.Bottom + (singleSource ? sectionGap : S(1));
            if (singleSource)
                g.DrawLine(rule, padX, cacheTop, card.Right - padX, cacheTop);
            _ttlHitRect = new RectangleF(padX, cacheTop, barAreaW, card.Bottom - cacheTop - S(3));
            string ttl = remainSec > 0 ? $"{ttlRight}  /  {OverviewFormatHelper.FormatCacheTtlDuration(ttlSec)}" : ttlRight;
            string cacheLabel = remainSec > 0 ? "缓存预计剩余" : "缓存";
            if (TextWidth(cacheLabel) + TextWidth(ttl) + S(12) > barAreaW)
                cacheLabel = "缓存";
            g.DrawString(cacheLabel, label, dim, _ttlHitRect, left);
            g.DrawString(ttl, remainSec > 0 ? bold : label, remainSec > 0 ? text : dim, _ttlHitRect, right);
        }

        private int ComputeCacheTtlRemainingSeconds(DateTimeOffset? lastActivityAt)
        {
            if (!lastActivityAt.HasValue)
            {
                return 0;
            }

            int ttlSec = PromptCacheTtlSeconds;
            double elapsed = (DateTimeOffset.Now - lastActivityAt.Value).TotalSeconds;
            if (elapsed < 0)
            {
                return ttlSec;
            }

            if (elapsed >= ttlSec)
            {
                return 0;
            }

            return (int)Math.Ceiling(ttlSec - elapsed);
        }

    }
}
