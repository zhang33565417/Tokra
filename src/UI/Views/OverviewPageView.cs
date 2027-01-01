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

/// <summary>
/// 总览、项目明细与战绩卡共用的界面格式化助手：
/// 统一金额微值精度（&lt; $0.01 与悬停高精度小数）、环比展示、费率来源与日期范围标题。
/// </summary>
internal static class OverviewFormatHelper
{
    public static string FormatDisplayTokens(long value, TokenUnitMode unitMode)
    {
        if (unitMode == TokenUnitMode.Chinese && Math.Abs(value) < 10_000)
        {
            return value.ToString("N0");
        }

        if (unitMode == TokenUnitMode.English && Math.Abs(value) < 1_000)
        {
            return value.ToString("N0");
        }

        return TokenAggregatorService.FormatTokens(value, unitMode);
    }

    // 仅用于界面展示。避免很小的非零分项四舍五入成 0%，或差一点就被显示成 100%。
    public static string FormatShare(double fraction)
    {
        if (fraction == 0) return "0%";
        if (fraction == 1) return "100%";
        if (fraction is > 0 and < .0005) return "<0.1%";
        if (fraction is >= .9995 and < 1) return ">99.9%";
        if (fraction is > 1 and <= 1.0005) return ">100%";
        return $"{fraction * 100:0.0}%";
    }

    // 图例和色带共用顺序。用量相同时，保留固定的工具顺序。
    public static (ToolSource Tool, string Label, long Val, Color Color)[] ToolSlices(
        long antigravity, long codex, long dsh, long claude)
    {
        return new (ToolSource Tool, long Val)[]
        {
            (ToolSource.Antigravity, antigravity), (ToolSource.Codex, codex),
            (ToolSource.Dsh, dsh), (ToolSource.ClaudeCode, claude)
        }.OrderByDescending(item => item.Val)
         .Select(item => (item.Tool, DarkPalette.GetToolDisplayName(item.Tool), item.Val, DarkPalette.GetToolColor(item.Tool)))
         .ToArray();
    }

    public static string FormatDisplayUsd(double usd)
    {
        if (double.IsNaN(usd) || double.IsInfinity(usd) || usd <= 0.0)
        {
            return "$0.00";
        }

        if (usd < 0.01)
        {
            return "< $0.01";
        }

        return ModelPricingService.FormatUsd(usd);
    }

    public static string FormatPreciseUsd(double usd)
    {
        if (double.IsNaN(usd) || double.IsInfinity(usd) || usd <= 0.0)
        {
            return "$0.00";
        }

        if (usd < 1e-9)
        {
            return "$" + usd.ToString("0.0e0", CultureInfo.InvariantCulture);
        }

        if (usd < 0.01)
        {
            // 动态定位第一个非零小数位，并至少保留 2 位有效数字，确保正微额绝不被截断成 $0.000000
            int firstNonZero = (int)Math.Ceiling(-Math.Log10(usd) - 1e-12);
            if (firstNonZero < 1)
            {
                firstNonZero = 1;
            }

            while (firstNonZero < 12 && Math.Pow(10.0, -firstNonZero) > usd)
            {
                firstNonZero++;
            }

            while (firstNonZero > 1 && Math.Pow(10.0, -(firstNonZero - 1)) <= usd)
            {
                firstNonZero--;
            }

            int decimals = Math.Max(4, firstNonZero + 1);
            return "$" + usd.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        if (usd < 1.0)
        {
            return "$" + usd.ToString("0.00##", CultureInfo.InvariantCulture);
        }

        return ModelPricingService.FormatUsd(usd);
    }

    public static string FormatSignedPercent(double changeRatio)
    {
        if (double.IsNaN(changeRatio) || double.IsInfinity(changeRatio))
        {
            return "0.0%";
        }

        double pct = changeRatio * 100.0;
        string sign = pct > 0.0 ? "+" : string.Empty;
        if (Math.Abs(pct) >= 1000.0)
        {
            return $"{sign}{pct.ToString("0", CultureInfo.InvariantCulture)}%";
        }

        return $"{sign}{pct.ToString("0.0", CultureInfo.InvariantCulture)}%";
    }

    public static string FormatSignedTokens(long delta, TokenUnitMode unitMode)
    {
        if (delta == 0)
        {
            return "0";
        }

        string sign = delta > 0 ? "+" : "-";
        return sign + FormatDisplayTokens(Math.Abs(delta), unitMode);
    }

    public static string FormatSignedUsd(double deltaUsd, bool precise = false)
    {
        if (double.IsNaN(deltaUsd) || double.IsInfinity(deltaUsd) || deltaUsd == 0.0 || (!precise && Math.Abs(deltaUsd) < 1e-12))
        {
            return "$0.00";
        }

        string sign = deltaUsd > 0 ? "+" : "-";
        double abs = Math.Abs(deltaUsd);
        if (precise)
        {
            return sign + FormatPreciseUsd(abs);
        }

        if (abs < 0.01)
        {
            return sign + "<$0.01";
        }

        return sign + ModelPricingService.FormatUsd(abs);
    }

    public static string FormatPriceSourceFull(PriceSource source) => source switch
    {
        PriceSource.Custom => "自定义",
        PriceSource.Family => "模型系列估价",
        PriceSource.Fallback => "默认估价",
        PriceSource.Free => "免费",
        PriceSource.Mixed => "混合",
        _ => "模型系列估价"
    };

    public static string FormatPriceSourceShort(PriceSource source) => source switch
    {
        PriceSource.Custom => "自定义",
        PriceSource.Family => "系列估价",
        PriceSource.Fallback => "默认估价",
        PriceSource.Free => "免费",
        PriceSource.Mixed => "混合",
        _ => "系列估价"
    };

    public static Color GetPriceSourceColor(PriceSource source) => source switch
    {
        PriceSource.Custom => DarkPalette.PillActiveText,
        PriceSource.Free => DarkPalette.CacheHigh,
        PriceSource.Fallback => DarkPalette.WarningAmber,
        PriceSource.Mixed => DarkPalette.WarningAmber,
        _ => DarkPalette.TextMuted
    };

    public static string ResolveComparisonPeriodLabel(
        TokenSnapshot? snap,
        PeriodComparison comparison,
        out bool isTodayPartial)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        int days = Math.Max(1, comparison.Current.To.DayNumber - comparison.Current.From.DayNumber + 1);
        isTodayPartial = snap?.Range == TimeRangePreset.Today
            || (days == 1 && comparison.Current.From == today && comparison.Current.To == today);

        if (isTodayPartial)
        {
            return "较昨日";
        }

        if (days == 1 && comparison.Current.From == today.AddDays(-1))
        {
            return "较前日";
        }

        if (days == 1)
        {
            return "较前一日";
        }

        return $"较前{days}天";
    }

