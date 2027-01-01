#nullable enable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>
/// 页签 5：GPT / Codex 模型体检工作台（商业级 Bento + 多维趋势 + 严格 CLI 门控版）。
/// - 顶部常驻透明提示条：「本地分析免费，手动体检会联网并可能消耗额度」，无 CLI 时提供「未检测到 Codex CLI」指引与「重新检测 CLI」；
/// - 模型选卡 Bento 网格 + 独立检测控制台（所有主动探测入口严格校验 Codex CLI 可用性）；
/// - 62% / 38% 黄金双栏核心诊断区：统一诚实状态体系、严格区分执行失败与数据不足、区分三种窗口来源、完整支持遗留基线查看/清除/重新锁定；
/// - 核心新增重复检测趋势面板（ProbeTrendCard）：复用 ProbePoint.History，按 (Model, Effort, Channel) 分组，展示通过题数/推理量/耗时/窗口，缺失值折线严格断开，高亮 45 分钟连续异常；
/// - 底部跨模型横向对比记录表：行内查看详情 + 行内复测（带检测中态与 CLI 门控）。
/// </summary>
public sealed class ModelHealthPageView : Panel
{
    private readonly ThemedToolTip _toolTip;
    private readonly HealthNoticeBanner _noticeBanner;
    private readonly ModelCatalogSection _catalogSection;
    private readonly ProbeCommandBarCard _commandBar;
    private readonly ProbeDiagnosticRow _diagnosticRow;
    private readonly ProbeTrendCard _trendCard;
    private readonly ProbeHistoryTableCard _historyCard;
    private readonly HealthSlimScrollBar _scrollBar;
    private readonly FloatingToastPopup _toastPopup;
    private readonly System.Windows.Forms.Timer _probeTickTimer;

    private CodexHealthStateSnapshot _healthState = CodexHealthStateSnapshot.Empty;
    private bool _cliAvailable;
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

        _noticeBanner = new HealthNoticeBanner(sharedToolTip);
        _catalogSection = new ModelCatalogSection(sharedToolTip);
        _commandBar = new ProbeCommandBarCard(sharedToolTip);
        _diagnosticRow = new ProbeDiagnosticRow(sharedToolTip);
        _trendCard = new ProbeTrendCard(sharedToolTip);
        _historyCard = new ProbeHistoryTableCard(sharedToolTip);

        _noticeBanner.RedetectCliClicked += () => RefreshCatalogRequested?.Invoke();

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

        _commandBar.EffortSelected += effort =>
        {
            _selectedEffort = effort;
            _replayProbe = null;
            _trendCard.ResetManualGroupOverride();
            RebindAllCards(notifyLayout: true);
        };
        _commandBar.ProbeClicked += () => TryTriggerProbe(_selectedModelSlug, _selectedEffort);
        _commandBar.CancelProbeClicked += () => ProbeCancelRequested?.Invoke();

        _diagnosticRow.PreferredHeightChanged += () => LayoutSections();
        _diagnosticRow.ReturnToLatestRequested += () =>
        {
            _replayProbe = null;
            RebindAllCards(notifyLayout: true);
        };
        _diagnosticRow.RetryProbeRequested += () =>
        {
            if (_replayProbe is not null)
            {
                TryRetestHistoricalProbe(_replayProbe.RequestedModel, _replayProbe.ConfiguredEffort);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_selectedModelSlug))
            {
                TryTriggerProbe(_selectedModelSlug, _selectedEffort);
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

        _trendCard.PreferredHeightChanged += () => LayoutSections();
        _trendCard.RecordSelected += probe =>
        {
            _replayProbe = probe;
            RebindAllCards(notifyLayout: true);
        };

        _historyCard.PreferredHeightChanged += () => LayoutSections();
        _historyCard.RecordSelected += probe =>
        {
            _replayProbe = probe;
            RebindAllCards(notifyLayout: true);
        };
        _historyCard.RetestRequested += TryRetestHistoricalProbe;
        _historyCard.ClearHistoryRequested += () =>
        {
            _replayProbe = null;
            _trendCard.ResetManualGroupOverride();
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
            _historyCard.Invalidate();
        };

        Controls.AddRange([_scrollBar, _noticeBanner, _catalogSection, _commandBar, _diagnosticRow, _trendCard, _historyCard]);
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
        _cliAvailable = IsCodexCliAvailable(_healthState);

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
        _trendCard.ResetManualGroupOverride();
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
        BackColor = DarkPalette.WindowBg;
        _noticeBanner.ApplyTheme();
        _catalogSection.ApplyTheme();
        _commandBar.ApplyTheme();
        _diagnosticRow.ApplyTheme();
        _trendCard.ApplyTheme();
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

    internal void ScrollToTrendCard()
    {
        LayoutSections();
        int dpi = DeviceDpi;
        int trendDocTop = _trendCard.Top + _scrollOffset;
        SetScrollOffset(Math.Max(0, trendDocTop - DarkPalette.S(10f, dpi)));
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
        int inset = AppCanvasPanel.ReadingInset(w, dpi);
        w -= 2 * inset;
        int gapTight = DarkPalette.S(10f, dpi);
        int gapSection = DarkPalette.S(14f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);

        int ComputeTotal(int targetW, out int noticeH, out int catH, out int cmdH, out int diagH, out int trendH, out int histH)
        {
            noticeH = _noticeBanner.GetPreferredHeight(targetW, dpi);
            catH = _catalogSection.GetPreferredHeight(targetW, dpi);
            cmdH = _commandBar.GetPreferredHeight(targetW, dpi);
            diagH = _diagnosticRow.GetPreferredHeight(targetW, dpi);
            trendH = _trendCard.GetPreferredHeight(targetW, dpi);
            histH = _historyCard.GetPreferredHeight(targetW, dpi);
            return noticeH + gapTight + catH + gapTight + cmdH + gapSection + diagH + gapSection + trendH + gapSection + histH;
        }

        int contentW = Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi));
        int totalH = ComputeTotal(contentW, out int noticeH, out int catH, out int cmdH, out int diagH, out int trendH, out int histH);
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
        _noticeBanner.Bounds = new Rectangle(inset, y, contentW, noticeH);
        y += noticeH + gapTight;

        _catalogSection.Bounds = new Rectangle(inset, y, contentW, catH);
        y += catH + gapTight;

        _commandBar.Bounds = new Rectangle(inset, y, contentW, cmdH);
        y += cmdH + gapSection;

        _diagnosticRow.Bounds = new Rectangle(inset, y, contentW, diagH);
        _diagnosticRow.LayoutCards();
        y += diagH + gapSection;

        _trendCard.Bounds = new Rectangle(inset, y, contentW, trendH);
        y += trendH + gapSection;

        _historyCard.Bounds = new Rectangle(inset, y, contentW, histH);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toastPopup.HideImmediate();
            _probeTickTimer.Stop();
            _toolTip.HideDynamic(_trendCard);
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

    private void TryTriggerProbe(string modelSlug, string effort)
    {
        if (string.IsNullOrWhiteSpace(modelSlug) || _healthState.IsAnyProbing)
        {
            return;
        }

        bool available = IsCodexCliAvailable(_healthState);
        if (!available)
        {
            _cliAvailable = false;
            RebindAllCards(notifyLayout: false);
            ShowInlineToast("未检测到 Codex CLI", "请先安装 Codex CLI 或桌面客户端，再点击顶部「重新检测 CLI」。", ToastSeverity.Warning);
            return;
        }

        _replayProbe = null;
        ProbeRequested?.Invoke(modelSlug, effort);
    }

