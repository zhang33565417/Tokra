#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

public enum HeatmapMetric
{
    Tokens,
    CacheHit,
    Calls
}

/// <summary>
/// 页签 2：52 周 AI 算力贡献热力图 + 24 小时编码高峰分布 + 4 项个人纪录卡。
/// 上方 52 周矩阵固定展示近一年全局活跃度（不受顶部日期筛选影响），
/// 下方 24 小时分布与统计范围纪录受顶部日期与工具筛选影响，支持平滑垂直滚动与 840x540 窄屏自适应。
/// </summary>
public sealed class HeatmapPageView : Panel
{
    private readonly ContributionMatrixCard _matrixCard;
    private readonly PeakHoursBarCard _peakHoursCard;
    private readonly RecordStatCard _streakCard;
    private readonly RecordStatCard _peakDayCard;
    private readonly RecordStatCard _topModelCard;
    private readonly RecordStatCard _scopeSummaryCard;
    private readonly HeatmapSlimScrollBar _scrollBar;

    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;
    private int _baseMatrixTop;
    private int _basePeakTop;
    private int _baseStreakTop;
    private int _basePeakDayTop;
    private int _baseTopModelTop;
    private int _baseScopeSummaryTop;

    public event Action? OpenDataSourcesRequested;

    public HeatmapPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _matrixCard = new ContributionMatrixCard(sharedToolTip);
        _matrixCard.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();
        _peakHoursCard = new PeakHoursBarCard(sharedToolTip);
        _streakCard = new RecordStatCard(RecordIconKind.Flame, "最长连续编码", sharedToolTip);
        _peakDayCard = new RecordStatCard(RecordIconKind.Bolt, "单日最高消耗峰值", sharedToolTip);
        _topModelCard = new RecordStatCard(RecordIconKind.Gem, "最省钱主力模型", sharedToolTip);
        _scopeSummaryCard = new RecordStatCard(RecordIconKind.Summary, "统计范围消耗汇总", sharedToolTip);

        _scrollBar = new HeatmapSlimScrollBar { Visible = false };
        _scrollBar.ScrollChanged += SetScrollOffset;

        Controls.AddRange([_scrollBar, _matrixCard, _peakHoursCard, _streakCard, _peakDayCard, _topModelCard, _scopeSummaryCard]);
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

    public void SetMetric(HeatmapMetric metric)
    {
        _matrixCard.SetMetric(metric);
    }

    internal IReadOnlyList<DateOnly> GetRenderedDatesForTest() => _matrixCard.GetRenderedDatesForTest();