    public static string ResolveRangeDisplayLabel(TokenSnapshot? snap, string? rangeDisplayLabel)
    {
        if (!string.IsNullOrWhiteSpace(rangeDisplayLabel))
        {
            return rangeDisplayLabel.Trim();
        }

        if (snap is null)
        {
            return "今日";
        }

        if (snap.Range == TimeRangePreset.Today)
        {
            return "今日";
        }

        if (snap.Range == TimeRangePreset.Last7Days)
        {
            return "近 7 天";
        }

        if (snap.Range == TimeRangePreset.Last30Days)
        {
            return "近 30 天";
        }

        if (snap.Range == TimeRangePreset.AllTime)
        {
            return "全部时间";
        }

        if (snap.From is { } from && snap.To is { } to)
        {
            int curYear = DateTime.Now.Year;
            if (from == to)
            {
                return from.Year == curYear
                    ? from.ToString("MM-dd", CultureInfo.InvariantCulture)
                    : from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if (from.Year != to.Year)
            {
                return $"{from.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)} - {to.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}";
            }

            if (from.Year != curYear)
            {
                return $"{from.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)} - {to.ToString("MM/dd", CultureInfo.InvariantCulture)}";
            }

            return $"{from.ToString("MM-dd", CultureInfo.InvariantCulture)} 至 {to.ToString("MM-dd", CultureInfo.InvariantCulture)}";
        }

        return "自定义范围";
    }

    public static string FormatCacheTtlDuration(int seconds)
    {
        if (seconds <= 0)
        {
            return "0 秒";
        }

        if (seconds % 3600 == 0)
        {
            return $"{seconds / 3600} 小时";
        }

        if (seconds >= 3600)
        {
            int h = seconds / 3600;
            int m = (seconds % 3600) / 60;
            return m > 0 ? $"{h} 小时 {m} 分钟" : $"{h} 小时";
        }

        if (seconds % 60 == 0)
        {
            return $"{seconds / 60} 分钟";
        }

        if (seconds > 60)
        {
            return $"{seconds / 60} 分 {seconds % 60} 秒";
        }

        return $"{seconds} 秒";
    }
}

/// <summary>
/// 总览页（Overview）垂直平滑滚动容器：
/// 依次排布状态引导卡 / 4 张 Bento KPI 卡 / 65%-35% 联动可视化区 / 底部可搜索可展开明细抽屉模型表，
/// 完整覆盖尚未加载、读取失败、无可用数据源、当前筛选范围无记录四态视图，
/// 并配备自绘极细滚动条，支持宽屏与 840px 窄屏无缝自适应。
/// </summary>
public sealed class OverviewPageView : Panel
{
    private enum OverviewVisualState
    {
        Normal,
        InitialLoading,
        LoadFailed,
        NoDataSources,
        EmptyRange
    }

    private readonly OverviewStateHeroCard _heroStateCard;
    private readonly OverviewRefreshErrorBanner _errorBanner;
    private readonly OverviewEmptyRangeBanner _emptyRangeBanner;
    private readonly OverviewKpiStrip _kpiStrip;
    private readonly OverviewChartsRow _chartsRow;
    private readonly ModelBreakdownCard _modelTableCard;
    private readonly SlimPageScrollBar _scrollBar;

    private OverviewVisualState _visualState = OverviewVisualState.InitialLoading;
    private bool _showErrorBanner;
    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;

    private bool IsHeroVisible => _visualState is OverviewVisualState.InitialLoading
        or OverviewVisualState.LoadFailed
        or OverviewVisualState.NoDataSources;

    private bool IsErrorBannerVisible => !IsHeroVisible && _showErrorBanner;
    private bool IsEmptyRangeBannerVisible => _visualState == OverviewVisualState.EmptyRange;
    private bool IsKpiVisible => !IsHeroVisible;
    private bool IsChartsVisible => !IsHeroVisible;
    private bool IsModelTableVisible => _visualState == OverviewVisualState.Normal;

    public event Action? BudgetEditRequested;
    public event Action<string>? CodexModelInspectRequested;
    public event Action? ExpandRangeRequested;
    public event Action? OpenDataSourcesRequested;
    public event Action? RescanRequested;

    public OverviewPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _heroStateCard = new OverviewStateHeroCard(sharedToolTip)
        {
            Visible = false
        };
        _heroStateCard.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();
        _heroStateCard.RescanRequested += () => RescanRequested?.Invoke();

        _errorBanner = new OverviewRefreshErrorBanner(sharedToolTip)
        {
            Visible = false
        };
        _errorBanner.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();
        _errorBanner.RescanRequested += () => RescanRequested?.Invoke();

        _emptyRangeBanner = new OverviewEmptyRangeBanner(sharedToolTip)
        {
            Visible = false
        };
        _emptyRangeBanner.ExpandRangeRequested += () => ExpandRangeRequested?.Invoke();
        _emptyRangeBanner.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();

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

        Controls.AddRange([
            _scrollBar,
            _heroStateCard,
            _errorBanner,
            _emptyRangeBanner,
            _kpiStrip,
            _chartsRow,
            _modelTableCard
        ]);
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

