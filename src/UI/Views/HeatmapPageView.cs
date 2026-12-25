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

public enum HeatmapMetric
{
    Tokens,
    CacheHit,
    Calls
}

/// <summary>
/// 页签 2：52 周 AI 算力贡献热力图 + 24 小时编码高峰分布 + 真实个人纪录卡。
/// 全部数据直连阶段 2 真实日桶与小时桶，支持平滑垂直滚动与 840px 窄屏自适应。
/// </summary>
public sealed class HeatmapPageView : Panel
{
    private readonly ContributionMatrixCard _matrixCard;
    private readonly PeakHoursBarCard _peakHoursCard;
    private readonly RecordStatCard _streakCard;
    private readonly RecordStatCard _peakDayCard;
    private readonly RecordStatCard _topModelCard;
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
        _peakHoursCard = new PeakHoursBarCard(sharedToolTip);
        _streakCard = new RecordStatCard(RecordIconKind.Flame, "最长连续编码");
        _peakDayCard = new RecordStatCard(RecordIconKind.Bolt, "单日最高消耗峰值");
        _topModelCard = new RecordStatCard(RecordIconKind.Gem, "最省钱主力模型");

        _scrollBar = new HeatmapSlimScrollBar { Visible = false };
        _scrollBar.ScrollChanged += SetScrollOffset;

