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
/// 总览页底部模型消耗明细卡片：
/// - 顶栏：标题 + 模型数徽章 + 展开提示 + 实时搜索输入框（支持一键清空）；
/// - 7 列全自绘可排序表格：工具 / 模型（带展开箭头）/ 新输入 / 缓存命中率 / 输出(含思考) / 等效费用 / 总 Token；
/// - 点击任意行瞬时展开/收起手风琴抽屉：展示真实调用数、单次均值、缓存复用倍数、缓存已省、产出性价比及 4 段 Token 构成彩条。
/// </summary>
public sealed class ModelBreakdownCard : Control
{
    private const float HeaderBarLogicalH = 52f;
    private const float ColHeaderLogicalH = 34f;
    private const float RowLogicalH = 50f;
    private const float DrawerLogicalH = 114f;
    private const float DrawerCompactLogicalH = 144f;
    private const float EmptyStateLogicalH = 88f;
    private const float BottomPadLogicalH = 10f;

    private readonly ThemedToolTip? _toolTip;
    private readonly SearchInputBox _searchBox;
    private readonly List<ModelUsageRow> _sourceRows = [];
    private List<ModelUsageRow> _visibleRows = [];
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private CodexHealthStateSnapshot _codexHealth = CodexHealthStateSnapshot.Empty;

    private SortKey _sortKey = SortKey.TotalTokens;
    private bool _sortDesc = true;
    private string? _expandedRowKey;
    private int _hoveredRowIndex = -1;
    private int _hoveredHeaderCol = -1;
    private string? _hoveredHealthModel;
    private string _lastToolTipKey = string.Empty;

    private readonly List<(int RowIndex, RectangleF MainRect, RectangleF DrawerRect)> _rowLayouts = [];
    private readonly List<(string ModelName, RectangleF BadgeRect)> _healthBadgeHits = [];
    private RectangleF[] _colHeaderRects = new RectangleF[7];

    public event Action? PreferredHeightChanged;
    public event Action<string>? CodexModelInspectRequested;

    public ModelBreakdownCard(ThemedToolTip? sharedToolTip = null)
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

        _searchBox = new SearchInputBox();
        _searchBox.QueryChanged += _ => RebuildVisibleRows(notifyHeight: true);
        Controls.Add(_searchBox);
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

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
    {
        _unitMode = unitMode;
        _sourceRows.Clear();
        if (snap is not null)
        {
            _sourceRows.AddRange(snap.ByModel);
        }

        RebuildVisibleRows(notifyHeight: true);
    }

    public void UpdateCodexHealth(CodexHealthStateSnapshot healthState)
    {
        _codexHealth = healthState ?? CodexHealthStateSnapshot.Empty;
        Invalidate();
    }

    public void ApplyTheme()
    {
        _searchBox.ApplyTheme();
        Invalidate(true);
    }

    public void ExpandFirstRow()
    {
        if (_visibleRows.Count > 0)
        {
            _expandedRowKey = GetRowKey(_visibleRows[0]);
            PreferredHeightChanged?.Invoke();
            Invalidate();
        }
    }

    public void CollapseAllRows()
    {
        if (_expandedRowKey is not null)
        {
            _expandedRowKey = null;
            PreferredHeightChanged?.Invoke();
            Invalidate();
        }
    }

    public int GetPreferredHeight(int availableWidth, int dpi)
    {
        float bodyH;
        if (_visibleRows.Count == 0)
        {
            bodyH = DarkPalette.Sf(EmptyStateLogicalH, dpi);
        }
        else
        {
            bodyH = _visibleRows.Count * DarkPalette.Sf(RowLogicalH, dpi);
            ModelUsageRow? expandedRow = _expandedRowKey is not null
                ? _visibleRows.FirstOrDefault(r => GetRowKey(r) == _expandedRowKey)
                : null;
            if (expandedRow is not null)
            {
                bool compactDrawer = IsCompactDrawerWidth(availableWidth, dpi);
                bodyH += GetDrawerHeightPx(expandedRow, compactDrawer, dpi);
            }
        }

        float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
        float total = DarkPalette.Sf(HeaderBarLogicalH + ColHeaderLogicalH + BottomPadLogicalH, dpi) + bodyH + shadowPad;
        return (int)Math.Ceiling(total);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutSearchBox();
    }

    private void LayoutSearchBox()
    {
        int dpi = DeviceDpi;
        int padX = DarkPalette.S(18f, dpi);
        int boxH = DarkPalette.S(28f, dpi);
        int boxW = Width < DarkPalette.S(900f, dpi) ? DarkPalette.S(184f, dpi) : DarkPalette.S(236f, dpi);
        int topY = (DarkPalette.S(HeaderBarLogicalH, dpi) - boxH) / 2;
        _searchBox.Bounds = new Rectangle(Math.Max(padX, Width - padX - boxW), topY, boxW, boxH);
    }