    public void UpdateData(
        TokenSnapshot? snapshot,
        TokenUnitMode unitMode,
        double dailyBudgetUsd,
        PeriodComparison? comparison = null,
        string? rangeDisplayLabel = null,
        bool isInitialLoading = false,
        string? refreshError = null)
    {
        _layoutSuspended = true;
        try
        {
            _visualState = DetermineVisualState(snapshot, isInitialLoading, refreshError);
            _showErrorBanner = snapshot is not null && !string.IsNullOrWhiteSpace(refreshError);

            bool fullHeroMode = IsHeroVisible;

            _heroStateCard.Visible = fullHeroMode;
            _errorBanner.Visible = IsErrorBannerVisible;
            _emptyRangeBanner.Visible = IsEmptyRangeBannerVisible;

            _kpiStrip.Visible = IsKpiVisible;
            _chartsRow.Visible = IsChartsVisible;
            _modelTableCard.Visible = IsModelTableVisible;

            if (fullHeroMode)
            {
                _heroStateCard.Configure(_visualState, snapshot, refreshError);
            }
            else
            {
                if (_showErrorBanner)
                {
                    _errorBanner.Configure(refreshError!);
                }

                if (_visualState == OverviewVisualState.EmptyRange && snapshot is not null)
                {
                    _emptyRangeBanner.Configure(snapshot, rangeDisplayLabel);
                }

                _kpiStrip.UpdateData(snapshot, unitMode, comparison, rangeDisplayLabel);
                _chartsRow.UpdateData(snapshot, unitMode, dailyBudgetUsd, rangeDisplayLabel);
                _modelTableCard.UpdateData(snapshot, unitMode);
            }
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    private static OverviewVisualState DetermineVisualState(
        TokenSnapshot? snapshot,
        bool isInitialLoading,
        string? refreshError)
    {
        if (snapshot is null)
        {
            if (isInitialLoading)
            {
                return OverviewVisualState.InitialLoading;
            }

            if (!string.IsNullOrWhiteSpace(refreshError))
            {
                return OverviewVisualState.LoadFailed;
            }

            return OverviewVisualState.InitialLoading;
        }

        if (snapshot.Diagnostics.Count > 0 && snapshot.Diagnostics.All(d => !d.Available))
        {
            return OverviewVisualState.NoDataSources;
        }

        if (snapshot.TotalTokens == 0)
        {
            return OverviewVisualState.EmptyRange;
        }

        return OverviewVisualState.Normal;
    }

    public void UpdateCodexHealth(CodexHealthStateSnapshot healthState)
    {
        _modelTableCard.UpdateCodexHealth(healthState);
        LayoutSections();
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
        _heroStateCard.ApplyTheme();
        _errorBanner.ApplyTheme();
        _emptyRangeBanner.ApplyTheme();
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
        if (!IsChartsVisible)
        {
            SetScrollOffset(0);
            return;
        }

        SetScrollOffset(_chartsRow.Top + _scrollOffset + _chartsRow.SourceTop);
    }

    public void ScrollToModelTableTop()
    {
        if (!IsModelTableVisible)
        {
            SetScrollOffset(0);
            return;
        }

        int tableDocTop = _modelTableCard.Top + _scrollOffset;
        SetScrollOffset(tableDocTop);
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

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            LayoutSections();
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
        int inset = AppCanvasPanel.ReadingInset(w, dpi);
        w -= 2 * inset;
        int gap = DarkPalette.S(12f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);

        if (IsHeroVisible)
        {
            int heroH = Math.Max(h, _heroStateCard.GetPreferredHeight(w, dpi));
            bool needHeroScroll = heroH > h;
            int heroContentW = needHeroScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;
            if (needHeroScroll)
            {
                heroH = Math.Max(h, _heroStateCard.GetPreferredHeight(heroContentW, dpi));
            }

            _contentHeight = heroH;
            int maxHeroScroll = Math.Max(0, _contentHeight - h);
            if (_scrollOffset > maxHeroScroll)
            {
                _scrollOffset = maxHeroScroll;
            }

            _scrollBar.Visible = needHeroScroll;
            if (needHeroScroll)
            {
                _scrollBar.Bounds = new Rectangle(inset + w - scrollW, 0, scrollW, h);
                _scrollBar.Configure(_contentHeight, h, _scrollOffset);
                _scrollBar.BringToFront();
            }

            _heroStateCard.Bounds = new Rectangle(inset, -_scrollOffset, heroContentW, heroH);
            return;
        }

        int MeasureSections(int availW, out int errH, out int emptyH, out int kpiH, out int chartsH, out int tableH)
        {
            errH = IsErrorBannerVisible ? _errorBanner.GetPreferredHeight(availW, dpi) : 0;
            emptyH = IsEmptyRangeBannerVisible ? _emptyRangeBanner.GetPreferredHeight(availW, dpi) : 0;
            kpiH = IsKpiVisible ? _kpiStrip.GetPreferredHeight(availW, dpi) : 0;
            chartsH = IsChartsVisible ? _chartsRow.GetPreferredHeight(availW, dpi) : 0;
            tableH = IsModelTableVisible ? _modelTableCard.GetPreferredHeight(availW, dpi) : 0;

            int sum = 0;
            int count = 0;
            void Add(int height)
            {
                if (height <= 0) return;
                if (count > 0) sum += gap;
                sum += height;
                count++;
            }

            Add(errH);
            Add(emptyH);
            Add(kpiH);
            Add(chartsH);
            Add(tableH);

            if (IsModelTableVisible && availW >= DarkPalette.S(920, dpi))
            {
                // 先给未筛选的模型列表留足位置，再分配余高，避免展开或搜索时图表跳动。
                int free = h - (sum - tableH + _modelTableCard.CollapsedListHeight(dpi)) - DarkPalette.S(12, dpi);
                if (free > 0)
                {
                    int metricsExtra = Math.Min(DarkPalette.S(28, dpi), free / 9);
                    int chartLimit = Math.Min(DarkPalette.S(524, dpi), (int)(availW * .39f));
                    int chartExtra = Math.Clamp((free - metricsExtra) * 9 / 10, 0, Math.Max(0, chartLimit - chartsH));
                    kpiH += metricsExtra;
                    chartsH += chartExtra;
                    sum += metricsExtra + chartExtra;
                }
            }
            return sum;
        }

        // 保留滚动条槽，展开明细或筛选后，指标、网格和搜索框不随滚动条移动。
        int contentW = Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi));
        int totalH = MeasureSections(contentW, out int errH, out int emptyH, out int kpiH, out int chartsH, out int tableH);
        bool needScroll = totalH > h;

        _contentHeight = totalH;
        int maxScroll = Math.Max(0, _contentHeight - h);
        if (_scrollOffset > maxScroll)
        {
            _scrollOffset = maxScroll;
        }

        _scrollBar.Visible = needScroll;
        if (needScroll)
        {
            _scrollBar.Bounds = new Rectangle(inset + w - scrollW, 0, scrollW, h);
            _scrollBar.Configure(_contentHeight, h, _scrollOffset);
            _scrollBar.BringToFront();
        }

        int y = -_scrollOffset;
        if (IsErrorBannerVisible)
        {
            _errorBanner.Bounds = new Rectangle(inset, y, contentW, errH);
            y += errH + gap;
        }

        if (IsEmptyRangeBannerVisible)
        {
            _emptyRangeBanner.Bounds = new Rectangle(inset, y, contentW, emptyH);
            y += emptyH + gap;
        }

        if (IsKpiVisible)
        {
            _kpiStrip.Bounds = new Rectangle(inset, y, contentW, kpiH);
            _kpiStrip.LayoutCards();
            y += kpiH + gap;
        }

        if (IsChartsVisible)
        {
            _chartsRow.Bounds = new Rectangle(inset, y, contentW, chartsH);
            _chartsRow.LayoutCards();
            y += chartsH + gap;
        }

        if (IsModelTableVisible)
        {
            _modelTableCard.Bounds = new Rectangle(inset, y, contentW, tableH);
        }
    }