    public void UpdateData(
        TokenSnapshot? snapshot,
        TokenUnitMode unitMode,
        string? rangeDisplayLabel = null,
        DateOnly? rangeFrom = null,
        DateOnly? rangeTo = null)
    {
        string rangeLabel = ResolveRangeDisplayLabel(snapshot, rangeDisplayLabel, rangeFrom, rangeTo);
        string? toolName = snapshot?.ToolFilter is ToolSource tf ? DarkPalette.GetToolDisplayName(tf) : null;
        string fullScopeText = toolName is not null ? $"{rangeLabel} · {toolName}" : rangeLabel;
        string matrixScopeBadge = toolName ?? "全部工具";

        _layoutSuspended = true;
        try
        {
            _matrixCard.UpdateData(snapshot, unitMode, matrixScopeBadge, toolName);
            _peakHoursCard.UpdateData(snapshot, unitMode, rangeLabel, fullScopeText);

            var a = snapshot?.Analytics;
            if (snapshot is null || a is null)
            {
                _streakCard.UpdateCard("-- 天", "当前连击 0 天", DarkPalette.CacheHigh, "近52周", tooltip: "固定统计近 52 周内的最长连续活跃天数");
                _peakDayCard.UpdateCard("--", "暂无历史单日记录", DarkPalette.ToolAntigravity, "近52周", tooltip: "固定统计近 52 周内的单日最高 Token 消耗峰值");
                _topModelCard.UpdateCard("--", "暂无缓存节省记录", DarkPalette.ToolDsh, "统计范围", compactValueFont: true, tooltip: $"统计范围：{fullScopeText}");
                _scopeSummaryCard.UpdateCard("--", $"统计范围：{fullScopeText}", DarkPalette.CyanAccent, "统计范围", tooltip: $"统计范围：{fullScopeText}\n暂无本地消耗记录");
            }
            else
            {
                DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
                DateOnly start364 = today.AddDays(-363);
                int startYmd = start364.Year * 10000 + start364.Month * 100 + start364.Day;
                int todayYmd = today.Year * 10000 + today.Month * 100 + today.Day;

                int activeDays52w = 0;
                for (int i = 0; i < a.DailyHistory.Count; i++)
                {
                    DailyBucketSummary d = a.DailyHistory[i];
                    if (d.DateYmd >= startYmd && d.DateYmd <= todayYmd && d.TotalTokens > 0)
                    {
                        activeDays52w++;
                    }
                }

                string curStreakNote = a.CurrentStreakDays > 0
                    ? $"当前连击 {a.CurrentStreakDays} 天 · 近 364 天活跃 {activeDays52w} 天"
                    : (activeDays52w > 0 ? $"近 364 天累计活跃 {activeDays52w} 天" : "近 364 天暂无活跃天记录");
                _streakCard.UpdateCard(
                    $"{a.LongestStreakDays} 天",
                    curStreakNote,
                    DarkPalette.CacheHigh,
                    "近52周",
                    tooltip: $"最长连续编码（{matrixScopeBadge}）\n最长连击：{a.LongestStreakDays} 天\n当前连击：{a.CurrentStreakDays} 天\n近 52 周（364 自然日）活跃天数：{activeDays52w} 天");

                if (a.PeakDay is DailyBucketSummary pk && pk.TotalTokens > 0)
                {
                    string domTool = pk.DominantTool.HasValue ? DarkPalette.GetToolDisplayName(pk.DominantTool.Value) : "-";
                    _peakDayCard.UpdateCard(
                        FormatDisplayTokens(pk.TotalTokens, unitMode),
                        $"{pk.DateKey} · 主力 {domTool} · {pk.Calls:N0} 次",
                        DarkPalette.ToolAntigravity,
                        "近52周",
                        tooltip: $"单日最高消耗峰值（{matrixScopeBadge}）\n日期：{pk.DateKey}\n总消耗：{pk.TotalTokens:N0} tokens（输出 {FormatDisplayTokens(pk.OutputTokens, unitMode)}）\n预估费用：{FormatUsdDetailed(pk.EstimatedCostUsd)} · 缓存命中 {TokenAggregatorService.FormatPercent(pk.CacheHitRate)}\n主力工具：{domTool} · {pk.Calls:N0} 次调用");
                }
                else
                {
                    _peakDayCard.UpdateCard(
                        "0",
                        "近 52 周暂无单日记录",
                        DarkPalette.ToolAntigravity,
                        "近52周",
                        tooltip: $"单日最高消耗峰值（{matrixScopeBadge}）\n近 52 周暂无活跃记录");
                }

                // [P0-02] 直接基于当前已按日期与工具筛选完成的 snapshot.ByModel 按 ModelName 跨工具合并，严格对齐「统计范围」口径
                if (TryResolveScopeTopSavingModel(snapshot.ByModel, out string topModelName, out double topSavedUsd, out double topCacheRate))
                {
                    _topModelCard.UpdateCard(
                        topModelName,
                        $"命中 {TokenAggregatorService.FormatPercent(topCacheRate)} · 省 {FormatUsdCompact(topSavedUsd)}",
                        DarkPalette.ToolDsh,
                        "统计范围",
                        compactValueFont: true,
                        tooltip: $"最省钱主力模型（统计范围：{fullScopeText}）\n模型：{topModelName}\n缓存命中率：{TokenAggregatorService.FormatPercent(topCacheRate)}\n统计范围缓存已省：{FormatUsdDetailed(topSavedUsd)}");
                }
                else
                {
                    _topModelCard.UpdateCard(
                        "--",
                        $"范围「{rangeLabel}」暂无缓存节省",
                        DarkPalette.ToolDsh,
                        "统计范围",
                        compactValueFont: true,
                        tooltip: $"最省钱主力模型（统计范围：{fullScopeText}）\n当前范围内暂无缓存节省记录");
                }

                if (snapshot.TotalTokens > 0 || snapshot.TotalCalls > 0)
                {
                    string costCompact = FormatUsdCompact(snapshot.EstimatedCostUsd);
                    string summarySub = $"预估 {costCompact} · 命中 {TokenAggregatorService.FormatPercent(snapshot.CacheHitRate)} · {snapshot.TotalCalls:N0} 次";
                    string summaryTip = $"统计范围消耗汇总（{fullScopeText}）\n"
                        + $"总消耗：{snapshot.TotalTokens:N0} tokens（输出 {FormatDisplayTokens(snapshot.OutputTokens, unitMode)}）\n"
                        + $"调用次数：{snapshot.TotalCalls:N0} 次\n"
                        + $"缓存命中率：{TokenAggregatorService.FormatPercent(snapshot.CacheHitRate)}（{snapshot.CacheReuseText}）\n"
                        + $"预估 API 费用：{FormatUsdDetailed(snapshot.EstimatedCostUsd)} · 缓存已省 {FormatUsdDetailed(snapshot.CacheSavedUsd)}";
                    _scopeSummaryCard.UpdateCard(
                        FormatDisplayTokens(snapshot.TotalTokens, unitMode),
                        summarySub,
                        DarkPalette.CyanAccent,
                        "统计范围",
                        tooltip: summaryTip);
                }
                else
                {
                    _scopeSummaryCard.UpdateCard(
                        "0",
                        $"范围「{rangeLabel}」暂无消耗记录",
                        DarkPalette.CyanAccent,
                        "统计范围",
                        tooltip: $"统计范围消耗汇总（{fullScopeText}）\n当前日期与工具筛选内暂无本地记录");
                }
            }
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
        _matrixCard.ApplyTheme();
        _peakHoursCard.Invalidate();
        _streakCard.Invalidate();
        _peakDayCard.Invalidate();
        _topModelCard.Invalidate();
        _scopeSummaryCard.Invalidate();
        _scrollBar.Invalidate();
        Invalidate(true);
    }

    public void ScrollToTop() => SetScrollOffset(0);

    public void HandleMouseWheelDelta(int delta)
    {
        if (!Visible || _contentHeight <= ClientSize.Height)
        {
            return;
        }

        int deltaPx = ScrollPerformanceHelper.ComputeWheelStepPx(delta, DeviceDpi, ref _wheelRemainder, pixelsPerNotch: 80f);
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

    private void PositionChildrenOnly()
    {
        int off = _scrollOffset;
        Span<(Control Child, int Top)> moves =
        [
            (_matrixCard, _baseMatrixTop - off),
            (_peakHoursCard, _basePeakTop - off),
            (_streakCard, _baseStreakTop - off),
            (_peakDayCard, _basePeakDayTop - off),
            (_topModelCard, _baseTopModelTop - off),
            (_scopeSummaryCard, _baseScopeSummaryTop - off)
        ];
        ScrollPerformanceHelper.MoveChildrenAtomically(this, moves);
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
        int gap = DarkPalette.S(14f, dpi);
        int recGap = DarkPalette.S(10f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);
        int bottomPad = DarkPalette.S(8f, dpi);

        // 宽屏 (>= 1080px): 下方左 24 小时高峰图 + 右 2x2 四项个人纪录卡
        // 中窄屏 (540px - 1079px, 含 840x540 / 900x600 / 1050x700): 纵向堆叠，四项纪录卡 2x2 双列网格
        // 极窄屏 (< 540px): 四项纪录卡单列
        bool sideBySide = w >= DarkPalette.S(1080f, dpi);
        bool recordsTwoCol = w >= DarkPalette.S(540f, dpi);

        int ComputeTotalHeight(int availW)
        {
            bool narrowMatrix = availW < DarkPalette.S(920f, dpi);
            int mH = DarkPalette.S(narrowMatrix ? 228f : 262f, dpi);
            int recCardH = DarkPalette.S(sideBySide ? 124f : 104f, dpi);
            int recBlockH = recordsTwoCol
                ? recCardH * 2 + recGap
                : recCardH * 4 + recGap * 3;
            int pH = sideBySide ? recBlockH : DarkPalette.S(268f, dpi);
            return sideBySide
                ? mH + gap + pH + bottomPad
                : mH + gap + pH + gap + recBlockH + bottomPad;
        }

        int totalH = ComputeTotalHeight(w);
        bool needScroll = totalH > h;
        int contentW = needScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;
        if (needScroll)
        {
            sideBySide = contentW >= DarkPalette.S(1080f, dpi);
            recordsTwoCol = contentW >= DarkPalette.S(540f, dpi);
            totalH = ComputeTotalHeight(contentW);
        }

        bool narrowMatrixFinal = contentW < DarkPalette.S(920f, dpi);
        int matrixH = DarkPalette.S(narrowMatrixFinal ? 228f : 262f, dpi);
        int recCardHeight = DarkPalette.S(sideBySide ? 124f : 104f, dpi);
        int recordsTotalH = recordsTwoCol
            ? recCardHeight * 2 + recGap
            : recCardHeight * 4 + recGap * 3;
        int peakH = sideBySide ? recordsTotalH : DarkPalette.S(268f, dpi);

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

        int baseY = 0;
        _baseMatrixTop = baseY;
        _matrixCard.Bounds = new Rectangle(inset, _baseMatrixTop - _scrollOffset, contentW, matrixH);
        baseY += matrixH + gap;

        if (sideBySide)
        {
            int leftW = (int)Math.Round((contentW - gap) * 0.515f);
            int rightW = Math.Max(360, contentW - leftW - gap);
            int rightX = inset + leftW + gap;
            int colW = (rightW - recGap) / 2;
            int col2W = rightW - recGap - colW;
            int col2X = rightX + colW + recGap;

            _basePeakTop = baseY;
            _baseStreakTop = baseY;
            _basePeakDayTop = baseY;
            _baseTopModelTop = baseY + recCardHeight + recGap;
            _baseScopeSummaryTop = baseY + recCardHeight + recGap;

            _peakHoursCard.Bounds = new Rectangle(inset, _basePeakTop - _scrollOffset, leftW, peakH);
            _streakCard.Bounds = new Rectangle(rightX, _baseStreakTop - _scrollOffset, colW, recCardHeight);
            _peakDayCard.Bounds = new Rectangle(col2X, _basePeakDayTop - _scrollOffset, col2W, recCardHeight);
            _topModelCard.Bounds = new Rectangle(rightX, _baseTopModelTop - _scrollOffset, colW, recCardHeight);
            _scopeSummaryCard.Bounds = new Rectangle(col2X, _baseScopeSummaryTop - _scrollOffset, col2W, recCardHeight);
        }
        else
        {
            _basePeakTop = baseY;
            _peakHoursCard.Bounds = new Rectangle(inset, _basePeakTop - _scrollOffset, contentW, peakH);
            baseY += peakH + gap;

            if (recordsTwoCol)
            {
                int colW = (contentW - recGap) / 2;
                int col2W = contentW - recGap - colW;
                int col2X = inset + colW + recGap;

                _baseStreakTop = baseY;
                _basePeakDayTop = baseY;
                _baseTopModelTop = baseY + recCardHeight + recGap;
                _baseScopeSummaryTop = baseY + recCardHeight + recGap;

                _streakCard.Bounds = new Rectangle(inset, _baseStreakTop - _scrollOffset, colW, recCardHeight);
                _peakDayCard.Bounds = new Rectangle(col2X, _basePeakDayTop - _scrollOffset, col2W, recCardHeight);
                _topModelCard.Bounds = new Rectangle(inset, _baseTopModelTop - _scrollOffset, colW, recCardHeight);
                _scopeSummaryCard.Bounds = new Rectangle(col2X, _baseScopeSummaryTop - _scrollOffset, col2W, recCardHeight);
            }
            else
            {
                _baseStreakTop = baseY;
                _streakCard.Bounds = new Rectangle(inset, _baseStreakTop - _scrollOffset, contentW, recCardHeight);
                baseY += recCardHeight + recGap;
                _basePeakDayTop = baseY;
                _peakDayCard.Bounds = new Rectangle(inset, _basePeakDayTop - _scrollOffset, contentW, recCardHeight);
                baseY += recCardHeight + recGap;
                _baseTopModelTop = baseY;
                _topModelCard.Bounds = new Rectangle(inset, _baseTopModelTop - _scrollOffset, contentW, recCardHeight);
                baseY += recCardHeight + recGap;
                _baseScopeSummaryTop = baseY;
                _scopeSummaryCard.Bounds = new Rectangle(inset, _baseScopeSummaryTop - _scrollOffset, contentW, recCardHeight);
            }
        }
    }

    private static string ResolveRangeDisplayLabel(
        TokenSnapshot? snapshot,
        string? rangeDisplayLabel,
        DateOnly? rangeFrom,
        DateOnly? rangeTo)
    {
        if (!string.IsNullOrWhiteSpace(rangeDisplayLabel))
        {
            return rangeDisplayLabel.Trim();
        }

        DateOnly? from = rangeFrom ?? snapshot?.From;
        DateOnly? to = rangeTo ?? snapshot?.To;

        if (snapshot?.Range == TimeRangePreset.Custom || (snapshot is null && (from.HasValue || to.HasValue)))
        {
            return FormatDateSpan(from, to) ?? "自定义范围";
        }

        return snapshot?.Range switch
        {
            TimeRangePreset.Today => "今日",
            TimeRangePreset.Last7Days => "近 7 天",
            TimeRangePreset.Last30Days => "近 30 天",
            TimeRangePreset.AllTime => "全部时间",
            _ => FormatDateSpan(from, to) ?? "当前范围"
        };
    }

    private static string? FormatDateSpan(DateOnly? from, DateOnly? to)
    {
        if (from.HasValue && to.HasValue)
        {
            DateOnly start = from.Value <= to.Value ? from.Value : to.Value;
            DateOnly end = from.Value <= to.Value ? to.Value : from.Value;
            return start == end
                ? start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : $"{start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} 至 {end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        if (from.HasValue)
        {
            return from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (to.HasValue)
        {
            return to.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static string FormatDisplayTokens(long value, TokenUnitMode unitMode)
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

    private static string FormatUsdCompact(double usd)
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

    private sealed class ScopeModelSavingAcc
    {
        public string DisplayName = string.Empty;
        public double CacheSavedUsd;
        public long CacheReadTokens;
        public long TotalInputTokens;
        public long TotalTokens;
    }

    private static bool TryResolveScopeTopSavingModel(
        IReadOnlyList<ModelUsageRow>? byModel,
        out string modelName,
        out double savedUsd,
        out double cacheHitRate)
    {
        modelName = string.Empty;
        savedUsd = 0.0;
        cacheHitRate = 0.0;

        if (byModel is null || byModel.Count == 0)
        {
            return false;
        }

        var merged = new Dictionary<string, ScopeModelSavingAcc>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < byModel.Count; i++)
        {
            ModelUsageRow row = byModel[i];
            if (string.IsNullOrWhiteSpace(row.ModelName))
            {
                continue;
            }

            string key = row.ModelName.Trim();
            if (!merged.TryGetValue(key, out ScopeModelSavingAcc? acc))
            {
                acc = new ScopeModelSavingAcc { DisplayName = key };
                merged[key] = acc;
            }

            acc.CacheSavedUsd += row.CacheSavedUsd;
            acc.CacheReadTokens += row.CacheReadTokens;
            acc.TotalInputTokens += row.TotalInputTokens;
            acc.TotalTokens += row.TotalTokens;
        }

        ScopeModelSavingAcc? best = null;
        foreach (ScopeModelSavingAcc item in merged.Values)
        {
            if (item.CacheSavedUsd <= 0.0)
            {
                continue;
            }

            if (best is null
                || item.CacheSavedUsd > best.CacheSavedUsd
                || (Math.Abs(item.CacheSavedUsd - best.CacheSavedUsd) < 1e-12 && item.CacheReadTokens > best.CacheReadTokens)
                || (Math.Abs(item.CacheSavedUsd - best.CacheSavedUsd) < 1e-12 && item.CacheReadTokens == best.CacheReadTokens && item.TotalTokens > best.TotalTokens))
            {
                best = item;
            }
        }

        if (best is null)
        {
            return false;
        }

        modelName = best.DisplayName;
        savedUsd = best.CacheSavedUsd;
        cacheHitRate = best.TotalInputTokens > 0 ? (double)best.CacheReadTokens / best.TotalInputTokens : 0.0;
        return true;
    }

    private static string FormatUsdDetailed(double usd) => OverviewFormatHelper.FormatPreciseUsd(usd);

    private static string GetChineseWeekday(DayOfWeek dow) => dow switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

    private static void PaintScopePill(Graphics g, RectangleF rect, string text, Color accentColor, Font font, int dpi)
    {
        using var bg = new SolidBrush(DarkPalette.BadgeFill(accentColor));
        using var border = new Pen(DarkPalette.WithAlpha(accentColor, DarkPalette.Current.IsLight ? 78 : 96), 1f);
        using var fg = new SolidBrush(DarkPalette.ReadableText(accentColor, bg.Color));
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        float radius = DarkPalette.Current.ShowHudCorners ? DarkPalette.Sf(3f, dpi) : rect.Height * 0.5f;
        DarkPalette.FillRoundedRect(g, bg, rect, radius);
        DarkPalette.DrawRoundedRect(g, border, rect, radius);
        g.DrawString(text, font, fg, rect, sf);
    }

    // ==================== 52 周贡献热力矩阵卡 ====================

    private sealed class ContributionMatrixCard : Control
    {
        private static readonly Regex SkippedZstCountRegex = new(
            @"(?:跳过|skip(?:ped)?)\s*(\d+)\s*个?\s*\.jsonl\.zst|(\d+)\s*个?\s*\.jsonl\.zst",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ThemedToolTip _toolTip;
        private readonly SegmentedPillBar<HeatmapMetric> _metricBar;
        private readonly List<HeatmapCell> _cells = [];
        private HeatmapMetric _metric = HeatmapMetric.Tokens;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string _scopeBadgeText = "全部工具";
        private string? _toolFilterName;
        private int _cols = 52;
        private int _activeDaysCount;
        private DateOnly? _earliestActiveDate;
        private long _yearTotalTokens;
        private long _yearTotalCalls;
        private double _p90Ref = 1.0;
        private int _availableSourcesCount;
        private int _totalSourcesCount;
        private bool _hasDiagAlert;
        private string _diagAlertText = string.Empty;
        private string _diagAlertShortText = string.Empty;
        private string _diagAlertTooltip = string.Empty;
        private int _hoveredCellIdx = -1;
        private bool _cardHovered;
        private bool _diagAlertHovered;
        private RectangleF _scopeBadgeRect = RectangleF.Empty;
        private RectangleF _diagAlertRect = RectangleF.Empty;
        private RectangleF _legendRect = RectangleF.Empty;
        private RectangleF _gridBounds = RectangleF.Empty;

        public event Action? OpenDataSourcesRequested;

        private readonly record struct HeatmapCell(
            int Col,
            int Row,
            DateOnly Date,
            DailyBucketSummary? Bucket,
            int Level,
            RectangleF Rect);

        public ContributionMatrixCard(ThemedToolTip sharedToolTip)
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

            _metricBar = new SegmentedPillBar<HeatmapMetric>(
                [
                    new SegmentItem<HeatmapMetric>(HeatmapMetric.Tokens, "总 Token"),
                    new SegmentItem<HeatmapMetric>(HeatmapMetric.CacheHit, "缓存命中率"),
                    new SegmentItem<HeatmapMetric>(HeatmapMetric.Calls, "调用次数")
                ],
                _metric,
                sharedToolTip)
            {
                OnCardSurface = true,
                FontLogicalPx = 12f,
                HorizontalItemPadPx = 8.5f
            };
            _metricBar.SelectionChanged += m =>
            {
                _metric = m;
                RebuildCells();
                Invalidate();
            };

            Controls.Add(_metricBar);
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

        public void SetMetric(HeatmapMetric metric)
        {
            _metric = metric;
            _metricBar.SelectedValue = metric;
            RebuildCells();
            Invalidate();
        }

        public IReadOnlyList<DateOnly> GetRenderedDatesForTest()
        {
            if (_cells.Count == 0)
            {
                RebuildCells();
            }

            var dates = new DateOnly[_cells.Count];
            for (int i = 0; i < _cells.Count; i++)
            {
                dates[i] = _cells[i].Date;
            }

            return dates;
        }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, string scopeBadgeText, string? toolFilterName)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _scopeBadgeText = scopeBadgeText;
            _toolFilterName = toolFilterName;
            AnalyzeDiagnostics();
            RebuildCells();
            Invalidate();
        }

        private void AnalyzeDiagnostics()
        {
            _availableSourcesCount = 0;
            _totalSourcesCount = 0;
            _hasDiagAlert = false;
            _diagAlertText = string.Empty;
            _diagAlertShortText = string.Empty;
            _diagAlertTooltip = string.Empty;

            if (_snapshot is null)
            {
                return;
            }

            IReadOnlyList<SourceDiagnostic> diags = _snapshot.Diagnostics;
            IReadOnlyList<string> warnings = _snapshot.Warnings;
            _totalSourcesCount = diags.Count;

            int skippedZstCount = 0;
            bool hasSkippedZst = false;
            int unavailableCount = 0;
            bool hasDiagWarningNote = false;

            var tip = new StringBuilder();
            for (int i = 0; i < diags.Count; i++)
            {
                SourceDiagnostic d = diags[i];
                if (d.Available)
                {
                    _availableSourcesCount++;
                }
                else
                {
                    unavailableCount++;
                }

                if (!string.IsNullOrWhiteSpace(d.Note))
                {
                    if (d.Note.Contains(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                        || d.Note.Contains("压缩归档", StringComparison.Ordinal))
                    {
                        hasSkippedZst = true;
                        Match m = SkippedZstCountRegex.Match(d.Note);
                        if (m.Success)
                        {
                            string digits = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cnt) && cnt > 0)
                            {
                                skippedZstCount += cnt;
                            }
                        }
                    }

                    if (d.Note.Contains("不可用", StringComparison.Ordinal)
                        || d.Note.Contains("失败", StringComparison.Ordinal)
                        || d.Note.Contains("异常", StringComparison.Ordinal))
                    {
                        hasDiagWarningNote = true;
                    }
                }
            }

            bool hasWarnings = warnings.Count > 0;
            _hasDiagAlert = hasSkippedZst || skippedZstCount > 0 || unavailableCount > 0 || hasDiagWarningNote || hasWarnings;
            if (!_hasDiagAlert)
            {
                return;
            }

            if (skippedZstCount > 0)
            {
                _diagAlertText = $"部分历史未读：跳过 {skippedZstCount} 个 .jsonl.zst · 查看数据源";
                _diagAlertShortText = $"跳过 {skippedZstCount} 个 .jsonl.zst · 查看数据源";
            }
            else if (hasSkippedZst)
            {
                _diagAlertText = "部分历史未读：跳过 .jsonl.zst · 查看数据源";
                _diagAlertShortText = "含跳过归档 · 查看数据源";
            }
            else if (unavailableCount > 0)
            {
                _diagAlertText = $"部分来源不可用（{_availableSourcesCount}/{_totalSourcesCount} 可用）· 查看数据源";
                _diagAlertShortText = $"来源 {_availableSourcesCount}/{_totalSourcesCount} 可用 · 数据源";
            }
            else
            {
                _diagAlertText = hasWarnings
                    ? $"数据覆盖存在 {warnings.Count} 条提醒 · 查看数据源"
                    : "数据覆盖存在提醒 · 查看数据源";
                _diagAlertShortText = "数据覆盖提醒 · 查看数据源";
            }

            tip.AppendLine($"四来源数据覆盖明细（{_availableSourcesCount}/{_totalSourcesCount} 可用）");
            if (skippedZstCount > 0)
            {
                tip.AppendLine($"归档说明：已跳过 {skippedZstCount} 个 .jsonl.zst 压缩归档，更早历史暂未计入。");
            }
            else if (hasSkippedZst)
            {
                tip.AppendLine("归档说明：存在未解压的 .jsonl.zst 压缩归档，更早历史暂未计入。");
            }

            for (int i = 0; i < diags.Count; i++)
            {
                SourceDiagnostic d = diags[i];
                string status = d.Available ? "可用" : "不可用";
                string notePart = string.IsNullOrWhiteSpace(d.Note) ? string.Empty : $" · {d.Note}";
                tip.AppendLine($"· {DataSourcePaths.GetToolDisplayName(d.Tool)}：{status}（{d.FilesScanned:N0} 文件 / {d.EventsLoaded:N0} 事件）{notePart}");
            }

            if (warnings.Count > 0)
            {
                int show = Math.Min(3, warnings.Count);
                for (int i = 0; i < show; i++)
                {
                    tip.AppendLine($"提醒：{warnings[i]}");
                }
            }

            tip.Append("点击打开数据源设置");
            _diagAlertTooltip = tip.ToString();
        }

        public void ApplyTheme()
        {
            LayoutControls();
            Invalidate(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutControls();
            RebuildCells();
        }

        private void LayoutControls()
        {
            int dpi = DeviceDpi;
            int padX = DarkPalette.S(18f, dpi);
            int topY = DarkPalette.S(15f, dpi);
            int barH = DarkPalette.S(26f, dpi);
            Size sz = _metricBar.GetPreferredBarSize(barH);
            int x = Math.Max(padX, Width - padX - sz.Width);
            _metricBar.Bounds = new Rectangle(x, topY, sz.Width, barH);
        }

        private void RebuildCells()
        {
            _cells.Clear();
            _activeDaysCount = 0;
            _earliestActiveDate = null;
            _yearTotalTokens = 0;
            _yearTotalCalls = 0;
            _p90Ref = 1.0;
            _gridBounds = RectangleF.Empty;

            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
            var map = new Dictionary<int, DailyBucketSummary>();
            if (_snapshot?.Analytics?.DailyHistory is { Count: > 0 } history)
            {
                for (int i = 0; i < history.Count; i++)
                {
                    map[history[i].DateYmd] = history[i];
                }
            }

            // 严格对齐后端 364 自然日窗口 [today - 363, today]，周一=0..周日=6 动态 52-53 列，跳过首尾空格，零漏绘
            DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
            DateOnly startDate = today.AddDays(-363);
            int startMonOffset = ((int)startDate.DayOfWeek + 6) % 7;
            int cols = (startMonOffset + 364 + 6) / 7;
            DateOnly gridOriginMonday = startDate.AddDays(-startMonOffset);
            _cols = cols;

            // 严苛一致性：活跃天数、累计 Token、累计调用、最早有效日期与 P90 色阶基准全部仅统计落在 [startDate, today] 实际格子内的记录
            var slotRecords = new List<(int Col, int Row, DateOnly Date, DailyBucketSummary? Bucket)>(364);
            var metricSamples = new List<double>(128);

            for (int col = 0; col < cols; col++)
            {
                for (int row = 0; row < 7; row++)
                {
                    DateOnly d = gridOriginMonday.AddDays(col * 7 + row);
                    if (d < startDate || d > today)
                    {
                        continue;
                    }

                    int ymd = d.Year * 10000 + d.Month * 100 + d.Day;
                    map.TryGetValue(ymd, out DailyBucketSummary? bucket);
                    slotRecords.Add((col, row, d, bucket));

                    if (bucket is not null && bucket.TotalTokens > 0)
                    {
                        _activeDaysCount++;
                        _yearTotalTokens += bucket.TotalTokens;
                        _yearTotalCalls += bucket.Calls;
                        if (!_earliestActiveDate.HasValue || d < _earliestActiveDate.Value)
                        {
                            _earliestActiveDate = d;
                        }

                        if (_metric == HeatmapMetric.Tokens)
                        {
                            metricSamples.Add(bucket.TotalTokens);
                        }
                        else if (_metric == HeatmapMetric.Calls && bucket.Calls > 0)
                        {
                            metricSamples.Add(bucket.Calls);
                        }
                    }
                }
            }

            if (metricSamples.Count > 0)
            {
                metricSamples.Sort();
                int p90Idx = Math.Min(metricSamples.Count - 1, (int)(metricSamples.Count * 0.90));
                _p90Ref = Math.Max(1.0, metricSamples[p90Idx]);
            }

            int effW = Width > 40 ? Width : DarkPalette.S(960f, dpi);
            int effH = Height > 40 ? Height : DarkPalette.S(262f, dpi);

            float padX = DarkPalette.Sf(18f, dpi);
            float dayLabelW = DarkPalette.Sf(20f, dpi);
            float gridLeft = padX + dayLabelW;
            float gridTop = DarkPalette.Sf(86f, dpi);
            float bottomReserve = DarkPalette.Sf(34f, dpi);
            float availW = Math.Max(200f, effW - gridLeft - padX);
            float availH = Math.Max(64f, effH - gridTop - bottomReserve);

            const int rows = 7;
            float gap = DarkPalette.Sf(effW < DarkPalette.S(920f, dpi) ? 2.5f : 3.2f, dpi);
            float cellByW = (availW - gap * (cols - 1)) / cols;
            float cellByH = (availH - gap * (rows - 1)) / rows;
            float cellSize = Math.Clamp(Math.Min(cellByW, cellByH), DarkPalette.Sf(7.4f, dpi), DarkPalette.Sf(16.8f, dpi));

            float actualGridW = cols * cellSize + (cols - 1) * gap;
            float actualGridH = rows * cellSize + (rows - 1) * gap;
            float startX = gridLeft + Math.Max(0f, (availW - actualGridW) * 0.5f);
            float startY = gridTop + Math.Max(0f, (availH - actualGridH) * 0.5f);
            _gridBounds = new RectangleF(startX, startY, actualGridW, actualGridH);

            for (int i = 0; i < slotRecords.Count; i++)
            {
                var item = slotRecords[i];
                int level = ComputeLevel(item.Bucket, _metric, _p90Ref);
                var rect = new RectangleF(
                    startX + item.Col * (cellSize + gap),
                    startY + item.Row * (cellSize + gap),
                    cellSize,
                    cellSize);
                _cells.Add(new HeatmapCell(item.Col, item.Row, item.Date, item.Bucket, level, rect));
            }
        }

        private static int ComputeLevel(DailyBucketSummary? b, HeatmapMetric metric, double refMax)
        {
            if (b is null || b.TotalTokens <= 0)
            {
                return 0;
            }

            return metric switch
            {
                // 缓存命中率模式下，当日仅有输出无输入使用独立等级 -1（柔蓝灰标记），不伪装成无记录空格
                HeatmapMetric.CacheHit => b.TotalInputTokens <= 0 ? -1
                    : b.CacheHitRate >= 0.92 ? 4
                    : b.CacheHitRate >= 0.80 ? 3
                    : b.CacheHitRate >= 0.60 ? 2 : 1,
                HeatmapMetric.Calls => b.Calls <= 0 ? 0
                    : MapRatioToLevel(b.Calls / refMax),
                _ => MapRatioToLevel(b.TotalTokens / refMax)
            };
        }

        private static int MapRatioToLevel(double ratio)
        {
            if (ratio <= 0.0) return 0;
            if (ratio < 0.22) return 1;
            if (ratio < 0.52) return 2;
            if (ratio < 0.85) return 3;
            return 4;
        }

        private static Color GetLevelColor(int level)
        {
            bool light = DarkPalette.Current.IsLight;
            if (level < 0)
            {
                // 缓存命中率模式下的纯输出日（仅有输出无输入）：独立柔蓝灰标记，显著区别于空格与各级色阶
                return light
                    ? (DarkPalette.CurrentSkin == AppThemeSkin.WarmSand
                        ? Color.FromArgb(0x8D, 0x99, 0xAE)
                        : Color.FromArgb(0x94, 0xA3, 0xB8))
                    : Color.FromArgb(0x64, 0x74, 0x8B);
            }

            if (level == 0)
            {
                return light
                    ? (DarkPalette.CurrentSkin == AppThemeSkin.WarmSand
                        ? Color.FromArgb(0xEB, 0xE4, 0xD8)
                        : Color.FromArgb(0xE8, 0xED, 0xF4))
                    : DarkPalette.WithAlpha(DarkPalette.TextMuted, 38);
            }

            if (DarkPalette.CurrentSkin == AppThemeSkin.WarmSand)
            {
                return level switch
                {
                    1 => Color.FromArgb(0xE2, 0xB8, 0x7F),
                    2 => Color.FromArgb(0xD3, 0x91, 0x42),
                    3 => Color.FromArgb(0xB8, 0x66, 0x18),
                    _ => Color.FromArgb(0x7F, 0x3D, 0x0B)
                };
            }

            if (light)
            {
                return level switch
                {
                    1 => Color.FromArgb(0x7C, 0xE6, 0xA6),
                    2 => Color.FromArgb(0x34, 0xD3, 0x99),
                    3 => Color.FromArgb(0x05, 0x96, 0x69),
                    _ => Color.FromArgb(0x06, 0x5F, 0x46)
                };
            }

            return level switch
            {
                1 => Color.FromArgb(0x0D, 0x6B, 0x50),
                2 => Color.FromArgb(0x10, 0xA3, 0x72),
                3 => Color.FromArgb(0x34, 0xD3, 0x99),
                _ => Color.FromArgb(0x67, 0xE8, 0xF9)
            };
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _cardHovered = true; Invalidate(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            bool hitAlert = !_diagAlertRect.IsEmpty && _diagAlertRect.Contains(e.Location);
            if (hitAlert != _diagAlertHovered)
            {
                _diagAlertHovered = hitAlert;
                Invalidate();
            }

            if (hitAlert)
            {
                if (_hoveredCellIdx != -1)
                {
                    _hoveredCellIdx = -1;
                    Invalidate();
                }

                Cursor = Cursors.Hand;
                _toolTip.ShowDynamic(this, _diagAlertTooltip, Cursor.Position);
                return;
            }

            // [P2-04] 普通热力图区域与信息胶囊统一使用 Default 光标，仅可点击「查看数据源」警示胶囊使用 Hand
            Cursor = Cursors.Default;

            if (!_scopeBadgeRect.IsEmpty && _scopeBadgeRect.Contains(e.Location))
            {
                if (_hoveredCellIdx != -1)
                {
                    _hoveredCellIdx = -1;
                    Invalidate();
                }

                string toolNote = _toolFilterName is not null ? $"当前仅统计工具：{_toolFilterName}\n" : "统计工具：全部工具\n";
                _toolTip.ShowDynamic(
                    this,
                    $"近 52 周（364 自然日）活跃矩阵\n{toolNote}本卡片固定展示过去 364 个自然日的每日活跃度，不受顶部日期筛选影响。\n下方 24 小时高峰分布与统计范围纪录卡片会随顶部日期筛选实时同步。",
                    Cursor.Position);
                return;
            }

            if (!_legendRect.IsEmpty && _legendRect.Contains(e.Location))
            {
                if (_hoveredCellIdx != -1)
                {
                    _hoveredCellIdx = -1;
                    Invalidate();
                }

                _toolTip.ShowDynamic(this, BuildLegendTipText(), Cursor.Position);
                return;
            }

            int found = -1;
            for (int i = 0; i < _cells.Count; i++)
            {
                if (_cells[i].Rect.Contains(e.Location))
                {
                    found = i;
                    break;
                }
            }

            if (found != _hoveredCellIdx)
            {
                _hoveredCellIdx = found;
                Invalidate();
            }

            if (found >= 0 && found < _cells.Count)
            {
                _toolTip.ShowDynamic(this, BuildCellTipText(_cells[found]), Cursor.Position);
            }
            else
            {
                _toolTip.HideDynamic(this);
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left && !_diagAlertRect.IsEmpty && _diagAlertRect.Contains(e.Location))
            {
                OpenDataSourcesRequested?.Invoke();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _toolTip.HideDynamic(this);
            _cardHovered = false;
            _diagAlertHovered = false;
            _hoveredCellIdx = -1;
            Cursor = Cursors.Default;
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
            float topY = card.Y + DarkPalette.Sf(14f, dpi);
            float maxHeaderLeftW = Math.Max(120f, _metricBar.Left - padX - DarkPalette.Sf(12f, dpi));
            _scopeBadgeRect = RectangleF.Empty;
            _diagAlertRect = RectangleF.Empty;
            _legendRect = RectangleF.Empty;

            using (var titleFont = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold))
            using (var badgeFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                string titleStr = "近 52 周活跃度";
                float titleW = g.MeasureString(titleStr, titleFont, 260, sfMeasure).Width;
                float titleRowH = DarkPalette.Sf(20f, dpi);

                float badgeTextW = g.MeasureString(_scopeBadgeText, badgeFont, 180, sfMeasure).Width;
                float badgeW = badgeTextW + DarkPalette.Sf(14f, dpi);
                float badgeH = DarkPalette.Sf(18.5f, dpi);
                float badgeGap = DarkPalette.Sf(8f, dpi);

                float drawTitleW = Math.Min(titleW + DarkPalette.Sf(4f, dpi), maxHeaderLeftW);
                bool fitBadge = drawTitleW + badgeGap + badgeW <= maxHeaderLeftW;
                if (!fitBadge && maxHeaderLeftW > badgeW + DarkPalette.Sf(120f, dpi))
                {
                    drawTitleW = maxHeaderLeftW - badgeGap - badgeW;
                    fitBadge = true;
                }

                g.DrawString(titleStr, titleFont, titleBrush, new RectangleF(padX, topY, drawTitleW, titleRowH), sfL);
                if (fitBadge)
                {
                    _scopeBadgeRect = new RectangleF(padX + drawTitleW + badgeGap, topY + (titleRowH - badgeH) * 0.5f, badgeW, badgeH);
                    PaintScopePill(g, _scopeBadgeRect, _scopeBadgeText, DarkPalette.CacheHigh, badgeFont, dpi);
                }
            }

            // 副标题行：左侧明确 364 自然日与工具范围；右侧若存在 .jsonl.zst 跳过或来源不可用/警告，展示琥珀色可点击警示胶囊
            float subRowY = topY + DarkPalette.Sf(27f, dpi);
            float subRowH = DarkPalette.Sf(19f, dpi);
            float fullSubW = Math.Max(120f, card.Width - padX * 2f);
            float alertReservedW = 0f;

            if (_hasDiagAlert && !string.IsNullOrEmpty(_diagAlertText))
            {
                using var alertFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold);
                using var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
                float iconSpace = DarkPalette.Sf(14f, dpi);
                float pillPadX = DarkPalette.Sf(14f, dpi);
                float maxAlertW = Math.Max(DarkPalette.Sf(150f, dpi), fullSubW * 0.54f);

                string chosenAlert = _diagAlertText;
                float textW = g.MeasureString(chosenAlert, alertFont, 420, sfMeasure).Width;
                float alertW = iconSpace + textW + pillPadX;
                if (alertW > maxAlertW && !string.IsNullOrEmpty(_diagAlertShortText))
                {
                    chosenAlert = _diagAlertShortText;
                    textW = g.MeasureString(chosenAlert, alertFont, 320, sfMeasure).Width;
                    alertW = Math.Min(maxAlertW, iconSpace + textW + pillPadX);
                }
                else
                {
                    alertW = Math.Min(maxAlertW, alertW);
                }

                float alertH = DarkPalette.Sf(18.5f, dpi);
                _diagAlertRect = new RectangleF(card.Right - padX - alertW, subRowY + (subRowH - alertH) * 0.5f, alertW, alertH);
                PaintDiagnosticAlertPill(g, _diagAlertRect, chosenAlert, alertFont, _diagAlertHovered, dpi);
                alertReservedW = alertW + DarkPalette.Sf(10f, dpi);
            }

            using (var subFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                const string subText = "固定显示最近 364 天。日期筛选只影响下方分布和统计范围内的纪录。";
                g.DrawString(subText, subFont, subBrush, new RectangleF(padX, subRowY, Math.Max(80f, fullSubW - alertReservedW), subRowH), sfL);
            }

            if (_cells.Count == 0 || Width <= 40 || Height <= 40)
            {
                return;
            }

            // 顶部月份标签（动态 52-53 列 + 跨年 1 月年份标识 + 防重叠）与左侧固定星期缩写（一 / 三 / 五 / 日）
            using (var axisFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var axisBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfAxis = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                // 取每一列最上方真实存在的格子作为代表（第 0 列在非周一开窗时 Row=0 可能为空）
                var colTopCells = new Dictionary<int, HeatmapCell>(_cols);
                for (int i = 0; i < _cells.Count; i++)
                {
                    HeatmapCell c = _cells[i];
                    if (!colTopCells.TryGetValue(c.Col, out HeatmapCell existing) || c.Row < existing.Row)
                    {
                        colTopCells[c.Col] = c;
                    }
                }

                bool spansYears = _cells[0].Date.Year != _cells[^1].Date.Year;
                int lastMonth = -1;
                int lastLabeledYear = -1;
                float lastLabelRight = -100f;
                float monthY = _gridBounds.Y - DarkPalette.Sf(16.5f, dpi);

                for (int col = 0; col < _cols; col++)
                {
                    if (!colTopCells.TryGetValue(col, out HeatmapCell topCell))
                    {
                        continue;
                    }

                    int m = topCell.Date.Month;
                    int y = topCell.Date.Year;
                    if (col == 0 && colTopCells.TryGetValue(2, out HeatmapCell col2Cell) && col2Cell.Date.Month != m)
                    {
                        lastMonth = m;
                        lastLabeledYear = y;
                        continue;
                    }

                    if (m != lastMonth)
                    {
                        bool yearChanged = spansYears && (m == 1 || (lastLabeledYear != -1 && y != lastLabeledYear));
                        string label = yearChanged ? $"{y % 100:D2}/{m}月" : $"{m}月";
                        float lw = g.MeasureString(label, axisFont, 70, StringFormat.GenericTypographic).Width;
                        float drawX = Math.Min(topCell.Rect.X, Math.Max(padX, card.Right - padX - lw - DarkPalette.Sf(2f, dpi)));

                        if (drawX >= lastLabelRight + DarkPalette.Sf(9f, dpi))
                        {
                            g.DrawString(label, axisFont, axisBrush, new RectangleF(drawX, monthY, lw + 6f, DarkPalette.Sf(14f, dpi)), sfAxis);
                            lastLabelRight = drawX + lw;
                            lastLabeledYear = y;
                        }

                        lastMonth = m;
                    }
                }

                string[] weekLabels = ["一", "", "三", "", "五", "", "日"];
                float leftLabelX = Math.Max(padX, _gridBounds.X - DarkPalette.Sf(18f, dpi));
                for (int row = 0; row < 7; row += 2)
                {
                    var sample = _cells.FirstOrDefault(c => c.Row == row);
                    if (sample.Rect.Height > 0)
                    {
                        g.DrawString(weekLabels[row], axisFont, axisBrush, new RectangleF(leftLabelX, sample.Rect.Y + DarkPalette.Sf(0.4f, dpi), DarkPalette.Sf(16f, dpi), sample.Rect.Height), sfAxis);
                    }
                }
            }

            // 绘制动态 52-53 周圆角格子
            float cellRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 1.5f : 2.6f, dpi);
            using var zeroBorderPen = new Pen(DarkPalette.WithAlpha(DarkPalette.Border, DarkPalette.Current.IsLight ? 115 : 75), 0.7f);
            for (int i = 0; i < _cells.Count; i++)
            {
                var c = _cells[i];
                using var fill = new SolidBrush(GetLevelColor(c.Level));
                DarkPalette.FillRoundedRect(g, fill, c.Rect, cellRad);

                if (c.Level == 0)
                {
                    DarkPalette.DrawRoundedRect(g, zeroBorderPen, c.Rect, cellRad);
                }

                if (i == _hoveredCellIdx)
                {
                    using var halo = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 120), DarkPalette.Sf(3.0f, dpi));
                    DarkPalette.DrawRoundedRect(g, halo, RectangleF.Inflate(c.Rect, 1.0f, 1.0f), cellRad);
                    using var ring = new Pen(DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White, DarkPalette.Sf(1.5f, dpi));
                    DarkPalette.DrawRoundedRect(g, ring, RectangleF.Inflate(c.Rect, 0.7f, 0.7f), cellRad);
                }
            }

            // 无数据时在网格中央绘制柔和空状态提示胶囊
            if (_activeDaysCount == 0)
            {
                string emptyMsg = _snapshot is null
                    ? "正在等待首次本地日志扫描..."
                    : (_toolFilterName is not null
                        ? $"近 52 周暂无 {_toolFilterName} 的本地活跃记录"
                        : "近 52 周暂无本地 AI 编码活跃记录");
                using var eFont = DarkPalette.CreateUiPixelFont(11.0f, dpi, FontStyle.Regular);
                float ew = g.MeasureString(emptyMsg, eFont, 380, StringFormat.GenericTypographic).Width + DarkPalette.Sf(28f, dpi);
                float eh = DarkPalette.Sf(30f, dpi);
                var pill = new RectangleF(
                    _gridBounds.X + (_gridBounds.Width - ew) * 0.5f,
                    _gridBounds.Y + (_gridBounds.Height - eh) * 0.5f,
                    ew,
                    eh);
                using var pBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SurfaceElevated, DarkPalette.Current.IsLight ? 236 : 228));
                using var pBd = new Pen(DarkPalette.Border, 1f);
                using var pTxt = new SolidBrush(DarkPalette.TextSecondary);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, pBg, pill, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                DarkPalette.DrawRoundedRect(g, pBd, pill, DarkPalette.Sf(DarkPalette.ControlRadius, dpi));
                g.DrawString(emptyMsg, eFont, pTxt, pill, sfC);
            }

            // 底部栏：左侧最早有效记录 + 活跃天数 + 来源可用数 + 累计消耗；右侧清晰 5 档色阶图例（悬停显示真实阈值区间）
            float footY = card.Bottom - DarkPalette.Sf(24f, dpi);
            float footH = DarkPalette.Sf(18f, dpi);
            float legendW = PaintColorScaleLegend(g, card, footY, footH, dpi);

            string srcText = _totalSourcesCount > 0 ? $" · {_availableSourcesCount}/{_totalSourcesCount} 来源可用" : string.Empty;
            string earliestPart = _earliestActiveDate.HasValue
                ? $"最早记录 {_earliestActiveDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} · "
                : string.Empty;
            string fullStats = _activeDaysCount > 0
                ? $"{earliestPart}活跃 {_activeDaysCount} 天{srcText} · 累计 {FormatDisplayTokens(_yearTotalTokens, _unitMode)} · {_yearTotalCalls:N0} 次调用"
                : $"近 364 天累计 0 活跃天{srcText}";
            string compactStats = _activeDaysCount > 0
                ? $"{earliestPart}活跃 {_activeDaysCount} 天{srcText} · 累计 {FormatDisplayTokens(_yearTotalTokens, _unitMode)}"
                : $"近 364 天累计 0 活跃天{srcText}";

            float statsMaxW = Math.Max(80f, card.Width - padX * 2f - legendW - DarkPalette.Sf(12f, dpi));
            using (var stFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var stBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                float fullW = g.MeasureString(fullStats, stFont, 1000, StringFormat.GenericTypographic).Width;
                string drawStats = fullW <= statsMaxW ? fullStats : compactStats;
            if (g.MeasureString(drawStats, stFont, int.MaxValue, sfL).Width > statsMaxW)
                drawStats = $"活跃 {_activeDaysCount} 天{srcText} · 累计 {FormatDisplayTokens(_yearTotalTokens, _unitMode)}";
                g.DrawString(drawStats, stFont, stBrush, new RectangleF(padX, footY, statsMaxW, footH), sfL);
            }
        }

