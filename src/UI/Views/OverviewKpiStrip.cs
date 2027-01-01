#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>四项摘要共用一块底板。每列保留原有的明细提示。</summary>
public sealed class OverviewKpiStrip : Panel
{
    internal static int Columns(int width, int dpi) => width < DarkPalette.S(704, dpi) ? 2 : 4;

    internal static int RowHeight(int width, int dpi) =>
        DarkPalette.S(Math.Clamp(100f + (width * 96f / dpi - 870f) * .135f, 100f, 116f), dpi);

    private readonly TotalTokensKpiCard _totalCard;
    private readonly CacheHitKpiCard _cacheCard;
    private readonly OutputThinkingKpiCard _outputCard;
    private readonly EstCostKpiCard _costCard;

    public OverviewKpiStrip(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _totalCard = new TotalTokensKpiCard(sharedToolTip);
        _cacheCard = new CacheHitKpiCard(sharedToolTip);
        _outputCard = new OutputThinkingKpiCard(sharedToolTip);
        _costCard = new EstCostKpiCard(sharedToolTip);

        Controls.AddRange([_totalCard, _cacheCard, _outputCard, _costCard]);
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

    public int GetPreferredHeight(int availableWidth, int dpi)
    {
        return 4 / Columns(availableWidth, dpi) * RowHeight(availableWidth, dpi);
    }

    public void UpdateData(
        TokenSnapshot? snap,
        TokenUnitMode unitMode,
        PeriodComparison? comparison = null,
        string? rangeDisplayLabel = null)
    {
        _totalCard.UpdateData(snap, unitMode, comparison, rangeDisplayLabel);
        _cacheCard.UpdateData(snap, unitMode, comparison);
        _outputCard.UpdateData(snap, unitMode, comparison);
        _costCard.UpdateData(snap, unitMode, comparison);
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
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
        int cols = Columns(w, dpi);
        int row = Height / (4 / cols);
        int inset = DarkPalette.S(5, dpi);
        Control[] cells = [_totalCard, _cacheCard, _outputCard, _costCard];
        for (int i = 0; i < cells.Length; i++)
        {
            int left = i % cols * w / cols;
            int right = (i % cols + 1) * w / cols;
            cells[i].Bounds = new Rectangle(left + inset, i / cols * row + inset,
                Math.Max(1, right - left - inset * 2), Math.Max(1, row - inset * 2));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int dpi = DeviceDpi;
        int cols = Columns(Width, dpi);
        int row = Height / (4 / cols);
        float pad = DarkPalette.Sf(16, dpi);
        DarkPalette.PaintBentoCard(e.Graphics, new RectangleF(.5f, .5f, Width - 1, Height - 1), dpi);
        using var pen = new Pen(DarkPalette.Border);
        for (int i = 0; i < 4; i++)
        {
            int x = i % cols * Width / cols;
            int y = i / cols * row;
            if (x > 0) e.Graphics.DrawLine(pen, x, y + pad, x, y + row - pad);
        }
        if (cols == 2) e.Graphics.DrawLine(pen, pad, row, Width - pad, row);
    }

    // ==================== 共用 KPI 卡片基类 ====================

    private abstract class BentoKpiCardBase : Control
    {
        protected readonly ThemedToolTip SharedToolTip;
        private bool _hovered;

        protected BentoKpiCardBase(ThemedToolTip sharedToolTip)
        {
            SharedToolTip = sharedToolTip;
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
            e.Graphics.Clear(DarkPalette.Surface);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            Invalidate();
        }

        protected RectangleF PaintMetric(Graphics g, string title, string value, string detail,
            string? extra = null, Color? detailColor = null)
        {
            int dpi = DeviceDpi;
            DarkPalette.ConfigureHighQuality(g);
            bool wide = Width >= DarkPalette.S(218, dpi);
            bool roomy = Width >= DarkPalette.S(254, dpi) && Height >= DarkPalette.S(118, dpi);
            float hintSize = Width >= DarkPalette.S(254, dpi) ? 13 : 12;
            float pad = DarkPalette.Sf(roomy ? 18 : wide ? 14 : 9, dpi);
            float w = Width - pad * 2;
            float center = Height * .5f;
            float band = DarkPalette.Sf(roomy ? 23 : 20, dpi);
            float offset = DarkPalette.Sf(roomy ? 38 : wide ? 31 : 28, dpi);
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap
            };
            using var labelFont = DarkPalette.CreateUiPixelFont(roomy ? 14 : 13, dpi);
            using var hintFont = DarkPalette.CreateUiPixelFont(hintSize, dpi);
            using var labelBrush = new SolidBrush(_hovered ? DarkPalette.PillActiveText : DarkPalette.TextSecondary);
            using var hintBrush = new SolidBrush(detailColor ?? DarkPalette.TextSecondary);
            g.DrawString(title, labelFont, labelBrush, new RectangleF(pad, center - offset - band / 2, w, band), fmt);
            float px = roomy ? 35 : wide ? 30 : 26;
            using var probe = DarkPalette.CreateUiPixelFont(px, dpi, FontStyle.Bold);
            float used = g.MeasureString(value, probe, int.MaxValue, fmt).Width;
            PaintHeroNumber(g, new RectangleF(pad, center - band, w, band * 2), value, DarkPalette.TextPrimary, dpi, px);
            if (!string.IsNullOrEmpty(extra))
            {
                string full = string.IsNullOrEmpty(detail) ? extra : $"{detail}  ·  {extra}";
                if (g.MeasureString(full, hintFont, int.MaxValue, fmt).Width <= w) detail = full;
            }
            float needed = g.MeasureString(detail, hintFont, int.MaxValue, fmt).Width;
            var rect = new RectangleF(pad, center + offset - band / 2, w, band);
            if (needed <= w) g.DrawString(detail, hintFont, hintBrush, rect, fmt);
            else
            {
                using var small = DarkPalette.CreateUiPixelFont(Math.Max(11, hintSize * w / needed), dpi);
                g.DrawString(detail, small, hintBrush, rect, fmt);
            }

            float sparkWidth = DarkPalette.Sf(roomy ? 76 : 54, dpi);
            return wide && w - used > sparkWidth + pad
                ? new RectangleF(Width - pad - sparkWidth, center - band * .7f, sparkWidth, band * 1.4f)
                : RectangleF.Empty;
        }

        protected static void PaintHeroNumber(Graphics g, RectangleF rect, string text, Color color, int dpi, float basePx = 25.5f)
        {
            float px = basePx;
            float safetyPad = DarkPalette.Sf(4f, dpi);
            float availW = Math.Max(24f, rect.Width - safetyPad);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };

            using (var probe = DarkPalette.CreateUiPixelFont(px, dpi, FontStyle.Bold))
            {
                float measured = g.MeasureString(text, probe, 600, sf).Width;
                if (measured > availW && measured > 1f)
                {
                    px = Math.Max(14.5f, px * (availW / measured));
                }
            }

            using var font = DarkPalette.CreateUiPixelFont(px, dpi, FontStyle.Bold);
            using var brush = new SolidBrush(color);
            g.DrawString(text, font, brush, rect, sf);
        }

    }