    private void PositionChildrenOnly()
    {
        if (IsHeroVisible)
        {
            Span<(Control Child, int Top)> heroMove = [(_heroStateCard, -_scrollOffset)];
            ScrollPerformanceHelper.MoveChildrenAtomically(this, heroMove);
            return;
        }

        int dpi = DeviceDpi;
        int gap = DarkPalette.S(12f, dpi);
        int y = -_scrollOffset;

        var moves = new List<(Control Child, int Top)>(5);
        void Push(Control c, bool visible)
        {
            if (!visible) return;
            moves.Add((c, y));
            y += c.Height + gap;
        }

        Push(_errorBanner, IsErrorBannerVisible);
        Push(_emptyRangeBanner, IsEmptyRangeBannerVisible);
        Push(_kpiStrip, IsKpiVisible);
        Push(_chartsRow, IsChartsVisible);
        Push(_modelTableCard, IsModelTableVisible);

        if (moves.Count > 0)
        {
            ScrollPerformanceHelper.MoveChildrenAtomically(this, moves.ToArray());
        }
    }

    // ==================== 辅助：自绘高对比度行动按钮 ====================

    private readonly record struct ActionButtonVisual(
        string Id,
        string Label,
        bool IsPrimary,
        RectangleF Bounds);

    private static void PaintActionButton(
        Graphics g,
        ActionButtonVisual btn,
        bool hovered,
        bool pressed,
        int dpi)
    {
        float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
        Color fill;
        Color border;
        Color fg;

        if (btn.IsPrimary)
        {
            Color accent = DarkPalette.Accent;
            fill = pressed
                ? DarkPalette.Blend(Color.Black, accent, 0.16f)
                : hovered
                    ? DarkPalette.Blend(Color.White, accent, DarkPalette.Current.IsLight ? 0.10f : 0.14f)
                    : accent;
            border = DarkPalette.WithAlpha(fill, 240);
            fg = DarkPalette.TextOnFill(fill);
        }
        else
        {
            fill = pressed
                ? DarkPalette.SurfacePressed
                : hovered
                    ? DarkPalette.SubtleHover
                    : DarkPalette.SubtleBg;
            border = hovered ? DarkPalette.BorderHover : DarkPalette.Border;
            fg = hovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary;
        }

        using var bg = new SolidBrush(fill);
        using var pen = new Pen(border, 1f);
        using var font = DarkPalette.CreateUiPixelFont(11.3f, dpi, btn.IsPrimary ? FontStyle.Bold : FontStyle.Regular);
        using var textBrush = new SolidBrush(fg);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        DarkPalette.FillRoundedRect(g, bg, btn.Bounds, rad);
        DarkPalette.DrawRoundedRect(g, pen, btn.Bounds, rad);
        g.DrawString(btn.Label, font, textBrush, btn.Bounds, sf);
    }

    // ==================== 全幅四态状态卡（加载中 / 读取失败 / 无数据源） ====================

    private sealed class OverviewStateHeroCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private OverviewVisualState _state = OverviewVisualState.InitialLoading;
        private TokenSnapshot? _snapshot;
        private string? _errorMessage;

        private readonly List<ActionButtonVisual> _buttons = [];
        private string? _hoveredButtonId;
        private string? _pressedButtonId;

        public event Action? OpenDataSourcesRequested;
        public event Action? RescanRequested;

        public OverviewStateHeroCard(ThemedToolTip sharedToolTip)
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
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void Configure(OverviewVisualState state, TokenSnapshot? snapshot, string? errorMessage)
        {
            _state = state;
            _snapshot = snapshot;
            _errorMessage = errorMessage;
            _toolTip.SetToolTip(this, !string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : string.Empty);
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = DarkPalette.WindowBg;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            return _state switch
            {
                OverviewVisualState.InitialLoading => DarkPalette.S(410f, dpi),
                OverviewVisualState.NoDataSources => DarkPalette.S(392f, dpi),
                _ => DarkPalette.S(350f, dpi)
            };
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string? hit = HitTestButton(e.Location);
            Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
            if (!string.Equals(hit, _hoveredButtonId, StringComparison.Ordinal))
            {
                _hoveredButtonId = hit;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredButtonId is not null || _pressedButtonId is not null)
            {
                _hoveredButtonId = null;
                _pressedButtonId = null;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _pressedButtonId = HitTestButton(e.Location);
            if (_pressedButtonId is not null)
            {
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            string? clicked = _pressedButtonId;
            _pressedButtonId = null;
            Invalidate();

            if (clicked is not null && string.Equals(clicked, HitTestButton(e.Location), StringComparison.Ordinal))
            {
                if (clicked == "sources") OpenDataSourcesRequested?.Invoke();
                else if (clicked == "rescan") RescanRequested?.Invoke();
            }
        }

        private string? HitTestButton(Point pt)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Bounds.Contains(pt))
                {
                    return _buttons[i].Id;
                }
            }

            return null;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;
            _buttons.Clear();

            if (_state == OverviewVisualState.InitialLoading)
            {
                PaintInitialLoadingSkeleton(g, dpi);
                return;
            }

            float cardMaxW = Math.Min(Width - DarkPalette.Sf(8f, dpi), DarkPalette.Sf(640f, dpi));
            float cardH = _state == OverviewVisualState.NoDataSources
                ? DarkPalette.Sf(336f, dpi)
                : DarkPalette.Sf(294f, dpi);
            float cardX = (Width - cardMaxW) * 0.5f;
            float cardY = Math.Max(DarkPalette.Sf(14f, dpi), (Height - cardH) * 0.42f);
            var card = new RectangleF(cardX, cardY, Math.Max(260f, cardMaxW), cardH);

            DarkPalette.PaintBentoCard(g, card, dpi, hovered: false);

            float padX = DarkPalette.Sf(28f, dpi);
            float centerX = card.X + card.Width * 0.5f;
            float innerW = Math.Max(180f, card.Width - padX * 2f);

            // 顶部居中矢量插画徽章
            float iconR = DarkPalette.Sf(28f, dpi);
            var iconRect = new RectangleF(centerX - iconR, card.Y + DarkPalette.Sf(28f, dpi), iconR * 2f, iconR * 2f);
            if (_state == OverviewVisualState.LoadFailed)
            {
                PaintErrorHeroIcon(g, iconRect, dpi);
            }
            else
            {
                PaintNoSourcesHeroIcon(g, iconRect, dpi);
            }

            string title = _state == OverviewVisualState.LoadFailed
                ? "暂时无法显示用量"
                : "尚未检测到可用的 AI 工具数据源";

