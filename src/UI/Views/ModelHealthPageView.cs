#nullable enable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>
/// 页签 5：GPT / Codex 模型降智体检工作台（2.0 通透 Bento 视觉重塑版）。
/// - 顶层画布无外框标题栏 + 一体式家族分段轨道槽 + 5 列紧凑模型 Bento 选卡网格（自带家族色微光底条）；
/// - 独立精简「检测控制台指令条」：锁定目标模型 + 一体式思考档位分段轨道槽 + 矢量闪电渐变主按钮（带取消）；
/// - 62% / 38% 黄金双栏核心诊断区：柔和语义光晕头 + Hero 得分 + 无框 4 列 KPI 带 + Diff 风格 3 题明细 + 饱满基线四宫格；
/// - 底部跨模型横向对比表：家族色点 + 语义胶囊判定 + 紫色思考深度微进度条 + 点击回放与一键重测。
/// </summary>
public sealed class ModelHealthPageView : Panel
{
    private readonly ThemedToolTip _toolTip;
    private readonly ModelCatalogSection _catalogSection;
    private readonly ProbeCommandBarCard _commandBar;
    private readonly ProbeDiagnosticRow _diagnosticRow;
    private readonly ProbeHistoryTableCard _historyCard;
    private readonly HealthSlimScrollBar _scrollBar;
    private readonly FloatingToastPopup _toastPopup;
    private readonly System.Windows.Forms.Timer _probeTickTimer;

    private CodexHealthStateSnapshot _healthState = CodexHealthStateSnapshot.Empty;
    private readonly List<CodexCatalogModel> _customModels = [];

    private string _selectedModelSlug = string.Empty;
    private string _selectedEffort = "medium";
    private string _selectedFamily = "全部";
    private bool _showHiddenModels;
    private CodexProbeResult? _replayProbe;

    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;

    public event Action<string, string>? ProbeRequested;
    public event Action? ProbeCancelRequested;
    public event Action<string, string>? SetBaselineRequested;
    public event Action<string, string>? ClearBaselineRequested;
    public event Action? ClearProbeHistoryRequested;
    public event Action? RefreshCatalogRequested;

    public string SelectedModelSlug => _selectedModelSlug;
    public string SelectedEffort => _selectedEffort;

    public ModelHealthPageView(ThemedToolTip sharedToolTip)
    {
        _toolTip = sharedToolTip;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _catalogSection = new ModelCatalogSection(sharedToolTip);
        _catalogSection.FamilyChanged += fam =>
        {
            _selectedFamily = fam;
            RebindAllCards(notifyLayout: true);
        };
        _catalogSection.ShowHiddenToggled += show =>
        {
            _showHiddenModels = show;
            RebindAllCards(notifyLayout: true);
        };
        _catalogSection.ModelSelected += OnUserSelectedModel;
        _catalogSection.CustomModelAdded += OnUserAddedCustomModel;
        _catalogSection.RefreshCatalogClicked += () => RefreshCatalogRequested?.Invoke();
        _catalogSection.PreferredHeightChanged += () => LayoutSections();

        _commandBar = new ProbeCommandBarCard(sharedToolTip);
        _commandBar.EffortSelected += effort =>
        {
            _selectedEffort = effort;
            _replayProbe = null;
            RebindAllCards(notifyLayout: true);
        };
        _commandBar.ProbeClicked += () =>
        {
            if (!string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                _replayProbe = null;
                ProbeRequested?.Invoke(_selectedModelSlug, _selectedEffort);
            }
        };
        _commandBar.CancelProbeClicked += () => ProbeCancelRequested?.Invoke();

        _diagnosticRow = new ProbeDiagnosticRow(sharedToolTip);
        _diagnosticRow.PreferredHeightChanged += () => LayoutSections();
        _diagnosticRow.ReturnToLatestRequested += () =>
        {
            _replayProbe = null;
            RebindAllCards(notifyLayout: true);
        };
        _diagnosticRow.RetryProbeRequested += () =>
        {
            if (!string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                _replayProbe = null;
                ProbeRequested?.Invoke(_selectedModelSlug, _selectedEffort);
            }
        };
        _diagnosticRow.SetBaselineRequested += () =>
        {
            if (!string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                SetBaselineRequested?.Invoke(_selectedModelSlug, _selectedEffort);
            }
        };
        _diagnosticRow.ClearBaselineRequested += () =>
        {
            if (!string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                ClearBaselineRequested?.Invoke(_selectedModelSlug, _selectedEffort);
            }
        };

        _historyCard = new ProbeHistoryTableCard(sharedToolTip);
        _historyCard.PreferredHeightChanged += () => LayoutSections();
        _historyCard.RecordSelected += probe =>
        {
            _replayProbe = probe;
            RebindAllCards(notifyLayout: true);
        };
        _historyCard.RetestRequested += (model, effort) =>
        {
            EnsureModelSelectedInternal(model, effort);
            _replayProbe = null;
            RebindAllCards(notifyLayout: true);
            ProbeRequested?.Invoke(_selectedModelSlug, _selectedEffort);
        };
        _historyCard.ClearHistoryRequested += () =>
        {
            _replayProbe = null;
            ClearProbeHistoryRequested?.Invoke();
        };

        _scrollBar = new HealthSlimScrollBar { Visible = false };
        _scrollBar.ScrollChanged += SetScrollOffset;
        _toastPopup = new FloatingToastPopup();

        _probeTickTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _probeTickTimer.Tick += (_, _) =>
        {
            if (!Visible || !_healthState.IsAnyProbing)
            {
                _probeTickTimer.Stop();
                return;
            }

            _commandBar.Invalidate();
            _diagnosticRow.InvalidateReportCard();
        };

        Controls.AddRange([_scrollBar, _catalogSection, _commandBar, _diagnosticRow, _historyCard]);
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

    public void UpdateCodexHealth(CodexHealthStateSnapshot healthState)
    {
        bool wasProbing = _healthState.IsAnyProbing;
        _healthState = healthState ?? CodexHealthStateSnapshot.Empty;

        EnsureInitialSelection();

        if (wasProbing && !_healthState.IsAnyProbing)
        {
            _replayProbe = null;
        }
        else if (_replayProbe is not null && !_healthState.Probes.Contains(_replayProbe))
        {
            _replayProbe = null;
        }

        if (_healthState.IsAnyProbing && Visible)
        {
            if (!_probeTickTimer.Enabled)
            {
                _probeTickTimer.Start();
            }
        }
        else
        {
            _probeTickTimer.Stop();
        }

        RebindAllCards(notifyLayout: true);
    }

    public void SelectModelAndFocus(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return;
        }

        EnsureModelSelectedInternal(modelName, preferredEffort: null);
        _replayProbe = null;
        RebindAllCards(notifyLayout: true);
        SetScrollOffset(0);
    }

    public void ShowInlineToast(string title, string detail, ToastSeverity severity = ToastSeverity.Info, int durationMs = 3400)
    {
        if (!Visible || IsDisposed)
        {
            return;
        }

        _toastPopup.Show(this, title, detail, severity, durationMs);
    }

    public void HideToast()
    {
        _toastPopup.HideImmediate();
    }

    public void ApplyTheme()
    {
        _catalogSection.ApplyTheme();
        _commandBar.ApplyTheme();
        _diagnosticRow.ApplyTheme();
        _historyCard.ApplyTheme();
        _toastPopup.RefreshTheme();
        _scrollBar.Invalidate();
        Invalidate(true);
    }

    public void ScrollToTop()
    {
        SetScrollOffset(0);
    }

    public void ScrollToBottom()
    {
        int maxScroll = Math.Max(0, _contentHeight - ClientSize.Height);
        SetScrollOffset(maxScroll);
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
        int gapTight = DarkPalette.S(11f, dpi);
        int gapSection = DarkPalette.S(14f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);

        int catH = _catalogSection.GetPreferredHeight(w, dpi);
        int cmdH = _commandBar.GetPreferredHeight(w, dpi);
        int diagH = _diagnosticRow.GetPreferredHeight(w, dpi);
        int histH = _historyCard.GetPreferredHeight(w, dpi);
        int totalH = catH + gapTight + cmdH + gapSection + diagH + gapSection + histH;

        bool needScroll = totalH > h;
        int contentW = needScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;

        if (needScroll)
        {
            catH = _catalogSection.GetPreferredHeight(contentW, dpi);
            cmdH = _commandBar.GetPreferredHeight(contentW, dpi);
            diagH = _diagnosticRow.GetPreferredHeight(contentW, dpi);
            histH = _historyCard.GetPreferredHeight(contentW, dpi);
            totalH = catH + gapTight + cmdH + gapSection + diagH + gapSection + histH;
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
        _catalogSection.Bounds = new Rectangle(0, y, contentW, catH);
        y += catH + gapTight;

        _commandBar.Bounds = new Rectangle(0, y, contentW, cmdH);
        y += cmdH + gapSection;

        _diagnosticRow.Bounds = new Rectangle(0, y, contentW, diagH);
        _diagnosticRow.LayoutCards();
        y += diagH + gapSection;

        _historyCard.Bounds = new Rectangle(0, y, contentW, histH);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toastPopup.HideImmediate();
            _probeTickTimer.Stop();
        }
        else if (_healthState.IsAnyProbing && !_probeTickTimer.Enabled)
        {
            _probeTickTimer.Start();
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _probeTickTimer.Stop();
            _probeTickTimer.Dispose();
            _toastPopup.Dispose();
        }

        base.Dispose(disposing);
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
        int dpi = DeviceDpi;
        int gapTight = DarkPalette.S(11f, dpi);
        int gapSection = DarkPalette.S(14f, dpi);
        int y0 = -_scrollOffset;
        int y1 = y0 + _catalogSection.Height + gapTight;
        int y2 = y1 + _commandBar.Height + gapSection;
        int y3 = y2 + _diagnosticRow.Height + gapSection;

        Span<(Control Child, int Top)> moves =
        [
            (_catalogSection, y0),
            (_commandBar, y1),
            (_diagnosticRow, y2),
            (_historyCard, y3)
        ];
        ScrollPerformanceHelper.MoveChildrenAtomically(this, moves);
    }

    private List<CodexCatalogModel> BuildEffectiveCatalog()
    {
        var result = new List<CodexCatalogModel>(_healthState.Catalog.Count + _customModels.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _healthState.Catalog)
        {
            if (seen.Add(item.Slug))
            {
                result.Add(item);
            }
        }

        foreach (var custom in _customModels)
        {
            if (seen.Add(custom.Slug))
            {
                result.Add(custom);
            }
        }

        return result;
    }

    private void EnsureInitialSelection()
    {
        var all = BuildEffectiveCatalog();
        if (all.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                _selectedModelSlug = !string.IsNullOrWhiteSpace(_healthState.EffectiveConfig.Model)
                    ? _healthState.EffectiveConfig.Model.Trim()
                    : "gpt-5";
                _selectedEffort = string.IsNullOrWhiteSpace(_healthState.EffectiveConfig.ReasoningEffort)
                    ? "medium"
                    : _healthState.EffectiveConfig.ReasoningEffort.Trim().ToLowerInvariant();
            }

            return;
        }

        CodexCatalogModel? current = all.FirstOrDefault(m =>
            string.Equals(m.Slug, _selectedModelSlug, StringComparison.OrdinalIgnoreCase));