    // 总消耗

    private sealed class TotalTokensKpiCard : BentoKpiCardBase
    {
        private string _heroText = "--";
        private string _callsBadge = "0 次调用";
        private string _compareShortText = string.Empty;
        private long _agy;
        private long _codex;
        private long _dsh;
        private long _claude;
        private double[] _sparkPoints = [];

        public TotalTokensKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(
            TokenSnapshot? snap,
            TokenUnitMode unitMode,
            PeriodComparison? comparison,
            string? rangeDisplayLabel)
        {
            if (snap is null)
            {
                _heroText = "--";
                _callsBadge = "暂无数据";
                _compareShortText = string.Empty;
                _agy = _codex = _dsh = _claude = 0;
                _sparkPoints = [];
                SharedToolTip.SetToolTip(this, string.Empty);
                Invalidate();
                return;
            }

            _heroText = OverviewFormatHelper.FormatDisplayTokens(snap.TotalTokens, unitMode);
            _callsBadge = $"{snap.TotalCalls:N0} 次调用";
            _agy = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
            _codex = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
            _dsh = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
            _claude = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.ClaudeCode)?.TotalTokens ?? 0;

            _sparkPoints = ExtractSparklinePoints(snap);

            var tip = new StringBuilder();
            string rangeText = OverviewFormatHelper.ResolveRangeDisplayLabel(snap, rangeDisplayLabel);
            tip.AppendLine($"总消耗（{rangeText}）：{snap.TotalTokens:N0} tokens（{snap.TotalCalls:N0} 次调用）");