    private void RebuildVisibleRows(bool notifyHeight)
    {
        string q = _searchBox.Query.Trim();
        IEnumerable<ModelUsageRow> seq = _sourceRows;
        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(r =>
                r.ModelName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.ToolDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || DarkPalette.GetToolShortCode(r.Tool).Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        _visibleRows = SortRows(seq).ToList();

        if (_hoveredRowIndex >= _visibleRows.Count)
        {
            _hoveredRowIndex = -1;
        }

        if (notifyHeight)
        {
            PreferredHeightChanged?.Invoke();
        }

        Invalidate();
    }

    private IEnumerable<ModelUsageRow> SortRows(IEnumerable<ModelUsageRow> rows) => (_sortKey, _sortDesc) switch
    {
        (SortKey.Tool, false) => rows.OrderBy(r => r.ToolDisplayName, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.TotalTokens),
        (SortKey.Tool, true) => rows.OrderByDescending(r => r.ToolDisplayName, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.TotalTokens),
        (SortKey.Model, false) => rows.OrderBy(r => r.ModelName, StringComparer.OrdinalIgnoreCase),
        (SortKey.Model, true) => rows.OrderByDescending(r => r.ModelName, StringComparer.OrdinalIgnoreCase),
        (SortKey.NewInput, false) => rows.OrderBy(r => r.UncachedInputTokens),
        (SortKey.NewInput, true) => rows.OrderByDescending(r => r.UncachedInputTokens),
        (SortKey.CacheHit, false) => rows.OrderBy(r => r.TotalInputTokens > 0 ? r.CacheHitRate : -1.0),
        (SortKey.CacheHit, true) => rows.OrderByDescending(r => r.TotalInputTokens > 0 ? r.CacheHitRate : -1.0),
        (SortKey.Output, false) => rows.OrderBy(r => r.OutputTokens),
        (SortKey.Output, true) => rows.OrderByDescending(r => r.OutputTokens),
        (SortKey.EstCost, false) => rows.OrderBy(r => r.EstimatedCostUsd),
        (SortKey.EstCost, true) => rows.OrderByDescending(r => r.EstimatedCostUsd),
        (SortKey.TotalTokens, false) => rows.OrderBy(r => r.TotalTokens),
        _ => rows.OrderByDescending(r => r.TotalTokens)
    };

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int nextHeader = -1;
        for (int c = 0; c < _colHeaderRects.Length; c++)
        {
            if (_colHeaderRects[c].Contains(e.Location))
            {
                nextHeader = c;
                break;
            }
        }

        int nextRow = -1;
        for (int i = 0; i < _rowLayouts.Count; i++)
        {
            if (_rowLayouts[i].MainRect.Contains(e.Location))
            {
                nextRow = _rowLayouts[i].RowIndex;
                break;
            }
        }

        string? nextHealthModel = null;
        for (int i = 0; i < _healthBadgeHits.Count; i++)
        {
            if (_healthBadgeHits[i].BadgeRect.Contains(e.Location))
            {
                nextHealthModel = _healthBadgeHits[i].ModelName;
                break;
            }
        }

        Cursor = (nextHeader >= 0 || nextRow >= 0 || nextHealthModel is not null)
            ? Cursors.Hand
            : Cursors.Default;
        if (nextHeader != _hoveredHeaderCol
            || nextRow != _hoveredRowIndex
            || !string.Equals(nextHealthModel, _hoveredHealthModel, StringComparison.OrdinalIgnoreCase))
        {
            _hoveredHeaderCol = nextHeader;
            _hoveredRowIndex = nextRow;
            _hoveredHealthModel = nextHealthModel;
            Invalidate();
        }

        if (_toolTip is not null)
        {
            if (nextHealthModel is not null)
            {
                CodexModelHealthView? hv = _codexHealth.TryGetModel(nextHealthModel);
                string tipKey = $"badge|{nextHealthModel}|{hv?.EffectiveLevel}|{hv?.BadgeText}";
                if (!string.Equals(tipKey, _lastToolTipKey, StringComparison.Ordinal))
                {
                    _lastToolTipKey = tipKey;
                    string summary = hv?.LatestProbe is { Succeeded: true } lp
                        ? $"{lp.Headline}（{lp.ProbedAt.ToLocalTime():HH:mm} 实测）"
                        : (hv?.Passive?.Reason ?? "Codex 健康状态");
                    _toolTip.SetToolTip(this, $"{nextHealthModel} · {summary}\n点击前往「模型体检」页查看明细或切换档位复测");
                }
            }
            else if (nextRow >= 0 && nextRow < _visibleRows.Count)
            {
                ModelUsageRow r = _visibleRows[nextRow];
                CodexModelHealthView? health = r.Tool == ToolSource.Codex ? _codexHealth.TryGetModel(r.ModelName) : null;
                string healthKey = health is null ? string.Empty : $"{health.EffectiveLevel}|{health.BadgeText}|{health.LatestProbe?.ProbedAt.Ticks ?? 0}";
                string tipKey = $"{r.Tool}|{r.ModelName}|{r.TotalTokens}|{_unitMode}|{healthKey}";
                if (!string.Equals(tipKey, _lastToolTipKey, StringComparison.Ordinal))
                {
                    _lastToolTipKey = tipKey;
                    string rate = r.PriceSource switch
                    {
                        PriceSource.Custom => "自定义", PriceSource.Free => "免费", PriceSource.Fallback => "默认估价",
                        PriceSource.Mixed => "混合费率", _ => "模型系列估价"
                    };
                    string provider = string.IsNullOrWhiteSpace(r.ProviderHint) ? r.ToolDisplayName : r.ProviderHint;
                    string costStr = r.IsFreeModel ? "Free" : ModelPricingService.FormatUsd(r.EstimatedCostUsd);
                    string healthLine = string.Empty;
                    if (health is not null && (health.IsProbing || health.EffectiveLevel is CodexHealthLevel.Suspected or CodexHealthLevel.Degraded || health.LatestProbe is { Succeeded: true }))
                    {
                        string statusSummary = health.LatestProbe is { Succeeded: true } lp
                            ? $"{lp.Headline}（{lp.ProbedAt.ToLocalTime():HH:mm}）"
                            : (health.Passive?.Reason ?? "可前往「模型体检」验真");
                        healthLine = $"\n模型体检：{statusSummary}";
                    }
                    string tip =
                        $"{r.ModelName}\n"
                        + $"来源：{r.ToolDisplayName} · 供应商：{provider}\n"
                        + $"总消耗：{r.TotalTokens:N0} tokens（{r.Calls:N0} 次调用）\n"
                        + $"缓存读取：{r.CacheReadTokens:N0}（命中率 {TokenAggregatorService.FormatPercent(r.CacheHitRate)}）\n"
                        + $"新输入：{r.UncachedInputTokens:N0} · 输出：{r.OutputTokens:N0}（思考 {r.ReasoningTokens:N0}）\n"
                        + $"等效费用：{costStr}（{rate}） · 缓存已省 {ModelPricingService.FormatUsd(r.CacheSavedUsd)}"
                        + healthLine + "\n"
                        + "点击行可展开或收起 4 段 Token 构成解剖";
                    _toolTip.SetToolTip(this, tip);
                }
            }
            else if (!string.IsNullOrEmpty(_lastToolTipKey))
            {
                _lastToolTipKey = string.Empty;
                _toolTip.SetToolTip(this, string.Empty);
            }
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredHeaderCol != -1 || _hoveredRowIndex != -1 || _hoveredHealthModel is not null)
        {
            _hoveredHeaderCol = -1;
            _hoveredRowIndex = -1;
            _hoveredHealthModel = null;
            Cursor = Cursors.Default;
            Invalidate();
        }

        if (_toolTip is not null && !string.IsNullOrEmpty(_lastToolTipKey))
        {
            _lastToolTipKey = string.Empty;
            _toolTip.SetToolTip(this, string.Empty);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        // 0) 点击 Codex 轻状态徽章直接跳转到「模型体检」页并自动预选该模型
        for (int i = 0; i < _healthBadgeHits.Count; i++)
        {
            if (_healthBadgeHits[i].BadgeRect.Contains(e.Location))
            {
                CodexModelInspectRequested?.Invoke(_healthBadgeHits[i].ModelName);
                return;
            }
        }

        // 1) 点击表头排序
        for (int c = 0; c < _colHeaderRects.Length; c++)
        {
            if (_colHeaderRects[c].Contains(e.Location))
            {
                var clicked = (SortKey)c;
                if (_sortKey == clicked)
                {
                    _sortDesc = !_sortDesc;
                }
                else
                {
                    _sortKey = clicked;
                    _sortDesc = clicked is not (SortKey.Tool or SortKey.Model);
                }

                RebuildVisibleRows(notifyHeight: false);
                return;
            }
        }

        // 2) 点击任意模型行展开 / 收起手风琴抽屉
        for (int i = 0; i < _rowLayouts.Count; i++)
        {
            if (_rowLayouts[i].MainRect.Contains(e.Location))
            {
                int idx = _rowLayouts[i].RowIndex;
                if (idx >= 0 && idx < _visibleRows.Count)
                {
                    string key = GetRowKey(_visibleRows[idx]);
                    _expandedRowKey = _expandedRowKey == key ? null : key;
                    PreferredHeightChanged?.Invoke();
                    Invalidate();
                }

                return;
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
        var card = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(4f, Height - 1f - shadowPad));
        DarkPalette.PaintBentoCard(g, card, dpi, hovered: false);

        float cardRadius = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
        using var cardClip = DarkPalette.CreateRoundedRect(RectangleF.Inflate(card, -0.5f, -0.5f), Math.Max(1f, cardRadius - 0.5f));
        GraphicsState clipState = g.Save();
        g.SetClip(cardClip);

        // 1. 顶部工具栏（标题 + 数量徽章 + 提示语）
        float headerH = DarkPalette.Sf(HeaderBarLogicalH, dpi);
        PaintTopHeader(g, card, headerH, dpi);

        // 2. 7 列可排序表头
        float colHeaderY = card.Y + headerH;
        float colHeaderH = DarkPalette.Sf(ColHeaderLogicalH, dpi);
        float[] colX = ComputeColumnBounds(card, dpi, out float[] colW);
        PaintColumnHeaders(g, card, colHeaderY, colHeaderH, colX, colW, dpi);

        // 3. 模型数据行 + 展开抽屉（跳过滚出视口的不可见行绘制）
        float curY = colHeaderY + colHeaderH;
        _rowLayouts.Clear();
        _healthBadgeHits.Clear();
        RectangleF visibleBounds = ScrollPerformanceHelper.GetVisibleLocalBounds(this, e.ClipRectangle);

        if (_visibleRows.Count == 0)
        {
            using var emptyFont = DarkPalette.CreateUiPixelFont(11.8f, dpi, FontStyle.Regular);
            using var emptyBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            string msg = string.IsNullOrWhiteSpace(_searchBox.Query) ? "当前筛选范围内暂无模型消耗记录" : "未找到匹配的模型记录";
            g.DrawString(msg, emptyFont, emptyBrush, new RectangleF(card.X, curY, card.Width, DarkPalette.Sf(EmptyStateLogicalH, dpi)), sfC);
        }
        else
        {
            float rowH = DarkPalette.Sf(RowLogicalH, dpi);
            bool compactDrawer = IsCompactDrawerWidth(Width, dpi);

            for (int i = 0; i < _visibleRows.Count; i++)
            {
                ModelUsageRow row = _visibleRows[i];
                bool isExpanded = _expandedRowKey == GetRowKey(row);
                bool isHovered = i == _hoveredRowIndex;

                var mainRect = new RectangleF(card.X, curY, card.Width, rowH);
                if (mainRect.Bottom >= visibleBounds.Top && mainRect.Top <= visibleBounds.Bottom)
                {
                    PaintModelRow(g, mainRect, row, colX, colW, isHovered, isExpanded, dpi);
                }
                curY += rowH;

                RectangleF drawerRect = RectangleF.Empty;
                if (isExpanded)
                {
                    float drawerH = GetDrawerHeightPx(row, compactDrawer, dpi);
                    drawerRect = new RectangleF(card.X, curY, card.Width, drawerH);
                    if (drawerRect.Bottom >= visibleBounds.Top && drawerRect.Top <= visibleBounds.Bottom)
                    {
                        PaintExpandedDrawer(g, drawerRect, row, compactDrawer, dpi);
                    }
                    curY += drawerH;
                }

                _rowLayouts.Add((i, mainRect, drawerRect));

                // 行底分隔线
                if (i < _visibleRows.Count - 1 && curY >= visibleBounds.Top - 2f && curY <= visibleBounds.Bottom + 2f)
                {
                    using var sep = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(sep, card.X + DarkPalette.Sf(16f, dpi), curY - 0.5f, card.Right - DarkPalette.Sf(16f, dpi), curY - 0.5f);
                }
            }
        }

        g.Restore(clipState);

        // 重描一次外框与 Terminal HUD 角标确保不被内部行底色压暗
        using (var borderPen = new Pen(DarkPalette.Border, 1f))
        {
            DarkPalette.DrawRoundedRect(g, borderPen, card, cardRadius);
        }
        if (DarkPalette.Current.ShowHudCorners)
        {
            DarkPalette.PaintHudCorners(g, card, dpi);
        }
    }

    private void PaintTopHeader(Graphics g, RectangleF card, float headerH, int dpi)
    {
        float padX = DarkPalette.Sf(18f, dpi);
        using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
        {
            g.DrawLine(sep, card.Left, card.Y + headerH - 0.5f, card.Right, card.Y + headerH - 0.5f);
        }

        using var titleFont = DarkPalette.CreateUiPixelFont(13.2f, dpi, FontStyle.Bold);
        using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        const string title = "模型消耗明细";
        float titleW = g.MeasureString(title, titleFont, 220, StringFormat.GenericTypographic).Width;
        g.DrawString(title, titleFont, titleBrush, new RectangleF(card.X + padX, card.Y, titleW + 4f, headerH), sfL);

        string badgeText = $"{_visibleRows.Count} 个模型";
        using var badgeFont = DarkPalette.CreateUiPixelFont(10.4f, dpi, FontStyle.Regular);
        float bw = g.MeasureString(badgeText, badgeFont, 140, StringFormat.GenericTypographic).Width + DarkPalette.Sf(14f, dpi);
        float bh = DarkPalette.Sf(20f, dpi);
        var bRect = new RectangleF(card.X + padX + titleW + DarkPalette.Sf(10f, dpi), card.Y + (headerH - bh) * 0.5f, bw, bh);

        using (var fill = new SolidBrush(DarkPalette.SubtleBg))
        using (var fg = new SolidBrush(DarkPalette.TextSecondary))
        using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            DarkPalette.FillRoundedRect(g, fill, bRect, bh * 0.5f);
            g.DrawString(badgeText, badgeFont, fg, bRect, sfC);
        }

        float hintX = bRect.Right + DarkPalette.Sf(12f, dpi);
        float maxHintW = _searchBox.Left - hintX - DarkPalette.Sf(10f, dpi);
        if (maxHintW >= DarkPalette.Sf(140f, dpi))
        {
            using var hintFont = DarkPalette.CreateUiPixelFont(10.4f, dpi, FontStyle.Regular);
            using var hintBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfClip = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString("点击任意行展开 4 段 Token 构成与效率分析", hintFont, hintBrush, new RectangleF(hintX, card.Y, maxHintW, headerH), sfClip);
        }
    }

    private float[] ComputeColumnBounds(RectangleF card, int dpi, out float[] widths)
    {
        float padL = DarkPalette.Sf(18f, dpi);
        float padR = DarkPalette.Sf(18f, dpi);
        float innerW = Math.Max(420f, card.Width - padL - padR);
        bool compact = innerW < DarkPalette.Sf(820f, dpi);

        // 7 列：0工具 | 1模型(Fill) | 2新输入 | 3缓存命中率 | 4输出(含思考) | 5等效费用 | 6总 Token
        float w0 = DarkPalette.Sf(compact ? 102f : 110f, dpi);
        float w2 = DarkPalette.Sf(compact ? 74f : 92f, dpi);
        float w3 = DarkPalette.Sf(compact ? 116f : 156f, dpi);
        float w4 = DarkPalette.Sf(compact ? 96f : 118f, dpi);
        float w5 = DarkPalette.Sf(compact ? 68f : 86f, dpi);
        float w6 = DarkPalette.Sf(compact ? 86f : 104f, dpi);
        float minModel = DarkPalette.Sf(compact ? 140f : 196f, dpi);

        float fixedSum = w0 + w2 + w3 + w4 + w5 + w6;
        if (fixedSum + minModel > innerW && fixedSum > 1f)
        {
            float scale = Math.Max(0.68f, (innerW - minModel) / fixedSum);
            w0 *= scale;
            w2 *= scale;
            w3 *= scale;
            w4 *= scale;
            w5 *= scale;
            w6 *= scale;
            fixedSum = w0 + w2 + w3 + w4 + w5 + w6;
        }

        float w1 = Math.Max(DarkPalette.Sf(110f, dpi), innerW - fixedSum);
        widths = [w0, w1, w2, w3, w4, w5, w6];

        var xs = new float[7];
        float cur = card.X + padL;
        for (int i = 0; i < 7; i++)
        {
            xs[i] = cur;
            cur += widths[i];
        }

        return xs;
    }

    private void PaintColumnHeaders(Graphics g, RectangleF card, float y, float h, float[] colX, float[] colW, int dpi)
    {
        using (var bg = new SolidBrush(DarkPalette.SurfaceAlt))
        using (var line = new Pen(DarkPalette.BorderSubtle, 1f))
        {
            g.FillRectangle(bg, card.X, y, card.Width, h);
            g.DrawLine(line, card.Left, y + h - 0.5f, card.Right, y + h - 0.5f);
        }

        (string Title, StringAlignment Align)[] headers =
        [
            ("工具", StringAlignment.Near),
            ("模型", StringAlignment.Near),
            ("新输入", StringAlignment.Far),
            ("缓存命中率", StringAlignment.Far),
            ("输出 (含思考)", StringAlignment.Far),
            ("等效费用", StringAlignment.Far),
            ("总 Token", StringAlignment.Far)
        ];

        for (int c = 0; c < 7; c++)
        {
            var rect = new RectangleF(colX[c], y, colW[c], h);
            _colHeaderRects[c] = rect;

            bool isSorted = (int)_sortKey == c;
            bool isHov = _hoveredHeaderCol == c;
            string label = headers[c].Title;
            if (isSorted)
            {
                string arrow = _sortDesc ? "▼" : "▲";
                label = headers[c].Align == StringAlignment.Far ? $"{arrow} {label}" : $"{label} {arrow}";
            }

            Color fg = isSorted ? DarkPalette.PillActiveText : (isHov ? DarkPalette.TextPrimary : DarkPalette.TextMuted);
            using var font = DarkPalette.CreateUiPixelFont(10.6f, dpi, isSorted ? FontStyle.Bold : FontStyle.Regular);
            using var brush = new SolidBrush(fg);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = headers[c].Align,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            float padH = DarkPalette.Sf(4f, dpi);
            var textRect = new RectangleF(rect.X + padH, rect.Y, Math.Max(10f, rect.Width - padH * 2f), rect.Height);
            g.DrawString(label, font, brush, textRect, sf);
        }
    }

    private void PaintModelRow(
        Graphics g,
        RectangleF rowRect,
        ModelUsageRow row,
        float[] colX,
        float[] colW,
        bool hovered,
        bool expanded,
        int dpi)
    {
        if (expanded)
        {
            using var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 16 : 24));
            g.FillRectangle(bg, rowRect);
        }
        else if (hovered)
        {
            using var bg = new SolidBrush(DarkPalette.SurfaceHover);
            g.FillRectangle(bg, rowRect);
        }