        if (current is null)
        {
            current = all.FirstOrDefault(m => m.IsConfiguredDefault)
                ?? all.FirstOrDefault(m => !m.IsHidden)
                ?? all[0];
            _selectedModelSlug = current.Slug;
            _selectedEffort = ResolvePreferredEffortForModel(current, keepCurrent: false);
        }
        else
        {
            _selectedEffort = ResolvePreferredEffortForModel(current, keepCurrent: true);
        }
    }

    private void EnsureModelSelectedInternal(string modelName, string? preferredEffort)
    {
        string trimmed = modelName.Trim();
        string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, trimmed);
        var all = BuildEffectiveCatalog();

        CodexCatalogModel? match = all.FirstOrDefault(m =>
            string.Equals(m.Slug, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Slug, norm, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, m.Slug), norm, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            match = CreateCustomCatalogEntry(trimmed);
            _customModels.Add(match);
        }

        if (match.IsHidden)
        {
            _showHiddenModels = true;
        }

        if (!string.Equals(_selectedFamily, "全部", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(_selectedFamily, match.Family, StringComparison.OrdinalIgnoreCase))
        {
            _selectedFamily = "全部";
        }

        _selectedModelSlug = match.Slug;
        if (!string.IsNullOrWhiteSpace(preferredEffort))
        {
            string ef = preferredEffort.Trim().ToLowerInvariant();
            _selectedEffort = match.SupportedReasoningLevels.Any(l => l.Equals(ef, StringComparison.OrdinalIgnoreCase))
                ? ef
                : ResolvePreferredEffortForModel(match, keepCurrent: false);
        }
        else
        {
            _selectedEffort = ResolvePreferredEffortForModel(match, keepCurrent: true);
        }
    }

    private void OnUserSelectedModel(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        var all = BuildEffectiveCatalog();
        CodexCatalogModel? match = all.FirstOrDefault(m =>
            string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase));

        _selectedModelSlug = match?.Slug ?? slug.Trim();
        if (match is not null)
        {
            _selectedEffort = ResolvePreferredEffortForModel(match, keepCurrent: true);
        }

        _replayProbe = null;
        RebindAllCards(notifyLayout: true);
    }

    private void OnUserAddedCustomModel(string rawSlug)
    {
        string slug = rawSlug.Trim();
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        EnsureModelSelectedInternal(slug, preferredEffort: null);
        _replayProbe = null;
        RebindAllCards(notifyLayout: true);
    }

    private string ResolvePreferredEffortForModel(CodexCatalogModel model, bool keepCurrent)
    {
        IReadOnlyList<string> levels = model.SupportedReasoningLevels.Count > 0
            ? model.SupportedReasoningLevels
            : ["low", "medium", "high"];

        if (keepCurrent
            && !string.IsNullOrWhiteSpace(_selectedEffort)
            && levels.Any(l => l.Equals(_selectedEffort, StringComparison.OrdinalIgnoreCase)))
        {
            return _selectedEffort.Trim().ToLowerInvariant();
        }

        if (model.IsConfiguredDefault && !string.IsNullOrWhiteSpace(_healthState.EffectiveConfig.ReasoningEffort))
        {
            string cfgEf = _healthState.EffectiveConfig.ReasoningEffort.Trim().ToLowerInvariant();
            if (levels.Any(l => l.Equals(cfgEf, StringComparison.OrdinalIgnoreCase)))
            {
                return cfgEf;
            }
        }

        if (!string.IsNullOrWhiteSpace(model.DefaultReasoningLevel)
            && levels.Any(l => l.Equals(model.DefaultReasoningLevel, StringComparison.OrdinalIgnoreCase)))
        {
            return model.DefaultReasoningLevel.Trim().ToLowerInvariant();
        }

        return levels.FirstOrDefault(l => l.Equals("medium", StringComparison.OrdinalIgnoreCase)) ?? levels[0];
    }

    private static CodexCatalogModel CreateCustomCatalogEntry(string slug) => new(
        Slug: slug,
        DisplayName: CodexConfigInspector.FormatFriendlyModelName(slug),
        Family: CodexConfigInspector.ClassifyModelFamily(slug, slug),
        IsHidden: false,
        Priority: 999,
        ContextWindowTokens: ModelPricingService.GetDefaultContextWindow(slug, "OpenAI"),
        DefaultReasoningLevel: "medium",
        SupportedReasoningLevels: ["low", "medium", "high", "xhigh", "max"],
        IsFromCache: false,
        IsConfiguredDefault: false);

    private void RebindAllCards(bool notifyLayout)
    {
        var catalog = BuildEffectiveCatalog();
        CodexCatalogModel? selectedModel = catalog.FirstOrDefault(m =>
            string.Equals(m.Slug, _selectedModelSlug, StringComparison.OrdinalIgnoreCase))
            ?? (string.IsNullOrWhiteSpace(_selectedModelSlug) ? null : CreateCustomCatalogEntry(_selectedModelSlug));

        CodexModelHealthView? healthView = _healthState.TryGetModel(_selectedModelSlug);
        CodexFullBloodBaseline? baseline = _healthState.TryGetBaseline(_selectedModelSlug, _selectedEffort, out bool isExactBaseline);

        CodexProbeResult? activeReport = _replayProbe;
        bool isReplay = activeReport is not null;
        if (activeReport is null && !string.IsNullOrWhiteSpace(_selectedModelSlug))
        {
            string normSel = ModelPricingService.NormalizeModelName(ToolSource.Codex, _selectedModelSlug);
            activeReport = _healthState.Probes.FirstOrDefault(p =>
                    string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, p.RequestedModel), normSel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.ConfiguredEffort, _selectedEffort, StringComparison.OrdinalIgnoreCase))
                ?? _healthState.Probes.FirstOrDefault(p =>
                    string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, p.RequestedModel), normSel, StringComparison.OrdinalIgnoreCase));
        }

        _layoutSuspended = true;
        try
        {
            _catalogSection.UpdateState(
                _healthState,
                catalog,
                selectedModel,
                _selectedFamily,
                _showHiddenModels);

            _commandBar.UpdateState(
                _healthState,
                selectedModel,
                _selectedEffort);

            _diagnosticRow.UpdateState(
                _healthState,
                selectedModel,
                _selectedEffort,
                healthView,
                baseline,
                isExactBaseline,
                activeReport,
                isReplay);

            _historyCard.UpdateState(
                _healthState,
                _selectedModelSlug,
                activeReport);
        }
        finally
        {
            _layoutSuspended = false;
        }

        if (notifyLayout)
        {
            LayoutSections();
        }
    }

    // ==================== 共享视觉原语（统一风格、零乱拼字体） ====================

    internal static Color ResolveHealthColor(CodexHealthLevel level, bool isProbing)
    {
        if (isProbing) return DarkPalette.CyanAccent;
        return level switch
        {
            CodexHealthLevel.Degraded => DarkPalette.DangerRed,
            CodexHealthLevel.Suspected => DarkPalette.WarningAmber,
            CodexHealthLevel.Healthy => DarkPalette.Current.IsLight ? DarkPalette.CacheHigh : DarkPalette.LiveGreen,
            _ => DarkPalette.TextMuted
        };
    }

    internal static Color ResolveFamilyColor(string family) => family.ToLowerInvariant() switch
    {
        "astra" => DarkPalette.ToolAntigravity,
        "sol" => DarkPalette.ToolCodex,
        "terra" => DarkPalette.ToolDsh,
        "luna" => DarkPalette.CyanAccent,
        _ => DarkPalette.AccentThink
    };

    internal static string FormatWindowK(long tokens)
    {
        if (tokens <= 0) return "--";
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000.0:0.##}M";
        return $"{tokens / 1000.0:0}K";
    }

    internal static string FormatElapsedSeconds(long elapsedMs)
    {
        return (elapsedMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s";
    }

    internal static string FormatCompactTokens(long tokens)
    {
        if (tokens <= 0) return "0";
        if (tokens >= 1_000_000) return (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        if (tokens >= 10_000) return (tokens / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
        if (tokens >= 1_000) return (tokens / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
        return tokens.ToString("N0", CultureInfo.InvariantCulture);
    }

    internal static float MeasureNoWrapWidth(Graphics g, string text, Font font)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
        };
        return g.MeasureString(text, font, PointF.Empty, sf).Width;
    }

    /// <summary>
    /// 绘制 Tokra 标志性的一体式分段轨道槽（外层深槽 + 内部滑块胶囊），彻底替代零碎分散的孤立按钮。
    /// </summary>
    internal static void PaintSegmentedTrack(
        Graphics g,
        RectangleF trackRect,
        IReadOnlyList<(string Key, string Label, RectangleF Rect)> segments,
        string activeKey,
        string hoveredKey,
        Font regFont,
        Font boldFont,
        int dpi)
    {
        if (trackRect.IsEmpty || segments.Count == 0)
        {
            return;
        }

        float outerR = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);
        float innerR = Math.Max(2f, outerR - DarkPalette.Sf(2.6f, dpi));

        using (var bg = new SolidBrush(DarkPalette.SubtleBg))
        using (var bd = new Pen(DarkPalette.Border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, trackRect, outerR);
            DarkPalette.DrawRoundedRect(g, bd, trackRect, outerR);
        }

        using var sfC = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Near,
            FormatFlags = StringFormatFlags.NoWrap
        };

        float regTextH = regFont.GetHeight(g);
        float boldTextH = boldFont.GetHeight(g);

        for (int i = 0; i < segments.Count; i++)
        {
            var (key, label, rect) = segments[i];
            bool active = string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase);
            bool hovered = string.Equals(key, hoveredKey, StringComparison.OrdinalIgnoreCase);

            if (active)
            {
                using var selBg = new SolidBrush(DarkPalette.PillActiveBg);
                using var selBd = new Pen(DarkPalette.PillActiveBorder, 1f);
                DarkPalette.FillRoundedRect(g, selBg, rect, innerR);
                DarkPalette.DrawRoundedRect(g, selBd, rect, innerR);
            }
            else if (hovered)
            {
                using var hovBg = new SolidBrush(DarkPalette.SubtleHover);
                DarkPalette.FillRoundedRect(g, hovBg, rect, innerR);
            }

            Color fg = active
                ? DarkPalette.PillActiveText
                : hovered
                    ? DarkPalette.TextPrimary
                    : DarkPalette.TextSecondary;

            Font f = active ? boldFont : regFont;
            float fh = active ? boldTextH : regTextH;
            float ty = (float)Math.Floor(rect.Y + (rect.Height - fh) * 0.5f);
            using var fgBrush = new SolidBrush(fg);
            g.DrawString(label, f, fgBrush, new RectangleF(rect.X, ty, rect.Width, fh + 2f), sfC);
        }
    }

    internal static void PaintSoftPillButton(
        Graphics g,
        RectangleF rect,
        string text,
        Font font,
        bool active,
        bool hovered,
        Color accent,
        int dpi,
        bool showCheckDot = false,
        bool isDanger = false)
    {
        if (rect.IsEmpty)
        {
            return;
        }

        float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
        Color fill;
        Color border;
        Color fg;

        if (isDanger)
        {
            fill = DarkPalette.WithAlpha(DarkPalette.DangerRed, hovered ? 46 : 20);
            border = DarkPalette.WithAlpha(DarkPalette.DangerRed, hovered ? 200 : 125);
            fg = DarkPalette.DangerRed;
        }
        else
        {
            fill = active
                ? DarkPalette.PillActiveBg
                : hovered
                    ? DarkPalette.SubtleHover
                    : DarkPalette.SubtleBg;
            border = active
                ? DarkPalette.PillActiveBorder
                : hovered
                    ? DarkPalette.BorderHover
                    : DarkPalette.Border;
            fg = active
                ? DarkPalette.PillActiveText
                : hovered
                    ? DarkPalette.TextPrimary
                    : accent;
        }

        using (var bg = new SolidBrush(fill))
        using (var bd = new Pen(border, 1f))
        {
            DarkPalette.FillRoundedRect(g, bg, rect, rad);
            DarkPalette.DrawRoundedRect(g, bd, rect, rad);
        }

        using var textBrush = new SolidBrush(fg);
        if (showCheckDot)
        {
            float d = DarkPalette.Sf(5.5f, dpi);
            float tw = MeasureNoWrapWidth(g, text, font);
            float totalW = d + DarkPalette.Sf(5f, dpi) + tw;
            float sx = rect.X + (rect.Width - totalW) * 0.5f;
            using var db = new SolidBrush(active ? DarkPalette.PillActiveText : accent);
            g.FillEllipse(db, sx, rect.Y + (rect.Height - d) * 0.5f, d, d);
            using var sfNear = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, textBrush, new RectangleF(sx + d + DarkPalette.Sf(5f, dpi), rect.Y, tw + 4f, rect.Height), sfNear);
        }
        else
        {
            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, textBrush, rect, sfC);
        }
    }

    internal static void DrawLightningBoltIcon(Graphics g, RectangleF r, Color color, int dpi)
    {
        PointF[] pts =
        [
            new(r.X + r.Width * 0.58f, r.Y + r.Height * 0.04f),
            new(r.X + r.Width * 0.16f, r.Y + r.Height * 0.55f),
            new(r.X + r.Width * 0.48f, r.Y + r.Height * 0.55f),
            new(r.X + r.Width * 0.38f, r.Y + r.Height * 0.96f),
            new(r.X + r.Width * 0.84f, r.Y + r.Height * 0.43f),
            new(r.X + r.Width * 0.52f, r.Y + r.Height * 0.43f)
        ];
        using var b = new SolidBrush(color);
        g.FillPolygon(b, pts);
    }

    internal static void DrawRefreshGlyph(Graphics g, RectangleF r, Color color, int dpi)
    {
        float stroke = Math.Max(1.3f, DarkPalette.Sf(1.45f, dpi));
        using var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, r, 35f, 275f);
        float ax = r.Right - DarkPalette.Sf(1.0f, dpi);
        float ay = r.Y + r.Height * 0.30f;
        float arrow = DarkPalette.Sf(2.8f, dpi);
        g.DrawLine(pen, ax, ay, ax - arrow, ay - DarkPalette.Sf(0.5f, dpi));
        g.DrawLine(pen, ax, ay, ax + DarkPalette.Sf(0.4f, dpi), ay - arrow);
    }

    internal static void DrawShieldIcon(Graphics g, RectangleF r, Color color, int dpi)
    {
        float stroke = Math.Max(1.25f, DarkPalette.Sf(1.35f, dpi));
        float cx = r.X + r.Width * 0.5f;
        PointF[] shield =
        [
            new(cx, r.Y),
            new(r.Right, r.Y + r.Height * 0.22f),
            new(r.Right - r.Width * 0.08f, r.Y + r.Height * 0.65f),
            new(cx, r.Bottom),
            new(r.X + r.Width * 0.08f, r.Y + r.Height * 0.65f),
            new(r.X, r.Y + r.Height * 0.22f)
        ];
        using var pen = new Pen(color, stroke) { LineJoin = LineJoin.Round };
        g.DrawPolygon(pen, shield);
    }

    // ==================== 区块 1：无外框通透标题栏 + 5 列紧凑 Bento 模型选卡网格 ====================

    private sealed class ModelCatalogSection : Control
    {
        private readonly ThemedToolTip _toolTip;
        private readonly TextBox _customInput;
        private Font? _customInputFont;
        private int _customInputFontDpi;

        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private List<CodexCatalogModel> _allCatalog = [];
        private List<CodexCatalogModel> _visibleModels = [];
        private List<string> _families = ["全部"];
        private CodexCatalogModel? _selectedModel;
        private string _selectedFamily = "全部";
        private bool _showHidden;
        private bool _customInputOpen;

        private RectangleF _familyTrackRect = RectangleF.Empty;
        private readonly List<(string Key, string Label, RectangleF Rect)> _familySegments = [];
        private RectangleF _hiddenToggleRect = RectangleF.Empty;
        private RectangleF _customBtnRect = RectangleF.Empty;
        private RectangleF _refreshBtnRect = RectangleF.Empty;
        private RectangleF _customApplyRect = RectangleF.Empty;
        private readonly List<(CodexCatalogModel Model, RectangleF Rect)> _modelCardRects = [];

        private string _hoveredTag = string.Empty;
        private string _lastTipTag = string.Empty;

        public event Action<string>? FamilyChanged;
        public event Action<bool>? ShowHiddenToggled;
        public event Action<string>? ModelSelected;
        public event Action<string>? CustomModelAdded;
        public event Action? RefreshCatalogClicked;
        public event Action? PreferredHeightChanged;

        public ModelCatalogSection(ThemedToolTip sharedToolTip)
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

            _customInput = new TextBox
            {
                Visible = false,
                BorderStyle = BorderStyle.FixedSingle,
                PlaceholderText = "输入模型 slug，如 gpt-6.4-sol 后回车",
                BackColor = DarkPalette.Surface,
                ForeColor = DarkPalette.TextPrimary
            };
            _customInput.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    CommitCustomModelInput();
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    e.SuppressKeyPress = true;
                    SetCustomInputVisible(false);
                }
            };
            Controls.Add(_customInput);
            ApplyTheme();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void ApplyTheme()
        {
            _customInput.BackColor = DarkPalette.Surface;
            _customInput.ForeColor = DarkPalette.TextPrimary;
            EnsureCustomInputFont();
            Invalidate();
        }

        private void EnsureCustomInputFont()
        {
            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
            if (_customInputFont is not null && _customInputFontDpi == dpi)
            {
                return;
            }

            Font? oldFont = _customInputFont;
            Font nextFont = DarkPalette.CreateMonoPixelFont(10.6f, dpi, FontStyle.Regular);
            _customInput.Font = nextFont;
            if (ReferenceEquals(_customInput.Font, nextFont))
            {
                _customInputFont = nextFont;
                _customInputFontDpi = dpi;
                if (oldFont is not null && !ReferenceEquals(oldFont, Control.DefaultFont))
                {
                    oldFont.Dispose();
                }
            }
            else
            {
                // WinForms Control.Font 按值判等时会保留旧实例引用，此时不能销毁 oldFont
                nextFont.Dispose();
                _customInputFontDpi = dpi;
            }
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            EnsureCustomInputFont();
        }

        protected override void Dispose(bool disposing)
        {
            // 先释放子控件（含 _customInput），再销毁其使用的自定义字体，绝不碰 Control.DefaultFont
            base.Dispose(disposing);
            if (disposing)
            {
                if (_customInputFont is not null && !ReferenceEquals(_customInputFont, Control.DefaultFont))
                {
                    _customInputFont.Dispose();
                }

                _customInputFont = null;
            }
        }

        public void UpdateState(
            CodexHealthStateSnapshot state,
            List<CodexCatalogModel> allCatalog,
            CodexCatalogModel? selectedModel,
            string selectedFamily,
            bool showHidden)
        {
            _state = state;
            _allCatalog = allCatalog;
            _selectedModel = selectedModel;
            _selectedFamily = selectedFamily;
            _showHidden = showHidden;
            RebuildFilteredList();
            Invalidate();
        }

        private void RebuildFilteredList()
        {
            var baseSet = _showHidden
                ? _allCatalog
                : _allCatalog.Where(m => !m.IsHidden).ToList();

            if (baseSet.Count == 0 && _allCatalog.Count > 0)
            {
                baseSet = _allCatalog;
            }

            string[] preferredOrder = ["Astra", "Sol", "Terra", "Luna", "其他"];
            var fams = new List<string> { "全部" };
            foreach (string fam in preferredOrder)
            {
                if (baseSet.Any(m => string.Equals(m.Family, fam, StringComparison.OrdinalIgnoreCase)))
                {
                    fams.Add(fam);
                }
            }

            _families = fams;
            if (!_families.Any(f => string.Equals(f, _selectedFamily, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedFamily = "全部";
            }

            _visibleModels = string.Equals(_selectedFamily, "全部", StringComparison.OrdinalIgnoreCase)
                ? baseSet
                : baseSet.Where(m => string.Equals(m.Family, _selectedFamily, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private void SetCustomInputVisible(bool open)
        {
            if (_customInputOpen == open)
            {
                return;
            }

            _customInputOpen = open;
            _customInput.Visible = open;
            if (open)
            {
                _customInput.Text = string.Empty;
                _customInput.Focus();
            }

            PreferredHeightChanged?.Invoke();
            Invalidate();
        }

        private void CommitCustomModelInput()
        {
            string val = _customInput.Text.Trim();
            SetCustomInputVisible(false);
            if (!string.IsNullOrWhiteSpace(val))
            {
                CustomModelAdded?.Invoke(val);
            }
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            return (int)Math.Ceiling(ComputeLayout(g, availableWidth, dpi, updateHitRects: false));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0)
            {
                using var bmp = new Bitmap(1, 1);
                using var g = Graphics.FromImage(bmp);
                ComputeLayout(g, Width, DeviceDpi, updateHitRects: true);
            }
        }

        private float ComputeLayout(Graphics g, float width, int dpi, bool updateHitRects)
        {
            if (updateHitRects)
            {
                _familySegments.Clear();
                _modelCardRects.Clear();
                _familyTrackRect = RectangleF.Empty;
                _hiddenToggleRect = RectangleF.Empty;
                _customBtnRect = RectangleF.Empty;
                _refreshBtnRect = RectangleF.Empty;
                _customApplyRect = RectangleF.Empty;
            }

            float y = DarkPalette.Sf(2f, dpi);
            float ctrlH = DarkPalette.Sf(28f, dpi);
            float gap = DarkPalette.Sf(6f, dpi);

            using var segBold = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
            using var smallFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);

            // 计算右侧分段轨道槽 + 工具按钮总宽
            float outerPad = DarkPalette.Sf(3f, dpi);
            float segGap = DarkPalette.Sf(2f, dpi);
            float trackW = outerPad * 2f;
            var famWidths = new float[_families.Count];
            for (int i = 0; i < _families.Count; i++)
            {
                famWidths[i] = MeasureNoWrapWidth(g, _families[i], segBold) + DarkPalette.Sf(17f, dpi);
                trackW += famWidths[i] + (i > 0 ? segGap : 0f);
            }

            int hiddenCount = _allCatalog.Count(m => m.IsHidden);
            string hiddenLabel = hiddenCount > 0 ? $"隐藏 ({hiddenCount})" : string.Empty;
            float hiddenW = string.IsNullOrEmpty(hiddenLabel) ? 0f : MeasureNoWrapWidth(g, hiddenLabel, smallFont) + DarkPalette.Sf(24f, dpi);
            float customW = MeasureNoWrapWidth(g, "+ 自定义", smallFont) + DarkPalette.Sf(16f, dpi);
            float refreshW = ctrlH;
            float toolsTotalW = trackW + gap + (hiddenW > 0 ? hiddenW + gap : 0f) + customW + gap + refreshW;

            float titleReserveW = DarkPalette.Sf(270f, dpi);
            bool splitToolsRow = (titleReserveW + toolsTotalW) > width;

            float toolsY = splitToolsRow ? y + DarkPalette.Sf(38f, dpi) : y + DarkPalette.Sf(3f, dpi);
            float rx = width;

            if (updateHitRects)
            {
                _refreshBtnRect = new RectangleF(rx - refreshW, toolsY, refreshW, ctrlH);
            }
            rx -= refreshW + gap;

            if (updateHitRects)
            {
                _customBtnRect = new RectangleF(rx - customW, toolsY, customW, ctrlH);
            }
            rx -= customW + gap;

            if (hiddenW > 0)
            {
                if (updateHitRects)
                {
                    _hiddenToggleRect = new RectangleF(rx - hiddenW, toolsY, hiddenW, ctrlH);
                }
                rx -= hiddenW + gap;
            }

            float trackX = splitToolsRow ? 0f : Math.Max(titleReserveW, rx - trackW);
            float actualTrackW = splitToolsRow ? Math.Min(trackW, Math.Max(120f, rx - gap)) : trackW;
            var trackRect = new RectangleF(trackX, toolsY, actualTrackW, ctrlH);
            if (updateHitRects)
            {
                _familyTrackRect = trackRect;
                float sx = trackRect.X + outerPad;
                float innerH = Math.Max(14f, ctrlH - outerPad * 2f);
                for (int i = 0; i < _families.Count; i++)
                {
                    float sw = famWidths[i];
                    if (sx + sw <= trackRect.Right - outerPad + 2f)
                    {
                        _familySegments.Add((_families[i], _families[i], new RectangleF(sx, trackRect.Y + outerPad, sw, innerH)));
                    }
                    sx += sw + segGap;
                }
            }

            y = splitToolsRow
                ? toolsY + ctrlH + DarkPalette.Sf(11f, dpi)
                : y + DarkPalette.Sf(40f, dpi);

            // 可选行内自定义 slug 输入条
            if (_customInputOpen)
            {
                float inputH = DarkPalette.Sf(28f, dpi);
                float applyW = DarkPalette.Sf(68f, dpi);
                float inputW = Math.Min(DarkPalette.Sf(290f, dpi), Math.Max(DarkPalette.Sf(160f, dpi), width - applyW - DarkPalette.Sf(10f, dpi)));
                if (updateHitRects)
                {
                    _customInput.Bounds = new Rectangle(0, (int)y, (int)inputW, (int)inputH);
                    _customApplyRect = new RectangleF(inputW + DarkPalette.Sf(8f, dpi), y, applyW, inputH);
                }
                y += inputH + DarkPalette.Sf(10f, dpi);
            }

            // 5 列紧凑 Bento 模型卡片网格（9 个模型自动排成精致 2 行，绝不拖长首屏）
            int cols = width >= DarkPalette.S(1020f, dpi) ? 5
                : width >= DarkPalette.S(780f, dpi) ? 4
                : width >= DarkPalette.S(580f, dpi) ? 3
                : 2;
            float gridGap = DarkPalette.Sf(10f, dpi);
            float cardW = (width - gridGap * (cols - 1)) / cols;
            float cardH = DarkPalette.Sf(62f, dpi);

            int count = _visibleModels.Count;
            if (count == 0)
            {
                y += DarkPalette.Sf(56f, dpi);
            }
            else
            {
                int rows = (count + cols - 1) / cols;
                for (int i = 0; i < count; i++)
                {
                    int r = i / cols;
                    int c = i % cols;
                    float cx = c * (cardW + gridGap);
                    float cy = y + r * (cardH + gridGap);
                    if (updateHitRects)
                    {
                        _modelCardRects.Add((_visibleModels[i], new RectangleF(cx, cy, cardW, cardH)));
                    }
                }

                y += rows * cardH + Math.Max(0, rows - 1) * gridGap;
            }

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            return y + shadowPad;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            ComputeLayout(g, Width, dpi, updateHitRects: true);

            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 1. 直接浮在极光画布上的标题与极简副标（与「项目与会话」页完全同一设计语言）
            using var titleFont = DarkPalette.CreateUiPixelFont(13.8f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("GPT / Codex 模型体检", titleFont, titleBrush, new RectangleF(0f, 0f, DarkPalette.Sf(260f, dpi), DarkPalette.Sf(21f, dpi)), sfL);

            bool cliReady = !string.IsNullOrWhiteSpace(_state.EffectiveConfig.CodexExePath);
            string subTitle = cliReady
                ? "无痕 CLI 单轮验真 · 0 后台偷跑 · 点击模型卡即可切换"
                : "未检测到 codex.exe · 请确认已安装 Codex CLI 或桌面客户端";
            using var subFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Regular);
            using var subBrush = new SolidBrush(cliReady ? DarkPalette.TextMuted : DarkPalette.WarningAmber);
            g.DrawString(subTitle, subFont, subBrush, new RectangleF(0f, DarkPalette.Sf(20f, dpi), Math.Min(Width, DarkPalette.Sf(360f, dpi)), DarkPalette.Sf(15f, dpi)), sfL);

            // 2. 右侧：一体式家族分段轨道槽 + 隐藏开关 + 自定义 + 刷新图标
            using var segReg = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
            string hovFam = _hoveredTag.StartsWith("fam:", StringComparison.Ordinal) ? _hoveredTag[4..] : string.Empty;
            PaintSegmentedTrack(g, _familyTrackRect, _familySegments, _selectedFamily, hovFam, segReg, segBold, dpi);

            using var smallFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);
            if (!_hiddenToggleRect.IsEmpty)
            {
                int hiddenCount = _allCatalog.Count(m => m.IsHidden);
                PaintSoftPillButton(
                    g,
                    _hiddenToggleRect,
                    $"隐藏 ({hiddenCount})",
                    smallFont,
                    active: _showHidden,
                    hovered: _hoveredTag == "hidden",
                    accent: DarkPalette.TextSecondary,
                    dpi,
                    showCheckDot: true);
            }

            PaintSoftPillButton(
                g,
                _customBtnRect,
                "+ 自定义",
                smallFont,
                active: _customInputOpen,
                hovered: _hoveredTag == "custom",
                accent: DarkPalette.TextSecondary,
                dpi);

            // 矢量刷新图标按钮
            if (!_refreshBtnRect.IsEmpty)
            {
                bool hov = _hoveredTag == "refresh";
                float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
                using (var bg = new SolidBrush(hov ? DarkPalette.SubtleHover : DarkPalette.SubtleBg))
                using (var bd = new Pen(hov ? DarkPalette.BorderHover : DarkPalette.Border, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, _refreshBtnRect, rad);
                    DarkPalette.DrawRoundedRect(g, bd, _refreshBtnRect, rad);
                }

                float isz = DarkPalette.Sf(11.5f, dpi);
                var iconRect = new RectangleF(_refreshBtnRect.X + (_refreshBtnRect.Width - isz) * 0.5f, _refreshBtnRect.Y + (_refreshBtnRect.Height - isz) * 0.5f, isz, isz);
                DrawRefreshGlyph(g, iconRect, hov ? DarkPalette.Accent : DarkPalette.TextSecondary, dpi);
            }

            if (_customInputOpen && !_customApplyRect.IsEmpty)
            {
                PaintSoftPillButton(g, _customApplyRect, "选中", smallFont, active: true, hovered: _hoveredTag == "custom_apply", accent: DarkPalette.PillActiveText, dpi);
            }

            // 3. 5 列 Bento 模型选卡网格
            if (_modelCardRects.Count == 0)
            {
                var emptyRect = new RectangleF(0.5f, DarkPalette.Sf(44f, dpi), Width - 1f, DarkPalette.Sf(50f, dpi));
                DarkPalette.PaintBentoCard(g, emptyRect, dpi, hovered: false);
                using var mutFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Regular);
                using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("当前系列下暂无模型，可切回「全部」或点「+ 自定义」手动输入 slug。", mutFont, mutBrush, emptyRect, sfC);
                return;
            }

            foreach (var (model, rect) in _modelCardRects)
            {
                PaintModelBentoCard(g, model, rect, dpi);
            }
        }

        private void PaintModelBentoCard(Graphics g, CodexCatalogModel model, RectangleF rect, int dpi)
        {
            bool selected = _selectedModel is not null
                && string.Equals(model.Slug, _selectedModel.Slug, StringComparison.OrdinalIgnoreCase);
            bool hovered = _hoveredTag == $"model:{model.Slug}";

            CodexModelHealthView? hv = _state.TryGetModel(model.Slug);
            bool isProbingThis = hv?.IsProbing == true;
            CodexHealthLevel level = hv?.EffectiveLevel ?? CodexHealthLevel.Unknown;
            bool hasBaseline = _state.HasAnyBaselineForModel(model.Slug);
            Color familyCol = ResolveFamilyColor(model.Family);

            Color? customBg = selected
                ? (DarkPalette.Current.IsLight
                    ? DarkPalette.Blend(DarkPalette.Accent, DarkPalette.Surface, 0.08f)
                    : DarkPalette.Blend(DarkPalette.Accent, DarkPalette.SurfaceElevated, 0.16f))
                : null;

            DarkPalette.PaintBentoCard(g, rect, dpi, hovered: hovered || selected, customBg: customBg);

            float cardR = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
            if (selected)
            {
                using var selPen = new Pen(DarkPalette.PillActiveText, 1.35f);
                DarkPalette.DrawRoundedRect(g, selPen, rect, cardR);
            }

            // 底部精致家族语义微光色条（完全对齐 ProjectsPageView 卡片底条美学，一眼区分 Sol / Astra / Terra / Luna）
            float padX = DarkPalette.Sf(12f, dpi);
            float barH = DarkPalette.Sf(selected ? 2.8f : 2.0f, dpi);
            var bottomBar = new RectangleF(rect.X + padX, rect.Bottom - DarkPalette.Sf(7.5f, dpi), rect.Width - padX * 2f, barH);
            Color barCol = selected ? familyCol : DarkPalette.WithAlpha(familyCol, DarkPalette.Current.IsLight ? 95 : 85);
            using (var barBrush = new SolidBrush(barCol))
            {
                DarkPalette.FillRoundedRect(g, barBrush, bottomBar, barH * 0.5f);
            }

            // 第 1 行：状态光点 + 模型名称 + 右侧极简徽标（默认 / 基线）
            float row1Y = rect.Y + DarkPalette.Sf(9f, dpi);
            float row1H = DarkPalette.Sf(19f, dpi);
            float rightEdge = rect.Right - padX;

            using var tagFont = DarkPalette.CreateUiPixelFont(8.4f, dpi, FontStyle.Bold);
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            if (model.IsConfiguredDefault)
            {
                float tw = MeasureNoWrapWidth(g, "默认", tagFont) + DarkPalette.Sf(9f, dpi);
                float th = DarkPalette.Sf(15f, dpi);
                var tRect = new RectangleF(rightEdge - tw, row1Y + (row1H - th) * 0.5f, tw, th);
                using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.ToolCodex, DarkPalette.Current.IsLight ? 28 : 42)))
                using (var fg = new SolidBrush(DarkPalette.ToolCodex))
                {
                    DarkPalette.FillRoundedRect(g, bg, tRect, DarkPalette.Sf(4f, dpi));
                    g.DrawString("默认", tagFont, fg, tRect, sfC);
                }
                rightEdge = tRect.Left - DarkPalette.Sf(5f, dpi);
            }
            else if (hasBaseline)
            {
                float tw = MeasureNoWrapWidth(g, "基线", tagFont) + DarkPalette.Sf(9f, dpi);
                float th = DarkPalette.Sf(15f, dpi);
                var tRect = new RectangleF(rightEdge - tw, row1Y + (row1H - th) * 0.5f, tw, th);
                using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.CacheHigh, DarkPalette.Current.IsLight ? 24 : 36)))
                using (var fg = new SolidBrush(DarkPalette.CacheHigh))
                {
                    DarkPalette.FillRoundedRect(g, bg, tRect, DarkPalette.Sf(4f, dpi));
                    g.DrawString("基线", tagFont, fg, tRect, sfC);
                }
                rightEdge = tRect.Left - DarkPalette.Sf(5f, dpi);
            }

            // 左侧状态点（有异常/探测中优先显示语义色，否则用家族微光点）
            bool hasLiveHealth = isProbingThis || level != CodexHealthLevel.Unknown;
            Color dotCol = hasLiveHealth ? ResolveHealthColor(level, isProbingThis) : DarkPalette.WithAlpha(familyCol, 195);
            float dotD = DarkPalette.Sf(6.5f, dpi);
            float dx = rect.X + padX;
            float dy = row1Y + (row1H - dotD) * 0.5f;
            if (hasLiveHealth || selected)
            {
                float hd = dotD + DarkPalette.Sf(4f, dpi);
                using var halo = new SolidBrush(DarkPalette.WithAlpha(dotCol, 58));
                g.FillEllipse(halo, dx - DarkPalette.Sf(2f, dpi), dy - DarkPalette.Sf(2f, dpi), hd, hd);
            }
            using (var db = new SolidBrush(dotCol))
            {
                g.FillEllipse(db, dx, dy, dotD, dotD);
            }

            float nameX = dx + dotD + DarkPalette.Sf(7f, dpi);
            using var nameFont = DarkPalette.CreateUiPixelFont(11.4f, dpi, FontStyle.Bold);
            using var nameBrush = new SolidBrush(selected ? DarkPalette.PillActiveText : DarkPalette.TextPrimary);
            using var sfClip = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(model.DisplayName, nameFont, nameBrush, new RectangleF(nameX, row1Y, Math.Max(20f, rightEdge - nameX), row1H), sfClip);

            // 第 2 行：左「500K · 6 档」，右「最近测过得分 / 异常简标」
            float row2Y = rect.Y + DarkPalette.Sf(31f, dpi);
            float row2H = DarkPalette.Sf(17f, dpi);

            string winStr = model.ContextWindowTokens > 0 ? FormatWindowK(model.ContextWindowTokens) : "--";
            bool isLargeCtx = model.ContextWindowTokens >= 400_000;
            using var winFont = DarkPalette.CreateUiPixelFont(9.7f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(9.4f, dpi, FontStyle.Regular);
            float winW = MeasureNoWrapWidth(g, winStr, winFont);

            using (var wb = new SolidBrush(isLargeCtx ? DarkPalette.CyanAccent : DarkPalette.TextSecondary))
            {
                g.DrawString(winStr, winFont, wb, new RectangleF(rect.X + padX, row2Y, winW + 3f, row2H), sfClip);
            }

            string lvSuffix = $" · {model.SupportedReasoningLevels.Count} 档";
            float lvX = rect.X + padX + winW + DarkPalette.Sf(2f, dpi);

            // 右下角简短状态标签（有近期实测得分或异常直接一眼可见）
            string rightTag = string.Empty;
            Color rightTagCol = DarkPalette.TextMuted;
            if (isProbingThis)
            {
                rightTag = "检测中";
                rightTagCol = DarkPalette.CyanAccent;
            }
            else if (level == CodexHealthLevel.Degraded)
            {
                rightTag = "异常";
                rightTagCol = DarkPalette.DangerRed;
            }
            else if (level == CodexHealthLevel.Suspected)
            {
                rightTag = "疑似";
                rightTagCol = DarkPalette.WarningAmber;
            }
            else if (hv?.LatestProbe is { Succeeded: true } lp)
            {
                rightTag = $"{lp.PassedChecks}/{lp.TotalChecks}";
                rightTagCol = lp.PassedChecks == lp.TotalChecks ? DarkPalette.CacheHigh : DarkPalette.WarningAmber;
            }

            float rightTagReserve = 0f;
            if (!string.IsNullOrEmpty(rightTag))
            {
                float rtw = MeasureNoWrapWidth(g, rightTag, winFont) + DarkPalette.Sf(4f, dpi);
                rightTagReserve = rtw + DarkPalette.Sf(4f, dpi);
                using var rtb = new SolidBrush(rightTagCol);
                using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(rightTag, winFont, rtb, new RectangleF(rect.Right - padX - rtw, row2Y, rtw, row2H), sfR);
            }

            using (var sb = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString(lvSuffix, subFont, sb, new RectangleF(lvX, row2Y, Math.Max(16f, rect.Right - padX - rightTagReserve - lvX), row2H), sfClip);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = HitTest(e.Location, out string tip);
            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = string.IsNullOrEmpty(tag) ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }

            if (tag != _lastTipTag)
            {
                _lastTipTag = tag;
                _toolTip.SetToolTip(this, tip);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!string.IsNullOrEmpty(_hoveredTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            string tag = HitTest(e.Location, out _);
            if (string.IsNullOrEmpty(tag))
            {
                return;
            }

            if (tag == "refresh") RefreshCatalogClicked?.Invoke();
            else if (tag == "hidden") ShowHiddenToggled?.Invoke(!_showHidden);
            else if (tag == "custom") SetCustomInputVisible(!_customInputOpen);
            else if (tag == "custom_apply") CommitCustomModelInput();
            else if (tag.StartsWith("fam:", StringComparison.Ordinal)) FamilyChanged?.Invoke(tag[4..]);
            else if (tag.StartsWith("model:", StringComparison.Ordinal)) ModelSelected?.Invoke(tag[6..]);
        }

        private string HitTest(Point pt, out string tip)
        {
            tip = string.Empty;
            if (!_refreshBtnRect.IsEmpty && _refreshBtnRect.Contains(pt))
            {
                tip = "重新同步 %USERPROFILE%\\.codex\\models_cache.json 与 config.toml";
                return "refresh";
            }

            foreach (var (key, _, rect) in _familySegments)
            {
                if (rect.Contains(pt))
                {
                    tip = key == "全部" ? "显示全部模型系列" : $"仅筛选 {key} 系列模型";
                    return $"fam:{key}";
                }
            }

            if (!_hiddenToggleRect.IsEmpty && _hiddenToggleRect.Contains(pt))
            {
                tip = "展开或收起官方隐藏及历史旧版模型（如 gpt-5.6-sol、gpt-reserve）";
                return "hidden";
            }

            if (!_customBtnRect.IsEmpty && _customBtnRect.Contains(pt))
            {
                tip = "手动输入任意模型 slug 进行检测";
                return "custom";
            }

            if (_customInputOpen && !_customApplyRect.IsEmpty && _customApplyRect.Contains(pt))
            {
                tip = "添加并选中该模型 ID";
                return "custom_apply";
            }

            foreach (var (model, rect) in _modelCardRects)
            {
                if (rect.Contains(pt))
                {
                    string lvs = string.Join(" / ", model.SupportedReasoningLevels);
                    tip = $"{model.DisplayName} ({model.Slug})\n系列：{model.Family} · 官方窗口：{FormatWindowK(model.ContextWindowTokens)}\n支持思考档位：{lvs}";
                    return $"model:{model.Slug}";
                }
            }

            return string.Empty;
        }
    }

    // ==================== 区块 2：独立精简「检测控制台指令条」 ====================

    private sealed class ProbeCommandBarCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private CodexCatalogModel? _selectedModel;
        private string _selectedEffort = "medium";

        private RectangleF _effortTrackRect = RectangleF.Empty;
        private readonly List<(string Key, string Label, RectangleF Rect)> _effortSegments = [];
        private RectangleF _probeBtnRect = RectangleF.Empty;
        private RectangleF _cancelBtnRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;
        private string _lastTipTag = string.Empty;

        public event Action<string>? EffortSelected;
        public event Action? ProbeClicked;
        public event Action? CancelProbeClicked;

        public ProbeCommandBarCard(ThemedToolTip sharedToolTip)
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

        public void ApplyTheme() => Invalidate();

        public void UpdateState(CodexHealthStateSnapshot state, CodexCatalogModel? selectedModel, string selectedEffort)
        {
            _state = state;
            _selectedModel = selectedModel;
            _selectedEffort = selectedEffort;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            return (int)Math.Ceiling(ComputeLayout(g, availableWidth, dpi, updateHitRects: false));
        }

        private float ComputeLayout(Graphics g, float width, int dpi, bool updateHitRects)
        {
            if (updateHitRects)
            {
                _effortSegments.Clear();
                _effortTrackRect = RectangleF.Empty;
                _probeBtnRect = RectangleF.Empty;
                _cancelBtnRect = RectangleF.Empty;
            }

            float padX = DarkPalette.Sf(16f, dpi);
            float ctrlH = DarkPalette.Sf(30f, dpi);
            float padY = DarkPalette.Sf(11f, dpi);

            IReadOnlyList<string> levels = _selectedModel is { SupportedReasoningLevels.Count: > 0 }
                ? _selectedModel.SupportedReasoningLevels
                : ["low", "medium", "high"];

            using var segBold = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
            using var titleBold = DarkPalette.CreateUiPixelFont(11.6f, dpi, FontStyle.Bold);
            using var actionFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold);

            string modelTitle = _selectedModel?.DisplayName ?? "Codex";
            float modelBadgeW = MeasureNoWrapWidth(g, modelTitle, titleBold) + DarkPalette.Sf(38f, dpi);

            float outerPad = DarkPalette.Sf(3f, dpi);
            float segGap = DarkPalette.Sf(2f, dpi);
            float trackW = outerPad * 2f;
            var lvWidths = new float[levels.Count];
            for (int i = 0; i < levels.Count; i++)
            {
                lvWidths[i] = Math.Max(DarkPalette.Sf(40f, dpi), MeasureNoWrapWidth(g, levels[i], segBold) + DarkPalette.Sf(16f, dpi));
                trackW += lvWidths[i] + (i > 0 ? segGap : 0f);
            }

            string probeText = BuildProbeText();
            float iconReserve = _state.IsAnyProbing ? 0f : DarkPalette.Sf(16f, dpi);
            float probeW = Math.Max(DarkPalette.Sf(146f, dpi), MeasureNoWrapWidth(g, probeText, actionFont) + iconReserve + DarkPalette.Sf(28f, dpi));
            float cancelW = _state.IsAnyProbing ? DarkPalette.Sf(58f, dpi) : 0f;
            float btnGap = DarkPalette.Sf(8f, dpi);
            float rightActionsW = probeW + (cancelW > 0 ? btnGap + cancelW : 0f);

            float effortLabelW = DarkPalette.Sf(56f, dpi);
            float singleRowNeed = padX * 2f + modelBadgeW + DarkPalette.Sf(18f, dpi) + effortLabelW + trackW + DarkPalette.Sf(16f, dpi) + rightActionsW;
            bool twoRows = singleRowNeed > width;

            float trackX = twoRows
                ? padX + effortLabelW
                : padX + modelBadgeW + DarkPalette.Sf(18f, dpi) + effortLabelW;
            float trackY = twoRows ? padY + ctrlH + DarkPalette.Sf(9f, dpi) : padY;

            if (updateHitRects)
            {
                _effortTrackRect = new RectangleF(trackX, trackY, Math.Min(trackW, Math.Max(100f, width - padX - trackX)), ctrlH);
                float sx = _effortTrackRect.X + outerPad;
                float innerH = Math.Max(14f, ctrlH - outerPad * 2f);
                for (int i = 0; i < levels.Count; i++)
                {
                    if (sx + lvWidths[i] <= _effortTrackRect.Right - outerPad + 2f)
                    {
                        _effortSegments.Add((levels[i], levels[i], new RectangleF(sx, _effortTrackRect.Y + outerPad, lvWidths[i], innerH)));
                    }
                    sx += lvWidths[i] + segGap;
                }

                float actionY = padY;
                float rx = width - padX;
                if (_state.IsAnyProbing)
                {
                    _cancelBtnRect = new RectangleF(rx - cancelW, actionY, cancelW, ctrlH);
                    rx = _cancelBtnRect.Left - btnGap;
                }

                _probeBtnRect = new RectangleF(rx - probeW, actionY, probeW, ctrlH);
            }

            float totalH = twoRows
                ? padY * 2f + ctrlH * 2f + DarkPalette.Sf(9f, dpi)
                : padY * 2f + ctrlH;
            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            return totalH + shadowPad;
        }

        private string BuildProbeText()
        {
            if (_state.IsAnyProbing)
            {
                double sec = _state.ProbingStartedAt.HasValue
                    ? Math.Max(0.0, (DateTimeOffset.Now - _state.ProbingStartedAt.Value).TotalSeconds)
                    : 0.0;
                return $"检测中 {sec.ToString("0.0", CultureInfo.InvariantCulture)}s";
            }

            return $"开始体检 · {_selectedEffort}";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            ComputeLayout(g, Width, dpi, updateHitRects: true);

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            float padX = DarkPalette.Sf(16f, dpi);
            float padY = DarkPalette.Sf(11f, dpi);
            float ctrlH = DarkPalette.Sf(30f, dpi);

            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 左侧：目标模型身份徽章（家族色点 + 粗体名）
            string fam = _selectedModel?.Family ?? "其他";
            Color famCol = ResolveFamilyColor(fam);
            string modelName = _selectedModel?.DisplayName ?? "Codex";

            float dotD = DarkPalette.Sf(8f, dpi);
            float dotY = padY + (ctrlH - dotD) * 0.5f;
            using (var halo = new SolidBrush(DarkPalette.WithAlpha(famCol, 55)))
            {
                float hd = dotD + DarkPalette.Sf(4f, dpi);
                g.FillEllipse(halo, padX - DarkPalette.Sf(2f, dpi), dotY - DarkPalette.Sf(2f, dpi), hd, hd);
            }
            using (var db = new SolidBrush(famCol))
            {
                g.FillEllipse(db, padX, dotY, dotD, dotD);
            }

            using var mFont = DarkPalette.CreateUiPixelFont(11.8f, dpi, FontStyle.Bold);
            using var mBrush = new SolidBrush(DarkPalette.TextPrimary);
            float mx = padX + dotD + DarkPalette.Sf(8f, dpi);
            float mw = MeasureNoWrapWidth(g, modelName, mFont);
            g.DrawString(modelName, mFont, mBrush, new RectangleF(mx, padY, mw + 4f, ctrlH), sfL);

            // 竖向极细分隔线（单行布局时显示）
            bool singleRow = Math.Abs(_effortTrackRect.Y - padY) < 4f;
            if (singleRow)
            {
                float sepX = _effortTrackRect.Left - DarkPalette.Sf(66f, dpi);
                using var sepPen = new Pen(DarkPalette.Border, 1f);
                g.DrawLine(sepPen, sepX, padY + DarkPalette.Sf(6f, dpi), sepX, padY + ctrlH - DarkPalette.Sf(6f, dpi));
            }

            // 思考档位标签 + 原生一体式分段轨道槽
            using var lblFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Regular);
            using var lblBrush = new SolidBrush(DarkPalette.TextMuted);
            float lblX = singleRow ? _effortTrackRect.Left - DarkPalette.Sf(54f, dpi) : padX;
            g.DrawString("思考档位", lblFont, lblBrush, new RectangleF(lblX, _effortTrackRect.Y, DarkPalette.Sf(50f, dpi), ctrlH), sfL);

            using var segReg = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
            string hovEff = _hoveredTag.StartsWith("eff:", StringComparison.Ordinal) ? _hoveredTag[4..] : string.Empty;
            PaintSegmentedTrack(g, _effortTrackRect, _effortSegments, _selectedEffort, hovEff, segReg, segBold, dpi);

            // 右侧主行动渐变按钮
            PaintPrimaryActionButton(g, _probeBtnRect, BuildProbeText(), dpi);

            // 取消按钮
            if (_state.IsAnyProbing && !_cancelBtnRect.IsEmpty)
            {
                using var cFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);
                PaintSoftPillButton(g, _cancelBtnRect, "取消", cFont, active: false, hovered: _hoveredTag == "cancel", accent: DarkPalette.DangerRed, dpi, isDanger: true);
            }
        }

        private void PaintPrimaryActionButton(Graphics g, RectangleF rect, string text, int dpi)
        {
            if (rect.IsEmpty)
            {
                return;
            }

            bool disabled = _state.IsAnyProbing || _selectedModel is null || string.IsNullOrWhiteSpace(_state.EffectiveConfig.CodexExePath);
            bool hovered = _hoveredTag == "probe" && !disabled;
            float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using var font = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold);

            if (disabled)
            {
                Color bgCol = _state.IsAnyProbing
                    ? DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 26 : 36)
                    : DarkPalette.SubtleBg;
                Color bdCol = _state.IsAnyProbing ? DarkPalette.CyanAccent : DarkPalette.Border;
                Color fgCol = _state.IsAnyProbing ? DarkPalette.CyanAccent : DarkPalette.TextMuted;
                using var bg = new SolidBrush(bgCol);
                using var bd = new Pen(bdCol, 1f);
                using var fg = new SolidBrush(fgCol);
                using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, bg, rect, rad);
                DarkPalette.DrawRoundedRect(g, bd, rect, rad);
                g.DrawString(text, font, fg, rect, sf);
                return;
            }

            Color c1 = DarkPalette.Current.ShowHudCorners ? DarkPalette.LiveGreen : DarkPalette.Accent;
            Color c2 = DarkPalette.Current.ShowHudCorners ? DarkPalette.CyanAccent : DarkPalette.AccentThink;
            if (hovered)
            {
                c1 = DarkPalette.Blend(Color.White, c1, 0.14f);
                c2 = DarkPalette.Blend(Color.White, c2, 0.14f);
            }

            using (var grad = new LinearGradientBrush(rect, c1, c2, LinearGradientMode.Horizontal))
            {
                DarkPalette.FillRoundedRect(g, grad, rect, rad);
            }

            // 精致顶部微高光边，提升立体按压感
            using (var hiPen = new Pen(DarkPalette.WithAlpha(Color.White, DarkPalette.Current.IsLight ? 85 : 55), 1f))
            {
                DarkPalette.DrawRoundedRect(g, hiPen, RectangleF.Inflate(rect, -0.5f, -0.5f), Math.Max(2f, rad - 0.5f));
            }

            Color fgColor = DarkPalette.Current.ShowHudCorners ? Color.FromArgb(0x04, 0x16, 0x10) : Color.White;
            float iconSize = DarkPalette.Sf(11.5f, dpi);
            float iconGap = DarkPalette.Sf(5.5f, dpi);
            float tw = MeasureNoWrapWidth(g, text, font);
            float contentW = iconSize + iconGap + tw;
            float sx = rect.X + (rect.Width - contentW) * 0.5f;

            DrawLightningBoltIcon(g, new RectangleF(sx, rect.Y + (rect.Height - iconSize) * 0.5f, iconSize, iconSize), fgColor, dpi);

            using var textBrush = new SolidBrush(fgColor);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, textBrush, new RectangleF(sx + iconSize + iconGap, rect.Y, tw + 4f, rect.Height), sfL);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = HitTest(e.Location, out string tip);
            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = string.IsNullOrEmpty(tag) ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }

            if (tag != _lastTipTag)
            {
                _lastTipTag = tag;
                _toolTip.SetToolTip(this, tip);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!string.IsNullOrEmpty(_hoveredTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            string tag = HitTest(e.Location, out _);
            if (tag == "probe" && !_state.IsAnyProbing && _selectedModel is not null) ProbeClicked?.Invoke();
            else if (tag == "cancel") CancelProbeClicked?.Invoke();
            else if (tag.StartsWith("eff:", StringComparison.Ordinal)) EffortSelected?.Invoke(tag[4..]);
        }

        private string HitTest(Point pt, out string tip)
        {
            tip = string.Empty;
            foreach (var (key, _, rect) in _effortSegments)
            {
                if (rect.Contains(pt))
                {
                    tip = $"切换本次体检与满血基线的思考档位为 {key}";
                    return $"eff:{key}";
                }
            }

            if (!_probeBtnRect.IsEmpty && _probeBtnRect.Contains(pt))
            {
                if (string.IsNullOrWhiteSpace(_state.EffectiveConfig.CodexExePath)) return string.Empty;
                tip = _state.IsAnyProbing
                    ? $"正在无痕探测 {_state.ProbingModelName} ({_state.ProbingEffort})..."
                    : $"立即对 {_selectedModel?.DisplayName} ({_selectedEffort}) 发起一次联网体检，可能消耗额度";
                return "probe";
            }

            if (_state.IsAnyProbing && !_cancelBtnRect.IsEmpty && _cancelBtnRect.Contains(pt))
            {
                tip = "立即中止当前 codex.exe 探测进程";
                return "cancel";
            }

            return string.Empty;
        }
    }

    // ==================== 区块 3：62% / 38% 黄金双栏核心诊断区 ====================

    private sealed class ProbeDiagnosticRow : Panel
    {
        private const float StackThresholdLogicalW = 920f;

        private readonly ActiveProbeReportCard _reportCard;
        private readonly PassiveAndBaselineCard _passiveCard;

        public event Action? PreferredHeightChanged;
        public event Action? ReturnToLatestRequested;
        public event Action? RetryProbeRequested;
        public event Action? SetBaselineRequested;
        public event Action? ClearBaselineRequested;

        public ProbeDiagnosticRow(ThemedToolTip sharedToolTip)
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);
            BackColor = DarkPalette.WindowBg;

            _reportCard = new ActiveProbeReportCard(sharedToolTip);
            _reportCard.PreferredHeightChanged += () => PreferredHeightChanged?.Invoke();
            _reportCard.ReturnToLatestRequested += () => ReturnToLatestRequested?.Invoke();
            _reportCard.RetryProbeRequested += () => RetryProbeRequested?.Invoke();

            _passiveCard = new PassiveAndBaselineCard(sharedToolTip);
            _passiveCard.SetBaselineRequested += () => SetBaselineRequested?.Invoke();
            _passiveCard.ClearBaselineRequested += () => ClearBaselineRequested?.Invoke();

            Controls.AddRange([_reportCard, _passiveCard]);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void UpdateState(
            CodexHealthStateSnapshot state,
            CodexCatalogModel? selectedModel,
            string selectedEffort,
            CodexModelHealthView? healthView,
            CodexFullBloodBaseline? baseline,
            bool isExactBaseline,
            CodexProbeResult? activeReport,
            bool isReplay)
        {
            _reportCard.UpdateState(state, selectedModel, selectedEffort, healthView, baseline, isExactBaseline, activeReport, isReplay);
            _passiveCard.UpdateState(selectedModel, selectedEffort, healthView, baseline, isExactBaseline);
        }

        public void InvalidateReportCard() => _reportCard.Invalidate();

        public void ApplyTheme()
        {
            _reportCard.Invalidate();
            _passiveCard.Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            int gap = DarkPalette.S(14f, dpi);
            bool stacked = availableWidth < DarkPalette.S(StackThresholdLogicalW, dpi);
            if (stacked)
            {
                return _reportCard.GetPreferredHeight(availableWidth, dpi) + gap + _passiveCard.GetPreferredHeight(availableWidth, dpi);
            }

            int leftW = (int)Math.Floor((availableWidth - gap) * 0.62);
            int rightW = Math.Max(240, availableWidth - gap - leftW);
            return Math.Max(_reportCard.GetPreferredHeight(leftW, dpi), _passiveCard.GetPreferredHeight(rightW, dpi));
        }

        public void LayoutCards()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0)
            {
                return;
            }

            int dpi = DeviceDpi;
            int gap = DarkPalette.S(14f, dpi);
            bool stacked = w < DarkPalette.S(StackThresholdLogicalW, dpi);

            if (stacked)
            {
                int h1 = _reportCard.GetPreferredHeight(w, dpi);
                int h2 = _passiveCard.GetPreferredHeight(w, dpi);
                _reportCard.Bounds = new Rectangle(0, 0, w, h1);
                _passiveCard.Bounds = new Rectangle(0, h1 + gap, w, h2);
            }
            else
            {
                int leftW = (int)Math.Floor((w - gap) * 0.62);
                int rightW = Math.Max(240, w - gap - leftW);
                _reportCard.Bounds = new Rectangle(0, 0, leftW, h);
                _passiveCard.Bounds = new Rectangle(leftW + gap, 0, rightW, h);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutCards();
        }
    }

    // ==================== 区块 3A：主动微探针诊断报告卡（光晕头 + Hero 得分 + 无框 4 列 KPI + Diff 3 题） ====================

    private sealed class ActiveProbeReportCard : Control
    {
        private readonly ThemedToolTip _toolTip;

        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private CodexCatalogModel? _selectedModel;
        private string _selectedEffort = "medium";
        private CodexModelHealthView? _healthView;
        private CodexFullBloodBaseline? _baseline;
        private bool _isExactBaseline;
        private CodexProbeResult? _report;
        private bool _isReplay;
        private bool _rawExpanded;

        private RectangleF _returnLatestRect = RectangleF.Empty;
        private RectangleF _retryRect = RectangleF.Empty;
        private RectangleF _rawToggleRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;

        public event Action? PreferredHeightChanged;
        public event Action? ReturnToLatestRequested;
        public event Action? RetryProbeRequested;

        public ActiveProbeReportCard(ThemedToolTip sharedToolTip)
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

        public void UpdateState(
            CodexHealthStateSnapshot state,
            CodexCatalogModel? selectedModel,
            string selectedEffort,
            CodexModelHealthView? healthView,
            CodexFullBloodBaseline? baseline,
            bool isExactBaseline,
            CodexProbeResult? report,
            bool isReplay)
        {
            bool changed = !ReferenceEquals(_report, report);
            _state = state;
            _selectedModel = selectedModel;
            _selectedEffort = selectedEffort;
            _healthView = healthView;
            _baseline = baseline;
            _isExactBaseline = isExactBaseline;
            _report = report;
            _isReplay = isReplay;
            if (changed)
            {
                _rawExpanded = false;
            }

            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            float baseH;
            if (_report is null)
            {
                baseH = 296f;
            }
            else if (!_report.Succeeded)
            {
                baseH = 248f;
            }
            else
            {
                bool twoByTwo = availableWidth < DarkPalette.S(480f, dpi);
                float kpiH = twoByTwo ? 120f : 64f;
                float rawH = _rawExpanded ? 74f : 0f;
                baseH = 98f + kpiH + 124f + 42f + rawH;
            }

            float shadowPad = DarkPalette.Current.IsLight ? 3f : 0f;
            return DarkPalette.S(baseH + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _returnLatestRect = RectangleF.Empty;
            _retryRect = RectangleF.Empty;
            _rawToggleRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            // 若已有成功报告，在卡片顶部裁切区内绘制一层极克制的语义光晕，营造仪表盘高级层次
            if (_report is { Succeeded: true } r)
            {
                Color glowCol = ResolveHealthColor(r.Verdict, isProbing: false);
                float cardR = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
                using var clipPath = DarkPalette.CreateRoundedRect(RectangleF.Inflate(cardRect, -0.5f, -0.5f), Math.Max(1f, cardR - 0.5f));
                GraphicsState st = g.Save();
                g.SetClip(clipPath);
                var glowRect = new RectangleF(cardRect.X, cardRect.Y, cardRect.Width, DarkPalette.Sf(88f, dpi));
                int topAlpha = DarkPalette.Current.IsLight ? 24 : 26;
                using var grad = new LinearGradientBrush(glowRect, DarkPalette.WithAlpha(glowCol, topAlpha), Color.FromArgb(0, glowCol), LinearGradientMode.Vertical);
                g.FillRectangle(grad, glowRect);
                g.Restore(st);
            }

            float padX = DarkPalette.Sf(20f, dpi);
            float contentW = Math.Max(160f, Width - padX * 2f);
            float y = DarkPalette.Sf(16f, dpi);

            if (_report is null)
            {
                PaintEmptyState(g, padX, y, contentW, dpi);
                return;
            }

            if (!_report.Succeeded)
            {
                PaintFailedState(g, padX, y, contentW, dpi);
                return;
            }

            PaintSucceededState(g, padX, y, contentW, dpi);
        }

        private void PaintEmptyState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var titleFont = DarkPalette.CreateUiPixelFont(12.2f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("主动微探针诊断报告", titleFont, titleBrush, new RectangleF(padX, y, contentW, DarkPalette.Sf(22f, dpi)), sfL);

            y += DarkPalette.Sf(34f, dpi);
            string disp = _selectedModel?.DisplayName ?? (_selectedModel?.Slug ?? "Codex");
            string slug = _selectedModel?.Slug ?? string.Empty;
            string winStr = _selectedModel is { ContextWindowTokens: > 0 } ? FormatWindowK(_selectedModel.ContextWindowTokens) : "--";
            int levelCount = _selectedModel?.SupportedReasoningLevels.Count ?? 0;
            Color famCol = ResolveFamilyColor(_selectedModel?.Family ?? "其他");

            // 居中精致微光图标圆环
            float iconR = DarkPalette.Sf(38f, dpi);
            float cx = Width * 0.5f;
            var circle = new RectangleF(cx - iconR * 0.5f, y + DarkPalette.Sf(14f, dpi), iconR, iconR);
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(famCol, DarkPalette.Current.IsLight ? 26 : 36)))
            using (var bd = new Pen(DarkPalette.WithAlpha(famCol, 130), 1.2f))
            {
                g.FillEllipse(bg, circle);
                g.DrawEllipse(bd, circle);
            }
            float bolt = DarkPalette.Sf(17f, dpi);
            DrawLightningBoltIcon(g, new RectangleF(cx - bolt * 0.5f, circle.Y + (iconR - bolt) * 0.5f, bolt, bolt), famCol, dpi);

            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            float ty = circle.Bottom + DarkPalette.Sf(14f, dpi);
            using var hFont = DarkPalette.CreateUiPixelFont(13.6f, dpi, FontStyle.Bold);
            using var hBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString($"{disp} · {_selectedEffort} 档就绪", hFont, hBrush, new RectangleF(padX, ty, contentW, DarkPalette.Sf(22f, dpi)), sfC);

            ty += DarkPalette.Sf(24f, dpi);
            using var specFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Regular);
            using var specBrush = new SolidBrush(DarkPalette.PillActiveText);
            g.DrawString($"模型 ID: {slug}  ·  官方标称窗口 {winStr}  ·  支持 {levelCount} 档思考", specFont, specBrush, new RectangleF(padX, ty, contentW, DarkPalette.Sf(18f, dpi)), sfC);

            ty += DarkPalette.Sf(26f, dpi);
            using var guideBrush = new SolidBrush(DarkPalette.TextSecondary);
            string guide = _state.IsAnyProbing
                ? $"正在无痕探测 {_state.ProbingModelName} ({_state.ProbingEffort})，通常 5-10 秒返回结果..."
                : "手动体检会通过 Codex 联网，可能消耗额度。\n本地日志分析免费。单次结果仅供参考。";
            g.DrawString(guide, specFont, guideBrush, new RectangleF(padX + DarkPalette.Sf(16f, dpi), ty, contentW - DarkPalette.Sf(32f, dpi), DarkPalette.Sf(44f, dpi)), sfC);
        }

        private void PaintFailedState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            CodexProbeResult r = _report!;
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            float iconS = DarkPalette.Sf(34f, dpi);
            var iconRect = new RectangleF(padX, y, iconS, iconS);
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.DangerRed, 36)))
            using (var bd = new Pen(DarkPalette.WithAlpha(DarkPalette.DangerRed, 140), 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, iconRect, DarkPalette.Sf(9f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, iconRect, DarkPalette.Sf(9f, dpi));
            }
            using (var ef = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold))
            using (var eb = new SolidBrush(DarkPalette.DangerRed))
            using (var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("!", ef, eb, iconRect, sfC);
            }

            float tx = iconRect.Right + DarkPalette.Sf(12f, dpi);
            float retryW = DarkPalette.Sf(68f, dpi);
            using var hFont = DarkPalette.CreateUiPixelFont(13.2f, dpi, FontStyle.Bold);
            using var hBrush = new SolidBrush(DarkPalette.DangerRed);
            g.DrawString($"探针执行未完成 · {r.RequestedModel}", hFont, hBrush, new RectangleF(tx, y, Math.Max(60f, contentW - iconS - retryW - DarkPalette.Sf(20f, dpi)), DarkPalette.Sf(19f, dpi)), sfL);

            using var metaFont = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Regular);
            using var metaBrush = new SolidBrush(DarkPalette.TextSecondary);
            g.DrawString($"{r.ConfiguredEffort} 档 · {r.ProbedAt.ToLocalTime():HH:mm:ss} · 耗时 {FormatElapsedSeconds(r.ElapsedMs)} · {r.ChannelLabel}", metaFont, metaBrush, new RectangleF(tx, y + DarkPalette.Sf(19f, dpi), contentW - iconS - retryW - DarkPalette.Sf(20f, dpi), DarkPalette.Sf(16f, dpi)), sfL);

            using var btnFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);
            _retryRect = new RectangleF(padX + contentW - retryW, y + DarkPalette.Sf(4f, dpi), retryW, DarkPalette.Sf(26f, dpi));
            PaintSoftPillButton(g, _retryRect, "重试", btnFont, active: false, hovered: _hoveredTag == "retry", accent: DarkPalette.DangerRed, dpi, isDanger: true);

            y += iconS + DarkPalette.Sf(16f, dpi);
            var errBox = new RectangleF(padX, y, contentW, DarkPalette.Sf(110f, dpi));
            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var bd = new Pen(DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, errBox, DarkPalette.Sf(8f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, errBox, DarkPalette.Sf(8f, dpi));
            }
            using var errFont = DarkPalette.CreateMonoPixelFont(10.0f, dpi, FontStyle.Regular);
            using var errBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString(r.ErrorMessage ?? "未知错误", errFont, errBrush, RectangleF.Inflate(errBox, -DarkPalette.Sf(12f, dpi), -DarkPalette.Sf(10f, dpi)));
        }

        private void PaintSucceededState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            CodexProbeResult r = _report!;
            Color verdictCol = ResolveHealthColor(r.Verdict, isProbing: false);
            bool isStale = !_isReplay && (DateTimeOffset.Now - r.ProbedAt).TotalMinutes > CodexModelHealthView.ActiveProbeFreshMinutes;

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
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 1. 顶部无框光晕摘要头：左（36px 语义图标块 + 主结论 + 副元信息） | 右（Hero 得分 / 返回最新）
            float iconS = DarkPalette.Sf(36f, dpi);
            var iconRect = new RectangleF(padX, y + DarkPalette.Sf(2f, dpi), iconS, iconS);
            using (var ibg = new SolidBrush(DarkPalette.WithAlpha(verdictCol, DarkPalette.Current.IsLight ? 32 : 42)))
            using (var ibd = new Pen(DarkPalette.WithAlpha(verdictCol, 155), 1.1f))
            {
                DarkPalette.FillRoundedRect(g, ibg, iconRect, DarkPalette.Sf(10f, dpi));
                DarkPalette.DrawRoundedRect(g, ibd, iconRect, DarkPalette.Sf(10f, dpi));
            }

            using (var vPen = new Pen(verdictCol, Math.Max(2.0f, DarkPalette.Sf(2.2f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                float cx = iconRect.X + iconRect.Width * 0.5f;
                float cy = iconRect.Y + iconRect.Height * 0.5f;
                if (r.Verdict == CodexHealthLevel.Healthy)
                {
                    PointF[] chk =
                    [
                        new(cx - iconS * 0.22f, cy + iconS * 0.02f),
                        new(cx - iconS * 0.04f, cy + iconS * 0.19f),
                        new(cx + iconS * 0.24f, cy - iconS * 0.16f)
                    ];
                    g.DrawLines(vPen, chk);
                }
                else if (r.Verdict == CodexHealthLevel.Degraded)
                {
                    float d = iconS * 0.19f;
                    g.DrawLine(vPen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(vPen, cx + d, cy - d, cx - d, cy + d);
                }
                else
                {
                    g.DrawLine(vPen, cx, cy - iconS * 0.21f, cx, cy + iconS * 0.06f);
                    float dotR = DarkPalette.Sf(2.4f, dpi);
                    using var db = new SolidBrush(verdictCol);
                    g.FillEllipse(db, cx - dotR * 0.5f, cy + iconS * 0.16f - dotR * 0.5f, dotR, dotR);
                }
            }

            // 右上角 Hero 得分（或回放返回按钮）
            float rightReserve = DarkPalette.Sf(78f, dpi);
            if (_isReplay)
            {
                using var btnFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Bold);
                float rw = MeasureNoWrapWidth(g, "返回最新", btnFont) + DarkPalette.Sf(18f, dpi);
                _returnLatestRect = new RectangleF(padX + contentW - rw, y + DarkPalette.Sf(6f, dpi), rw, DarkPalette.Sf(24f, dpi));
                PaintSoftPillButton(g, _returnLatestRect, "返回最新", btnFont, active: true, hovered: _hoveredTag == "return", accent: DarkPalette.PillActiveText, dpi);
                rightReserve = rw + DarkPalette.Sf(12f, dpi);
            }
            else
            {
                using var heroScoreFont = DarkPalette.CreateUiPixelFont(20.5f, dpi, FontStyle.Bold);
                using var heroSubFont = DarkPalette.CreateUiPixelFont(9.2f, dpi, FontStyle.Regular);
                using var scBrush = new SolidBrush(r.PassedChecks == r.TotalChecks ? DarkPalette.CacheHigh : verdictCol);
                using var subB = new SolidBrush(DarkPalette.TextMuted);
                g.DrawString($"{r.PassedChecks}/{r.TotalChecks}", heroScoreFont, scBrush, new RectangleF(padX + contentW - rightReserve, y - DarkPalette.Sf(2f, dpi), rightReserve, DarkPalette.Sf(25f, dpi)), sfR);
                g.DrawString(r.PassedChecks == r.TotalChecks ? "逻辑全通过" : "存在失误", heroSubFont, subB, new RectangleF(padX + contentW - rightReserve, y + DarkPalette.Sf(23f, dpi), rightReserve, DarkPalette.Sf(14f, dpi)), sfR);
            }

            // 结论标题 + 副信息
            float tx = iconRect.Right + DarkPalette.Sf(12f, dpi);
            float titleAvailW = Math.Max(80f, contentW - iconS - rightReserve - DarkPalette.Sf(18f, dpi));
            string titlePrefix = _isReplay ? "历史回放 · " : string.Empty;
            using var hlFont = DarkPalette.CreateUiPixelFont(13.4f, dpi, FontStyle.Bold);
            using var hlBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString(titlePrefix + r.Headline, hlFont, hlBrush, new RectangleF(tx, y, titleAvailW, DarkPalette.Sf(21f, dpi)), sfL);

            string staleHint = isStale ? " · 距今较久，可点击上方复测" : string.Empty;
            string effortDiff = !string.Equals(r.ConfiguredEffort, _selectedEffort, StringComparison.OrdinalIgnoreCase) && !_isReplay
                ? $"（记录为 {r.ConfiguredEffort} 档）"
                : string.Empty;
            string meta = $"{r.RequestedModel} · {r.ConfiguredEffort} 档{effortDiff} · {r.ProbedAt.ToLocalTime():MM-dd HH:mm:ss} · {r.ChannelLabel}{staleHint}";
            using var metaFont = DarkPalette.CreateUiPixelFont(9.7f, dpi, FontStyle.Regular);
            using var metaBrush = new SolidBrush(isStale ? DarkPalette.WarningAmber : DarkPalette.TextSecondary);
            g.DrawString(meta, metaFont, metaBrush, new RectangleF(tx, y + DarkPalette.Sf(22f, dpi), titleAvailW, DarkPalette.Sf(16f, dpi)), sfL);

            y += iconS + DarkPalette.Sf(18f, dpi);

            // 2. 横向 4 列无框 KPI 指标带（极细横竖分隔线 + 大号清晰 UI 粗体数值，彻底告别框套框和小数点发糊！）
            using (var linePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(linePen, padX, y, padX + contentW, y);
            }

            double thinkPct = r.OutputTokens > 0 ? Math.Clamp((double)r.ReasoningTokens / r.OutputTokens * 100.0, 0.0, 100.0) : 0.0;
            string thinkSub = r.ReasoningReported == false ? "未报告" : r.UsedBaselineComparison && r.ReasoningRatioVsBaseline.HasValue
                ? $"基线 {r.ReasoningRatioVsBaseline.Value * 100.0:0}%"
                : (r.OutputTokens > 0 ? $"占总输出 {thinkPct:0}%" : "无输出");

            string elapsedVal = (r.ElapsedMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            string elapsedSub = _isExactBaseline && _baseline is { ReferenceElapsedMs: >= 500 } eb
                ? $"基线 {FormatElapsedSeconds(eb.ReferenceElapsedMs)}"
                : $"总输出 {r.OutputTokens} tok";

            long uncachedIn = Math.Max(0, r.InputTokens - r.CachedInputTokens);
            string cacheVal = FormatCompactTokens(r.CachedInputTokens);
            string cacheSub = $"新入 {FormatCompactTokens(uncachedIn)} tok";

            long officialWin = _selectedModel?.ContextWindowTokens ?? 0;
            long observedWin = r.ObservedContextWindow > 0 ? r.ObservedContextWindow : (_healthView?.Passive?.LatestContextWindow ?? 0);
            string winVal = officialWin > 0 ? FormatWindowK(officialWin) : FormatWindowK(observedWin);
            string winSub = observedWin > 0 ? $"日志实测 {FormatWindowK(observedWin)}" : "官方标称窗口";

            (string Label, string Num, string Unit, string Sub, Color Col)[] kpis =
            [
                ("思考输出", r.ReasoningReported == false ? "--" : r.ReasoningTokens.ToString("N0", CultureInfo.InvariantCulture), " tok", thinkSub, r.ReasoningTokens > 0 ? DarkPalette.AccentThink : verdictCol),
                ("往返耗时", elapsedVal, " s", elapsedSub, DarkPalette.TextPrimary),
                ("命中缓存", cacheVal, r.CachedInputTokens > 0 ? "" : " tok", cacheSub, r.CachedInputTokens > 0 ? DarkPalette.CacheHigh : DarkPalette.TextSecondary),
                ("上下文窗口", winVal, "", winSub, DarkPalette.PillActiveText)
            ];

            bool twoByTwo = Width < DarkPalette.S(480f, dpi);
            int cols = twoByTwo ? 2 : 4;
            float cellW = contentW / cols;
            float cellH = DarkPalette.Sf(60f, dpi);

            using var klFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var kvFont = DarkPalette.CreateUiPixelFont(17.5f, dpi, FontStyle.Bold);
            using var kuFont = DarkPalette.CreateUiPixelFont(10.2f, dpi, FontStyle.Bold);
            using var ksFont = DarkPalette.CreateUiPixelFont(9.3f, dpi, FontStyle.Regular);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);

            for (int i = 0; i < kpis.Length; i++)
            {
                int row = i / cols;
                int col = i % cols;
                float cx = padX + col * cellW;
                float cy = y + row * cellH;
                float innerPad = col > 0 ? DarkPalette.Sf(14f, dpi) : 0f;

                if (col > 0)
                {
                    using var vPen = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(vPen, cx, cy + DarkPalette.Sf(12f, dpi), cx, cy + cellH - DarkPalette.Sf(10f, dpi));
                }

                float tx2 = cx + innerPad;
                float tw2 = Math.Max(30f, cellW - innerPad - DarkPalette.Sf(6f, dpi));
                g.DrawString(kpis[i].Label, klFont, mutBrush, new RectangleF(tx2, cy + DarkPalette.Sf(7f, dpi), tw2, DarkPalette.Sf(14f, dpi)), sfL);

                float numW = MeasureNoWrapWidth(g, kpis[i].Num, kvFont);
                using (var vb = new SolidBrush(kpis[i].Col))
                {
                    g.DrawString(kpis[i].Num, kvFont, vb, new RectangleF(tx2, cy + DarkPalette.Sf(20f, dpi), Math.Min(tw2, numW + 4f), DarkPalette.Sf(22f, dpi)), sfL);
                }
                if (!string.IsNullOrEmpty(kpis[i].Unit) && numW + DarkPalette.Sf(16f, dpi) <= tw2)
                {
                    g.DrawString(kpis[i].Unit, kuFont, secBrush, new RectangleF(tx2 + numW + DarkPalette.Sf(1f, dpi), cy + DarkPalette.Sf(25f, dpi), tw2 - numW, DarkPalette.Sf(16f, dpi)), sfL);
                }

                g.DrawString(kpis[i].Sub, ksFont, secBrush, new RectangleF(tx2, cy + DarkPalette.Sf(43f, dpi), tw2, DarkPalette.Sf(14f, dpi)), sfL);
            }

            int kpiRows = twoByTwo ? 2 : 1;
            y += kpiRows * cellH + DarkPalette.Sf(4f, dpi);

            using (var linePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(linePen, padX, y, padX + contentW, y);
            }
            y += DarkPalette.Sf(12f, dpi);

            // 3. 三合一动态逻辑探针判分明细（无嵌套方框，采用柔和斑马条 + 严格分字体等宽胶囊对比！）
            using var secHeaderFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);
            g.DrawString("三合一防背题逻辑明细", secHeaderFont, secBrush, new RectangleF(padX, y, contentW, DarkPalette.Sf(16f, dpi)), sfL);
            y += DarkPalette.Sf(21f, dpi);

            float rowH = DarkPalette.Sf(30f, dpi);
            using var nameFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular);
            using var lblSmall = DarkPalette.CreateUiPixelFont(9.4f, dpi, FontStyle.Regular);
            using var codePillFont = DarkPalette.CreateMonoPixelFont(9.8f, dpi, FontStyle.Bold);

            // 预计算三行统一胶囊列宽，使「期望 / 实返」排成笔直整齐的两条垂直列
            float uniformActW = DarkPalette.Sf(54f, dpi);
            float uniformExpW = DarkPalette.Sf(54f, dpi);
            foreach (var item in r.Cases)
            {
                uniformActW = Math.Max(uniformActW, MeasureNoWrapWidth(g, item.Actual, codePillFont) + DarkPalette.Sf(14f, dpi));
                uniformExpW = Math.Max(uniformExpW, MeasureNoWrapWidth(g, item.Expected, codePillFont) + DarkPalette.Sf(14f, dpi));
            }
            float maxPillW = Math.Max(DarkPalette.Sf(54f, dpi), contentW * 0.22f);
            uniformActW = Math.Min(uniformActW, maxPillW);
            uniformExpW = Math.Min(uniformExpW, maxPillW);

            for (int i = 0; i < r.Cases.Count; i++)
            {
                var c = r.Cases[i];
                var rowRect = new RectangleF(padX, y, contentW, rowH);
                if (i % 2 == 0)
                {
                    using var altBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleBg, DarkPalette.Current.IsLight ? 210 : 165));
                    DarkPalette.FillRoundedRect(g, altBg, rowRect, DarkPalette.Sf(6f, dpi));
                }

                Color cCol = c.Passed ? DarkPalette.CacheHigh : DarkPalette.DangerRed;
                float markS = DarkPalette.Sf(16f, dpi);
                var markRect = new RectangleF(rowRect.X + DarkPalette.Sf(8f, dpi), rowRect.Y + (rowH - markS) * 0.5f, markS, markS);
                using (var mbg = new SolidBrush(DarkPalette.WithAlpha(cCol, DarkPalette.Current.IsLight ? 28 : 40)))
                using (var mfg = new SolidBrush(cCol))
                using (var mf = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold))
                {
                    g.FillEllipse(mbg, markRect);
                    g.DrawString(c.Passed ? "✓" : "×", mf, mfg, markRect, sfC);
                }

                // 题目编号小圆角标 + 中文题名（纯 UI 字体，绝不混等宽）
                float codeX = markRect.Right + DarkPalette.Sf(8f, dpi);
                using (var nb = new SolidBrush(DarkPalette.TextPrimary))
                {
                    g.DrawString($"题 {c.Code}  {c.Name}", nameFont, nb, new RectangleF(codeX, rowRect.Y, rowRect.Width * 0.44f, rowH), sfL);
                }

                // 右侧 Diff 式胶囊：期望 [79]  实返 [79]（统一列宽 + 严格拆分中英字体）
                float pillH = DarkPalette.Sf(19f, dpi);
                float pillY = rowRect.Y + (rowH - pillH) * 0.5f;
                float rx = rowRect.Right - DarkPalette.Sf(8f, dpi);

                var actRect = new RectangleF(rx - uniformActW, pillY, uniformActW, pillH);
                using (var bg = new SolidBrush(DarkPalette.WithAlpha(cCol, DarkPalette.Current.IsLight ? 24 : 34)))
                using (var bd = new Pen(DarkPalette.WithAlpha(cCol, 115), 0.9f))
                using (var fg = new SolidBrush(DarkPalette.Current.IsLight ? DarkPalette.Blend(Color.Black, cCol, 0.22f) : cCol))
                {
                    DarkPalette.FillRoundedRect(g, bg, actRect, DarkPalette.Sf(4.5f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, actRect, DarkPalette.Sf(4.5f, dpi));
                    g.DrawString(c.Actual, codePillFont, fg, actRect, sfC);
                }
                rx = actRect.Left - DarkPalette.Sf(6f, dpi);

                float actLblW = MeasureNoWrapWidth(g, "实返", lblSmall);
                g.DrawString("实返", lblSmall, mutBrush, new RectangleF(rx - actLblW, rowRect.Y, actLblW + 2f, rowH), sfL);
                rx -= actLblW + DarkPalette.Sf(14f, dpi);

                var expRect = new RectangleF(rx - uniformExpW, pillY, uniformExpW, pillH);
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 0.9f))
                using (var fg = new SolidBrush(DarkPalette.TextPrimary))
                {
                    DarkPalette.FillRoundedRect(g, bg, expRect, DarkPalette.Sf(4.5f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, expRect, DarkPalette.Sf(4.5f, dpi));
                    g.DrawString(c.Expected, codePillFont, fg, expRect, sfC);
                }
                rx = expRect.Left - DarkPalette.Sf(6f, dpi);

                float expLblW = MeasureNoWrapWidth(g, "期望", lblSmall);
                g.DrawString("期望", lblSmall, mutBrush, new RectangleF(rx - expLblW, rowRect.Y, expLblW + 2f, rowH), sfL);

                y += rowH + DarkPalette.Sf(3f, dpi);
            }

            // 4. 底脚可折叠原始返回预览
            y += DarkPalette.Sf(8f, dpi);
            string toggleText = _rawExpanded ? "▾ 收起原始返回与诊断详情" : "▸ 查看原始返回预览与诊断详情";
            float toggleH = DarkPalette.Sf(22f, dpi);
            _rawToggleRect = new RectangleF(padX, y, Math.Min(contentW, MeasureNoWrapWidth(g, toggleText, secHeaderFont) + DarkPalette.Sf(12f, dpi)), toggleH);
            using (var tb = new SolidBrush(_hoveredTag == "raw" ? DarkPalette.PillActiveText : DarkPalette.TextMuted))
            {
                g.DrawString(toggleText, secHeaderFont, tb, _rawToggleRect, sfL);
            }

            if (_rawExpanded)
            {
                y += toggleH + DarkPalette.Sf(6f, dpi);
                var rawRect = new RectangleF(padX, y, contentW, DarkPalette.Sf(62f, dpi));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, rawRect, DarkPalette.Sf(7f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, rawRect, DarkPalette.Sf(7f, dpi));
                }

                string rawBody = $"详情：{r.DetailSummary}\n原始输出：{(string.IsNullOrWhiteSpace(r.RawReplyPreview) ? "(空)" : r.RawReplyPreview)}";
                using var rf = DarkPalette.CreateMonoPixelFont(9.4f, dpi, FontStyle.Regular);
                using var rb = new SolidBrush(DarkPalette.TextSecondary);
                g.DrawString(rawBody, rf, rb, RectangleF.Inflate(rawRect, -DarkPalette.Sf(10f, dpi), -DarkPalette.Sf(7f, dpi)));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = string.Empty;
            if (!_returnLatestRect.IsEmpty && _returnLatestRect.Contains(e.Location)) tag = "return";
            else if (!_retryRect.IsEmpty && _retryRect.Contains(e.Location)) tag = "retry";
            else if (!_rawToggleRect.IsEmpty && _rawToggleRect.Contains(e.Location)) tag = "raw";

            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = string.IsNullOrEmpty(tag) ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!string.IsNullOrEmpty(_hoveredTag))
            {
                _hoveredTag = string.Empty;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_returnLatestRect.IsEmpty && _returnLatestRect.Contains(e.Location)) ReturnToLatestRequested?.Invoke();
            else if (!_retryRect.IsEmpty && _retryRect.Contains(e.Location)) RetryProbeRequested?.Invoke();
            else if (!_rawToggleRect.IsEmpty && _rawToggleRect.Contains(e.Location))
            {
                _rawExpanded = !_rawExpanded;
                PreferredHeightChanged?.Invoke();
                Invalidate();
            }
        }
    }

    // ==================== 区块 3B：0 Token 被动雷达 & 个人满血基线（四宫格饱满卡片） ====================

    private sealed class PassiveAndBaselineCard : Control
    {
        private readonly ThemedToolTip _toolTip;
        private CodexCatalogModel? _selectedModel;
        private string _selectedEffort = "medium";
        private CodexModelHealthView? _healthView;
        private CodexFullBloodBaseline? _baseline;
        private bool _isExactBaseline;

        private RectangleF _lockBtnRect = RectangleF.Empty;
        private RectangleF _clearBtnRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;

        public event Action? SetBaselineRequested;
        public event Action? ClearBaselineRequested;

        public PassiveAndBaselineCard(ThemedToolTip sharedToolTip)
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

        public void UpdateState(
            CodexCatalogModel? selectedModel,
            string selectedEffort,
            CodexModelHealthView? healthView,
            CodexFullBloodBaseline? baseline,
            bool isExactBaseline)
        {
            _selectedModel = selectedModel;
            _selectedEffort = selectedEffort;
            _healthView = healthView;
            _baseline = baseline;
            _isExactBaseline = isExactBaseline;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            float shadowPad = DarkPalette.Current.IsLight ? 3f : 0f;
            return DarkPalette.S(348f + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _lockBtnRect = RectangleF.Empty;
            _clearBtnRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            float padX = DarkPalette.Sf(18f, dpi);
            float contentW = Math.Max(140f, Width - padX * 2f);
            float y = DarkPalette.Sf(16f, dpi);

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
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // ========== 上半区：0 Token 被动日志雷达 ==========
            using var titleFont = DarkPalette.CreateUiPixelFont(12.2f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("0 Token 被动日志雷达", titleFont, titleBrush, new RectangleF(padX, y, contentW * 0.72f, DarkPalette.Sf(20f, dpi)), sfL);

            CodexPassiveHealthSummary? passive = _healthView?.Passive;
            CodexHealthLevel pLevel = passive?.Level ?? CodexHealthLevel.Unknown;
            Color pCol = ResolveHealthColor(pLevel, isProbing: false);
            string pBadge = passive?.ShortStatus ?? "无近期日志";
            using var badgeFont = DarkPalette.CreateUiPixelFont(9.2f, dpi, FontStyle.Bold);
            float pbW = MeasureNoWrapWidth(g, pBadge, badgeFont) + DarkPalette.Sf(16f, dpi);
            float pbH = DarkPalette.Sf(19f, dpi);
            var pbRect = new RectangleF(Width - padX - pbW, y + DarkPalette.Sf(0.5f, dpi), pbW, pbH);
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(pCol, DarkPalette.Current.IsLight ? 28 : 36)))
            using (var bd = new Pen(DarkPalette.WithAlpha(pCol, 120), 0.9f))
            using (var fg = new SolidBrush(DarkPalette.Current.IsLight ? DarkPalette.Blend(Color.Black, pCol, 0.22f) : pCol))
            {
                DarkPalette.FillRoundedRect(g, bg, pbRect, pbH * 0.5f);
                DarkPalette.DrawRoundedRect(g, bd, pbRect, pbH * 0.5f);
                g.DrawString(pBadge, badgeFont, fg, pbRect, sfC);
            }

            y += DarkPalette.Sf(28f, dpi);

            using var lblFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Regular);
            using var valBold = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Bold);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);

            if (passive is null || (passive.RecentSampleCount == 0 && passive.LatestContextWindow == 0 && passive.HistoricalReasoningShare <= 0.001))
            {
                var emptyRect = new RectangleF(padX, y, contentW, DarkPalette.Sf(84f, dpi));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.BorderSubtle, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, emptyRect, DarkPalette.Sf(8f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, emptyRect, DarkPalette.Sf(8f, dpi));
                }

                using var sfWrap = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("本机近期暂无该模型的 Codex 对话日志\n可直接点击上方「开始体检」发起主动验真", lblFont, mutBrush, emptyRect, sfWrap);
                y = emptyRect.Bottom + DarkPalette.Sf(14f, dpi);
            }
            else
            {
                // 大号思考占比对照行（全 UI 字体统一基线，零中英打架！）
                string shareTitle = passive.RecentSampleCount > 0
                    ? $"近 {passive.RecentSampleCount} 轮思考占比"
                    : "历史平均思考占比";
                double displayShare = passive.RecentSampleCount > 0 ? passive.RecentReasoningShare : passive.HistoricalReasoningShare;
                string pctStr = (displayShare * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";

                using var heroPctFont = DarkPalette.CreateUiPixelFont(16.0f, dpi, FontStyle.Bold);
                g.DrawString(shareTitle, lblFont, secBrush, new RectangleF(padX, y + DarkPalette.Sf(4f, dpi), contentW * 0.48f, DarkPalette.Sf(17f, dpi)), sfL);

                float rx = Width - padX;
                if (passive.HistoricalReasoningShare > 0.01)
                {
                    string baseStr = $"基准 {(passive.HistoricalReasoningShare * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";
                    float bw = MeasureNoWrapWidth(g, baseStr, lblFont);
                    g.DrawString(baseStr, lblFont, mutBrush, new RectangleF(rx - bw, y + DarkPalette.Sf(5f, dpi), bw + 2f, DarkPalette.Sf(16f, dpi)), sfL);
                    rx -= bw + DarkPalette.Sf(10f, dpi);
                }

                float pw = MeasureNoWrapWidth(g, pctStr, heroPctFont);
                using (var pb = new SolidBrush(pLevel == CodexHealthLevel.Suspected ? DarkPalette.WarningAmber : DarkPalette.AccentThink))
                {
                    g.DrawString(pctStr, heroPctFont, pb, new RectangleF(rx - pw, y, pw + 2f, DarkPalette.Sf(22f, dpi)), sfL);
                }

                y += DarkPalette.Sf(26f, dpi);

                // 精致 8px 渐变进度条 + 高对比度基准刻度游标
                float barH = DarkPalette.Sf(8f, dpi);
                var track = new RectangleF(padX, y, contentW, barH);
                using (var tb = new SolidBrush(DarkPalette.TrackBg))
                {
                    DarkPalette.FillRoundedRect(g, tb, track, barH * 0.5f);
                }

                float fillW = Math.Clamp((float)displayShare, 0f, 1f) * contentW;
                if (fillW > 2f)
                {
                    Color fc = pLevel == CodexHealthLevel.Suspected ? DarkPalette.WarningAmber : DarkPalette.AccentThink;
                    Color fc2 = pLevel == CodexHealthLevel.Suspected ? DarkPalette.DangerRed : DarkPalette.CyanAccent;
                    var fRect = new RectangleF(track.X, track.Y, Math.Max(barH, fillW), barH);
                    using var fg = new LinearGradientBrush(fRect, fc, fc2, LinearGradientMode.Horizontal);
                    DarkPalette.FillRoundedRect(g, fg, fRect, barH * 0.5f);
                }

                if (passive.HistoricalReasoningShare > 0.02)
                {
                    float markX = track.X + Math.Clamp((float)passive.HistoricalReasoningShare, 0f, 1f) * contentW;
                    Color tickCol = DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White;
                    using var mp = new Pen(tickCol, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(mp, markX, track.Y - DarkPalette.Sf(3f, dpi), markX, track.Bottom + DarkPalette.Sf(3f, dpi));
                }

                y += barH + DarkPalette.Sf(14f, dpi);

                // 两行统一字体规范的键值对（彻底终结 476K / 标称 500K 字号跳动！）
                long officialWin = _selectedModel?.ContextWindowTokens ?? 0;
                g.DrawString("日志观测窗口", lblFont, secBrush, new RectangleF(padX, y, contentW * 0.42f, DarkPalette.Sf(17f, dpi)), sfL);
                float wrx = Width - padX;
                if (officialWin > 0)
                {
                    string offStr = $" / 标称 {FormatWindowK(officialWin)}";
                    float ow = MeasureNoWrapWidth(g, offStr, lblFont);
                    g.DrawString(offStr, lblFont, mutBrush, new RectangleF(wrx - ow, y, ow + 2f, DarkPalette.Sf(17f, dpi)), sfL);
                    wrx -= ow;
                }
                string obsStr = passive.LatestContextWindow > 0 ? FormatWindowK(passive.LatestContextWindow) : "--";
                float obw = MeasureNoWrapWidth(g, obsStr, valBold);
                g.DrawString(obsStr, valBold, priBrush, new RectangleF(wrx - obw, y, obw + 2f, DarkPalette.Sf(17f, dpi)), sfL);

                y += DarkPalette.Sf(22f, dpi);

                g.DrawString("异常波动计数", lblFont, secBrush, new RectangleF(padX, y, contentW * 0.40f, DarkPalette.Sf(17f, dpi)), sfL);
                string anomalySummary = $"低思考 {passive.ConsecutiveLowReasoningTurns} 轮 · 缓存断崖 {passive.CacheCliffCount} 次";
                using (var ab = new SolidBrush(passive.ConsecutiveLowReasoningTurns >= 3 || passive.CacheCliffCount >= 2 ? DarkPalette.WarningAmber : DarkPalette.TextSecondary))
                {
                    g.DrawString(anomalySummary, lblFont, ab, new RectangleF(padX + contentW * 0.36f, y, contentW * 0.64f, DarkPalette.Sf(17f, dpi)), sfR);
                }

                y += DarkPalette.Sf(26f, dpi);
            }

            // ========== 下半区：精致内嵌「个人满血基线」四宫格卡片（消除底部空洞感） ==========
            float boxBottom = Height - shadowPad - DarkPalette.Sf(14f, dpi);
            float boxH = Math.Max(DarkPalette.Sf(152f, dpi), boxBottom - y);
            var baseBox = new RectangleF(padX, y, contentW, boxH);
            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var bd = new Pen(_isExactBaseline ? DarkPalette.WithAlpha(DarkPalette.CacheHigh, 115) : DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, baseBox, DarkPalette.Sf(10f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, baseBox, DarkPalette.Sf(10f, dpi));
            }

            float bx = baseBox.X + DarkPalette.Sf(13f, dpi);
            float bwInner = baseBox.Width - DarkPalette.Sf(26f, dpi);
            float by = baseBox.Y + DarkPalette.Sf(11f, dpi);

            // 基线头部：盾牌图标 + 标题 + 档位小标
            float shS = DarkPalette.Sf(13f, dpi);
            DrawShieldIcon(g, new RectangleF(bx, by + DarkPalette.Sf(2.5f, dpi), shS, shS), _isExactBaseline ? DarkPalette.CacheHigh : DarkPalette.TextMuted, dpi);
            using var subTitleFont = DarkPalette.CreateUiPixelFont(11.0f, dpi, FontStyle.Bold);
            g.DrawString("个人满血基线", subTitleFont, priBrush, new RectangleF(bx + shS + DarkPalette.Sf(7f, dpi), by, bwInner * 0.6f, DarkPalette.Sf(18f, dpi)), sfL);

            string effTag = $"{_selectedEffort} 档";
            using var efFont = DarkPalette.CreateUiPixelFont(9.0f, dpi, FontStyle.Bold);
            float efW = MeasureNoWrapWidth(g, effTag, efFont) + DarkPalette.Sf(12f, dpi);
            var efRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - efW, by + DarkPalette.Sf(1f, dpi), efW, DarkPalette.Sf(16.5f, dpi));
            using (var ebg = new SolidBrush(DarkPalette.PillActiveBg))
            using (var efg = new SolidBrush(DarkPalette.PillActiveText))
            {
                DarkPalette.FillRoundedRect(g, ebg, efRect, DarkPalette.Sf(4f, dpi));
                g.DrawString(effTag, efFont, efg, efRect, sfC);
            }

            by += DarkPalette.Sf(24f, dpi);

            // 2×2 基线参数微网格（无论是否已锁，都有整齐充实的 4 项结构）
            string bThink = _isExactBaseline && _baseline is { ReferenceProbeReasoningTokens: > 0 } ? $"{_baseline.ReferenceProbeReasoningTokens} tok" : "--";
            string bShare = _isExactBaseline && _baseline is { ReferencePassiveReasoningShare: > 0.01 } ? $"{_baseline.ReferencePassiveReasoningShare * 100.0:0.0}%" : "--";
            string bWin = _baseline is { ContextWindowTokens: > 0 } ? FormatWindowK(_baseline.ContextWindowTokens) : "--";
            string bTime = _isExactBaseline && _baseline is { ReferenceElapsedMs: > 0 } ? FormatElapsedSeconds(_baseline.ReferenceElapsedMs) : "--";

            (string L, string V, Color C)[] cells =
            [
                ("探针思考", bThink, _isExactBaseline ? DarkPalette.AccentThink : DarkPalette.TextMuted),
                ("日志占比", bShare, _isExactBaseline ? DarkPalette.TextPrimary : DarkPalette.TextMuted),
                (_isExactBaseline ? "锁定窗口" : "跨档窗口", bWin, _baseline is { ContextWindowTokens: > 0 } ? DarkPalette.PillActiveText : DarkPalette.TextMuted),
                ("参考耗时", bTime, _isExactBaseline ? DarkPalette.TextPrimary : DarkPalette.TextMuted)
            ];

            float colW2 = bwInner * 0.5f;
            float rowH2 = DarkPalette.Sf(34f, dpi);
            using var clFont = DarkPalette.CreateUiPixelFont(9.1f, dpi, FontStyle.Regular);
            using var cvFont = DarkPalette.CreateUiPixelFont(12.2f, dpi, FontStyle.Bold);

            for (int i = 0; i < cells.Length; i++)
            {
                int rr = i / 2;
                int cc = i % 2;
                float cx = bx + cc * colW2;
                float cy = by + rr * rowH2;
                g.DrawString(cells[i].L, clFont, mutBrush, new RectangleF(cx, cy, colW2 - 6f, DarkPalette.Sf(14f, dpi)), sfL);
                using var vb = new SolidBrush(cells[i].C);
                g.DrawString(cells[i].V, cvFont, vb, new RectangleF(cx, cy + DarkPalette.Sf(14f, dpi), colW2 - 6f, DarkPalette.Sf(18f, dpi)), sfL);
            }

            // 底部说明 + 操作按钮
            using var btnFont = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Bold);
            float btnH = DarkPalette.Sf(26f, dpi);
            float btnY = baseBox.Bottom - DarkPalette.Sf(11f, dpi) - btnH;

            string statusFootnote = _isExactBaseline && _baseline is not null
                ? $"锁于 {_baseline.SavedAt.ToLocalTime():MM-dd HH:mm}"
                : "满血时锁定以便降智对照";
            using var footFont = DarkPalette.CreateUiPixelFont(9.0f, dpi, FontStyle.Regular);

            if (_isExactBaseline)
            {
                float clearW = DarkPalette.Sf(54f, dpi);
                float lockW = MeasureNoWrapWidth(g, "更新基线", btnFont) + DarkPalette.Sf(24f, dpi);
                _clearBtnRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - clearW, btnY, clearW, btnH);
                _lockBtnRect = new RectangleF(_clearBtnRect.Left - DarkPalette.Sf(6f, dpi) - lockW, btnY, lockW, btnH);
                g.DrawString(statusFootnote, footFont, mutBrush, new RectangleF(bx, btnY, Math.Max(40f, _lockBtnRect.Left - bx - DarkPalette.Sf(6f, dpi)), btnH), sfL);
                PaintSoftPillButton(g, _lockBtnRect, "更新基线", btnFont, active: false, hovered: _hoveredTag == "lock", accent: DarkPalette.CacheHigh, dpi, showCheckDot: true);
                PaintSoftPillButton(g, _clearBtnRect, "清除", btnFont, active: false, hovered: _hoveredTag == "clear", accent: DarkPalette.DangerRed, dpi, isDanger: true);
            }
            else
            {
                float lockW = MeasureNoWrapWidth(g, "锁定为满血基线", btnFont) + DarkPalette.Sf(22f, dpi);
                _lockBtnRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - lockW, btnY, lockW, btnH);
                g.DrawString(statusFootnote, footFont, mutBrush, new RectangleF(bx, btnY, Math.Max(40f, _lockBtnRect.Left - bx - DarkPalette.Sf(6f, dpi)), btnH), sfL);
                PaintSoftPillButton(g, _lockBtnRect, "锁定为满血基线", btnFont, active: true, hovered: _hoveredTag == "lock", accent: DarkPalette.PillActiveText, dpi);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = string.Empty;
            if (!_lockBtnRect.IsEmpty && _lockBtnRect.Contains(e.Location)) tag = "lock";
            else if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location)) tag = "clear";

            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = string.IsNullOrEmpty(tag) ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!string.IsNullOrEmpty(_hoveredTag))
            {
                _hoveredTag = string.Empty;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_lockBtnRect.IsEmpty && _lockBtnRect.Contains(e.Location)) SetBaselineRequested?.Invoke();
            else if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location)) ClearBaselineRequested?.Invoke();
        }
    }

    // ==================== 区块 4：跨模型横向对比记录表（对标 ModelBreakdownCard 级质感） ====================

    private sealed class ProbeHistoryTableCard : Control
    {
        private const float HeaderHLogical = 50f;
        private const float ColHeadHLogical = 32f;
        private const float RowHLogical = 44f;
        private const float EmptyHLogical = 76f;
        private const float BottomPadLogical = 10f;

        private readonly ThemedToolTip _toolTip;
        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private string _currentModelSlug = string.Empty;
        private CodexProbeResult? _activeRecord;
        private bool _onlyCurrentModel;
        private List<CodexProbeResult> _visibleRows = [];

        private RectangleF _filterTrackRect = RectangleF.Empty;
        private readonly List<(string Key, string Label, RectangleF Rect)> _filterSegments = [];
        private RectangleF _clearBtnRect = RectangleF.Empty;
        private readonly List<(CodexProbeResult Row, RectangleF RowRect, RectangleF RetestRect)> _rowHits = [];

        private int _hoveredRow = -1;
        private string _hoveredBtn = string.Empty;

        public event Action? PreferredHeightChanged;
        public event Action<CodexProbeResult>? RecordSelected;
        public event Action<string, string>? RetestRequested;
        public event Action? ClearHistoryRequested;

        public ProbeHistoryTableCard(ThemedToolTip sharedToolTip)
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

        public void ApplyTheme() => Invalidate();

        public void UpdateState(CodexHealthStateSnapshot state, string currentModelSlug, CodexProbeResult? activeRecord)
        {
            _state = state;
            _currentModelSlug = currentModelSlug;
            _activeRecord = activeRecord;
            RebuildVisible();
            Invalidate();
        }

        private void RebuildVisible()
        {
            if (!_onlyCurrentModel || string.IsNullOrWhiteSpace(_currentModelSlug))
            {
                _visibleRows = _state.Probes.ToList();
                return;
            }

            string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, _currentModelSlug);
            _visibleRows = _state.Probes
                .Where(p => string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, p.RequestedModel), norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            float bodyH = _visibleRows.Count == 0
                ? DarkPalette.Sf(EmptyHLogical, dpi)
                : _visibleRows.Count * DarkPalette.Sf(RowHLogical, dpi);
            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            float total = DarkPalette.Sf(HeaderHLogical + ColHeadHLogical + BottomPadLogical, dpi) + bodyH + shadowPad;
            return (int)Math.Ceiling(total);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _rowHits.Clear();
            _filterSegments.Clear();
            _filterTrackRect = RectangleF.Empty;
            _clearBtnRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            float padX = DarkPalette.Sf(18f, dpi);
            float headH = DarkPalette.Sf(HeaderHLogical, dpi);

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
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 顶栏标题 + 条数微胶囊 + 一体式对比筛选轨道槽 + 清空
            using var titleFont = DarkPalette.CreateUiPixelFont(12.6f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            const string title = "近期实测与跨模型横向对比";
            float titleW = MeasureNoWrapWidth(g, title, titleFont);
            g.DrawString(title, titleFont, titleBrush, new RectangleF(padX, 0f, titleW + 4f, headH), sfL);

            using var cntFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Bold);
            string cntText = $"{_visibleRows.Count} 条记录";
            float cntW = MeasureNoWrapWidth(g, cntText, cntFont) + DarkPalette.Sf(14f, dpi);
            float cntH = DarkPalette.Sf(19f, dpi);
            var cntRect = new RectangleF(padX + titleW + DarkPalette.Sf(10f, dpi), (headH - cntH) * 0.5f, cntW, cntH);
            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var fg = new SolidBrush(DarkPalette.TextSecondary))
            {
                DarkPalette.FillRoundedRect(g, bg, cntRect, cntH * 0.5f);
                g.DrawString(cntText, cntFont, fg, cntRect, sfC);
            }

            using var segReg = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Bold);
            float ctrlH = DarkPalette.Sf(26f, dpi);
            float ctrlY = (headH - ctrlH) * 0.5f;
            float rx = Width - padX;

            if (_state.Probes.Count > 0)
            {
                float clearW = DarkPalette.Sf(50f, dpi);
                _clearBtnRect = new RectangleF(rx - clearW, ctrlY, clearW, ctrlH);
                PaintSoftPillButton(g, _clearBtnRect, "清空", segBold, active: false, hovered: _hoveredBtn == "clear", accent: DarkPalette.DangerRed, dpi, isDanger: true);
                rx = _clearBtnRect.Left - DarkPalette.Sf(8f, dpi);
            }

            float outerPad = DarkPalette.Sf(3f, dpi);
            float allW = MeasureNoWrapWidth(g, "全部对比", segBold) + DarkPalette.Sf(16f, dpi);
            float curW = MeasureNoWrapWidth(g, "仅看当前", segBold) + DarkPalette.Sf(16f, dpi);
            float trackW = outerPad * 2f + allW + DarkPalette.Sf(2f, dpi) + curW;
            _filterTrackRect = new RectangleF(rx - trackW, ctrlY, trackW, ctrlH);
            float innerH = Math.Max(14f, ctrlH - outerPad * 2f);
            _filterSegments.Add(("all", "全部对比", new RectangleF(_filterTrackRect.X + outerPad, ctrlY + outerPad, allW, innerH)));
            _filterSegments.Add(("cur", "仅看当前", new RectangleF(_filterTrackRect.X + outerPad + allW + DarkPalette.Sf(2f, dpi), ctrlY + outerPad, curW, innerH)));
            PaintSegmentedTrack(g, _filterTrackRect, _filterSegments, _onlyCurrentModel ? "cur" : "all", _hoveredBtn, segReg, segBold, dpi);

            // 表头
            float colY = headH;
            float colH = DarkPalette.Sf(ColHeadHLogical, dpi);
            bool compact = Width < DarkPalette.S(860f, dpi);

            using (var hBg = new SolidBrush(DarkPalette.SurfaceAlt))
            using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.FillRectangle(hBg, 1f, colY, Width - 2f, colH);
                g.DrawLine(sep, 1f, colY, Width - 1f, colY);
                g.DrawLine(sep, 1f, colY + colH, Width - 1f, colY + colH);
            }

            float tableW = Math.Max(200f, Width - padX * 2f);
            float[] weights = compact
                ? [0.12f, 0.24f, 0.10f, 0.16f, 0.08f, 0.17f, 0.00f, 0.07f, 0.06f]
                : [0.11f, 0.21f, 0.09f, 0.14f, 0.07f, 0.18f, 0.07f, 0.07f, 0.06f];
            string[] headers = ["时间", "模型", "档位", "判定结论", "得分", "思考量 (占比)", "输出", "耗时", "重测"];
            bool[] rightAlign = [false, false, false, false, true, true, true, true, true];

            var colX = new float[weights.Length];
            var colW = new float[weights.Length];
            float cx = padX;
            for (int i = 0; i < weights.Length; i++)
            {
                colX[i] = cx;
                colW[i] = tableW * weights[i];
                cx += colW[i];
            }

            using var chFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Bold);
            using var chBrush = new SolidBrush(DarkPalette.TextMuted);
            for (int i = 0; i < headers.Length; i++)
            {
                if (colW[i] <= 1f) continue;
                var cell = new RectangleF(colX[i] + DarkPalette.Sf(4f, dpi), colY, Math.Max(4f, colW[i] - DarkPalette.Sf(8f, dpi)), colH);
                g.DrawString(headers[i], chFont, chBrush, cell, rightAlign[i] ? sfR : sfL);
            }

            float rowY = colY + colH;
            if (_visibleRows.Count == 0)
            {
                using var empFont = DarkPalette.CreateUiPixelFont(10.6f, dpi, FontStyle.Regular);
                using var empBrush = new SolidBrush(DarkPalette.TextMuted);
                string emptyMsg = _onlyCurrentModel
                    ? "当前模型暂无实测记录，可切换「全部对比」或点击上方「开始体检」。"
                    : "暂无实测对比记录。在上方选好任意 GPT 模型与思考档位后点击「开始体检」，即可逐次对比表现。";
                g.DrawString(emptyMsg, empFont, empBrush, new RectangleF(padX, rowY, tableW, DarkPalette.Sf(EmptyHLogical, dpi)), sfC);
                return;
            }

            float rowH = DarkPalette.Sf(RowHLogical, dpi);
            using var uiReg = DarkPalette.CreateUiPixelFont(10.4f, dpi, FontStyle.Regular);
            using var uiBold = DarkPalette.CreateUiPixelFont(10.6f, dpi, FontStyle.Bold);
            using var pillBold = DarkPalette.CreateUiPixelFont(9.2f, dpi, FontStyle.Bold);

            for (int rIdx = 0; rIdx < _visibleRows.Count; rIdx++)
            {
                var row = _visibleRows[rIdx];
                var rRect = new RectangleF(1f, rowY, Width - 2f, rowH);
                bool selected = ReferenceEquals(row, _activeRecord);
                bool hovered = rIdx == _hoveredRow;

                if (selected)
                {
                    using var sb = new SolidBrush(DarkPalette.SurfaceSelected);
                    g.FillRectangle(sb, rRect);
                    using var bar = new SolidBrush(DarkPalette.PillActiveText);
                    g.FillRectangle(bar, rRect.X, rRect.Y, DarkPalette.Sf(3f, dpi), rowH);
                }
                else if (hovered)
                {
                    using var hb = new SolidBrush(DarkPalette.SurfaceHover);
                    g.FillRectangle(hb, rRect);
                }

                if (rIdx > 0)
                {
                    using var line = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(line, padX, rowY, Width - padX, rowY);
                }

                // 列 0：时间
                using (var tb = new SolidBrush(DarkPalette.TextMuted))
                {
                    g.DrawString(row.ProbedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), uiReg, tb, Cell(colX[0], colW[0], rowY, rowH, dpi), sfL);
                }

                // 列 1：家族色点 + 模型名
                var catItem = _state.TryGetCatalogModel(row.RequestedModel);
                string friendly = catItem?.DisplayName ?? row.RequestedModel;
                string fam = catItem?.Family ?? CodexConfigInspector.ClassifyModelFamily(row.RequestedModel, row.RequestedModel);
                Color famCol = ResolveFamilyColor(fam);
                var mCell = Cell(colX[1], colW[1], rowY, rowH, dpi);
                float md = DarkPalette.Sf(6.5f, dpi);
                using (var db = new SolidBrush(famCol))
                {
                    g.FillEllipse(db, mCell.X, mCell.Y + (mCell.Height - md) * 0.5f, md, md);
                }
                using (var mb = new SolidBrush(DarkPalette.TextPrimary))
                {
                    g.DrawString(friendly, uiBold, mb, new RectangleF(mCell.X + md + DarkPalette.Sf(7f, dpi), mCell.Y, Math.Max(20f, mCell.Width - md - DarkPalette.Sf(7f, dpi)), mCell.Height), sfL);
                }

                // 列 2：档位
                using (var eb = new SolidBrush(DarkPalette.TextSecondary))
                {
                    g.DrawString(row.ConfiguredEffort, uiReg, eb, Cell(colX[2], colW[2], rowY, rowH, dpi), sfL);
                }

                // 列 3：柔和语义微胶囊判定
                Color vCol = row.Succeeded ? ResolveHealthColor(row.Verdict, isProbing: false) : DarkPalette.DangerRed;
                string vLabel = !row.Succeeded
                    ? "执行失败"
                    : row.Verdict switch
                    {
                        CodexHealthLevel.Healthy => "✓ 满血",
                        CodexHealthLevel.Suspected => "⚠ 疑似",
                        CodexHealthLevel.Degraded => "× 异常",
                        _ => "数据不足"
                    };
                var vCell = Cell(colX[3], colW[3], rowY, rowH, dpi);
                float vw = Math.Min(vCell.Width, MeasureNoWrapWidth(g, vLabel, pillBold) + DarkPalette.Sf(15f, dpi));
                float vh = DarkPalette.Sf(20f, dpi);
                var vRect = new RectangleF(vCell.X, vCell.Y + (vCell.Height - vh) * 0.5f, vw, vh);
                using (var bg = new SolidBrush(DarkPalette.WithAlpha(vCol, DarkPalette.Current.IsLight ? 24 : 34)))
                using (var bd = new Pen(DarkPalette.WithAlpha(vCol, 110), 0.9f))
                using (var fg = new SolidBrush(DarkPalette.Current.IsLight ? DarkPalette.Blend(Color.Black, vCol, 0.22f) : vCol))
                {
                    DarkPalette.FillRoundedRect(g, bg, vRect, vh * 0.5f);
                    DarkPalette.DrawRoundedRect(g, bd, vRect, vh * 0.5f);
                    g.DrawString(vLabel, pillBold, fg, vRect, sfC);
                }

                // 列 4：得分
                string scoreStr = row.Succeeded ? $"{row.PassedChecks}/{row.TotalChecks}" : "--";
                using (var scb = new SolidBrush(row.Succeeded && row.PassedChecks == row.TotalChecks ? DarkPalette.CacheHigh : vCol))
                {
                    g.DrawString(scoreStr, uiBold, scb, Cell(colX[4], colW[4], rowY, rowH, dpi), sfR);
                }

                // 列 5：微型思考占比进度条 + 思考量数值（直观横向对比不同模型的思考深度）
                var tCell = Cell(colX[5], colW[5], rowY, rowH, dpi);
                if (!row.Succeeded)
                {
                    using var tb = new SolidBrush(DarkPalette.TextMuted);
                    g.DrawString("--", uiReg, tb, tCell, sfR);
                }
                else
                {
                    double share = row.OutputTokens > 0 ? Math.Clamp((double)row.ReasoningTokens / row.OutputTokens, 0.0, 1.0) : 0.0;
                    string thinkText = row.ReasoningReported == false ? "未报告" : row.OutputTokens > 0 ? $"{row.ReasoningTokens} ({share * 100.0:0}%)" : $"{row.ReasoningTokens}";
                    float textW = MeasureNoWrapWidth(g, thinkText, uiBold) + DarkPalette.Sf(4f, dpi);
                    using (var thb = new SolidBrush(row.ReasoningTokens > 0 ? DarkPalette.AccentThink : DarkPalette.TextMuted))
                    {
                        g.DrawString(thinkText, uiBold, thb, new RectangleF(tCell.Right - textW, tCell.Y, textW, tCell.Height), sfR);
                    }

                    float barAvail = tCell.Width - textW - DarkPalette.Sf(8f, dpi);
                    if (barAvail >= DarkPalette.Sf(28f, dpi))
                    {
                        float bw = Math.Min(DarkPalette.Sf(54f, dpi), barAvail);
                        float bh = DarkPalette.Sf(5.5f, dpi);
                        var trackR = new RectangleF(tCell.Right - textW - DarkPalette.Sf(8f, dpi) - bw, tCell.Y + (tCell.Height - bh) * 0.5f, bw, bh);
                        using var trB = new SolidBrush(DarkPalette.TrackBg);
                        DarkPalette.FillRoundedRect(g, trB, trackR, bh * 0.5f);
                        if (share > 0.01)
                        {
                            float fw = Math.Max(bh, (float)(bw * share));
                            using var flB = new SolidBrush(DarkPalette.AccentThink);
                            DarkPalette.FillRoundedRect(g, flB, new RectangleF(trackR.X, trackR.Y, Math.Min(bw, fw), bh), bh * 0.5f);
                        }
                    }
                }

                // 列 6：输出（宽屏显示）
                if (colW[6] > 1f)
                {
                    using var ob = new SolidBrush(DarkPalette.TextSecondary);
                    g.DrawString(row.Succeeded ? row.OutputTokens.ToString("N0", CultureInfo.InvariantCulture) : "--", uiReg, ob, Cell(colX[6], colW[6], rowY, rowH, dpi), sfR);
                }

                // 列 7：耗时（UI 清晰小数点渲染，绝不糊成 92s）
                using (var db = new SolidBrush(DarkPalette.TextSecondary))
                {
                    g.DrawString(FormatElapsedSeconds(row.ElapsedMs), uiReg, db, Cell(colX[7], colW[7], rowY, rowH, dpi), sfR);
                }

                // 列 8：精致矢量重测图标按钮
                float rtS = DarkPalette.Sf(26f, dpi);
                var retestRect = new RectangleF(colX[8] + Math.Max(0f, colW[8] - rtS - DarkPalette.Sf(4f, dpi)), rowY + (rowH - rtS) * 0.5f, rtS, rtS);
                bool rtHover = _hoveredBtn == $"retest:{rIdx}";
                Color rtCol = _state.IsAnyProbing
                    ? DarkPalette.TextMuted
                    : (rtHover ? DarkPalette.PillActiveText : DarkPalette.TextSecondary);
                if (rtHover && !_state.IsAnyProbing)
                {
                    using var rbg = new SolidBrush(DarkPalette.PillActiveBg);
                    using var rbd = new Pen(DarkPalette.PillActiveBorder, 1f);
                    DarkPalette.FillRoundedRect(g, rbg, retestRect, DarkPalette.Sf(7f, dpi));
                    DarkPalette.DrawRoundedRect(g, rbd, retestRect, DarkPalette.Sf(7f, dpi));
                }
                float igS = DarkPalette.Sf(11.5f, dpi);
                DrawRefreshGlyph(g, new RectangleF(retestRect.X + (rtS - igS) * 0.5f, retestRect.Y + (rtS - igS) * 0.5f, igS, igS), rtCol, dpi);

                _rowHits.Add((row, rRect, retestRect));
                rowY += rowH;
            }
        }

        private static RectangleF Cell(float x, float w, float y, float h, int dpi)
        {
            float p = DarkPalette.Sf(4f, dpi);
            return new RectangleF(x + p, y, Math.Max(4f, w - p * 2f), h);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string btn = string.Empty;
            int rowIdx = -1;
            string tip = string.Empty;

            if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location))
            {
                btn = "clear";
                tip = "清空近期所有主动探针对比记录（不影响已锁定的满血基线）";
            }
            else
            {
                foreach (var (key, _, rect) in _filterSegments)
                {
                    if (rect.Contains(e.Location))
                    {
                        btn = key;
                        tip = key == "all" ? "显示所有模型的实测记录以便横向对比" : "仅筛选当前选中模型的历史实测记录";
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(btn))
            {
                for (int i = 0; i < _rowHits.Count; i++)
                {
                    if (_rowHits[i].RetestRect.Contains(e.Location))
                    {
                        rowIdx = i;
                        btn = $"retest:{i}";
                        tip = _state.IsAnyProbing
                            ? "已有检测进行中，请稍候"
                            : $"立即重测 {_rowHits[i].Row.RequestedModel} ({_rowHits[i].Row.ConfiguredEffort})";
                        break;
                    }

                    if (_rowHits[i].RowRect.Contains(e.Location))
                    {
                        rowIdx = i;
                        tip = "点击在上方回放该次实测的 3 题判分明细";
                        break;
                    }
                }
            }

            if (btn != _hoveredBtn || rowIdx != _hoveredRow)
            {
                _hoveredBtn = btn;
                _hoveredRow = rowIdx;
                Cursor = (!string.IsNullOrEmpty(btn) || rowIdx >= 0) ? Cursors.Hand : Cursors.Default;
                _toolTip.SetToolTip(this, tip);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredRow != -1 || !string.IsNullOrEmpty(_hoveredBtn))
            {
                _hoveredRow = -1;
                _hoveredBtn = string.Empty;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location))
            {
                ClearHistoryRequested?.Invoke();
                return;
            }

            foreach (var (key, _, rect) in _filterSegments)
            {
                if (rect.Contains(e.Location))
                {
                    bool nextOnly = key == "cur";
                    if (nextOnly != _onlyCurrentModel)
                    {
                        _onlyCurrentModel = nextOnly;
                        RebuildVisible();
                        PreferredHeightChanged?.Invoke();
                        Invalidate();
                    }
                    return;
                }
            }

            for (int i = 0; i < _rowHits.Count; i++)
            {
                if (_rowHits[i].RetestRect.Contains(e.Location))
                {
                    if (!_state.IsAnyProbing)
                    {
                        RetestRequested?.Invoke(_rowHits[i].Row.RequestedModel, _rowHits[i].Row.ConfiguredEffort);
                    }
                    return;
                }

                if (_rowHits[i].RowRect.Contains(e.Location))
                {
                    RecordSelected?.Invoke(_rowHits[i].Row);
                    return;
                }
            }
        }
    }

    // ==================== 极细主题自适应垂直滚动条 ====================

    private sealed class HealthSlimScrollBar : Control
    {
        private int _contentHeight;
        private int _viewportHeight;
        private int _scrollOffset;
        private RectangleF _thumbRect;
        private bool _hovered;
        private bool _dragging;
        private float _dragGrabOffset;

        public event Action<int>? ScrollChanged;

        public HealthSlimScrollBar()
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