            if (comparison is not null)
            {
                string periodLabel = OverviewFormatHelper.ResolveComparisonPeriodLabel(snap, comparison, out bool isTodayPartial);

                if (comparison.TokenChange is double chg)
                {
                    string pctStr = OverviewFormatHelper.FormatSignedPercent(chg);
                    string deltaStr = OverviewFormatHelper.FormatSignedTokens(comparison.TokenDelta, unitMode);
                    _compareShortText = $"{periodLabel} {pctStr}";

                    tip.AppendLine($"环比变化：{periodLabel} {pctStr}（{deltaStr}，上期 {comparison.Previous.Tokens:N0}）");
                }
                else
                {
                    _compareShortText = "上期无消耗";

                    tip.AppendLine($"环比变化：{periodLabel} · 上期无消耗（上期 {comparison.Previous.From:yyyy-MM-dd} 至 {comparison.Previous.To:yyyy-MM-dd} 为 0）");
                }

                if (isTodayPartial)
                {
                    tip.AppendLine("口径说明：今日尚未结束 · 对比昨日整日");
                }
            }
            else
            {
                _compareShortText = string.Empty;
            }

            long sum = _agy + _codex + _dsh + _claude;
            string Share(long v) => sum > 0 ? $" ({OverviewFormatHelper.FormatShare((double)v / sum)})" : string.Empty;
            tip.Append($"Antigravity：{_agy:N0}{Share(_agy)}\nCodex：{_codex:N0}{Share(_codex)}\ndsh：{_dsh:N0}{Share(_dsh)}\nClaude Code：{_claude:N0}{Share(_claude)}");

            SharedToolTip.SetToolTip(this, tip.ToString());
            Invalidate();
        }

        private static double[] ExtractSparklinePoints(TokenSnapshot snap)
        {
            var a = snap.Analytics;
            if (a is null)
            {
                return [];
            }

            bool isSingleDay = snap.Range == TimeRangePreset.Today
                || (snap.From is { } f && snap.To is { } t && f == t);

            if (isSingleDay && a.ByHour.Count == 24)
            {
                int endHour = snap.Range == TimeRangePreset.Today ? Math.Clamp(DateTime.Now.Hour, 11, 23) : 23;
                int startHour = Math.Max(0, endHour - 11);
                var vals = new double[endHour - startHour + 1];
                for (int i = 0; i < vals.Length; i++)
                {
                    vals[i] = a.ByHour[startHour + i].TotalTokens;
                }
                return vals;
            }

            if (a.RangeDailySeries.Count >= 2)
            {
                int take = Math.Min(14, a.RangeDailySeries.Count);
                int start = a.RangeDailySeries.Count - take;
                var vals = new double[take];
                for (int i = 0; i < take; i++)
                {
                    vals[i] = a.RangeDailySeries[start + i].TotalTokens;
                }
                return vals;
            }

            if (a.ByHour.Count == 24)
            {
                var vals = new double[12];
                for (int i = 0; i < 12; i++)
                {
                    vals[i] = a.ByHour[i * 2].TotalTokens + a.ByHour[i * 2 + 1].TotalTokens;
                }
                return vals;
            }

            return [];
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            RectangleF spark = PaintMetric(e.Graphics, "总消耗 · Token", _heroText, _compareShortText, _callsBadge);
            if (!spark.IsEmpty && _sparkPoints.Length > 1)
                PaintSparkline(e.Graphics, spark, _sparkPoints, DarkPalette.Accent, DeviceDpi);
        }