        private static void PaintDiagnosticAlertPill(
            Graphics g,
            RectangleF rect,
            string text,
            Font font,
            bool hovered,
            int dpi)
        {
            Color amber = DarkPalette.WarningAmber;
            int bgAlpha = hovered
                ? (DarkPalette.Current.IsLight ? 42 : 54)
                : (DarkPalette.Current.IsLight ? 24 : 32);
            int bdAlpha = hovered
                ? (DarkPalette.Current.IsLight ? 155 : 175)
                : (DarkPalette.Current.IsLight ? 95 : 115);

            float radius = DarkPalette.Current.ShowHudCorners ? DarkPalette.Sf(3f, dpi) : rect.Height * 0.5f;
            using var bg = new SolidBrush(DarkPalette.WithAlpha(amber, bgAlpha));
            using var bd = new Pen(DarkPalette.WithAlpha(amber, bdAlpha), 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, radius);
            DarkPalette.DrawRoundedRect(g, bd, rect, radius);

            // 左侧小三角感叹号图标
            float iconS = DarkPalette.Sf(9.2f, dpi);
            float ix = rect.X + DarkPalette.Sf(7f, dpi);
            float iy = rect.Y + (rect.Height - iconS) * 0.5f;
            PointF[] tri =
            [
                new PointF(ix + iconS * 0.5f, iy),
                new PointF(ix + iconS, iy + iconS),
                new PointF(ix, iy + iconS)
            ];
            using var iconPen = new Pen(amber, DarkPalette.Sf(1.25f, dpi)) { LineJoin = LineJoin.Round };
            g.DrawPolygon(iconPen, tri);
            using var dotBrush = new SolidBrush(amber);
            g.FillRectangle(dotBrush, ix + iconS * 0.5f - 0.55f, iy + iconS * 0.34f, 1.1f, iconS * 0.33f);
            g.FillEllipse(dotBrush, ix + iconS * 0.5f - 0.65f, iy + iconS * 0.76f, 1.3f, 1.3f);

            using var fg = new SolidBrush(amber);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            float tx = ix + iconS + DarkPalette.Sf(4.5f, dpi);
            g.DrawString(text, font, fg, new RectangleF(tx, rect.Y, Math.Max(20f, rect.Right - tx - DarkPalette.Sf(6f, dpi)), rect.Height), sf);
        }