            string subtitle = _state == OverviewVisualState.LoadFailed
                ? "未找到可显示的历史记录，请检查数据源后重新扫描。"
                : "Tokra 纯本地离线读取 Antigravity、Codex、dsh 与 Claude Code 日志。当前默认路径均不可用，请设置自定义目录或重新扫描。";

            float curY = iconRect.Bottom + DarkPalette.Sf(16f, dpi);
            using (var tFont = DarkPalette.CreateUiPixelFont(15.5f, dpi, FontStyle.Bold))
            using (var tBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            {
                g.DrawString(title, tFont, tBrush, new RectangleF(card.X + padX, curY, innerW, DarkPalette.Sf(24f, dpi)), sfC);
            }
            curY += DarkPalette.Sf(28f, dpi);

            using (var sFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Regular))
            using (var sBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            {
                g.DrawString(subtitle, sFont, sBrush, new RectangleF(card.X + padX, curY, innerW, DarkPalette.Sf(38f, dpi)), sfC);
            }
            curY += DarkPalette.Sf(44f, dpi);

            // 中间信息区：错误详情框 或 4 工具路径诊断胶囊
            if (_state == OverviewVisualState.LoadFailed)
            {
                var errBox = new RectangleF(card.X + padX, curY, innerW, DarkPalette.Sf(54f, dpi));
                using var errBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.DangerRed, DarkPalette.Current.IsLight ? 12 : 14));
                using var errBd = new Pen(DarkPalette.WithAlpha(DarkPalette.DangerRed, DarkPalette.Current.IsLight ? 95 : 110), 1f);
                DarkPalette.FillRoundedRect(g, errBg, errBox, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                DarkPalette.DrawRoundedRect(g, errBd, errBox, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));

                string detail = string.IsNullOrWhiteSpace(_errorMessage) ? "未知读取异常" : _errorMessage.Trim();
                using var eFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
                using var eBrush = new SolidBrush(DarkPalette.TextPrimary);
                using var sfE = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
                g.DrawString(detail, eFont, eBrush, RectangleF.Inflate(errBox, -DarkPalette.Sf(12f, dpi), -DarkPalette.Sf(6f, dpi)), sfE);
                curY = errBox.Bottom + DarkPalette.Sf(20f, dpi);
            }
            else
            {
                PaintSourceChipsGrid(g, new RectangleF(card.X + padX, curY, innerW, DarkPalette.Sf(78f, dpi)), dpi);
                curY += DarkPalette.Sf(96f, dpi);
            }

            // 底部双行动按钮
            float btnH = DarkPalette.Sf(34f, dpi);
            float btnGap = DarkPalette.Sf(12f, dpi);
            string primaryLabel = _state == OverviewVisualState.LoadFailed ? "查看数据源" : "设置数据源";
            float btn1W = DarkPalette.Sf(124f, dpi);
            float btn2W = DarkPalette.Sf(112f, dpi);
            float totalBtnW = btn1W + btnGap + btn2W;
            float bx = centerX - totalBtnW * 0.5f;
            float by = Math.Min(card.Bottom - btnH - DarkPalette.Sf(22f, dpi), curY);

            var primaryBtn = new ActionButtonVisual("sources", primaryLabel, true, new RectangleF(bx, by, btn1W, btnH));
            var secondaryBtn = new ActionButtonVisual("rescan", "重新扫描", false, new RectangleF(bx + btn1W + btnGap, by, btn2W, btnH));
            _buttons.Add(primaryBtn);
            _buttons.Add(secondaryBtn);