        private static void PaintSparkline(Graphics g, RectangleF rect, double[] values, Color color, int dpi)
        {
            double max = values.Max();
            if (max <= 0.0)
            {
                using var flatPen = new Pen(DarkPalette.WithAlpha(color, 85), DarkPalette.Sf(1.4f, dpi));
                g.DrawLine(flatPen, rect.Left, rect.Bottom - 2f, rect.Right, rect.Bottom - 2f);
                return;
            }

            var pts = new PointF[values.Length];
            float padTop = DarkPalette.Sf(3f, dpi);
            float drawH = Math.Max(4f, rect.Height - padTop - DarkPalette.Sf(2f, dpi));
            for (int i = 0; i < values.Length; i++)
            {
                float x = rect.X + rect.Width * i / (values.Length - 1);
                float norm = (float)(values[i] / max);
                float y = rect.Bottom - DarkPalette.Sf(2f, dpi) - norm * drawH;
                pts[i] = new PointF(x, y);
            }

            using var areaPath = new GraphicsPath();
            areaPath.AddLines(pts);
            areaPath.AddLine(pts[^1].X, rect.Bottom, pts[0].X, rect.Bottom);
            areaPath.CloseFigure();

            using (var grad = new LinearGradientBrush(rect, DarkPalette.WithAlpha(color, DarkPalette.Current.IsLight ? 68 : 95), DarkPalette.WithAlpha(color, 4), LinearGradientMode.Vertical))
            {
                g.FillPath(grad, areaPath);
            }

            using var linePen = new Pen(color, Math.Max(1.5f, DarkPalette.Sf(1.85f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(linePen, pts);

            // 末端发光锚点
            PointF last = pts[^1];
            float haloR = DarkPalette.Sf(4f, dpi);
            float dotR = DarkPalette.Sf(2.1f, dpi);
            using var halo = new SolidBrush(DarkPalette.WithAlpha(color, 65));
            using var dot = new SolidBrush(color);
            g.FillEllipse(halo, last.X - haloR, last.Y - haloR, haloR * 2f, haloR * 2f);
            g.FillEllipse(dot, last.X - dotR, last.Y - dotR, dotR * 2f, dotR * 2f);
        }

    }

    // 缓存命中率

    private sealed class CacheHitKpiCard : BentoKpiCardBase
    {
        private string _rateText = "--";
        private double _rate;
        private bool _hasInput;
        private string _subText = "暂无输入记录";
        private string _reuseBadge = "未触发复用";
        private string _deltaText = string.Empty;

        public CacheHitKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, PeriodComparison? comparison)
        {
            if (snap is null)
            {
                _rateText = "--";
                _rate = 0.0;
                _hasInput = false;
                _subText = "暂无输入记录";
                _reuseBadge = "暂无数据";
                _deltaText = string.Empty;
                SharedToolTip.SetToolTip(this, string.Empty);
                Invalidate();
                return;
            }

            _reuseBadge = snap.CacheReuseText;

            if (snap.TotalInputTokens <= 0)
            {
                _rateText = "--";
                _rate = 0.0;
                _hasInput = false;
                _subText = "当前范围无缓存读取记录";
                _deltaText = string.Empty;
                SharedToolTip.SetToolTip(this, $"Prompt Cache 状态：{_reuseBadge}\n当前筛选范围内无输入 Token 记录");
                Invalidate();
                return;
            }

            _hasInput = true;
            _rate = Math.Clamp(snap.CacheHitRate, 0.0, 1.0);
            _rateText = TokenAggregatorService.FormatPercent(_rate);

            string cmpTip = string.Empty;
            long prevInputTokens = comparison is not null ? comparison.Previous.Tokens - comparison.Previous.Output : 0L;
            long curInputTokens = comparison is not null ? comparison.Current.Tokens - comparison.Current.Output : 0L;
            if (comparison is not null && prevInputTokens > 0 && curInputTokens > 0)
            {
                string periodLabel = OverviewFormatHelper.ResolveComparisonPeriodLabel(snap, comparison, out _);
                double ppDiff = (_rate - Math.Clamp(comparison.Previous.HitRate, 0.0, 1.0)) * 100.0;
                string arrow = ppDiff > 0.05 ? "▲ " : ppDiff < -0.05 ? "▼ " : "";
                string sign = ppDiff > 0.05 ? "+" : string.Empty;
                _deltaText = $"{arrow}{periodLabel} {sign}{ppDiff.ToString("0.0", CultureInfo.InvariantCulture)}pp";
                cmpTip = $"\n命中率环比：{periodLabel} {sign}{ppDiff:0.0} 个百分点（上期 {TokenAggregatorService.FormatPercent(comparison.Previous.HitRate)}）";
            }
            else
            {
                _deltaText = string.Empty;
            }

            SharedToolTip.SetToolTip(
                this,
                $"Prompt Cache 命中率：{_rateText}（{_reuseBadge}）\n" +
                $"总输入：{snap.TotalInputTokens:N0} tokens\n" +
                $"缓存读取命中：{snap.CacheReadTokens:N0}\n" +
                $"新输入（未命中）：{snap.UncachedInputTokens:N0}\n" +
                $"缓存写入：{snap.CacheWriteTokens:N0}" + cmpTip);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) =>
            PaintMetric(e.Graphics, "缓存命中率", _rateText, _hasInput ? _reuseBadge.Replace("缓存复用", "复用 ").Replace("x", " 倍") : _subText, _deltaText.TrimStart('▲', '▼', ' ').Replace("pp", " 个百分点"));
    }

    // 输出与思考

    private sealed class OutputThinkingKpiCard : BentoKpiCardBase
    {
        private string _heroText = "--";
        private string _ioBadge = "无输出";
        private string _thinkHighlight = "0 (0.0%)";
        private double _thinkRatio;
        private bool _hasOutput;

        public OutputThinkingKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, PeriodComparison? comparison)
        {
            if (snap is null || snap.OutputTokens <= 0)
            {
                _heroText = snap is null ? "--" : "0";
                _ioBadge = "无输出";
                _thinkHighlight = "0 (0.0%)";
                _thinkRatio = 0.0;
                _hasOutput = false;
                SharedToolTip.SetToolTip(this, snap is null ? string.Empty : "当前筛选范围内无输出 Token 记录");
                Invalidate();
                return;
            }

            _hasOutput = true;
            _heroText = OverviewFormatHelper.FormatDisplayTokens(snap.OutputTokens, unitMode);
            long ioRatio = (long)Math.Round((double)snap.TotalInputTokens / snap.OutputTokens);
            _ioBadge = ioRatio > 0 ? $"输入输出比 {ioRatio}:1" : "纯输出";
            _thinkRatio = Math.Clamp(snap.ReasoningShare, 0.0, 1.0);
            _thinkHighlight = $"{OverviewFormatHelper.FormatDisplayTokens(snap.ReasoningTokens, unitMode)} ({OverviewFormatHelper.FormatShare(_thinkRatio)})";

            string cmpTip = string.Empty;
            if (comparison is not null)
            {
                string periodLabel = OverviewFormatHelper.ResolveComparisonPeriodLabel(snap, comparison, out bool isTodayPartial);
                long prevOut = comparison.Previous.Output;
                long deltaOut = comparison.Current.Output - prevOut;
                if (prevOut > 0)
                {
                    double chg = (double)deltaOut / prevOut;
                    string pctStr = OverviewFormatHelper.FormatSignedPercent(chg);
                    cmpTip = $"\n输出环比：{periodLabel} {pctStr}（{OverviewFormatHelper.FormatSignedTokens(deltaOut, unitMode)}，上期 {prevOut:N0}）";
                }
                else
                {
                    cmpTip = $"\n输出环比：{periodLabel} · 上期无输出";
                }

                if (isTodayPartial)
                {
                    cmpTip += "\n口径说明：今日尚未结束 · 对比昨日整日";
                }
            }

            long regular = Math.Max(0, snap.OutputTokens - snap.ReasoningTokens);
            SharedToolTip.SetToolTip(
                this,
                $"总输出：{snap.OutputTokens:N0} tokens（{_ioBadge}）\n" +
                $"常规输出：{regular:N0}（占比 {OverviewFormatHelper.FormatShare(1.0 - _thinkRatio)}）\n" +
                $"深度思考 (Thinking)：{snap.ReasoningTokens:N0}（占比 {OverviewFormatHelper.FormatShare(_thinkRatio)}）" + cmpTip);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) =>
            PaintMetric(e.Graphics, "总输出", _heroText, _hasOutput ? $"思考 {_thinkHighlight}" : _ioBadge);
    }