        Controls.AddRange([_scrollBar, _matrixCard, _peakHoursCard, _streakCard, _peakDayCard, _topModelCard]);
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

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
    {
        _layoutSuspended = true;
        try
        {
            _matrixCard.UpdateData(snap, unitMode);
            _peakHoursCard.UpdateData(snap, unitMode);

            var a = snap?.Analytics;
            if (a is null)
            {
                _streakCard.UpdateCard("-- 天", "当前连击: 0 天", DarkPalette.CacheHigh);
                _peakDayCard.UpdateCard("--", "暂无历史单日记录", DarkPalette.ToolAntigravity);
                _topModelCard.UpdateCard("--", "暂无缓存节省记录", DarkPalette.ToolDsh);
            }
            else
            {
                string curStreakNote = a.CurrentStreakDays > 0
                    ? $"当前连击: {a.CurrentStreakDays} 天 · 近一年活跃 {a.DailyHistory.Count} 天"
                    : $"近一年累计活跃 {a.DailyHistory.Count} 天";
                _streakCard.UpdateCard($"{a.LongestStreakDays} 天", curStreakNote, DarkPalette.CacheHigh);

                if (a.PeakDay is DailyBucketSummary pk)
                {
                    string domTool = pk.DominantTool.HasValue ? DarkPalette.GetToolDisplayName(pk.DominantTool.Value) : "-";
                    _peakDayCard.UpdateCard(
                        FormatDisplayTokens(pk.TotalTokens, unitMode),
                        $"{pk.DateKey} · 主力 {domTool} · {pk.Calls:N0} 次调用",
                        DarkPalette.ToolAntigravity);
                }
                else
                {
                    _peakDayCard.UpdateCard("0", "暂无历史单日记录", DarkPalette.ToolAntigravity);
                }

                if (!string.IsNullOrWhiteSpace(a.TopSavingModelName))
                {
                    _topModelCard.UpdateCard(
                        a.TopSavingModelName,
                        $"缓存命中 {TokenAggregatorService.FormatPercent(a.TopSavingModelCacheRate)} · 累计省 {ModelPricingService.FormatUsd(a.TopSavingModelSavedUsd)}",
                        DarkPalette.ToolDsh,
                        compactValueFont: true);
                }
                else
                {
                    _topModelCard.UpdateCard("--", "暂无缓存节省记录", DarkPalette.ToolDsh, compactValueFont: true);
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
        _matrixCard.ApplyTheme();
        _peakHoursCard.Invalidate();
        _streakCard.Invalidate();
        _peakDayCard.Invalidate();
        _topModelCard.Invalidate();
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
            (_topModelCard, _baseTopModelTop - off)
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
        int gap = DarkPalette.S(14f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);

        bool stacked = w < DarkPalette.S(920f, dpi);
        int matrixH = DarkPalette.S(stacked ? 206f : 252f, dpi);
        int recCardH = DarkPalette.S(92f, dpi);
        int recGap = DarkPalette.S(10f, dpi);
        int recordsTotalH = recCardH * 3 + recGap * 2;
        int peakH = stacked ? DarkPalette.S(256f, dpi) : recordsTotalH;

        int totalH = stacked
            ? matrixH + gap + peakH + gap + recordsTotalH + DarkPalette.S(6f, dpi)
            : matrixH + gap + peakH + DarkPalette.S(6f, dpi);

        bool needScroll = totalH > h;
        int contentW = needScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;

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

        int baseY = 0;
        _baseMatrixTop = baseY;
        _matrixCard.Bounds = new Rectangle(0, _baseMatrixTop - _scrollOffset, contentW, matrixH);
        baseY += matrixH + gap;

        if (stacked)
        {
            _basePeakTop = baseY;
            _peakHoursCard.Bounds = new Rectangle(0, _basePeakTop - _scrollOffset, contentW, peakH);
            baseY += peakH + gap;
            _baseStreakTop = baseY;
            _streakCard.Bounds = new Rectangle(0, _baseStreakTop - _scrollOffset, contentW, recCardH);
            baseY += recCardH + recGap;
            _basePeakDayTop = baseY;
            _peakDayCard.Bounds = new Rectangle(0, _basePeakDayTop - _scrollOffset, contentW, recCardH);
            baseY += recCardH + recGap;
            _baseTopModelTop = baseY;
            _topModelCard.Bounds = new Rectangle(0, _baseTopModelTop - _scrollOffset, contentW, recCardH);
        }
        else
        {
            int leftW = (int)Math.Round((contentW - gap) * 0.585f);
            int rightW = Math.Max(220, contentW - leftW - gap);
            int rightX = leftW + gap;

            _basePeakTop = baseY;
            _baseStreakTop = baseY;
            _basePeakDayTop = baseY + recCardH + recGap;
            _baseTopModelTop = baseY + (recCardH + recGap) * 2;

            _peakHoursCard.Bounds = new Rectangle(0, _basePeakTop - _scrollOffset, leftW, peakH);
            _streakCard.Bounds = new Rectangle(rightX, _baseStreakTop - _scrollOffset, rightW, recCardH);
            _peakDayCard.Bounds = new Rectangle(rightX, _basePeakDayTop - _scrollOffset, rightW, recCardH);
            _topModelCard.Bounds = new Rectangle(rightX, _baseTopModelTop - _scrollOffset, rightW, recCardH);
        }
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

    // ==================== 52 周贡献热力矩阵卡 ====================

    private sealed class ContributionMatrixCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private readonly SegmentedPillBar<HeatmapMetric> _metricBar;
        private readonly List<HeatmapCell> _cells = [];
        private HeatmapMetric _metric = HeatmapMetric.Tokens;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private int _hoveredCellIdx = -1;
        private bool _cardHovered;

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
                FontLogicalPx = 10.4f,
                HorizontalItemPadPx = 9f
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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            RebuildCells();
            Invalidate();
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
            int topY = DarkPalette.S(16f, dpi);
            int barH = DarkPalette.S(26f, dpi);
            Size sz = _metricBar.GetPreferredBarSize(barH);
            int legendW = Width < DarkPalette.S(900f, dpi) ? 0 : DarkPalette.S(126f, dpi);
            int x = Math.Max(padX, Width - padX - legendW - sz.Width);
            _metricBar.Bounds = new Rectangle(x, topY, sz.Width, barH);
        }

        private void RebuildCells()
        {
            _cells.Clear();
            if (Width <= 40 || Height <= 40)
            {
                return;
            }

            int dpi = DeviceDpi;
            var map = new Dictionary<int, DailyBucketSummary>();
            if (_snapshot?.Analytics?.DailyHistory is { Count: > 0 } history)
            {
                foreach (var d in history)
                {
                    map[d.DateYmd] = d;
                }
            }

            // 计算 4 档分位阈值（使用 92 分位防极端峰值压扁其余活跃天）
            double p92Ref = 1.0;
            if (_metric == HeatmapMetric.Tokens)
            {
                var vals = map.Values.Where(v => v.TotalTokens > 0).Select(v => (double)v.TotalTokens).OrderBy(v => v).ToArray();
                if (vals.Length > 0)
                {
                    p92Ref = Math.Max(1.0, vals[Math.Min(vals.Length - 1, (int)(vals.Length * 0.90))]);
                }
            }
            else if (_metric == HeatmapMetric.Calls)
            {
                var vals = map.Values.Where(v => v.Calls > 0).Select(v => (double)v.Calls).OrderBy(v => v).ToArray();
                if (vals.Length > 0)
                {
                    p92Ref = Math.Max(1.0, vals[Math.Min(vals.Length - 1, (int)(vals.Length * 0.90))]);
                }
            }

            float padX = DarkPalette.Sf(18f, dpi);
            float dayLabelW = DarkPalette.Sf(20f, dpi);
            float gridLeft = padX + dayLabelW;
            float gridTop = DarkPalette.Sf(78f, dpi);
            bool narrowLegendBottom = Width < DarkPalette.S(900f, dpi);
            float bottomReserve = DarkPalette.Sf(narrowLegendBottom ? 32f : 18f, dpi);
            float availW = Math.Max(200f, Width - gridLeft - padX);
            float availH = Math.Max(64f, Height - gridTop - bottomReserve);

            const int cols = 52;
            const int rows = 7;
            float gap = DarkPalette.Sf(Width < DarkPalette.S(920f, dpi) ? 2.5f : 3.2f, dpi);
            float cellByW = (availW - gap * (cols - 1)) / cols;
            float cellByH = (availH - gap * (rows - 1)) / rows;
            float cellSize = Math.Clamp(Math.Min(cellByW, cellByH), DarkPalette.Sf(8f, dpi), DarkPalette.Sf(17.5f, dpi));

            // 保持矩阵右沿与右上角「少-多」图例严格对齐（左右留白对称，不再右移溢出）
            float actualGridW = cols * cellSize + (cols - 1) * gap;
            float startX = Math.Max(gridLeft, Width - padX - actualGridW);

            // 采用开发者熟悉的 GitHub 贡献图惯例：固定周一为第 0 行、周日为第 6 行，最右列截断至今天
            DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
            int todayMonOffset = ((int)today.DayOfWeek + 6) % 7; // Monday=0 .. Sunday=6
            DateOnly currentWeekMonday = today.AddDays(-todayMonOffset);
            DateOnly startMonday = currentWeekMonday.AddDays(-(cols - 1) * 7);

            for (int col = 0; col < cols; col++)
            {
                for (int row = 0; row < rows; row++)
                {
                    DateOnly d = startMonday.AddDays(col * 7 + row);
                    if (d > today)
                    {
                        continue;
                    }

                    int ymd = d.Year * 10000 + d.Month * 100 + d.Day;
                    map.TryGetValue(ymd, out var bucket);

                    int level = ComputeLevel(bucket, _metric, p92Ref);
                    var rect = new RectangleF(
                        startX + col * (cellSize + gap),
                        gridTop + row * (cellSize + gap),
                        cellSize,
                        cellSize);
                    _cells.Add(new HeatmapCell(col, row, d, bucket, level, rect));
                }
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
                HeatmapMetric.CacheHit => b.TotalInputTokens <= 0 ? 0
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
            if (level <= 0)
            {
                return light
                    ? (DarkPalette.CurrentSkin == AppThemeSkin.WarmSand ? Color.FromArgb(0xE6, 0xDF, 0xD3) : Color.FromArgb(0xE2, 0xE8, 0xF0))
                    : DarkPalette.WithAlpha(DarkPalette.TextMuted, 40);
            }

            if (DarkPalette.CurrentSkin == AppThemeSkin.WarmSand)
            {
                return level switch
                {
                    1 => Color.FromArgb(0xF3, 0xDF, 0xC4),
                    2 => Color.FromArgb(0xE2, 0xB0, 0x76),
                    3 => Color.FromArgb(0xC9, 0x7A, 0x2B),
                    _ => Color.FromArgb(0x9A, 0x4B, 0x10)
                };
            }

            if (light)
            {
                return level switch
                {
                    1 => Color.FromArgb(0xBB, 0xF7, 0xD0),
                    2 => Color.FromArgb(0x4A, 0xDE, 0x80),
                    3 => Color.FromArgb(0x10, 0xB9, 0x81),
                    _ => Color.FromArgb(0x04, 0x78, 0x57)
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
            int found = -1;
            for (int i = 0; i < _cells.Count; i++)
            {
                if (_cells[i].Rect.Contains(e.Location))
                {
                    found = i;
                    break;
                }
            }

            Cursor = found >= 0 ? Cursors.Hand : Cursors.Default;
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

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _toolTip.HideDynamic(this);
            _cardHovered = false;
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
            float topY = card.Y + DarkPalette.Sf(15f, dpi);
            float maxTitleW = Math.Max(100f, _metricBar.Left - padX - DarkPalette.Sf(10f, dpi));

            using (var titleFont = DarkPalette.CreateUiPixelFont(13.2f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("52周 AI 算力贡献热力图", titleFont, titleBrush, new RectangleF(padX, topY, maxTitleW, DarkPalette.Sf(19f, dpi)), sfL);
            }

            using (var subFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("记录过去一年每日 Token 消耗密度与编码活跃度（悬停查看单日明细）", subFont, subBrush, new RectangleF(padX, topY + DarkPalette.Sf(20f, dpi), maxTitleW, DarkPalette.Sf(16f, dpi)), sfL);
            }

            // 5 档色阶图例（宽屏在右上，窄屏紧凑移至矩阵右下角）
            if (Width >= DarkPalette.S(900f, dpi))
            {
                PaintColorScaleLegend(g, card, card.Y + DarkPalette.Sf(20f, dpi), dpi);
            }
            else
            {
                PaintColorScaleLegend(g, card, card.Bottom - DarkPalette.Sf(24f, dpi), dpi);
            }

            if (_cells.Count == 0)
            {
                return;
            }

            // 顶部月份标签与左侧固定星期缩写（一 / 三 / 五 / 日）
            using (var axisFont = DarkPalette.CreateUiPixelFont(9.2f, dpi, FontStyle.Regular))
            using (var axisBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfAxis = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                // 按列首格确定每月起始列，首列残缺月若紧邻次月 (<3 列) 自动省略防撞车
                var colFirstCells = new Dictionary<int, HeatmapCell>();
                for (int i = 0; i < _cells.Count; i++)
                {
                    if (_cells[i].Row == 0)
                    {
                        colFirstCells[_cells[i].Col] = _cells[i];
                    }
                }

                int lastMonth = -1;
                float lastLabelRight = -100f;
                float monthY = _cells[0].Rect.Y - DarkPalette.Sf(17f, dpi);
                for (int col = 0; col < 52; col++)
                {
                    if (!colFirstCells.TryGetValue(col, out var topCell))
                    {
                        continue;
                    }

                    int m = topCell.Date.Month;
                    if (col == 0 && colFirstCells.TryGetValue(2, out var col2Cell) && col2Cell.Date.Month != m)
                    {
                        lastMonth = m;
                        continue;
                    }

                    if (m != lastMonth && topCell.Rect.X >= lastLabelRight + DarkPalette.Sf(14f, dpi))
                    {
                        string label = $"{m}月";
                        float lw = g.MeasureString(label, axisFont, 50, StringFormat.GenericTypographic).Width;
                        g.DrawString(label, axisFont, axisBrush, new RectangleF(topCell.Rect.X, monthY, lw + 6f, DarkPalette.Sf(14f, dpi)), sfAxis);
                        lastLabelRight = topCell.Rect.X + lw;
                        lastMonth = m;
                    }
                }

                string[] weekLabels = ["一", "", "三", "", "五", "", "日"];
                float leftLabelX = Math.Max(padX, _cells[0].Rect.X - DarkPalette.Sf(18f, dpi));
                for (int row = 0; row < 7; row += 2)
                {
                    var sample = _cells.FirstOrDefault(c => c.Row == row);
                    if (sample.Rect.Height > 0)
                    {
                        g.DrawString(weekLabels[row], axisFont, axisBrush, new RectangleF(leftLabelX, sample.Rect.Y + DarkPalette.Sf(0.6f, dpi), DarkPalette.Sf(16f, dpi), sample.Rect.Height), sfAxis);
                    }
                }
            }

            // 绘制 364 个圆角格子
            float cellRad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 1.5f : 2.6f, dpi);
            for (int i = 0; i < _cells.Count; i++)
            {
                var c = _cells[i];
                using var fill = new SolidBrush(GetLevelColor(c.Level));
                DarkPalette.FillRoundedRect(g, fill, c.Rect, cellRad);

                if (i == _hoveredCellIdx)
                {
                    using var ring = new Pen(DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White, DarkPalette.Sf(1.6f, dpi));
                    DarkPalette.DrawRoundedRect(g, ring, RectangleF.Inflate(c.Rect, 0.8f, 0.8f), cellRad);
                }
            }
        }

        private void PaintColorScaleLegend(Graphics g, RectangleF card, float y, int dpi)
        {
            float padX = DarkPalette.Sf(18f, dpi);
            float h = DarkPalette.Sf(18f, dpi);
            float boxS = DarkPalette.Sf(11f, dpi);
            float boxGap = DarkPalette.Sf(3.5f, dpi);

            using var font = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Regular);
            using var brush = new SolidBrush(DarkPalette.TextMuted);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float moreW = g.MeasureString("多", font, 40, StringFormat.GenericTypographic).Width;
            float lessW = g.MeasureString("少", font, 40, StringFormat.GenericTypographic).Width;
            float totalW = lessW + DarkPalette.Sf(6f, dpi) + boxS * 5 + boxGap * 4 + DarkPalette.Sf(6f, dpi) + moreW;
            float curX = card.Right - padX - totalW;

            g.DrawString("少", font, brush, new RectangleF(curX, y, lessW + 4f, h), sf);
            curX += lessW + DarkPalette.Sf(6f, dpi);

            float rad = DarkPalette.Sf(2.2f, dpi);
            for (int lv = 0; lv <= 4; lv++)
            {
                var r = new RectangleF(curX, y + (h - boxS) * 0.5f, boxS, boxS);
                using var b = new SolidBrush(GetLevelColor(lv));
                DarkPalette.FillRoundedRect(g, b, r, rad);
                if (lv == 0)
                {
                    using var p = new Pen(DarkPalette.Border, 0.8f);
                    DarkPalette.DrawRoundedRect(g, p, r, rad);
                }

                curX += boxS + boxGap;
            }

            curX += DarkPalette.Sf(2.5f, dpi);
            g.DrawString("多", font, brush, new RectangleF(curX, y, moreW + 4f, h), sf);
        }

        private string BuildCellTipText(HeatmapCell cell)
        {
            string dateStr = cell.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (cell.Bucket is DailyBucketSummary b && b.TotalTokens > 0)
            {
                string toolName = b.DominantTool.HasValue ? DarkPalette.GetToolDisplayName(b.DominantTool.Value) : "-";
                return $"{dateStr}\n"
                    + $"Token：{FormatDisplayTokens(b.TotalTokens, _unitMode)}\n"
                    + $"缓存命中：{TokenAggregatorService.FormatPercent(b.CacheHitRate)} · 调用 {b.Calls:N0} 次\n"
                    + $"估算账单：{ModelPricingService.FormatUsd(b.EstimatedCostUsd)} · 缓存已省 {ModelPricingService.FormatUsd(b.CacheSavedUsd)}\n"
                    + $"主力工具：{toolName}";
            }

            return $"{dateStr}\n当日无 AI 编码 Token 记录";
        }
    }

    // ==================== 左下：24 小时编码高峰分布卡 ====================

    private sealed class PeakHoursBarCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private TokenSnapshot? _snapshot;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            _snapshot = snap;
            _unitMode = unitMode;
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
                long maxVal = 0;
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxVal) maxVal = hours[h].TotalTokens;
                }

                if (maxVal > 0)
                {
                    var hd = hours[next];
                    int pct = (int)Math.Round(hd.TotalTokens * 100.0 / maxVal);
                    string tip = $"{hd.Hour:D2}:00 - {hd.Hour:D2}:59\n"
                        + $"活跃度：{pct}% · {FormatDisplayTokens(hd.TotalTokens, _unitMode)}（{hd.Calls:N0} 次）";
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
            float topY = card.Y + DarkPalette.Sf(16f, dpi);

            var hours = _snapshot?.Analytics?.ByHour;
            FindPeakAndGoldenWindow(hours, out int peakHour, out int goldenStart);
            string goldenText = peakHour >= 0
                ? (goldenStart >= 0
                    ? $"单时峰值: {peakHour:D2}:00 · 活跃窗: {goldenStart:D2}:00-{(goldenStart + 3) % 24:D2}:00"
                    : $"单时峰值: {peakHour:D2}:00")
                : "黄金时段: 暂无";

            string scopeHint = _snapshot?.Range switch
            {
                TimeRangePreset.Today => "今日",
                TimeRangePreset.Last7Days => "近7天",
                TimeRangePreset.Last30Days => "近30天",
                TimeRangePreset.AllTime => "全部",
                _ => "当前"
            };

            using (var titleFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var goldFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold))
            using (var goldBrush = new SolidBrush(DarkPalette.CyanAccent))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float goldW = g.MeasureString(goldenText, goldFont, 320, StringFormat.GenericTypographic).Width + DarkPalette.Sf(8f, dpi);
                g.DrawString($"24小时编码高峰分布 · {scopeHint}", titleFont, titleBrush, new RectangleF(padX, topY, Math.Max(80f, card.Width - padX * 2f - goldW), DarkPalette.Sf(19f, dpi)), sfL);
                g.DrawString(goldenText, goldFont, goldBrush, new RectangleF(card.Right - padX - goldW, topY, goldW, DarkPalette.Sf(19f, dpi)), sfR);
            }

            float plotTop = card.Y + DarkPalette.Sf(56f, dpi);
            float plotBottom = card.Bottom - DarkPalette.Sf(34f, dpi);
            _plotRect = new RectangleF(padX, plotTop, Math.Max(60f, card.Width - padX * 2f), Math.Max(40f, plotBottom - plotTop));

            long maxVal = 0;
            if (hours is { Count: 24 })
            {
                for (int h = 0; h < 24; h++)
                {
                    if (hours[h].TotalTokens > maxVal) maxVal = hours[h].TotalTokens;
                }
            }

            // 两条轻辅助虚线，减轻空时段大片真空感
            using (var gridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 52 : 34), 1f) { DashPattern = [3f, 4f] })
            {
                float gyMid = _plotRect.Bottom - _plotRect.Height * 0.5f;
                float gyTop = _plotRect.Top + DarkPalette.Sf(4f, dpi);
                g.DrawLine(gridPen, _plotRect.Left, gyMid, _plotRect.Right, gyMid);
                g.DrawLine(gridPen, _plotRect.Left, gyTop, _plotRect.Right, gyTop);
            }

            // 基线
            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, _plotRect.Left, _plotRect.Bottom, _plotRect.Right, _plotRect.Bottom);
            }

            float stepX = _plotRect.Width / 24f;
            float gap = Math.Max(2f, stepX * 0.20f);
            float barW = Math.Max(DarkPalette.Sf(4f, dpi), stepX - gap);

            if (hours is { Count: 24 } && maxVal > 0)
            {
                // 活跃 3 小时黄金窗柔和底带，顶部留 8px 呼吸空间防最高柱顶头
                if (goldenStart >= 0)
                {
                    var bandRect = new RectangleF(_plotRect.X + goldenStart * stepX, _plotRect.Top, stepX * 3f, _plotRect.Height);
                    using var bandBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 24 : 22));
                    DarkPalette.FillRoundedRect(g, bandBrush, bandRect, DarkPalette.Sf(5f, dpi));
                }

                float maxBarH = Math.Max(8f, _plotRect.Height - DarkPalette.Sf(10f, dpi));
                for (int h = 0; h < 24; h++)
                {
                    long val = hours[h].TotalTokens;
                    double ratio = (double)val / maxVal;
                    float bh = val > 0 ? Math.Max(DarkPalette.Sf(4f, dpi), (float)(ratio * maxBarH)) : DarkPalette.Sf(2.5f, dpi);
                    float bx = _plotRect.X + h * stepX + gap * 0.5f;
                    var barRect = new RectangleF(bx, _plotRect.Bottom - bh, barW, bh);

                    bool isPeak = ratio >= 0.80;
                    bool inGolden = goldenStart >= 0 && h >= goldenStart && h < goldenStart + 3;
                    bool isHov = h == _hoveredHour;
                    float rad = DarkPalette.Sf(3f, dpi);

                    if (isPeak)
                    {
                        using var grad = new LinearGradientBrush(barRect, DarkPalette.CyanAccent, DarkPalette.Accent, LinearGradientMode.Vertical);
                        DarkPalette.FillRoundedRect(g, grad, barRect, rad);
                    }
                    else if (inGolden && val > 0)
                    {
                        using var b = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CyanAccent, isHov ? 230 : (DarkPalette.Current.IsLight ? 175 : 170)));
                        DarkPalette.FillRoundedRect(g, b, barRect, rad);
                    }
                    else
                    {
                        int alpha = isHov ? 210 : (val > 0 ? (DarkPalette.Current.IsLight ? 125 : 110) : (DarkPalette.Current.IsLight ? 72 : 42));
                        using var b = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, alpha));
                        DarkPalette.FillRoundedRect(g, b, barRect, rad);
                    }
                }
            }
            else
            {
                using var emptyFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Regular);
                using var emptyBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("当前时间范围暂无小时分布记录", emptyFont, emptyBrush, _plotRect, sfC);
            }

            // X 轴整点标注
            int[] ticks = [0, 6, 12, 18, 23];
            using (var axFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Regular))
            using (var axBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                float ly = _plotRect.Bottom + DarkPalette.Sf(6f, dpi);
                foreach (int h in ticks)
                {
                    float cx = _plotRect.X + h * stepX + stepX * 0.5f;
                    g.DrawString($"{h:D2}:00", axFont, axBrush, new RectangleF(cx - DarkPalette.Sf(20f, dpi), ly, DarkPalette.Sf(40f, dpi), DarkPalette.Sf(16f, dpi)), sfC);
                }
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

            long bestSum = 0;
            for (int start = 0; start <= 21; start++)
            {
                long sum3 = hours[start].TotalTokens + hours[start + 1].TotalTokens + hours[start + 2].TotalTokens;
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

    // ==================== 右下：个人纪录统计卡 ====================

    private enum RecordIconKind
    {
        Flame,
        Bolt,
        Gem
    }

    private sealed class RecordStatCard : Control
    {
        private readonly RecordIconKind _iconKind;
        private readonly string _title;
        private string _value = "--";
        private string _subtitle = string.Empty;
        private Color _accentColor = DarkPalette.Accent;
        private bool _compactValueFont;
        private bool _hovered;

        public RecordStatCard(RecordIconKind iconKind, string title)
        {
            _iconKind = iconKind;
            _title = title;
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

        public void UpdateCard(string value, string subtitle, Color accentColor, bool compactValueFont = false)
        {
            _value = value;
            _subtitle = subtitle;
            _accentColor = accentColor;
            _compactValueFont = compactValueFont;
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

            float padX = DarkPalette.Sf(18f, dpi);
            float badgeS = DarkPalette.Sf(44f, dpi);
            var badgeRect = new RectangleF(card.Right - padX - badgeS, card.Y + (card.Height - badgeS) * 0.5f, badgeS, badgeS);

            using (var fill = new SolidBrush(DarkPalette.WithAlpha(_accentColor, DarkPalette.Current.IsLight ? 24 : 34)))
            using (var pen = new Pen(DarkPalette.WithAlpha(_accentColor, DarkPalette.Current.IsLight ? 85 : 80), 1f))
            {
                float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 5f : 12f, dpi);
                DarkPalette.FillRoundedRect(g, fill, badgeRect, rad);
                DarkPalette.DrawRoundedRect(g, pen, badgeRect, rad);
            }

            PaintRecordVectorIcon(g, badgeRect, _iconKind, _accentColor, dpi);

            float textMaxW = Math.Max(60f, badgeRect.Left - (card.X + padX) - DarkPalette.Sf(12f, dpi));
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            using (var titleFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Regular))
            using (var titleBrush = new SolidBrush(DarkPalette.TextSecondary))
            {
                g.DrawString(_title, titleFont, titleBrush, new RectangleF(card.X + padX, card.Y + DarkPalette.Sf(13f, dpi), textMaxW, DarkPalette.Sf(16f, dpi)), sfL);
            }

            float valPx = _compactValueFont ? 15.8f : 22.5f;
            using (var probe = DarkPalette.CreateUiPixelFont(valPx, dpi, FontStyle.Bold))
            {
                float mw = g.MeasureString(_value, probe, 400, StringFormat.GenericTypographic).Width;
                if (mw > textMaxW && mw > 1f)
                {
                    valPx = Math.Max(12f, valPx * (textMaxW / mw));
                }
            }

            using (var valFont = DarkPalette.CreateUiPixelFont(valPx, dpi, FontStyle.Bold))
            using (var valBrush = new SolidBrush(_accentColor))
            {
                g.DrawString(_value, valFont, valBrush, new RectangleF(card.X + padX - DarkPalette.Sf(1f, dpi), card.Y + DarkPalette.Sf(33f, dpi), textMaxW + 2f, DarkPalette.Sf(28f, dpi)), sfL);
            }

            using (var subFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString(_subtitle, subFont, subBrush, new RectangleF(card.X + padX, card.Bottom - DarkPalette.Sf(25f, dpi), textMaxW, DarkPalette.Sf(16f, dpi)), sfL);
            }
        }

        private static void PaintRecordVectorIcon(Graphics g, RectangleF box, RecordIconKind kind, Color color, int dpi)
        {
            float cx = box.X + box.Width * 0.5f;
            float cy = box.Y + box.Height * 0.5f;
            float s = box.Width * 0.25f;
            using var pen = new Pen(color, Math.Max(1.6f, DarkPalette.Sf(1.9f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            switch (kind)
            {
                case RecordIconKind.Flame:
                {
                    // 带侧火舌与内焰轮廓的经典连击火焰矢量路径（避免对称水滴错觉）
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