    internal static CodexCatalogModel? FindAuthoritativeCatalogModel(CodexHealthStateSnapshot state, string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName) || state.Catalog.Count == 0)
        {
            return null;
        }

        string trimmed = modelName.Trim();
        string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, trimmed);
        return state.Catalog.FirstOrDefault(m =>
            string.Equals(m.Slug, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Slug, norm, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, m.Slug), norm, StringComparison.OrdinalIgnoreCase));
    }

    private CodexCatalogModel? FindAuthoritativeCatalogModel(string modelName)
        => FindAuthoritativeCatalogModel(_healthState, modelName);

    private void TryRetestHistoricalProbe(string modelName, string configuredEffort)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return;
        }

        if (!IsCodexCliAvailable(_healthState) || _healthState.IsAnyProbing)
        {
            _cliAvailable = IsCodexCliAvailable(_healthState);
            RebindAllCards(notifyLayout: false);
            if (!_cliAvailable)
            {
                ShowInlineToast("未检测到 Codex CLI", "请先安装 Codex CLI 或桌面客户端，再点击顶部「重新检测 CLI」。", ToastSeverity.Warning);
            }
            return;
        }

        string oldEffort = configuredEffort?.Trim().ToLowerInvariant() ?? string.Empty;
        CodexCatalogModel? catalogModel = FindAuthoritativeCatalogModel(modelName);
        bool hasExplicitCatalogLevels = catalogModel is { SupportedReasoningLevels.Count: > 0 };

        if (hasExplicitCatalogLevels)
        {
            bool effortSupported = !string.IsNullOrWhiteSpace(oldEffort)
                && catalogModel!.SupportedReasoningLevels.Any(l =>
                    string.Equals(l.Trim(), oldEffort, StringComparison.OrdinalIgnoreCase));

            if (!effortSupported)
            {
                EnsureModelSelectedInternal(modelName, preferredEffort: null);
                _replayProbe = null;
                _trendCard.ResetManualGroupOverride();
                RebindAllCards(notifyLayout: true);

                string shownEffort = string.IsNullOrWhiteSpace(oldEffort) ? "(未指定)" : oldEffort;
                ShowInlineToast(
                    "原档位已不再支持，已拦截自动复测",
                    $"原档位 {shownEffort} 不在当前模型支持列表中，请在上方手动选择新档位后点击检测（新结果不与原档位直接同档比较）。",
                    ToastSeverity.Warning,
                    durationMs: 5200);
                return;
            }
        }

        // 目录为空或未明确列出支持档位时，允许按原档位尝试，绝不静默降档为默认档位
        string targetEffort = string.IsNullOrWhiteSpace(oldEffort) ? _selectedEffort : oldEffort;
        EnsureModelSelectedInternal(modelName, targetEffort, preserveEffortIfUncataloged: !hasExplicitCatalogLevels);
        _replayProbe = null;
        _trendCard.ResetManualGroupOverride();
        RebindAllCards(notifyLayout: true);
        ProbeRequested?.Invoke(_selectedModelSlug, _selectedEffort);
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
        int gapTight = DarkPalette.S(10f, dpi);
        int gapSection = DarkPalette.S(14f, dpi);

        int y0 = -_scrollOffset;
        int y1 = y0 + _noticeBanner.Height + gapTight;
        int y2 = y1 + _catalogSection.Height + gapTight;
        int y3 = y2 + _commandBar.Height + gapSection;
        int y4 = y3 + _diagnosticRow.Height + gapSection;
        int y5 = y4 + _trendCard.Height + gapSection;

        Span<(Control Child, int Top)> moves =
        [
            (_noticeBanner, y0),
            (_catalogSection, y1),
            (_commandBar, y2),
            (_diagnosticRow, y3),
            (_trendCard, y4),
            (_historyCard, y5)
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

    private void EnsureModelSelectedInternal(string modelName, string? preferredEffort, bool preserveEffortIfUncataloged = false)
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
            match = CreateCustomCatalogEntry(trimmed, preserveEffortIfUncataloged ? preferredEffort : null);
            _customModels.Add(match);
        }
        else if (preserveEffortIfUncataloged && !string.IsNullOrWhiteSpace(preferredEffort))
        {
            string efCheck = preferredEffort.Trim().ToLowerInvariant();
            if (!match.SupportedReasoningLevels.Any(l => l.Equals(efCheck, StringComparison.OrdinalIgnoreCase)))
            {
                int customIdx = _customModels.FindIndex(c => string.Equals(c.Slug, match.Slug, StringComparison.OrdinalIgnoreCase));
                if (customIdx >= 0)
                {
                    var expanded = match.SupportedReasoningLevels.Concat([efCheck]).ToArray();
                    match = match with { SupportedReasoningLevels = expanded };
                    _customModels[customIdx] = match;
                }
            }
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
            if (preserveEffortIfUncataloged)
            {
                _selectedEffort = ef;
            }
            else
            {
                _selectedEffort = match.SupportedReasoningLevels.Any(l => l.Equals(ef, StringComparison.OrdinalIgnoreCase))
                    ? ef
                    : ResolvePreferredEffortForModel(match, keepCurrent: false);
            }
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
        _trendCard.ResetManualGroupOverride();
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
        _trendCard.ResetManualGroupOverride();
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

    private static CodexCatalogModel CreateCustomCatalogEntry(string slug, string? ensureEffort = null)
    {
        List<string> levels = ["low", "medium", "high", "xhigh", "max"];
        if (!string.IsNullOrWhiteSpace(ensureEffort))
        {
            string ef = ensureEffort.Trim().ToLowerInvariant();
            if (!levels.Any(l => l.Equals(ef, StringComparison.OrdinalIgnoreCase)))
            {
                levels.Insert(0, ef);
            }
        }

        return new(
            Slug: slug,
            DisplayName: CodexConfigInspector.FormatFriendlyModelName(slug),
            Family: CodexConfigInspector.ClassifyModelFamily(slug, slug),
            IsHidden: false,
            Priority: 999,
            ContextWindowTokens: ModelPricingService.GetDefaultContextWindow(slug, "OpenAI"),
            DefaultReasoningLevel: "medium",
            SupportedReasoningLevels: levels,
            IsFromCache: false,
            IsConfiguredDefault: false);
    }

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

        // [P0-05] 历史回放时，报告卡上下文严格按 activeReport.RequestedModel + ConfiguredEffort 从 _healthState 独立查询，
        // 严禁沿用当前左侧选中模型的目录、被动日志窗口或个人基线。
        CodexCatalogModel? reportCatalogModel;
        CodexModelHealthView? reportHealthView;
        CodexFullBloodBaseline? reportBaseline;
        bool isReportExactBaseline;

        if (isReplay && activeReport is not null)
        {
            reportCatalogModel = FindAuthoritativeCatalogModel(activeReport.RequestedModel);
            reportHealthView = _healthState.TryGetModel(activeReport.RequestedModel);
            reportBaseline = _healthState.TryGetBaseline(activeReport.RequestedModel, activeReport.ConfiguredEffort, out isReportExactBaseline);
        }
        else if (activeReport is not null)
        {
            reportCatalogModel = selectedModel;
            reportHealthView = _healthState.TryGetModel(activeReport.RequestedModel) ?? healthView;
            reportBaseline = _healthState.TryGetBaseline(activeReport.RequestedModel, activeReport.ConfiguredEffort, out isReportExactBaseline);
        }
        else
        {
            reportCatalogModel = selectedModel;
            reportHealthView = healthView;
            reportBaseline = baseline;
            isReportExactBaseline = isExactBaseline;
        }

        _layoutSuspended = true;
        try
        {
            _noticeBanner.UpdateState(_healthState, _cliAvailable);

            _catalogSection.UpdateState(
                _healthState,
                _cliAvailable,
                catalog,
                selectedModel,
                _selectedFamily,
                _showHiddenModels);

            _commandBar.UpdateState(
                _healthState,
                _cliAvailable,
                selectedModel,
                _selectedEffort);

            _diagnosticRow.UpdateState(
                _healthState,
                _cliAvailable,
                selectedModel,
                _selectedEffort,
                healthView,
                baseline,
                isExactBaseline,
                reportCatalogModel,
                reportHealthView,
                reportBaseline,
                isReportExactBaseline,
                activeReport,
                isReplay);

            _trendCard.UpdateState(
                _healthState,
                _selectedModelSlug,
                _selectedEffort,
                activeReport);

            _historyCard.UpdateState(
                _healthState,
                _cliAvailable,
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

    // ==================== 共享语义规则、窗口来源与绘制原语 ====================

    internal enum ContextWindowSourceKind
    {
        ObservedLog,
        CatalogNominal,
        DefaultEstimate,
        Unknown
    }

    internal static bool IsCodexCliAvailable(CodexHealthStateSnapshot? state)
    {
        string? exePath = state?.EffectiveConfig?.CodexExePath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            return File.Exists(exePath);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsReasoningUnreported(CodexProbeResult r)
        => r.ReasoningReported != true && r.ReasoningTokens == 0;

    internal static bool IsExplicitZeroReasoning(CodexProbeResult r)
        => r.ReasoningReported == true && r.ReasoningTokens == 0;

    internal static bool IsAllPassedWithoutReasoning(CodexProbeResult r)
        => r.Succeeded
           && r.TotalChecks > 0
           && r.PassedChecks == r.TotalChecks
           && IsReasoningUnreported(r);

    internal static bool IsLegacyOrIncompleteBaseline(CodexFullBloodBaseline? baseline)
    {
        if (baseline is null)
        {
            return false;
        }

        bool missingNote = string.IsNullOrWhiteSpace(baseline.SourceNote);
        bool missingTime = baseline.SavedAt == default || baseline.SavedAt.Year < 2020;
        bool missingMetrics = baseline.ReferenceProbeReasoningTokens <= 0
            && baseline.ReferencePassiveReasoningShare <= 0.01
            && baseline.ContextWindowTokens <= 0;
        return missingNote || missingTime || missingMetrics;
    }

    internal static bool IsAlertVerdict(CodexHealthLevel level)
        => level is CodexHealthLevel.Degraded or CodexHealthLevel.Suspected;

    internal static CodexHealthLevel ResolveEffectiveProbeVerdict(CodexProbeResult probe)
    {
        if (!probe.Succeeded)
        {
            return CodexHealthLevel.Degraded;
        }

        if (IsAlertVerdict(probe.Verdict))
        {
            return probe.Verdict;
        }

        if (IsAllPassedWithoutReasoning(probe))
        {
            return CodexHealthLevel.Unknown;
        }

        return probe.Verdict;
    }

    internal static bool IsInsufficientOnlyProbe(CodexProbeResult probe)
        => IsAllPassedWithoutReasoning(probe) && !IsAlertVerdict(probe.Verdict);

    internal static bool IsAlertWithUnreportedReasoning(CodexProbeResult probe)
        => IsAllPassedWithoutReasoning(probe) && IsAlertVerdict(probe.Verdict);

    internal static string ResolveHealthStatusLabel(CodexHealthLevel level) => level switch
    {
        CodexHealthLevel.Healthy => "正常",
        CodexHealthLevel.Suspected => "存在波动",
        CodexHealthLevel.Degraded => "疑似异常",
        _ => "数据不足"
    };

    internal static string ResolveProbeStatusLabel(CodexProbeResult probe)
    {
        if (!probe.Succeeded)
        {
            return "执行失败";
        }

        if (IsInsufficientOnlyProbe(probe))
        {
            return "数据不足";
        }

        return ResolveHealthStatusLabel(probe.Verdict);
    }

    internal static Color ResolveProbeStatusColor(CodexProbeResult probe)
    {
        if (!probe.Succeeded)
        {
            return DarkPalette.DangerRed;
        }

        if (IsInsufficientOnlyProbe(probe))
        {
            return DarkPalette.TextMuted;
        }

        return ResolveHealthColor(probe.Verdict, isProbing: false);
    }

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

    internal static Color ResolveContrastAccent(Color col)
    {
        return DarkPalette.ReadableText(col, DarkPalette.Surface);
    }

    internal static string ResolveWindowSourceLabel(ContextWindowSourceKind kind) => kind switch
    {
        ContextWindowSourceKind.ObservedLog => "日志实测窗口",
        ContextWindowSourceKind.CatalogNominal => "模型目录标称值",
        ContextWindowSourceKind.DefaultEstimate => "默认估计值",
        _ => "未上报"
    };

    internal static string ResolveWindowSourceShortTag(ContextWindowSourceKind kind) => kind switch
    {
        ContextWindowSourceKind.ObservedLog => "日志实测",
        ContextWindowSourceKind.CatalogNominal => "目录标称",
        ContextWindowSourceKind.DefaultEstimate => "默认估计",
        _ => "未上报"
    };

    internal static Color ResolveWindowSourceColor(ContextWindowSourceKind kind) => kind switch
    {
        ContextWindowSourceKind.ObservedLog => DarkPalette.CacheHigh,
        ContextWindowSourceKind.CatalogNominal => DarkPalette.PillActiveText,
        ContextWindowSourceKind.DefaultEstimate => DarkPalette.WarningAmber,
        _ => DarkPalette.TextMuted
    };

    internal static (long Tokens, ContextWindowSourceKind Source) ResolveCatalogReferenceWindow(CodexCatalogModel? model, string fallbackSlug = "")
    {
        if (model is { IsFromCache: true, ContextWindowTokens: > 0 })
        {
            return (model.ContextWindowTokens, ContextWindowSourceKind.CatalogNominal);
        }

        if (model is { ContextWindowTokens: > 0 })
        {
            return (model.ContextWindowTokens, ContextWindowSourceKind.DefaultEstimate);
        }

        string slug = model?.Slug ?? fallbackSlug;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            long est = ModelPricingService.GetDefaultContextWindow(slug, "OpenAI");
            if (est > 0)
            {
                return (est, ContextWindowSourceKind.DefaultEstimate);
            }
        }

        return (0, ContextWindowSourceKind.Unknown);
    }

    internal static Color ResolveFamilyColor(string family) => family.ToLowerInvariant() switch
    {
        "astra" => DarkPalette.ToolAntigravity,
        "sol" => DarkPalette.ToolCodex,
        "terra" => DarkPalette.ToolDsh,
        "luna" => DarkPalette.CyanAccent,
        _ => DarkPalette.AccentThink
    };

    internal static bool IsMatchingProbingTarget(CodexHealthStateSnapshot state, string modelName, string effort)
    {
        if (!state.IsAnyProbing || string.IsNullOrWhiteSpace(state.ProbingModelName))
        {
            return false;
        }

        string probingNorm = ModelPricingService.NormalizeModelName(ToolSource.Codex, state.ProbingModelName);
        string targetNorm = ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName);
        if (!string.Equals(probingNorm, targetNorm, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.ProbingEffort))
        {
            return true;
        }

        return string.Equals(state.ProbingEffort.Trim(), effort.Trim(), StringComparison.OrdinalIgnoreCase);
    }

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

    internal static void SafeDisposeOwnedFont(ref Font? fontField)
    {
        Font? f = fontField;
        fontField = null;
        if (f is null)
        {
            return;
        }

        if (!ReferenceEquals(f, Control.DefaultFont) && !f.IsSystemFont)
        {
            f.Dispose();
        }
    }

    internal static void PaintStatusBadge(
        Graphics g,
        RectangleF rect,
        string text,
        Color color,
        Font font,
        int dpi,
        bool pillRadius = true,
        Color? background = null)
    {
        if (rect.IsEmpty)
        {
            return;
        }

        float rad = pillRadius ? rect.Height * 0.5f : DarkPalette.Sf(4.5f, dpi);
        using var bg = new SolidBrush(DarkPalette.BadgeFill(color, background));
        using var bd = new Pen(DarkPalette.WithAlpha(color, DarkPalette.Current.IsLight ? 125 : 118), 0.9f);
        using var fg = new SolidBrush(DarkPalette.ReadableText(color, bg.Color));
        using var sfC = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        DarkPalette.FillRoundedRect(g, bg, rect, rad);
        DarkPalette.DrawRoundedRect(g, bd, rect, rad);
        g.DrawString(text, font, fg, rect, sfC);
    }

    // 只说明数据来自哪里，避免把容量、档位等普通属性画成成功或选中状态。
    internal static void PaintSourceLabel(Graphics g, RectangleF rect, string text, Font font, int dpi, Color accent)
    {
        if (accent == DarkPalette.WarningAmber)
        {
            PaintStatusBadge(g, rect, text, accent, font, dpi, pillRadius: false);
            return;
        }
        using var bg = new SolidBrush(DarkPalette.SubtleBg);
        using var ink = new SolidBrush(DarkPalette.ReadableText(DarkPalette.TextSecondary, bg.Color));
        using var center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap
        };
        DarkPalette.FillRoundedRect(g, bg, rect, DarkPalette.Sf(4, dpi));
        g.DrawString(text, font, ink, rect, center);
    }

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
        bool isDanger = false,
        bool disabled = false,
        Color? dotColorOverride = null)
    {
        if (rect.IsEmpty)
        {
            return;
        }

        float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
        Color fill;
        Color border;
        Color fg;

        if (disabled)
        {
            fill = DarkPalette.SubtleBg;
            border = DarkPalette.BorderSubtle;
            fg = DarkPalette.WithAlpha(DarkPalette.TextMuted, 170);
        }
        else if (isDanger)
        {
            fill = DarkPalette.BadgeFill(DarkPalette.DangerRed, emphasized: hovered);
            border = DarkPalette.WithAlpha(DarkPalette.DangerRed, hovered ? 200 : 125);
            fg = DarkPalette.ReadableText(DarkPalette.DangerRed, fill);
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
                    : ResolveContrastAccent(accent);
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
            using var db = new SolidBrush(disabled ? fg : (dotColorOverride ?? (active ? DarkPalette.PillActiveText : accent)));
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

    internal static void DrawInfoCircleIcon(Graphics g, RectangleF r, Color color, int dpi)
    {
        float stroke = Math.Max(1.2f, DarkPalette.Sf(1.35f, dpi));
        using var pen = new Pen(color, stroke);
        g.DrawEllipse(pen, r);
        float cx = r.X + r.Width * 0.5f;
        float dot = Math.Max(1.8f, DarkPalette.Sf(2.0f, dpi));
        using var b = new SolidBrush(color);
        g.FillEllipse(b, cx - dot * 0.5f, r.Y + r.Height * 0.24f, dot, dot);
        using var stemPen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(stemPen, cx, r.Y + r.Height * 0.46f, cx, r.Y + r.Height * 0.76f);
    }

    internal static void DrawWarningTriangleIcon(Graphics g, RectangleF r, Color color, int dpi)
    {
        float stroke = Math.Max(1.25f, DarkPalette.Sf(1.4f, dpi));
        PointF[] tri =
        [
            new(r.X + r.Width * 0.5f, r.Y + DarkPalette.Sf(0.5f, dpi)),
            new(r.Right - DarkPalette.Sf(0.5f, dpi), r.Bottom - DarkPalette.Sf(0.8f, dpi)),
            new(r.X + DarkPalette.Sf(0.5f, dpi), r.Bottom - DarkPalette.Sf(0.8f, dpi))
        ];
        using var pen = new Pen(color, stroke) { LineJoin = LineJoin.Round };
        g.DrawPolygon(pen, tri);
        float cx = r.X + r.Width * 0.5f;
        using var exPen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(exPen, cx, r.Y + r.Height * 0.36f, cx, r.Y + r.Height * 0.64f);
        float dot = Math.Max(1.7f, DarkPalette.Sf(1.9f, dpi));
        using var b = new SolidBrush(color);
        g.FillEllipse(b, cx - dot * 0.5f, r.Y + r.Height * 0.75f, dot, dot);
    }

    // ==================== 区块 0：顶部成本提示条 + 无 CLI 严格指引条 ====================

    private sealed class HealthNoticeBanner : Control
    {
        private const string PrimaryNoticeText = "本地分析免费，手动体检会联网并可能消耗额度";

        private readonly ThemedToolTip _toolTip;
        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private bool _cliAvailable;
        private RectangleF _redetectBtnRect = RectangleF.Empty;
        private RectangleF _statusPillRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;
        private string _lastTipTag = string.Empty;

        public event Action? RedetectCliClicked;

        public HealthNoticeBanner(ThemedToolTip sharedToolTip)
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

        public void UpdateState(CodexHealthStateSnapshot state, bool cliAvailable)
        {
            _state = state;
            _cliAvailable = cliAvailable;
            Invalidate();
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            float shadowPad = DarkPalette.Current.IsLight ? 2.5f : 0f;
            if (_cliAvailable)
            {
                return DarkPalette.S(38f + shadowPad, dpi);
            }

            bool compact = availableWidth < DarkPalette.S(880f, dpi);
            return DarkPalette.S((compact ? 94f : 82f) + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _redetectBtnRect = RectangleF.Empty;
            _statusPillRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            float padX = DarkPalette.Sf(14f, dpi);

            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfC = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            if (_cliAvailable)
            {
                Color tint = DarkPalette.Current.IsLight
                    ? DarkPalette.Blend(DarkPalette.Accent, DarkPalette.Surface, 0.055f)
                    : DarkPalette.Blend(DarkPalette.Accent, DarkPalette.Surface, 0.10f);
                DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false, customBg: tint);

                float iconS = DarkPalette.Sf(14f, dpi);
                float iconY = cardRect.Y + (cardRect.Height - iconS) * 0.5f;
                DrawInfoCircleIcon(g, new RectangleF(padX, iconY, iconS, iconS), DarkPalette.PillActiveText, dpi);

                using var textFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
                using var textBrush = new SolidBrush(DarkPalette.TextPrimary);

                // 右侧状态微胶囊：Codex CLI 就绪 + 通道
                string channel = _state.EffectiveConfig.ChannelDisplayLabel;
                bool showChannel = Width >= DarkPalette.S(820f, dpi);
                string statusText = showChannel ? $"Codex CLI 就绪 · {channel}" : "Codex CLI 就绪";
                using var pillFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
                float dotW = DarkPalette.Sf(12f, dpi);
                float pillW = MeasureNoWrapWidth(g, statusText, pillFont) + dotW + DarkPalette.Sf(16f, dpi);
                float pillH = DarkPalette.Sf(22f, dpi);
                float maxPillW = Math.Max(DarkPalette.Sf(110f, dpi), cardRect.Width * 0.42f);
                pillW = Math.Min(pillW, maxPillW);
                _statusPillRect = new RectangleF(cardRect.Right - padX - pillW, cardRect.Y + (cardRect.Height - pillH) * 0.5f, pillW, pillH);

                Color readyCol = DarkPalette.Current.IsLight ? DarkPalette.CacheHigh : DarkPalette.LiveGreen;
                Color readyBg = DarkPalette.BadgeFill(readyCol);
                using (var pbg = new SolidBrush(readyBg))
                using (var pbd = new Pen(DarkPalette.WithAlpha(readyCol, 115), 0.9f))
                {
                    DarkPalette.FillRoundedRect(g, pbg, _statusPillRect, pillH * 0.5f);
                    DarkPalette.DrawRoundedRect(g, pbd, _statusPillRect, pillH * 0.5f);
                }

                float d = DarkPalette.Sf(5.5f, dpi);
                using (var db = new SolidBrush(readyCol))
                {
                    g.FillEllipse(db, _statusPillRect.X + DarkPalette.Sf(8f, dpi), _statusPillRect.Y + (pillH - d) * 0.5f, d, d);
                }
                using (var pfg = new SolidBrush(DarkPalette.ReadableText(readyCol, readyBg)))
                {
                    float txPill = _statusPillRect.X + DarkPalette.Sf(17f, dpi);
                    g.DrawString(statusText, pillFont, pfg, new RectangleF(txPill, _statusPillRect.Y, Math.Max(20f, _statusPillRect.Right - txPill - DarkPalette.Sf(6f, dpi)), pillH), sfL);
                }

                float textX = padX + iconS + DarkPalette.Sf(8f, dpi);
                float textW = Math.Max(120f, _statusPillRect.Left - textX - DarkPalette.Sf(10f, dpi));
                g.DrawString(PrimaryNoticeText, textFont, textBrush, new RectangleF(textX, cardRect.Y, textW, cardRect.Height), sfL);
                return;
            }

            // 无 CLI 态：上半行保留清晰成本提示，下半行展示「未检测到 Codex CLI」指引 + 显著「重新检测 CLI」按钮
            Color warnBg = DarkPalette.Current.IsLight
                ? DarkPalette.Blend(DarkPalette.WarningAmber, DarkPalette.Surface, 0.08f)
                : DarkPalette.Blend(DarkPalette.WarningAmber, DarkPalette.Surface, 0.11f);
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false, customBg: warnBg);
            using (var warnBorder = new Pen(DarkPalette.WithAlpha(DarkPalette.WarningAmber, DarkPalette.Current.IsLight ? 155 : 135), 1.1f))
            {
                DarkPalette.DrawRoundedRect(g, warnBorder, cardRect, DarkPalette.Sf(DarkPalette.CardRadius, dpi));
            }

            float topRowH = DarkPalette.Sf(30f, dpi);
            float infoS = DarkPalette.Sf(13f, dpi);
            DrawInfoCircleIcon(g, new RectangleF(padX, cardRect.Y + (topRowH - infoS) * 0.5f + DarkPalette.Sf(2f, dpi), infoS, infoS), DarkPalette.PillActiveText, dpi);

            using var noticeFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString(
                PrimaryNoticeText,
                noticeFont,
                priBrush,
                new RectangleF(padX + infoS + DarkPalette.Sf(7f, dpi), cardRect.Y + DarkPalette.Sf(2f, dpi), Math.Max(120f, cardRect.Width - padX * 2f - infoS - DarkPalette.Sf(10f, dpi)), topRowH),
                sfL);

            float sepY = cardRect.Y + topRowH + DarkPalette.Sf(3f, dpi);
            using (var sepPen = new Pen(DarkPalette.WithAlpha(DarkPalette.WarningAmber, 70), 1f))
            {
                g.DrawLine(sepPen, padX, sepY, cardRect.Right - padX, sepY);
            }

            // 下半行：警告图标 + 「未检测到 Codex CLI」指引 + 「重新检测 CLI」按钮
            float botTop = sepY + DarkPalette.Sf(5f, dpi);
            float botH = Math.Max(DarkPalette.Sf(34f, dpi), cardRect.Bottom - botTop - DarkPalette.Sf(6f, dpi));

            using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            const string btnLabel = "重新检测 CLI";
            float btnIconW = DarkPalette.Sf(15f, dpi);
            float btnW = MeasureNoWrapWidth(g, btnLabel, btnFont) + btnIconW + DarkPalette.Sf(24f, dpi);
            float btnH = DarkPalette.Sf(28f, dpi);
            _redetectBtnRect = new RectangleF(cardRect.Right - padX - btnW, botTop + (botH - btnH) * 0.5f, btnW, btnH);

            bool hovBtn = _hoveredTag == "redetect";
            float btnRad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            Color bFill = hovBtn
                ? DarkPalette.WithAlpha(DarkPalette.WarningAmber, DarkPalette.Current.IsLight ? 54 : 62)
                : DarkPalette.WithAlpha(DarkPalette.WarningAmber, DarkPalette.Current.IsLight ? 32 : 40);
            using (var bbg = new SolidBrush(bFill))
            using (var bbd = new Pen(DarkPalette.WithAlpha(DarkPalette.WarningAmber, hovBtn ? 225 : 175), 1.05f))
            {
                DarkPalette.FillRoundedRect(g, bbg, _redetectBtnRect, btnRad);
                DarkPalette.DrawRoundedRect(g, bbd, _redetectBtnRect, btnRad);
            }

            Color btnFgCol = ResolveContrastAccent(DarkPalette.WarningAmber);
            float gsz = DarkPalette.Sf(11f, dpi);
            float btW = MeasureNoWrapWidth(g, btnLabel, btnFont);
            float contentWBtn = gsz + DarkPalette.Sf(6f, dpi) + btW;
            float bsx = _redetectBtnRect.X + (_redetectBtnRect.Width - contentWBtn) * 0.5f;
            DrawRefreshGlyph(g, new RectangleF(bsx, _redetectBtnRect.Y + (btnH - gsz) * 0.5f, gsz, gsz), btnFgCol, dpi);
            using (var bfg = new SolidBrush(btnFgCol))
            {
                g.DrawString(btnLabel, btnFont, bfg, new RectangleF(bsx + gsz + DarkPalette.Sf(6f, dpi), _redetectBtnRect.Y, btW + 4f, btnH), sfL);
            }

            float triS = DarkPalette.Sf(15f, dpi);
            DrawWarningTriangleIcon(g, new RectangleF(padX, botTop + DarkPalette.Sf(4f, dpi), triS, triS), DarkPalette.WarningAmber, dpi);

            float textLeft = padX + triS + DarkPalette.Sf(8f, dpi);
            float guideAvailW = Math.Max(120f, _redetectBtnRect.Left - textLeft - DarkPalette.Sf(12f, dpi));

            using var warnHeadFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            using var warnHeadBrush = new SolidBrush(btnFgCol);
            using var warnSubFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var warnSubBrush = new SolidBrush(DarkPalette.TextSecondary);

            g.DrawString("未检测到 Codex CLI", warnHeadFont, warnHeadBrush, new RectangleF(textLeft, botTop, guideAvailW, DarkPalette.Sf(17f, dpi)), sfL);

            string detailText = "仍可查看本地日志和历史结果。联网体检、重试和复测暂不可用。";
            using var sfWrap = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter
            };
            g.DrawString(detailText, warnSubFont, warnSubBrush, new RectangleF(textLeft, botTop + DarkPalette.Sf(17f, dpi), guideAvailW, Math.Max(DarkPalette.Sf(16f, dpi), botH - DarkPalette.Sf(17f, dpi))), sfWrap);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = string.Empty;
            string tip = string.Empty;

            if (!_redetectBtnRect.IsEmpty && _redetectBtnRect.Contains(e.Location))
            {
                tag = "redetect";
                tip = "重新扫描系统 PATH、Codex 桌面客户端与 config.toml 中的 codex.exe 路径";
            }
            else if (!_statusPillRect.IsEmpty && _statusPillRect.Contains(e.Location))
            {
                tag = "status";
                string exe = _state.EffectiveConfig.CodexExePath ?? "(未配置)";
                tip = $"Codex CLI 可用\n可执行文件：{exe}\n通道：{_state.EffectiveConfig.ChannelDisplayLabel}";
            }

            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = tag == "redetect" ? Cursors.Hand : Cursors.Default;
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
            if (!string.IsNullOrEmpty(_hoveredTag) || !string.IsNullOrEmpty(_lastTipTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && !_redetectBtnRect.IsEmpty && _redetectBtnRect.Contains(e.Location))
            {
                RedetectCliClicked?.Invoke();
            }
        }
    }

    // ==================== 区块 1：无外框通透标题栏 + 5 列紧凑 Bento 模型选卡网格 ====================

    private sealed class ModelCatalogSection : Control
    {
        private readonly ThemedToolTip _toolTip;
        private readonly TextBox _customInput;
        private Font? _customInputFont;
        private int _customInputFontDpi;

        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private bool _cliAvailable;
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

            _customInput = new HintTextBox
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
            Font nextFont = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Regular);
            _customInput.Font = nextFont;
            if (ReferenceEquals(_customInput.Font, nextFont))
            {
                _customInputFont = nextFont;
                _customInputFontDpi = dpi;
                SafeDisposeOwnedFont(ref oldFont);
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
            // 先释放子控件（含 _customInput），再销毁其使用的自创字体，绝不碰 Control.DefaultFont 或系统共享字体
            base.Dispose(disposing);
            if (disposing)
            {
                SafeDisposeOwnedFont(ref _customInputFont);
            }
        }

        public void UpdateState(
            CodexHealthStateSnapshot state,
            bool cliAvailable,
            List<CodexCatalogModel> allCatalog,
            CodexCatalogModel? selectedModel,
            string selectedFamily,
            bool showHidden)
        {
            _state = state;
            _cliAvailable = cliAvailable;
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

            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var smallFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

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

            float toolsY = splitToolsRow ? y + DarkPalette.Sf(36f, dpi) : y + DarkPalette.Sf(3f, dpi);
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
                ? toolsY + ctrlH + DarkPalette.Sf(10f, dpi)
                : y + DarkPalette.Sf(38f, dpi);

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

            int cols = width >= DarkPalette.S(940f, dpi) && _visibleModels.Count >= 5 ? 5
                : width >= DarkPalette.S(700f, dpi) ? 4
                : width >= DarkPalette.S(580f, dpi) ? 3
                : 2;
            // 行数不增加时尽量均分，避免 4 + 4 + 1 等孤立尾项。
            if (_visibleModels.Count > 0)
            {
                int rowsNeeded = (_visibleModels.Count + cols - 1) / cols;
                cols = (_visibleModels.Count + rowsNeeded - 1) / rowsNeeded;
            }
            float gridGap = DarkPalette.Sf(8f, dpi);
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

            using var titleFont = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("选择模型", titleFont, titleBrush, new RectangleF(0f, DarkPalette.Sf(7, dpi), DarkPalette.Sf(260f, dpi), DarkPalette.Sf(20f, dpi)), sfL);

            using var segReg = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            string hovFam = _hoveredTag.StartsWith("fam:", StringComparison.Ordinal) ? _hoveredTag[4..] : string.Empty;
            PaintSegmentedTrack(g, _familyTrackRect, _familySegments, _selectedFamily, hovFam, segReg, segBold, dpi);

            using var smallFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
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

            if (_modelCardRects.Count == 0)
            {
                var emptyRect = new RectangleF(0.5f, DarkPalette.Sf(44f, dpi), Width - 1f, DarkPalette.Sf(50f, dpi));
                DarkPalette.PaintBentoCard(g, emptyRect, dpi, hovered: false);
                using var mutFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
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
            bool latestProbeFailed = hv?.LatestProbe is { Succeeded: false } fp
                && (DateTimeOffset.Now - fp.ProbedAt).TotalMinutes <= CodexModelHealthView.ActiveProbeFreshMinutes;
            bool hasBaseline = _state.HasAnyBaselineForModel(model.Slug);
            Color familyCol = ResolveFamilyColor(model.Family);

            Color? customBg = selected
                ? (DarkPalette.Current.IsLight
                    ? DarkPalette.Blend(DarkPalette.Accent, DarkPalette.Surface, 0.08f)
                    : DarkPalette.Blend(DarkPalette.Accent, DarkPalette.SurfaceElevated, 0.16f))
                : null;

            DarkPalette.PaintBentoCard(g, rect, dpi, hovered: hovered || selected, customBg: customBg);
            Color surface = customBg ?? (hovered ? DarkPalette.SurfaceElevated : DarkPalette.Surface);

            float cardR = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
            if (selected)
            {
                using var selPen = new Pen(DarkPalette.PillActiveText, 1.35f);
                DarkPalette.DrawRoundedRect(g, selPen, rect, cardR);
            }

            float padX = DarkPalette.Sf(10f, dpi);
            float row1Y = rect.Y + DarkPalette.Sf(9f, dpi);
            float row1H = DarkPalette.Sf(19f, dpi);
            float rightEdge = rect.Right - padX;

            using var tagFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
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
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var fg = new SolidBrush(DarkPalette.ReadableText(DarkPalette.TextSecondary, bg.Color)))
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
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var fg = new SolidBrush(DarkPalette.ReadableText(DarkPalette.TextSecondary, bg.Color)))
                {
                    DarkPalette.FillRoundedRect(g, bg, tRect, DarkPalette.Sf(4f, dpi));
                    g.DrawString("基线", tagFont, fg, tRect, sfC);
                }
                rightEdge = tRect.Left - DarkPalette.Sf(5f, dpi);
            }

            bool hasLiveHealth = isProbingThis || level != CodexHealthLevel.Unknown || latestProbeFailed;
            Color dotCol = isProbingThis
                ? DarkPalette.CyanAccent
                : (latestProbeFailed && level == CodexHealthLevel.Unknown)
                    ? DarkPalette.DangerRed
                    : (hasLiveHealth ? ResolveHealthColor(level, isProbing: false) : DarkPalette.WithAlpha(familyCol, 195));

            float dotD = DarkPalette.Sf(6.5f, dpi);
            float dx = rect.X + padX;
            float dy = row1Y + (row1H - dotD) * 0.5f;
            using (var db = new SolidBrush(dotCol))
            {
                g.FillEllipse(db, dx, dy, dotD, dotD);
            }

            float nameX = dx + dotD + DarkPalette.Sf(7f, dpi);
            using var nameFont = DarkPalette.CreateUiPixelFont(13.5f, dpi, FontStyle.Bold);
            using var nameBrush = new SolidBrush(selected ? DarkPalette.PillActiveText : DarkPalette.TextPrimary);
            using var sfClip = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(model.DisplayName, nameFont, nameBrush, new RectangleF(nameX, row1Y, Math.Max(20f, rightEdge - nameX), row1H), sfClip);

            // 第 2 行：左「窗口 + 来源短标 · N 档」，右「统一状态简标」
            float row2Y = rect.Y + DarkPalette.Sf(33f, dpi);
            float row2H = DarkPalette.Sf(19f, dpi);

            long observedWin = hv?.Passive?.LatestContextWindow ?? 0;
            var (refWin, refSrc) = ResolveCatalogReferenceWindow(model);
            long dispWin = observedWin > 0 ? observedWin : refWin;
            ContextWindowSourceKind dispSrc = observedWin > 0 ? ContextWindowSourceKind.ObservedLog : refSrc;

            string winStr = dispWin > 0 ? FormatWindowK(dispWin) : "--";
            using var winFont = DarkPalette.CreateUiPixelFont(rect.Width >= DarkPalette.S(210, dpi) ? 13 : 12, dpi, FontStyle.Regular);
            using var subFont = DarkPalette.CreateUiPixelFont(rect.Width >= DarkPalette.S(210, dpi) ? 13 : 12, dpi);
            float winW = MeasureNoWrapWidth(g, winStr, winFont);

            // 容量和来源是属性。绿色与警示色只用于检测结果，选中态由蓝色边框标记。
            Color winCol = DarkPalette.TextSecondary;
            using (var wb = new SolidBrush(DarkPalette.ReadableText(winCol, surface)))
            {
                g.DrawString(winStr, winFont, wb, new RectangleF(rect.X + padX, row2Y, winW + 3f, row2H), sfClip);
            }

            string rightTag = string.Empty;
            Color rightTagCol = DarkPalette.TextMuted;
            if (isProbingThis)
            {
                rightTag = "检测中";
                rightTagCol = DarkPalette.CyanAccent;
            }
            else if (latestProbeFailed && level == CodexHealthLevel.Unknown)
            {
                rightTag = "执行失败";
                rightTagCol = DarkPalette.DangerRed;
            }
            else if (level == CodexHealthLevel.Degraded)
            {
                rightTag = ResolveHealthStatusLabel(CodexHealthLevel.Degraded);
                rightTagCol = DarkPalette.DangerRed;
            }
            else if (level == CodexHealthLevel.Suspected)
            {
                rightTag = ResolveHealthStatusLabel(CodexHealthLevel.Suspected);
                rightTagCol = DarkPalette.WarningAmber;
            }
            else if (hv?.LatestProbe is { Succeeded: true } lp)
            {
                if (IsInsufficientOnlyProbe(lp))
                {
                    rightTag = "数据不足";
                    rightTagCol = DarkPalette.TextMuted;
                }
                else
                {
                    rightTag = $"{ResolveHealthStatusLabel(lp.Verdict)}";
                    rightTagCol = ResolveContrastAccent(ResolveHealthColor(lp.Verdict, isProbing: false));
                }
            }
            else if (level == CodexHealthLevel.Healthy)
            {
                rightTag = ResolveHealthStatusLabel(CodexHealthLevel.Healthy);
                rightTagCol = ResolveContrastAccent(ResolveHealthColor(CodexHealthLevel.Healthy, isProbing: false));
            }

            float rightTagReserve = 0f;
            if (!string.IsNullOrEmpty(rightTag))
            {
                float rtw = MeasureNoWrapWidth(g, rightTag, winFont) + DarkPalette.Sf(4f, dpi);
                rightTagReserve = rtw + DarkPalette.Sf(4f, dpi);
                using var rtb = new SolidBrush(DarkPalette.ReadableText(rightTagCol, surface));
                using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(rightTag, winFont, rtb, new RectangleF(rect.Right - padX - rtw, row2Y, rtw, row2H), sfR);
            }

            string srcShort = dispWin > 0 ? $" {ResolveWindowSourceShortTag(dispSrc)}" : string.Empty;
            if (rect.Width < DarkPalette.S(215, dpi)) srcShort = srcShort.Replace("日志实测", "实测").Replace("目录标称", "标称");
            string lvSuffix = string.IsNullOrEmpty(rightTag) ? $"{srcShort} · {model.SupportedReasoningLevels.Count} 档" : srcShort;
            float lvX = rect.X + padX + winW + DarkPalette.Sf(3f, dpi);
            using (var sb = new SolidBrush(DarkPalette.ReadableText(DarkPalette.TextSecondary, surface)))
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
                tip = "重新同步 models_cache.json、config.toml 并重新检测 Codex CLI";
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
                tip = "展开或收起官方隐藏及历史旧版模型";
                return "hidden";
            }

            if (!_customBtnRect.IsEmpty && _customBtnRect.Contains(pt))
            {
                tip = "手动输入任意模型 slug 进行查看或检测";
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
                    CodexModelHealthView? hv = _state.TryGetModel(model.Slug);
                    long obs = hv?.Passive?.LatestContextWindow ?? 0;
                    var (refW, refSrc) = ResolveCatalogReferenceWindow(model);
                    string winInfo = obs > 0
                        ? $"日志实测窗口：{FormatWindowK(obs)} · {ResolveWindowSourceLabel(refSrc)}：{FormatWindowK(refW)}"
                        : $"{ResolveWindowSourceLabel(refSrc)}：{FormatWindowK(refW)}";
                    string lvs = string.Join(" / ", model.SupportedReasoningLevels);
                    tip = $"{model.DisplayName} ({model.Slug})\n系列：{model.Family}\n{winInfo}\n支持思考档位：{lvs}";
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
        private bool _cliAvailable;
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

        public void UpdateState(CodexHealthStateSnapshot state, bool cliAvailable, CodexCatalogModel? selectedModel, string selectedEffort)
        {
            _state = state;
            _cliAvailable = cliAvailable;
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

            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var titleBold = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var actionFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            float modelBadgeW = MeasureNoWrapWidth(g, CommandTitle, titleBold) + DarkPalette.Sf(12f, dpi);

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
            float iconReserve = (_state.IsAnyProbing || !_cliAvailable) ? 0f : DarkPalette.Sf(16f, dpi);
            float probeW = Math.Max(DarkPalette.Sf(146f, dpi), MeasureNoWrapWidth(g, probeText, actionFont) + iconReserve + DarkPalette.Sf(28f, dpi));
            float cancelW = _state.IsAnyProbing ? DarkPalette.Sf(58f, dpi) : 0f;
            float btnGap = DarkPalette.Sf(8f, dpi);
            float rightActionsW = probeW + (cancelW > 0 ? btnGap + cancelW : 0f);

            float effortLabelW = DarkPalette.Sf(62f, dpi);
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

        private string CommandTitle => _selectedModel is null ? "下次体检" : $"下次体检  ·  {_selectedModel.DisplayName}";

        private string BuildProbeText()
        {
            if (_state.IsAnyProbing)
            {
                double sec = _state.ProbingStartedAt.HasValue
                    ? Math.Max(0.0, (DateTimeOffset.Now - _state.ProbingStartedAt.Value).TotalSeconds)
                    : 0.0;
                return $"检测中 {sec.ToString("0.0", CultureInfo.InvariantCulture)}s";
            }

            if (!_cliAvailable)
            {
                return "未检测到 CLI";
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

            string modelName = CommandTitle;
            using var mFont = DarkPalette.CreateUiPixelFont(14, dpi, FontStyle.Bold);
            using var mBrush = new SolidBrush(DarkPalette.TextPrimary);
            float mx = padX;
            float mw = MeasureNoWrapWidth(g, modelName, mFont);
            g.DrawString(modelName, mFont, mBrush, new RectangleF(mx, padY, Math.Min(mw + DarkPalette.Sf(8f, dpi), Math.Max(40f, _probeBtnRect.Left - mx - DarkPalette.Sf(12f, dpi))), ctrlH), sfL);

            bool singleRow = Math.Abs(_effortTrackRect.Y - padY) < 4f;
            if (singleRow)
            {
                float sepX = _effortTrackRect.Left - DarkPalette.Sf(72f, dpi);
                using var sepPen = new Pen(DarkPalette.Border, 1f);
                g.DrawLine(sepPen, sepX, padY + DarkPalette.Sf(6f, dpi), sepX, padY + ctrlH - DarkPalette.Sf(6f, dpi));
            }

            using var lblFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var lblBrush = new SolidBrush(DarkPalette.TextMuted);
            float lblX = singleRow ? _effortTrackRect.Left - DarkPalette.Sf(60f, dpi) : padX;
            g.DrawString("思考档位", lblFont, lblBrush, new RectangleF(lblX, _effortTrackRect.Y, DarkPalette.Sf(56f, dpi), ctrlH), sfL);

            using var segReg = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            string hovEff = _hoveredTag.StartsWith("eff:", StringComparison.Ordinal) ? _hoveredTag[4..] : string.Empty;
            PaintSegmentedTrack(g, _effortTrackRect, _effortSegments, _selectedEffort, hovEff, segReg, segBold, dpi);

            PaintPrimaryActionButton(g, _probeBtnRect, BuildProbeText(), dpi);

            if (_state.IsAnyProbing && !_cancelBtnRect.IsEmpty)
            {
                using var cFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
                PaintSoftPillButton(g, _cancelBtnRect, "取消", cFont, active: false, hovered: _hoveredTag == "cancel", accent: DarkPalette.DangerRed, dpi, isDanger: true);
            }
        }

        private void PaintPrimaryActionButton(Graphics g, RectangleF rect, string text, int dpi)
        {
            if (rect.IsEmpty)
            {
                return;
            }

            bool disabled = _state.IsAnyProbing || _selectedModel is null || !_cliAvailable;
            bool hovered = _hoveredTag == "probe" && !disabled;
            float rad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using var font = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            if (disabled)
            {
                Color bgCol = _state.IsAnyProbing
                    ? DarkPalette.WithAlpha(DarkPalette.CyanAccent, DarkPalette.Current.IsLight ? 26 : 36)
                    : DarkPalette.SubtleBg;
                Color bdCol = _state.IsAnyProbing ? DarkPalette.CyanAccent : DarkPalette.Border;
                Color fgCol = _state.IsAnyProbing ? ResolveContrastAccent(DarkPalette.CyanAccent) : DarkPalette.TextMuted;
                using var bg = new SolidBrush(bgCol);
                using var bd = new Pen(bdCol, 1f);
                using var fg = new SolidBrush(fgCol);
                using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, bg, rect, rad);
                DarkPalette.DrawRoundedRect(g, bd, rect, rad);
                g.DrawString(text, font, fg, rect, sf);
                return;
            }

            Color fill = hovered ? DarkPalette.Blend(Color.White, DarkPalette.Accent, .10f) : DarkPalette.Accent;
            using var actionFill = new SolidBrush(fill);
            DarkPalette.FillRoundedRect(g, actionFill, rect, rad);
            Color fgColor = DarkPalette.TextOnFill(fill);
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
            string tag = HitTest(e.Location, out string tip, out bool clickable);
            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = clickable ? Cursors.Hand : Cursors.Default;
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
            if (!string.IsNullOrEmpty(_hoveredTag) || !string.IsNullOrEmpty(_lastTipTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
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

            string tag = HitTest(e.Location, out _, out bool clickable);
            if (!clickable)
            {
                return;
            }

            if (tag == "probe" && !_state.IsAnyProbing && _selectedModel is not null && _cliAvailable)
            {
                ProbeClicked?.Invoke();
            }
            else if (tag == "cancel")
            {
                CancelProbeClicked?.Invoke();
            }
            else if (tag.StartsWith("eff:", StringComparison.Ordinal))
            {
                EffortSelected?.Invoke(tag[4..]);
            }
        }

        private string HitTest(Point pt, out string tip, out bool clickable)
        {
            tip = string.Empty;
            clickable = false;

            foreach (var (key, _, rect) in _effortSegments)
            {
                if (rect.Contains(pt))
                {
                    tip = $"切换当前查看、基线管理与体检目标的思考档位为 {key}";
                    clickable = true;
                    return $"eff:{key}";
                }
            }

            if (!_probeBtnRect.IsEmpty && _probeBtnRect.Contains(pt))
            {
                if (!_cliAvailable)
                {
                    tip = "未检测到可用的 Codex CLI（codex.exe），请先安装后点击顶部「重新检测 CLI」";
                    clickable = false;
                    return "probe_disabled_cli";
                }

                if (_state.IsAnyProbing)
                {
                    tip = $"正在无痕探测 {_state.ProbingModelName} ({_state.ProbingEffort})...";
                    clickable = false;
                    return "probe_busy";
                }

                tip = $"立即对 {_selectedModel?.DisplayName} ({_selectedEffort}) 发起一次联网体检（会联网并可能消耗额度）";
                clickable = _selectedModel is not null;
                return "probe";
            }

            if (_state.IsAnyProbing && !_cancelBtnRect.IsEmpty && _cancelBtnRect.Contains(pt))
            {
                tip = "立即中止当前 codex.exe 探测进程";
                clickable = true;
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
            bool cliAvailable,
            CodexCatalogModel? selectedModel,
            string selectedEffort,
            CodexModelHealthView? healthView,
            CodexFullBloodBaseline? baseline,
            bool isExactBaseline,
            CodexCatalogModel? reportCatalogModel,
            CodexModelHealthView? reportHealthView,
            CodexFullBloodBaseline? reportBaseline,
            bool isReportExactBaseline,
            CodexProbeResult? activeReport,
            bool isReplay)
        {
            _reportCard.UpdateState(
                state,
                cliAvailable,
                selectedModel,
                selectedEffort,
                healthView,
                reportCatalogModel,
                reportHealthView,
                reportBaseline,
                isReportExactBaseline,
                activeReport,
                isReplay);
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

    // ==================== 区块 3A：主动微探针诊断报告卡 ====================

    private sealed class ActiveProbeReportCard : Control
    {
        private readonly ThemedToolTip _toolTip;

        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private bool _cliAvailable;
        private CodexCatalogModel? _selectedModel;
        private string _selectedEffort = "medium";
        private CodexModelHealthView? _selectedHealthView;
        private CodexCatalogModel? _reportModel;
        private CodexModelHealthView? _reportHealthView;
        private CodexFullBloodBaseline? _reportBaseline;
        private bool _isReportExactBaseline;
        private CodexProbeResult? _report;
        private bool _isReplay;
        private bool _rawExpanded;

        private RectangleF _replayBannerRect = RectangleF.Empty;
        private RectangleF _returnLatestRect = RectangleF.Empty;
        private RectangleF _retryRect = RectangleF.Empty;
        private RectangleF _rawToggleRect = RectangleF.Empty;
        private RectangleF _windowKpiRect = RectangleF.Empty;
        private RectangleF _thinkKpiRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;
        private string _lastTipTag = string.Empty;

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
            bool cliAvailable,
            CodexCatalogModel? selectedModel,
            string selectedEffort,
            CodexModelHealthView? selectedHealthView,
            CodexCatalogModel? reportModel,
            CodexModelHealthView? reportHealthView,
            CodexFullBloodBaseline? reportBaseline,
            bool isReportExactBaseline,
            CodexProbeResult? report,
            bool isReplay)
        {
            bool changed = !ReferenceEquals(_report, report);
            _state = state;
            _cliAvailable = cliAvailable;
            _selectedModel = selectedModel;
            _selectedEffort = selectedEffort;
            _selectedHealthView = selectedHealthView;
            _reportModel = reportModel;
            _reportHealthView = reportHealthView;
            _reportBaseline = reportBaseline;
            _isReportExactBaseline = isReportExactBaseline;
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
            float replayBannerH = (_isReplay && _report is not null) ? 40f : 0f;
            if (_report is null)
            {
                baseH = 312f;
            }
            else if (!_report.Succeeded)
            {
                using var bitmap = new Bitmap(1, 1);
                using var measure = Graphics.FromImage(bitmap);
                DarkPalette.ConfigureHighQuality(measure);
                float failureH = LayoutFailureText(measure, _report, DarkPalette.Sf(20, dpi), 0,
                    availableWidth - DarkPalette.Sf(40, dpi), dpi, draw: false);
                baseH = 32f + replayBannerH + failureH * 96f / dpi;
            }
            else
            {
                bool twoByTwo = availableWidth < DarkPalette.S(480f, dpi);
                float kpiH = twoByTwo ? 144f : 76f;
                float rawH = _rawExpanded ? 92f : 0f;
                using var measureBitmap = new Bitmap(1, 1);
                using var measure = Graphics.FromImage(measureBitmap);
                DarkPalette.ConfigureHighQuality(measure);
                float headingH = LayoutResultHeading(measure, _report, DarkPalette.Sf(20, dpi), 0,
                    availableWidth - DarkPalette.Sf(40, dpi), dpi, draw: false) * 96f / dpi;
                baseH = 16f + headingH + replayBannerH + kpiH + 138f + 48f + rawH;
            }

            float shadowPad = DarkPalette.Current.IsLight ? 3f : 0f;
            return DarkPalette.S(baseH + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _replayBannerRect = RectangleF.Empty;
            _returnLatestRect = RectangleF.Empty;
            _retryRect = RectangleF.Empty;
            _rawToggleRect = RectangleF.Empty;
            _windowKpiRect = RectangleF.Empty;
            _thinkKpiRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            float padX = DarkPalette.Sf(20f, dpi);
            float contentW = Math.Max(160f, Width - padX * 2f);
            float y = DarkPalette.Sf(16f, dpi);

            if (_report is null)
            {
                PaintEmptyState(g, padX, y, contentW, dpi);
                return;
            }

            if (_isReplay)
            {
                y = PaintReplayBanner(g, padX, y, contentW, dpi);
            }

            if (!_report.Succeeded)
            {
                PaintFailedState(g, padX, y, contentW, dpi);
                return;
            }

            PaintSucceededState(g, padX, y, contentW, dpi);
        }

        private float PaintReplayBanner(Graphics g, float padX, float y, float contentW, int dpi)
        {
            CodexProbeResult r = _report!;
            float bannerH = DarkPalette.Sf(30f, dpi);
            _replayBannerRect = new RectangleF(padX, y, contentW, bannerH);

            Color accent = DarkPalette.PillActiveText;
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 20 : 28)))
            using (var bd = new Pen(DarkPalette.WithAlpha(accent, 125), 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, _replayBannerRect, DarkPalette.Sf(7f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, _replayBannerRect, DarkPalette.Sf(7f, dpi));
            }

            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var badgeFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var infoFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            const string tag = "历史回放";
            float tagW = MeasureNoWrapWidth(g, tag, badgeFont) + DarkPalette.Sf(12f, dpi);
            float tagH = DarkPalette.Sf(18f, dpi);
            var tagRect = new RectangleF(_replayBannerRect.X + DarkPalette.Sf(8f, dpi), y + (bannerH - tagH) * 0.5f, tagW, tagH);
            PaintStatusBadge(g, tagRect, tag, accent, badgeFont, dpi, pillRadius: false);

            float btnH = DarkPalette.Sf(22f, dpi);
            float btnW = MeasureNoWrapWidth(g, "返回最新", btnFont) + DarkPalette.Sf(16f, dpi);
            _returnLatestRect = new RectangleF(_replayBannerRect.Right - DarkPalette.Sf(6f, dpi) - btnW, y + (bannerH - btnH) * 0.5f, btnW, btnH);
            PaintSoftPillButton(g, _returnLatestRect, "返回最新", btnFont, active: true, hovered: _hoveredTag == "return", accent: accent, dpi);

            string modelDisp = _reportModel?.DisplayName ?? CodexConfigInspector.FormatFriendlyModelName(r.RequestedModel);
            string modelPart = string.Equals(modelDisp, r.RequestedModel, StringComparison.OrdinalIgnoreCase)
                ? modelDisp
                : $"{modelDisp} ({r.RequestedModel})";
            string bannerText = $"{modelPart} · {r.ConfiguredEffort} 档 · {r.ProbedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            float infoX = tagRect.Right + DarkPalette.Sf(8f, dpi);
            float infoW = Math.Max(40f, _returnLatestRect.Left - DarkPalette.Sf(8f, dpi) - infoX);
            using (var ib = new SolidBrush(DarkPalette.TextPrimary))
            {
                g.DrawString(bannerText, infoFont, ib, new RectangleF(infoX, y, infoW, bannerH), sfL);
            }

            return y + bannerH + DarkPalette.Sf(10f, dpi);
        }

        private void PaintEmptyState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("主动微探针诊断报告", titleFont, titleBrush, new RectangleF(padX, y, contentW, DarkPalette.Sf(22f, dpi)), sfL);

            y += DarkPalette.Sf(34f, dpi);
            string disp = _selectedModel?.DisplayName ?? (_selectedModel?.Slug ?? "Codex");
            string slug = _selectedModel?.Slug ?? string.Empty;
            var (refWin, refSrc) = ResolveCatalogReferenceWindow(_selectedModel, slug);
            long obsWin = _selectedHealthView?.Passive?.LatestContextWindow ?? 0;
            int levelCount = _selectedModel?.SupportedReasoningLevels.Count ?? 0;
            Color famCol = ResolveFamilyColor(_selectedModel?.Family ?? "其他");

            float iconR = DarkPalette.Sf(38f, dpi);
            float cx = Width * 0.5f;
            var circle = new RectangleF(cx - iconR * 0.5f, y + DarkPalette.Sf(10f, dpi), iconR, iconR);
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
            using var hFont = DarkPalette.CreateUiPixelFont(13.4f, dpi, FontStyle.Bold);
            using var hBrush = new SolidBrush(DarkPalette.TextPrimary);
            string readyTitle = _cliAvailable ? $"{disp} · {_selectedEffort} 档就绪" : $"{disp} · 当前无实测记录";
            g.DrawString(readyTitle, hFont, hBrush, new RectangleF(padX, ty, contentW, DarkPalette.Sf(22f, dpi)), sfC);

            ty += DarkPalette.Sf(24f, dpi);
            using var specFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
            using var specBrush = new SolidBrush(DarkPalette.PillActiveText);
            string winLine = obsWin > 0
                ? $"日志实测窗口 {FormatWindowK(obsWin)}  ·  {ResolveWindowSourceLabel(refSrc)} {FormatWindowK(refWin)}"
                : $"{ResolveWindowSourceLabel(refSrc)} {FormatWindowK(refWin)}  ·  支持 {levelCount} 档思考";
            g.DrawString($"模型 ID: {slug}  ·  {winLine}", specFont, specBrush, new RectangleF(padX, ty, contentW, DarkPalette.Sf(20f, dpi)), sfC);

            ty += DarkPalette.Sf(28f, dpi);
            using var guideBrush = new SolidBrush(DarkPalette.TextSecondary);
            string guide = _state.IsAnyProbing
                ? $"正在无痕探测 {_state.ProbingModelName} ({_state.ProbingEffort})，通常 5-10 秒返回结果..."
                : !_cliAvailable
                    ? "未检测到 Codex CLI，暂无法发起主动检测。\n您仍可浏览本地日志分析和历史结果。"
                    : "本地分析免费，手动体检会联网并可能消耗额度。\n单次结果仅供参考，可在下方趋势面板横向对比多次结果。";
            g.DrawString(guide, specFont, guideBrush, new RectangleF(padX + DarkPalette.Sf(12f, dpi), ty, contentW - DarkPalette.Sf(24f, dpi), DarkPalette.Sf(44f, dpi)), sfC);
        }

        private void PaintFailedState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            float iconS = DarkPalette.Sf(36f, dpi);
            var iconRect = new RectangleF(padX, y, iconS, iconS);
            using (var bg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.DangerRed, 36)))
            using (var bd = new Pen(DarkPalette.WithAlpha(DarkPalette.DangerRed, 150), 1.1f))
            {
                DarkPalette.FillRoundedRect(g, bg, iconRect, DarkPalette.Sf(10f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, iconRect, DarkPalette.Sf(10f, dpi));
            }
            using (var ef = DarkPalette.CreateUiPixelFont(15.5f, dpi, FontStyle.Bold))
            using (var eb = new SolidBrush(DarkPalette.DangerRed))
            using (var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("!", ef, eb, iconRect, sfC);
            }

            // 右上角操作：重试按钮（严格受 CLI 门控；回放横幅已独立提供「返回最新」按钮）
            using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            float btnH = DarkPalette.Sf(26f, dpi);
            float rx = padX + contentW;

            float retryW = DarkPalette.Sf(64f, dpi);
            bool retryDisabled = !_cliAvailable || _state.IsAnyProbing;
            _retryRect = new RectangleF(rx - retryW, y + DarkPalette.Sf(4f, dpi), retryW, btnH);
            PaintSoftPillButton(g, _retryRect, "重试", btnFont, active: false, hovered: !retryDisabled && _hoveredTag == "retry", accent: DarkPalette.DangerRed, dpi, isDanger: true, disabled: retryDisabled);
            LayoutFailureText(g, _report!, padX, y, contentW, dpi, draw: true);
        }

        private float LayoutFailureText(Graphics g, CodexProbeResult r, float padX, float y, float contentW, int dpi, bool draw)
        {
            float S(float value) => DarkPalette.Sf(value, dpi);
            using var wrap = new StringFormat(StringFormat.GenericTypographic);
            float Measure(string text, Font font, float width) =>
                (float)Math.Ceiling(g.MeasureString(text, font, Math.Max(1, (int)width), wrap).Height) + S(3);
            using var titleFont = DarkPalette.CreateUiPixelFont(15, dpi, FontStyle.Bold);
            using var metaFont = DarkPalette.CreateUiPixelFont(13, dpi);
            using var errFont = DarkPalette.CreateMonoPixelFont(13, dpi);
            using var errorInk = new SolidBrush(ResolveContrastAccent(DarkPalette.DangerRed));
            using var secondary = new SolidBrush(DarkPalette.TextSecondary);
            using var primary = new SolidBrush(DarkPalette.TextPrimary);

            float tx = padX + S(48);
            float titleW = Math.Max(S(80), contentW - S(48 + 64 + 12));
            string title = $"执行失败  ·  {(_isReplay ? "历史体检" : "上次体检")}  ·  {r.ConfiguredEffort} 档";
            string model = _reportModel?.DisplayName ?? CodexConfigInspector.FormatFriendlyModelName(r.RequestedModel);
            string meta = $"{model}  ·  {r.ProbedAt.ToLocalTime():MM-dd HH:mm:ss}  ·  {r.ChannelLabel}  ·  耗时 {FormatElapsedSeconds(r.ElapsedMs)}";
            string reason = string.IsNullOrWhiteSpace(r.ErrorMessage)
                ? "探针进程未返回有效结果，请检查网络连接、代理设置或 Codex 登录状态。"
                : r.ErrorMessage;
            float titleH = Math.Max(S(22), Measure(title, titleFont, titleW));
            float metaH = Measure(meta, metaFont, titleW);
            float labelY = y + titleH + metaH + S(14);
            float boxH = Math.Max(S(64), Measure(reason, errFont, contentW - S(24)) + S(20));
            var box = new RectangleF(padX, labelY + S(24), contentW, boxH);
            if (draw)
            {
                g.DrawString(title, titleFont, errorInk, new RectangleF(tx, y, titleW, titleH), wrap);
                g.DrawString(meta, metaFont, secondary, new RectangleF(tx, y + titleH, titleW, metaH), wrap);
                g.DrawString("失败原因  ·  本次未计入评分", metaFont, secondary, new RectangleF(padX, labelY, contentW, S(20)), wrap);
                using var bg = new SolidBrush(DarkPalette.SubtleBg);
                using var line = new Pen(DarkPalette.WithAlpha(DarkPalette.DangerRed, 100), 1f);
                DarkPalette.FillRoundedRect(g, bg, box, S(8));
                DarkPalette.DrawRoundedRect(g, line, box, S(8));
                g.DrawString(reason, errFont, primary, RectangleF.Inflate(box, -S(12), -S(10)), wrap);
            }
            return box.Bottom - y;
        }

        private static (long Tokens, ContextWindowSourceKind Source, string ValueText, string SubText, string? SourceTag, Color SourceColor, long RefWin, ContextWindowSourceKind RefSrc, long LogObsWin, long BaselineWin)
            ResolveReportContextWindow(
                CodexProbeResult report,
                CodexCatalogModel? reportCatalogModel,
                CodexModelHealthView? reportHealthView,
                CodexFullBloodBaseline? reportBaseline,
                bool isReplay)
        {
            long refWin = 0;
            ContextWindowSourceKind refSrc = ContextWindowSourceKind.Unknown;
            if (reportCatalogModel is { IsFromCache: true, ContextWindowTokens: > 0 })
            {
                refWin = reportCatalogModel.ContextWindowTokens;
                refSrc = ContextWindowSourceKind.CatalogNominal;
            }
            else if (reportCatalogModel is { ContextWindowTokens: > 0 })
            {
                refWin = reportCatalogModel.ContextWindowTokens;
                refSrc = ContextWindowSourceKind.DefaultEstimate;
            }
            else if (!isReplay && !string.IsNullOrWhiteSpace(report.RequestedModel))
            {
                long est = ModelPricingService.GetDefaultContextWindow(report.RequestedModel, "OpenAI");
                if (est > 0)
                {
                    refWin = est;
                    refSrc = ContextWindowSourceKind.DefaultEstimate;
                }
            }

            long probeObsWin = report.ObservedContextWindow;
            long logObsWin = reportHealthView?.Passive?.LatestContextWindow ?? 0;
            long baselineWin = reportBaseline?.ContextWindowTokens ?? 0;

            if (probeObsWin > 0)
            {
                string sub = refWin > 0
                    ? $"{ResolveWindowSourceShortTag(refSrc)} {FormatWindowK(refWin)}"
                    : baselineWin > 0
                        ? $"基线参考 {FormatWindowK(baselineWin)}"
                        : "探针实测上报";
                return (
                    probeObsWin,
                    ContextWindowSourceKind.ObservedLog,
                    FormatWindowK(probeObsWin),
                    sub,
                    ResolveWindowSourceShortTag(ContextWindowSourceKind.ObservedLog),
                    ResolveWindowSourceColor(ContextWindowSourceKind.ObservedLog),
                    refWin,
                    refSrc,
                    logObsWin,
                    baselineWin);
            }

            if (logObsWin > 0)
            {
                string sub = refWin > 0
                    ? $"{ResolveWindowSourceShortTag(refSrc)} {FormatWindowK(refWin)}"
                    : "来自同模型会话日志";
                return (
                    logObsWin,
                    ContextWindowSourceKind.ObservedLog,
                    FormatWindowK(logObsWin),
                    sub,
                    ResolveWindowSourceShortTag(ContextWindowSourceKind.ObservedLog),
                    ResolveWindowSourceColor(ContextWindowSourceKind.ObservedLog),
                    refWin,
                    refSrc,
                    logObsWin,
                    baselineWin);
            }

            if (refWin > 0 && refSrc == ContextWindowSourceKind.CatalogNominal)
            {
                string sub = baselineWin > 0
                    ? $"基线 {FormatWindowK(baselineWin)}"
                    : ResolveWindowSourceLabel(ContextWindowSourceKind.CatalogNominal);
                return (
                    refWin,
                    ContextWindowSourceKind.CatalogNominal,
                    FormatWindowK(refWin),
                    sub,
                    ResolveWindowSourceShortTag(ContextWindowSourceKind.CatalogNominal),
                    ResolveWindowSourceColor(ContextWindowSourceKind.CatalogNominal),
                    refWin,
                    refSrc,
                    logObsWin,
                    baselineWin);
            }

            if (baselineWin > 0)
            {
                string sub = refWin > 0
                    ? $"{ResolveWindowSourceShortTag(refSrc)} {FormatWindowK(refWin)}"
                    : "来自同模型个人基线";
                return (
                    baselineWin,
                    ContextWindowSourceKind.CatalogNominal,
                    FormatWindowK(baselineWin),
                    sub,
                    "基线参考",
                    DarkPalette.PillActiveText,
                    refWin,
                    refSrc,
                    logObsWin,
                    baselineWin);
            }

            if (refWin > 0)
            {
                return (
                    refWin,
                    refSrc,
                    FormatWindowK(refWin),
                    ResolveWindowSourceLabel(refSrc),
                    ResolveWindowSourceShortTag(refSrc),
                    ResolveWindowSourceColor(refSrc),
                    refWin,
                    refSrc,
                    logObsWin,
                    baselineWin);
            }

            return (
                0,
                ContextWindowSourceKind.Unknown,
                "未报告",
                "未报告 / 未知",
                "未知",
                DarkPalette.TextMuted,
                refWin,
                refSrc,
                logObsWin,
                baselineWin);
        }

        // 只去掉已经在状态、得分或数值区展示的固定片段。保留自定义结论、告警和未报告提示。
        private static string ResultNote(CodexProbeResult report)
        {
            string label = ResolveProbeStatusLabel(report);
            var pieces = new List<string>();
            if (!IsInsufficientOnlyProbe(report))
            {
                foreach (string part in (report.Headline ?? string.Empty).Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part == label || (part == "状态满血" && report.Verdict == CodexHealthLevel.Healthy)) continue;
                    if (part == $"{report.PassedChecks}/{report.TotalChecks} 通过" ||
                        part == $"思考 {report.ReasoningTokens} tok" || part == $"思考 {report.ReasoningTokens:N0} tok") continue;
                    pieces.Add(part);
                }
            }
            if (IsAlertWithUnreportedReasoning(report))
                pieces.Add("窗口或路由已检出异常，推理用量未报告");
            else if (IsExplicitZeroReasoning(report) && ResolveEffectiveProbeVerdict(report) == CodexHealthLevel.Degraded)
                pieces.Add("推理用量明确报告为 0");
            return string.Join(" · ", pieces);
        }

        // 标题、档位、时间及原因共用一次排版规则，测量与绘制使用相同的可用宽度。
        private float LayoutResultHeading(Graphics g, CodexProbeResult r, float padX, float y, float contentW, int dpi, bool draw)
        {
            float S(float value) => DarkPalette.Sf(value, dpi);
            float x = padX + S(48);
            string status = ResolveProbeStatusLabel(r);
            bool stale = !_isReplay && (DateTimeOffset.Now - r.ProbedAt).TotalMinutes > CodexModelHealthView.ActiveProbeFreshMinutes;
            string kind = _isReplay ? "历史体检" : "上次体检";
            string title = $"{kind}  ·  {r.ConfiguredEffort} 档";
            string detail = $"{r.RequestedModel}  ·  {r.ProbedAt.ToLocalTime():MM-dd HH:mm}{(stale ? "（较早）" : "")}  ·  {r.ChannelLabel}";
            string score = $"{r.PassedChecks}/{r.TotalChecks}";
            string scoreLabel = r.PassedChecks == r.TotalChecks ? "逻辑题通过" : "逻辑题未全过";
            using var statusFont = DarkPalette.CreateUiPixelFont(16, dpi, FontStyle.Bold);
            using var titleFont = DarkPalette.CreateUiPixelFont(14, dpi, FontStyle.Bold);
            using var captionFont = DarkPalette.CreateUiPixelFont(13, dpi);
            using var scoreFont = DarkPalette.CreateUiPixelFont(20, dpi, FontStyle.Bold);
            using var left = new StringFormat(StringFormat.GenericTypographic)
                { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var right = new StringFormat(left) { Alignment = StringAlignment.Far };
            using var wrap = new StringFormat(StringFormat.GenericTypographic);
            using var main = new SolidBrush(DarkPalette.TextPrimary);
            using var dim = new SolidBrush(DarkPalette.TextSecondary);
            using var verdict = new SolidBrush(ResolveContrastAccent(ResolveProbeStatusColor(r)));
            float scoreLabelW = MeasureNoWrapWidth(g, scoreLabel, captionFont) + S(5);
            float scoreW = MeasureNoWrapWidth(g, score, scoreFont) + S(5);
            float statusW = MeasureNoWrapWidth(g, status, statusFont) + S(14);
            float titleW = MeasureNoWrapWidth(g, title, titleFont) + S(6);
            float scoreX = x + statusW + titleW + S(12);
            float end = padX + contentW;
            bool inline = scoreX + scoreW + scoreLabelW + S(6) <= end;
            float reserve = inline ? 0 : Math.Max(scoreW, scoreLabelW) + S(12);
            float avail = Math.Max(S(60), end - reserve - x);
            if (draw)
            {
                g.DrawString(status, statusFont, verdict, new RectangleF(x, y, statusW, S(23)), left);
                g.DrawString(title, titleFont, main, new RectangleF(x + statusW, y, Math.Max(1, avail - statusW), S(23)), left);
                if (inline)
                {
                    using var sep = new Pen(DarkPalette.Border, 1);
                    g.DrawLine(sep, scoreX - S(10), y + S(4), scoreX - S(10), y + S(20));
                    g.DrawString(score, scoreFont, main, new RectangleF(scoreX, y - S(2), scoreW, S(25)), left);
                    g.DrawString(scoreLabel, captionFont, dim, new RectangleF(scoreX + scoreW + S(4), y, scoreLabelW, S(23)), left);
                }
                else
                {
                    g.DrawString(score, scoreFont, main, new RectangleF(end - scoreW, y - S(2), scoreW, S(25)), right);
                    g.DrawString(scoreLabel, captionFont, dim, new RectangleF(end - scoreLabelW, y + S(24), scoreLabelW, S(18)), right);
                }
            }
            float textH = Math.Max(S(18), (float)Math.Ceiling(g.MeasureString(detail, captionFont, (int)avail, wrap).Height) + S(2));
            if (draw) g.DrawString(detail, captionFont, dim, new RectangleF(x, y + S(24), avail, textH), wrap);
            float used = S(24) + textH;
            string note = ResultNote(r);
            if (!string.IsNullOrWhiteSpace(note))
            {
                float noteH = (float)Math.Ceiling(g.MeasureString(note, captionFont, (int)contentW, wrap).Height) + S(3);
                if (draw) g.DrawString(note, captionFont, verdict, new RectangleF(padX, y + used + S(5), contentW, noteH), wrap);
                used += noteH + S(5);
            }
            return used + S(10);
        }

        private void PaintSucceededState(Graphics g, float padX, float y, float contentW, int dpi)
        {
            CodexProbeResult r = _report!;
            // 状态沿用原始报告，标题与统计值分别绘制。
            bool alertWithNoReason = IsAlertWithUnreportedReasoning(r);
            bool unreportedReason = IsReasoningUnreported(r);
            bool explicitZeroReason = IsExplicitZeroReasoning(r);
            CodexHealthLevel effectiveVerdict = ResolveEffectiveProbeVerdict(r);
            Color verdictCol = ResolveHealthColor(effectiveVerdict, isProbing: false);
            // 本行只负责状态图标，文字由 LayoutResultHeading 排版。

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

            // 1. 顶部光晕摘要头
            float iconS = DarkPalette.Sf(36f, dpi);
            var iconRect = new RectangleF(padX, y + DarkPalette.Sf(2f, dpi), iconS, iconS);
            using (var ibg = new SolidBrush(DarkPalette.WithAlpha(verdictCol, DarkPalette.Current.IsLight ? 30 : 40)))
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
                if (effectiveVerdict == CodexHealthLevel.Healthy)
                {
                    PointF[] chk =
                    [
                        new(cx - iconS * 0.22f, cy + iconS * 0.02f),
                        new(cx - iconS * 0.04f, cy + iconS * 0.19f),
                        new(cx + iconS * 0.24f, cy - iconS * 0.16f)
                    ];
                    g.DrawLines(vPen, chk);
                }
                else if (effectiveVerdict == CodexHealthLevel.Degraded)
                {
                    float d = iconS * 0.19f;
                    g.DrawLine(vPen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(vPen, cx + d, cy - d, cx - d, cy + d);
                }
                else if (effectiveVerdict == CodexHealthLevel.Unknown)
                {
                    using var qf = DarkPalette.CreateUiPixelFont(15.0f, dpi, FontStyle.Bold);
                    using var qb = new SolidBrush(ResolveContrastAccent(verdictCol));
                    g.DrawString("?", qf, qb, iconRect, sfC);
                }
                else
                {
                    g.DrawLine(vPen, cx, cy - iconS * 0.21f, cx, cy + iconS * 0.06f);
                    float dotR = DarkPalette.Sf(2.4f, dpi);
                    using var db = new SolidBrush(verdictCol);
                    g.FillEllipse(db, cx - dotR * 0.5f, cy + iconS * 0.16f - dotR * 0.5f, dotR, dotR);
                }
            }

            y += LayoutResultHeading(g, r, padX, y, contentW, dpi, draw: true);

            // 2. 横向 4 列 KPI 指标带
            using (var linePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(linePen, padX, y, padX + contentW, y);
            }

            double thinkPct = r.OutputTokens > 0 ? Math.Clamp((double)r.ReasoningTokens / r.OutputTokens * 100.0, 0.0, 100.0) : 0.0;
            string thinkNum;
            string thinkUnit;
            string thinkSub;
            Color thinkCol;
            if (unreportedReason)
            {
                thinkNum = "未报告";
                thinkUnit = string.Empty;
                thinkSub = "缺少推理字段";
                thinkCol = DarkPalette.TextMuted;
            }
            else if (explicitZeroReason)
            {
                thinkNum = "0";
                thinkUnit = " tok";
                thinkSub = r.UsedBaselineComparison && _reportBaseline is { ReferenceProbeReasoningTokens: > 0 }
                    ? $"明确报告 0 · 基线 {_reportBaseline.ReferenceProbeReasoningTokens}"
                    : "明确报告为 0（告警）";
                thinkCol = DarkPalette.DangerRed;
            }
            else
            {
                thinkNum = r.ReasoningTokens.ToString("N0", CultureInfo.InvariantCulture);
                thinkUnit = " tok";
                thinkSub = r.UsedBaselineComparison && r.ReasoningRatioVsBaseline.HasValue
                    ? $"基线 {r.ReasoningRatioVsBaseline.Value * 100.0:0}%"
                    : (r.OutputTokens > 0 ? $"占总输出 {thinkPct:0}%" : "无输出");
                thinkCol = DarkPalette.AccentThink;
            }

            string elapsedVal = (r.ElapsedMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            string elapsedSub = _isReportExactBaseline && _reportBaseline is { ReferenceElapsedMs: >= 500 } eb
                ? $"基线 {FormatElapsedSeconds(eb.ReferenceElapsedMs)}"
                : $"总输出 {r.OutputTokens} tok";

            long uncachedIn = Math.Max(0, r.InputTokens - r.CachedInputTokens);
            string cacheVal = FormatCompactTokens(r.CachedInputTokens);
            string cacheSub = $"新入 {FormatCompactTokens(uncachedIn)} tok";

            // [P0-05] 上下文窗口：严格按报告自身模型独立查询，绝不借用左侧选中模型的数据
            var winInfo = ResolveReportContextWindow(r, _reportModel, _reportHealthView, _reportBaseline, _isReplay);
            string winVal = winInfo.ValueText;
            string winSub = winInfo.SubText;
            Color winValCol = winInfo.SourceColor == DarkPalette.WarningAmber
                ? ResolveContrastAccent(winInfo.SourceColor) : DarkPalette.TextPrimary;

            (string Label, string Num, string Unit, string Sub, Color Col, string? SourceTag, Color? SourceTagCol)[] kpis =
            [
                ("推理用量", thinkNum, thinkUnit, thinkSub, ResolveContrastAccent(thinkCol), null, null),
                ("往返耗时", elapsedVal, " s", elapsedSub, DarkPalette.TextPrimary, null, null),
                ("命中缓存", cacheVal, r.CachedInputTokens > 0 ? "" : " tok", cacheSub, r.CachedInputTokens > 0 ? ResolveContrastAccent(DarkPalette.CacheHigh) : DarkPalette.TextSecondary, null, null),
                ("上下文窗口", winVal, "", winSub, winValCol, winInfo.SourceTag, winInfo.SourceColor)
            ];

            bool twoByTwo = Width < DarkPalette.S(480f, dpi);
            int cols = twoByTwo ? 2 : 4;
            float cellW = contentW / cols;
            float cellH = DarkPalette.Sf(72f, dpi);

            using var klFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var kvFont = DarkPalette.CreateUiPixelFont(17.0f, dpi, FontStyle.Bold);
            using var kvSmallFont = DarkPalette.CreateUiPixelFont(14.0f, dpi, FontStyle.Bold);
            using var kuFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var ksFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var srcTagFont = DarkPalette.CreateUiPixelFont(12f, dpi);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);

            for (int i = 0; i < kpis.Length; i++)
            {
                int row = i / cols;
                int col = i % cols;
                float cx = padX + col * cellW;
                float cy = y + row * cellH;
                float innerPad = col > 0 ? DarkPalette.Sf(10f, dpi) : 0f;
                var cellRect = new RectangleF(cx, cy, cellW, cellH);

                if (i == 0) _thinkKpiRect = cellRect;
                else if (i == 3) _windowKpiRect = cellRect;

                if (col > 0)
                {
                    using var vPen = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(vPen, cx, cy + DarkPalette.Sf(12f, dpi), cx, cy + cellH - DarkPalette.Sf(10f, dpi));
                }

                float tx2 = cx + innerPad;
                float tw2 = Math.Max(30f, cellW - innerPad - (col == cols - 1 ? 0f : DarkPalette.Sf(5f, dpi)));

                float lblW = MeasureNoWrapWidth(g, kpis[i].Label, klFont);
                g.DrawString(kpis[i].Label, klFont, mutBrush, new RectangleF(tx2, cy + DarkPalette.Sf(7f, dpi), Math.Min(tw2, lblW + 4f), DarkPalette.Sf(17f, dpi)), sfL);

                if (!string.IsNullOrEmpty(kpis[i].SourceTag) && kpis[i].SourceTagCol.HasValue)
                {
                    float stW = MeasureNoWrapWidth(g, kpis[i].SourceTag!, srcTagFont) + DarkPalette.Sf(9f, dpi);
                    float stX = tx2 + lblW + DarkPalette.Sf(5f, dpi);
                    if (stX + stW <= cx + cellW - DarkPalette.Sf(4f, dpi))
                    {
                        PaintSourceLabel(g, new RectangleF(stX, cy + DarkPalette.Sf(6.5f, dpi), stW, DarkPalette.Sf(17f, dpi)), kpis[i].SourceTag!, srcTagFont, dpi, kpis[i].SourceTagCol!.Value);
                    }
                }

                Font valFontUse = kpis[i].Num == "未报告" ? kvSmallFont : kvFont;
                float numW = MeasureNoWrapWidth(g, kpis[i].Num, valFontUse);
                using (var vb = new SolidBrush(kpis[i].Col))
                {
                    g.DrawString(kpis[i].Num, valFontUse, vb, new RectangleF(tx2, cy + DarkPalette.Sf(25f, dpi), Math.Min(tw2, numW + 4f), DarkPalette.Sf(22f, dpi)), sfL);
                }

                if (!string.IsNullOrEmpty(kpis[i].Unit) && numW + DarkPalette.Sf(14f, dpi) <= tw2)
                {
                    g.DrawString(kpis[i].Unit, kuFont, secBrush, new RectangleF(tx2 + numW + DarkPalette.Sf(1f, dpi), cy + DarkPalette.Sf(28f, dpi), tw2 - numW, DarkPalette.Sf(16f, dpi)), sfL);
                }

                g.DrawString(kpis[i].Sub, ksFont, secBrush, new RectangleF(tx2, cy + DarkPalette.Sf(49f, dpi), tw2, DarkPalette.Sf(18f, dpi)), sfL);
            }

            int kpiRows = twoByTwo ? 2 : 1;
            y += kpiRows * cellH + DarkPalette.Sf(4f, dpi);

            using (var linePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(linePen, padX, y, padX + contentW, y);
            }
            y += DarkPalette.Sf(12f, dpi);

            // 3. 三合一动态逻辑探针判分明细
            using var secHeaderFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            g.DrawString("逻辑题明细", secHeaderFont, secBrush, new RectangleF(padX, y, contentW, DarkPalette.Sf(19f, dpi)), sfL);
            y += DarkPalette.Sf(21f, dpi);

            float rowH = DarkPalette.Sf(32f, dpi);
            using var nameFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
            using var lblSmall = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var codePillFont = DarkPalette.CreateMonoPixelFont(12.5f, dpi, FontStyle.Bold);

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
                float answerWidth = uniformActW + uniformExpW + MeasureNoWrapWidth(g, "期望", lblSmall)
                    + MeasureNoWrapWidth(g, "实返", lblSmall) + DarkPalette.Sf(26, dpi);
                float answerEnd = Math.Min(rowRect.Right - DarkPalette.Sf(8, dpi),
                    padX + DarkPalette.Sf(300, dpi) + answerWidth);
                if (i % 2 == 0)
                {
                    using var altBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleBg, DarkPalette.Current.IsLight ? 210 : 165));
                    DarkPalette.FillRoundedRect(g, altBg, rowRect, DarkPalette.Sf(6f, dpi));
                }

                Color cCol = c.Passed ? DarkPalette.CacheHigh : DarkPalette.DangerRed;
                float markS = DarkPalette.Sf(16f, dpi);
                var markRect = new RectangleF(rowRect.X + DarkPalette.Sf(8f, dpi), rowRect.Y + (rowH - markS) * 0.5f, markS, markS);
                using (var mbg = new SolidBrush(DarkPalette.WithAlpha(cCol, DarkPalette.Current.IsLight ? 28 : 40)))
                using (var mfg = new SolidBrush(ResolveContrastAccent(cCol)))
                using (var mf = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
                {
                    g.FillEllipse(mbg, markRect);
                    g.DrawString(c.Passed ? "✓" : "×", mf, mfg, markRect, sfC);
                }

                float codeX = markRect.Right + DarkPalette.Sf(8f, dpi);
                using (var nb = new SolidBrush(DarkPalette.TextPrimary))
                {
                    g.DrawString($"题 {c.Code}  {c.Name}", nameFont, nb, new RectangleF(codeX, rowRect.Y, Math.Max(1, answerEnd - answerWidth - codeX - DarkPalette.Sf(8, dpi)), rowH), sfL);
                }

                float pillH = DarkPalette.Sf(21f, dpi);
                float pillY = rowRect.Y + (rowH - pillH) * 0.5f;
                float rx = answerEnd;

                var actRect = new RectangleF(rx - uniformActW, pillY, uniformActW, pillH);
                using (var bg = new SolidBrush(DarkPalette.BadgeFill(cCol)))
                using (var bd = new Pen(DarkPalette.WithAlpha(cCol, 115), 0.9f))
                using (var fg = new SolidBrush(DarkPalette.ReadableText(cCol, bg.Color)))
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
                var rawRect = new RectangleF(padX, y, contentW, DarkPalette.Sf(80f, dpi));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.Border, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, rawRect, DarkPalette.Sf(7f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, rawRect, DarkPalette.Sf(7f, dpi));
                }

                string detailLine = alertWithNoReason
                    ? $"{r.DetailSummary} · 3/3 通过，但未报告推理用量（窗口/路由已检出异常）"
                    : r.DetailSummary;
                string rawBody = $"详情：{detailLine}\n原始输出：{(string.IsNullOrWhiteSpace(r.RawReplyPreview) ? "(空)" : r.RawReplyPreview)}";
                using var rf = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Regular);
                using var rb = new SolidBrush(DarkPalette.TextSecondary);
                g.DrawString(rawBody, rf, rb, RectangleF.Inflate(rawRect, -DarkPalette.Sf(10f, dpi), -DarkPalette.Sf(7f, dpi)));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = string.Empty;
            string tip = string.Empty;
            bool clickable = false;

            if (!_returnLatestRect.IsEmpty && _returnLatestRect.Contains(e.Location))
            {
                tag = "return";
                tip = "退出历史回放，返回当前选中配置的最新诊断结果";
                clickable = true;
            }
            else if (!_replayBannerRect.IsEmpty && _replayBannerRect.Contains(e.Location) && _report is not null)
            {
                tag = "replay_banner";
                string modelDisp = _reportModel?.DisplayName ?? CodexConfigInspector.FormatFriendlyModelName(_report.RequestedModel);
                tip = $"正在回放历史记录\n模型：{modelDisp} ({_report.RequestedModel})\n档位：{_report.ConfiguredEffort} 档\n时间：{_report.ProbedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n通道：{_report.ChannelLabel}\n本卡窗口与基线均按该历史模型独立查询，不会混用当前左侧选中模型的数据。";
            }
            else if (!_retryRect.IsEmpty && _retryRect.Contains(e.Location))
            {
                if (!_cliAvailable)
                {
                    tag = "retry_no_cli";
                    tip = "未检测到 Codex CLI，暂不可重试；请先安装后点击顶部「重新检测 CLI」";
                }
                else if (_state.IsAnyProbing)
                {
                    tag = "retry_busy";
                    tip = "已有检测任务进行中，请稍候";
                }
                else
                {
                    tag = "retry";
                    tip = "重新执行本次联网体检（可能消耗额度）";
                    clickable = true;
                }
            }
            else if (!_rawToggleRect.IsEmpty && _rawToggleRect.Contains(e.Location))
            {
                tag = "raw";
                tip = _rawExpanded ? "收起原始输出与诊断摘要" : "展开查看原始 JSON 回复与诊断详情";
                clickable = true;
            }
            else if (!_windowKpiRect.IsEmpty && _windowKpiRect.Contains(e.Location) && _report is not null)
            {
                tag = "kpi_win";
                var winInfo = ResolveReportContextWindow(_report, _reportModel, _reportHealthView, _reportBaseline, _isReplay);
                long probeObs = _report.ObservedContextWindow;
                var tipLines = new List<string>
                {
                    $"上下文窗口来源明细（{_report.RequestedModel}）",
                    $"本次探针实测：{(probeObs > 0 ? FormatWindowK(probeObs) : "未报告")}",
                    $"同模型日志实测：{(winInfo.LogObsWin > 0 ? FormatWindowK(winInfo.LogObsWin) : "无该模型日志")}",
                    $"同模型基线窗口：{(winInfo.BaselineWin > 0 ? FormatWindowK(winInfo.BaselineWin) : "无该模型基线")}",
                    $"模型目录标称值：{(winInfo.RefSrc == ContextWindowSourceKind.CatalogNominal && winInfo.RefWin > 0 ? FormatWindowK(winInfo.RefWin) : winInfo.RefWin > 0 ? $"{FormatWindowK(winInfo.RefWin)}（默认估计）" : "目录未包含")}"
                };

                if (_isReplay && winInfo.Tokens <= 0)
                {
                    tipLines.Add("结果：未报告 / 未知（历史回放不会借用其他模型的数据补位）");
                }
                else if (!_isReplay)
                {
                    long estW = ModelPricingService.GetDefaultContextWindow(_report.RequestedModel, "OpenAI");
                    tipLines.Add($"默认估计值：{(estW > 0 ? FormatWindowK(estW) : "--")}");
                }

                tip = string.Join("\n", tipLines);
            }
            else if (!_thinkKpiRect.IsEmpty && _thinkKpiRect.Contains(e.Location) && _report is { Succeeded: true })
            {
                tag = "kpi_think";
                if (IsAlertWithUnreportedReasoning(_report))
                {
                    tip = "未报告推理用量（已保留异常告警）\n3/3 通过，但接口未返回 reasoning_tokens 字段；本次已检出窗口或路由异常，系统完整保留异常结论。";
                }
                else if (IsReasoningUnreported(_report))
                {
                    tip = "未报告推理用量\n接口未返回 reasoning_tokens 字段，系统不会将其视为 0，也不参与降智告警。";
                }
                else if (IsExplicitZeroReasoning(_report))
                {
                    tip = "明确报告为 0\n接口显式返回 reasoning_tokens = 0，属于有效 0 数值并保留告警语义。";
                }
                else
                {
                    tip = $"实测推理用量：{_report.ReasoningTokens:N0} tok\n总输出：{_report.OutputTokens:N0} tok";
                }
            }

            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = clickable ? Cursors.Hand : Cursors.Default;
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
            if (!string.IsNullOrEmpty(_hoveredTag) || !string.IsNullOrEmpty(_lastTipTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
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

            if (!_returnLatestRect.IsEmpty && _returnLatestRect.Contains(e.Location))
            {
                ReturnToLatestRequested?.Invoke();
            }
            else if (!_retryRect.IsEmpty && _retryRect.Contains(e.Location))
            {
                if (_cliAvailable && !_state.IsAnyProbing)
                {
                    RetryProbeRequested?.Invoke();
                }
            }
            else if (!_rawToggleRect.IsEmpty && _rawToggleRect.Contains(e.Location))
            {
                _rawExpanded = !_rawExpanded;
                PreferredHeightChanged?.Invoke();
                Invalidate();
            }
        }
    }

    // ==================== 区块 3B：0 Token 被动雷达 & 遗留/个人基线治理 ====================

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
        private RectangleF _windowRowRect = RectangleF.Empty;
        private RectangleF _baselineNoteRect = RectangleF.Empty;
        private string _hoveredTag = string.Empty;
        private string _lastTipTag = string.Empty;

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
            return DarkPalette.S((_baseline is null ? 294f : 366f) + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _lockBtnRect = RectangleF.Empty;
            _clearBtnRect = RectangleF.Empty;
            _windowRowRect = RectangleF.Empty;
            _baselineNoteRect = RectangleF.Empty;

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

            // ========== 上半区：本地日志分析 ==========
            using var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            g.DrawString("本地日志分析", titleFont, titleBrush, new RectangleF(padX, y, contentW * 0.70f, DarkPalette.Sf(20f, dpi)), sfL);

            CodexPassiveHealthSummary? passive = _healthView?.Passive;
            CodexHealthLevel pLevel = passive?.Level ?? CodexHealthLevel.Unknown;
            Color pCol = ResolveHealthColor(pLevel, isProbing: false);
            string pBadge = ResolveHealthStatusLabel(pLevel);
            using var badgeFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            float pbW = MeasureNoWrapWidth(g, pBadge, badgeFont) + DarkPalette.Sf(16f, dpi);
            float pbH = DarkPalette.Sf(19f, dpi);
            var pbRect = new RectangleF(Width - padX - pbW, y + DarkPalette.Sf(0.5f, dpi), pbW, pbH);
            PaintStatusBadge(g, pbRect, pBadge, pCol, badgeFont, dpi);

            y += DarkPalette.Sf(28f, dpi);

            using var lblFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var valBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var tagSmallFont = DarkPalette.CreateUiPixelFont(12f, dpi);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);

            var (refWin, refSrc) = ResolveCatalogReferenceWindow(_selectedModel);

            if (passive is null || (passive.RecentSampleCount == 0 && passive.LatestContextWindow == 0 && passive.HistoricalReasoningShare <= 0.001))
            {
                var emptyRect = new RectangleF(padX, y, contentW, DarkPalette.Sf(88f, dpi));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.BorderSubtle, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, emptyRect, DarkPalette.Sf(8f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, emptyRect, DarkPalette.Sf(8f, dpi));
                }

                string refLine = refWin > 0
                    ? $"当前仅见 {ResolveWindowSourceLabel(refSrc)}：{FormatWindowK(refWin)}（无日志实测窗口）"
                    : "暂无该模型的 Codex 本地会话日志";
                using var sfWrap = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString($"本机近期暂无该模型的有效思考日志\n{refLine}", lblFont, mutBrush, RectangleF.Inflate(emptyRect, -DarkPalette.Sf(8f, dpi), -DarkPalette.Sf(4f, dpi)), sfWrap);
                _windowRowRect = emptyRect;
                y = emptyRect.Bottom + DarkPalette.Sf(14f, dpi);
            }
            else
            {
                string shareTitle = passive.RecentSampleCount > 0
                    ? $"近 {passive.RecentSampleCount} 轮思考占比"
                    : "历史平均思考占比";
                double displayShare = passive.RecentSampleCount > 0 ? passive.RecentReasoningShare : passive.HistoricalReasoningShare;
                string pctStr = (displayShare * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";

                using var heroPctFont = DarkPalette.CreateUiPixelFont(15.6f, dpi, FontStyle.Bold);
                g.DrawString(shareTitle, lblFont, secBrush, new RectangleF(padX, y + DarkPalette.Sf(3f, dpi), contentW * 0.48f, DarkPalette.Sf(17f, dpi)), sfL);

                float rx = Width - padX;
                if (passive.HistoricalReasoningShare > 0.01)
                {
                    string baseStr = $"基准 {(passive.HistoricalReasoningShare * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";
                    float bw = MeasureNoWrapWidth(g, baseStr, lblFont);
                    g.DrawString(baseStr, lblFont, mutBrush, new RectangleF(rx - bw, y + DarkPalette.Sf(4f, dpi), bw + 2f, DarkPalette.Sf(18f, dpi)), sfL);
                    rx -= bw + DarkPalette.Sf(10f, dpi);
                }

                float pw = MeasureNoWrapWidth(g, pctStr, heroPctFont);
                Color shareCol = pLevel == CodexHealthLevel.Suspected ? DarkPalette.WarningAmber : DarkPalette.AccentThink;
                using (var pb = new SolidBrush(ResolveContrastAccent(shareCol)))
                {
                    g.DrawString(pctStr, heroPctFont, pb, new RectangleF(rx - pw, y, pw + 2f, DarkPalette.Sf(22f, dpi)), sfL);
                }

                y += DarkPalette.Sf(25f, dpi);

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

                y += barH + DarkPalette.Sf(12f, dpi);

                // 窗口来源严格区分行：日志实测窗口 vs 模型目录标称值 / 默认估计值
                float winRowH = DarkPalette.Sf(20f, dpi);
                _windowRowRect = new RectangleF(padX, y, contentW, winRowH);
                g.DrawString("上下文窗口", lblFont, secBrush, new RectangleF(padX, y, contentW * 0.34f, winRowH), sfL);

                float wrx = Width - padX;
                if (refWin > 0)
                {
                    string refTag = ResolveWindowSourceShortTag(refSrc);
                    string refTxt = $"{refTag} {FormatWindowK(refWin)}";
                    float rw = MeasureNoWrapWidth(g, refTxt, tagSmallFont) + DarkPalette.Sf(10f, dpi);
                    float rh = DarkPalette.Sf(18f, dpi);
                    var rRect = new RectangleF(wrx - rw, y + (winRowH - rh) * 0.5f, rw, rh);
                    PaintSourceLabel(g, rRect, refTxt, tagSmallFont, dpi, ResolveWindowSourceColor(refSrc));
                    wrx = rRect.Left - DarkPalette.Sf(6f, dpi);
                }

                if (passive.LatestContextWindow > 0)
                {
                    string obsTxt = $"日志实测 {FormatWindowK(passive.LatestContextWindow)}";
                    float ow = MeasureNoWrapWidth(g, obsTxt, tagSmallFont) + DarkPalette.Sf(10f, dpi);
                    float oh = DarkPalette.Sf(18f, dpi);
                    var oRect = new RectangleF(wrx - ow, y + (winRowH - oh) * 0.5f, ow, oh);
                    PaintSourceLabel(g, oRect, obsTxt, tagSmallFont, dpi, ResolveWindowSourceColor(ContextWindowSourceKind.ObservedLog));
                }
                else
                {
                    const string noObsTxt = "未观测日志窗口";
                    float nw = MeasureNoWrapWidth(g, noObsTxt, lblFont);
                    g.DrawString(noObsTxt, lblFont, mutBrush, new RectangleF(wrx - nw, y, nw + 2f, winRowH), sfL);
                }

                y += DarkPalette.Sf(24f, dpi);

                g.DrawString("异常波动计数", lblFont, secBrush, new RectangleF(padX, y, contentW * 0.38f, DarkPalette.Sf(19f, dpi)), sfL);
                string anomalySummary = $"低思考 {passive.ConsecutiveLowReasoningTurns} 轮 · 缓存断崖 {passive.CacheCliffCount} 次";
                using (var ab = new SolidBrush(passive.ConsecutiveLowReasoningTurns >= 3 || passive.CacheCliffCount >= 2 ? ResolveContrastAccent(DarkPalette.WarningAmber) : DarkPalette.TextSecondary))
                {
                    g.DrawString(anomalySummary, lblFont, ab, new RectangleF(padX + contentW * 0.36f, y, contentW * 0.64f, DarkPalette.Sf(19f, dpi)), sfR);
                }

                y += DarkPalette.Sf(26f, dpi);
            }

            // ========== 下半区：个人基线 & 遗留基线治理 ==========
            float boxBottom = Height - shadowPad - DarkPalette.Sf(14f, dpi);
            float boxH = Math.Max(DarkPalette.Sf(_baseline is null ? 128f : 206f, dpi), boxBottom - y);
            var baseBox = new RectangleF(padX, y, contentW, boxH);

            bool hasAnyBaseline = _baseline is not null;
            bool isLegacy = _isExactBaseline && IsLegacyOrIncompleteBaseline(_baseline);
            Color baseBorderCol = isLegacy
                ? DarkPalette.WithAlpha(DarkPalette.WarningAmber, 130)
                : _isExactBaseline
                    ? DarkPalette.WithAlpha(DarkPalette.CacheHigh, 115)
                    : DarkPalette.Border;

            using (var bg = new SolidBrush(DarkPalette.SubtleBg))
            using (var bd = new Pen(baseBorderCol, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, baseBox, DarkPalette.Sf(10f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, baseBox, DarkPalette.Sf(10f, dpi));
            }

            float bx = baseBox.X + DarkPalette.Sf(13f, dpi);
            float bwInner = baseBox.Width - DarkPalette.Sf(26f, dpi);
            float by = baseBox.Y + DarkPalette.Sf(11f, dpi);

            float shS = DarkPalette.Sf(13f, dpi);
            DrawShieldIcon(g, new RectangleF(bx, by + DarkPalette.Sf(2.5f, dpi), shS, shS), isLegacy ? DarkPalette.WarningAmber : (_isExactBaseline ? DarkPalette.CacheHigh : DarkPalette.TextMuted), dpi);
            using var subTitleFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
            g.DrawString("个人基线", subTitleFont, priBrush, new RectangleF(bx + shS + DarkPalette.Sf(7f, dpi), by, bwInner * 0.56f, DarkPalette.Sf(18f, dpi)), sfL);

            string effTag = $"{_selectedEffort} 档";
            using var efFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            float efW = MeasureNoWrapWidth(g, effTag, efFont) + DarkPalette.Sf(12f, dpi);
            var efRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - efW, by + DarkPalette.Sf(1f, dpi), efW, DarkPalette.Sf(16.5f, dpi));
            g.DrawString(effTag, efFont, secBrush, efRect, sfR);

            by += DarkPalette.Sf(23f, dpi);

            if (hasAnyBaseline)
            {
                // 2×2 基线参数微网格
                string bThink = _isExactBaseline && _baseline is { ReferenceProbeReasoningTokens: > 0 } ? $"{_baseline.ReferenceProbeReasoningTokens} tok" : "--";
                string bShare = _isExactBaseline && _baseline is { ReferencePassiveReasoningShare: > 0.01 } ? $"{_baseline.ReferencePassiveReasoningShare * 100.0:0.0}%" : "--";
                string bWin = _baseline is { ContextWindowTokens: > 0 } ? FormatWindowK(_baseline.ContextWindowTokens) : "--";
                string bTime = _isExactBaseline && _baseline is { ReferenceElapsedMs: > 0 } ? FormatElapsedSeconds(_baseline.ReferenceElapsedMs) : "--";

                (string L, string V, Color C)[] cells =
                [
                    ("探针推理", bThink, _isExactBaseline && _baseline is { ReferenceProbeReasoningTokens: > 0 } ? ResolveContrastAccent(DarkPalette.AccentThink) : DarkPalette.TextMuted),
                    ("日志占比", bShare, _isExactBaseline && _baseline is { ReferencePassiveReasoningShare: > 0.01 } ? DarkPalette.TextPrimary : DarkPalette.TextMuted),
                    (_isExactBaseline ? "实测窗口" : "跨档窗口", bWin, _baseline is { ContextWindowTokens: > 0 } ? DarkPalette.PillActiveText : DarkPalette.TextMuted),
                    ("参考耗时", bTime, _isExactBaseline && _baseline is { ReferenceElapsedMs: > 0 } ? DarkPalette.TextPrimary : DarkPalette.TextMuted)
                ];

                float colW2 = bwInner * 0.5f;
                float rowH2 = DarkPalette.Sf(37f, dpi);
                using var clFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
                using var cvFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);

                for (int i = 0; i < cells.Length; i++)
                {
                    int rr = i / 2;
                    int cc = i % 2;
                    float cx = bx + cc * colW2;
                    float cy = by + rr * rowH2;
                    g.DrawString(cells[i].L, clFont, mutBrush, new RectangleF(cx, cy, colW2 - 6f, DarkPalette.Sf(17f, dpi)), sfL);
                    using var vb = new SolidBrush(cells[i].C);
                    g.DrawString(cells[i].V, cvFont, vb, new RectangleF(cx, cy + DarkPalette.Sf(17f, dpi), colW2 - 6f, DarkPalette.Sf(18f, dpi)), sfL);
                }

                by += rowH2 * 2f + DarkPalette.Sf(6f, dpi);
            }
            else
            {
                by += Math.Max(DarkPalette.Sf(8f, dpi), (baseBox.Bottom - by - DarkPalette.Sf(85f, dpi)) * .45f);
            }

            // 基线来源详情条（温和标注遗留不完整基线，绝不自动删除）
            float noteH = DarkPalette.Sf(38f, dpi);
            _baselineNoteRect = new RectangleF(bx, by, bwInner, noteH);
            using var noteFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var noteBoldFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Bold);

            if (_isExactBaseline && _baseline is not null)
            {
                if (isLegacy)
                {
                    const string legacyTag = "历史基线，来源信息不完整";
                    float lw = Math.Min(bwInner, MeasureNoWrapWidth(g, legacyTag, noteBoldFont) + DarkPalette.Sf(12f, dpi));
                    PaintStatusBadge(g, new RectangleF(bx, by, lw, DarkPalette.Sf(18f, dpi)), legacyTag, DarkPalette.WarningAmber, noteBoldFont, dpi, pillRadius: false);
                    string savedTime = (_baseline.SavedAt == default || _baseline.SavedAt.Year < 2020)
                        ? "保存时间未记录，可重新锁定或清除"
                        : $"保存于 {_baseline.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
                    g.DrawString(savedTime, noteFont, mutBrush, new RectangleF(bx, by + DarkPalette.Sf(19f, dpi), bwInner, DarkPalette.Sf(18f, dpi)), sfL);
                }
                else
                {
                    string srcLine = $"来源：{_baseline.SourceNote}";
                    string timeLine = $"保存于 {_baseline.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
                    g.DrawString(srcLine, noteFont, secBrush, new RectangleF(bx, by, bwInner, DarkPalette.Sf(18f, dpi)), sfL);
                    g.DrawString(timeLine, noteFont, mutBrush, new RectangleF(bx, by + DarkPalette.Sf(19f, dpi), bwInner, DarkPalette.Sf(18f, dpi)), sfL);
                }
            }
            else if (hasAnyBaseline && _baseline is not null)
            {
                string crossHint = $"已参考 {_baseline.ReasoningEffort} 档实测窗口（不混用思考水位）";
                g.DrawString(crossHint, noteFont, secBrush, new RectangleF(bx, by, bwInner, DarkPalette.Sf(18f, dpi)), sfL);
                g.DrawString("体检正常后可手动锁定当前档位的基线", noteFont, mutBrush, new RectangleF(bx, by + DarkPalette.Sf(19f, dpi), bwInner, DarkPalette.Sf(18f, dpi)), sfL);
            }
            else
            {
                g.DrawString("当前档位尚未设置个人基线", noteFont, secBrush, new RectangleF(bx, by, bwInner, DarkPalette.Sf(18f, dpi)), sfL);
                g.DrawString("可用正常体检结果或本地思考日志作为对比参考。", noteFont, mutBrush, new RectangleF(bx, by + DarkPalette.Sf(19f, dpi), bwInner, DarkPalette.Sf(18f, dpi)), sfL);
            }

            // 底部操作按钮：重新锁定 / 清除基线
            using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            float btnH = DarkPalette.Sf(26f, dpi);
            float btnY = baseBox.Bottom - DarkPalette.Sf(10f, dpi) - btnH;

            if (_isExactBaseline)
            {
                float clearW = MeasureNoWrapWidth(g, "清除基线", btnFont) + DarkPalette.Sf(18f, dpi);
                float lockW = MeasureNoWrapWidth(g, "重新锁定", btnFont) + DarkPalette.Sf(24f, dpi);
                _clearBtnRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - clearW, btnY, clearW, btnH);
                _lockBtnRect = new RectangleF(_clearBtnRect.Left - DarkPalette.Sf(6f, dpi) - lockW, btnY, lockW, btnH);
                PaintSoftPillButton(g, _lockBtnRect, "重新锁定", btnFont, active: false, hovered: _hoveredTag == "lock", accent: DarkPalette.CacheHigh, dpi, showCheckDot: true);
                PaintSoftPillButton(g, _clearBtnRect, "清除基线", btnFont, active: false, hovered: _hoveredTag == "clear", accent: DarkPalette.DangerRed, dpi, isDanger: true);
            }
            else
            {
                float lockW = MeasureNoWrapWidth(g, "锁定个人基线", btnFont) + DarkPalette.Sf(22f, dpi);
                _lockBtnRect = new RectangleF(baseBox.Right - DarkPalette.Sf(13f, dpi) - lockW, btnY, lockW, btnH);
                PaintSoftPillButton(g, _lockBtnRect, "锁定个人基线", btnFont, active: true, hovered: _hoveredTag == "lock", accent: DarkPalette.PillActiveText, dpi);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tag = string.Empty;
            string tip = string.Empty;
            bool clickable = false;

            if (!_lockBtnRect.IsEmpty && _lockBtnRect.Contains(e.Location))
            {
                tag = "lock";
                tip = _isExactBaseline
                    ? $"用当前 {_selectedEffort} 档的最新满血体检或本地思考日志重新锁定基线"
                    : $"将当前 {_selectedEffort} 档的满血实测或本地日志锁定为个人参考基线";
                clickable = true;
            }
            else if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location))
            {
                tag = "clear";
                tip = $"手动清除 {_selectedModel?.DisplayName ?? "当前模型"} ({_selectedEffort} 档) 的已存基线";
                clickable = true;
            }
            else if (!_baselineNoteRect.IsEmpty && _baselineNoteRect.Contains(e.Location) && _baseline is not null)
            {
                tag = "baseline_info";
                string note = string.IsNullOrWhiteSpace(_baseline.SourceNote) ? "（历史基线，未记录来源说明）" : _baseline.SourceNote;
                string saved = (_baseline.SavedAt == default || _baseline.SavedAt.Year < 2020)
                    ? "未记录"
                    : _baseline.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                tip = $"个人基线详情 ({_baseline.ModelName} · {_baseline.ReasoningEffort})\n"
                    + $"来源：{note}\n"
                    + $"保存时间：{saved}\n"
                    + $"参考推理量：{(_baseline.ReferenceProbeReasoningTokens > 0 ? _baseline.ReferenceProbeReasoningTokens + " tok" : "未记录")}\n"
                    + $"参考窗口：{(_baseline.ContextWindowTokens > 0 ? FormatWindowK(_baseline.ContextWindowTokens) : "未记录")}\n"
                    + "系统不会自动删除您的历史基线，可按需重新锁定或手动清除。";
            }
            else if (!_windowRowRect.IsEmpty && _windowRowRect.Contains(e.Location))
            {
                tag = "window_info";
                long obs = _healthView?.Passive?.LatestContextWindow ?? 0;
                var (refW, refSrc) = ResolveCatalogReferenceWindow(_selectedModel);
                long estW = ModelPricingService.GetDefaultContextWindow(_selectedModel?.Slug ?? string.Empty, "OpenAI");
                tip = "上下文窗口来源区分\n"
                    + $"日志实测窗口：{(obs > 0 ? FormatWindowK(obs) : "当前无观测记录")}\n"
                    + $"模型目录标称值：{(refSrc == ContextWindowSourceKind.CatalogNominal && refW > 0 ? FormatWindowK(refW) : "目录未提供")}\n"
                    + $"默认估计值：{(estW > 0 ? FormatWindowK(estW) : "--")}";
            }

            if (tag != _hoveredTag)
            {
                _hoveredTag = tag;
                Cursor = clickable ? Cursors.Hand : Cursors.Default;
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
            if (!string.IsNullOrEmpty(_hoveredTag) || !string.IsNullOrEmpty(_lastTipTag))
            {
                _hoveredTag = string.Empty;
                _lastTipTag = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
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

    internal static bool IsSlidingWindowAlertPoint(ProbePoint pt)
        => pt.Completed && pt.Level is CodexHealthLevel.Suspected or CodexHealthLevel.Degraded;

    internal static int[] ComputeSlidingWindowAlertStreaks(IReadOnlyList<ProbePoint> orderedGroupPoints, TimeSpan? window = null)
    {
        TimeSpan span = window ?? TimeSpan.FromMinutes(45);
        var streaks = new int[orderedGroupPoints.Count];
        for (int i = 0; i < orderedGroupPoints.Count; i++)
        {
            ProbePoint cur = orderedGroupPoints[i];
            if (!IsSlidingWindowAlertPoint(cur))
            {
                streaks[i] = 0;
                continue;
            }

            DateTimeOffset windowStart = cur.At - span;
            int count = 1;
            for (int j = i - 1; j >= 0; j--)
            {
                ProbePoint prev = orderedGroupPoints[j];
                if (!IsSlidingWindowAlertPoint(prev) || prev.At < windowStart)
                {
                    break;
                }

                count++;
            }

            streaks[i] = count;
        }

        return streaks;
    }

    // ==================== 区块 4（核心新增）：重复检测趋势可视化面板（ProbeTrendCard） ====================

    private enum TrendViewMetric
    {
        All,
        Reasoning,
        Elapsed,
        Window
    }

    private sealed class ProbeTrendCard : Control
    {
        private sealed record TrendGroup(
            string Key,
            string Model,
            string DisplayModel,
            string Effort,
            string Channel,
            List<(ProbePoint Point, CodexProbeResult Raw)> Items,
            int LatestConsecutiveAlerts,
            DateTimeOffset LatestRecordAt,
            int MaxConsecutiveAlerts,
            DateTimeOffset MaxConsecutiveAlertAt);

        private sealed record PointHitArea(
            int Index,
            ProbePoint Point,
            CodexProbeResult Raw,
            RectangleF ColumnRect,
            PointF PrimaryAnchor,
            RectangleF AlertHitRect);

        private readonly ThemedToolTip _toolTip;
        private readonly ContextMenuStrip _groupMenu;
        private Font? _groupMenuFont;
        private int _groupMenuFontDpi;

        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private string _selectedModelSlug = string.Empty;
        private string _selectedEffort = "medium";
        private CodexProbeResult? _activeRecord;

        private List<TrendGroup> _groups = [];
        private string? _manualGroupKey;
        private string _activeGroupKey = string.Empty;
        private TrendViewMetric _metricMode = TrendViewMetric.All;

        private RectangleF _groupPickerRect = RectangleF.Empty;
        private RectangleF _prevGroupRect = RectangleF.Empty;
        private RectangleF _nextGroupRect = RectangleF.Empty;
        private RectangleF _modeTrackRect = RectangleF.Empty;
        private readonly List<(string Key, string Label, RectangleF Rect)> _modeSegments = [];
        private readonly List<(string GroupKey, string Label, int Alerts, RectangleF Rect)> _quickGroupPills = [];
        private readonly List<PointHitArea> _pointHits = [];

        private int _hoveredPointIdx = -1;
        private string _hoveredCtrl = string.Empty;
        private string _lastCtrlTip = string.Empty;

        public event Action? PreferredHeightChanged;
        public event Action<CodexProbeResult>? RecordSelected;

        public ProbeTrendCard(ThemedToolTip sharedToolTip)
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

            _groupMenu = new ContextMenuStrip
            {
                Renderer = new DarkToolStripRenderer(),
                ShowImageMargin = false
            };
            EnsureMenuFont();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        public void ApplyTheme()
        {
            _groupMenu.Renderer = new DarkToolStripRenderer();
            EnsureMenuFont();
            Invalidate();
        }

        private void EnsureMenuFont()
        {
            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
            if (_groupMenuFont is not null && _groupMenuFontDpi == dpi)
            {
                return;
            }

            Font? oldFont = _groupMenuFont;
            Font nextFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            _groupMenu.Font = nextFont;
            if (ReferenceEquals(_groupMenu.Font, nextFont))
            {
                _groupMenuFont = nextFont;
                _groupMenuFontDpi = dpi;
                SafeDisposeOwnedFont(ref oldFont);
            }
            else
            {
                nextFont.Dispose();
                _groupMenuFontDpi = dpi;
            }
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            EnsureMenuFont();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _groupMenu.Dispose();
            }

            base.Dispose(disposing);
            if (disposing)
            {
                SafeDisposeOwnedFont(ref _groupMenuFont);
            }
        }

        public void ResetManualGroupOverride()
        {
            _manualGroupKey = null;
        }

        public void UpdateState(
            CodexHealthStateSnapshot state,
            string selectedModelSlug,
            string selectedEffort,
            CodexProbeResult? activeRecord)
        {
            _state = state;
            _selectedModelSlug = selectedModelSlug;
            _selectedEffort = selectedEffort;
            _activeRecord = activeRecord;
            RebuildGroups();
            Invalidate();
        }

        private void RebuildGroups()
        {
            _groups = [];
            if (_state.Probes.Count == 0)
            {
                _activeGroupKey = string.Empty;
                return;
            }

            // 直接复用 ProbePoint.History(state.Probes) 并按同顺序关联原始 CodexProbeResult（严禁自动发请求）
            var orderedRaw = _state.Probes.OrderBy(p => p.ProbedAt).ToList();
            IReadOnlyList<ProbePoint> history = ProbePoint.History(orderedRaw);

            var map = new Dictionary<string, List<(ProbePoint Point, CodexProbeResult Raw)>>(StringComparer.OrdinalIgnoreCase);
            var keyOrder = new List<string>();

            for (int i = 0; i < history.Count && i < orderedRaw.Count; i++)
            {
                ProbePoint pt = history[i];
                CodexProbeResult raw = orderedRaw[i];
                string key = BuildGroupKey(pt.Model, pt.Effort, pt.Channel);
                if (!map.TryGetValue(key, out var list))
                {
                    list = [];
                    map[key] = list;
                    keyOrder.Add(key);
                }
                list.Add((pt, raw));
            }

            foreach (string key in keyOrder)
            {
                var rawItems = map[key];
                // [P1-17 展示端诚实化] 基于真实 45 分钟闭区间滑动窗 [point.At - 45min, point.At] 重算每个异常点的窗口内连续异常数
                var groupPoints = new List<ProbePoint>(rawItems.Count);
                for (int i = 0; i < rawItems.Count; i++)
                {
                    groupPoints.Add(rawItems[i].Point);
                }

                int[] slidingStreaks = ComputeSlidingWindowAlertStreaks(groupPoints);
                var items = new List<(ProbePoint Point, CodexProbeResult Raw)>(rawItems.Count);
                int maxAlerts = 0;
                DateTimeOffset maxAlertAt = DateTimeOffset.MinValue;
                for (int i = 0; i < rawItems.Count; i++)
                {
                    int streak = slidingStreaks[i];
                    ProbePoint adjusted = rawItems[i].Point with { ConsecutiveAlerts = streak };
                    items.Add((adjusted, rawItems[i].Raw));
                    if (streak >= maxAlerts && streak > 0)
                    {
                        maxAlerts = streak;
                        maxAlertAt = adjusted.At;
                    }
                }

                ProbePoint last = items[^1].Point;
                string displayModel = _state.TryGetCatalogModel(last.Model)?.DisplayName
                    ?? CodexConfigInspector.FormatFriendlyModelName(last.Model);
                int latestAlerts = last.ConsecutiveAlerts;
                _groups.Add(new TrendGroup(
                    key,
                    last.Model,
                    displayModel,
                    last.Effort,
                    last.Channel,
                    items,
                    latestAlerts,
                    last.At,
                    maxAlerts,
                    maxAlertAt));
            }

            // 按最新记录时间倒序，便于最活跃分组排前
            _groups.Sort((a, b) => b.Items[^1].Point.At.CompareTo(a.Items[^1].Point.At));

            // 选择默认分组
            if (!string.IsNullOrWhiteSpace(_manualGroupKey)
                && _groups.Any(g => string.Equals(g.Key, _manualGroupKey, StringComparison.OrdinalIgnoreCase)))
            {
                _activeGroupKey = _manualGroupKey!;
                return;
            }

            if (_activeRecord is not null)
            {
                string recKey = BuildGroupKey(_activeRecord.RequestedModel, _activeRecord.ConfiguredEffort, _activeRecord.ChannelLabel);
                if (_groups.Any(g => string.Equals(g.Key, recKey, StringComparison.OrdinalIgnoreCase)))
                {
                    _activeGroupKey = recKey;
                    return;
                }
            }

            string normSel = ModelPricingService.NormalizeModelName(ToolSource.Codex, _selectedModelSlug);
            TrendGroup? exactMatch = _groups.FirstOrDefault(g =>
                string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, g.Model), normSel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(g.Effort, _selectedEffort, StringComparison.OrdinalIgnoreCase));

            TrendGroup? modelMatch = exactMatch ?? _groups.FirstOrDefault(g =>
                string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, g.Model), normSel, StringComparison.OrdinalIgnoreCase));

            _activeGroupKey = (modelMatch ?? _groups[0]).Key;
        }

        private static string BuildGroupKey(string model, string effort, string channel)
            => $"{model.Trim().ToUpperInvariant()}|{effort.Trim().ToUpperInvariant()}|{channel.Trim()}";

        private TrendGroup? GetActiveGroup()
        {
            if (_groups.Count == 0) return null;
            return _groups.FirstOrDefault(g => string.Equals(g.Key, _activeGroupKey, StringComparison.OrdinalIgnoreCase)) ?? _groups[0];
        }

        private static (bool IsRecentActive, int AlertCount, DateTimeOffset AlertAt, string BadgeText)
            ResolveTrendAlertSummary(TrendGroup group, DateTimeOffset now)
        {
            bool isRecentActive = group.LatestConsecutiveAlerts >= 2
                && (now - group.LatestRecordAt) <= TimeSpan.FromMinutes(45);
            if (isRecentActive)
            {
                return (
                    true,
                    group.LatestConsecutiveAlerts,
                    group.LatestRecordAt,
                    $"近 45 分钟内连续异常 {group.LatestConsecutiveAlerts} 次");
            }

            DateTimeOffset at = group.LatestConsecutiveAlerts >= 2
                && group.LatestConsecutiveAlerts == group.MaxConsecutiveAlerts
                    ? group.LatestRecordAt
                    : group.MaxConsecutiveAlertAt;
            return (
                false,
                group.MaxConsecutiveAlerts,
                at,
                $"历史曾出现 45 分钟内连续异常 {group.MaxConsecutiveAlerts} 次（发生于 {at.ToLocalTime():HH:mm}）");
        }

        private static bool ShouldUseTwoHeaderRows(int availableWidth, int dpi, TrendGroup? group)
        {
            float threshold = group is { MaxConsecutiveAlerts: >= 2 } ? 1120f
                : group is { Items.Count: 1 } ? 700f : 900f;
            return availableWidth < DarkPalette.S(threshold, dpi);
        }

        public int GetPreferredHeight(int availableWidth, int dpi)
        {
            float shadowPad = DarkPalette.Current.IsLight ? 3f : 0f;
            if (_groups.Count == 0)
            {
                return DarkPalette.S(112f + shadowPad, dpi);
            }

            var group = GetActiveGroup();
            bool narrow = ShouldUseTwoHeaderRows(availableWidth, dpi, group);
            float headerH = narrow ? 88f : 62f;
            float quickRowH = _groups.Count > 1 ? 30f : 0f;
            if (group is { Items.Count: 1 })
                return DarkPalette.S(Math.Max(104f, (narrow ? 80f : 46f) + quickRowH + 52f) + shadowPad, dpi);
            float chartH = _metricMode == TrendViewMetric.All ? 226f : 176f;
            float footerH = 30f;
            return DarkPalette.S(headerH + quickRowH + chartH + footerH + shadowPad, dpi);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            _groupPickerRect = RectangleF.Empty;
            _prevGroupRect = RectangleF.Empty;
            _nextGroupRect = RectangleF.Empty;
            _modeTrackRect = RectangleF.Empty;
            _modeSegments.Clear();
            _quickGroupPills.Clear();
            _pointHits.Clear();

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(3f, dpi) : 0f;
            var cardRect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(10f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: false);

            float padX = DarkPalette.Sf(18f, dpi);
            float contentW = Math.Max(180f, Width - padX * 2f);
            float y = DarkPalette.Sf(15f, dpi);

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

            using var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
            using var badgeFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);

            const string title = "重复检测趋势";
            float titleW = MeasureNoWrapWidth(g, title, titleFont);
            g.DrawString(title, titleFont, priBrush, new RectangleF(padX, y, titleW + 4f, DarkPalette.Sf(20f, dpi)), sfL);

            TrendGroup? group = GetActiveGroup();
            if (group is null)
            {
                g.DrawString("仅对比已有手动体检记录，绝不自动发起请求", subFont, mutBrush, new RectangleF(padX + titleW + DarkPalette.Sf(10f, dpi), y + DarkPalette.Sf(2f, dpi), Math.Max(120f, contentW - titleW - DarkPalette.Sf(12f, dpi)), DarkPalette.Sf(17f, dpi)), sfL);
                var empRect = new RectangleF(padX, y + DarkPalette.Sf(30f, dpi), contentW, Math.Max(DarkPalette.Sf(44f, dpi), cardRect.Bottom - (y + DarkPalette.Sf(42f, dpi))));
                using (var bg = new SolidBrush(DarkPalette.SubtleBg))
                using (var bd = new Pen(DarkPalette.BorderSubtle, 1f))
                {
                    DarkPalette.FillRoundedRect(g, bg, empRect, DarkPalette.Sf(8f, dpi));
                    DarkPalette.DrawRoundedRect(g, bd, empRect, DarkPalette.Sf(8f, dpi));
                }
                g.DrawString("暂无手动体检趋势数据。手动运行体检后，将按「模型 · 档位 · 通道」分组绘制通过数、推理量、耗时与窗口走势。", subFont, mutBrush, empRect, sfC);
                return;
            }

            // 头部 45 分钟滑动窗连续异常警示徽章（诚实区分近 45 分钟内活跃异常 vs 历史曾出现）
            DateTimeOffset now = DateTimeOffset.Now;
            float badgeX = padX + titleW + DarkPalette.Sf(10f, dpi);
            if (group.MaxConsecutiveAlerts >= 2)
            {
                var alertInfo = ResolveTrendAlertSummary(group, now);
                Color alertCol = alertInfo.IsRecentActive ? DarkPalette.DangerRed : DarkPalette.WarningAmber;
                float desiredAw = MeasureNoWrapWidth(g, alertInfo.BadgeText, badgeFont) + DarkPalette.Sf(26f, dpi);
                float maxAw = Math.Max(DarkPalette.Sf(80f, dpi), Width - padX - badgeX);
                float aw = Math.Min(desiredAw, maxAw);
                float ah = DarkPalette.Sf(20f, dpi);
                var alertRect = new RectangleF(badgeX, y, aw, ah);
                Color alertBg = DarkPalette.BadgeFill(alertCol);
                using (var abg = new SolidBrush(alertBg))
                using (var abd = new Pen(DarkPalette.WithAlpha(alertCol, 165), 1f))
                {
                    DarkPalette.FillRoundedRect(g, abg, alertRect, ah * 0.5f);
                    DarkPalette.DrawRoundedRect(g, abd, alertRect, ah * 0.5f);
                }
                float ts = DarkPalette.Sf(10.5f, dpi);
                DrawWarningTriangleIcon(g, new RectangleF(alertRect.X + DarkPalette.Sf(7f, dpi), alertRect.Y + (ah - ts) * 0.5f, ts, ts), alertCol, dpi);
                using (var afg = new SolidBrush(DarkPalette.ReadableText(alertCol, alertBg)))
                {
                    g.DrawString(alertInfo.BadgeText, badgeFont, afg, new RectangleF(alertRect.X + DarkPalette.Sf(20f, dpi), alertRect.Y, Math.Max(20f, aw - DarkPalette.Sf(24f, dpi)), ah), sfL);
                }
                badgeX = alertRect.Right + DarkPalette.Sf(8f, dpi);
            }
            else
            {
                string cntTag = group.Items.Count == 1 ? "仅 1 次，待比较" : $"{group.Items.Count} 次样本";
                float cw = MeasureNoWrapWidth(g, cntTag, badgeFont) + DarkPalette.Sf(14f, dpi);
                float ch = DarkPalette.Sf(19f, dpi);
                PaintStatusBadge(g, new RectangleF(badgeX, y + DarkPalette.Sf(0.5f, dpi), cw, ch), cntTag, DarkPalette.PillActiveText, badgeFont, dpi);
                badgeX += cw + DarkPalette.Sf(8f, dpi);
            }

            // 右上角（窄屏第二行）：视图模式分段槽 + 分组下拉选择器
            bool narrow = ShouldUseTwoHeaderRows(Width, dpi, group);
            float ctrlH = DarkPalette.Sf(26f, dpi);
            float ctrlY = narrow ? y + DarkPalette.Sf(30f, dpi) : y - DarkPalette.Sf(2f, dpi);

            using var segReg = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            (string Key, string Label)[] modeDefs =
            [
                ("all", "全维"),
                ("reasoning", "推理"),
                ("elapsed", "耗时"),
                ("window", "窗口")
            ];
            float outerPad = DarkPalette.Sf(3f, dpi);
            float segGap = DarkPalette.Sf(2f, dpi);
            float modeW = outerPad * 2f;
            var mWidths = new float[modeDefs.Length];
            for (int i = 0; i < modeDefs.Length; i++)
            {
                mWidths[i] = MeasureNoWrapWidth(g, modeDefs[i].Label, segBold) + DarkPalette.Sf(14f, dpi);
                modeW += mWidths[i] + (i > 0 ? segGap : 0f);
            }

            float rx = Width - padX;
            _modeTrackRect = new RectangleF(rx - modeW, ctrlY, modeW, ctrlH);
            float msx = _modeTrackRect.X + outerPad;
            float mInnerH = Math.Max(14f, ctrlH - outerPad * 2f);
            for (int i = 0; i < modeDefs.Length; i++)
            {
                _modeSegments.Add((modeDefs[i].Key, modeDefs[i].Label, new RectangleF(msx, ctrlY + outerPad, mWidths[i], mInnerH)));
                msx += mWidths[i] + segGap;
            }
            string activeModeKey = _metricMode switch
            {
                TrendViewMetric.Reasoning => "reasoning",
                TrendViewMetric.Elapsed => "elapsed",
                TrendViewMetric.Window => "window",
                _ => "all"
            };
            string hovModeKey = _hoveredCtrl.StartsWith("mode:", StringComparison.Ordinal) ? _hoveredCtrl[5..] : string.Empty;
            PaintSegmentedTrack(g, _modeTrackRect, _modeSegments, activeModeKey, hovModeKey, segReg, segBold, dpi);
            rx = _modeTrackRect.Left - DarkPalette.Sf(8f, dpi);

            // 分组下拉选择器（含 < > 快捷切组，窄屏左对齐充分展开完整通道名）
            string groupSummary = $"{group.DisplayModel} · {group.Effort} · {group.Channel}";
            float navBtnW = _groups.Count > 1 ? DarkPalette.Sf(24f, dpi) : 0f;
            float navGap = DarkPalette.Sf(4f, dpi);

            if (narrow)
            {
                float lx = padX;
                if (_groups.Count > 1)
                {
                    _prevGroupRect = new RectangleF(lx, ctrlY, navBtnW, ctrlH);
                    PaintSoftPillButton(g, _prevGroupRect, "‹", segBold, active: false, hovered: _hoveredCtrl == "g_prev", accent: DarkPalette.TextSecondary, dpi);
                    lx = _prevGroupRect.Right + navGap;
                }

                float rightLimit = _modeTrackRect.Left - DarkPalette.Sf(8f, dpi);
                if (_groups.Count > 1)
                {
                    _nextGroupRect = new RectangleF(rightLimit - navBtnW, ctrlY, navBtnW, ctrlH);
                    PaintSoftPillButton(g, _nextGroupRect, "›", segBold, active: false, hovered: _hoveredCtrl == "g_next", accent: DarkPalette.TextSecondary, dpi);
                    rightLimit = _nextGroupRect.Left - navGap;
                }

                float availPickerW = Math.Max(DarkPalette.Sf(120f, dpi), rightLimit - lx);
                _groupPickerRect = new RectangleF(lx, ctrlY, availPickerW, ctrlH);
            }
            else
            {
                if (_groups.Count > 1)
                {
                    _nextGroupRect = new RectangleF(rx - navBtnW, ctrlY, navBtnW, ctrlH);
                    PaintSoftPillButton(g, _nextGroupRect, "›", segBold, active: false, hovered: _hoveredCtrl == "g_next", accent: DarkPalette.TextSecondary, dpi);
                    rx = _nextGroupRect.Left - navGap;
                }

                float maxPickerW = Math.Max(DarkPalette.Sf(150f, dpi), Math.Min(DarkPalette.Sf(330f, dpi), rx - badgeX - (navBtnW > 0 ? navBtnW + navGap : 0f) - DarkPalette.Sf(8f, dpi)));
                float desiredPickerW = MeasureNoWrapWidth(g, groupSummary, segBold) + DarkPalette.Sf(50f, dpi);
                float pickerW = Math.Clamp(desiredPickerW, DarkPalette.Sf(132f, dpi), maxPickerW);
                _groupPickerRect = new RectangleF(rx - pickerW, ctrlY, pickerW, ctrlH);

                rx = _groupPickerRect.Left - navGap;
                if (_groups.Count > 1)
                {
                    _prevGroupRect = new RectangleF(rx - navBtnW, ctrlY, navBtnW, ctrlH);
                    PaintSoftPillButton(g, _prevGroupRect, "‹", segBold, active: false, hovered: _hoveredCtrl == "g_prev", accent: DarkPalette.TextSecondary, dpi);
                }
            }

            bool hovPicker = _hoveredCtrl == "g_picker";
            float pRad = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using (var pbg = new SolidBrush(hovPicker ? DarkPalette.SubtleHover : DarkPalette.SubtleBg))
            using (var pbd = new Pen(hovPicker ? DarkPalette.BorderHover : DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, pbg, _groupPickerRect, pRad);
                DarkPalette.DrawRoundedRect(g, pbd, _groupPickerRect, pRad);
            }
            string fam = _state.TryGetCatalogModel(group.Model)?.Family ?? CodexConfigInspector.ClassifyModelFamily(group.Model, group.Model);
            Color famCol = ResolveFamilyColor(fam);
            float gDot = DarkPalette.Sf(6f, dpi);
            using (var gdb = new SolidBrush(famCol))
            {
                g.FillEllipse(gdb, _groupPickerRect.X + DarkPalette.Sf(9f, dpi), _groupPickerRect.Y + (ctrlH - gDot) * 0.5f, gDot, gDot);
            }
            using (var gtb = new SolidBrush(DarkPalette.TextPrimary))
            {
                float gx = _groupPickerRect.X + DarkPalette.Sf(19f, dpi);
                float gw = Math.Max(20f, _groupPickerRect.Right - gx - DarkPalette.Sf(18f, dpi));
                g.DrawString(groupSummary, segBold, gtb, new RectangleF(gx, _groupPickerRect.Y, gw, ctrlH), sfL);
            }
            using (var arrowB = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString("▾", segBold, arrowB, new RectangleF(_groupPickerRect.Right - DarkPalette.Sf(16f, dpi), _groupPickerRect.Y, DarkPalette.Sf(12f, dpi), ctrlH), sfC);
            }

            // 副标题 / 快捷分组胶囊条
            bool single = group.Items.Count == 1;
            float curY = ctrlY + ctrlH + DarkPalette.Sf(8f, dpi);
            if (!narrow && !single)
            {
                const string subLine = "同组手动体检记录，缺失数据处断开连线。";
                g.DrawString(subLine, subFont, mutBrush, new RectangleF(padX, curY, contentW, DarkPalette.Sf(17f, dpi)), sfL);
                curY += DarkPalette.Sf(20f, dpi);
            }

            if (_groups.Count > 1)
            {
                float pillH = DarkPalette.Sf(22f, dpi);
                float px = padX;
                using var qpFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
                for (int i = 0; i < _groups.Count && i < 6; i++)
                {
                    var grp = _groups[i];
                    string shortCh = grp.Channel.Length > 10 ? grp.Channel[..10] + "…" : grp.Channel;
                    string pillText = $"{grp.DisplayModel} · {grp.Effort} ({grp.Items.Count})";
                    float pw = MeasureNoWrapWidth(g, pillText, qpFont) + DarkPalette.Sf(grp.MaxConsecutiveAlerts >= 2 ? 24f : 16f, dpi);
                    if (px + pw > Width - padX)
                    {
                        break;
                    }

                    var pRect = new RectangleF(px, curY, pw, pillH);
                    bool isAct = string.Equals(grp.Key, group.Key, StringComparison.OrdinalIgnoreCase);
                    bool isHov = _hoveredCtrl == $"qgrp:{grp.Key}";
                    bool grpRecentActive = grp.LatestConsecutiveAlerts >= 2
                        && (now - grp.LatestRecordAt) <= TimeSpan.FromMinutes(45);
                    Color? alertDotCol = grp.MaxConsecutiveAlerts >= 2
                        ? (grpRecentActive ? DarkPalette.DangerRed : DarkPalette.WarningAmber)
                        : null;
                    PaintSoftPillButton(
                        g,
                        pRect,
                        pillText,
                        qpFont,
                        active: isAct,
                        hovered: isHov,
                        accent: DarkPalette.TextSecondary,
                        dpi,
                        showCheckDot: grp.MaxConsecutiveAlerts >= 2,
                        dotColorOverride: alertDotCol);

                    _quickGroupPills.Add((grp.Key, $"{grp.DisplayModel} · {grp.Effort} · {shortCh}", grp.MaxConsecutiveAlerts, pRect));
                    px += pw + DarkPalette.Sf(6f, dpi);
                }

                curY += pillH + DarkPalette.Sf(8f, dpi);
            }

            if (single)
            {
                var row = RectangleF.FromLTRB(padX, curY, padX + contentW, cardRect.Bottom - DarkPalette.Sf(8f, dpi));
                PaintSingleRecord(g, group, row, dpi);
                return;
            }

            // ========== 多维趋势图绘图区 ==========
            float footerH = DarkPalette.Sf(26f, dpi);
            float chartTop = curY;
            float chartBottom = cardRect.Bottom - footerH - DarkPalette.Sf(4f, dpi);
            float chartTotalH = Math.Max(DarkPalette.Sf(110f, dpi), chartBottom - chartTop);

            PaintTrendPlot(g, group, padX, chartTop, contentW, chartTotalH, dpi);

            // 底部图例 + 交互提示
            float footY = cardRect.Bottom - footerH;
            using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sep, padX, footY, Width - padX, footY);
            }

            PaintTrendLegend(g, padX, footY, contentW, footerH, group, dpi);
        }

        // 单条历史记录没有可连线的相邻样本。整行复用原来的提示与回放热区。
        private void PaintSingleRecord(Graphics g, TrendGroup group, RectangleF row, int dpi)
        {
            var (point, raw) = group.Items[0];
            _pointHits.Add(new PointHitArea(0, point, raw, row,
                new PointF(row.Left + row.Width / 2, row.Top + row.Height / 2), RectangleF.Empty));
            using var bg = new SolidBrush(_hoveredPointIdx == 0 ? DarkPalette.SurfaceHover : DarkPalette.SubtleBg);
            DarkPalette.FillRoundedRect(g, bg, row, DarkPalette.Sf(7, dpi));
            using var label = DarkPalette.CreateUiPixelFont(13, dpi);
            using var value = DarkPalette.CreateUiPixelFont(13, dpi, FontStyle.Bold);
            using var dim = new SolidBrush(DarkPalette.TextSecondary);
            using var ink = new SolidBrush(DarkPalette.TextPrimary);
            using var accent = new SolidBrush(DarkPalette.PillActiveText);
            using var stateInk = new SolidBrush(DarkPalette.ReadableText(ResolveProbeStatusColor(raw), bg.Color));
            using var format = new StringFormat(StringFormat.GenericTypographic)
                { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            string score = point.Completed ? $"{point.Passed}/{point.Checks}" : "";
            string reasoning = !point.Completed ? "—" : point.Reasoning is long count ? $"{FormatCompactTokens(count)} tok" : "未报告";
            string elapsed = point.ElapsedMs > 0 ? FormatElapsedSeconds(point.ElapsedMs) : "—";
            string window = !point.Completed ? "—" : point.Window is > 0 ? FormatWindowK(point.Window.Value) : "未报告";
            float x = row.X + DarkPalette.Sf(12, dpi);
            float width = row.Width - DarkPalette.Sf(20, dpi);
            void Cell(float fraction, string text, Brush brush, bool bold = false)
            {
                float w = width * fraction;
                g.DrawString(text, bold ? value : label, brush, new RectangleF(x, row.Y, w, row.Height), format);
                x += w;
            }
            Cell(.18f, point.At.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), dim);
            Cell(.19f, $"{ResolveProbeStatusLabel(raw)}  {score}", stateInk, true);
            if (_metricMode == TrendViewMetric.All)
            {
                Cell(.18f, $"推理  {reasoning}", ink);
                Cell(.15f, $"耗时  {elapsed}", ink);
                Cell(.18f, $"窗口  {window}", ink);
            }
            else
            {
                string focus = _metricMode switch
                {
                    TrendViewMetric.Reasoning => $"推理用量  {reasoning}",
                    TrendViewMetric.Elapsed => $"响应耗时  {elapsed}",
                    _ => $"实测窗口  {window}"
                };
                Cell(.51f, focus, ink, true);
            }
            Cell(.12f, "回放明细  ›", accent, true);
        }

        private void PaintTrendPlot(Graphics g, TrendGroup group, float padX, float top, float totalW, float totalH, int dpi)
        {
            var items = group.Items;
            int n = items.Count;
            if (n == 0)
            {
                return;
            }

            float leftAxisW = DarkPalette.Sf(60f, dpi);
            float rightAxisW = _metricMode == TrendViewMetric.All ? DarkPalette.Sf(58f, dpi) : DarkPalette.Sf(12f, dpi);
            float plotX = padX + leftAxisW;
            float plotW = Math.Max(80f, totalW - leftAxisW - rightAxisW);

            // 顶部：通过题数状态微轨（24px）
            float scoreStripH = DarkPalette.Sf(22f, dpi);
            float scoreTop = top;
            float xAxisH = DarkPalette.Sf(21f, dpi);
            float winBandH = _metricMode == TrendViewMetric.All ? DarkPalette.Sf(50f, dpi) : 0f;
            float winGap = _metricMode == TrendViewMetric.All ? DarkPalette.Sf(8f, dpi) : 0f;

            float mainTop = scoreTop + scoreStripH + DarkPalette.Sf(6f, dpi);
            float mainH = Math.Max(DarkPalette.Sf(68f, dpi), totalH - scoreStripH - DarkPalette.Sf(6f, dpi) - winBandH - winGap - xAxisH);
            var mainPlot = new RectangleF(plotX, mainTop, plotW, mainH);

            float winTop = mainPlot.Bottom + winGap;
            var winPlot = winBandH > 0 ? new RectangleF(plotX, winTop, plotW, winBandH) : RectangleF.Empty;
            float xAxisY = (winBandH > 0 ? winPlot.Bottom : mainPlot.Bottom) + DarkPalette.Sf(2f, dpi);

            // 计算每个槽位 X 坐标与精准可点热区
            float innerPadX = n == 1 ? plotW * 0.5f : Math.Min(DarkPalette.Sf(26f, dpi), plotW * 0.08f);
            float usableW = Math.Max(1f, plotW - innerPadX * 2f);
            float stepX = n <= 1 ? plotW : usableW / (n - 1);
            var xs = new float[n];
            for (int i = 0; i < n; i++)
            {
                xs[i] = n == 1 ? (plotX + plotW * 0.5f) : (plotX + innerPadX + i * stepX);
            }

            using var axisFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var pillFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var valLabelFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            // 左侧「通过」轨标签
            g.DrawString("通过", axisFont, mutBrush, new RectangleF(padX, scoreTop, leftAxisW - DarkPalette.Sf(6f, dpi), scoreStripH), sfR);

            // 绘制主图网格线与背景微底
            using (var pBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleBg, DarkPalette.Current.IsLight ? 140 : 115)))
            {
                DarkPalette.FillRoundedRect(g, pBg, mainPlot, DarkPalette.Sf(6f, dpi));
            }

            using (var gridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 60 : 38), 1f) { DashPattern = [3f, 4f] })
            {
                float[] ratios = [0.25f, 0.50f, 0.75f, 1.0f];
                foreach (float r in ratios)
                {
                    float gy = mainPlot.Bottom - mainPlot.Height * r;
                    g.DrawLine(gridPen, mainPlot.Left, gy, mainPlot.Right, gy);
                }
            }
            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, mainPlot.Left, mainPlot.Bottom, mainPlot.Right, mainPlot.Bottom);
            }

            // 如果处于悬停槽位，绘制贯穿垂直引导线
            if (_hoveredPointIdx >= 0 && _hoveredPointIdx < n)
            {
                float hx = xs[_hoveredPointIdx];
                using var guidePen = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 130), 1.1f) { DashPattern = [3f, 3f] };
                g.DrawLine(guidePen, hx, scoreTop, hx, xAxisY);
            }

            // 1) 绘制顶部「通过题数」状态轨
            float slotSpan = n == 1 ? DarkPalette.Sf(56f, dpi) : stepX;
            bool compactScore = slotSpan < DarkPalette.Sf(42f, dpi);
            for (int i = 0; i < n; i++)
            {
                var (pt, raw) = items[i];
                Color col = ResolveProbeStatusColor(raw);
                bool isSelected = ReferenceEquals(raw, _activeRecord);
                bool isHovered = i == _hoveredPointIdx;

                string label;
                if (!pt.Completed)
                {
                    label = compactScore ? "×" : "失败";
                }
                else if (IsInsufficientOnlyProbe(raw))
                {
                    label = compactScore ? "?" : $"{pt.Passed}/{pt.Checks}?";
                }
                else if (IsAlertWithUnreportedReasoning(raw))
                {
                    label = compactScore ? "!" : $"{pt.Passed}/{pt.Checks}!";
                }
                else
                {
                    label = compactScore ? $"{pt.Passed}" : $"{pt.Passed}/{pt.Checks}";
                }

                float capW = Math.Clamp(slotSpan - DarkPalette.Sf(4f, dpi), DarkPalette.Sf(16f, dpi), DarkPalette.Sf(44f, dpi));
                float capH = DarkPalette.Sf(19f, dpi);
                var capRect = new RectangleF(xs[i] - capW * 0.5f, scoreTop + (scoreStripH - capH) * 0.5f, capW, capH);

                using var bg = new SolidBrush(DarkPalette.BadgeFill(col, emphasized: isHovered || isSelected));
                using var bd = new Pen(DarkPalette.WithAlpha(col, (isHovered || isSelected) ? 220 : 120), isSelected ? 1.3f : 0.9f);
                using var fg = new SolidBrush(DarkPalette.ReadableText(col, bg.Color));
                DarkPalette.FillRoundedRect(g, bg, capRect, DarkPalette.Sf(4.5f, dpi));
                DarkPalette.DrawRoundedRect(g, bd, capRect, DarkPalette.Sf(4.5f, dpi));
                g.DrawString(label, pillFont, fg, capRect, sfC);
            }

            // 2) 计算各维度坐标范围
            long maxReasoning = 0;
            bool anyReasoning = false;
            long maxElapsed = 0;
            long maxWindow = 0;
            long minWindow = long.MaxValue;
            bool anyWindow = false;

            for (int i = 0; i < n; i++)
            {
                ProbePoint pt = items[i].Point;
                if (pt.Completed && pt.Reasoning.HasValue)
                {
                    anyReasoning = true;
                    if (pt.Reasoning.Value > maxReasoning) maxReasoning = pt.Reasoning.Value;
                }

                if (pt.ElapsedMs > maxElapsed) maxElapsed = pt.ElapsedMs;

                if (pt.Completed && pt.Window.HasValue && pt.Window.Value > 0)
                {
                    anyWindow = true;
                    if (pt.Window.Value > maxWindow) maxWindow = pt.Window.Value;
                    if (pt.Window.Value < minWindow) minWindow = pt.Window.Value;
                }
            }

            double reasoningMaxScale = anyReasoning ? ComputeNiceMax(Math.Max(10L, maxReasoning)) : 100.0;
            double elapsedMaxScale = ComputeNiceMax(Math.Max(1000L, maxElapsed));
            double winMaxScale = anyWindow ? Math.Max(maxWindow * 1.12, 100_000.0) : 500_000.0;
            double winMinScale = anyWindow
                ? (maxWindow == minWindow ? Math.Max(0.0, minWindow * 0.65) : Math.Max(0.0, minWindow * 0.80))
                : 0.0;

            float padTopPx = DarkPalette.Sf(_metricMode == TrendViewMetric.All ? 12f : 24f, dpi);
            float padBotPx = DarkPalette.Sf(10f, dpi);
            float mainInnerH = Math.Max(20f, mainPlot.Height - padTopPx - padBotPx);
            float MapMainY(double val, double minV, double maxV)
            {
                double span = Math.Max(1e-6, maxV - minV);
                double t = Math.Clamp((val - minV) / span, 0.0, 1.0);
                return mainPlot.Bottom - padBotPx - (float)(t * mainInnerH);
            }

            // 左/右 Y 轴刻度文字
            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Reasoning)
            {
                Color leftCol = ResolveContrastAccent(DarkPalette.AccentThink);
                using var lb = new SolidBrush(leftCol);
                if (anyReasoning)
                {
                    g.DrawString(FormatCompactTokens((long)reasoningMaxScale), axisFont, lb, new RectangleF(padX, mainPlot.Top + padTopPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                    g.DrawString(FormatCompactTokens((long)(reasoningMaxScale * 0.5)), axisFont, mutBrush, new RectangleF(padX, mainPlot.Top + padTopPx + mainInnerH * 0.5f - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                    g.DrawString("0", axisFont, mutBrush, new RectangleF(padX, mainPlot.Bottom - padBotPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }
                else
                {
                    g.DrawString("未报告", axisFont, mutBrush, new RectangleF(padX, mainPlot.Top + mainPlot.Height * 0.5f - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }
            }
            else if (_metricMode == TrendViewMetric.Elapsed)
            {
                Color leftCol = ResolveContrastAccent(DarkPalette.CyanAccent);
                using var lb = new SolidBrush(leftCol);
                g.DrawString(FormatElapsedSeconds((long)elapsedMaxScale), axisFont, lb, new RectangleF(padX, mainPlot.Top + padTopPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                g.DrawString(FormatElapsedSeconds((long)(elapsedMaxScale * 0.5)), axisFont, mutBrush, new RectangleF(padX, mainPlot.Top + padTopPx + mainInnerH * 0.5f - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                g.DrawString("0s", axisFont, mutBrush, new RectangleF(padX, mainPlot.Bottom - padBotPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
            }
            else if (_metricMode == TrendViewMetric.Window)
            {
                Color leftCol = DarkPalette.PillActiveText;
                using var lb = new SolidBrush(leftCol);
                if (anyWindow)
                {
                    g.DrawString(FormatWindowK((long)winMaxScale), axisFont, lb, new RectangleF(padX, mainPlot.Top + padTopPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                    g.DrawString(FormatWindowK((long)((winMaxScale + winMinScale) * 0.5)), axisFont, mutBrush, new RectangleF(padX, mainPlot.Top + padTopPx + mainInnerH * 0.5f - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                    g.DrawString(FormatWindowK((long)winMinScale), axisFont, mutBrush, new RectangleF(padX, mainPlot.Bottom - padBotPx - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }
                else
                {
                    g.DrawString("未上报", axisFont, mutBrush, new RectangleF(padX, mainPlot.Top + mainPlot.Height * 0.5f - DarkPalette.Sf(7f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }
            }

            if (_metricMode == TrendViewMetric.All)
            {
                Color rightCol = ResolveContrastAccent(DarkPalette.CyanAccent);
                using var rb = new SolidBrush(rightCol);
                float rxLabel = mainPlot.Right + DarkPalette.Sf(5f, dpi);
                g.DrawString(FormatElapsedSeconds((long)elapsedMaxScale), axisFont, rb, new RectangleF(rxLabel, mainPlot.Top + padTopPx - DarkPalette.Sf(7f, dpi), rightAxisW - DarkPalette.Sf(4f, dpi), DarkPalette.Sf(14f, dpi)), sfL);
                g.DrawString(FormatElapsedSeconds((long)(elapsedMaxScale * 0.5)), axisFont, mutBrush, new RectangleF(rxLabel, mainPlot.Top + padTopPx + mainInnerH * 0.5f - DarkPalette.Sf(7f, dpi), rightAxisW - DarkPalette.Sf(4f, dpi), DarkPalette.Sf(14f, dpi)), sfL);
                g.DrawString("0s", axisFont, mutBrush, new RectangleF(rxLabel, mainPlot.Bottom - padBotPx - DarkPalette.Sf(7f, dpi), rightAxisW - DarkPalette.Sf(4f, dpi), DarkPalette.Sf(14f, dpi)), sfL);
            }

            // 3) 绘制响应耗时折线（All 或 Elapsed 模式；仅相邻均 Completed 时连线，执行失败不断混淆）
            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Elapsed)
            {
                Color elCol = DarkPalette.CyanAccent;
                float stroke = _metricMode == TrendViewMetric.Elapsed ? DarkPalette.Sf(2.2f, dpi) : DarkPalette.Sf(1.55f, dpi);
                using var elPen = new Pen(DarkPalette.WithAlpha(elCol, _metricMode == TrendViewMetric.Elapsed ? 235 : 185), stroke)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                if (_metricMode == TrendViewMetric.All)
                {
                    elPen.DashPattern = [4f, 3f];
                }

                for (int i = 0; i < n - 1; i++)
                {
                    if (items[i].Point.Completed && items[i + 1].Point.Completed)
                    {
                        float y1 = MapMainY(items[i].Point.ElapsedMs, 0.0, elapsedMaxScale);
                        float y2 = MapMainY(items[i + 1].Point.ElapsedMs, 0.0, elapsedMaxScale);
                        g.DrawLine(elPen, xs[i], y1, xs[i + 1], y2);
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    ProbePoint pt = items[i].Point;
                    float py = MapMainY(pt.ElapsedMs, 0.0, elapsedMaxScale);
                    float r = DarkPalette.Sf(_metricMode == TrendViewMetric.Elapsed ? 4.2f : 3.0f, dpi);
                    if (i == _hoveredPointIdx) r += DarkPalette.Sf(1.4f, dpi);

                    if (!pt.Completed)
                    {
                        if (_metricMode == TrendViewMetric.Elapsed)
                        {
                            DrawFailedCrossMarker(g, xs[i], py, r + DarkPalette.Sf(1f, dpi), dpi);
                        }
                        continue;
                    }

                    using var fill = new SolidBrush(DarkPalette.Surface);
                    using var bd = new Pen(elCol, DarkPalette.Sf(1.6f, dpi));
                    g.FillEllipse(fill, xs[i] - r, py - r, r * 2f, r * 2f);
                    g.DrawEllipse(bd, xs[i] - r, py - r, r * 2f, r * 2f);

                    if (_metricMode == TrendViewMetric.Elapsed && n <= 12)
                    {
                        using var vb = new SolidBrush(ResolveContrastAccent(elCol));
                        g.DrawString(FormatElapsedSeconds(pt.ElapsedMs), valLabelFont, vb, new RectangleF(xs[i] - DarkPalette.Sf(22f, dpi), py - DarkPalette.Sf(17f, dpi), DarkPalette.Sf(44f, dpi), DarkPalette.Sf(13f, dpi)), sfC);
                    }
                }
            }

            // 4) 绘制推理 Token 折线（All 或 Reasoning 模式 —— Reasoning 为 null 时折线必须严格断开，绝不画成 0！）
            var primaryAnchors = new PointF[n];
            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Reasoning)
            {
                Color rCol = DarkPalette.AccentThink;
                using var rPen = new Pen(rCol, DarkPalette.Sf(2.2f, dpi))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };

                // 严格按相邻有效点分段绘制，遇到 Reasoning == null 或 !Completed 自动断开！
                for (int i = 0; i < n - 1; i++)
                {
                    var p1 = items[i].Point;
                    var p2 = items[i + 1].Point;
                    if (p1.Completed && p1.Reasoning.HasValue && p2.Completed && p2.Reasoning.HasValue)
                    {
                        float y1 = MapMainY(p1.Reasoning.Value, 0.0, reasoningMaxScale);
                        float y2 = MapMainY(p2.Reasoning.Value, 0.0, reasoningMaxScale);
                        g.DrawLine(rPen, xs[i], y1, xs[i + 1], y2);
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    var (pt, raw) = items[i];
                    bool isHov = i == _hoveredPointIdx;
                    bool isSel = ReferenceEquals(raw, _activeRecord);

                    if (!pt.Completed)
                    {
                        float fy = mainPlot.Bottom - padBotPx - mainInnerH * 0.14f;
                        primaryAnchors[i] = new PointF(xs[i], fy);
                        DrawFailedCrossMarker(g, xs[i], fy, DarkPalette.Sf(isHov ? 5.5f : 4.4f, dpi), dpi);
                    }
                    else if (!pt.Reasoning.HasValue)
                    {
                        // 缺失值：严禁画成 0！放在 0 轴上方低位并避开响应耗时点，绘制空心虚线圆标记缺失断点
                        float elapsedY = MapMainY(pt.ElapsedMs, 0.0, elapsedMaxScale);
                        float my = mainPlot.Bottom - padBotPx - mainInnerH * 0.16f;
                        if (_metricMode == TrendViewMetric.All && Math.Abs(my - elapsedY) < DarkPalette.Sf(15f, dpi))
                        {
                            my = mainPlot.Bottom - padBotPx - DarkPalette.Sf(4f, dpi);
                        }
                        primaryAnchors[i] = new PointF(xs[i], my);
                        DrawMissingHollowMarker(g, xs[i], my, DarkPalette.Sf(isHov ? 5.2f : 4.2f, dpi), dpi);
                        if (n <= 10)
                        {
                            float lblY = (_metricMode == TrendViewMetric.All && Math.Abs((my - DarkPalette.Sf(16f, dpi)) - elapsedY) < DarkPalette.Sf(12f, dpi))
                                ? my + DarkPalette.Sf(5f, dpi)
                                : my - DarkPalette.Sf(17f, dpi);
                            lblY = Math.Clamp(lblY, mainPlot.Top + DarkPalette.Sf(2f, dpi), mainPlot.Bottom - DarkPalette.Sf(13f, dpi));
                            g.DrawString("未报", axisFont, mutBrush, new RectangleF(xs[i] - DarkPalette.Sf(18f, dpi), lblY, DarkPalette.Sf(36f, dpi), DarkPalette.Sf(12f, dpi)), sfC);
                        }
                    }
                    else
                    {
                        // 明确数值（含明确报告的 0）：正常落点并保留告警语义
                        float py = MapMainY(pt.Reasoning.Value, 0.0, reasoningMaxScale);
                        primaryAnchors[i] = new PointF(xs[i], py);
                        Color ptCol = pt.Reasoning.Value == 0
                            ? DarkPalette.DangerRed
                            : (pt.Level is CodexHealthLevel.Degraded or CodexHealthLevel.Suspected ? ResolveHealthColor(pt.Level, false) : rCol);

                        float r = DarkPalette.Sf(isHov || isSel ? 5.4f : 4.2f, dpi);
                        if (isSel || isHov)
                        {
                            using var halo = new SolidBrush(DarkPalette.WithAlpha(ptCol, 55));
                            g.FillEllipse(halo, xs[i] - r * 1.9f, py - r * 1.9f, r * 3.8f, r * 3.8f);
                        }
                        using (var fill = new SolidBrush(ptCol))
                        using (var ring = new Pen(DarkPalette.Surface, DarkPalette.Sf(1.5f, dpi)))
                        {
                            g.FillEllipse(fill, xs[i] - r, py - r, r * 2f, r * 2f);
                            g.DrawEllipse(ring, xs[i] - r, py - r, r * 2f, r * 2f);
                        }

                        if (_metricMode == TrendViewMetric.Reasoning && n <= 12)
                        {
                            using var vb = new SolidBrush(ResolveContrastAccent(ptCol));
                            g.DrawString(FormatCompactTokens(pt.Reasoning.Value), valLabelFont, vb, new RectangleF(xs[i] - DarkPalette.Sf(22f, dpi), py - DarkPalette.Sf(18f, dpi), DarkPalette.Sf(44f, dpi), DarkPalette.Sf(13f, dpi)), sfC);
                        }
                    }
                }

                if (!anyReasoning)
                {
                    g.DrawString("本组暂无推理用量上报（缺失点折线已断开，未按 0 绘制）", axisFont, mutBrush, new RectangleF(mainPlot.Left, mainPlot.Top + DarkPalette.Sf(4f, dpi), mainPlot.Width, DarkPalette.Sf(15f, dpi)), sfC);
                }
            }
            else if (_metricMode == TrendViewMetric.Elapsed)
            {
                for (int i = 0; i < n; i++)
                {
                    primaryAnchors[i] = new PointF(xs[i], MapMainY(items[i].Point.ElapsedMs, 0.0, elapsedMaxScale));
                }
            }
            else if (_metricMode == TrendViewMetric.Window)
            {
                PaintWindowSeries(g, items, xs, mainPlot, padTopPx, padBotPx, anyWindow, winMinScale, winMaxScale, primaryAnchors, showPointLabels: n <= 12, dpi);
            }

            // 5) 在「全维」模式下，绘制底部独立「上下文窗口」子轨（Window 为 null 时折线严格断开！）
            if (_metricMode == TrendViewMetric.All && !winPlot.IsEmpty)
            {
                using (var wBg = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.SubtleBg, DarkPalette.Current.IsLight ? 140 : 115)))
                using (var wBd = new Pen(DarkPalette.BorderSubtle, 1f))
                {
                    DarkPalette.FillRoundedRect(g, wBg, winPlot, DarkPalette.Sf(6f, dpi));
                    DarkPalette.DrawRoundedRect(g, wBd, winPlot, DarkPalette.Sf(6f, dpi));
                }

                if (anyWindow)
                {
                    using var wb = new SolidBrush(DarkPalette.PillActiveText);
                    g.DrawString(FormatWindowK(maxWindow), axisFont, wb, new RectangleF(padX, winPlot.Top + DarkPalette.Sf(3f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                    string lowLabel = minWindow < maxWindow ? FormatWindowK(minWindow) : "窗口";
                    g.DrawString(lowLabel, axisFont, mutBrush, new RectangleF(padX, winPlot.Bottom - DarkPalette.Sf(17f, dpi), leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }
                else
                {
                    g.DrawString("窗口", axisFont, mutBrush, new RectangleF(padX, winPlot.Top + (winPlot.Height - DarkPalette.Sf(14f, dpi)) * 0.5f, leftAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfR);
                }

                var dummyAnchors = new PointF[n];
                PaintWindowSeries(g, items, xs, winPlot, DarkPalette.Sf(10f, dpi), DarkPalette.Sf(9f, dpi), anyWindow, winMinScale, winMaxScale, dummyAnchors, showPointLabels: false, dpi);
            }

            // 6) 高亮连续异常告警点（ConsecutiveAlerts >= 2）并建立全部热区
            float colBottomY = winBandH > 0 ? winPlot.Bottom : mainPlot.Bottom;
            for (int i = 0; i < n; i++)
            {
                var (pt, raw) = items[i];
                PointF anchor = primaryAnchors[i];
                RectangleF alertHit = RectangleF.Empty;

                if (pt.ConsecutiveAlerts >= 2)
                {
                    Color aCol = pt.Level == CodexHealthLevel.Degraded ? DarkPalette.DangerRed : DarkPalette.WarningAmber;
                    float ringR = DarkPalette.Sf(8.5f, dpi);
                    using (var halo = new SolidBrush(DarkPalette.WithAlpha(aCol, 42)))
                    using (var ringPen = new Pen(aCol, DarkPalette.Sf(1.45f, dpi)))
                    {
                        g.FillEllipse(halo, anchor.X - ringR * 1.35f, anchor.Y - ringR * 1.35f, ringR * 2.7f, ringR * 2.7f);
                        g.DrawEllipse(ringPen, anchor.X - ringR, anchor.Y - ringR, ringR * 2f, ringR * 2f);
                    }

                    string aTag = $"×{pt.ConsecutiveAlerts}";
                    float atW = Math.Max(DarkPalette.Sf(22f, dpi), MeasureNoWrapWidth(g, aTag, pillFont) + DarkPalette.Sf(8f, dpi));
                    float atH = DarkPalette.Sf(15f, dpi);
                    float atY = Math.Max(mainPlot.Top + DarkPalette.Sf(2f, dpi), anchor.Y - ringR - atH - DarkPalette.Sf(2f, dpi));
                    var badgeR = new RectangleF(anchor.X - atW * 0.5f, atY, atW, atH);
                    using (var bbg = new SolidBrush(aCol))
                    using (var bfg = new SolidBrush(DarkPalette.TextOnFill(aCol)))
                    {
                        DarkPalette.FillRoundedRect(g, bbg, badgeR, atH * 0.5f);
                        g.DrawString(aTag, pillFont, bfg, badgeR, sfC);
                    }

                    float minHit = DarkPalette.Sf(20f, dpi);
                    var circleHit = new RectangleF(anchor.X - minHit * 0.5f, anchor.Y - minHit * 0.5f, minHit, minHit);
                    alertHit = RectangleF.Union(circleHit, badgeR);
                }

                float hitHalfW = n == 1 ? DarkPalette.Sf(30f, dpi) : Math.Max(DarkPalette.Sf(10f, dpi), stepX * 0.5f);
                var colHit = new RectangleF(xs[i] - hitHalfW, scoreTop, hitHalfW * 2f, Math.Max(20f, colBottomY - scoreTop));
                _pointHits.Add(new PointHitArea(i, pt, raw, colHit, anchor, alertHit));
            }

            // 7) X 轴时间刻度（自适应稀疏抽样，绝不重叠）
            bool multipleDates = items[0].Point.At.ToLocalTime().Date != items[^1].Point.At.ToLocalTime().Date;
            float textWidth = DarkPalette.Sf(multipleDates ? 96 : 48, dpi);
            int labels = Math.Min(n, Math.Max(2, 1 + (int)(usableW / (textWidth + DarkPalette.Sf(10, dpi)))));
            int lastLabel = -1;
            for (int k = 0; k < labels; k++)
            {
                int i = labels == 1 ? 0 : (int)Math.Round(k * (n - 1d) / (labels - 1));
                if (i <= lastLabel) continue;
                string stamp = items[i].Point.At.ToLocalTime().ToString(multipleDates ? "MM-dd HH:mm" : "HH:mm", CultureInfo.InvariantCulture);
                float lx = Math.Clamp(xs[i] - textWidth / 2, padX, Math.Max(padX, padX + totalW - textWidth));
                g.DrawString(stamp, axisFont, mutBrush, new RectangleF(lx, xAxisY, textWidth, xAxisH), sfC);
                lastLabel = i;
            }
        }

        private void PaintWindowSeries(
            Graphics g,
            List<(ProbePoint Point, CodexProbeResult Raw)> items,
            float[] xs,
            RectangleF area,
            float padTop,
            float padBot,
            bool anyWindow,
            double minScale,
            double maxScale,
            PointF[] anchorsOut,
            bool showPointLabels,
            int dpi)
        {
            int n = items.Count;
            using var axisFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var valFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float innerH = Math.Max(12f, area.Height - padTop - padBot);
            float MapWinY(long winVal)
            {
                double span = Math.Max(1.0, maxScale - minScale);
                double t = Math.Clamp((winVal - minScale) / span, 0.0, 1.0);
                return area.Bottom - padBot - (float)(t * innerH);
            }

            if (!anyWindow)
            {
                for (int i = 0; i < n; i++)
                {
                    float cy = area.Top + area.Height * 0.5f;
                    anchorsOut[i] = new PointF(xs[i], cy);
                }

                g.DrawString("本组均未上报实测上下文窗口（缺失不画 0，不以默认估计填充）", axisFont, mutBrush, area, sfC);
                return;
            }

            Color wCol = DarkPalette.PillActiveText;
            using var wPen = new Pen(wCol, DarkPalette.Sf(1.9f, dpi))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            // 严格分段连线：仅当相邻两点均 Completed 且 Window.HasValue 时连接，null 处必须断开！
            for (int i = 0; i < n - 1; i++)
            {
                var p1 = items[i].Point;
                var p2 = items[i + 1].Point;
                if (p1.Completed && p1.Window.HasValue && p2.Completed && p2.Window.HasValue)
                {
                    g.DrawLine(wPen, xs[i], MapWinY(p1.Window.Value), xs[i + 1], MapWinY(p2.Window.Value));
                }
            }

            for (int i = 0; i < n; i++)
            {
                var pt = items[i].Point;
                bool isHov = i == _hoveredPointIdx;
                if (!pt.Completed)
                {
                    float fy = area.Top + area.Height * 0.5f;
                    anchorsOut[i] = new PointF(xs[i], fy);
                    DrawFailedCrossMarker(g, xs[i], fy, DarkPalette.Sf(3.5f, dpi), dpi);
                }
                else if (!pt.Window.HasValue)
                {
                    float my = area.Top + area.Height * 0.5f;
                    anchorsOut[i] = new PointF(xs[i], my);
                    DrawMissingHollowMarker(g, xs[i], my, DarkPalette.Sf(isHov ? 4.4f : 3.5f, dpi), dpi);
                }
                else
                {
                    float py = MapWinY(pt.Window.Value);
                    anchorsOut[i] = new PointF(xs[i], py);
                    float r = DarkPalette.Sf(isHov ? 4.5f : 3.4f, dpi);
                    using var fill = new SolidBrush(wCol);
                    using var ring = new Pen(DarkPalette.Surface, DarkPalette.Sf(1.3f, dpi));
                    g.FillEllipse(fill, xs[i] - r, py - r, r * 2f, r * 2f);
                    g.DrawEllipse(ring, xs[i] - r, py - r, r * 2f, r * 2f);

                    if (showPointLabels)
                    {
                        using var vb = new SolidBrush(ResolveContrastAccent(wCol));
                        g.DrawString(FormatWindowK(pt.Window.Value), valFont, vb, new RectangleF(xs[i] - DarkPalette.Sf(22f, dpi), py - DarkPalette.Sf(17f, dpi), DarkPalette.Sf(44f, dpi), DarkPalette.Sf(13f, dpi)), sfC);
                    }
                }
            }
        }

        private static void DrawMissingHollowMarker(Graphics g, float cx, float cy, float r, int dpi)
        {
            using var bg = new SolidBrush(DarkPalette.Surface);
            using var pen = new Pen(DarkPalette.TextMuted, DarkPalette.Sf(1.35f, dpi)) { DashPattern = [2f, 2f] };
            g.FillEllipse(bg, cx - r, cy - r, r * 2f, r * 2f);
            g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
            float d = r * 0.55f;
            using var slash = new Pen(DarkPalette.TextMuted, DarkPalette.Sf(1.1f, dpi));
            g.DrawLine(slash, cx - d, cy + d, cx + d, cy - d);
        }

        private static void DrawFailedCrossMarker(Graphics g, float cx, float cy, float r, int dpi)
        {
            using var pen = new Pen(DarkPalette.DangerRed, DarkPalette.Sf(1.8f, dpi))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
            g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
        }

        private void PaintTrendLegend(Graphics g, float padX, float y, float contentW, float h, TrendGroup group, int dpi)
        {
            using var legFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float x = padX;
            float cy = y + h * 0.5f;

            void DrawSwatch(Color col, string text, bool dashed = false, bool hollow = false, bool cross = false)
            {
                float sw = DarkPalette.Sf(10f, dpi);
                if (cross)
                {
                    DrawFailedCrossMarker(g, x + DarkPalette.Sf(4f, dpi), cy, DarkPalette.Sf(3.3f, dpi), dpi);
                    sw = DarkPalette.Sf(9f, dpi);
                }
                else if (hollow)
                {
                    DrawMissingHollowMarker(g, x + DarkPalette.Sf(4.5f, dpi), cy, DarkPalette.Sf(3.8f, dpi), dpi);
                    sw = DarkPalette.Sf(10f, dpi);
                }
                else if (dashed)
                {
                    using var p = new Pen(col, DarkPalette.Sf(1.6f, dpi)) { DashPattern = [3f, 2f] };
                    g.DrawLine(p, x, cy, x + sw, cy);
                }
                else
                {
                    float d = DarkPalette.Sf(6.5f, dpi);
                    using var b = new SolidBrush(col);
                    g.FillEllipse(b, x, cy - d * 0.5f, d, d);
                    sw = d + DarkPalette.Sf(2f, dpi);
                }

                float tw = MeasureNoWrapWidth(g, text, legFont);
                g.DrawString(text, legFont, secBrush, new RectangleF(x + sw + DarkPalette.Sf(4f, dpi), y, tw + 4f, h), sfL);
                x += sw + DarkPalette.Sf(4f, dpi) + tw + DarkPalette.Sf(14f, dpi);
            }

            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Reasoning)
            {
                DrawSwatch(DarkPalette.AccentThink, "推理量");
            }
            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Elapsed)
            {
                DrawSwatch(DarkPalette.CyanAccent, "响应耗时", dashed: _metricMode == TrendViewMetric.All);
            }
            if (_metricMode is TrendViewMetric.All or TrendViewMetric.Window)
            {
                DrawSwatch(DarkPalette.PillActiveText, "实测窗口");
            }
            DrawSwatch(DarkPalette.TextMuted, "缺失断开", hollow: true);
            DrawSwatch(DarkPalette.DangerRed, "执行失败", cross: true);

            const string rightHint = "点击数据点可回放明细";
            float availRight = padX + contentW - x;
            if (availRight >= DarkPalette.Sf(140f, dpi))
            {
                g.DrawString(rightHint, legFont, mutBrush, new RectangleF(x, y, availRight, h), sfR);
            }
        }

        private static double ComputeNiceMax(long maxVal)
        {
            if (maxVal <= 10) return 10.0;
            double exp = Math.Pow(10.0, Math.Floor(Math.Log10(maxVal)));
            double frac = maxVal / exp;
            double nice = frac <= 1.2 ? 1.2 : frac <= 1.5 ? 1.5 : frac <= 2.0 ? 2.0 : frac <= 3.0 ? 3.0 : frac <= 5.0 ? 5.0 : frac <= 8.0 ? 8.0 : 10.0;
            return nice * exp;
        }

        private string BuildPointTooltip(PointHitArea hit)
        {
            ProbePoint pt = hit.Point;
            CodexProbeResult raw = hit.Raw;
            string header = $"第 {hit.Index + 1} 次体检 · {pt.At.ToLocalTime():MM-dd HH:mm:ss}";
            string statusLine = ResolveProbeStatusLabel(raw);

            string passLine = !pt.Completed
                ? $"执行失败（{(string.IsNullOrWhiteSpace(raw.ErrorMessage) ? "未返回有效结果" : raw.ErrorMessage)}）"
                : IsAlertWithUnreportedReasoning(raw)
                    ? "3/3 通过，但未报告推理用量（窗口/路由已检出异常）"
                    : IsInsufficientOnlyProbe(raw)
                        ? "3/3 通过，未报告推理用量"
                        : $"{pt.Passed}/{pt.Checks} 通过";

            string reasonLine = !pt.Completed
                ? "--"
                : pt.Reasoning.HasValue
                    ? (pt.Reasoning.Value == 0 ? "0 tok（明确报告为 0）" : $"{pt.Reasoning.Value:N0} tok（总输出 {pt.Output:N0}）")
                    : "未报告（折线已断开）";

            string winLine = !pt.Completed
                ? "--"
                : pt.Window.HasValue
                    ? $"{FormatWindowK(pt.Window.Value)}（日志实测上报）"
                    : "未报告（折线已断开）";

            var lines = new List<string>
            {
                header,
                $"配置：{pt.Model} · {pt.Effort} 档 · {pt.Channel}",
                $"判定：{statusLine}",
                $"通过题数：{passLine}",
                $"推理用量：{reasonLine}",
                $"响应耗时：{FormatElapsedSeconds(pt.ElapsedMs)}",
                $"上下文窗口：{winLine}"
            };

            if (pt.ConsecutiveAlerts >= 2)
            {
                bool within45m = (DateTimeOffset.Now - pt.At) <= TimeSpan.FromMinutes(45);
                lines.Add(within45m
                    ? $"连续异常：近 45 分钟内连续异常 {pt.ConsecutiveAlerts} 次"
                    : $"连续异常：历史 45 分钟滑动窗内连续异常 {pt.ConsecutiveAlerts} 次（发生于 {pt.At.ToLocalTime():HH:mm}）");
            }

            lines.Add("点击定位并在上方回放完整明细");
            return string.Join("\n", lines);
        }

        private void ShowGroupDropdown()
        {
            if (_groups.Count == 0)
            {
                return;
            }

            _groupMenu.Items.Clear();
            DateTimeOffset now = DateTimeOffset.Now;
            foreach (var grp in _groups)
            {
                string alertSuffix = string.Empty;
                if (grp.MaxConsecutiveAlerts >= 2)
                {
                    var info = ResolveTrendAlertSummary(grp, now);
                    alertSuffix = info.IsRecentActive
                        ? $"  [近45分连续异常×{info.AlertCount}]"
                        : $"  [曾连续异常×{info.AlertCount} @{info.AlertAt.ToLocalTime():HH:mm}]";
                }
                string label = $"{grp.DisplayModel} · {grp.Effort} · {grp.Channel}  ({grp.Items.Count}次){alertSuffix}";
                var item = new ToolStripMenuItem(label)
                {
                    Checked = string.Equals(grp.Key, _activeGroupKey, StringComparison.OrdinalIgnoreCase),
                    Tag = grp.Key
                };
                item.Click += (_, _) =>
                {
                    _manualGroupKey = grp.Key;
                    _activeGroupKey = grp.Key;
                    _hoveredPointIdx = -1;
                    PreferredHeightChanged?.Invoke();
                    Invalidate();
                };
                _groupMenu.Items.Add(item);
            }

            Point pt = new((int)_groupPickerRect.Left, (int)_groupPickerRect.Bottom + 2);
            _groupMenu.Show(this, pt);
        }

        private void StepGroup(int delta)
        {
            if (_groups.Count <= 1)
            {
                return;
            }

            int idx = _groups.FindIndex(g => string.Equals(g.Key, _activeGroupKey, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = 0;
            int next = (idx + delta + _groups.Count) % _groups.Count;
            _manualGroupKey = _groups[next].Key;
            _activeGroupKey = _groups[next].Key;
            _hoveredPointIdx = -1;
            PreferredHeightChanged?.Invoke();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            string ctrl = string.Empty;
            string ctrlTip = string.Empty;
            int hitIdx = -1;

            if (!_groupPickerRect.IsEmpty && _groupPickerRect.Contains(e.Location))
            {
                ctrl = "g_picker";
                ctrlTip = "点击切换 (模型 / 档位 / 通道) 趋势分组";
            }
            else if (!_prevGroupRect.IsEmpty && _prevGroupRect.Contains(e.Location))
            {
                ctrl = "g_prev";
                ctrlTip = "切换上一分组";
            }
            else if (!_nextGroupRect.IsEmpty && _nextGroupRect.Contains(e.Location))
            {
                ctrl = "g_next";
                ctrlTip = "切换下一分组";
            }
            else
            {
                foreach (var (key, _, rect) in _modeSegments)
                {
                    if (rect.Contains(e.Location))
                    {
                        ctrl = $"mode:{key}";
                        ctrlTip = key switch
                        {
                            "reasoning" => "专注查看推理 Token 趋势（缺失点自动断开）",
                            "elapsed" => "专注查看响应耗时趋势",
                            "window" => "专注查看日志实测上下文窗口趋势（缺失点自动断开）",
                            _ => "同屏查看通过题数、推理量、耗时与实测窗口全维趋势"
                        };
                        break;
                    }
                }

                if (string.IsNullOrEmpty(ctrl))
                {
                    foreach (var (gKey, label, _, rect) in _quickGroupPills)
                    {
                        if (rect.Contains(e.Location))
                        {
                            ctrl = $"qgrp:{gKey}";
                            ctrlTip = $"切换到分组：{label}";
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(ctrl))
            {
                hitIdx = HitTestPointIndex(e.Location);
            }

            bool changed = ctrl != _hoveredCtrl || hitIdx != _hoveredPointIdx;
            _hoveredCtrl = ctrl;
            _hoveredPointIdx = hitIdx;

            if (hitIdx >= 0 && hitIdx < _pointHits.Count)
            {
                Cursor = Cursors.Hand;
                _lastCtrlTip = string.Empty;
                _toolTip.SetToolTip(this, string.Empty);
                _toolTip.ShowDynamic(this, BuildPointTooltip(_pointHits[hitIdx]), Cursor.Position);
            }
            else
            {
                _toolTip.HideDynamic(this);
                Cursor = !string.IsNullOrEmpty(ctrl) ? Cursors.Hand : Cursors.Default;
                if (ctrlTip != _lastCtrlTip)
                {
                    _lastCtrlTip = ctrlTip;
                    _toolTip.SetToolTip(this, ctrlTip);
                }
            }

            if (changed)
            {
                Invalidate();
            }
        }

        private int HitTestPointIndex(Point pt)
        {
            // 第一优先级：告警点直接热区
            for (int i = 0; i < _pointHits.Count; i++)
            {
                if (!_pointHits[i].AlertHitRect.IsEmpty && _pointHits[i].AlertHitRect.Contains(pt))
                {
                    return i;
                }
            }

            // 第二优先级：最近列/数据点锚点
            int bestIdx = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < _pointHits.Count; i++)
            {
                if (_pointHits[i].ColumnRect.Contains(pt))
                {
                    float dx = Math.Abs(pt.X - _pointHits[i].PrimaryAnchor.X);
                    if (dx < bestDist)
                    {
                        bestDist = dx;
                        bestIdx = i;
                    }
                }
            }

            return bestIdx;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _toolTip.HideDynamic(this);
            if (_hoveredPointIdx != -1 || !string.IsNullOrEmpty(_hoveredCtrl))
            {
                _hoveredPointIdx = -1;
                _hoveredCtrl = string.Empty;
                _lastCtrlTip = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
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

            if (!_groupPickerRect.IsEmpty && _groupPickerRect.Contains(e.Location))
            {
                ShowGroupDropdown();
                return;
            }

            if (!_prevGroupRect.IsEmpty && _prevGroupRect.Contains(e.Location))
            {
                StepGroup(-1);
                return;
            }

            if (!_nextGroupRect.IsEmpty && _nextGroupRect.Contains(e.Location))
            {
                StepGroup(1);
                return;
            }

            foreach (var (key, _, rect) in _modeSegments)
            {
                if (rect.Contains(e.Location))
                {
                    TrendViewMetric next = key switch
                    {
                        "reasoning" => TrendViewMetric.Reasoning,
                        "elapsed" => TrendViewMetric.Elapsed,
                        "window" => TrendViewMetric.Window,
                        _ => TrendViewMetric.All
                    };
                    if (next != _metricMode)
                    {
                        _metricMode = next;
                        PreferredHeightChanged?.Invoke();
                        Invalidate();
                    }
                    return;
                }
            }

            foreach (var (gKey, _, _, rect) in _quickGroupPills)
            {
                if (rect.Contains(e.Location))
                {
                    _manualGroupKey = gKey;
                    _activeGroupKey = gKey;
                    _hoveredPointIdx = -1;
                    PreferredHeightChanged?.Invoke();
                    Invalidate();
                    return;
                }
            }

            int idx = HitTestPointIndex(e.Location);
            if (idx >= 0 && idx < _pointHits.Count)
            {
                RecordSelected?.Invoke(_pointHits[idx].Raw);
            }
        }
    }

    // ==================== 区块 5：跨模型横向对比记录表（含行内复测状态与严格 CLI 门控） ====================

    private sealed class ProbeHistoryTableCard : Control
    {
        private const float HeaderHLogical = 50f;
        private const float ColHeadHLogical = 32f;
        private const float RowHLogical = 46f;
        private const float EmptyHLogical = 76f;
        private const float BottomPadLogical = 10f;

        private readonly ThemedToolTip _toolTip;
        private CodexHealthStateSnapshot _state = CodexHealthStateSnapshot.Empty;
        private bool _cliAvailable;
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
        private string _lastTip = string.Empty;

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

        public void UpdateState(CodexHealthStateSnapshot state, bool cliAvailable, string currentModelSlug, CodexProbeResult? activeRecord)
        {
            _state = state;
            _cliAvailable = cliAvailable;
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

            using var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            const string title = "近期实测与跨模型横向对比";
            float titleW = MeasureNoWrapWidth(g, title, titleFont);
            g.DrawString(title, titleFont, titleBrush, new RectangleF(padX, 0f, titleW + 4f, headH), sfL);

            using var cntFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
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

            using var segReg = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var segBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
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
            bool compact = Width < DarkPalette.S(880f, dpi);

            using (var hBg = new SolidBrush(DarkPalette.SurfaceAlt))
            using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.FillRectangle(hBg, 1f, colY, Width - 2f, colH);
                g.DrawLine(sep, 1f, colY, Width - 1f, colY);
                g.DrawLine(sep, 1f, colY + colH, Width - 1f, colY + colH);
            }

            float tableW = Math.Max(200f, Width - padX * 2f);
            float[] weights = compact
                ? [0.12f, 0.21f, 0.09f, 0.14f, 0.07f, 0.18f, 0.00f, 0.08f, 0.11f]
                : [0.11f, 0.19f, 0.08f, 0.13f, 0.07f, 0.18f, 0.07f, 0.07f, 0.10f];
            string[] headers = ["时间", "模型", "档位", "状态结论", "得分", "推理用量", "输出", "耗时", "复测"];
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

            using var chFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Bold);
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
                using var empFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
                using var empBrush = new SolidBrush(DarkPalette.TextMuted);
                string emptyMsg = _onlyCurrentModel
                    ? "当前模型暂无实测记录，可切换「全部对比」或手动发起一次体检。"
                    : "暂无实测对比记录。在上方选好模型与思考档位后手动点击「开始体检」，即可逐次对比表现。";
                g.DrawString(emptyMsg, empFont, empBrush, new RectangleF(padX, rowY, tableW, DarkPalette.Sf(EmptyHLogical, dpi)), sfC);
                return;
            }

            float rowH = DarkPalette.Sf(RowHLogical, dpi);
            using var uiReg = DarkPalette.CreateUiPixelFont(compact ? 12f : 13f, dpi, FontStyle.Regular);
            using var uiBold = DarkPalette.CreateUiPixelFont(compact ? 12 : 13, dpi, FontStyle.Bold);
            using var pillBold = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);

            for (int rIdx = 0; rIdx < _visibleRows.Count; rIdx++)
            {
                var row = _visibleRows[rIdx];
                var rRect = new RectangleF(1f, rowY, Width - 2f, rowH);
                bool selected = ReferenceEquals(row, _activeRecord);
                bool hovered = rIdx == _hoveredRow;
                Color rowBg = selected ? DarkPalette.SurfaceSelected : hovered ? DarkPalette.SurfaceHover : DarkPalette.Surface;
                bool isThisRowProbing = IsMatchingProbingTarget(_state, row.RequestedModel, row.ConfiguredEffort);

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

                // 列 3：统一且诚实的状态胶囊（执行失败与数据不足严格分离）
                Color vCol = ResolveProbeStatusColor(row);
                string vLabel = ResolveProbeStatusLabel(row);
                var vCell = Cell(colX[3], colW[3], rowY, rowH, dpi);
                float vw = Math.Min(vCell.Width, MeasureNoWrapWidth(g, vLabel, pillBold) + DarkPalette.Sf(14f, dpi));
                float vh = DarkPalette.Sf(20f, dpi);
                var vRect = new RectangleF(vCell.X, vCell.Y + (vCell.Height - vh) * 0.5f, vw, vh);
                PaintStatusBadge(g, vRect, vLabel, vCol, pillBold, dpi, background: rowBg);

                // 列 4：得分
                string scoreStr = row.Succeeded ? $"{row.PassedChecks}/{row.TotalChecks}" : "--";
                Color scoreCol = !row.Succeeded
                    ? DarkPalette.DangerRed
                    : IsAlertWithUnreportedReasoning(row)
                        ? vCol
                        : IsInsufficientOnlyProbe(row)
                            ? DarkPalette.PillActiveText
                            : (row.PassedChecks == row.TotalChecks ? DarkPalette.CacheHigh : vCol);
                using (var scb = new SolidBrush(DarkPalette.ReadableText(scoreCol, rowBg)))
                {
                    g.DrawString(scoreStr, uiBold, scb, Cell(colX[4], colW[4], rowY, rowH, dpi), sfR);
                }

                // 列 5：推理用量（严格区分 未报告 vs 明确报告 0 vs 正常数值）
                var tCell = Cell(colX[5], colW[5], rowY, rowH, dpi);
                if (!row.Succeeded)
                {
                    using var tb = new SolidBrush(DarkPalette.TextMuted);
                    g.DrawString("--", uiReg, tb, tCell, sfR);
                }
                else if (IsReasoningUnreported(row))
                {
                    using var tb = new SolidBrush(DarkPalette.TextMuted);
                    g.DrawString("未报告", uiReg, tb, tCell, sfR);
                }
                else if (IsExplicitZeroReasoning(row))
                {
                    using var zb = new SolidBrush(DarkPalette.ReadableText(DarkPalette.DangerRed, rowBg));
                    g.DrawString("0 (明确报告)", uiBold, zb, tCell, sfR);
                }
                else
                {
                    double share = row.OutputTokens > 0 ? Math.Clamp((double)row.ReasoningTokens / row.OutputTokens, 0.0, 1.0) : 0.0;
                    string pct = share is > 0 and < .005 or >= .995 and < 1
                        ? OverviewFormatHelper.FormatShare(share) : $"{share * 100:0}%";
                    string thinkText = row.OutputTokens > 0 ? $"{row.ReasoningTokens} ({pct})" : $"{row.ReasoningTokens}";
                    float textW = MeasureNoWrapWidth(g, thinkText, uiBold) + DarkPalette.Sf(4f, dpi);
                    using (var thb = new SolidBrush(DarkPalette.ReadableText(DarkPalette.AccentThink, rowBg)))
                    {
                        g.DrawString(thinkText, uiBold, thb, new RectangleF(tCell.Right - textW, tCell.Y, textW, tCell.Height), sfR);
                    }

                    float barAvail = tCell.Width - textW - DarkPalette.Sf(8f, dpi);
                    if (barAvail >= DarkPalette.Sf(26f, dpi))
                    {
                        float bw = Math.Min(DarkPalette.Sf(50f, dpi), barAvail);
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

                // 列 7：耗时
                using (var db = new SolidBrush(DarkPalette.TextSecondary))
                {
                    g.DrawString(FormatElapsedSeconds(row.ElapsedMs), uiReg, db, Cell(colX[7], colW[7], rowY, rowH, dpi), sfR);
                }

                // 列 8：行内复测按钮 / 「检测中」状态（受 CLI 与并发状态严格门控）
                var opCell = Cell(colX[8], colW[8], rowY, rowH, dpi);
                float btnH = DarkPalette.Sf(24f, dpi);
                RectangleF retestRect;

                if (isThisRowProbing)
                {
                    int dots = ((int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 350) % 3) + 1;
                    string busyTxt = "检测中" + new string('.', dots);
                    float bw = Math.Min(opCell.Width, Math.Max(DarkPalette.Sf(56f, dpi), MeasureNoWrapWidth(g, "检测中...", pillBold) + DarkPalette.Sf(12f, dpi)));
                    retestRect = new RectangleF(opCell.Right - bw, opCell.Y + (opCell.Height - btnH) * 0.5f, bw, btnH);
                    PaintStatusBadge(g, retestRect, busyTxt, DarkPalette.CyanAccent, pillBold, dpi, pillRadius: false);
                }
                else
                {
                    bool disabled = !_cliAvailable || _state.IsAnyProbing;
                    bool rtHover = !disabled && _hoveredBtn == $"retest:{rIdx}";
                    const string rtLabel = "复测";
                    float bw = Math.Min(opCell.Width, Math.Max(DarkPalette.Sf(48f, dpi), MeasureNoWrapWidth(g, rtLabel, pillBold) + DarkPalette.Sf(18f, dpi)));
                    retestRect = new RectangleF(opCell.Right - bw, opCell.Y + (opCell.Height - btnH) * 0.5f, bw, btnH);
                    PaintSoftPillButton(
                        g,
                        retestRect,
                        rtLabel,
                        pillBold,
                        active: false,
                        hovered: rtHover,
                        accent: DarkPalette.PillActiveText,
                        dpi,
                        disabled: disabled);
                }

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
            bool clickable = false;

            if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location))
            {
                btn = "clear";
                tip = "清空近期所有主动体检对比记录（不影响已锁定的个人基线）";
                clickable = true;
            }
            else
            {
                foreach (var (key, _, rect) in _filterSegments)
                {
                    if (rect.Contains(e.Location))
                    {
                        btn = key;
                        tip = key == "all" ? "显示所有模型的实测记录以便横向对比" : "仅筛选当前选中模型的历史实测记录";
                        clickable = true;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(btn))
            {
                for (int i = 0; i < _rowHits.Count; i++)
                {
                    var item = _rowHits[i];
                    if (item.RetestRect.Contains(e.Location))
                    {
                        rowIdx = i;
                        btn = $"retest:{i}";
                        bool isThisRowProbing = IsMatchingProbingTarget(_state, item.Row.RequestedModel, item.Row.ConfiguredEffort);
                        if (isThisRowProbing)
                        {
                            tip = $"正在复测 {item.Row.RequestedModel} ({item.Row.ConfiguredEffort})...";
                            clickable = false;
                        }
                        else if (!_cliAvailable)
                        {
                            tip = "未检测到 Codex CLI，暂不可复测（可点击该行查看历史详情）";
                            clickable = false;
                        }
                        else if (_state.IsAnyProbing)
                        {
                            tip = $"已有检测任务 ({_state.ProbingModelName} · {_state.ProbingEffort}) 运行中，请稍候";
                            clickable = false;
                        }
                        else
                        {
                            CodexCatalogModel? cat = FindAuthoritativeCatalogModel(_state, item.Row.RequestedModel);
                            bool unsupportedEffort = cat is { SupportedReasoningLevels.Count: > 0 }
                                && !cat.SupportedReasoningLevels.Any(l =>
                                    string.Equals(l.Trim(), item.Row.ConfiguredEffort?.Trim(), StringComparison.OrdinalIgnoreCase));
                            tip = unsupportedEffort
                                ? $"原档位 {item.Row.ConfiguredEffort} 不在当前模型支持列表中，点击将选中该模型并提示手动选择新档位（不会自动联网探测）"
                                : $"复测该配置：{item.Row.RequestedModel} ({item.Row.ConfiguredEffort})（会联网并可能消耗额度）";
                            clickable = true;
                        }
                        break;
                    }

                    if (item.RowRect.Contains(e.Location))
                    {
                        rowIdx = i;
                        clickable = true;
                        tip = !item.Row.Succeeded
                            ? $"执行失败：{item.Row.ErrorMessage ?? "未知错误"}\n点击在上方查看失败详情"
                            : IsAlertWithUnreportedReasoning(item.Row)
                                ? $"{item.Row.Headline}\n3/3 通过，但未报告推理用量（窗口/路由已检出异常）\n点击在上方回放该次实测详情"
                                : IsInsufficientOnlyProbe(item.Row)
                                    ? "3/3 通过，未报告推理用量\n点击在上方回放该次实测详情"
                                    : "点击在上方回放该次实测的 3 题判分与完整明细";
                        break;
                    }
                }
            }

            if (btn != _hoveredBtn || rowIdx != _hoveredRow || tip != _lastTip)
            {
                _hoveredBtn = btn;
                _hoveredRow = rowIdx;
                _lastTip = tip;
                Cursor = clickable ? Cursors.Hand : Cursors.Default;
                _toolTip.SetToolTip(this, tip);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredRow != -1 || !string.IsNullOrEmpty(_hoveredBtn) || !string.IsNullOrEmpty(_lastTip))
            {
                _hoveredRow = -1;
                _hoveredBtn = string.Empty;
                _lastTip = string.Empty;
                Cursor = Cursors.Default;
                _toolTip.SetToolTip(this, string.Empty);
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
                    if (_cliAvailable && !_state.IsAnyProbing)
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