    // 预估费用

    private sealed class EstCostKpiCard : BentoKpiCardBase
    {
        private string _costText = "$0.00";
        private string _savedPillText = "缓存已省 $0.00 (0.0%)";
        private bool _hasSavings;
        public EstCostKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, PeriodComparison? comparison)
        {
            if (snap is null)
            {
                _costText = "--";
                _savedPillText = "缓存已省 --";
                _hasSavings = false;
                SharedToolTip.SetToolTip(this, string.Empty);
                Invalidate();
                return;
            }

            double est = snap.EstimatedCostUsd;
            double saved = snap.CacheSavedUsd;
            double raw = est + saved;
            double savePct = raw > 1e-9 ? saved / raw * 100.0 : 0.0;

            _costText = OverviewFormatHelper.FormatDisplayUsd(est);
            _savedPillText = $"缓存已省 {OverviewFormatHelper.FormatDisplayUsd(saved)}";
            _hasSavings = saved > 1e-6;

            var tip = new StringBuilder();
            tip.AppendLine($"预估 API 费用：{OverviewFormatHelper.FormatPreciseUsd(est)}（{ResolveRateHint(snap.ByModel)}）");
            tip.AppendLine($"若无 Prompt Cache 预估原价：{OverviewFormatHelper.FormatPreciseUsd(raw)}");
            tip.AppendLine($"缓存累计已省：{OverviewFormatHelper.FormatPreciseUsd(saved)}（节省 {savePct:0.0}%）");

            if (comparison is not null)
            {
                string periodLabel = OverviewFormatHelper.ResolveComparisonPeriodLabel(snap, comparison, out bool isTodayPartial);

                if (comparison.CostChange is double cc)
                {
                    string pctStr = OverviewFormatHelper.FormatSignedPercent(cc);
                    tip.AppendLine($"费用环比：{periodLabel} {pctStr}（{OverviewFormatHelper.FormatSignedUsd(comparison.CostDeltaUsd, precise: true)}，上期 {OverviewFormatHelper.FormatPreciseUsd(comparison.Previous.CostUsd)}）");
                }
                else
                {
                    string zeroLabel = comparison.Previous.Tokens == 0 ? "上期无消耗" : "上期无费用";
                    tip.AppendLine($"费用环比：{periodLabel} · {zeroLabel}");
                }

                if (isTodayPartial)
                {
                    tip.AppendLine("口径说明：今日尚未结束 · 对比昨日整日");
                }
            }

            // 费率来源摘要与 Top 模型拆解
            if (snap.ByModel.Count > 0)
            {
                var sourceGroups = snap.ByModel
                    .GroupBy(m => m.PriceSource)
                    .OrderByDescending(gr => gr.Count())
                    .Select(gr => $"{OverviewFormatHelper.FormatPriceSourceFull(gr.Key)} {gr.Count()}");
                tip.AppendLine($"定价依据：{string.Join(" / ", sourceGroups)}");

                var topModels = snap.ByModel
                    .OrderByDescending(m => m.EstimatedCostUsd)
                    .ThenByDescending(m => m.TotalTokens)
                    .Take(3)
                    .ToArray();
                foreach (var m in topModels)
                {
                    string mCost = m.IsFreeModel ? "免费" : OverviewFormatHelper.FormatPreciseUsd(m.EstimatedCostUsd);
                    tip.AppendLine($"· {m.ModelName}：{mCost}（{OverviewFormatHelper.FormatPriceSourceFull(m.PriceSource)}）");
                }
            }

            SharedToolTip.SetToolTip(this, tip.ToString().TrimEnd());
            Invalidate();
        }

        private static string ResolveRateHint(IReadOnlyList<ModelUsageRow> models)
        {
            if (models.Count == 0)
            {
                return "本地估价";
            }

            if (models.All(m => m.IsFreeModel || m.PriceSource == PriceSource.Free))
            {
                return "免费模型";
            }

            if (models.Any(m => m.PriceSource == PriceSource.Custom))
            {
                return models.All(m => m.PriceSource == PriceSource.Custom) ? "自定义费率" : "含自定义费率";
            }

            if (models.Any(m => m.PriceSource is PriceSource.Fallback or PriceSource.Mixed))
            {
                return "含默认/混合费率";
            }

            return "系列估价";
        }

        protected override void OnPaint(PaintEventArgs e) =>
            PaintMetric(e.Graphics, "预估 API 费用", _costText, _savedPillText,
                detailColor: _hasSavings ? DarkPalette.CacheHigh : null);
    }
}