        private float PaintColorScaleLegend(Graphics g, RectangleF card, float y, float h, int dpi)
        {
            float S(float value) => DarkPalette.Sf(value, dpi);
            bool cache = _metric == HeatmapMetric.CacheHit;
            bool calls = _metric == HeatmapMetric.Calls;
            string zero = calls ? "0 次" : "无记录";
            string low = cache ? "命中率低" : calls ? "调用少" : "用量低";
            string high = calls ? "多" : "高";
            bool roomy = card.Width >= S(820);
            using var font = DarkPalette.CreateUiPixelFont(roomy ? 12.5f : 12, dpi);
            using var text = new SolidBrush(DarkPalette.TextSecondary);
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
                { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var edge = new Pen(DarkPalette.WithAlpha(DarkPalette.Border, DarkPalette.Current.IsLight ? 150 : 90), .8f);
            float Measure(string label) => g.MeasureString(label, font, int.MaxValue, fmt).Width;
            float size = S(roomy ? 13 : 12);
            float gap = S(roomy ? 6 : 4);
            float radius = S(DarkPalette.Current.ShowHudCorners ? 1.5f : 2.5f);
            float specialW = cache ? size + gap + Measure("仅输出") + S(14) : 0;
            float width = size + gap + Measure(zero) + S(14) + specialW + Measure(low) + 4 * size + 5 * gap + Measure(high);
            float x = card.Right - S(18) - width;
            _legendRect = new RectangleF(x - gap, y - S(2), width + 2 * gap, h + S(4));
            void Label(string label)
            {
                float w = Measure(label);
                g.DrawString(label, font, text, new RectangleF(x, y, w + 2, h), fmt);
                x += w;
            }
            void Swatch(int level)
            {
                var box = new RectangleF(x, y + (h - size) / 2, size, size);
                using var fill = new SolidBrush(GetLevelColor(level));
                DarkPalette.FillRoundedRect(g, fill, box, radius);
                DarkPalette.DrawRoundedRect(g, edge, box, radius);
                x += size + gap;
            }

            Swatch(0);
            Label(zero);
            x += S(14);
            if (cache)
            {
                Swatch(-1);
                Label("仅输出");
                x += S(14);
            }
            Label(low);
            x += gap;
            for (int level = 1; level <= 4; level++) Swatch(level);
            Label(high);
            return width;
        }

        private string BuildLegendTipText()
        {
            if (_metric == HeatmapMetric.CacheHit)
            {
                return "缓存命中率色阶区间\n"
                    + "0 级（空格）：当日无记录\n"
                    + "柔蓝灰：当日仅有输出，无输入缓存命中率\n"
                    + "1 级：< 60%\n"
                    + "2 级：60% - 79.9%\n"
                    + "3 级：80% - 91.9%\n"
                    + "4 级：>= 92%";
            }

            if (_activeDaysCount == 0)
            {
                return _metric == HeatmapMetric.Calls
                    ? "调用次数色阶阈值\n当前近 364 天暂无活跃记录"
                    : "总 Token 色阶阈值\n当前近 364 天暂无活跃记录";
            }

            long t1 = Math.Max(1L, (long)Math.Ceiling(_p90Ref * 0.22));
            long t2 = Math.Max(t1 + 1L, (long)Math.Ceiling(_p90Ref * 0.52));
            long t3 = Math.Max(t2 + 1L, (long)Math.Ceiling(_p90Ref * 0.85));

            if (_metric == HeatmapMetric.Calls)
            {
                return $"调用次数色阶阈值（P90 基准：{(long)Math.Round(_p90Ref):N0} 次）\n"
                    + "0 级（空格）：0 次\n"
                    + $"1 级：1 - {Math.Max(1L, t1 - 1):N0} 次\n"
                    + $"2 级：{t1:N0} - {Math.Max(t1, t2 - 1):N0} 次\n"
                    + $"3 级：{t2:N0} - {Math.Max(t2, t3 - 1):N0} 次\n"
                    + $"4 级：>= {t3:N0} 次";
            }

            return $"总 Token 色阶阈值（P90 基准：{FormatDisplayTokens((long)Math.Round(_p90Ref), _unitMode)}）\n"
                + "0 级（空格）：0\n"
                + $"1 级：1 - {FormatDisplayTokens(Math.Max(1L, t1 - 1), _unitMode)}\n"
                + $"2 级：{FormatDisplayTokens(t1, _unitMode)} - {FormatDisplayTokens(Math.Max(t1, t2 - 1), _unitMode)}\n"
                + $"3 级：{FormatDisplayTokens(t2, _unitMode)} - {FormatDisplayTokens(Math.Max(t2, t3 - 1), _unitMode)}\n"
                + $"4 级：>= {FormatDisplayTokens(t3, _unitMode)}";
        }

        private string BuildCellTipText(HeatmapCell cell)
        {
            string dateStr = $"{cell.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({GetChineseWeekday(cell.Date.DayOfWeek)})";
            if (cell.Bucket is DailyBucketSummary b && b.TotalTokens > 0)
            {
                string toolName = b.DominantTool.HasValue ? DarkPalette.GetToolDisplayName(b.DominantTool.Value) : "-";
                string cacheLine = b.TotalInputTokens <= 0
                    ? $"缓存命中：--（当日仅有输出，无输入缓存命中率） · 调用 {b.Calls:N0} 次"
                    : $"缓存命中：{TokenAggregatorService.FormatPercent(b.CacheHitRate)} · 调用 {b.Calls:N0} 次";
                return $"{dateStr}\n"
                    + $"总消耗：{FormatDisplayTokens(b.TotalTokens, _unitMode)}（输出 {FormatDisplayTokens(b.OutputTokens, _unitMode)}）\n"
                    + $"{cacheLine}\n"
                    + $"预估费用：{FormatUsdDetailed(b.EstimatedCostUsd)} · 缓存已省 {FormatUsdDetailed(b.CacheSavedUsd)}\n"
                    + $"主力工具：{toolName}";
            }

            return $"{dateStr}\n当日无 AI 编码 Token 记录";
        }
    }