            PaintActionButton(g, primaryBtn, _hoveredButtonId == primaryBtn.Id, _pressedButtonId == primaryBtn.Id, dpi);
            PaintActionButton(g, secondaryBtn, _hoveredButtonId == secondaryBtn.Id, _pressedButtonId == secondaryBtn.Id, dpi);
        }

        private void PaintInitialLoadingSkeleton(Graphics g, int dpi)
        {
            int gap = DarkPalette.S(12f, dpi);
            int columns = OverviewKpiStrip.Columns(Width, dpi);
            int kpiH = OverviewKpiStrip.RowHeight(Width, dpi);
            Color skelFill = DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 28 : 26);
            Color skelStrong = DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 42 : 40);

            void DrawSkeletonKpi(RectangleF r)
            {
                float px = DarkPalette.Sf(16f, dpi);
                using var b1 = new SolidBrush(skelFill);
                using var b2 = new SolidBrush(skelStrong);
                DarkPalette.FillRoundedRect(g, b1, new RectangleF(r.X + px, r.Y + DarkPalette.Sf(16f, dpi), r.Width * 0.36f, DarkPalette.Sf(12f, dpi)), DarkPalette.Sf(4f, dpi));
                DarkPalette.FillRoundedRect(g, b2, new RectangleF(r.X + px, r.Y + DarkPalette.Sf(42f, dpi), r.Width * 0.52f, DarkPalette.Sf(26f, dpi)), DarkPalette.Sf(6f, dpi));
                DarkPalette.FillRoundedRect(g, b1, new RectangleF(r.X + px, r.Y + DarkPalette.Sf(78f, dpi), r.Width * 0.44f, DarkPalette.Sf(11f, dpi)), DarkPalette.Sf(4f, dpi));
            }

            int topBlockH = kpiH * (4 / columns);
            DarkPalette.PaintBentoCard(g, new RectangleF(.5f, .5f, Width - 1, topBlockH - 1), dpi);
            for (int i = 0; i < 4; i++)
            {
                DrawSkeletonKpi(new RectangleF(i % columns * Width / columns, i / columns * kpiH,
                    Width / columns, kpiH));
            }

            // 下方居中精致等待提示卡
            float cardY = topBlockH + gap;
            float cardH = Math.Max(DarkPalette.Sf(216f, dpi), Math.Min(DarkPalette.Sf(260f, dpi), Height - cardY - DarkPalette.Sf(4f, dpi)));
            var card = new RectangleF(0.5f, cardY, Width - 1f, cardH);
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: false);

            float cx = card.X + card.Width * 0.5f;
            float iconD = DarkPalette.Sf(46f, dpi);
            var iconRect = new RectangleF(cx - iconD * 0.5f, card.Y + DarkPalette.Sf(34f, dpi), iconD, iconD);

            using (var halo = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 20 : 28)))
            {
                g.FillEllipse(halo, iconRect);
            }

            var arcRect = RectangleF.Inflate(iconRect, -DarkPalette.Sf(10f, dpi), -DarkPalette.Sf(10f, dpi));
            using (var trackPen = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 55), DarkPalette.Sf(2.4f, dpi)))
            using (var arcPen = new Pen(DarkPalette.Accent, DarkPalette.Sf(2.6f, dpi)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawEllipse(trackPen, arcRect);
                g.DrawArc(arcPen, arcRect, -70f, 220f);
            }

            using (var tFont = DarkPalette.CreateUiPixelFont(14.5f, dpi, FontStyle.Bold))
            using (var tBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            {
                g.DrawString("正在扫描本地 AI 工具用量日志…", tFont, tBrush, new RectangleF(card.X + DarkPalette.Sf(24f, dpi), iconRect.Bottom + DarkPalette.Sf(16f, dpi), card.Width - DarkPalette.Sf(48f, dpi), DarkPalette.Sf(22f, dpi)), sfC);
            }

            using (var sFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular))
            using (var sBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            {
                g.DrawString("100% 本地离线解析 Antigravity · Codex · dsh · Claude Code，首次建立索引可能需要几秒钟", sFont, sBrush, new RectangleF(card.X + DarkPalette.Sf(28f, dpi), iconRect.Bottom + DarkPalette.Sf(44f, dpi), card.Width - DarkPalette.Sf(56f, dpi), DarkPalette.Sf(36f, dpi)), sfC);
            }

            // 底部四工具彩色点徽章
            (string Name, Color Color)[] tools =
            [
                ("Antigravity", DarkPalette.ToolAntigravity),
                ("Codex", DarkPalette.ToolCodex),
                ("dsh", DarkPalette.ToolDsh),
                ("Claude Code", DarkPalette.ToolClaudeCode)
            ];
            PaintInlineToolChips(g, card, card.Bottom - DarkPalette.Sf(44f, dpi), tools, dpi);
        }

        private void PaintSourceChipsGrid(Graphics g, RectangleF area, int dpi)
        {
            var diags = _snapshot?.Diagnostics;
            ToolSource[] order = [ToolSource.Antigravity, ToolSource.Codex, ToolSource.Dsh, ToolSource.ClaudeCode];

            float gapX = DarkPalette.Sf(10f, dpi);
            float gapY = DarkPalette.Sf(8f, dpi);
            float cellW = (area.Width - gapX) * 0.5f;
            float cellH = (area.Height - gapY) * 0.5f;

            using var nameFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold);
            using var noteFont = DarkPalette.CreateUiPixelFont(9.7f, dpi, FontStyle.Regular);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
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
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            for (int i = 0; i < order.Length; i++)
            {
                ToolSource tool = order[i];
                SourceDiagnostic? diag = diags?.FirstOrDefault(d => d.Tool == tool);
                int col = i % 2;
                int row = i / 2;
                var cell = new RectangleF(area.X + col * (cellW + gapX), area.Y + row * (cellH + gapY), cellW, cellH);

                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.BorderSubtle, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, cell, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, cell, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                }

                float pad = DarkPalette.Sf(10f, dpi);
                float dotD = DarkPalette.Sf(7f, dpi);
                using (var db = new SolidBrush(DarkPalette.GetToolColor(tool)))
                {
                    g.FillEllipse(db, cell.X + pad, cell.Y + (cell.Height - dotD) * 0.5f, dotD, dotD);
                }

                string toolName = DataSourcePaths.GetToolDisplayName(tool);
                string statusNote = string.IsNullOrWhiteSpace(diag?.Note) ? "未检测到目录" : diag!.Note!;
                float nameX = cell.X + pad + dotD + DarkPalette.Sf(7f, dpi);
                float nameW = Math.Min(cell.Width * 0.48f, g.MeasureString(toolName, nameFont, 150, StringFormat.GenericTypographic).Width + DarkPalette.Sf(6f, dpi));
                g.DrawString(toolName, nameFont, priBrush, new RectangleF(nameX, cell.Y, nameW, cell.Height), sfL);

                float noteX = nameX + nameW + DarkPalette.Sf(4f, dpi);
                float noteW = Math.Max(20f, cell.Right - pad - noteX);
                g.DrawString(statusNote, noteFont, mutBrush, new RectangleF(noteX, cell.Y, noteW, cell.Height), sfR);
            }
        }

        private static void PaintInlineToolChips(Graphics g, RectangleF card, float y, (string Name, Color Color)[] tools, int dpi)
        {
            using var font = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular);
            using var fg = new SolidBrush(DarkPalette.TextSecondary);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float h = DarkPalette.Sf(22f, dpi);
            float dotD = DarkPalette.Sf(6f, dpi);
            float gap = DarkPalette.Sf(8f, dpi);
            var widths = new float[tools.Length];
            float totalW = 0f;
            for (int i = 0; i < tools.Length; i++)
            {
                float tw = g.MeasureString(tools[i].Name, font, 140, StringFormat.GenericTypographic).Width;
                widths[i] = DarkPalette.Sf(18f, dpi) + dotD + DarkPalette.Sf(5f, dpi) + tw;
                totalW += widths[i] + (i > 0 ? gap : 0f);
            }

            float curX = card.X + (card.Width - totalW) * 0.5f;
            if (curX < card.X + DarkPalette.Sf(12f, dpi))
            {
                return;
            }

            for (int i = 0; i < tools.Length; i++)
            {
                var r = new RectangleF(curX, y, widths[i], h);
                using var bg = new SolidBrush(DarkPalette.SubtleBg);
                using var bd = new Pen(DarkPalette.BorderSubtle, 1f);
                DarkPalette.FillRoundedRect(g, bg, r, h * 0.5f);
                DarkPalette.DrawRoundedRect(g, bd, r, h * 0.5f);

                using var db = new SolidBrush(tools[i].Color);
                float dx = r.X + DarkPalette.Sf(8f, dpi);
                g.FillEllipse(db, dx, r.Y + (h - dotD) * 0.5f, dotD, dotD);
                g.DrawString(tools[i].Name, font, fg, new RectangleF(dx + dotD + DarkPalette.Sf(5f, dpi), r.Y, r.Width, h), sf);
                curX += widths[i] + gap;
            }
        }

        private static void PaintNoSourcesHeroIcon(Graphics g, RectangleF rect, int dpi)
        {
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 20 : 28)))
            using (var ring = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 85 : 95), 1.2f))
            {
                g.FillEllipse(bg, rect);
                g.DrawEllipse(ring, rect);
            }

            // 文件夹 + 4 工具彩色星点矢量插画
            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            float fw = rect.Width * 0.46f;
            float fh = rect.Height * 0.34f;
            var folder = new RectangleF(cx - fw * 0.5f, cy - fh * 0.42f, fw, fh);

            using var pen = new Pen(DarkPalette.Accent, Math.Max(1.6f, DarkPalette.Sf(1.8f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            PointF[] pts =
            [
                new(folder.Left, folder.Top),
                new(folder.Left + fw * 0.36f, folder.Top),
                new(folder.Left + fw * 0.48f, folder.Top + fh * 0.22f),
                new(folder.Right, folder.Top + fh * 0.22f),
                new(folder.Right, folder.Bottom),
                new(folder.Left, folder.Bottom)
            ];
            g.DrawPolygon(pen, pts);

            float dotD = DarkPalette.Sf(4.8f, dpi);
            Color[] colors = [DarkPalette.ToolAntigravity, DarkPalette.ToolCodex, DarkPalette.ToolDsh, DarkPalette.ToolClaudeCode];
            float dotY = folder.Top + fh * 0.60f - dotD * 0.5f;
            float startX = cx - (dotD * 4f + DarkPalette.Sf(6f, dpi)) * 0.5f;
            for (int i = 0; i < colors.Length; i++)
            {
                using var db = new SolidBrush(colors[i]);
                g.FillEllipse(db, startX + i * (dotD + DarkPalette.Sf(2f, dpi)), dotY, dotD, dotD);
            }
        }

        private static void PaintErrorHeroIcon(Graphics g, RectangleF rect, int dpi)
        {
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.DangerRed, DarkPalette.Current.IsLight ? 20 : 28)))
            using (var ring = new Pen(DarkPalette.WithAlpha(DarkPalette.DangerRed, DarkPalette.Current.IsLight ? 100 : 120), 1.2f))
            {
                g.FillEllipse(bg, rect);
                g.DrawEllipse(ring, rect);
            }

            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            using var pen = new Pen(DarkPalette.DangerRed, Math.Max(2f, DarkPalette.Sf(2.2f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(pen, cx, cy - DarkPalette.Sf(9f, dpi), cx, cy + DarkPalette.Sf(2f, dpi));
            float dotD = DarkPalette.Sf(3.4f, dpi);
            using var db = new SolidBrush(DarkPalette.DangerRed);
            g.FillEllipse(db, cx - dotD * 0.5f, cy + DarkPalette.Sf(6.5f, dpi), dotD, dotD);
        }
    }

    // ==================== 状态 4：当前筛选范围无记录引导横幅 ====================

    private sealed class OverviewEmptyRangeBanner : Control
    {
        private readonly ThemedToolTip _toolTip;
        private string _title = "当前筛选范围内暂无消耗记录";
        private string _subtitle = "所选日期范围或工具筛选下未产生记录，可扩大日期范围或检查数据源目录。";

        private readonly List<ActionButtonVisual> _buttons = [];
        private string? _hoveredButtonId;
        private string? _pressedButtonId;

        public event Action? ExpandRangeRequested;
        public event Action? OpenDataSourcesRequested;

        public OverviewEmptyRangeBanner(ThemedToolTip sharedToolTip)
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
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void Configure(TokenSnapshot snapshot, string? rangeDisplayLabel)
        {
            string rangeText = OverviewFormatHelper.ResolveRangeDisplayLabel(snapshot, rangeDisplayLabel);
            string toolText = snapshot.ToolFilter.HasValue
                ? DataSourcePaths.GetToolDisplayName(snapshot.ToolFilter.Value)
                : "全部工具";
            int availCount = snapshot.Diagnostics.Count(d => d.Available);

            _title = $"「{rangeText} · {toolText}」暂无消耗记录";
            _subtitle = availCount > 0
                ? $"已连接 {availCount} 个本地数据源，当前时段暂无调用。可扩大日期范围或检查数据源设置。"
                : "当前筛选时段内暂无活跃调用，可扩大日期范围或检查数据源目录配置。";
            _toolTip.SetToolTip(this, $"{_title}\n{_subtitle}");
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = DarkPalette.WindowBg;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            bool stacked = availableWidth < DarkPalette.S(820f, dpi);
            return DarkPalette.S(stacked ? 124f : 86f, dpi);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string? hit = HitTestButton(e.Location);
            Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
            if (!string.Equals(hit, _hoveredButtonId, StringComparison.Ordinal))
            {
                _hoveredButtonId = hit;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredButtonId is not null || _pressedButtonId is not null)
            {
                _hoveredButtonId = null;
                _pressedButtonId = null;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _pressedButtonId = HitTestButton(e.Location);
            if (_pressedButtonId is not null) Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            string? clicked = _pressedButtonId;
            _pressedButtonId = null;
            Invalidate();

            if (clicked is not null && string.Equals(clicked, HitTestButton(e.Location), StringComparison.Ordinal))
            {
                if (clicked == "expand") ExpandRangeRequested?.Invoke();
                else if (clicked == "sources") OpenDataSourcesRequested?.Invoke();
            }
        }

        private string? HitTestButton(Point pt)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Bounds.Contains(pt)) return _buttons[i].Id;
            }

            return null;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;
            _buttons.Clear();

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: false);

            // 左侧微妙主题竖条提示
            float rad = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
            using (var clip = DarkPalette.CreateRoundedRect(card, rad))
            {
                GraphicsState st = g.Save();
                g.SetClip(clip);
                using var bar = new SolidBrush(DarkPalette.Accent);
                g.FillRectangle(bar, card.X, card.Y, DarkPalette.Sf(3.5f, dpi), card.Height);
                g.Restore(st);
            }

            bool stacked = Width < DarkPalette.S(820f, dpi);
            float padX = DarkPalette.Sf(20f, dpi);
            float iconD = DarkPalette.Sf(36f, dpi);
            float btnH = DarkPalette.Sf(32f, dpi);
            float btnGap = DarkPalette.Sf(10f, dpi);
            float btn1W = DarkPalette.Sf(114f, dpi);
            float btn2W = DarkPalette.Sf(104f, dpi);

            float iconY = stacked ? card.Y + DarkPalette.Sf(16f, dpi) : card.Y + (card.Height - iconD) * 0.5f;
            var iconRect = new RectangleF(card.X + padX, iconY, iconD, iconD);

            using (var ibg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 20 : 28)))
            {
                g.FillEllipse(ibg, iconRect);
            }

            // 日历筛选小图标
            var cal = RectangleF.Inflate(iconRect, -DarkPalette.Sf(9.5f, dpi), -DarkPalette.Sf(10f, dpi));
            using (var pen = new Pen(DarkPalette.Accent, Math.Max(1.4f, DarkPalette.Sf(1.6f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                DarkPalette.DrawRoundedRect(g, pen, cal, DarkPalette.Sf(2.2f, dpi));
                g.DrawLine(pen, cal.Left + cal.Width * 0.28f, cal.Top - DarkPalette.Sf(2f, dpi), cal.Left + cal.Width * 0.28f, cal.Top + DarkPalette.Sf(2f, dpi));
                g.DrawLine(pen, cal.Right - cal.Width * 0.28f, cal.Top - DarkPalette.Sf(2f, dpi), cal.Right - cal.Width * 0.28f, cal.Top + DarkPalette.Sf(2f, dpi));
                g.DrawLine(pen, cal.Left, cal.Top + cal.Height * 0.38f, cal.Right, cal.Top + cal.Height * 0.38f);
            }

            float textX = iconRect.Right + DarkPalette.Sf(14f, dpi);
            float rightReserve = stacked ? padX : (btn1W + btnGap + btn2W + padX + DarkPalette.Sf(14f, dpi));
            float textW = Math.Max(120f, card.Right - rightReserve - textX);

            float textTopY = stacked ? card.Y + DarkPalette.Sf(14f, dpi) : card.Y + DarkPalette.Sf(18f, dpi);
            using (var tFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold))
            using (var tBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(_title, tFont, tBrush, new RectangleF(textX, textTopY, textW, DarkPalette.Sf(20f, dpi)), sf);
            }

            using (var sFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Regular))
            using (var sBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(_subtitle, sFont, sBrush, new RectangleF(textX, textTopY + DarkPalette.Sf(24f, dpi), textW, DarkPalette.Sf(18f, dpi)), sf);
            }

            float b1X;
            float bY;
            if (stacked)
            {
                b1X = textX;
                bY = card.Bottom - btnH - DarkPalette.Sf(14f, dpi);
            }
            else
            {
                b1X = card.Right - padX - btn2W - btnGap - btn1W;
                bY = card.Y + (card.Height - btnH) * 0.5f;
            }

            var expandBtn = new ActionButtonVisual("expand", "扩大日期范围", true, new RectangleF(b1X, bY, btn1W, btnH));
            var sourceBtn = new ActionButtonVisual("sources", "设置数据源", false, new RectangleF(b1X + btn1W + btnGap, bY, btn2W, btnH));
            _buttons.Add(expandBtn);
            _buttons.Add(sourceBtn);

            PaintActionButton(g, expandBtn, _hoveredButtonId == expandBtn.Id, _pressedButtonId == expandBtn.Id, dpi);
            PaintActionButton(g, sourceBtn, _hoveredButtonId == sourceBtn.Id, _pressedButtonId == sourceBtn.Id, dpi);
        }
    }

    // ==================== 保留历史数据时的顶部刷新异常提示条 ====================

    private sealed class OverviewRefreshErrorBanner : Control
    {
        private readonly ThemedToolTip _toolTip;
        private string _errorMessage = string.Empty;
        private readonly List<ActionButtonVisual> _buttons = [];
        private string? _hoveredButtonId;
        private string? _pressedButtonId;

        public event Action? OpenDataSourcesRequested;
        public event Action? RescanRequested;

        public OverviewRefreshErrorBanner(ThemedToolTip sharedToolTip)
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
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void Configure(string errorMessage)
        {
            _errorMessage = errorMessage.Trim();
            _toolTip.SetToolTip(this, $"最近一次刷新失败（以下仍展示上一次有效数据）：\n{_errorMessage}");
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = DarkPalette.WindowBg;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi) => DarkPalette.S(46f, dpi);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string? hit = HitTestButton(e.Location);
            Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
            if (!string.Equals(hit, _hoveredButtonId, StringComparison.Ordinal))
            {
                _hoveredButtonId = hit;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredButtonId is not null || _pressedButtonId is not null)
            {
                _hoveredButtonId = null;
                _pressedButtonId = null;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _pressedButtonId = HitTestButton(e.Location);
            if (_pressedButtonId is not null) Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            string? clicked = _pressedButtonId;
            _pressedButtonId = null;
            Invalidate();

            if (clicked is not null && string.Equals(clicked, HitTestButton(e.Location), StringComparison.Ordinal))
            {
                if (clicked == "sources") OpenDataSourcesRequested?.Invoke();
                else if (clicked == "rescan") RescanRequested?.Invoke();
            }
        }

        private string? HitTestButton(Point pt)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Bounds.Contains(pt)) return _buttons[i].Id;
            }

            return null;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;
            _buttons.Clear();

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float rad = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);
            Color tone = DarkPalette.WarningAmber;

            using (var bg = new SolidBrush(DarkPalette.WithAlpha(tone, DarkPalette.Current.IsLight ? 22 : 28)))
            using (var pen = new Pen(DarkPalette.WithAlpha(tone, DarkPalette.Current.IsLight ? 120 : 115), 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, rad);
                DarkPalette.DrawRoundedRect(g, pen, rect, rad);
            }

            float padX = DarkPalette.Sf(14f, dpi);
            float dotD = DarkPalette.Sf(7.5f, dpi);
            using (var db = new SolidBrush(tone))
            {
                g.FillEllipse(db, rect.X + padX, rect.Y + (rect.Height - dotD) * 0.5f, dotD, dotD);
            }

            float btnH = DarkPalette.Sf(26f, dpi);
            float btnGap = DarkPalette.Sf(8f, dpi);
            float btn1W = DarkPalette.Sf(82f, dpi);
            float btn2W = DarkPalette.Sf(74f, dpi);
            float btnY = rect.Y + (rect.Height - btnH) * 0.5f;
            float b2X = rect.Right - padX - btn2W;
            float b1X = b2X - btnGap - btn1W;

            float textX = rect.X + padX + dotD + DarkPalette.Sf(9f, dpi);
            float textW = Math.Max(60f, b1X - textX - DarkPalette.Sf(10f, dpi));

            using (var font = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Regular))
            using (var brush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                string msg = $"刷新异常，仍展示上次有效数据：{_errorMessage}";
                g.DrawString(msg, font, brush, new RectangleF(textX, rect.Y, textW, rect.Height), sf);
            }

            var srcBtn = new ActionButtonVisual("sources", "查看数据源", false, new RectangleF(b1X, btnY, btn1W, btnH));
            var rescanBtn = new ActionButtonVisual("rescan", "重新扫描", false, new RectangleF(b2X, btnY, btn2W, btnH));
            _buttons.Add(srcBtn);
            _buttons.Add(rescanBtn);

            PaintActionButton(g, srcBtn, _hoveredButtonId == srcBtn.Id, _pressedButtonId == srcBtn.Id, dpi);
            PaintActionButton(g, rescanBtn, _hoveredButtonId == rescanBtn.Id, _pressedButtonId == rescanBtn.Id, dpi);
        }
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
