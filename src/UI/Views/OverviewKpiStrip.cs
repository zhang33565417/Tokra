#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>
/// 总览页顶部 4 张 Bento KPI 卡片条：
/// 宽屏 (>= 960px) 排为 4 列，窄屏自动折行为 2x2，零挤压截断。
/// 卡 1：总消耗 + 调用次数 + 真实趋势 Sparkline + 三工具占比条；
/// 卡 2：缓存命中率 + 缓存复用倍数 + SVG 风格径向圆环；
/// 卡 3：总输出 & 思考 + 输入输出比 + 常规/深度思考双色条；
/// 卡 4：等效 API 账单 + 缓存已省高亮胶囊。
/// </summary>
public sealed class OverviewKpiStrip : Panel
{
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
        bool twoByTwo = availableWidth < DarkPalette.S(920f, dpi);
        int cardH = DarkPalette.S(142f, dpi);
        int gap = DarkPalette.S(12f, dpi);
        return twoByTwo ? (cardH * 2 + gap) : cardH;
    }

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
    {
        _totalCard.UpdateData(snap, unitMode);
        _cacheCard.UpdateData(snap, unitMode);
        _outputCard.UpdateData(snap, unitMode);
        _costCard.UpdateData(snap, unitMode);
    }

    public void ApplyTheme()
    {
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
        int cardH = DarkPalette.S(142f, dpi);
        bool twoByTwo = w < DarkPalette.S(920f, dpi);

        if (twoByTwo)
        {
            int colW = Math.Max(120, (w - gap) / 2);
            int rightW = Math.Max(120, w - colW - gap);
            _totalCard.Bounds = new Rectangle(0, 0, colW, cardH);
            _cacheCard.Bounds = new Rectangle(colW + gap, 0, rightW, cardH);
            _outputCard.Bounds = new Rectangle(0, cardH + gap, colW, cardH);
            _costCard.Bounds = new Rectangle(colW + gap, cardH + gap, rightW, cardH);
        }
        else
        {
            int colW = Math.Max(140, (w - gap * 3) / 4);
            int x = 0;
            _totalCard.Bounds = new Rectangle(x, 0, colW, cardH); x += colW + gap;
            _cacheCard.Bounds = new Rectangle(x, 0, colW, cardH); x += colW + gap;
            _outputCard.Bounds = new Rectangle(x, 0, colW, cardH); x += colW + gap;
            _costCard.Bounds = new Rectangle(x, 0, Math.Max(140, w - x), cardH);
        }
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
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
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

        protected RectangleF PaintCardShell(Graphics g, int dpi)
        {
            DarkPalette.ConfigureHighQuality(g);
            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _hovered);
            return card;
        }

        protected static void PaintHeaderRow(
            Graphics g,
            RectangleF card,
            int dpi,
            Color dotColor,
            string title,
            string rightBadgeText,
            Color? badgeAccent = null,
            bool plainRightHint = false)
        {
            float padX = DarkPalette.Sf(16f, dpi);
            float y = card.Y + DarkPalette.Sf(13f, dpi);
            float rowH = DarkPalette.Sf(19f, dpi);

            float rightReserved = 0f;
            if (!string.IsNullOrWhiteSpace(rightBadgeText))
            {
                if (plainRightHint)
                {
                    using var hFont = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Regular);
                    float hw = g.MeasureString(rightBadgeText, hFont, 180, StringFormat.GenericTypographic).Width;
                    using var hBrush = new SolidBrush(DarkPalette.TextMuted);
                    using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                    g.DrawString(rightBadgeText, hFont, hBrush, new RectangleF(card.Right - padX - hw - 4f, y, hw + 4f, rowH), sfR);
                    rightReserved = hw + DarkPalette.Sf(8f, dpi);
                }
                else
                {
                    using var bFont = DarkPalette.CreateUiPixelFont(10.1f, dpi, badgeAccent.HasValue ? FontStyle.Bold : FontStyle.Regular);
                    float bw = g.MeasureString(rightBadgeText, bFont, 200, StringFormat.GenericTypographic).Width + DarkPalette.Sf(13f, dpi);
                    float bh = DarkPalette.Sf(19f, dpi);
                    var bRect = new RectangleF(card.Right - padX - bw, y, bw, bh);

                    Color bFill = badgeAccent.HasValue
                        ? DarkPalette.WithAlpha(badgeAccent.Value, DarkPalette.Current.IsLight ? 24 : 34)
                        : DarkPalette.SubtleBg;
                    Color bBorder = badgeAccent.HasValue
                        ? DarkPalette.WithAlpha(badgeAccent.Value, DarkPalette.Current.IsLight ? 85 : 80)
                        : DarkPalette.BorderSubtle;
                    Color bFg = badgeAccent ?? DarkPalette.TextSecondary;

                    using var fill = new SolidBrush(bFill);
                    using var pen = new Pen(bBorder, 1f);
                    using var fg = new SolidBrush(bFg);
                    using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    DarkPalette.FillRoundedRect(g, fill, bRect, bh * 0.5f);
                    DarkPalette.DrawRoundedRect(g, pen, bRect, bh * 0.5f);
                    g.DrawString(rightBadgeText, bFont, fg, bRect, sfC);
                    rightReserved = bw + DarkPalette.Sf(8f, dpi);
                }
            }

            float dotD = DarkPalette.Sf(6.5f, dpi);
            using (var dotBrush = new SolidBrush(dotColor))
            {
                g.FillEllipse(dotBrush, card.X + padX, y + (rowH - dotD) * 0.5f, dotD, dotD);
            }

            float titleX = card.X + padX + dotD + DarkPalette.Sf(6.5f, dpi);
            float maxW = Math.Max(20f, (card.Right - padX - rightReserved) - titleX);
            using var titleFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular);
            using var titleBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(title, titleFont, titleBrush, new RectangleF(titleX, y, maxW, rowH), sfL);
        }

        protected static void PaintHeroNumber(Graphics g, RectangleF rect, string text, Color color, int dpi, float basePx = 25.5f)
        {
            float px = basePx;
            using (var probe = DarkPalette.CreateUiPixelFont(px, dpi, FontStyle.Bold))
            {
                float measured = g.MeasureString(text, probe, 400, StringFormat.GenericTypographic).Width;
                if (measured > rect.Width && measured > 1f)
                {
                    px = Math.Max(15.5f, px * (rect.Width / measured));
                }
            }

            using var font = DarkPalette.CreateUiPixelFont(px, dpi, FontStyle.Bold);
            using var brush = new SolidBrush(color);
            using var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, brush, rect, sf);
        }

        protected static string FormatDisplayTokens(long value, TokenUnitMode unitMode)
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
    }

    // ==================== KPI 1: 总消耗 + Sparkline + 三工具条 ====================

    private sealed class TotalTokensKpiCard : BentoKpiCardBase
    {
        private string _heroText = "--";
        private string _callsBadge = "0 次调用";
        private long _agy;
        private long _codex;
        private long _dsh;
        private long _claude;
        private double[] _sparkPoints = [];

        public TotalTokensKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            if (snap is null)
            {
                _heroText = "--";
                _callsBadge = "暂无数据";
                _agy = _codex = _dsh = _claude = 0;
                _sparkPoints = [];
                Invalidate();
                return;
            }

            _heroText = FormatDisplayTokens(snap.TotalTokens, unitMode);
            _callsBadge = $"{snap.TotalCalls:N0} 次调用";
            _agy = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
            _codex = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
            _dsh = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
            _claude = snap.ByTool.FirstOrDefault(t => t.Tool == ToolSource.ClaudeCode)?.TotalTokens ?? 0;

            _sparkPoints = ExtractSparklinePoints(snap);

            SharedToolTip.SetToolTip(
                this,
                $"总消耗：{snap.TotalTokens:N0} tokens（{snap.TotalCalls:N0} 次调用）\n" +
                $"Antigravity：{_agy:N0}\nCodex：{_codex:N0}\ndsh：{_dsh:N0}\nClaude Code：{_claude:N0}");
            Invalidate();
        }

        private static double[] ExtractSparklinePoints(TokenSnapshot snap)
        {
            var a = snap.Analytics;
            if (a is null)
            {
                return [];
            }

            if (snap.Range == TimeRangePreset.Today && a.ByHour.Count == 24)
            {
                // 取今天截至当前小时的最近 12 个小时（或全天最后 12 个有数据的连续窗口）
                int endHour = Math.Clamp(DateTime.Now.Hour, 11, 23);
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
            var g = e.Graphics;
            int dpi = DeviceDpi;
            RectangleF card = PaintCardShell(g, dpi);
            PaintHeaderRow(g, card, dpi, DarkPalette.ToolAntigravity, "总消耗", _callsBadge);

            float padX = DarkPalette.Sf(16f, dpi);
            float contentW = Math.Max(20f, card.Width - padX * 2f);

            // 中行：左侧大数字 + 右侧迷你 Sparkline
            float sparkW = contentW >= DarkPalette.Sf(180f, dpi) ? DarkPalette.Sf(72f, dpi) : 0f;
            float heroW = Math.Max(60f, contentW - (sparkW > 0 ? sparkW + DarkPalette.Sf(8f, dpi) : 0f));
            var heroRect = new RectangleF(card.X + padX - DarkPalette.Sf(1f, dpi), card.Y + DarkPalette.Sf(42f, dpi), heroW, DarkPalette.Sf(34f, dpi));
            PaintHeroNumber(g, heroRect, _heroText, DarkPalette.TextPrimary, dpi);

            if (sparkW > 0 && _sparkPoints.Length >= 2)
            {
                var sparkRect = new RectangleF(card.Right - padX - sparkW, card.Y + DarkPalette.Sf(46f, dpi), sparkW, DarkPalette.Sf(28f, dpi));
                PaintSparkline(g, sparkRect, _sparkPoints, DarkPalette.Accent, dpi);
            }

            // 底部：四工具分段进度条 + 响应式百分比图例
            float barH = DarkPalette.Sf(6.5f, dpi);
            var barRect = new RectangleF(card.X + padX, card.Bottom - DarkPalette.Sf(36f, dpi), contentW, barH);
            PaintSegmentedBar(g, barRect,
            [
                (DarkPalette.ToolAntigravity, _agy),
                (DarkPalette.ToolCodex, _codex),
                (DarkPalette.ToolDsh, _dsh),
                (DarkPalette.ToolClaudeCode, _claude)
            ], dpi);

            long sum = _agy + _codex + _dsh + _claude;
            (Color Color, string FullName, string ShortName, long Val)[] allTools =
            [
                (DarkPalette.ToolAntigravity, "AGY", "AGY", _agy),
                (DarkPalette.ToolCodex, "Codex", "CDX", _codex),
                (DarkPalette.ToolDsh, "dsh", "dsh", _dsh),
                (DarkPalette.ToolClaudeCode, "Claude", "CLD", _claude)
            ];

            var visibleTools = sum > 0
                ? allTools.Where(t => t.Val > 0).ToArray()
                : allTools;
            if (visibleTools.Length == 0)
            {
                visibleTools = allTools;
            }

            float legY = card.Bottom - DarkPalette.Sf(23f, dpi);
            float legH = DarkPalette.Sf(14f, dpi);
            float dotD = DarkPalette.Sf(visibleTools.Length >= 4 ? 4.8f : 5.2f, dpi);
            float slotW = contentW / visibleTools.Length;
            bool compactLegend = visibleTools.Length >= 4 && slotW < DarkPalette.Sf(72f, dpi);

            using var legFont = DarkPalette.CreateUiPixelFont(compactLegend ? 8.8f : 9.6f, dpi, FontStyle.Regular);
            using var legBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            for (int i = 0; i < visibleTools.Length; i++)
            {
                var item = visibleTools[i];
                double pct = sum > 0 ? item.Val * 100.0 / sum : 0.0;
                string label = compactLegend
                    ? $"{item.ShortName} {pct:0}%"
                    : $"{item.FullName} {pct:0.0}%";
                float sx = card.X + padX + i * slotW;
                using var db = new SolidBrush(item.Color);
                g.FillEllipse(db, sx, legY + (legH - dotD) * 0.5f, dotD, dotD);
                g.DrawString(label, legFont, legBrush, new RectangleF(sx + dotD + DarkPalette.Sf(3f, dpi), legY, Math.Max(10f, slotW - dotD - DarkPalette.Sf(3.5f, dpi)), legH), sf);
            }
        }

        private static void PaintSparkline(Graphics g, RectangleF rect, double[] values, Color color, int dpi)
        {
            double max = values.Max();
            if (max <= 0.0)
            {
                using var flatPen = new Pen(DarkPalette.WithAlpha(color, 90), DarkPalette.Sf(1.4f, dpi));
                g.DrawLine(flatPen, rect.Left, rect.Bottom - 2f, rect.Right, rect.Bottom - 2f);
                return;
            }

            var pts = new PointF[values.Length];
            float padTop = DarkPalette.Sf(2f, dpi);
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

            using (var grad = new LinearGradientBrush(rect, DarkPalette.WithAlpha(color, 95), DarkPalette.WithAlpha(color, 4), LinearGradientMode.Vertical))
            {
                g.FillPath(grad, areaPath);
            }

            using var linePen = new Pen(color, Math.Max(1.5f, DarkPalette.Sf(1.8f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(linePen, pts);
        }

        private static void PaintSegmentedBar(Graphics g, RectangleF rect, (Color Color, long Value)[] segments, int dpi)
        {
            float r = rect.Height * 0.5f;
            using (var track = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, track, rect, r);
            }

            var active = segments.Where(s => s.Value > 0).ToArray();
            long total = active.Sum(s => s.Value);
            if (total <= 0 || active.Length == 0)
            {
                return;
            }

            using var clip = DarkPalette.CreateRoundedRect(rect, r);
            GraphicsState st = g.Save();
            g.SetClip(clip);

            float gap = active.Length > 1 ? DarkPalette.Sf(1.8f, dpi) : 0f;
            float avail = Math.Max(1f, rect.Width - gap * (active.Length - 1));
            float curX = rect.X;

            for (int i = 0; i < active.Length; i++)
            {
                float w = i == active.Length - 1
                    ? Math.Max(0f, rect.Right - curX)
                    : Math.Max(DarkPalette.Sf(4f, dpi), avail * (float)((double)active[i].Value / total));

                using var b = new SolidBrush(active[i].Color);
                g.FillRectangle(b, curX, rect.Y, w, rect.Height);
                curX += w + gap;
            }

            g.Restore(st);
        }
    }

    // ==================== KPI 2: 缓存命中率 + 复用倍数 + 圆形进度环 ====================

    private sealed class CacheHitKpiCard : BentoKpiCardBase
    {
        private string _rateText = "--";
        private double _rate;
        private bool _hasInput;
        private string _subText = "暂无输入记录";
        private string _reuseBadge = "暂无复用";

        public CacheHitKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            if (snap is null || snap.TotalInputTokens <= 0)
            {
                _rateText = "--";
                _rate = 0.0;
                _hasInput = false;
                _subText = "当前范围无缓存读取记录";
                _reuseBadge = "暂无复用";
                Invalidate();
                return;
            }

            _hasInput = true;
            _rate = Math.Clamp(snap.CacheHitRate, 0.0, 1.0);
            _rateText = TokenAggregatorService.FormatPercent(_rate);
            _subText = $"缓存 {FormatDisplayTokens(snap.CacheReadTokens, unitMode)} · 新输入 {FormatDisplayTokens(snap.UncachedInputTokens, unitMode)}";
            _reuseBadge = snap.CacheReuseText;

            SharedToolTip.SetToolTip(
                this,
                $"Prompt Cache 命中率：{_rateText}\n" +
                $"总输入：{snap.TotalInputTokens:N0} tokens\n" +
                $"缓存读取命中：{snap.CacheReadTokens:N0}\n" +
                $"新输入（未命中）：{snap.UncachedInputTokens:N0}\n" +
                $"缓存写入：{snap.CacheWriteTokens:N0}");
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int dpi = DeviceDpi;
            RectangleF card = PaintCardShell(g, dpi);
            Color rateColor = DarkPalette.GetCacheRateColor(_rate, _hasInput);
            PaintHeaderRow(g, card, dpi, DarkPalette.ToolCodex, "缓存命中率", _reuseBadge, badgeAccent: _hasInput ? DarkPalette.CacheHigh : null);

            float padX = DarkPalette.Sf(16f, dpi);
            float ringD = DarkPalette.Sf(54f, dpi);
            float ringX = card.Right - padX - ringD;
            float ringY = card.Y + DarkPalette.Sf(54f, dpi);

            float leftW = Math.Max(60f, ringX - (card.X + padX) - DarkPalette.Sf(10f, dpi));
            PaintHeroNumber(g, new RectangleF(card.X + padX - DarkPalette.Sf(1f, dpi), card.Y + DarkPalette.Sf(42f, dpi), leftW, DarkPalette.Sf(34f, dpi)), _rateText, rateColor, dpi);

            using (var subFont = DarkPalette.CreateUiPixelFont(10.4f, dpi, FontStyle.Regular))
            using (var subBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(_subText, subFont, subBrush, new RectangleF(card.X + padX, card.Bottom - DarkPalette.Sf(32f, dpi), leftW, DarkPalette.Sf(18f, dpi)), sf);
            }

            // 右侧抗锯齿圆形仪表环
            float stroke = Math.Max(4f, DarkPalette.Sf(5.2f, dpi));
            var ringRect = new RectangleF(ringX + stroke * 0.5f, ringY + stroke * 0.5f, ringD - stroke, ringD - stroke);

            using (var trackPen = new Pen(DarkPalette.TrackBg, stroke))
            {
                g.DrawEllipse(trackPen, ringRect);
            }

            if (_hasInput && _rate > 0.005)
            {
                float sweep = (float)(_rate * 360.0);
                using var arcPen = new Pen(rateColor, stroke)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                g.DrawArc(arcPen, ringRect, -90f, sweep);
            }

            using var centerFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Bold);
            using var centerBrush = new SolidBrush(rateColor);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("HIT", centerFont, centerBrush, new RectangleF(ringX, ringY, ringD, ringD), sfC);
        }
    }

    // ==================== KPI 3: 总输出 & 思考 + 输入输出比 + 双色进度条 ====================

    private sealed class OutputThinkingKpiCard : BentoKpiCardBase
    {
        private string _heroText = "--";
        private string _ioBadge = "无输出";
        private string _thinkHighlight = "0 (0.0%)";
        private double _thinkRatio;
        private bool _hasOutput;

        public OutputThinkingKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            if (snap is null || snap.OutputTokens <= 0)
            {
                _heroText = snap is null ? "--" : "0";
                _ioBadge = "无输出";
                _thinkHighlight = "0 (0.0%)";
                _thinkRatio = 0.0;
                _hasOutput = false;
                Invalidate();
                return;
            }

            _hasOutput = true;
            _heroText = FormatDisplayTokens(snap.OutputTokens, unitMode);
            long ioRatio = (long)Math.Round((double)snap.TotalInputTokens / snap.OutputTokens);
            _ioBadge = ioRatio > 0 ? $"输入输出比 {ioRatio}:1" : "纯输出";
            _thinkRatio = Math.Clamp(snap.ReasoningShare, 0.0, 1.0);
            _thinkHighlight = $"{FormatDisplayTokens(snap.ReasoningTokens, unitMode)} ({TokenAggregatorService.FormatPercent(_thinkRatio)})";

            long regular = Math.Max(0, snap.OutputTokens - snap.ReasoningTokens);
            SharedToolTip.SetToolTip(
                this,
                $"总输出：{snap.OutputTokens:N0} tokens\n" +
                $"常规输出：{regular:N0}\n" +
                $"深度思考 (Thinking)：{snap.ReasoningTokens:N0}（占比 {TokenAggregatorService.FormatPercent(_thinkRatio)}）");
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int dpi = DeviceDpi;
            RectangleF card = PaintCardShell(g, dpi);
            PaintHeaderRow(g, card, dpi, DarkPalette.AccentThink, "总输出 & 思考", _ioBadge);

            float padX = DarkPalette.Sf(16f, dpi);
            float contentW = Math.Max(20f, card.Width - padX * 2f);

            PaintHeroNumber(g, new RectangleF(card.X + padX - DarkPalette.Sf(1f, dpi), card.Y + DarkPalette.Sf(42f, dpi), contentW, DarkPalette.Sf(34f, dpi)), _heroText, DarkPalette.TextPrimary, dpi);

            // 副文：含思考 + 紫色高亮数字
            float subY = card.Y + DarkPalette.Sf(78f, dpi);
            float subH = DarkPalette.Sf(15f, dpi);
            using (var regFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular))
            using (var boldFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Bold))
            using (var secBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var thinkBrush = new SolidBrush(DarkPalette.AccentThink))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                const string prefix = "含思考 ";
                float pw = g.MeasureString(prefix, regFont, 120, StringFormat.GenericTypographic).Width;
                g.DrawString(prefix, regFont, secBrush, new RectangleF(card.X + padX, subY, pw + 4f, subH), sf);
                g.DrawString(_thinkHighlight, boldFont, thinkBrush, new RectangleF(card.X + padX + pw + DarkPalette.Sf(2f, dpi), subY, Math.Max(20f, contentW - pw), subH), sf);
            }

            // 底部双色比例条（常规输出蓝青 + 深度思考紫）
            float barH = DarkPalette.Sf(6.5f, dpi);
            var barRect = new RectangleF(card.X + padX, card.Bottom - DarkPalette.Sf(36f, dpi), contentW, barH);
            float r = barH * 0.5f;
            using (var track = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, track, barRect, r);
            }

            if (_hasOutput)
            {
                using var clip = DarkPalette.CreateRoundedRect(barRect, r);
                GraphicsState st = g.Save();
                g.SetClip(clip);

                float regularW = (float)(barRect.Width * (1.0 - _thinkRatio));
                if (regularW > 0.5f)
                {
                    var regRect = new RectangleF(barRect.X, barRect.Y, regularW, barRect.Height);
                    using var regGrad = new LinearGradientBrush(regRect, DarkPalette.ToolAntigravity, DarkPalette.CyanAccent, 0f);
                    g.FillRectangle(regGrad, regRect);
                }

                float thinkW = Math.Max(0f, barRect.Width - regularW);
                if (thinkW > 0.5f)
                {
                    var thRect = new RectangleF(barRect.X + regularW, barRect.Y, thinkW, barRect.Height);
                    Color endViolet = DarkPalette.Blend(Color.FromArgb(0xE8, 0x79, 0xF9), DarkPalette.AccentThink, 0.55f);
                    using var thGrad = new LinearGradientBrush(thRect, DarkPalette.AccentThink, endViolet, 0f);
                    g.FillRectangle(thGrad, thRect);
                }

                g.Restore(st);
            }

            // 底部左右标签
            float legY = card.Bottom - DarkPalette.Sf(23f, dpi);
            float legH = DarkPalette.Sf(14f, dpi);
            using var legFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var purpleBrush = new SolidBrush(DarkPalette.AccentThink);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString("常规输出", legFont, mutBrush, new RectangleF(card.X + padX, legY, contentW * 0.45f, legH), sfL);
            g.DrawString("深度思考 (Thinking)", legFont, purpleBrush, new RectangleF(card.X + padX + contentW * 0.42f, legY, contentW * 0.58f, legH), sfR);
        }
    }

    // ==================== KPI 4: 等效 API 账单 + 缓存已省胶囊 ====================

    private sealed class EstCostKpiCard : BentoKpiCardBase
    {
        private string _costText = "$0.00";
        private string _savedPillText = "缓存已省 $0.00 (0.0%)";
        private bool _hasSavings;
        private string _rateHint = "本地估价";

        public EstCostKpiCard(ThemedToolTip tip) : base(tip) { }

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
        {
            if (snap is null)
            {
                _costText = "--";
                _savedPillText = "缓存已省 --";
                _hasSavings = false;
                Invalidate();
                return;
            }

            double est = snap.EstimatedCostUsd;
            double saved = snap.CacheSavedUsd;
            double raw = est + saved;
            double savePct = raw > 0.0001 ? saved / raw * 100.0 : 0.0;

            _rateHint = snap.ByModel.Any(m => m.PriceSource is PriceSource.Fallback or PriceSource.Mixed)
                ? "含默认或混合费率" : snap.ByModel.Any(m => m.PriceSource == PriceSource.Custom)
                    ? "含自定义费率" : "本地估价";
            _costText = ModelPricingService.FormatUsd(est);
            _savedPillText = $"缓存已省 {ModelPricingService.FormatUsd(saved)} ({savePct:0.0}%)";
            _hasSavings = saved > 0.004;

            SharedToolTip.SetToolTip(
                this,
                $"{_rateHint}，费率来源见各模型详情\n" +
                $"预估等效费用：{_costText}\n" +
                $"若无 Prompt Cache 预估原价：{ModelPricingService.FormatUsd(raw)}\n" +
                $"缓存累计已省：{ModelPricingService.FormatUsd(saved)}（节省 {savePct:0.0}%）");
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int dpi = DeviceDpi;
            RectangleF card = PaintCardShell(g, dpi);
            PaintHeaderRow(g, card, dpi, DarkPalette.ToolDsh, "等效 API 账单", _rateHint, plainRightHint: true);

            float padX = DarkPalette.Sf(16f, dpi);
            float contentW = Math.Max(20f, card.Width - padX * 2f);

            PaintHeroNumber(g, new RectangleF(card.X + padX - DarkPalette.Sf(1f, dpi), card.Y + DarkPalette.Sf(42f, dpi), contentW, DarkPalette.Sf(34f, dpi)), _costText, DarkPalette.TextPrimary, dpi);

            // 底部绿色高亮节省胶囊（左侧矢量勾选圆标 + 文案，与其余卡片底部留白一致）
            float pillH = DarkPalette.Sf(25f, dpi);
            float pillY = card.Bottom - DarkPalette.Sf(38f, dpi);
            using var pillFont = DarkPalette.CreateUiPixelFont(10.6f, dpi, FontStyle.Bold);
            float iconD = DarkPalette.Sf(12f, dpi);
            float iconGap = DarkPalette.Sf(6f, dpi);
            float textW = g.MeasureString(_savedPillText, pillFont, 320, StringFormat.GenericTypographic).Width;
            float pillW = Math.Min(contentW, DarkPalette.Sf(18f, dpi) + iconD + iconGap + textW);
            var pillRect = new RectangleF(card.X + padX, pillY, pillW, pillH);

            Color accent = _hasSavings ? DarkPalette.CacheHigh : DarkPalette.TextMuted;
            using var fill = new SolidBrush(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 24 : 30));
            using var border = new Pen(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 90 : 85), 1f);
            using var fg = new SolidBrush(accent);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            DarkPalette.FillRoundedRect(g, fill, pillRect, rad);
            DarkPalette.DrawRoundedRect(g, border, pillRect, rad);

            float ix = pillRect.X + DarkPalette.Sf(9f, dpi);
            float iy = pillRect.Y + (pillH - iconD) * 0.5f;
            using var iconPen = new Pen(accent, Math.Max(1.3f, DarkPalette.Sf(1.45f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawEllipse(iconPen, ix, iy, iconD, iconD);
            g.DrawLines(iconPen, [
                new PointF(ix + iconD * 0.27f, iy + iconD * 0.52f),
                new PointF(ix + iconD * 0.45f, iy + iconD * 0.70f),
                new PointF(ix + iconD * 0.75f, iy + iconD * 0.34f)
            ]);

            float tx = ix + iconD + iconGap;
            g.DrawString(_savedPillText, pillFont, fg, new RectangleF(tx, pillRect.Y, Math.Max(20f, pillRect.Right - tx - DarkPalette.Sf(6f, dpi)), pillH), sf);
        }
    }
}