    // ==================== 下方左侧：24 小时编码高峰分布卡 ====================

    private sealed class PeakHoursBarCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string _rangeLabel = "今日";
        private string _fullScopeText = "今日";
        private RectangleF _plotRect;
        private int _hoveredHour = -1;
        private bool _cardHovered;

        public PeakHoursBarCard(ThemedToolTip sharedToolTip)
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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, string rangeLabel, string fullScopeText)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _rangeLabel = rangeLabel;
            _fullScopeText = fullScopeText;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _cardHovered = true; Invalidate(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = -1;
            if (_plotRect.Width > 10f && _plotRect.Contains(e.Location))
            {
                next = Math.Clamp((int)((e.X - _plotRect.X) / (_plotRect.Width / 24f)), 0, 23);
            }

            if (next != _hoveredHour)
            {
                _hoveredHour = next;
                Invalidate();
            }

            var hours = _snapshot?.Analytics?.ByHour;
            if (next >= 0 && next < 24 && hours is { Count: 24 })
            {
                if (next >= ChartPresentation.VisibleHours(_snapshot, hours))
                {
                    _toolTip.ShowDynamic(this, ChartPresentation.FutureTip(next), Cursor.Position);
                    return;
                }
                long maxVal = 0;
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxVal) maxVal = hours[h].TotalTokens;
                }

                if (maxVal > 0)
                {
                    var hd = hours[next];
                    int pct = (int)Math.Round(hd.TotalTokens * 100.0 / maxVal);
                    var toolParts = new List<string>(4);
                    if (hd.AntigravityTokens > 0) toolParts.Add($"AGY {FormatDisplayTokens(hd.AntigravityTokens, _unitMode)}");
                    if (hd.CodexTokens > 0) toolParts.Add($"Codex {FormatDisplayTokens(hd.CodexTokens, _unitMode)}");
                    if (hd.DshTokens > 0) toolParts.Add($"dsh {FormatDisplayTokens(hd.DshTokens, _unitMode)}");
                    if (hd.ClaudeCodeTokens > 0) toolParts.Add($"Claude {FormatDisplayTokens(hd.ClaudeCodeTokens, _unitMode)}");
                    string toolLine = toolParts.Count > 0 ? $"\n工具分布：{string.Join(" · ", toolParts)}" : string.Empty;

                    string tip = $"{hd.Hour:D2}:00 - {hd.Hour:D2}:59（{_fullScopeText}）\n"
                        + $"活跃度：{pct}% · 总消耗 {FormatDisplayTokens(hd.TotalTokens, _unitMode)}\n"
                        + $"输出：{FormatDisplayTokens(hd.OutputTokens, _unitMode)} · 调用 {hd.Calls:N0} 次 · 命中 {TokenAggregatorService.FormatPercent(hd.CacheHitRate)}"
                        + toolLine;
                    _toolTip.ShowDynamic(this, tip, Cursor.Position);
                    return;
                }
            }

            _toolTip.HideDynamic(this);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _toolTip.HideDynamic(this);
            _cardHovered = false;
            _hoveredHour = -1;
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
            float topY = card.Y + DarkPalette.Sf(14f, dpi);
            float innerW = Math.Max(100f, card.Width - padX * 2f);

            var hours = _snapshot?.Analytics?.ByHour;
            FindPeakAndGoldenWindow(hours, out int peakHour, out int goldenStart);
            string goldenText = peakHour >= 0
                ? (goldenStart >= 0
                    ? $"峰值 {peakHour:D2}:00 · 活跃窗 {goldenStart:D2}:00-{(goldenStart + 3) % 24:D2}:00"
                    : $"单时峰值 {peakHour:D2}:00")
                : "黄金时段：暂无";

            string scopeBadge = $"{_fullScopeText}";

            using (var titleFont = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var badgeFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
            using (var goldFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
            using (var goldBrush = new SolidBrush(DarkPalette.CyanAccent))
            using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                float row1H = DarkPalette.Sf(20f, dpi);
                string titleStr = "24 小时分布";
                float titleW = g.MeasureString(titleStr, titleFont, 220, sfMeasure).Width + DarkPalette.Sf(4f, dpi);
                float goldW = g.MeasureString(goldenText, goldFont, 320, sfMeasure).Width + DarkPalette.Sf(6f, dpi);

                bool goldOnRow1 = titleW + goldW + DarkPalette.Sf(12f, dpi) <= innerW;
                if (goldOnRow1)
                {
                    g.DrawString(titleStr, titleFont, titleBrush, new RectangleF(padX, topY, Math.Max(80f, innerW - goldW - DarkPalette.Sf(8f, dpi)), row1H), sfL);
                    g.DrawString(goldenText, goldFont, goldBrush, new RectangleF(card.Right - padX - goldW, topY, goldW, row1H), sfR);
                }
                else
                {
                    g.DrawString(titleStr, titleFont, titleBrush, new RectangleF(padX, topY, innerW, row1H), sfL);
                }

                // 第二行：清晰的统计范围徽章（+ 窄屏时右侧顺排黄金时段）
                float row2Y = topY + row1H + DarkPalette.Sf(4f, dpi);
                float badgeH = DarkPalette.Sf(19f, dpi);
                float maxBadgeW = goldOnRow1 ? innerW : Math.Max(DarkPalette.Sf(120f, dpi), innerW - Math.Min(goldW, innerW * 0.48f) - DarkPalette.Sf(8f, dpi));
                float badgeW = Math.Min(maxBadgeW, g.MeasureString(scopeBadge, badgeFont, 360, sfMeasure).Width + DarkPalette.Sf(14f, dpi));
                var badgeRect = new RectangleF(padX, row2Y, badgeW, badgeH);
                PaintScopePill(g, badgeRect, scopeBadge, DarkPalette.Accent, badgeFont, dpi);

                if (!goldOnRow1)
                {
                    float gx = badgeRect.Right + DarkPalette.Sf(8f, dpi);
                    float gw = Math.Max(40f, card.Right - padX - gx);
                    g.DrawString(goldenText, goldFont, goldBrush, new RectangleF(gx, row2Y, gw, badgeH), sfR);
                }
            }

            long maxVal = 0;
            if (hours is { Count: 24 })
            {
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxVal) maxVal = hours[h].TotalTokens;
                }
            }

            long unknownHourTokens = _snapshot?.Analytics?.UnknownHourTokens ?? 0;
            bool showUnknownNote = maxVal > 0 && unknownHourTokens > 0;

            using var yFont = DarkPalette.CreateUiPixelFont(12.5f, dpi);
            string highTick = FormatDisplayTokens(maxVal, _unitMode);
            string midTick = FormatDisplayTokens(maxVal / 2, _unitMode);
            float yAxisW = ChartPresentation.AxisWidth(g, yFont, dpi, highTick, midTick);
            float plotTop = card.Y + DarkPalette.Sf(68f, dpi);
            float plotBottom = card.Bottom - DarkPalette.Sf(showUnknownNote ? 46f : 30f, dpi);
            _plotRect = new RectangleF(padX + yAxisW, plotTop, Math.Max(60f, card.Width - padX * 2f - yAxisW), Math.Max(48f, plotBottom - plotTop));

            // 辅助虚线 + 极简 Y 轴刻度（50% / 100%）
            using (var gridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 56 : 36), 1f) { DashPattern = [3f, 4f] })
            using (var yBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfY = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float gyTop = _plotRect.Top + DarkPalette.Sf(6f, dpi);
                float gyMid = _plotRect.Bottom - (_plotRect.Bottom - gyTop) * 0.5f;
                g.DrawLine(gridPen, _plotRect.Left, gyMid, _plotRect.Right, gyMid);
                g.DrawLine(gridPen, _plotRect.Left, gyTop, _plotRect.Right, gyTop);

                if (maxVal > 0)
                {
                    g.DrawString(highTick, yFont, yBrush, new RectangleF(padX, gyTop - DarkPalette.Sf(10f, dpi), yAxisW - DarkPalette.Sf(7f, dpi), DarkPalette.Sf(20f, dpi)), sfY);
                    g.DrawString(midTick, yFont, yBrush, new RectangleF(padX, gyMid - DarkPalette.Sf(10f, dpi), yAxisW - DarkPalette.Sf(7f, dpi), DarkPalette.Sf(20f, dpi)), sfY);
                }
                g.DrawString("0", yFont, yBrush, new RectangleF(padX, _plotRect.Bottom - DarkPalette.Sf(10f, dpi), yAxisW - DarkPalette.Sf(7f, dpi), DarkPalette.Sf(20f, dpi)), sfY);
            }

            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, _plotRect.Left, _plotRect.Bottom, _plotRect.Right, _plotRect.Bottom);
            }

            float stepX = _plotRect.Width / 24f;
            float gap = Math.Max(2f, stepX * 0.24f);
            float barW = Math.Max(DarkPalette.Sf(4f, dpi), stepX - gap);

            if (hours is { Count: 24 } && maxVal > 0)
            {
                // 活跃 3 小时黄金窗柔和底带（完整支持 22:00-01:00 / 23:00-02:00 跨午夜双段底带）
                if (goldenStart >= 0)
                {
                    using var bandBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 24 : 20));
                    float bandRad = DarkPalette.Sf(5f, dpi);
                    if (goldenStart <= 21)
                    {
                        var bandRect = new RectangleF(_plotRect.X + goldenStart * stepX, _plotRect.Top, stepX * 3f, _plotRect.Height);
                        DarkPalette.FillRoundedRect(g, bandBrush, bandRect, bandRad);
                    }
                    else
                    {
                        int tailHours = 24 - goldenStart;
                        int headHours = 3 - tailHours;
                        var tailRect = new RectangleF(_plotRect.X + goldenStart * stepX, _plotRect.Top, stepX * tailHours, _plotRect.Height);
                        var headRect = new RectangleF(_plotRect.X, _plotRect.Top, stepX * headHours, _plotRect.Height);
                        DarkPalette.FillRoundedRect(g, bandBrush, tailRect, bandRad);
                        DarkPalette.FillRoundedRect(g, bandBrush, headRect, bandRad);
                    }
                }

                int visibleHours = ChartPresentation.VisibleHours(_snapshot, hours);
                ChartPresentation.DrawFuture(g, _plotRect, visibleHours, _hoveredHour, dpi);

                // 只有已到达的零用量时段才画底部短线。
                if (_hoveredHour >= 0 && _hoveredHour < visibleHours)
                {
                    var colRect = new RectangleF(_plotRect.X + _hoveredHour * stepX, _plotRect.Top, stepX, _plotRect.Height);
                    using var hovCol = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextPrimary, DarkPalette.Current.IsLight ? 14 : 16));
                    DarkPalette.FillRoundedRect(g, hovCol, colRect, DarkPalette.Sf(4f, dpi));
                }

                float maxBarH = Math.Max(8f, _plotRect.Height - DarkPalette.Sf(6f, dpi));
                for (int h = 0; h < visibleHours; h++)
                {
                    long val = hours[h].TotalTokens;
                    double ratio = (double)val / maxVal;
                    float bh = val > 0 ? Math.Max(DarkPalette.Sf(4f, dpi), (float)(ratio * maxBarH)) : DarkPalette.Sf(2.5f, dpi);
                    float bx = _plotRect.X + h * stepX + gap * 0.5f;
                    var barRect = new RectangleF(bx, _plotRect.Bottom - bh, barW, bh);

                    bool isPeak = ratio >= 0.80;
                    bool inGolden = goldenStart >= 0 && (((h - goldenStart + 24) % 24) < 3);
                    bool isHov = h == _hoveredHour;
                    float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 1.5f : 3.2f, dpi);

                    if (isPeak)
                    {
                        using var grad = new LinearGradientBrush(barRect, DarkPalette.CyanAccent, DarkPalette.Accent, LinearGradientMode.Vertical);
                        DarkPalette.FillRoundedRect(g, grad, barRect, rad);
                    }
                    else if (inGolden && val > 0)
                    {
                        using var b = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CyanAccent, isHov ? 240 : (DarkPalette.Current.IsLight ? 185 : 175)));
                        DarkPalette.FillRoundedRect(g, b, barRect, rad);
                    }
                    else
                    {
                        int alpha = isHov ? 225 : (val > 0 ? (DarkPalette.Current.IsLight ? 132 : 118) : (DarkPalette.Current.IsLight ? 68 : 40));
                        using var b = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, alpha));
                        DarkPalette.FillRoundedRect(g, b, barRect, rad);
                    }

                    if (isHov && val > 0)
                    {
                        using var ring = new Pen(DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White, 1.1f);
                        DarkPalette.DrawRoundedRect(g, ring, barRect, rad);
                    }
                }
            }
            else
            {
                string emptyMsg = unknownHourTokens > 0
                    ? $"范围「{_rangeLabel}」仅有按日汇总记录（{FormatDisplayTokens(unknownHourTokens, _unitMode)}），暂无小时级明细"
                    : $"统计范围「{_rangeLabel}」暂无 24 小时活跃记录";
                using var emptyFont = DarkPalette.CreateUiPixelFont(11.0f, dpi, FontStyle.Regular);
                using var emptyBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(emptyMsg, emptyFont, emptyBrush, _plotRect, sfC);
            }

            // X 轴整点标注
            int[] ticks = [0, 6, 12, 18, 23];
            using (var axFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var axBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                float ly = _plotRect.Bottom + DarkPalette.Sf(4f, dpi);
                foreach (int h in ticks)
                {
                    float cx = _plotRect.X + h * stepX + stepX * 0.5f;
                    g.DrawString($"{h:D2}:00", axFont, axBrush, new RectangleF(cx - DarkPalette.Sf(23f, dpi), ly, DarkPalette.Sf(46f, dpi), DarkPalette.Sf(17f, dpi)), sfC);
                }
            }

            // 部分记录无小时明细时常驻底部提示，绝不静默丢弃解释
            if (showUnknownNote)
            {
                float noteY = card.Bottom - DarkPalette.Sf(21f, dpi);
                float noteH = DarkPalette.Sf(16f, dpi);
                float dotD = DarkPalette.Sf(5.2f, dpi);
                using var dotBrush = new SolidBrush(DarkPalette.WarningAmber);
                g.FillEllipse(dotBrush, padX, noteY + (noteH - dotD) * 0.5f, dotD, dotD);

                string unknownNote = $"另有 {FormatDisplayTokens(unknownHourTokens, _unitMode)} 仅按日汇总（无小时明细）";
                using var noteFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
                using var noteBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfNote = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                float tx = padX + dotD + DarkPalette.Sf(6f, dpi);
                g.DrawString(unknownNote, noteFont, noteBrush, new RectangleF(tx, noteY, Math.Max(60f, card.Right - padX - tx), noteH), sfNote);
            }
        }

        private static void FindPeakAndGoldenWindow(IReadOnlyList<HourlyBucketSummary>? hours, out int peakHour, out int goldenStart)
        {
            peakHour = -1;
            goldenStart = -1;
            if (hours is not { Count: 24 })
            {
                return;
            }

            long maxOne = 0;
            for (int h = 0; h < 24; h++)
            {
                if (hours[h].TotalTokens > maxOne)
                {
                    maxOne = hours[h].TotalTokens;
                    peakHour = h;
                }
            }

            // 循环遍历 0..23，支持 22:00-01:00 / 23:00-02:00 跨午夜 3 小时活跃窗
            long bestSum = 0;
            for (int start = 0; start < 24; start++)
            {
                long sum3 = hours[start].TotalTokens + hours[(start + 1) % 24].TotalTokens + hours[(start + 2) % 24].TotalTokens;
                if (sum3 > bestSum)
                {
                    bestSum = sum3;
                    goldenStart = start;
                }
            }

            if (bestSum <= 0)
            {
                goldenStart = -1;
            }
        }
    }

    // ==================== 下方右侧：4 项个人纪录统计卡 ====================

    private enum RecordIconKind
    {
        Flame,
        Bolt,
        Gem,
        Summary
    }

    private sealed class RecordStatCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private readonly RecordIconKind _iconKind;
        private readonly string _title;
        private string _value = "--";
        private string _subtitle = string.Empty;
        private string _scopeTag = string.Empty;
        private Color _accentColor = DarkPalette.Accent;
        private bool _compactValueFont;
        private bool _hovered;

        public RecordStatCard(RecordIconKind iconKind, string title, ThemedToolTip sharedToolTip)
        {
            _iconKind = iconKind;
            _title = title;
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

        public void UpdateCard(
            string value,
            string subtitle,
            Color accentColor,
            string scopeTag = "",
            bool compactValueFont = false,
            string? tooltip = null)
        {
            _value = value;
            _subtitle = subtitle;
            _accentColor = accentColor;
            _scopeTag = scopeTag;
            _compactValueFont = compactValueFont;
            _toolTip.SetToolTip(this, tooltip ?? string.Empty);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _hovered);

            float padX = DarkPalette.Sf(15f, dpi);
            float padY = DarkPalette.Sf(12f, dpi);
            bool compactCard = card.Width < DarkPalette.S(255f, dpi);
            float badgeS = DarkPalette.Sf(compactCard ? 34f : 40f, dpi);
            var badgeRect = new RectangleF(card.Right - padX - badgeS, card.Y + padY, badgeS, badgeS);

            using (var fill = new SolidBrush(DarkPalette.WithAlpha(_accentColor, DarkPalette.Current.IsLight ? 22 : 32)))
            using (var pen = new Pen(DarkPalette.WithAlpha(_accentColor, DarkPalette.Current.IsLight ? 82 : 84), 1f))
            {
                float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 4f : 11f, dpi);
                DarkPalette.FillRoundedRect(g, fill, badgeRect, rad);
                DarkPalette.DrawRoundedRect(g, pen, badgeRect, rad);
            }

            PaintRecordVectorIcon(g, badgeRect, _iconKind, _accentColor, dpi);

            float topMaxW = Math.Max(60f, badgeRect.Left - (card.X + padX) - DarkPalette.Sf(8f, dpi));
            float fullInnerW = Math.Max(60f, card.Width - padX * 2f);
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 标题行 + 紧凑范围角标
            using (var titleFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var tagFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            {
                float titleW = g.MeasureString(_title, titleFont, 200, sfMeasure).Width;
                float tagW = !string.IsNullOrEmpty(_scopeTag)
                    ? g.MeasureString(_scopeTag, tagFont, 90, sfMeasure).Width + DarkPalette.Sf(9f, dpi)
                    : 0f;
                float tagGap = DarkPalette.Sf(5f, dpi);
                float rowH = DarkPalette.Sf(16f, dpi);

                bool showTagInline = tagW > 0f && titleW + tagGap + tagW <= topMaxW;
                g.DrawString(_title, titleFont, titleBrush, new RectangleF(card.X + padX, card.Y + padY, showTagInline ? titleW + 2f : topMaxW, rowH), sfL);

                if (showTagInline)
                {
                    float th = DarkPalette.Sf(15f, dpi);
                    var tagRect = new RectangleF(card.X + padX + titleW + tagGap, card.Y + padY + (rowH - th) * 0.5f, tagW, th);
                    Color tagCol = _scopeTag == "近52周" ? DarkPalette.CacheHigh : DarkPalette.Accent;
                    PaintScopePill(g, tagRect, _scopeTag, tagCol, tagFont, dpi);
                }
            }

            // 主数值
            float valTop = card.Y + padY + DarkPalette.Sf(20f, dpi);
            float valMaxW = Math.Max(60f, badgeRect.Left - (card.X + padX) - DarkPalette.Sf(8f, dpi));
            float valPx = _compactValueFont ? (compactCard ? 14.5f : 16.0f) : (compactCard ? 19.5f : 22.0f);
            using (var probe = DarkPalette.CreateUiPixelFont(valPx, dpi, FontStyle.Bold))
            {
                float mw = g.MeasureString(_value, probe, 400, StringFormat.GenericTypographic).Width;
                if (mw > valMaxW && mw > 1f)
                {
                    valPx = Math.Max(11.5f, valPx * (valMaxW / mw));
                }
            }

            using (var valFont = DarkPalette.CreateUiPixelFont(valPx, dpi, FontStyle.Bold))
            using (var valBrush = new SolidBrush(_accentColor))
            {
                g.DrawString(_value, valFont, valBrush, new RectangleF(card.X + padX - DarkPalette.Sf(0.8f, dpi), valTop, valMaxW + 2f, DarkPalette.Sf(28f, dpi)), sfL);
            }

            // 底部副标题（横跨整张卡片宽度，充分利用空间防截断）
            using (var subFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString(_subtitle, subFont, subBrush, new RectangleF(card.X + padX, card.Bottom - DarkPalette.Sf(25f, dpi), fullInnerW, DarkPalette.Sf(16f, dpi)), sfL);
            }
        }

        private static void PaintRecordVectorIcon(Graphics g, RectangleF box, RecordIconKind kind, Color color, int dpi)
        {
            float cx = box.X + box.Width * 0.5f;
            float cy = box.Y + box.Height * 0.5f;
            float s = box.Width * 0.25f;
            using var pen = new Pen(color, Math.Max(1.5f, DarkPalette.Sf(1.85f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            switch (kind)
            {
                case RecordIconKind.Flame:
                {
                    PointF[] outer =
                    [
                        new(cx + s * 0.14f, cy - s * 1.12f),
                        new(cx + s * 0.72f, cy - s * 0.36f),
                        new(cx + s * 0.94f, cy + s * 0.28f),
                        new(cx + s * 0.60f, cy + s * 0.92f),
                        new(cx, cy + s * 1.06f),
                        new(cx - s * 0.66f, cy + s * 0.88f),
                        new(cx - s * 0.92f, cy + s * 0.22f),
                        new(cx - s * 0.56f, cy - s * 0.42f),
                        new(cx - s * 0.24f, cy - s * 0.08f)
                    ];
                    g.DrawClosedCurve(pen, outer, 0.36f, FillMode.Winding);

                    PointF[] inner =
                    [
                        new(cx + s * 0.04f, cy + s * 0.08f),
                        new(cx + s * 0.38f, cy + s * 0.54f),
                        new(cx, cy + s * 0.86f),
                        new(cx - s * 0.36f, cy + s * 0.54f)
                    ];
                    g.DrawClosedCurve(pen, inner, 0.42f, FillMode.Winding);
                    break;
                }
                case RecordIconKind.Bolt:
                {
                    PointF[] pts =
                    [
                        new(cx + s * 0.12f, cy - s * 1.10f),
                        new(cx - s * 0.72f, cy + s * 0.08f),
                        new(cx - s * 0.02f, cy + s * 0.08f),
                        new(cx - s * 0.18f, cy + s * 1.10f),
                        new(cx + s * 0.72f, cy - s * 0.08f),
                        new(cx + s * 0.02f, cy - s * 0.08f)
                    ];
                    g.DrawPolygon(pen, pts);
                    break;
                }
                case RecordIconKind.Gem:
                {
                    PointF[] outer =
                    [
                        new(cx - s * 0.62f, cy - s * 0.78f),
                        new(cx + s * 0.62f, cy - s * 0.78f),
                        new(cx + s * 1.05f, cy - s * 0.15f),
                        new(cx, cy + s * 1.02f),
                        new(cx - s * 1.05f, cy - s * 0.15f)
                    ];
                    g.DrawPolygon(pen, outer);
                    g.DrawLine(pen, cx - s * 1.0f, cy - s * 0.15f, cx + s * 1.0f, cy - s * 0.15f);
                    break;
                }
                case RecordIconKind.Summary:
                {
                    // 三柱上升脉冲统计图标
                    float baseY = cy + s * 0.86f;
                    g.DrawLine(pen, cx - s * 0.78f, baseY, cx - s * 0.78f, cy + s * 0.16f);
                    g.DrawLine(pen, cx, baseY, cx, cy - s * 0.44f);
                    g.DrawLine(pen, cx + s * 0.78f, baseY, cx + s * 0.78f, cy - s * 0.92f);
                    g.DrawLine(pen, cx - s * 1.02f, baseY + s * 0.18f, cx + s * 1.02f, baseY + s * 0.18f);
                    break;
                }
            }
        }
    }

    private sealed class HeatmapSlimScrollBar : Control
    {
        private int _contentHeight;
        private int _viewportHeight;
        private int _scrollOffset;
        private RectangleF _thumbRect;
        private bool _hovered;
        private bool _dragging;
        private float _dragGrabOffset;

        public event Action<int>? ScrollChanged;

        public HeatmapSlimScrollBar()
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
            if (maxScroll <= 0) { _thumbRect = RectangleF.Empty; return; }

            float padY = DarkPalette.Sf(4f, dpi);
            float trackH = Math.Max(20f, Height - padY * 2f);
            float thumbW = DarkPalette.Sf(5.5f, dpi);
            float thumbX = (Width - thumbW) * 0.5f;
            float minThumbH = Math.Min(trackH, DarkPalette.Sf(34f, dpi));
            float thumbH = Math.Clamp(trackH * ((float)_viewportHeight / _contentHeight), minThumbH, trackH);
            float thumbY = padY + (trackH - thumbH) * ((float)_scrollOffset / maxScroll);
            _thumbRect = new RectangleF(thumbX, thumbY, thumbW, thumbH);

            Color color = _dragging
                ? DarkPalette.Accent
                : (_hovered
                    ? DarkPalette.BorderHover
                    : DarkPalette.Current.ShowHudCorners
                        ? DarkPalette.WithAlpha(DarkPalette.Accent, 130)
                        : DarkPalette.WithAlpha(DarkPalette.TextMuted, 110));
            using var brush = new SolidBrush(color);
            DarkPalette.FillRoundedRect(g, brush, _thumbRect, thumbW * 0.5f);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (!_dragging) { _hovered = false; Invalidate(); } }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _thumbRect.IsEmpty) return;
            if (_thumbRect.Contains(e.Location)) { _dragging = true; _dragGrabOffset = e.Y - _thumbRect.Y; Capture = true; Invalidate(); }
            else JumpTo(e.Y - _thumbRect.Height * 0.5f);
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (_dragging) JumpTo(e.Y - _dragGrabOffset); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (_dragging) { _dragging = false; Capture = false; _hovered = ClientRectangle.Contains(e.Location); Invalidate(); } }

        private void JumpTo(float top)
        {
            int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
            if (maxScroll <= 0) return;
            float padY = DarkPalette.Sf(4f, DeviceDpi);
            float travel = Math.Max(1f, Height - padY * 2f - _thumbRect.Height);
            int target = (int)Math.Round(Math.Clamp((top - padY) / travel, 0f, 1f) * maxScroll);
            if (target != _scrollOffset) { _scrollOffset = target; Invalidate(); ScrollChanged?.Invoke(target); }
        }
    }
}