        float cy = rowRect.Y + rowRect.Height * 0.5f;
        float padH = DarkPalette.Sf(4f, dpi);

        // 列 0：工具（发光圆点 + 名称）
        {
            Color toolColor = DarkPalette.GetToolColor(row.Tool);
            float dotD = DarkPalette.Sf(7f, dpi);
            float dx = colX[0] + padH;
            using (var glow = new SolidBrush(DarkPalette.WithAlpha(toolColor, 55)))
            {
                float gd = dotD + DarkPalette.Sf(4f, dpi);
                g.FillEllipse(glow, dx - DarkPalette.Sf(2f, dpi), cy - gd * 0.5f, gd, gd);
            }
            using (var db = new SolidBrush(toolColor))
            {
                g.FillEllipse(db, dx, cy - dotD * 0.5f, dotD, dotD);
            }

            float tx = dx + dotD + DarkPalette.Sf(7.5f, dpi);
            using var font = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular);
            using var brush = new SolidBrush(DarkPalette.TextSecondary);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(row.ToolDisplayName, font, brush, new RectangleF(tx, rowRect.Y, Math.Max(10f, colX[0] + colW[0] - tx - padH), rowRect.Height), sf);
        }

        // 列 1：模型名 + (Codex 健康微徽章) + 展开指示箭头
        {
            float chevronW = DarkPalette.Sf(12f, dpi);
            float tx = colX[1] + padH;
            float colRight = colX[1] + colW[1] - padH;

            CodexModelHealthView? health = row.Tool == ToolSource.Codex ? _codexHealth.TryGetModel(row.ModelName) : null;
            bool hasFreshActiveProbe = health?.LatestProbe is { Succeeded: true } fp
                && (DateTimeOffset.Now - fp.ProbedAt).TotalMinutes <= CodexModelHealthView.ActiveProbeFreshMinutes;
            // 仅在异常、探测中或近期刚主动实测过时呈现极轻状态徽章，点击直达「模型体检」页
            bool showHealthBadge = health is not null
                && (health.IsProbing
                    || health.EffectiveLevel is CodexHealthLevel.Suspected or CodexHealthLevel.Degraded
                    || hasFreshActiveProbe);
            float badgeReserveW = 0f;
            string badgeLabel = showHealthBadge ? health!.BadgeText : string.Empty;
            using var badgeFont = DarkPalette.CreateUiPixelFont(9.0f, dpi, FontStyle.Bold);
            if (showHealthBadge && !string.IsNullOrEmpty(badgeLabel))
            {
                float pillW = MeasureSingleLineWidth(g, badgeLabel, badgeFont) + DarkPalette.Sf(17f, dpi);
                if (colW[1] >= DarkPalette.Sf(190f, dpi))
                {
                    badgeReserveW = pillW + DarkPalette.Sf(6f, dpi);
                }
                else
                {
                    badgeReserveW = DarkPalette.Sf(13f, dpi);
                    badgeLabel = string.Empty;
                }
            }

            float maxTextW = Math.Max(20f, colRight - tx - chevronW - badgeReserveW - DarkPalette.Sf(8f, dpi));

            using var font = DarkPalette.CreateUiPixelFont(11.8f, dpi, FontStyle.Bold);
            using var brush = new SolidBrush(DarkPalette.TextPrimary);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            float measuredW = Math.Min(maxTextW, MeasureSingleLineWidth(g, row.ModelName, font));
            g.DrawString(row.ModelName, font, brush, new RectangleF(tx, rowRect.Y, maxTextW, rowRect.Height), sf);

            float nextX = tx + measuredW + DarkPalette.Sf(7f, dpi);

            if (showHealthBadge && health is not null)
            {
                Color hColor = ResolveHealthColor(health.EffectiveLevel, health.IsProbing);
                bool badgeHovered = string.Equals(_hoveredHealthModel, row.ModelName, StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(badgeLabel))
                {
                    float pillW = badgeReserveW - DarkPalette.Sf(6f, dpi);
                    float pillH = DarkPalette.Sf(17.5f, dpi);
                    var pillRect = new RectangleF(nextX, cy - pillH * 0.5f, pillW, pillH);
                    if (pillRect.Right + DarkPalette.Sf(10f, dpi) <= colRight)
                    {
                        using (var pBg = new SolidBrush(DarkPalette.WithAlpha(hColor, badgeHovered ? 54 : (DarkPalette.Current.IsLight ? 24 : 32))))
                        using (var pBd = new Pen(DarkPalette.WithAlpha(hColor, badgeHovered ? 190 : (DarkPalette.Current.IsLight ? 115 : 105)), 0.9f))
                        {
                            DarkPalette.FillRoundedRect(g, pBg, pillRect, pillH * 0.5f);
                            DarkPalette.DrawRoundedRect(g, pBd, pillRect, pillH * 0.5f);
                        }

                        float dotD = DarkPalette.Sf(5.2f, dpi);
                        float dotX = pillRect.X + DarkPalette.Sf(5.5f, dpi);
                        using (var db = new SolidBrush(hColor))
                        {
                            g.FillEllipse(db, dotX, cy - dotD * 0.5f, dotD, dotD);
                        }

                        using var bf = new SolidBrush(hColor);
                        using var sfB = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                        g.DrawString(badgeLabel, badgeFont, bf, new RectangleF(dotX + dotD + DarkPalette.Sf(3.5f, dpi), pillRect.Y, pillRect.Width, pillRect.Height), sfB);
                        _healthBadgeHits.Add((row.ModelName, pillRect));
                        nextX = pillRect.Right + DarkPalette.Sf(7f, dpi);
                    }
                }
                else if (nextX + DarkPalette.Sf(14f, dpi) <= colRight)
                {
                    float dotD = DarkPalette.Sf(6.5f, dpi);
                    var hitRect = new RectangleF(nextX - DarkPalette.Sf(3f, dpi), cy - DarkPalette.Sf(7f, dpi), dotD + DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi));
                    using var db = new SolidBrush(hColor);
                    g.FillEllipse(db, nextX, cy - dotD * 0.5f, dotD, dotD);
                    _healthBadgeHits.Add((row.ModelName, hitRect));
                    nextX += dotD + DarkPalette.Sf(6f, dpi);
                }
            }

            // 精致小箭头（展开时旋转 180 度并高亮蓝色）
            float cx = nextX + DarkPalette.Sf(1f, dpi);
            if (cx + DarkPalette.Sf(8f, dpi) <= colRight)
            {
                float half = DarkPalette.Sf(3.4f, dpi);
                float dy = DarkPalette.Sf(1.8f, dpi);
                using var chevPen = new Pen(expanded ? DarkPalette.PillActiveText : DarkPalette.TextMuted, Math.Max(1.3f, DarkPalette.Sf(1.45f, dpi)))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                PointF[] pts = expanded
                    ? [new(cx - half, cy + dy), new(cx, cy - dy), new(cx + half, cy + dy)]
                    : [new(cx - half, cy - dy), new(cx, cy + dy), new(cx + half, cy - dy)];
                g.DrawLines(chevPen, pts);
            }
        }

        // 列 2：新输入
        PaintRightValue(g, new RectangleF(colX[2] + padH, rowRect.Y, colW[2] - padH * 2f, rowRect.Height), FormatDisplayTokens(row.UncachedInputTokens, _unitMode), DarkPalette.TextSecondary, bold: false, dpi);

        // 列 3：缓存命中率（渐变条 + 百分比）
        PaintCacheRateCell(g, new RectangleF(colX[3] + padH, rowRect.Y, colW[3] - padH * 2f, rowRect.Height), row, dpi);

        // 列 4：输出 (双行：总输出 + 紫色“思考 xxx”)
        {
            var cell = new RectangleF(colX[4] + padH, rowRect.Y, colW[4] - padH * 2f, rowRect.Height);
            using var topFont = DarkPalette.CreateUiPixelFont(11.3f, dpi, FontStyle.Regular);
            using var botFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var topBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var botBrush = new SolidBrush(row.ReasoningTokens > 0 ? DarkPalette.AccentThink : DarkPalette.TextMuted);
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            string outStr = FormatDisplayTokens(row.OutputTokens, _unitMode);
            string thinkStr = row.ReasoningTokens > 0
                ? $"思考 {FormatDisplayTokens(row.ReasoningTokens, _unitMode)}"
                : "常规输出";

            g.DrawString(outStr, topFont, topBrush, new RectangleF(cell.X, rowRect.Y + DarkPalette.Sf(7f, dpi), cell.Width, DarkPalette.Sf(17f, dpi)), sfR);
            g.DrawString(thinkStr, botFont, botBrush, new RectangleF(cell.X, rowRect.Y + DarkPalette.Sf(26f, dpi), cell.Width, DarkPalette.Sf(15f, dpi)), sfR);
        }

        // 列 5：等效费用（免费模型显示翡翠绿 Free）
        {
            string costStr = row.IsFreeModel ? "Free" : ModelPricingService.FormatUsd(row.EstimatedCostUsd);
            Color costColor = row.IsFreeModel ? DarkPalette.CacheHigh : DarkPalette.TextSecondary;
            PaintRightValue(g, new RectangleF(colX[5] + padH, rowRect.Y, colW[5] - padH * 2f, rowRect.Height), costStr, costColor, bold: row.IsFreeModel, dpi);
        }

        // 列 6：总 Token（加粗）
        PaintRightValue(g, new RectangleF(colX[6] + padH, rowRect.Y, colW[6] - padH * 2f, rowRect.Height), FormatDisplayTokens(row.TotalTokens, _unitMode), DarkPalette.TextPrimary, bold: true, dpi);
    }

    private void PaintExpandedDrawer(Graphics g, RectangleF rect, ModelUsageRow row, bool compactDrawer, int dpi)
    {
        // 抽屉底纹与左侧 3px 主题高亮条
        Color drawerBg = DarkPalette.Current.IsLight
            ? DarkPalette.Blend(DarkPalette.Accent, DarkPalette.SurfaceAlt, 0.05f)
            : DarkPalette.Blend(DarkPalette.Accent, DarkPalette.Surface, 0.07f);
        using (var bg = new SolidBrush(drawerBg))
        {
            g.FillRectangle(bg, rect);
        }

        using (var accentStrip = new SolidBrush(DarkPalette.PillActiveText))
        {
            g.FillRectangle(accentStrip, rect.X, rect.Y, DarkPalette.Sf(3f, dpi), rect.Height);
        }

        using (var topSep = new Pen(DarkPalette.WithAlpha(DarkPalette.PillActiveBorder, 90), 1f))
        {
            g.DrawLine(topSep, rect.Left, rect.Top + 0.5f, rect.Right, rect.Top + 0.5f);
        }

        float padX = DarkPalette.Sf(22f, dpi);
        float contentW = Math.Max(100f, rect.Width - padX * 2f);

        // 第 1 行：左「Token 构成解剖 (model)」 | 右（窄屏折到第 2 行）真实效率摘要
        float row1Y = rect.Y + DarkPalette.Sf(13f, dpi);
        float row1H = DarkPalette.Sf(18f, dpi);

        long avgPerCall = row.Calls > 0 ? row.TotalTokens / row.Calls : 0;
        double reuse = row.UncachedInputTokens > 0 ? (double)row.CacheReadTokens / row.UncachedInputTokens : 0.0;
        string valuePerDollar = row.IsFreeModel
            ? "免费"
            : (row.EstimatedCostUsd > 0.0001
                ? $"{FormatDisplayTokens((long)Math.Round(row.OutputTokens / row.EstimatedCostUsd), _unitMode)}/$"
                : "--");

        (string Label, string Val, Color ValColor)[] metrics =
        [
            ("调用: ", $"{row.Calls:N0}", DarkPalette.TextPrimary),
            ("单次均值: ", FormatDisplayTokens(avgPerCall, _unitMode), DarkPalette.TextPrimary),
            ("缓存复用: ", row.CacheReadTokens == 0 ? "--" : row.UncachedInputTokens == 0 ? (row.CacheWriteTokens == 0 ? "全部命中" : "已复用") : reuse >= 0.1 ? $"{reuse:0.0}x" : "<0.1x", DarkPalette.PillActiveText),
            ("缓存已省: ", ModelPricingService.FormatUsd(row.CacheSavedUsd), DarkPalette.CacheHigh),
            ("产出性价比: ", valuePerDollar, DarkPalette.TextPrimary)
        ];

        using var mLabelFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular);
        using var mValFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
        using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
        using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        float metricsGap = DarkPalette.Sf(compactDrawer ? 11f : 13f, dpi);
        float metricsTotalW = 0f;
        var metricWidths = new (float Lw, float Vw)[metrics.Length];
        for (int i = 0; i < metrics.Length; i++)
        {
            float lw = MeasureSingleLineWidth(g, metrics[i].Label, mLabelFont) + DarkPalette.Sf(3f, dpi);
            float vw = MeasureSingleLineWidth(g, metrics[i].Val, mValFont);
            metricWidths[i] = (lw, vw);
            metricsTotalW += lw + vw + (i > 0 ? metricsGap : 0f);
        }

        string title = $"Token 构成解剖 · {row.ModelName}";
        using var titleFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Bold);
        using var titleBrush = new SolidBrush(DarkPalette.PillActiveText);
        using var sfTitle = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        float barOffsetY;
        if (compactDrawer)
        {
            // 窄屏双行：标题独占第 1 行，5 项效率指标整齐排在第 2 行
            g.DrawString(title, titleFont, titleBrush, new RectangleF(rect.X + padX, row1Y, contentW, row1H), sfTitle);
            float row2Y = row1Y + DarkPalette.Sf(22f, dpi);
            float mx = rect.X + padX;
            for (int i = 0; i < metrics.Length; i++)
            {
                if (mx + metricWidths[i].Lw + metricWidths[i].Vw > rect.Right - padX + 4f)
                {
                    break;
                }

                g.DrawString(metrics[i].Label, mLabelFont, secBrush, new RectangleF(mx, row2Y, metricWidths[i].Lw + 2f, row1H), sfL);
                mx += metricWidths[i].Lw;
                using var vb = new SolidBrush(metrics[i].ValColor);
                g.DrawString(metrics[i].Val, mValFont, vb, new RectangleF(mx, row2Y, metricWidths[i].Vw + 2f, row1H), sfL);
                mx += metricWidths[i].Vw + metricsGap;
            }

            barOffsetY = DarkPalette.Sf(64f, dpi);
        }
        else
        {
            float titleMaxW = Math.Max(DarkPalette.Sf(140f, dpi), contentW - metricsTotalW - DarkPalette.Sf(12f, dpi));
            g.DrawString(title, titleFont, titleBrush, new RectangleF(rect.X + padX, row1Y, titleMaxW, row1H), sfTitle);

            float mx = Math.Max(rect.X + padX + titleMaxW + DarkPalette.Sf(8f, dpi), rect.Right - padX - metricsTotalW);
            for (int i = 0; i < metrics.Length; i++)
            {
                if (mx + metricWidths[i].Lw + metricWidths[i].Vw > rect.Right - DarkPalette.Sf(8f, dpi))
                {
                    break;
                }

                g.DrawString(metrics[i].Label, mLabelFont, secBrush, new RectangleF(mx, row1Y, metricWidths[i].Lw + 2f, row1H), sfL);
                mx += metricWidths[i].Lw;
                using var vb = new SolidBrush(metrics[i].ValColor);
                g.DrawString(metrics[i].Val, mValFont, vb, new RectangleF(mx, row1Y, metricWidths[i].Vw + 2f, row1H), sfL);
                mx += metricWidths[i].Vw + metricsGap;
            }

            barOffsetY = DarkPalette.Sf(44f, dpi);
        }

        // 第 2 行：4 段（含可选缓存写入共 5 段）Token 构成圆角彩条
        long cached = row.CacheReadTokens;
        long newIn = row.UncachedInputTokens;
        long cacheWrite = row.CacheWriteTokens;
        long thinking = row.ReasoningTokens;
        long regOut = Math.Max(0, row.OutputTokens - row.ReasoningTokens);
        long total = Math.Max(1L, row.TotalTokens);

        float barY = rect.Y + barOffsetY;
        float barH = DarkPalette.Sf(9f, dpi);
        var barRect = new RectangleF(rect.X + padX, barY, contentW, barH);
        float rad = barH * 0.5f;

        using (var track = new SolidBrush(DarkPalette.TrackBg))
        {
            DarkPalette.FillRoundedRect(g, track, barRect, rad);
        }

        var segments = new List<(Color Color, long Val, string Label)>(5)
        {
            (DarkPalette.CacheHigh, cached, $"缓存命中 {FormatDisplayTokens(cached, _unitMode)} ({cached * 100.0 / total:0.0}%)"),
            (DarkPalette.ToolAntigravity, newIn, $"新输入 {FormatDisplayTokens(newIn, _unitMode)} ({newIn * 100.0 / total:0.0}%)")
        };
        if (cacheWrite > 0)
        {
            segments.Add((DarkPalette.CyanAccent, cacheWrite, $"缓存写入 {FormatDisplayTokens(cacheWrite, _unitMode)} ({cacheWrite * 100.0 / total:0.0}%)"));
        }
        segments.Add((DarkPalette.AccentThink, thinking, $"思考输出 {FormatDisplayTokens(thinking, _unitMode)} ({thinking * 100.0 / total:0.0}%)"));
        segments.Add((DarkPalette.ToolDsh, regOut, $"常规输出 {FormatDisplayTokens(regOut, _unitMode)} ({regOut * 100.0 / total:0.0}%)"));

        var activeSegs = segments.Where(s => s.Val > 0).ToArray();
        if (activeSegs.Length > 0)
        {
            using var clip = DarkPalette.CreateRoundedRect(barRect, rad);
            GraphicsState st = g.Save();
            g.SetClip(clip);

            float gap = activeSegs.Length > 1 ? DarkPalette.Sf(2f, dpi) : 0f;
            float avail = Math.Max(1f, contentW - gap * (activeSegs.Length - 1));
            float minSeg = DarkPalette.Sf(8.5f, dpi);

            var segWidths = new float[activeSegs.Length];
            float assigned = 0f;
            for (int i = 0; i < activeSegs.Length; i++)
            {
                segWidths[i] = Math.Max(minSeg, avail * (float)((double)activeSegs[i].Val / total));
                assigned += segWidths[i];
            }

            if (assigned > avail)
            {
                float excess = assigned - avail;
                float reducible = 0f;
                for (int i = 0; i < segWidths.Length; i++)
                {
                    if (segWidths[i] > minSeg) reducible += segWidths[i] - minSeg;
                }

                if (reducible > 0.1f)
                {
                    for (int i = 0; i < segWidths.Length; i++)
                    {
                        if (segWidths[i] > minSeg)
                        {
                            segWidths[i] -= excess * ((segWidths[i] - minSeg) / reducible);
                        }
                    }
                }
                else
                {
                    float ratio = avail / assigned;
                    for (int i = 0; i < segWidths.Length; i++) segWidths[i] *= ratio;
                }
            }

            float curX = barRect.X;
            for (int i = 0; i < activeSegs.Length; i++)
            {
                float sw = i == activeSegs.Length - 1 ? Math.Max(0f, barRect.Right - curX) : segWidths[i];
                using var sb = new SolidBrush(activeSegs[i].Color);
                g.FillRectangle(sb, curX, barRect.Y, sw, barRect.Height);
                curX += sw + gap;
            }

            g.Restore(st);
        }

        // 第 3 行：彩色圆点图例（超出右边界自动折至第 2 行）
        float legY = barRect.Bottom + DarkPalette.Sf(11f, dpi);
        float legH = DarkPalette.Sf(17f, dpi);
        float dotD = DarkPalette.Sf(7f, dpi);
        float lx = rect.X + padX;
        float rightBound = rect.Right - padX + 2f;
        float legendMaxBottom = rect.Bottom - DarkPalette.Sf(4f, dpi);
        using var legFont = DarkPalette.CreateUiPixelFont(10.1f, dpi, FontStyle.Regular);
        using var mutBrush = new SolidBrush(DarkPalette.TextSecondary);

        foreach (var seg in segments)
        {
            float tw = MeasureSingleLineWidth(g, seg.Label, legFont);
            float itemW = dotD + DarkPalette.Sf(5.5f, dpi) + tw;
            if (lx > rect.X + padX + 1f && lx + itemW > rightBound)
            {
                lx = rect.X + padX;
                legY += legH + DarkPalette.Sf(3f, dpi);
                if (legY + legH > legendMaxBottom)
                {
                    break;
                }
            }

            using var db = new SolidBrush(seg.Color);
            g.FillEllipse(db, lx, legY + (legH - dotD) * 0.5f, dotD, dotD);
            g.DrawString(seg.Label, legFont, mutBrush, new RectangleF(lx + dotD + DarkPalette.Sf(5.5f, dpi), legY, tw + 4f, legH), sfL);
            lx += itemW + DarkPalette.Sf(16f, dpi);
        }
    }

    /// <summary>
    /// 供布局高度计算与 OnPaint 共同使用的窄抽屉宽度判定，彻底消除 S(920, dpi) 临界点 1px 差异导致的裁切。
    /// </summary>
    public static bool IsCompactDrawerWidth(int controlWidth, int dpi)
    {
        return controlWidth > 0 && controlWidth <= DarkPalette.S(920f, dpi);
    }

    private static float MeasureSingleLineWidth(Graphics g, string text, Font font)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap
        };
        return g.MeasureString(text, font, PointF.Empty, sf).Width;
    }

    private static float GetDrawerHeightPx(ModelUsageRow row, bool compactDrawer, int dpi)
    {
        float baseH = compactDrawer ? DrawerCompactLogicalH : DrawerLogicalH;
        return DarkPalette.Sf(baseH, dpi);
    }

    private static Color ResolveHealthColor(CodexHealthLevel level, bool isProbing)
    {
        if (isProbing)
        {
            return DarkPalette.CyanAccent;
        }

        return level switch
        {
            CodexHealthLevel.Healthy => DarkPalette.Current.IsLight ? DarkPalette.CacheHigh : DarkPalette.LiveGreen,
            CodexHealthLevel.Suspected => DarkPalette.WarningAmber,
            CodexHealthLevel.Degraded => DarkPalette.DangerRed,
            _ => DarkPalette.TextMuted
        };
    }

    private static void PaintCacheRateCell(Graphics g, RectangleF cell, ModelUsageRow row, int dpi)
    {
        bool hasInput = row.TotalInputTokens > 0;
        double rate = Math.Clamp(row.CacheHitRate, 0.0, 1.0);
        Color rateColor = DarkPalette.GetCacheRateColor(rate, hasInput);
        string rateText = hasInput ? TokenAggregatorService.FormatPercent(rate) : "--";

        float pctW = DarkPalette.Sf(44f, dpi);
        float gap = DarkPalette.Sf(8f, dpi);
        float barW = Math.Clamp(cell.Width - pctW - gap - DarkPalette.Sf(4f, dpi), DarkPalette.Sf(28f, dpi), DarkPalette.Sf(86f, dpi));
        float comboW = barW + gap + pctW;
        // 右对齐与表头「缓存命中率」文字基线严格对齐
        float barX = Math.Max(cell.X, cell.Right - comboW);
        float barH = DarkPalette.Sf(6f, dpi);
        float barY = cell.Y + (cell.Height - barH) * 0.5f;

        var trackRect = new RectangleF(barX, barY, barW, barH);
        using (var track = new SolidBrush(DarkPalette.TrackBg))
        {
            DarkPalette.FillRoundedRect(g, track, trackRect, barH * 0.5f);
        }

        if (hasInput && rate > 0.001)
        {
            float fillW = Math.Max(barH, (float)(barW * rate));
            var fillRect = new RectangleF(trackRect.X, trackRect.Y, Math.Min(barW, fillW), barH);
            Color endColor = rate >= 0.80
                ? DarkPalette.CyanAccent
                : DarkPalette.Blend(Color.White, rateColor, DarkPalette.Current.IsLight ? 0.22f : 0.28f);
            using var grad = new LinearGradientBrush(fillRect, rateColor, endColor, 0f);
            DarkPalette.FillRoundedRect(g, grad, fillRect, barH * 0.5f);
        }

        using var font = DarkPalette.CreateUiPixelFont(11.1f, dpi, FontStyle.Bold);
        using var brush = new SolidBrush(rateColor);
        using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(rateText, font, brush, new RectangleF(barX + barW + gap, cell.Y, pctW, cell.Height), sfR);
    }

    private static void PaintRightValue(Graphics g, RectangleF cell, string text, Color color, bool bold, int dpi)
    {
        using var font = DarkPalette.CreateUiPixelFont(11.4f, dpi, bold ? FontStyle.Bold : FontStyle.Regular);
        using var brush = new SolidBrush(color);
        using var sfR = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(text, font, brush, cell, sfR);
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

    private static string GetRowKey(ModelUsageRow row) => $"{row.Tool}|{row.ModelName}";

    private enum SortKey
    {
        Tool = 0,
        Model = 1,
        NewInput = 2,
        CacheHit = 3,
        Output = 4,
        EstCost = 5,
        TotalTokens = 6
    }

    // ==================== 主题自适应圆角搜索框 ====================

    private sealed class SearchInputBox : Control
    {
        private readonly TextBox _input;
        private Font? _inputFont;
        private int _inputFontDpi;
        private bool _focused;
        private bool _clearHovered;
        private RectangleF _clearRect;

        public string Query => _input.Text;
        public event Action<string>? QueryChanged;

        public SearchInputBox()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.Surface;

            _input = new TextBox
            {
                BorderStyle = BorderStyle.None,
                PlaceholderText = "搜索模型名或工具..."
            };
            _input.TextChanged += (_, _) =>
            {
                QueryChanged?.Invoke(_input.Text);
                Invalidate();
            };
            _input.GotFocus += (_, _) => { _focused = true; Invalidate(); };
            _input.LostFocus += (_, _) => { _focused = false; Invalidate(); };

            Controls.Add(_input);
            ApplyTheme();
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

        public void ApplyTheme()
        {
            BackColor = DarkPalette.Surface;
            _input.BackColor = DarkPalette.SubtleBg;
            _input.ForeColor = DarkPalette.TextPrimary;
            int dpi = DeviceDpi;
            if (_inputFont is null || _inputFontDpi != dpi)
            {
                Font? oldFont = _inputFont;
                Font nextFont = DarkPalette.CreateUiPixelFont(11f, dpi, FontStyle.Regular);
                _input.Font = nextFont;
                if (ReferenceEquals(_input.Font, nextFont))
                {
                    _inputFont = nextFont;
                    _inputFontDpi = dpi;
                    oldFont?.Dispose();
                }
                else
                {
                    // WinForms Control.Font 按值判等时会保留旧实例引用，此时不能销毁 oldFont
                    nextFont.Dispose();
                    _inputFontDpi = dpi;
                }
            }
            LayoutInput();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _inputFont?.Dispose();
                _inputFont = null;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutInput();
        }

        private void LayoutInput()
        {
            int dpi = DeviceDpi;
            int left = DarkPalette.S(26f, dpi);
            int right = DarkPalette.S(22f, dpi);
            int inputH = _input.PreferredHeight;
            int top = Math.Max(2, (Height - inputH) / 2);
            _input.Bounds = new Rectangle(left, top, Math.Max(40, Width - left - right), inputH);
            _clearRect = new RectangleF(Width - DarkPalette.S(22f, dpi), 0, DarkPalette.S(20f, dpi), Height);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hasText = !string.IsNullOrEmpty(_input.Text);
            bool overClear = hasText && _clearRect.Contains(e.Location);
            Cursor = overClear ? Cursors.Hand : Cursors.IBeam;
            if (overClear != _clearHovered)
            {
                _clearHovered = overClear;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_clearHovered)
            {
                _clearHovered = false;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && !string.IsNullOrEmpty(_input.Text) && _clearRect.Contains(e.Location))
            {
                _input.Clear();
                _input.Focus();
                return;
            }

            _input.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);
            Color border = _focused ? DarkPalette.BorderHover : DarkPalette.Border;

            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var pen = new Pen(border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, pen, rect, r);
            }

            // 左侧放大镜矢量图标
            float cx = DarkPalette.Sf(13f, dpi);
            float cy = Height * 0.46f;
            float rad = DarkPalette.Sf(4.2f, dpi);
            using var iconPen = new Pen(_focused ? DarkPalette.PillActiveText : DarkPalette.TextMuted, Math.Max(1.3f, DarkPalette.Sf(1.4f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawEllipse(iconPen, cx - rad, cy - rad, rad * 2f, rad * 2f);
            g.DrawLine(iconPen, cx + rad * 0.72f, cy + rad * 0.72f, cx + rad * 1.45f, cy + rad * 1.45f);

            // 有内容时绘制右侧清空按钮 ×
            if (!string.IsNullOrEmpty(_input.Text))
            {
                float xcx = _clearRect.X + _clearRect.Width * 0.5f;
                float xcy = Height * 0.5f;
                float half = DarkPalette.Sf(3.2f, dpi);
                using var xPen = new Pen(_clearHovered ? DarkPalette.TextPrimary : DarkPalette.TextMuted, Math.Max(1.3f, DarkPalette.Sf(1.4f, dpi)))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                g.DrawLine(xPen, xcx - half, xcy - half, xcx + half, xcy + half);
                g.DrawLine(xPen, xcx + half, xcy - half, xcx - half, xcy + half);
            }
        }
    }
}
