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
/// 页签 3：项目与活跃 Agent 会话。
/// 上半区展示跨工具自动合并的项目消耗卡片（支持点击联动筛选下方会话），
/// 中部在选中项目后展开可收起的项目每日趋势可视化区（按起止日期补零、支持四维指标与四来源堆叠），
/// 下半区展示近期会话列表及真实单轮上下文窗口占用（区分实测/估算窗口）与膨胀预警。
/// </summary>
public sealed class ProjectsPageView : Panel
{
    private readonly ProjectsGridSection _projectsSection;
    private readonly ProjectTrendCard _trendCard;
    private readonly SessionsListCard _sessionsCard;
    private readonly ProjectsSlimScrollBar _scrollBar;
    private readonly FloatingToastPopup _toastPopup;

    private TokenSnapshot? _snapshot;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private string? _rangeDisplayLabel;
    private DateOnly? _rangeFrom;
    private DateOnly? _rangeTo;
    private Func<string, IReadOnlyList<ProjectDay>>? _projectTrendLoader;

    private string? _selectedWorkspaceKey; // null 表示未选中，空串表示未归属会话
    private bool _selectedIsUnattributed;
    private ProjectSummary? _selectedProject;
    private bool _showTrendCard;
    private bool _trendExpanded = true;
    private bool _showAllProjects;
    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;

    public event Action? ExpandRangeRequested;
    public event Action? OpenDataSourcesRequested;

    public ProjectsPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _projectsSection = new ProjectsGridSection(sharedToolTip);
        _projectsSection.ProjectClicked += OnProjectCardClicked;
        _projectsSection.WorkspaceCopyRequested += CopyWorkspacePath;
        _projectsSection.ExpandToggleClicked += () =>
        {
            _showAllProjects = !_showAllProjects;
            _projectsSection.SetShowAll(_showAllProjects);
            LayoutSections();
        };
        _projectsSection.ExpandRangeRequested += () => ExpandRangeRequested?.Invoke();
        _projectsSection.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();

        _trendCard = new ProjectTrendCard(sharedToolTip) { Visible = false };
        _trendCard.CollapseToggleClicked += () =>
        {
            _trendExpanded = !_trendExpanded;
            _trendCard.SetExpanded(_trendExpanded);
            LayoutSections();
        };
        _trendCard.ClearSelectionClicked += ClearProjectFilter;
        _trendCard.WorkspaceCopyRequested += CopyWorkspacePath;

        _sessionsCard = new SessionsListCard(sharedToolTip);
        _sessionsCard.ClearFilterClicked += ClearProjectFilter;
        _sessionsCard.WorkspaceCopyRequested += CopyWorkspacePath;
        _sessionsCard.ExpandToggleClicked += () => LayoutSections();
        _sessionsCard.ExpandRangeRequested += () => ExpandRangeRequested?.Invoke();
        _sessionsCard.OpenDataSourcesRequested += () => OpenDataSourcesRequested?.Invoke();

        _scrollBar = new ProjectsSlimScrollBar { Visible = false };
        _scrollBar.ScrollChanged += SetScrollOffset;
        _toastPopup = new FloatingToastPopup();

        Controls.AddRange([_scrollBar, _projectsSection, _trendCard, _sessionsCard]);
    }

    public void HideToast()
    {
        _toastPopup.HideImmediate();
    }

    private void CopyWorkspacePath(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            _toastPopup.Show(this, "该条目未关联本地工作区目录", isWarning: true);
            return;
        }

        try
        {
            Clipboard.SetText(workspacePath);
            _toastPopup.Show(this, $"已复制工作区路径：{CollectorIndexCache.ExtractProjectName(workspacePath)}", isWarning: false);
        }
        catch
        {
            _toastPopup.Show(this, "剪贴板暂时被占用，请重试", isWarning: true);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toastPopup.HideImmediate();
        }
        else
        {
            LayoutSections();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toastPopup.Dispose();
        }

        base.Dispose(disposing);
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
        string? rangeDisplayLabel = null,
        DateOnly? rangeFrom = null,
        DateOnly? rangeTo = null,
        Func<string, IReadOnlyList<ProjectDay>>? projectTrendLoader = null)
    {
        _snapshot = snapshot;
        _unitMode = unitMode;
        _rangeDisplayLabel = rangeDisplayLabel;
        _rangeFrom = rangeFrom;
        _rangeTo = rangeTo;
        if (projectTrendLoader is not null)
        {
            _projectTrendLoader = projectTrendLoader;
        }

        string resolvedRangeLabel = ResolveRangeLabel(snapshot, rangeDisplayLabel, rangeFrom, rangeTo);
        bool allSourcesUnavailable = AreAllSourcesUnavailable(snapshot);

        // 若当前选中的工作区在新快照中已不存在，则自动清空筛选
        _selectedProject = null;
        if (_selectedWorkspaceKey is not null)
        {
            var projs = snapshot?.Analytics?.ProjectList;
            if (projs is not null)
            {
                for (int i = 0; i < projs.Count; i++)
                {
                    if (MatchesProjectKey(projs[i], _selectedWorkspaceKey, _selectedIsUnattributed))
                    {
                        _selectedProject = projs[i];
                        break;
                    }
                }
            }

            if (_selectedProject is null)
            {
                _selectedWorkspaceKey = null;
                _selectedIsUnattributed = false;
            }
        }

        string? filterBadgeLabel = BuildSelectedProjectBadgeLabel(_selectedProject, snapshot?.Analytics?.ProjectList);

        _layoutSuspended = true;
        try
        {
            _projectsSection.UpdateData(
                snapshot,
                unitMode,
                _selectedWorkspaceKey,
                _selectedIsUnattributed,
                _showAllProjects,
                resolvedRangeLabel,
                allSourcesUnavailable);

            RefreshTrendCard(resolvedRangeLabel);

            _sessionsCard.UpdateData(
                snapshot,
                unitMode,
                _selectedWorkspaceKey,
                _selectedIsUnattributed,
                filterBadgeLabel,
                resolvedRangeLabel,
                allSourcesUnavailable,
                _selectedProject?.SessionCount ?? 0);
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
        _projectsSection.Invalidate();
        _trendCard.ApplyTheme();
        _sessionsCard.Invalidate();
        _scrollBar.Invalidate();
        _toastPopup.RefreshTheme();
        Invalidate(true);
    }

    public void ScrollToTop() => SetScrollOffset(0);

    internal bool SelectProjectForCapture(string workspacePath)
    {
        var projs = _snapshot?.Analytics?.ProjectList;
        if (projs is null || string.IsNullOrWhiteSpace(workspacePath))
        {
            return false;
        }

        string normalized = CollectorIndexCache.NormalizeWorkspacePath(workspacePath);
        for (int i = 0; i < projs.Count; i++)
        {
            ProjectSummary p = projs[i];
            if (!p.IsUnattributed && string.Equals(
                CollectorIndexCache.NormalizeWorkspacePath(p.WorkspacePath),
                normalized,
                StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(_selectedWorkspaceKey, p.WorkspacePath, StringComparison.OrdinalIgnoreCase) || _selectedIsUnattributed)
                {
                    OnProjectCardClicked(p);
                }
                else
                {
                    _trendExpanded = true;
                    _trendCard.SetExpanded(true);
                    LayoutSections();
                }

                return true;
            }
        }

        return false;
    }

    internal void ScrollToTrendCard()
    {
        LayoutSections();
        if (!_showTrendCard)
        {
            ScrollToTop();
            return;
        }

        int dpi = DeviceDpi;
        int target = Math.Max(0, _projectsSection.Height + DarkPalette.S(8f, dpi));
        SetScrollOffset(target);
    }

    public void ScrollToSessionsTop()
    {
        LayoutSections();
        int dpi = DeviceDpi;
        int gap = DarkPalette.S(16f, dpi);
        int trendBlock = _showTrendCard ? _trendCard.Height + gap : 0;
        int target = Math.Max(0, _projectsSection.Height + gap + trendBlock - DarkPalette.S(6f, dpi));
        SetScrollOffset(target);
    }

    public void ScrollToFirstBloatedSession()
    {
        LayoutSections();
        int idx = _sessionsCard.FindFirstBloatedIndex();
        if (idx < 0)
        {
            ScrollToSessionsTop();
            return;
        }

        int dpi = DeviceDpi;
        int gap = DarkPalette.S(16f, dpi);
        int trendBlock = _showTrendCard ? _trendCard.Height + gap : 0;
        int sessionsTop = _projectsSection.Height + gap + trendBlock;
        int target = Math.Max(0, sessionsTop + _sessionsCard.RowScrollTop(idx, ClientSize.Height));
        SetScrollOffset(target);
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

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutSections();
    }

    private void OnProjectCardClicked(ProjectSummary project)
    {
        bool isUnattr = project.IsUnattributed || string.IsNullOrWhiteSpace(project.WorkspacePath);
        string key = isUnattr ? string.Empty : project.WorkspacePath;

        if (_selectedWorkspaceKey is not null
            && _selectedIsUnattributed == isUnattr
            && string.Equals(_selectedWorkspaceKey, key, StringComparison.OrdinalIgnoreCase))
        {
            ClearProjectFilter();
            return;
        }

        _selectedWorkspaceKey = key;
        _selectedIsUnattributed = isUnattr;
        _selectedProject = project;
        _trendExpanded = true;

        string resolvedRangeLabel = ResolveRangeLabel(_snapshot, _rangeDisplayLabel, _rangeFrom, _rangeTo);
        string? filterBadgeLabel = BuildSelectedProjectBadgeLabel(_selectedProject, _snapshot?.Analytics?.ProjectList);

        _layoutSuspended = true;
        try
        {
            _projectsSection.SetSelection(_selectedWorkspaceKey, _selectedIsUnattributed);
            RefreshTrendCard(resolvedRangeLabel);
            _sessionsCard.UpdateData(
                _snapshot,
                _unitMode,
                _selectedWorkspaceKey,
                _selectedIsUnattributed,
                filterBadgeLabel,
                resolvedRangeLabel,
                AreAllSourcesUnavailable(_snapshot),
                _selectedProject?.SessionCount ?? 0);
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    private void ClearProjectFilter()
    {
        _selectedWorkspaceKey = null;
        _selectedIsUnattributed = false;
        _selectedProject = null;

        string resolvedRangeLabel = ResolveRangeLabel(_snapshot, _rangeDisplayLabel, _rangeFrom, _rangeTo);

        _layoutSuspended = true;
        try
        {
            _projectsSection.SetSelection(null, false);
            _trendCard.ClearData();
            _showTrendCard = false;
            _trendCard.Visible = false;
            _sessionsCard.UpdateData(
                _snapshot,
                _unitMode,
                null,
                false,
                null,
                resolvedRangeLabel,
                AreAllSourcesUnavailable(_snapshot),
                0);
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    private void RefreshTrendCard(string resolvedRangeLabel)
    {
        if (_selectedProject is null)
        {
            _trendCard.ClearData();
            _showTrendCard = false;
            _trendCard.Visible = false;
            return;
        }

        bool isUnattributed = _selectedProject.IsUnattributed || string.IsNullOrWhiteSpace(_selectedProject.WorkspacePath);
        IReadOnlyList<ProjectDay>? loadedDays = null;
        bool loaderAvailable = _projectTrendLoader is not null;
        string? loadError = null;

        if (!isUnattributed && _projectTrendLoader is not null)
        {
            try
            {
                loadedDays = _projectTrendLoader(_selectedProject.WorkspacePath) ?? Array.Empty<ProjectDay>();
            }
            catch (Exception ex)
            {
                loadError = ex.Message;
                loadedDays = Array.Empty<ProjectDay>();
            }
        }

        ResolveDateBounds(_snapshot, _rangeFrom, _rangeTo, loadedDays, out DateOnly from, out DateOnly to);
        string? toolName = _snapshot?.ToolFilter is ToolSource tf ? DarkPalette.GetToolDisplayName(tf) : null;
        string scopeText = toolName is not null ? $"{resolvedRangeLabel} · {toolName}" : resolvedRangeLabel;

        _showTrendCard = true;
        _trendCard.Visible = true;
        _trendCard.UpdateProjectTrend(
            _selectedProject,
            _unitMode,
            scopeText,
            from,
            to,
            loadedDays,
            loaderAvailable,
            loadError,
            _trendExpanded);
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
        int gap = DarkPalette.S(16f, DeviceDpi);
        int y0 = -_scrollOffset;
        int y1 = y0 + _projectsSection.Height + gap;

        if (_showTrendCard)
        {
            int y2 = y1 + _trendCard.Height + gap;
            Span<(Control Child, int Top)> moves =
            [
                (_projectsSection, y0),
                (_trendCard, y1),
                (_sessionsCard, y2)
            ];
            ScrollPerformanceHelper.MoveChildrenAtomically(this, moves);
        }
        else
        {
            Span<(Control Child, int Top)> moves =
            [
                (_projectsSection, y0),
                (_sessionsCard, y1)
            ];
            ScrollPerformanceHelper.MoveChildrenAtomically(this, moves);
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
        int gap = DarkPalette.S(16f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);
        int bottomPad = DarkPalette.S(10f, dpi);

        bool showTrend = _showTrendCard;

        int ComputeTotal(int availW, out int projH, out int trendH, out int sessH)
        {
            projH = _projectsSection.ComputeRequiredHeight(availW, dpi);
            trendH = showTrend ? _trendCard.ComputeRequiredHeight(availW, dpi) : 0;
            sessH = _sessionsCard.ComputeRequiredHeight(availW, dpi);
            return projH + gap + (showTrend ? trendH + gap : 0) + sessH + bottomPad;
        }

        int contentW = Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi));
        int totalH = ComputeTotal(contentW, out int projHeight, out int trendHeight, out int sessHeight);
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
        _projectsSection.Bounds = new Rectangle(inset, y, contentW, projHeight);
        y += projHeight + gap;

        if (showTrend)
        {
            _trendCard.Bounds = new Rectangle(inset, y, contentW, trendHeight);
            y += trendHeight + gap;
        }

        _sessionsCard.Bounds = new Rectangle(inset, y, contentW, sessHeight);
    }

    private static bool MatchesProjectKey(ProjectSummary p, string key, bool isUnattributed)
    {
        bool pUnattr = p.IsUnattributed || string.IsNullOrWhiteSpace(p.WorkspacePath);
        if (isUnattributed)
        {
            return pUnattr;
        }

        return !pUnattr && string.Equals(p.WorkspacePath, key, StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreAllSourcesUnavailable(TokenSnapshot? snap)
    {
        if (snap is null || snap.Diagnostics.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < snap.Diagnostics.Count; i++)
        {
            if (snap.Diagnostics[i].Available)
            {
                return false;
            }
        }

        return true;
    }

    private static string ResolveRangeLabel(
        TokenSnapshot? snap,
        string? rangeDisplayLabel,
        DateOnly? rangeFrom,
        DateOnly? rangeTo)
    {
        if (!string.IsNullOrWhiteSpace(rangeDisplayLabel))
        {
            return rangeDisplayLabel.Trim();
        }

        DateOnly? from = rangeFrom ?? snap?.From;
        DateOnly? to = rangeTo ?? snap?.To;

        if (snap?.Range == TimeRangePreset.Custom || (snap is null && (from.HasValue || to.HasValue)))
        {
            if (from.HasValue && to.HasValue)
            {
                DateOnly s = from.Value <= to.Value ? from.Value : to.Value;
                DateOnly e = from.Value <= to.Value ? to.Value : from.Value;
                return s == e
                    ? s.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : $"{s:yyyy-MM-dd} 至 {e:yyyy-MM-dd}";
            }

            if (from.HasValue) return from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (to.HasValue) return to.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return "自定义范围";
        }

        return snap?.Range switch
        {
            TimeRangePreset.Today => "今日",
            TimeRangePreset.Last7Days => "近 7 天",
            TimeRangePreset.Last30Days => "近 30 天",
            TimeRangePreset.AllTime => "全部时间",
            _ => "当前范围"
        };
    }

    private static void ResolveDateBounds(
        TokenSnapshot? snap,
        DateOnly? rangeFrom,
        DateOnly? rangeTo,
        IReadOnlyList<ProjectDay>? projectDays,
        out DateOnly from,
        out DateOnly to)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
        DateOnly? explicitFrom = rangeFrom ?? snap?.From;
        DateOnly? explicitTo = rangeTo ?? snap?.To;

        if (explicitFrom.HasValue && explicitTo.HasValue)
        {
            from = explicitFrom.Value <= explicitTo.Value ? explicitFrom.Value : explicitTo.Value;
            to = explicitFrom.Value <= explicitTo.Value ? explicitTo.Value : explicitFrom.Value;
            return;
        }

        if (snap?.Range == TimeRangePreset.Today)
        {
            from = today;
            to = today;
            return;
        }

        if (snap?.Range == TimeRangePreset.Last7Days)
        {
            from = today.AddDays(-6);
            to = today;
            return;
        }

        if (snap?.Range == TimeRangePreset.Last30Days)
        {
            from = today.AddDays(-29);
            to = today;
            return;
        }

        // AllTime 或仅单端日期：依据已返回的项目日桶与快照全区间日桶确定真实起止日
        DateOnly? minDate = explicitFrom;
        DateOnly? maxDate = explicitTo;

        if (projectDays is { Count: > 0 })
        {
            for (int i = 0; i < projectDays.Count; i++)
            {
                if (TryDateFromYmd(projectDays[i].Usage.DateYmd, out DateOnly d))
                {
                    if (!minDate.HasValue || d < minDate.Value) minDate = d;
                    if (!maxDate.HasValue || d > maxDate.Value) maxDate = d;
                }
            }
        }

        var series = snap?.Analytics?.RangeDailySeries;
        if (series is { Count: > 0 })
        {
            if (TryDateFromYmd(series[0].DateYmd, out DateOnly firstS) && (!minDate.HasValue || firstS < minDate.Value))
            {
                minDate = firstS;
            }

            if (TryDateFromYmd(series[^1].DateYmd, out DateOnly lastS) && (!maxDate.HasValue || lastS > maxDate.Value))
            {
                maxDate = lastS;
            }
        }

        to = maxDate ?? today;
        if (to < today && snap?.Range == TimeRangePreset.AllTime)
        {
            to = today;
        }

        from = minDate ?? to.AddDays(-29);
        if (from > to)
        {
            (from, to) = (to, from);
        }
    }

    private static bool TryDateFromYmd(int ymd, out DateOnly date)
    {
        int y = ymd / 10000;
        int m = (ymd / 100) % 100;
        int d = ymd % 100;
        if (y >= 2000 && y <= 2100 && m >= 1 && m <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m))
        {
            date = new DateOnly(y, m, d);
            return true;
        }

        date = default;
        return false;
    }

    private static string? BuildSelectedProjectBadgeLabel(ProjectSummary? selected, IReadOnlyList<ProjectSummary>? all)
    {
        if (selected is null)
        {
            return null;
        }

        if (selected.IsUnattributed || string.IsNullOrWhiteSpace(selected.WorkspacePath))
        {
            return selected.ProjectName;
        }

        bool duplicateName = false;
        if (all is not null)
        {
            int count = 0;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].ProjectName, selected.ProjectName, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                    if (count >= 2)
                    {
                        duplicateName = true;
                        break;
                    }
                }
            }
        }

        if (!duplicateName)
        {
            return selected.ProjectName;
        }

        return ProjectHeading(selected);
    }

    private static string ProjectHeading(ProjectSummary project)
    {
        string[] parts = (project.WorkspacePath ?? string.Empty).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? $"{parts[^2]} / {project.ProjectName}" : project.ProjectName;
    }

    private static string FormatDistinctCompactPath(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return "未关联工作区";
        }

        string trimmed = workspacePath.TrimEnd('\\', '/');
        string[] parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 3)
        {
            return trimmed;
        }

        // 保留根盘符 + 上两级父目录，确保同名不同目录项目一眼区分
        return $"{parts[0]}\\...\\{parts[^2]}\\{parts[^1]}";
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

    private static string FormatUsdDetailed(double usd) => OverviewFormatHelper.FormatPreciseUsd(usd);

    private static string FormatAxisUsd(double usd)
    {
        if (usd <= 0.0) return "$0";
        if (usd < 0.01) return "$" + usd.ToString("0.000", CultureInfo.InvariantCulture);
        if (usd < 10.0) return "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
        if (usd < 100.0) return "$" + usd.ToString("0.#", CultureInfo.InvariantCulture);
        return "$" + usd.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static bool ContainsNonAscii(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7F)
            {
                return true;
            }
        }

        return false;
    }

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

    private static void PaintActionPill(
        Graphics g,
        RectangleF rect,
        string text,
        Font font,
        bool isPrimary,
        bool isHovered,
        int dpi)
    {
        float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
        Color bgCol = isPrimary
            ? (isHovered ? DarkPalette.SurfacePressed : DarkPalette.PillActiveBg)
            : (isHovered ? DarkPalette.SubtleHover : DarkPalette.SubtleBg);
        Color bdCol = isPrimary
            ? (isHovered ? DarkPalette.Accent : DarkPalette.PillActiveBorder)
            : (isHovered ? DarkPalette.BorderHover : DarkPalette.Border);
        Color fgCol = isPrimary
            ? DarkPalette.PillActiveText
            : (isHovered ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);

        using var bg = new SolidBrush(bgCol);
        using var pen = new Pen(bdCol, 1f);
        using var txt = new SolidBrush(fgCol);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        DarkPalette.FillRoundedRect(g, bg, rect, r);
        DarkPalette.DrawRoundedRect(g, pen, rect, r);
        g.DrawString(text, font, txt, rect, sf);
    }

    // ==================== 上半区：项目消耗 Bento 网格 ====================

    private sealed class ProjectsGridSection : Control
    {
        private const int DefaultVisibleCount = 8;

        private readonly ThemedToolTip _toolTip;
        private readonly List<(RectangleF Rect, ProjectSummary Project)> _cardHitBoxes = [];
        private readonly HashSet<string> _duplicateProjectNames = new(StringComparer.OrdinalIgnoreCase);
        private RectangleF _toggleBtnRect = RectangleF.Empty;
        private RectangleF _emptyExpandBtnRect = RectangleF.Empty;
        private RectangleF _emptySourcesBtnRect = RectangleF.Empty;

        private TokenSnapshot? _snapshot;
        private IReadOnlyList<ProjectSummary> _projects = Array.Empty<ProjectSummary>();
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string? _selectedWorkspaceKey;
        private bool _selectedIsUnattributed;
        private bool _showAll;
        private string _rangeLabel = "当前范围";
        private bool _allSourcesUnavailable;
        private int _hoveredIndex = -1;
        private bool _hoverToggleBtn;
        private bool _hoverEmptyExpandBtn;
        private bool _hoverEmptySourcesBtn;
        private string _lastToolTipKey = string.Empty;

        public event Action<ProjectSummary>? ProjectClicked;
        public event Action<string>? WorkspaceCopyRequested;
        public event Action? ExpandToggleClicked;
        public event Action? ExpandRangeRequested;
        public event Action? OpenDataSourcesRequested;

        public ProjectsGridSection(ThemedToolTip sharedToolTip)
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

        public void UpdateData(
            TokenSnapshot? snap,
            TokenUnitMode unitMode,
            string? selectedWorkspaceKey,
            bool selectedIsUnattributed,
            bool showAll,
            string rangeLabel,
            bool allSourcesUnavailable)
        {
            _snapshot = snap;
            _projects = snap?.Analytics?.ProjectList ?? Array.Empty<ProjectSummary>();
            _unitMode = unitMode;
            _selectedWorkspaceKey = selectedWorkspaceKey;
            _selectedIsUnattributed = selectedIsUnattributed;
            _showAll = showAll;
            _rangeLabel = rangeLabel;
            _allSourcesUnavailable = allSourcesUnavailable;
            _hoveredIndex = -1;

            _duplicateProjectNames.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _projects.Count; i++)
            {
                string name = _projects[i].ProjectName;
                if (!seen.Add(name))
                {
                    _duplicateProjectNames.Add(name);
                }
            }

            Invalidate();
        }

        public void SetSelection(string? key, bool isUnattributed)
        {
            _selectedWorkspaceKey = key;
            _selectedIsUnattributed = isUnattributed;
            Invalidate();
        }

        public void SetShowAll(bool showAll)
        {
            _showAll = showAll;
            Invalidate();
        }

        public int ComputeRequiredHeight(int availableWidth, int dpi)
        {
            int headerH = DarkPalette.S(30f, dpi);
            int visibleCount = _showAll ? _projects.Count : Math.Min(_projects.Count, DefaultVisibleCount);
            if (visibleCount == 0)
            {
                return headerH + DarkPalette.S(126f, dpi);
            }

            int cols = ResolveColumnCount(availableWidth, dpi);
            int rows = (visibleCount + cols - 1) / cols;
            int cardH = DarkPalette.S(CardHeight(availableWidth, dpi), dpi);
            int gap = DarkPalette.S(12f, dpi);
            int toggleH = _projects.Count > DefaultVisibleCount ? DarkPalette.S(32f, dpi) : 0;

            return headerH + rows * cardH + Math.Max(0, rows - 1) * gap + toggleH;
        }

        private bool UseProjectRow(int width, int dpi) => _projects.Count == 1 && width >= DarkPalette.S(620, dpi);
        private float CardHeight(int width, int dpi) => UseProjectRow(width, dpi) ? 84 : 128;

        private int ResolveColumnCount(int width, int dpi)
        {
            int capacity = width >= DarkPalette.S(960, dpi) ? 4
                : width >= DarkPalette.S(726, dpi) && _projects.Count == 3 ? 3
                : width >= DarkPalette.S(560, dpi) ? 2 : 1;
            return Math.Clamp(_projects.Count, 1, capacity);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hitIdx = -1;
            for (int i = 0; i < _cardHitBoxes.Count; i++)
            {
                if (_cardHitBoxes[i].Rect.Contains(e.Location))
                {
                    hitIdx = i;
                    break;
                }
            }

            bool hitToggle = !_toggleBtnRect.IsEmpty && _toggleBtnRect.Contains(e.Location);
            bool hitExpand = !_emptyExpandBtnRect.IsEmpty && _emptyExpandBtnRect.Contains(e.Location);
            bool hitSources = !_emptySourcesBtnRect.IsEmpty && _emptySourcesBtnRect.Contains(e.Location);
            Cursor = (hitIdx >= 0 || hitToggle || hitExpand || hitSources) ? Cursors.Hand : Cursors.Default;

            if (hitIdx != _hoveredIndex
                || hitToggle != _hoverToggleBtn
                || hitExpand != _hoverEmptyExpandBtn
                || hitSources != _hoverEmptySourcesBtn)
            {
                _hoveredIndex = hitIdx;
                _hoverToggleBtn = hitToggle;
                _hoverEmptyExpandBtn = hitExpand;
                _hoverEmptySourcesBtn = hitSources;
                Invalidate();
            }

            if (hitIdx >= 0)
            {
                var p = _cardHitBoxes[hitIdx].Project;
                string key = (p.IsUnattributed ? "[UNATTR]" : p.WorkspacePath) + "|" + p.TotalTokens + "|" + p.Calls;
                if (!string.Equals(key, _lastToolTipKey, StringComparison.Ordinal))
                {
                    _lastToolTipKey = key;
                    string pathLine = string.IsNullOrEmpty(p.WorkspacePath) ? "未关联本地工作区路径" : p.WorkspacePath;
                    string split = BuildToolSplitTip(p, _unitMode);
                    string actionNote = p.IsUnattributed || string.IsNullOrWhiteSpace(p.WorkspacePath)
                        ? "点击卡片筛选下方未归属会话（无工作区路径，不生成虚拟趋势）"
                        : "点击卡片展开每日趋势并筛选下方会话 · 双击复制工作区路径";
                    string tip =
                        $"{p.ProjectName}\n"
                        + $"完整路径：{pathLine}\n"
                        + $"累计消耗：{p.TotalTokens:N0} tokens（输出 {FormatDisplayTokens(p.OutputTokens, _unitMode)} · {p.Calls:N0} 次调用）\n"
                        + $"缓存命中率：{TokenAggregatorService.FormatPercent(p.CacheHitRate)} · 预估费用 {FormatUsdDetailed(p.EstimatedCostUsd)}\n"
                        + $"{split}\n"
                        + actionNote;
                    _toolTip.SetToolTip(this, tip);
                }
            }
            else if (!string.IsNullOrEmpty(_lastToolTipKey))
            {
                _lastToolTipKey = string.Empty;
                _toolTip.SetToolTip(this, string.Empty);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredIndex != -1 || _hoverToggleBtn || _hoverEmptyExpandBtn || _hoverEmptySourcesBtn)
            {
                _hoveredIndex = -1;
                _hoverToggleBtn = false;
                _hoverEmptyExpandBtn = false;
                _hoverEmptySourcesBtn = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            for (int i = 0; i < _cardHitBoxes.Count; i++)
            {
                if (_cardHitBoxes[i].Rect.Contains(e.Location))
                {
                    WorkspaceCopyRequested?.Invoke(_cardHitBoxes[i].Project.WorkspacePath);
                    return;
                }
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_emptyExpandBtnRect.IsEmpty && _emptyExpandBtnRect.Contains(e.Location))
            {
                ExpandRangeRequested?.Invoke();
                return;
            }

            if (!_emptySourcesBtnRect.IsEmpty && _emptySourcesBtnRect.Contains(e.Location))
            {
                OpenDataSourcesRequested?.Invoke();
                return;
            }

            if (!_toggleBtnRect.IsEmpty && _toggleBtnRect.Contains(e.Location))
            {
                ExpandToggleClicked?.Invoke();
                return;
            }

            for (int i = 0; i < _cardHitBoxes.Count; i++)
            {
                if (_cardHitBoxes[i].Rect.Contains(e.Location))
                {
                    ProjectClicked?.Invoke(_cardHitBoxes[i].Project);
                    return;
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);

            int dpi = DeviceDpi;
            int w = ClientSize.Width;
            int headerH = DarkPalette.S(30f, dpi);

            _cardHitBoxes.Clear();
            _toggleBtnRect = RectangleF.Empty;
            _emptyExpandBtnRect = RectangleF.Empty;
            _emptySourcesBtnRect = RectangleF.Empty;

            // 1. 分区标题行
            using var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfLeft = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var sfRight = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Far,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            string titleText = "项目消耗";
            float titleW = g.MeasureString(titleText, titleFont, 320, StringFormat.GenericTypographic).Width + DarkPalette.Sf(8f, dpi);
            g.DrawString(titleText, titleFont, titleBrush, new RectangleF(0, 0, titleW, headerH - DarkPalette.Sf(4f, dpi)), sfLeft);

            string hintText = _projects.Count == 0
                ? _rangeLabel
                : $"共 {_projects.Count} 项  ·  {_rangeLabel}  ·  选择项目查看用量和会话";
            g.DrawString(hintText, subFont, mutBrush, new RectangleF(titleW, 0, Math.Max(40f, w - titleW), headerH - DarkPalette.Sf(4f, dpi)), sfRight);

            // 2. 空状态（带引导按钮）
            if (_projects.Count == 0)
            {
                var emptyRect = new RectangleF(0.5f, headerH + 0.5f, w - 1f, DarkPalette.S(118f, dpi));
                DarkPalette.PaintBentoCard(g, emptyRect, dpi);

                using var msgFont = DarkPalette.CreateUiPixelFont(12.0f, dpi, FontStyle.Bold);
                using var descFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
                using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
                using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

                string headline;
                string detail;
                if (_snapshot is null)
                {
                    headline = "正在等待首次本地日志扫描...";
                    detail = "扫描完成后将自动归因各工作区与项目消耗";
                }
                else if (_allSourcesUnavailable)
                {
                    headline = "未检测到可用的本地 AI 日志数据源";
                    detail = "请配置 Antigravity、Codex、dsh 或 Claude Code 的本地数据目录后重新扫描";
                }
                else
                {
                    headline = $"当前范围（{_rangeLabel}）暂无工作区算力记录";
                    detail = "可尝试扩大日期范围，或检查数据源目录配置是否正确";
                }

                g.DrawString(headline, msgFont, secBrush, new RectangleF(emptyRect.X + DarkPalette.Sf(16f, dpi), emptyRect.Y + DarkPalette.Sf(18f, dpi), emptyRect.Width - DarkPalette.Sf(32f, dpi), DarkPalette.Sf(22f, dpi)), sfC);
                g.DrawString(detail, descFont, mutBrush, new RectangleF(emptyRect.X + DarkPalette.Sf(16f, dpi), emptyRect.Y + DarkPalette.Sf(42f, dpi), emptyRect.Width - DarkPalette.Sf(32f, dpi), DarkPalette.Sf(18f, dpi)), sfC);

                if (_snapshot is not null)
                {
                    float btnH = DarkPalette.Sf(28f, dpi);
                    float btnGap = DarkPalette.Sf(10f, dpi);
                    string expandText = "扩大日期范围";
                    string sourcesText = "设置数据源";
                    float expandW = g.MeasureString(expandText, btnFont, 180, StringFormat.GenericTypographic).Width + DarkPalette.Sf(24f, dpi);
                    float sourcesW = g.MeasureString(sourcesText, btnFont, 180, StringFormat.GenericTypographic).Width + DarkPalette.Sf(24f, dpi);
                    float totalBtnW = expandW + btnGap + sourcesW;
                    float startBtnX = emptyRect.X + (emptyRect.Width - totalBtnW) * 0.5f;
                    float btnY = emptyRect.Bottom - btnH - DarkPalette.Sf(18f, dpi);

                    if (_allSourcesUnavailable)
                    {
                        _emptySourcesBtnRect = new RectangleF(startBtnX, btnY, sourcesW, btnH);
                        _emptyExpandBtnRect = new RectangleF(_emptySourcesBtnRect.Right + btnGap, btnY, expandW, btnH);
                        PaintActionPill(g, _emptySourcesBtnRect, sourcesText, btnFont, isPrimary: true, _hoverEmptySourcesBtn, dpi);
                        PaintActionPill(g, _emptyExpandBtnRect, expandText, btnFont, isPrimary: false, _hoverEmptyExpandBtn, dpi);
                    }
                    else
                    {
                        _emptyExpandBtnRect = new RectangleF(startBtnX, btnY, expandW, btnH);
                        _emptySourcesBtnRect = new RectangleF(_emptyExpandBtnRect.Right + btnGap, btnY, sourcesW, btnH);
                        PaintActionPill(g, _emptyExpandBtnRect, expandText, btnFont, isPrimary: true, _hoverEmptyExpandBtn, dpi);
                        PaintActionPill(g, _emptySourcesBtnRect, sourcesText, btnFont, isPrimary: false, _hoverEmptySourcesBtn, dpi);
                    }
                }

                return;
            }

            // 3. 响应式 Bento 项目卡片网格
            int visibleCount = _showAll ? _projects.Count : Math.Min(_projects.Count, DefaultVisibleCount);
            int cols = ResolveColumnCount(w, dpi);
            float gap = DarkPalette.Sf(12f, dpi);
            float cardW = (w - gap * (cols - 1)) / cols;
            float cardH = DarkPalette.Sf(CardHeight(w, dpi), dpi);
            RectangleF visibleBounds = ScrollPerformanceHelper.GetVisibleLocalBounds(this, e.ClipRectangle);

            for (int i = 0; i < visibleCount; i++)
            {
                int row = i / cols;
                int col = i % cols;
                float cx = col * (cardW + gap);
                float cy = headerH + row * (cardH + gap);
                var rect = new RectangleF(cx, cy, cardW, cardH);

                var proj = _projects[i];
                _cardHitBoxes.Add((rect, proj));

                if (rect.Bottom < visibleBounds.Top || rect.Top > visibleBounds.Bottom)
                {
                    continue;
                }

                bool isSelected = _selectedWorkspaceKey is not null
                    && MatchesProjectKey(proj, _selectedWorkspaceKey, _selectedIsUnattributed);
                bool isHovered = i == _hoveredIndex;
                bool hasDupName = _duplicateProjectNames.Contains(proj.ProjectName);

                PaintProjectCard(g, rect, proj, isHovered, isSelected, hasDupName, dpi);
            }

            // 4. 展开 / 收起全部按钮（仅在项目超过 8 个时出现）
            if (_projects.Count > DefaultVisibleCount)
            {
                int rows = (visibleCount + cols - 1) / cols;
                float btnY = headerH + rows * cardH + Math.Max(0, rows - 1) * gap + DarkPalette.Sf(8f, dpi);
                string btnText = _showAll
                    ? $"收起其余 {_projects.Count - DefaultVisibleCount} 个项目"
                    : $"展开全部 {_projects.Count} 个工作区项目";

                using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
                float tw = g.MeasureString(btnText, btnFont, 320, StringFormat.GenericTypographic).Width;
                float btnW = tw + DarkPalette.Sf(24f, dpi);
                float btnH = DarkPalette.Sf(24f, dpi);
                _toggleBtnRect = new RectangleF((w - btnW) * 0.5f, btnY, btnW, btnH);

                PaintActionPill(g, _toggleBtnRect, btnText, btnFont, isPrimary: false, _hoverToggleBtn, dpi);
            }
        }

        private void PaintProjectCard(
            Graphics g,
            RectangleF rect,
            ProjectSummary proj,
            bool isHovered,
            bool isSelected,
            bool hasDuplicateName,
            int dpi)
        {
            var cardRect = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
            DarkPalette.PaintBentoCard(g, cardRect, dpi, hovered: isHovered || isSelected);

            if (isSelected)
            {
                float r = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
                using var selPen = new Pen(DarkPalette.Accent, DarkPalette.Sf(1.6f, dpi));
                DarkPalette.DrawRoundedRect(g, selPen, cardRect, r);
            }

            float padX = DarkPalette.Sf(14f, dpi);
            float padTop = DarkPalette.Sf(12f, dpi);
            float innerW = Math.Max(40f, rect.Width - padX * 2f);

            if (UseProjectRow(ClientSize.Width, dpi))
            {
                PaintProjectRow(g, rect, proj, isSelected, dpi);
                return;
            }

            // 右上：缓存效率分胶囊
            bool hasIn = proj.TotalInputTokens > 0;
            string effText = hasIn ? $"效率 {proj.EfficiencyScore}%" : "效率 --";
            Color effColor = DarkPalette.GetCacheRateColor(proj.CacheHitRate, hasIn);

            float pillW;
            using (var pillFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
            {
                float textW = g.MeasureString(effText, pillFont, 120, StringFormat.GenericTypographic).Width;
                pillW = textW + DarkPalette.Sf(14f, dpi);
                float pillH = DarkPalette.Sf(19f, dpi);
                var pillRect = new RectangleF(rect.Right - padX - pillW, rect.Y + padTop + DarkPalette.Sf(23, dpi), pillW, pillH);

                using var pBg = new SolidBrush(DarkPalette.WithAlpha(effColor, DarkPalette.Current.IsLight ? 24 : 30));
                using var pBd = new Pen(DarkPalette.WithAlpha(effColor, DarkPalette.Current.IsLight ? 70 : 90), 1f);
                using var pTxt = new SolidBrush(effColor);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

                DarkPalette.FillRoundedRect(g, pBg, pillRect, pillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, pBd, pillRect, pillH * 0.5f);
                g.DrawString(effText, pillFont, pTxt, pillRect, sfC);
            }

            // 左上：主力工具色点 + 项目名
            float dotD = DarkPalette.Sf(7.5f, dpi);
            float titleRowY = rect.Y + padTop;
            float titleRowH = DarkPalette.Sf(19f, dpi);
            Color toolColor = DarkPalette.GetToolColor(proj.DominantTool);
            using (var dotBrush = new SolidBrush(toolColor))
            {
                g.FillEllipse(dotBrush, rect.X + padX, titleRowY + (titleRowH - dotD) * 0.5f, dotD, dotD);
            }

            float nameX = rect.X + padX + dotD + DarkPalette.Sf(7f, dpi);
            float nameMaxW = Math.Max(30f, rect.Right - padX - DarkPalette.Sf(8f, dpi) - nameX);
            using (var nameFont = DarkPalette.CreateUiPixelFont(12.6f, dpi, FontStyle.Bold))
            using (var nameBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfName = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.DrawString(hasDuplicateName ? ProjectHeading(proj) : proj.ProjectName, nameFont, nameBrush, new RectangleF(nameX, titleRowY, nameMaxW, titleRowH), sfName);
            }

            // 第二行：完整/可区分工作区路径（同名项目优先强化区分父目录并高亮）
            float pathY = titleRowY + titleRowH + DarkPalette.Sf(4f, dpi);
            float pathH = DarkPalette.Sf(16f, dpi);
            string displayPath;
            if (proj.IsUnattributed || string.IsNullOrWhiteSpace(proj.WorkspacePath))
            {
                displayPath = "未关联工作区 · 不含路径趋势";
            }
            else if (hasDuplicateName)
            {
                displayPath = FormatDistinctCompactPath(proj.WorkspacePath);
            }
            else
            {
                displayPath = string.IsNullOrWhiteSpace(proj.DisplayPath) ? proj.WorkspacePath : proj.DisplayPath;
            }

            using (var pathFont = ContainsNonAscii(displayPath)
                ? DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular)
                : DarkPalette.CreateMonoPixelFont(11.5f, dpi, FontStyle.Regular))
            using (var pathBrush = new SolidBrush(hasDuplicateName ? DarkPalette.TextSecondary : DarkPalette.TextMuted))
            using (var sfPath = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisPath,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.DrawString(displayPath, pathFont, pathBrush, new RectangleF(rect.X + padX, pathY, innerW - pillW - DarkPalette.Sf(6, dpi), pathH), sfPath);
            }

            // 细分隔线
            float divY = rect.Bottom - DarkPalette.Sf(54f, dpi);
            using (var divPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(divPen, rect.X + padX, divY, rect.Right - padX, divY);
            }

            // 底部左侧：累计消耗 + 大号数值
            float footTop = divY + DarkPalette.Sf(6f, dpi);
            using (var lblFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular))
            using (var lblBrush = new SolidBrush(isSelected ? DarkPalette.Accent : DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                string leftCaption = isSelected ? "已选 · 累计消耗" : "累计消耗";
                g.DrawString(leftCaption, lblFont, lblBrush, new RectangleF(rect.X + padX, footTop, innerW - DarkPalette.Sf(88f, dpi), DarkPalette.Sf(13f, dpi)), sfL);
            }

            string tokText = FormatDisplayTokens(proj.TotalTokens, _unitMode);
            float rightColW = DarkPalette.Sf(86f, dpi);
            float leftValMaxW = Math.Max(40f, innerW - rightColW - DarkPalette.Sf(6f, dpi));
            bool tokHasCjk = ContainsNonAscii(tokText);
            float tokPx = tokHasCjk ? 16.8f : 17.5f;
            using (var probe = tokHasCjk
                ? DarkPalette.CreateUiPixelFont(tokPx, dpi, FontStyle.Bold)
                : DarkPalette.CreateMonoPixelFont(tokPx, dpi, FontStyle.Bold))
            {
                float mw = g.MeasureString(tokText, probe, 260, StringFormat.GenericTypographic).Width;
                if (mw > leftValMaxW)
                {
                    tokPx = Math.Max(12.5f, tokPx * (leftValMaxW / mw));
                }
            }

            using (var tokFont = tokHasCjk
                ? DarkPalette.CreateUiPixelFont(tokPx, dpi, FontStyle.Bold)
                : DarkPalette.CreateMonoPixelFont(tokPx, dpi, FontStyle.Bold))
            using (var tokBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfTok = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(tokText, tokFont, tokBrush, new RectangleF(rect.X + padX, footTop + DarkPalette.Sf(13f, dpi), leftValMaxW + DarkPalette.Sf(4f, dpi), DarkPalette.Sf(22f, dpi)), sfTok);
            }

            // 底部右侧：估算美元（规范 < $0.01）+ 会话数/调用数
            string costText = FormatUsdCompact(proj.EstimatedCostUsd);
            string countText = proj.SessionCount > 0
                ? $"{proj.SessionCount} 个会话"
                : $"{proj.Calls:N0} 次调用";
            using (var costFont = DarkPalette.CreateMonoPixelFont(12f, dpi, FontStyle.Bold))
            using (var cntFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var secBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(costText, costFont, secBrush, new RectangleF(rect.Right - padX - rightColW, footTop + DarkPalette.Sf(2f, dpi), rightColW, DarkPalette.Sf(16f, dpi)), sfR);
                g.DrawString(countText, cntFont, mutBrush, new RectangleF(rect.Right - padX - rightColW, footTop + DarkPalette.Sf(18f, dpi), rightColW, DarkPalette.Sf(15f, dpi)), sfR);
            }

            // 最底部 3px 四工具占比微条
            float barH = DarkPalette.Sf(3.2f, dpi);
            var barRect = new RectangleF(rect.X + padX, rect.Bottom - DarkPalette.Sf(8f, dpi) - barH, innerW, barH);
            FloatingCapsuleForm.DrawSegmentedToolBar(g, barRect, proj.AntigravityTokens, proj.CodexTokens, proj.DshTokens, dpi, proj.ClaudeCodeTokens);
        }

        // 一项工作区只占一行，保留路径、费用、效率与来源。点击和悬停仍使用整张项目卡的命中区。
        private void PaintProjectRow(Graphics g, RectangleF rect, ProjectSummary p, bool selected, int dpi)
        {
            float S(float v) => DarkPalette.Sf(v, dpi);
            float x = rect.Left + S(16);
            float w = rect.Width - S(32);
            float nameWidth = w * .32f;
            using var name = DarkPalette.CreateUiPixelFont(15, dpi, FontStyle.Bold);
            using var label = DarkPalette.CreateUiPixelFont(12, dpi);
            using var metric = DarkPalette.CreateUiPixelFont(17, dpi, FontStyle.Bold);
            using var ink = new SolidBrush(DarkPalette.TextPrimary);
            using var muted = new SolidBrush(DarkPalette.TextSecondary);
            using var tool = new SolidBrush(DarkPalette.GetToolColor(p.DominantTool));
            using var active = new SolidBrush(DarkPalette.PillActiveText);
            using var edge = new Pen(DarkPalette.Border);
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter
            };
            using var pathFormat = new StringFormat(fmt) { Trimming = StringTrimming.EllipsisPath };
            g.FillEllipse(tool, x, rect.Top + S(19), S(8), S(8));
            g.DrawString(p.ProjectName, name, selected ? active : ink,
                new RectangleF(x + S(15), rect.Top + S(11), nameWidth - S(28), S(24)), fmt);
            string path = p.IsUnattributed || string.IsNullOrWhiteSpace(p.WorkspacePath)
                ? "未关联工作区" : p.WorkspacePath;
            g.DrawString(path, label, muted, new RectangleF(x, rect.Top + S(39), nameWidth - S(12), S(20)), pathFormat);
            float start = x + nameWidth;
            float cellW = (w - nameWidth) / 4;
            g.DrawLine(edge, start, rect.Top + S(15), start, rect.Top + S(59));
            void Cell(int i, string title, string content)
            {
                float left = start + i * cellW + S(12);
                g.DrawString(title, label, muted, new RectangleF(left, rect.Top + S(12), cellW - S(12), S(18)), fmt);
                g.DrawString(content, metric, ink, new RectangleF(left, rect.Top + S(34), cellW - S(12), S(26)), fmt);
            }
            Cell(0, "累计消耗", FormatDisplayTokens(p.TotalTokens, _unitMode));
            Cell(1, "预估费用", FormatUsdCompact(p.EstimatedCostUsd));
            Cell(2, p.SessionCount > 0 ? "会话数" : "调用次数", p.SessionCount > 0 ? p.SessionCount.ToString("N0") : p.Calls.ToString("N0"));
            Cell(3, "缓存效率", p.TotalInputTokens > 0 ? $"{p.EfficiencyScore}%" : "—");
            FloatingCapsuleForm.DrawSegmentedToolBar(g, new RectangleF(x, rect.Bottom - S(12), w, S(3)),
                p.AntigravityTokens, p.CodexTokens, p.DshTokens, dpi, p.ClaudeCodeTokens);
        }

        private static string BuildToolSplitTip(ProjectSummary p, TokenUnitMode unitMode)
        {
            var parts = new List<string>(4);
            if (p.AntigravityTokens > 0) parts.Add($"Antigravity {TokenAggregatorService.FormatTokens(p.AntigravityTokens, unitMode)}");
            if (p.CodexTokens > 0) parts.Add($"Codex {TokenAggregatorService.FormatTokens(p.CodexTokens, unitMode)}");
            if (p.DshTokens > 0) parts.Add($"dsh {TokenAggregatorService.FormatTokens(p.DshTokens, unitMode)}");
            if (p.ClaudeCodeTokens > 0) parts.Add($"Claude Code {TokenAggregatorService.FormatTokens(p.ClaudeCodeTokens, unitMode)}");
            return parts.Count > 0 ? "工具分布：" + string.Join(" · ", parts) : "工具分布：--";
        }
    }

    // ==================== 中部新增：可收起的项目每日趋势可视化卡 ====================

    private enum ProjectTrendMetric
    {
        TotalTokens,
        OutputTokens,
        CostUsd,
        SourceStacked
    }

    private sealed class ProjectTrendCard : Control
    {
        private readonly record struct TrendSlot(
            DateOnly StartDate,
            DateOnly EndDate,
            int DaySpan,
            long TotalTokens,
            long OutputTokens,
            long ReasoningTokens,
            long TotalInputTokens,
            long CacheReadTokens,
            long Calls,
            double EstimatedCostUsd,
            double CacheSavedUsd,
            long AntigravityTokens,
            long CodexTokens,
            long DshTokens,
            long ClaudeCodeTokens)
        {
            public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
        }

        private readonly ThemedToolTip _toolTip;
        private readonly SegmentedPillBar<ProjectTrendMetric> _metricBar;

        private ProjectSummary? _project;
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string _scopeLabel = string.Empty;
        private DateOnly _from;
        private DateOnly _to;
        private bool _isUnattributed;
        private bool _loaderAvailable = true;
        private string? _loadError;
        private bool _expanded = true;
        private ProjectTrendMetric _metric = ProjectTrendMetric.TotalTokens;

        private TrendSlot[] _slots = Array.Empty<TrendSlot>();
        private bool SingleDay => _slots.Length == 1 && _slots[0].DaySpan == 1;
        private int _totalCalendarDays;
        private int _activeDaysCount;
        private int _bucketDays = 1;
        private long _sumTokens;
        private long _sumOutput;
        private double _sumCostUsd;
        private long _sumCalls;
        private bool _spansMultipleYears;

        private RectangleF _plotRect;
        private RectangleF _collapseBtnRect = RectangleF.Empty;
        private RectangleF _clearBtnRect = RectangleF.Empty;
        private RectangleF _pathHitRect = RectangleF.Empty;
        private int _hoveredSlot = -1;
        private bool _hoverCollapseBtn;
        private bool _hoverClearBtn;
        private bool _hoverPath;
        private bool _cardHovered;

        public event Action? CollapseToggleClicked;
        public event Action? ClearSelectionClicked;
        public event Action<string>? WorkspaceCopyRequested;

        public ProjectTrendCard(ThemedToolTip sharedToolTip)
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

            _metricBar = new SegmentedPillBar<ProjectTrendMetric>(
                [
                    new SegmentItem<ProjectTrendMetric>(ProjectTrendMetric.TotalTokens, "总 Token", "总量"),
                    new SegmentItem<ProjectTrendMetric>(ProjectTrendMetric.OutputTokens, "输出", "输出"),
                    new SegmentItem<ProjectTrendMetric>(ProjectTrendMetric.CostUsd, "预估费用", "费用"),
                    new SegmentItem<ProjectTrendMetric>(ProjectTrendMetric.SourceStacked, "来源堆叠", "来源")
                ],
                _metric,
                sharedToolTip)
            {
                OnCardSurface = true,
                FontLogicalPx = 12f,
                HorizontalItemPadPx = 8.0f
            };
            _metricBar.SelectionChanged += m =>
            {
                _metric = m;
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

        public void ClearData()
        {
            _project = null;
            _slots = Array.Empty<TrendSlot>();
            _hoveredSlot = -1;
            _toolTip.HideDynamic(this);
            Invalidate();
        }

        public void SetExpanded(bool expanded)
        {
            _expanded = expanded;
            _hoveredSlot = -1;
            _toolTip.HideDynamic(this);
            LayoutInnerControls();
            Invalidate();
        }

        public void ApplyTheme()
        {
            LayoutInnerControls();
            Invalidate(true);
        }

        public void UpdateProjectTrend(
            ProjectSummary project,
            TokenUnitMode unitMode,
            string scopeLabel,
            DateOnly from,
            DateOnly to,
            IReadOnlyList<ProjectDay>? projectDays,
            bool loaderAvailable,
            string? loadError,
            bool expanded)
        {
            _project = project;
            _unitMode = unitMode;
            _scopeLabel = scopeLabel;
            _from = from <= to ? from : to;
            _to = from <= to ? to : from;
            _isUnattributed = project.IsUnattributed || string.IsNullOrWhiteSpace(project.WorkspacePath);
            _loaderAvailable = loaderAvailable;
            _loadError = loadError;
            _expanded = expanded;
            _hoveredSlot = -1;

            BuildZeroFilledSlots(projectDays);
            LayoutInnerControls();
            Invalidate();
        }

        public int ComputeRequiredHeight(int availableWidth, int dpi)
        {
            if (!_expanded)
            {
                return DarkPalette.S(58f, dpi);
            }

            if (_isUnattributed || !_loaderAvailable || !string.IsNullOrWhiteSpace(_loadError))
            {
                return DarkPalette.S(142f, dpi);
            }

            bool narrow = availableWidth < DarkPalette.S(760f, dpi);
            if (SingleDay) return DarkPalette.S(availableWidth < DarkPalette.S(620, dpi) ? 148 : 118, dpi);
            return DarkPalette.S(narrow ? 336f : 316f, dpi);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutInnerControls();
        }

        private void LayoutInnerControls()
        {
            bool showMetricBar = _expanded && !_isUnattributed && _loaderAvailable && string.IsNullOrWhiteSpace(_loadError);
            _metricBar.Visible = showMetricBar;
            if (!showMetricBar || Width <= 80)
            {
                return;
            }

            int dpi = DeviceDpi;
            int padX = DarkPalette.S(18f, dpi);
            bool narrow = Width < DarkPalette.S(SingleDay ? 620f : 760f, dpi);
            _metricBar.Density = Width < DarkPalette.S(620f, dpi) ? PillDisplayDensity.Short : PillDisplayDensity.Full;

            int barH = DarkPalette.S(25f, dpi);
            Size sz = _metricBar.GetPreferredBarSize(barH);
            int barY = DarkPalette.S(SingleDay && !narrow ? 73f : narrow ? 66f : 56f, dpi);
            int barX = narrow ? padX : Math.Max(padX, Width - padX - sz.Width);
            _metricBar.Bounds = new Rectangle(barX, barY, Math.Min(sz.Width, Math.Max(120, Width - padX * 2)), barH);
        }

        private void BuildZeroFilledSlots(IReadOnlyList<ProjectDay>? projectDays)
        {
            _slots = Array.Empty<TrendSlot>();
            _totalCalendarDays = 0;
            _activeDaysCount = 0;
            _bucketDays = 1;
            _sumTokens = 0;
            _sumOutput = 0;
            _sumCostUsd = 0.0;
            _sumCalls = 0;
            _spansMultipleYears = _from.Year != _to.Year;

            if (_isUnattributed || !_loaderAvailable || !string.IsNullOrWhiteSpace(_loadError))
            {
                return;
            }

            // 按 DateYmd 聚合所有匹配当前工作区的传入记录（防止未过滤数据源串项目或重复日期漏算）
            string expectedPath = _project is not null
                ? CollectorIndexCache.NormalizeWorkspacePath(_project.WorkspacePath)
                : string.Empty;
            var byYmd = new Dictionary<int, DailyAcc>();
            if (projectDays is { Count: > 0 })
            {
                for (int i = 0; i < projectDays.Count; i++)
                {
                    string itemPath = CollectorIndexCache.NormalizeWorkspacePath(projectDays[i].WorkspacePath);
                    if (!string.IsNullOrEmpty(expectedPath)
                        && !string.IsNullOrEmpty(itemPath)
                        && !string.Equals(expectedPath, itemPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var u = projectDays[i].Usage;
                    if (!byYmd.TryGetValue(u.DateYmd, out var acc))
                    {
                        acc = new DailyAcc();
                        byYmd[u.DateYmd] = acc;
                    }

                    acc.TotalTokens += u.TotalTokens;
                    acc.OutputTokens += u.OutputTokens;
                    acc.ReasoningTokens += u.ReasoningTokens;
                    acc.TotalInputTokens += u.TotalInputTokens;
                    acc.CacheReadTokens += u.CacheReadTokens;
                    acc.Calls += u.Calls;
                    acc.EstimatedCostUsd += u.EstimatedCostUsd;
                    acc.CacheSavedUsd += u.CacheSavedUsd;
                    acc.AntigravityTokens += u.AntigravityTokens;
                    acc.CodexTokens += u.CodexTokens;
                    acc.DshTokens += u.DshTokens;
                    acc.ClaudeCodeTokens += u.ClaudeCodeTokens;
                }
            }

            // 汇总指标始终基于完整 [_from, _to] 范围内的全部真实记录，超长区间直接按周/月分桶聚合，绝不截断早期日期与总量
            int totalDays = Math.Max(1, _to.DayNumber - _from.DayNumber + 1);
            _totalCalendarDays = totalDays;
            _spansMultipleYears = _from.Year != _to.Year;

            int groupSize = totalDays <= 120
                ? 1
                : totalDays <= 420
                    ? 7
                    : totalDays <= 840
                        ? 14
                        : Math.Max(30, (totalDays + 119) / 120);
            _bucketDays = groupSize;

            int bucketCount = (totalDays + groupSize - 1) / groupSize;
            var buckets = new DailyAcc?[bucketCount];

            foreach (var kv in byYmd)
            {
                if (!TryDateFromYmd(kv.Key, out DateOnly d) || d < _from || d > _to)
                {
                    continue;
                }

                DailyAcc acc = kv.Value;
                if (acc.TotalTokens > 0 || acc.Calls > 0)
                {
                    _activeDaysCount++;
                }

                _sumTokens += acc.TotalTokens;
                _sumOutput += acc.OutputTokens;
                _sumCostUsd += acc.EstimatedCostUsd;
                _sumCalls += acc.Calls;

                int bucketIdx = Math.Clamp((d.DayNumber - _from.DayNumber) / groupSize, 0, bucketCount - 1);
                DailyAcc target = buckets[bucketIdx] ??= new DailyAcc();
                target.TotalTokens += acc.TotalTokens;
                target.OutputTokens += acc.OutputTokens;
                target.ReasoningTokens += acc.ReasoningTokens;
                target.TotalInputTokens += acc.TotalInputTokens;
                target.CacheReadTokens += acc.CacheReadTokens;
                target.Calls += acc.Calls;
                target.EstimatedCostUsd += acc.EstimatedCostUsd;
                target.CacheSavedUsd += acc.CacheSavedUsd;
                target.AntigravityTokens += acc.AntigravityTokens;
                target.CodexTokens += acc.CodexTokens;
                target.DshTokens += acc.DshTokens;
                target.ClaudeCodeTokens += acc.ClaudeCodeTokens;
            }

            var builtSlots = new TrendSlot[bucketCount];
            for (int b = 0; b < bucketCount; b++)
            {
                DateOnly slotStart = _from.AddDays(b * groupSize);
                int maxEndOffset = Math.Min(totalDays - 1, b * groupSize + groupSize - 1);
                DateOnly slotEnd = _from.AddDays(maxEndOffset);
                int span = slotEnd.DayNumber - slotStart.DayNumber + 1;

                DailyAcc? acc = buckets[b];
                if (acc is not null)
                {
                    builtSlots[b] = new TrendSlot(
                        StartDate: slotStart,
                        EndDate: slotEnd,
                        DaySpan: span,
                        TotalTokens: acc.TotalTokens,
                        OutputTokens: acc.OutputTokens,
                        ReasoningTokens: acc.ReasoningTokens,
                        TotalInputTokens: acc.TotalInputTokens,
                        CacheReadTokens: acc.CacheReadTokens,
                        Calls: acc.Calls,
                        EstimatedCostUsd: acc.EstimatedCostUsd,
                        CacheSavedUsd: acc.CacheSavedUsd,
                        AntigravityTokens: acc.AntigravityTokens,
                        CodexTokens: acc.CodexTokens,
                        DshTokens: acc.DshTokens,
                        ClaudeCodeTokens: acc.ClaudeCodeTokens);
                }
                else
                {
                    builtSlots[b] = new TrendSlot(slotStart, slotEnd, span, 0, 0, 0, 0, 0, 0, 0.0, 0.0, 0, 0, 0, 0);
                }
            }

            _slots = builtSlots;
        }

        private sealed class DailyAcc
        {
            public long TotalTokens;
            public long OutputTokens;
            public long ReasoningTokens;
            public long TotalInputTokens;
            public long CacheReadTokens;
            public long Calls;
            public double EstimatedCostUsd;
            public double CacheSavedUsd;
            public long AntigravityTokens;
            public long CodexTokens;
            public long DshTokens;
            public long ClaudeCodeTokens;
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

            bool hitCollapse = !_collapseBtnRect.IsEmpty && _collapseBtnRect.Contains(e.Location);
            bool hitClear = !_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location);
            bool hitPath = !_pathHitRect.IsEmpty && _pathHitRect.Contains(e.Location);

            int nextSlot = -1;
            if (_expanded && !_isUnattributed && _slots.Length > 0 && _plotRect.Width > 10f && _plotRect.Contains(e.Location))
            {
                float step = _plotRect.Width / _slots.Length;
                nextSlot = Math.Clamp((int)((e.X - _plotRect.X) / step), 0, _slots.Length - 1);
            }

            Cursor = (hitCollapse || hitClear || hitPath || nextSlot >= 0) ? Cursors.Hand : Cursors.Default;

            if (hitCollapse != _hoverCollapseBtn
                || hitClear != _hoverClearBtn
                || hitPath != _hoverPath
                || nextSlot != _hoveredSlot)
            {
                _hoverCollapseBtn = hitCollapse;
                _hoverClearBtn = hitClear;
                _hoverPath = hitPath;
                _hoveredSlot = nextSlot;
                Invalidate();
            }

            if (nextSlot >= 0 && nextSlot < _slots.Length)
            {
                _toolTip.ShowDynamic(this, BuildSlotTooltip(_slots[nextSlot]), Cursor.Position);
            }
            else if (hitPath && _project is not null && !string.IsNullOrWhiteSpace(_project.WorkspacePath))
            {
                _toolTip.ShowDynamic(this, $"完整工作区路径：\n{_project.WorkspacePath}\n点击复制到剪贴板", Cursor.Position);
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
            _hoverCollapseBtn = false;
            _hoverClearBtn = false;
            _hoverPath = false;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_collapseBtnRect.IsEmpty && _collapseBtnRect.Contains(e.Location))
            {
                CollapseToggleClicked?.Invoke();
                return;
            }

            if (!_clearBtnRect.IsEmpty && _clearBtnRect.Contains(e.Location))
            {
                ClearSelectionClicked?.Invoke();
                return;
            }

            if (!_pathHitRect.IsEmpty && _pathHitRect.Contains(e.Location) && _project is not null)
            {
                WorkspaceCopyRequested?.Invoke(_project.WorkspacePath);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_project is null)
            {
                return;
            }

            Graphics g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            _collapseBtnRect = RectangleF.Empty;
            _clearBtnRect = RectangleF.Empty;
            _pathHitRect = RectangleF.Empty;
            _plotRect = RectangleF.Empty;

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2.5f, dpi) : 0f;
            var card = new RectangleF(0.5f, 0.5f, w - 1f, Math.Max(4f, h - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, card, dpi, hovered: _cardHovered);

            // 左侧强调色竖条，呼应项目主色并区分趋势卡片
            Color projColor = DarkPalette.GetToolColor(_project.DominantTool);
            using (var accentBar = new SolidBrush(projColor))
            {
                float barW = DarkPalette.Sf(3.5f, dpi);
                float barH = Math.Min(DarkPalette.Sf(28f, dpi), card.Height - DarkPalette.Sf(18f, dpi));
                DarkPalette.FillRoundedRect(g, accentBar, new RectangleF(card.X + DarkPalette.Sf(8f, dpi), card.Y + DarkPalette.Sf(13f, dpi), barW, Math.Max(10f, barH)), barW * 0.5f);
            }

            float padX = DarkPalette.Sf(18f, dpi);
            float topY = card.Y + DarkPalette.Sf(12f, dpi);
            float btnH = DarkPalette.Sf(24f, dpi);

            // 右上角操作按钮：「收起 / 展开」+「关闭」
            using (var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
            using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            {
                string closeText = "取消筛选";
                float closeW = g.MeasureString(closeText, btnFont, 120, sfMeasure).Width + DarkPalette.Sf(16f, dpi);
                _clearBtnRect = new RectangleF(card.Right - padX - closeW, topY, closeW, btnH);
                PaintActionPill(g, _clearBtnRect, closeText, btnFont, isPrimary: false, _hoverClearBtn, dpi);

                string toggleText = SingleDay
                    ? (_expanded ? "收起明细 ▴" : "展开明细 ▾")
                    : (_expanded ? "收起趋势 ▴" : "展开趋势 ▾");
                float toggleW = g.MeasureString(toggleText, btnFont, 140, sfMeasure).Width + DarkPalette.Sf(18f, dpi);
                _collapseBtnRect = new RectangleF(_clearBtnRect.Left - DarkPalette.Sf(8f, dpi) - toggleW, topY, toggleW, btnH);
                PaintActionPill(g, _collapseBtnRect, toggleText, btnFont, isPrimary: !_expanded, _hoverCollapseBtn, dpi);
            }

            // 左上角：项目名 + 范围徽章 + 完整工作区路径
            float leftStartX = card.X + DarkPalette.Sf(18f, dpi);
            float headerRightBound = _collapseBtnRect.Left - DarkPalette.Sf(12f, dpi);
            float headerMaxW = Math.Max(80f, headerRightBound - leftStartX);

            using (var titleFont = DarkPalette.CreateUiPixelFont(13.0f, dpi, FontStyle.Bold))
            using (var badgeFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
            using (var pathFont = (SingleDay && _expanded) || ContainsNonAscii(_project.WorkspacePath)
                ? DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular)
                : DarkPalette.CreateMonoPixelFont(11.5f, dpi, FontStyle.Regular))
            using (var priBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var pathBrush = new SolidBrush(_hoverPath ? DarkPalette.Accent : DarkPalette.TextSecondary))
            using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            using (var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                float row1H = DarkPalette.Sf(20f, dpi);
                string section = SingleDay ? "单日明细" : "每日趋势";
                string titleStr = $"{_project.ProjectName} · {section}";
                float titleW = g.MeasureString(titleStr, titleFont, int.MaxValue, sfMeasure).Width;
                float scopeW = g.MeasureString(_scopeLabel, badgeFont, 240, sfMeasure).Width + DarkPalette.Sf(14f, dpi);
                float scopeGap = DarkPalette.Sf(8f, dpi);
                float drawTitleW = Math.Min(titleW + DarkPalette.Sf(4f, dpi), headerMaxW);
                bool showScope = drawTitleW + scopeGap + scopeW <= headerMaxW;
                if (!showScope && headerMaxW > scopeW + DarkPalette.Sf(100f, dpi))
                {
                    drawTitleW = headerMaxW - scopeGap - scopeW;
                    showScope = true;
                }

                if (titleW > drawTitleW) titleStr = $"{section} · {_project.ProjectName}";
                g.DrawString(titleStr, titleFont, priBrush, new RectangleF(leftStartX, topY, drawTitleW, row1H), sfL);

                if (showScope)
                {
                    float sh = DarkPalette.Sf(18f, dpi);
                    var sRect = new RectangleF(leftStartX + drawTitleW + scopeGap, topY + (row1H - sh) * 0.5f, scopeW, sh);
                    using var sBg = new SolidBrush(DarkPalette.BadgeFill(DarkPalette.Accent));
                    using var sBd = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 78 : 96), 1f);
                    using var sFg = new SolidBrush(DarkPalette.ReadableText(DarkPalette.PillActiveText, sBg.Color));
                    using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                    float rad = DarkPalette.Current.ShowHudCorners ? DarkPalette.Sf(3f, dpi) : sh * 0.5f;
                    DarkPalette.FillRoundedRect(g, sBg, sRect, rad);
                    DarkPalette.DrawRoundedRect(g, sBd, sRect, rad);
                    g.DrawString(_scopeLabel, badgeFont, sFg, sRect, sfC);
                }

                // 第二行：完整路径（收起时同时附简短汇总）
                float row2Y = topY + row1H + DarkPalette.Sf(3f, dpi);
                float row2H = DarkPalette.Sf(16f, dpi);
                string pathLine = _isUnattributed
                    ? "未归属会话 · 缺少工作区目录路径"
                    : SingleDay && _expanded ? "复制工作区路径" : _project.WorkspacePath;
                if (!_expanded && !_isUnattributed)
                {
                    string collapsedSummary = $" · 累计 {FormatDisplayTokens(_project.TotalTokens, _unitMode)} · 预估 {FormatUsdCompact(_project.EstimatedCostUsd)}";
                    pathLine = $"{_project.WorkspacePath}{collapsedSummary}";
                }

                float pathMaxW = _expanded ? Math.Max(80f, card.Width - padX * 2f) : headerMaxW;
                using var sfPath = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = _expanded ? StringTrimming.EllipsisPath : StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                float copyInset = 0;
                if (!_isUnattributed && SingleDay && _expanded)
                {
                    // 表示这是复制入口，而非重复显示父卡片的路径。
                    float s = DarkPalette.Sf(1f, dpi);
                    float y = row2Y + (row2H - 11 * s) * .5f;
                    using var glyph = new Pen(pathBrush.Color, s);
                    g.DrawRectangle(glyph, leftStartX + s, y + 3 * s, 7 * s, 8 * s);
                    g.DrawLines(glyph, new PointF[] { new(leftStartX + 4*s, y + 2*s),
                        new(leftStartX + 4*s, y), new(leftStartX + 11*s, y),
                        new(leftStartX + 11*s, y + 8*s), new(leftStartX + 9*s, y + 8*s) });
                    copyInset = 16 * s;
                }
                var pRect = new RectangleF(leftStartX + copyInset, row2Y, pathMaxW - copyInset, row2H);
                g.DrawString(pathLine, pathFont, _isUnattributed ? mutBrush : pathBrush, pRect, sfPath);

                if (!_isUnattributed)
                {
                    float measuredPathW = Math.Min(pathMaxW, copyInset + g.MeasureString(pathLine, pathFont, 1200, sfMeasure).Width + DarkPalette.Sf(4f, dpi));
                    _pathHitRect = new RectangleF(leftStartX, row2Y, measuredPathW, row2H);
                }
            }

            if (!_expanded)
            {
                return;
            }

            // 未归属项目：明确说明不提供虚拟趋势
            if (_isUnattributed)
            {
                PaintNoticeBox(
                    g,
                    card,
                    padX,
                    DarkPalette.WarningAmber,
                    "未归属会话不提供虚拟每日趋势",
                    "此类记录缺少本地工作区目录路径（如按日聚合账本或无 cwd 字段的会话），为保证数据真实可信，Tokra 不为其绘制虚构趋势曲线。下方会话列表已同步筛选该分组明细。",
                    dpi);
                return;
            }

            // 未注入加载器或加载异常：优雅降级说明
            if (!_loaderAvailable || !string.IsNullOrWhiteSpace(_loadError))
            {
                string title = !_loaderAvailable ? "项目每日趋势数据源未接入" : "读取项目每日趋势时出现异常";
                string desc = !_loaderAvailable
                    ? "当前视图未注入项目趋势查询接口，下方会话列表已按工作区路径完成联动筛选。"
                    : $"错误说明：{_loadError}";
                PaintNoticeBox(g, card, padX, DarkPalette.TextSecondary, title, desc, dpi);
                return;
            }

            if (SingleDay)
            {
                PaintSingleDay(g, card, padX, dpi);
                return;
            }

            // 汇总指标条（与右侧 _metricBar 对齐，窄屏时位于 _metricBar 下方）
            bool narrow = w < DarkPalette.S(760f, dpi);
            float statsY = DarkPalette.S(narrow ? 96f : 58f, dpi);
            float statsH = DarkPalette.Sf(20f, dpi);
            float statsMaxW = narrow
                ? Math.Max(100f, card.Width - padX * 2f)
                : Math.Max(100f, _metricBar.Left - leftStartX - DarkPalette.Sf(12f, dpi));

            string granularityNote = _bucketDays > 1 ? $" · 按 {_bucketDays} 天聚合" : string.Empty;
            string statsLine = $"活跃 {_activeDaysCount}/{_totalCalendarDays} 天{granularityNote}  ·  总计 {FormatDisplayTokens(_sumTokens, _unitMode)}  ·  输出 {FormatDisplayTokens(_sumOutput, _unitMode)}  ·  预估 {FormatUsdCompact(_sumCostUsd)}";

            using (var stFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var stBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(statsLine, stFont, stBrush, new RectangleF(leftStartX, statsY, statsMaxW, statsH), sfL);
            }

            // 绘图区布局
            float yAxisW = DarkPalette.Sf(72f, dpi);
            float plotTop = DarkPalette.Sf(narrow ? 124f : 90f, dpi);
            float footerH = DarkPalette.Sf(30f, dpi);
            float xAxisH = DarkPalette.Sf(26f, dpi);
            float plotBottom = card.Bottom - footerH - xAxisH;
            _plotRect = new RectangleF(padX + yAxisW, plotTop, Math.Max(60f, card.Width - padX * 2f - yAxisW), Math.Max(48f, plotBottom - plotTop));

            double maxValue = ComputeMetricMaxValue();
            double scaleMax = maxValue > 0.0 ? ComputeNiceScaleMax(maxValue, _metric == ProjectTrendMetric.CostUsd) : 1.0;

            // Y 轴辅助线与整洁刻度
            using (var gridPen = new Pen(DarkPalette.WithAlpha(DarkPalette.TextMuted, DarkPalette.Current.IsLight ? 60 : 38), 1f) { DashPattern = [3f, 4f] })
            using (var yFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
            using (var yBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfY = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float[] ratios = [0.25f, 0.50f, 0.75f, 1.0f];
                foreach (float r in ratios)
                {
                    float gy = _plotRect.Bottom - _plotRect.Height * r;
                    g.DrawLine(gridPen, _plotRect.Left, gy, _plotRect.Right, gy);

                    if (maxValue > 0.0 && (Math.Abs(r - 0.50f) < 0.01f || Math.Abs(r - 1.0f) < 0.01f))
                    {
                        double tickVal = scaleMax * r;
                        string tickLabel = _metric == ProjectTrendMetric.CostUsd
                            ? FormatAxisUsd(tickVal)
                            : FormatDisplayTokens((long)Math.Round(tickVal), _unitMode);
                        g.DrawString(tickLabel, yFont, yBrush, new RectangleF(padX, gy - DarkPalette.Sf(7f, dpi), yAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfY);
                    }
                }

                g.DrawString(_metric == ProjectTrendMetric.CostUsd ? "$0" : "0", yFont, yBrush, new RectangleF(padX, _plotRect.Bottom - DarkPalette.Sf(7f, dpi), yAxisW - DarkPalette.Sf(6f, dpi), DarkPalette.Sf(14f, dpi)), sfY);
            }

            using (var basePen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(basePen, _plotRect.Left, _plotRect.Bottom, _plotRect.Right, _plotRect.Bottom);
            }

            // 绘制数据序列
            if (_slots.Length > 0)
            {
                float stepX = _plotRect.Width / _slots.Length;

                // 悬停整列柔和底带
                if (_hoveredSlot >= 0 && _hoveredSlot < _slots.Length)
                {
                    var hovBand = new RectangleF(_plotRect.X + _hoveredSlot * stepX, _plotRect.Top, stepX, _plotRect.Height);
                    using var hovBrush = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextPrimary, DarkPalette.Current.IsLight ? 14 : 16));
                    DarkPalette.FillRoundedRect(g, hovBrush, hovBand, DarkPalette.Sf(3f, dpi));
                }

                if (maxValue > 0.0)
                {
                    if (_metric == ProjectTrendMetric.SourceStacked)
                    {
                        PaintStackedSourceBars(g, scaleMax, stepX, dpi);
                    }
                    else
                    {
                        PaintMetricBarsAndTrendLine(g, scaleMax, stepX, dpi);
                    }
                }
                else
                {
                    using var eFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
                    using var eBrush = new SolidBrush(DarkPalette.TextMuted);
                    using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("该项目在所选日期范围内暂无每日趋势明细（日期轴已补零）", eFont, eBrush, _plotRect, sfC);
                }

                PaintXAxisTicks(g, stepX, dpi);
            }

            // 底部图例条
            PaintTrendFooter(g, card, padX, footerH, dpi);
        }

        private void PaintSingleDay(Graphics g, RectangleF card, float pad, int dpi)
        {
            float S(float v) => DarkPalette.Sf(v, dpi);
            var day = _slots[0];
            bool wrapped = Width < DarkPalette.S(620, dpi);
            float y = wrapped ? _metricBar.Bottom + S(5) : S(62);
            float right = wrapped ? card.Right - pad : _metricBar.Left - S(14);
            _plotRect = new RectangleF(pad, y, Math.Max(S(50), right - pad), S(46));
            using var rule = new Pen(DarkPalette.Border);
            g.DrawLine(rule, pad, S(56), card.Right - pad, S(56));
            using var label = DarkPalette.CreateUiPixelFont(12, dpi);
            using var value = DarkPalette.CreateUiPixelFont(15, dpi, FontStyle.Bold);
            using var main = new SolidBrush(DarkPalette.TextPrimary);
            using var dim = new SolidBrush(DarkPalette.TextSecondary);
            using var accent = new SolidBrush(DarkPalette.PillActiveText);
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            if (_hoveredSlot == 0)
            {
                using var hover = new SolidBrush(DarkPalette.SurfaceHover);
                DarkPalette.FillRoundedRect(g, hover, RectangleF.Inflate(_plotRect, S(6), 0), S(6));
            }
            if (_metric == ProjectTrendMetric.SourceStacked)
            {
                var tools = new (string Name, long Count, Color Color)[]
                {
                    ("Antigravity", day.AntigravityTokens, DarkPalette.ToolAntigravity),
                    ("Codex", day.CodexTokens, DarkPalette.ToolCodex),
                    ("dsh", day.DshTokens, DarkPalette.ToolDsh),
                    ("Claude Code", day.ClaudeCodeTokens, DarkPalette.ToolClaudeCode)
                };
                int n = tools.Count(t => t.Count > 0);
                bool split = n > 2 && _plotRect.Width / n < S(142);
                int index = 0;
                foreach (var t in tools)
                {
                    if (t.Count <= 0) continue;
                    using var dot = new SolidBrush(t.Color);
                    float width = _plotRect.Width / (split ? 2 : n);
                    float x = pad + (split ? index % 2 : index) * width;
                    float top = y + (split ? S(18) * (index / 2) : 0);
                    float height = S(split ? 18 : 27);
                    g.FillEllipse(dot, x, top + (height - S(7)) / 2, S(7), S(7));
                    string share = OverviewFormatHelper.FormatShare((double)t.Count / Math.Max(1L, day.TotalTokens));
                    string legend = $"{t.Name} {share}";
                    g.DrawString(legend, label, main, new RectangleF(x + S(11), top, width - S(12), height), fmt);
                    index++;
                }
                if (n == 0) g.DrawString("当日没有工具用量", label, dim, _plotRect, fmt);
                else FloatingCapsuleForm.DrawSegmentedToolBar(g, new RectangleF(pad, y + S(split ? 40 : 31), _plotRect.Width, S(6)),
                    day.AntigravityTokens, day.CodexTokens, day.DshTokens, dpi, day.ClaudeCodeTokens);
                return;
            }

            using var secondary = DarkPalette.CreateUiPixelFont(13, dpi);
            void Field(int i, string text, string data, bool selected, bool primary = false)
            {
                float w = _plotRect.Width / 4;
                float x = pad + i * w;
                g.DrawString(text, label, dim, new RectangleF(x, y + S(2), w - S(5), S(17)), fmt);
                g.DrawString(data, primary ? value : secondary, selected ? accent : primary ? main : dim, new RectangleF(x, y + S(20), w - S(5), S(24)), fmt);
            }
            Field(0, $"{day.StartDate:MM-dd} 调用", $"{day.Calls:N0} 次", false, primary: true);
            Field(1, "输出", FormatDisplayTokens(day.OutputTokens, _unitMode), _metric == ProjectTrendMetric.OutputTokens, primary: true);
            Field(2, "总消耗", FormatDisplayTokens(day.TotalTokens, _unitMode), _metric == ProjectTrendMetric.TotalTokens);
            Field(3, "预估费用", FormatUsdCompact(day.EstimatedCostUsd), _metric == ProjectTrendMetric.CostUsd);
        }

        private void PaintNoticeBox(Graphics g, RectangleF card, float padX, Color accent, string heading, string body, int dpi)
        {
            float boxTop = card.Y + DarkPalette.Sf(58f, dpi);
            var box = new RectangleF(padX, boxTop, Math.Max(120f, card.Width - padX * 2f), Math.Max(52f, card.Bottom - boxTop - DarkPalette.Sf(14f, dpi)));
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);

            using var bg = new SolidBrush(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 16 : 20));
            using var bd = new Pen(DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 70 : 80), 1f);
            DarkPalette.FillRoundedRect(g, bg, box, r);
            DarkPalette.DrawRoundedRect(g, bd, box, r);

            using var hFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Bold);
            using var bFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
            using var hBrush = new SolidBrush(accent);
            using var bBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter };

            float inX = box.X + DarkPalette.Sf(14f, dpi);
            float inW = Math.Max(60f, box.Width - DarkPalette.Sf(28f, dpi));
            g.DrawString(heading, hFont, hBrush, new RectangleF(inX, box.Y + DarkPalette.Sf(10f, dpi), inW, DarkPalette.Sf(18f, dpi)), sf);
            g.DrawString(body, bFont, bBrush, new RectangleF(inX, box.Y + DarkPalette.Sf(30f, dpi), inW, Math.Max(20f, box.Height - DarkPalette.Sf(36f, dpi))), sf);
        }

        private double GetSlotMetricValue(TrendSlot s) => _metric switch
        {
            ProjectTrendMetric.OutputTokens => s.OutputTokens,
            ProjectTrendMetric.CostUsd => s.EstimatedCostUsd,
            _ => s.TotalTokens
        };

        private double ComputeMetricMaxValue()
        {
            double max = 0.0;
            for (int i = 0; i < _slots.Length; i++)
            {
                double v = _metric == ProjectTrendMetric.SourceStacked
                    ? (_slots[i].AntigravityTokens + _slots[i].CodexTokens + _slots[i].DshTokens + _slots[i].ClaudeCodeTokens)
                    : GetSlotMetricValue(_slots[i]);
                if (v > max) max = v;
            }

            return max;
        }

        private static double ComputeNiceScaleMax(double maxVal, bool isCurrency)
        {
            if (maxVal <= 0.0) return 1.0;
            double exp = Math.Floor(Math.Log10(maxVal));
            double mag = Math.Pow(10.0, exp);
            double norm = maxVal / mag;
            double nice = norm <= 1.2 ? 1.2 : norm <= 2.0 ? 2.0 : norm <= 2.5 ? 2.5 : norm <= 5.0 ? 5.0 : 10.0;
            double res = nice * mag;
            return isCurrency ? Math.Max(0.001, res) : Math.Max(1.0, res);
        }

        private void PaintMetricBarsAndTrendLine(Graphics g, double scaleMax, float stepX, int dpi)
        {
            Color primaryColor = _metric switch
            {
                ProjectTrendMetric.OutputTokens => DarkPalette.AccentThink,
                ProjectTrendMetric.CostUsd => DarkPalette.CacheHigh,
                _ => DarkPalette.Accent
            };
            Color topColor = _metric switch
            {
                ProjectTrendMetric.OutputTokens => DarkPalette.AccentThink,
                ProjectTrendMetric.CostUsd => DarkPalette.LiveGreen,
                _ => DarkPalette.CyanAccent
            };

            float gap = Math.Clamp(stepX * 0.24f, DarkPalette.Sf(1.5f, dpi), DarkPalette.Sf(10f, dpi));
            float barW = Math.Clamp(stepX - gap, DarkPalette.Sf(2.4f, dpi), DarkPalette.Sf(34f, dpi));
            float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 1.5f : 3.0f, dpi);

            var points = new PointF[_slots.Length];

            for (int i = 0; i < _slots.Length; i++)
            {
                double val = GetSlotMetricValue(_slots[i]);
                float ratio = (float)Math.Clamp(val / scaleMax, 0.0, 1.0);
                float cx = _plotRect.X + i * stepX + stepX * 0.5f;
                float py = _plotRect.Bottom - ratio * _plotRect.Height;
                points[i] = new PointF(cx, py);

                bool isHov = i == _hoveredSlot;
                if (val > 0.0)
                {
                    float bh = Math.Max(DarkPalette.Sf(3.5f, dpi), ratio * _plotRect.Height);
                    var barRect = new RectangleF(cx - barW * 0.5f, _plotRect.Bottom - bh, barW, bh);
                    int alphaTop = isHov ? 235 : (DarkPalette.Current.IsLight ? 185 : 175);
                    int alphaBot = isHov ? 185 : (DarkPalette.Current.IsLight ? 115 : 88);
                    using var grad = new LinearGradientBrush(
                        barRect,
                        DarkPalette.WithAlpha(topColor, alphaTop),
                        DarkPalette.WithAlpha(primaryColor, alphaBot),
                        LinearGradientMode.Vertical);
                    DarkPalette.FillRoundedRect(g, grad, barRect, Math.Min(rad, barW * 0.4f));

                    if (isHov)
                    {
                        using var pen = new Pen(DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White, 1.1f);
                        DarkPalette.DrawRoundedRect(g, pen, barRect, Math.Min(rad, barW * 0.4f));
                    }
                }
                else
                {
                    // 零值日绘制 2px 微基线点，明确表示已补零而非缺失
                    float zeroH = DarkPalette.Sf(2.0f, dpi);
                    var zeroRect = new RectangleF(cx - barW * 0.5f, _plotRect.Bottom - zeroH, barW, zeroH);
                    using var zb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, isHov ? 140 : 48));
                    g.FillRectangle(zb, zeroRect);
                }
            }

            // 点数 >= 2 且 <= 60 时叠加轻盈走势折线增强趋势连续感
            if (points.Length >= 2 && points.Length <= 60)
            {
                using var linePen = new Pen(DarkPalette.WithAlpha(topColor, DarkPalette.Current.IsLight ? 210 : 225), DarkPalette.Sf(1.65f, dpi))
                {
                    LineJoin = LineJoin.Round,
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                g.DrawLines(linePen, points);
            }

            if (_hoveredSlot >= 0 && _hoveredSlot < points.Length)
            {
                PointF hp = points[_hoveredSlot];
                float rOuter = DarkPalette.Sf(5.5f, dpi);
                float rInner = DarkPalette.Sf(3.0f, dpi);
                using var halo = new SolidBrush(DarkPalette.WithAlpha(topColor, 90));
                using var core = new SolidBrush(DarkPalette.Current.IsLight ? DarkPalette.Surface : Color.White);
                using var ring = new Pen(topColor, DarkPalette.Sf(1.6f, dpi));
                g.FillEllipse(halo, hp.X - rOuter, hp.Y - rOuter, rOuter * 2f, rOuter * 2f);
                g.FillEllipse(core, hp.X - rInner, hp.Y - rInner, rInner * 2f, rInner * 2f);
                g.DrawEllipse(ring, hp.X - rInner, hp.Y - rInner, rInner * 2f, rInner * 2f);
            }
        }

        private void PaintStackedSourceBars(Graphics g, double scaleMax, float stepX, int dpi)
        {
            float gap = Math.Clamp(stepX * 0.24f, DarkPalette.Sf(1.5f, dpi), DarkPalette.Sf(10f, dpi));
            float barW = Math.Clamp(stepX - gap, DarkPalette.Sf(2.4f, dpi), DarkPalette.Sf(34f, dpi));
            float rad = DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 1.5f : 3.0f, dpi);

            Color[] toolColors =
            [
                DarkPalette.ToolAntigravity,
                DarkPalette.ToolCodex,
                DarkPalette.ToolDsh,
                DarkPalette.ToolClaudeCode
            ];

            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                long[] vals = [s.AntigravityTokens, s.CodexTokens, s.DshTokens, s.ClaudeCodeTokens];
                long daySum = vals[0] + vals[1] + vals[2] + vals[3];
                float cx = _plotRect.X + i * stepX + stepX * 0.5f;
                bool isHov = i == _hoveredSlot;

                if (daySum <= 0)
                {
                    float zeroH = DarkPalette.Sf(2.0f, dpi);
                    using var zb = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.TextMuted, isHov ? 140 : 48));
                    g.FillRectangle(zb, cx - barW * 0.5f, _plotRect.Bottom - zeroH, barW, zeroH);
                    continue;
                }

                float totalH = Math.Max(DarkPalette.Sf(4f, dpi), (float)(Math.Clamp(daySum / scaleMax, 0.0, 1.0) * _plotRect.Height));
                var fullBar = new RectangleF(cx - barW * 0.5f, _plotRect.Bottom - totalH, barW, totalH);
                using var clipPath = DarkPalette.CreateRoundedRect(fullBar, Math.Min(rad, barW * 0.4f));
                GraphicsState st = g.Save();
                g.SetClip(clipPath);

                float curBottom = _plotRect.Bottom;
                for (int t = 0; t < vals.Length; t++)
                {
                    if (vals[t] <= 0) continue;
                    float segH = Math.Max(1.2f, totalH * (float)((double)vals[t] / daySum));
                    float segTop = Math.Max(fullBar.Top, curBottom - segH);
                    using var b = new SolidBrush(DarkPalette.WithAlpha(toolColors[t], isHov ? 250 : 215));
                    g.FillRectangle(b, fullBar.X, segTop, fullBar.Width, curBottom - segTop + 0.5f);
                    curBottom = segTop;
                }

                g.Restore(st);

                if (isHov)
                {
                    using var ring = new Pen(DarkPalette.Current.IsLight ? DarkPalette.TextPrimary : Color.White, 1.1f);
                    DarkPalette.DrawRoundedRect(g, ring, fullBar, Math.Min(rad, barW * 0.4f));
                }
            }
        }

        private void PaintXAxisTicks(Graphics g, float stepX, int dpi)
        {
            if (_slots.Length == 0)
            {
                return;
            }

            using var axFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var axBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            float minLabelSpacing = DarkPalette.Sf(_spansMultipleYears ? 92f : 68f, dpi);
            int maxLabels = Math.Max(2, (int)Math.Floor(_plotRect.Width / minLabelSpacing));
            int stepIdx = _slots.Length <= maxLabels ? 1 : (int)Math.Ceiling((double)(_slots.Length - 1) / (maxLabels - 1));
            float ly = _plotRect.Bottom + DarkPalette.Sf(4f, dpi);
            float labelW = DarkPalette.Sf(_spansMultipleYears ? 78f : 52f, dpi);
            float lastDrawnRight = float.NegativeInfinity;

            for (int i = 0; i < _slots.Length; i += stepIdx)
            {
                DrawTick(i);
            }

            // 始终补画最后一个日期刻度（只要不和倒数第二个刻度碰撞）
            if (_slots.Length > 1 && (_slots.Length - 1) % stepIdx != 0)
            {
                DrawTick(_slots.Length - 1);
            }

            void DrawTick(int idx)
            {
                float cx = _plotRect.X + idx * stepX + stepX * 0.5f;
                float left = Math.Clamp(cx - labelW * 0.5f, _plotRect.Left - DarkPalette.Sf(4f, dpi), _plotRect.Right - labelW + DarkPalette.Sf(4f, dpi));
                if (left < lastDrawnRight + DarkPalette.Sf(4f, dpi))
                {
                    return;
                }

                DateOnly d = _slots[idx].StartDate;
                string label = _spansMultipleYears
                    ? d.ToString("yy/MM/dd", CultureInfo.InvariantCulture)
                    : d.ToString("MM-dd", CultureInfo.InvariantCulture);
                g.DrawString(label, axFont, axBrush, new RectangleF(left, ly, labelW, DarkPalette.Sf(16f, dpi)), sfC);
                lastDrawnRight = left + labelW;
            }
        }

        private void PaintTrendFooter(Graphics g, RectangleF card, float padX, float footerH, int dpi)
        {
            float fy = card.Bottom - footerH;
            using (var sep = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sep, padX, fy, card.Right - padX, fy);
            }

            using var font = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            // 左侧图例：仅在「来源堆叠」模式显示四工具图例，其他模式与当前选中指标及单位严格一致
            float curX = padX;
            float dotD = DarkPalette.Sf(6.5f, dpi);
            float dotGap = DarkPalette.Sf(4.5f, dpi);
            float itemGap = DarkPalette.Sf(12f, dpi);
            float maxLegendRight = card.Right - padX - DarkPalette.Sf(130f, dpi);

            if (_metric == ProjectTrendMetric.SourceStacked)
            {
                (Color Col, string Name)[] items =
                [
                    (DarkPalette.ToolAntigravity, "Antigravity"),
                    (DarkPalette.ToolCodex, "Codex"),
                    (DarkPalette.ToolDsh, "dsh"),
                    (DarkPalette.ToolClaudeCode, "Claude Code")
                ];

                for (int i = 0; i < items.Length; i++)
                {
                    float tw = g.MeasureString(items[i].Name, font, 120, StringFormat.GenericTypographic).Width;
                    if (curX + dotD + dotGap + tw > maxLegendRight && i > 0)
                    {
                        break;
                    }

                    using var db = new SolidBrush(items[i].Col);
                    g.FillEllipse(db, curX, fy + (footerH - dotD) * 0.5f, dotD, dotD);
                    curX += dotD + dotGap;
                    g.DrawString(items[i].Name, font, mutBrush, new RectangleF(curX, fy, tw + 4f, footerH), sfL);
                    curX += tw + itemGap;
                }
            }
            else
            {
                string unitTag = _unitMode == TokenUnitMode.Chinese ? "单位：万/亿" : "单位：K/M/B";
                (Color metricCol, string metricLegend) = _metric switch
                {
                    ProjectTrendMetric.OutputTokens => (DarkPalette.AccentThink, $"输出 Token（含推理思考 · {unitTag}）"),
                    ProjectTrendMetric.CostUsd => (DarkPalette.CacheHigh, "预估 API 费用（单位：USD $）"),
                    _ => (DarkPalette.Accent, $"总 Token 消耗（{unitTag}）")
                };

                using var db = new SolidBrush(metricCol);
                g.FillEllipse(db, curX, fy + (footerH - dotD) * 0.5f, dotD, dotD);
                curX += dotD + dotGap;
                float availLegW = Math.Max(60f, maxLegendRight - curX);
                float tw = Math.Min(availLegW, g.MeasureString(metricLegend, font, 280, StringFormat.GenericTypographic).Width + 4f);
                g.DrawString(metricLegend, font, mutBrush, new RectangleF(curX, fy, tw, footerH), sfL);
                curX += tw + itemGap;
            }

            string rightHint = _sumCalls > 0
                ? $"共 {_sumCalls:N0} 次调用 · 悬停查看明细"
                : "悬停查看每日明细";
            g.DrawString(rightHint, font, mutBrush, new RectangleF(curX, fy, Math.Max(40f, card.Right - padX - curX), footerH), sfR);
        }

        private string BuildSlotTooltip(TrendSlot s)
        {
            string header = s.DaySpan == 1
                ? $"{s.StartDate:yyyy-MM-dd} ({GetChineseWeekday(s.StartDate.DayOfWeek)})"
                : $"{s.StartDate:yyyy-MM-dd} 至 {s.EndDate:yyyy-MM-dd}（{s.DaySpan} 天汇总）";

            if (s.TotalTokens <= 0 && s.Calls <= 0)
            {
                return $"{header}\n总 Token：0 · 输出：0 · 预估费用：$0.00\n该时段无项目消耗记录（已补零）";
            }

            string reasonNote = s.ReasoningTokens > 0
                ? $"（含推理 {FormatDisplayTokens(s.ReasoningTokens, _unitMode)}）"
                : string.Empty;

            var sources = new List<string>(4);
            if (s.AntigravityTokens > 0) sources.Add($"AGY {FormatDisplayTokens(s.AntigravityTokens, _unitMode)}");
            if (s.CodexTokens > 0) sources.Add($"Codex {FormatDisplayTokens(s.CodexTokens, _unitMode)}");
            if (s.DshTokens > 0) sources.Add($"dsh {FormatDisplayTokens(s.DshTokens, _unitMode)}");
            if (s.ClaudeCodeTokens > 0) sources.Add($"Claude {FormatDisplayTokens(s.ClaudeCodeTokens, _unitMode)}");
            string sourceLine = sources.Count > 0 ? string.Join(" · ", sources) : "--";

            string costDisplay = s.EstimatedCostUsd > 0.0 && s.EstimatedCostUsd < 0.01
                ? $"< $0.01 ({FormatUsdDetailed(s.EstimatedCostUsd)})"
                : FormatUsdDetailed(s.EstimatedCostUsd);

            return $"{header}\n"
                + $"总 Token：{FormatDisplayTokens(s.TotalTokens, _unitMode)}（{s.Calls:N0} 次调用 · 命中 {TokenAggregatorService.FormatPercent(s.CacheHitRate)}）\n"
                + $"输出 Token：{FormatDisplayTokens(s.OutputTokens, _unitMode)}{reasonNote}\n"
                + $"预估费用：{costDisplay} · 缓存已省 {FormatUsdDetailed(s.CacheSavedUsd)}\n"
                + $"四来源分布：{sourceLine}";
        }
    }

    // ==================== 下半区：近期会话 Bento 卡 ====================

    private sealed class SessionsListCard : Control
    {
        private const int DefaultVisibleSessions = 30;

        private readonly ThemedToolTip _toolTip;
        private readonly List<(RectangleF Rect, SessionSummary Session)> _rowHitBoxes = [];
        private int _measuredWidth = -1;
        private int _measuredDpi;
        private const float TagWidth = 36f;
        private const float TagGap = 9f;
        private const float Gutter = 18f;
        private RectangleF _clearFilterRect = RectangleF.Empty;
        private RectangleF _toggleSessionsBtnRect = RectangleF.Empty;
        private RectangleF _emptyExpandBtnRect = RectangleF.Empty;
        private RectangleF _emptySourcesBtnRect = RectangleF.Empty;

        private TokenSnapshot? _snapshot;
        private IReadOnlyList<SessionSummary> _filteredSessions = Array.Empty<SessionSummary>();
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private ToolSource? _activeToolFilter;
        private string? _filterProjectLabel;
        private int _selectedProjectSessionCount;
        private int _totalGlobalSessionCount;
        private string _rangeLabel = "当前范围";
        private bool _allSourcesUnavailable;
        private bool _showAllSessions;
        private int _bloatedCount;
        private int _hoveredRow = -1;
        private bool _hoverClearFilter;
        private bool _hoverToggleSessions;
        private bool _hoverEmptyExpandBtn;
        private bool _hoverEmptySourcesBtn;
        private string _lastToolTipId = string.Empty;

        public event Action? ClearFilterClicked;
        public event Action<string>? WorkspaceCopyRequested;
        public event Action? ExpandToggleClicked;
        public event Action? ExpandRangeRequested;
        public event Action? OpenDataSourcesRequested;

        public SessionsListCard(ThemedToolTip sharedToolTip)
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

        public void UpdateData(
            TokenSnapshot? snap,
            TokenUnitMode unitMode,
            string? workspaceFilterKey,
            bool filterUnattributed,
            string? filterProjectLabel,
            string rangeLabel,
            bool allSourcesUnavailable,
            int selectedProjectSessionCount = 0)
        {
            _snapshot = snap;
            _unitMode = unitMode;
            _activeToolFilter = snap?.ToolFilter;
            _filterProjectLabel = filterProjectLabel;
            _selectedProjectSessionCount = selectedProjectSessionCount;
            _rangeLabel = rangeLabel;
            _allSourcesUnavailable = allSourcesUnavailable;

            var allSessions = snap?.Analytics?.SessionList ?? Array.Empty<SessionSummary>();
            _totalGlobalSessionCount = allSessions.Count;
            if (workspaceFilterKey is null)
            {
                _filteredSessions = allSessions;
            }
            else
            {
                var list = new List<SessionSummary>();
                for (int i = 0; i < allSessions.Count; i++)
                {
                    bool sessUnattr = string.IsNullOrWhiteSpace(allSessions[i].WorkspacePath);
                    if (filterUnattributed)
                    {
                        if (sessUnattr)
                        {
                            list.Add(allSessions[i]);
                        }
                    }
                    else if (!sessUnattr && string.Equals(allSessions[i].WorkspacePath, workspaceFilterKey, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(allSessions[i]);
                    }
                }

                _filteredSessions = list;
            }

            int bloated = 0;
            for (int i = 0; i < _filteredSessions.Count; i++)
            {
                if (_filteredSessions[i].IsContextBloated)
                {
                    bloated++;
                }
            }

            _bloatedCount = bloated;
            _measuredWidth = -1;
            _hoveredRow = -1;
            Invalidate();
        }

        public int FindFirstBloatedIndex()
        {
            for (int i = 0; i < _filteredSessions.Count; i++)
            {
                if (_filteredSessions[i].IsContextBloated)
                {
                    return i;
                }
            }

            return -1;
        }

        // 项目和会话都为空时，上方已提供相同的两个入口，下面只保留会话摘要。
        private bool CompactEmpty => _filteredSessions.Count == 0
            && (_snapshot?.Analytics?.ProjectList.Count ?? 0) == 0
            && _activeToolFilter != ToolSource.Dsh && string.IsNullOrWhiteSpace(_filterProjectLabel);

        // 标题按实测高度排版。绘制、悬停、复制与滚动定位共用同一组行坐标。
        private static StringFormat TitleFormat() => new(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.LineLimit,
            Trimming = StringTrimming.None,
            LineAlignment = StringAlignment.Center
        };

        private readonly record struct SessionColumns(bool Narrow, float TitleWidth, float GaugeWidth, float CostWidth)
        {
            public static SessionColumns ForWidth(int width, int dpi)
            {
                float S(float v) => DarkPalette.Sf(v, dpi);
                bool narrow = width < S(820);
                float inner = width - 2 - S(2 * Gutter);
                float cost = S(88);
                float gauge = narrow ? Math.Max(S(140), inner - cost - S(16))
                    : Math.Clamp((width - 2) * .27f, S(252), S(368));
                float title = inner - S(TagWidth + TagGap) - (narrow ? 0 : gauge + cost + S(32));
                return new(narrow, Math.Max(S(40), title), gauge, cost);
            }

            public int HeaderHeight(int dpi) => DarkPalette.S(Narrow ? 68 : 60, dpi);
            public int OtherHeight(int dpi) => DarkPalette.S(Narrow ? 90 : 50, dpi);
        }

        public int RowScrollTop(int index, int viewportHeight)
        {
            if (index < 0 || index >= _rowHitBoxes.Count) return Height;
            // 上一行的长标题不能把目标行挤到视口之外。
            int top = (int)_rowHitBoxes[index].Rect.Top;
            int previous = (int)_rowHitBoxes[Math.Max(0, index - 1)].Rect.Top;
            return Math.Max(previous, top - viewportHeight / 3);
        }

        private void MeasureRows(int width, int dpi, SessionColumns columns)
        {
            int count = _showAllSessions ? _filteredSessions.Count : Math.Min(_filteredSessions.Count, DefaultVisibleSessions);
            if (_measuredWidth == width && _measuredDpi == dpi && _rowHitBoxes.Count == count) return;
            _rowHitBoxes.Clear();
            _measuredWidth = width;
            _measuredDpi = dpi;
            if (count == 0) return;

            using var buffer = new Bitmap(1, 1);
            using var measure = Graphics.FromImage(buffer);
            DarkPalette.ConfigureHighQuality(measure);
            using var font = DarkPalette.CreateUiPixelFont(14, dpi, FontStyle.Bold);
            using var format = TitleFormat();
            int y = columns.HeaderHeight(dpi);
            for (int i = 0; i < count; i++)
            {
                var session = _filteredSessions[i];
                SizeF size = measure.MeasureString(session.Title, font, new SizeF(columns.TitleWidth, 0), format);
                int titleH = Math.Max(DarkPalette.S(20, dpi), (int)Math.Ceiling(size.Height) + 2);
                int rowH = titleH + columns.OtherHeight(dpi);
                _rowHitBoxes.Add((new RectangleF(1, y, width - 2, rowH), session));
                y += rowH;
            }
        }

        public int ComputeRequiredHeight(int availableWidth, int dpi)
        {
            var columns = SessionColumns.ForWidth(availableWidth, dpi);
            MeasureRows(availableWidth, dpi, columns);
            if (_rowHitBoxes.Count == 0)
                return columns.HeaderHeight(dpi) + (CompactEmpty ? 0 : DarkPalette.S(118, dpi));

            int toggleH = _filteredSessions.Count > DefaultVisibleSessions ? DarkPalette.S(42, dpi) : 0;
            return (int)_rowHitBoxes[^1].Rect.Bottom + toggleH + DarkPalette.S(6, dpi);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            bool hitClear = !_clearFilterRect.IsEmpty && _clearFilterRect.Contains(e.Location);
            bool hitToggle = !_toggleSessionsBtnRect.IsEmpty && _toggleSessionsBtnRect.Contains(e.Location);
            bool hitExpand = !_emptyExpandBtnRect.IsEmpty && _emptyExpandBtnRect.Contains(e.Location);
            bool hitSources = !_emptySourcesBtnRect.IsEmpty && _emptySourcesBtnRect.Contains(e.Location);
            int hitRow = -1;
            for (int i = 0; i < _rowHitBoxes.Count; i++)
            {
                if (_rowHitBoxes[i].Rect.Contains(e.Location))
                {
                    hitRow = i;
                    break;
                }
            }

            Cursor = (hitClear || hitToggle || hitExpand || hitSources || hitRow >= 0) ? Cursors.Hand : Cursors.Default;

            if (hitRow != _hoveredRow
                || hitClear != _hoverClearFilter
                || hitToggle != _hoverToggleSessions
                || hitExpand != _hoverEmptyExpandBtn
                || hitSources != _hoverEmptySourcesBtn)
            {
                _hoveredRow = hitRow;
                _hoverClearFilter = hitClear;
                _hoverToggleSessions = hitToggle;
                _hoverEmptyExpandBtn = hitExpand;
                _hoverEmptySourcesBtn = hitSources;
                Invalidate();
            }

            if (hitRow >= 0)
            {
                var s = _rowHitBoxes[hitRow].Session;
                if (!string.Equals(s.SessionId, _lastToolTipId, StringComparison.Ordinal))
                {
                    _lastToolTipId = s.SessionId;
                    string path = string.IsNullOrEmpty(s.WorkspacePath) ? "未关联工作区" : s.WorkspacePath;
                    string ctxSource = s.ContextWindowObserved ? "日志实测窗口" : "估算窗口";
                    bool hasCtx = s.LastContextTokens > 0 && s.ContextWindowTokens > 0;
                    double rawRatio = hasCtx ? (double)s.LastContextTokens / s.ContextWindowTokens : 0.0;
                    int rawPct = hasCtx ? (int)Math.Round(rawRatio * 100.0) : 0;
                    bool exceedsWindow = hasCtx && s.LastContextTokens > s.ContextWindowTokens;
                    string exceedSuffix = exceedsWindow
                        ? (s.ContextWindowObserved ? " · 超出观测窗口" : " · 超出估算窗口")
                        : string.Empty;
                    string ctxInfo = hasCtx
                        ? $"{FormatContextK(s.LastContextTokens)} / {FormatContextK(s.ContextWindowTokens)} ({rawPct}%{exceedSuffix}) · {ctxSource}"
                        : "暂无单轮上下文采样";
                    string tip =
                        $"{s.Title}\n"
                        + $"工具：{DarkPalette.GetToolDisplayName(s.Tool)} · 模型：{s.ModelName}\n"
                        + $"工作区：{path}\n"
                        + $"累计消耗：{s.TotalTokens:N0} tokens（输出 {FormatDisplayTokens(s.OutputTokens, _unitMode)} · {s.Calls:N0} 次调用 · 缓存 {TokenAggregatorService.FormatPercent(s.CacheHitRate)}）\n"
                        + $"最近上下文窗口：{ctxInfo}\n"
                        + "说明：上下文占用反映会话当前最新状态（不随历史日期回溯）\n"
                        + $"预估 API 费用：{FormatUsdDetailed(s.EstimatedCostUsd)}（缓存已省 {FormatUsdDetailed(s.CacheSavedUsd)}）\n"
                        + $"最近活跃：{s.LastActivityAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n"
                        + "双击会话行可复制工作区路径";
                    _toolTip.SetToolTip(this, tip);
                }
            }
            else if (!string.IsNullOrEmpty(_lastToolTipId))
            {
                _lastToolTipId = string.Empty;
                _toolTip.SetToolTip(this, string.Empty);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredRow != -1 || _hoverClearFilter || _hoverToggleSessions || _hoverEmptyExpandBtn || _hoverEmptySourcesBtn)
            {
                _hoveredRow = -1;
                _hoverClearFilter = false;
                _hoverToggleSessions = false;
                _hoverEmptyExpandBtn = false;
                _hoverEmptySourcesBtn = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            for (int i = 0; i < _rowHitBoxes.Count; i++)
            {
                if (_rowHitBoxes[i].Rect.Contains(e.Location))
                {
                    WorkspaceCopyRequested?.Invoke(_rowHitBoxes[i].Session.WorkspacePath);
                    return;
                }
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (!_clearFilterRect.IsEmpty && _clearFilterRect.Contains(e.Location))
            {
                ClearFilterClicked?.Invoke();
                return;
            }

            if (!_emptyExpandBtnRect.IsEmpty && _emptyExpandBtnRect.Contains(e.Location))
            {
                ExpandRangeRequested?.Invoke();
                return;
            }

            if (!_emptySourcesBtnRect.IsEmpty && _emptySourcesBtnRect.Contains(e.Location))
            {
                OpenDataSourcesRequested?.Invoke();
                return;
            }

            if (!_toggleSessionsBtnRect.IsEmpty && _toggleSessionsBtnRect.Contains(e.Location))
            {
                _showAllSessions = !_showAllSessions;
                ExpandToggleClicked?.Invoke();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);

            int dpi = DeviceDpi;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            var columns = SessionColumns.ForWidth(w, dpi);
            MeasureRows(w, dpi, columns);
            _clearFilterRect = RectangleF.Empty;
            _toggleSessionsBtnRect = RectangleF.Empty;
            _emptyExpandBtnRect = RectangleF.Empty;
            _emptySourcesBtnRect = RectangleF.Empty;

            var cardRect = new RectangleF(0.5f, 0.5f, w - 1f, h - 1f);
            DarkPalette.PaintBentoCard(g, cardRect, dpi);

            float padX = DarkPalette.Sf(Gutter, dpi);
            float headerH = columns.HeaderHeight(dpi);

            // 1. 卡片头部
            string badgeText;
            Color badgeColor;
            if (_bloatedCount > 0)
            {
                badgeText = $"{_bloatedCount} 个会话存在上下文膨胀";
                badgeColor = DarkPalette.WarningAmber;
            }
            else if (_filteredSessions.Count > 0)
            {
                badgeText = $"上下文健康 · {_filteredSessions.Count} 个会话";
                badgeColor = DarkPalette.CacheHigh;
            }
            else
            {
                badgeText = "暂无活跃会话";
                badgeColor = DarkPalette.TextMuted;
            }

            float badgeW;
            using (var badgeFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
            {
                float tw = g.MeasureString(badgeText, badgeFont, 260, StringFormat.GenericTypographic).Width;
                badgeW = tw + DarkPalette.Sf(20f, dpi);
                float badgeH = DarkPalette.Sf(23f, dpi);
                var badgeRect = new RectangleF(w - padX - badgeW, DarkPalette.Sf(9, dpi), badgeW, badgeH);

                using var bBg = new SolidBrush(DarkPalette.BadgeFill(badgeColor));
                using var bPen = new Pen(DarkPalette.WithAlpha(badgeColor, DarkPalette.Current.IsLight ? 85 : 95), 1f);
                using var bTxt = new SolidBrush(DarkPalette.ReadableText(badgeColor, bBg.Color));
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

                DarkPalette.FillRoundedRect(g, bBg, badgeRect, badgeH * 0.5f);
                DarkPalette.DrawRoundedRect(g, bPen, badgeRect, badgeH * 0.5f);
                g.DrawString(badgeText, badgeFont, bTxt, badgeRect, sfC);
            }

            float headerTextMaxW = Math.Max(120f, w - padX * 2f - badgeW - DarkPalette.Sf(12f, dpi));
            using (var titleFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold))
            using (var subFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var mutBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                string titleStr = "近期会话";
                float titleTop = DarkPalette.Sf(11f, dpi);
                float titleH = DarkPalette.Sf(20f, dpi);
                float titleMeasuredW = g.MeasureString(titleStr, titleFont, 280, StringFormat.GenericTypographic).Width + DarkPalette.Sf(6f, dpi);
                g.DrawString(titleStr, titleFont, titleBrush, new RectangleF(padX, titleTop, Math.Min(titleMeasuredW, headerTextMaxW), titleH), sfL);

                if (!string.IsNullOrWhiteSpace(_filterProjectLabel))
                {
                    string fText = $"工作区  {_filterProjectLabel}";
                    using var fFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold);
                    float maxFw = Math.Max(80f, w - padX - badgeW - DarkPalette.Sf(16f, dpi) - (padX + Math.Min(titleMeasuredW, headerTextMaxW) + DarkPalette.Sf(8f, dpi)));
                    float fw = Math.Min(Math.Min(DarkPalette.Sf(260f, dpi), maxFw), g.MeasureString(fText, fFont, int.MaxValue, StringFormat.GenericTypographic).Width + DarkPalette.Sf(42f, dpi));
                    float fx = padX + Math.Min(titleMeasuredW, headerTextMaxW) + DarkPalette.Sf(8f, dpi);
                    if (fw >= DarkPalette.Sf(68f, dpi))
                    {
                        float fh = DarkPalette.Sf(20f, dpi);
                        _clearFilterRect = new RectangleF(fx, titleTop, fw, fh);
                        using var fBg = new SolidBrush(_hoverClearFilter ? DarkPalette.SurfacePressed : DarkPalette.PillActiveBg);
                        using var fPen = new Pen(DarkPalette.PillActiveBorder, 1f);
                        using var fTxt = new SolidBrush(DarkPalette.PillActiveText);
                        using var sfFC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                        DarkPalette.FillRoundedRect(g, fBg, _clearFilterRect, fh * 0.5f);
                        DarkPalette.DrawRoundedRect(g, fPen, _clearFilterRect, fh * 0.5f);
                        float crossW = DarkPalette.Sf(21, dpi);
                    var field = RectangleF.FromLTRB(fx + DarkPalette.Sf(8, dpi), titleTop, fx + fw - crossW, titleTop + fh);
                    g.DrawString(fText, fFont, fTxt, field, sfFC);
                    g.DrawString("×", fFont, fTxt, new RectangleF(field.Right, titleTop, crossW, fh), sfFC);
                    }
                }

                string subStr = CompactEmpty
                    ? "有会话记录后，这里会显示各会话的上下文用量和预估费用。"
                    : "上下文显示最新状态，达到 70% 时提示。";
                g.DrawString(subStr, subFont, mutBrush, new RectangleF(padX, titleTop + titleH + DarkPalette.Sf(4f, dpi), headerTextMaxW, DarkPalette.Sf(18f, dpi)), sfL);
                if (_filteredSessions.Count > 0)
                {
                    using var costFont = DarkPalette.CreateUiPixelFont(12, dpi);
                    using var right = new StringFormat(StringFormat.GenericTypographic)
                        { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                    g.DrawString("预估费用", costFont, mutBrush, new RectangleF(w - padX - DarkPalette.Sf(88, dpi),
                        titleTop + titleH + DarkPalette.Sf(4, dpi), DarkPalette.Sf(88, dpi), DarkPalette.Sf(18, dpi)), right);
                }
            }

            if (CompactEmpty) return;

            using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sepPen, 1f, headerH, w - 1f, headerH);
            }

            // 2. 空状态
            if (_filteredSessions.Count == 0)
            {
                bool truncatedByGlobalWindow = !string.IsNullOrWhiteSpace(_filterProjectLabel)
                    && _selectedProjectSessionCount > 0
                    && _totalGlobalSessionCount >= 500;
                string emptyMsg = _activeToolFilter == ToolSource.Dsh
                    ? "dsh 通过 Magpie 代理与 Ledger 按日汇总记账，暂无单会话上下文窗口明细"
                    : (truncatedByGlobalWindow
                        ? $"该项目会话未落在全局最近 500 条活跃会话窗口内（共 {_selectedProjectSessionCount} 个会话，可缩小日期范围查看）"
                        : (!string.IsNullOrWhiteSpace(_filterProjectLabel)
                            ? $"工作区「{_filterProjectLabel}」在范围「{_rangeLabel}」内暂无可追踪的单会话明细"
                            : (_allSourcesUnavailable
                                ? "未检测到可用本地数据源，请先配置数据目录"
                                : $"当前范围（{_rangeLabel}）暂无可追踪的 Agent 会话记录")));

                using var eFont = DarkPalette.CreateUiPixelFont(11.2f, dpi, FontStyle.Regular);
                using var eBrush = new SolidBrush(DarkPalette.TextMuted);
                using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

                bool showGuides = _snapshot is not null && _activeToolFilter != ToolSource.Dsh && string.IsNullOrWhiteSpace(_filterProjectLabel);
                float msgY = showGuides ? headerH + DarkPalette.Sf(22f, dpi) : headerH;
                float msgH = showGuides ? DarkPalette.Sf(26f, dpi) : Math.Max(30f, h - headerH);
                g.DrawString(emptyMsg, eFont, eBrush, new RectangleF(padX, msgY, w - padX * 2f, msgH), sfC);

                if (showGuides)
                {
                    float btnH = DarkPalette.Sf(26f, dpi);
                    float btnGap = DarkPalette.Sf(10f, dpi);
                    string expandText = "扩大日期范围";
                    string sourcesText = "设置数据源";
                    float expandW = g.MeasureString(expandText, btnFont, 180, StringFormat.GenericTypographic).Width + DarkPalette.Sf(22f, dpi);
                    float sourcesW = g.MeasureString(sourcesText, btnFont, 180, StringFormat.GenericTypographic).Width + DarkPalette.Sf(22f, dpi);
                    float totalBtnW = expandW + btnGap + sourcesW;
                    float startBtnX = (w - totalBtnW) * 0.5f;
                    float btnY = headerH + DarkPalette.Sf(60f, dpi);

                    _emptyExpandBtnRect = new RectangleF(startBtnX, btnY, expandW, btnH);
                    _emptySourcesBtnRect = new RectangleF(_emptyExpandBtnRect.Right + btnGap, btnY, sourcesW, btnH);
                    PaintActionPill(g, _emptyExpandBtnRect, expandText, btnFont, isPrimary: !_allSourcesUnavailable, _hoverEmptyExpandBtn, dpi);
                    PaintActionPill(g, _emptySourcesBtnRect, sourcesText, btnFont, isPrimary: _allSourcesUnavailable, _hoverEmptySourcesBtn, dpi);
                }

                return;
            }

            // 3. 会话行列表
            float cardRad = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
            using var clipPath = DarkPalette.CreateRoundedRect(cardRect, cardRad);
            GraphicsState clipState = g.Save();
            g.SetClip(clipPath);

            DateTimeOffset nowLocal = DateTimeOffset.Now;
            RectangleF visibleBounds = ScrollPerformanceHelper.GetVisibleLocalBounds(this, e.ClipRectangle);
            using var sessionTitleFont = DarkPalette.CreateUiPixelFont(14, dpi, FontStyle.Bold);
            using var titleFormat = TitleFormat();
            for (int i = 0; i < _rowHitBoxes.Count; i++)
            {
                var (rowRect, sess) = _rowHitBoxes[i];
                float ry = rowRect.Y;

                if (rowRect.Bottom < visibleBounds.Top || rowRect.Top > visibleBounds.Bottom)
                {
                    continue;
                }

                if (i == _hoveredRow)
                {
                    using var hovBrush = new SolidBrush(DarkPalette.SurfaceHover);
                    g.FillRectangle(hovBrush, rowRect);
                }

                if (i > 0)
                {
                    using var linePen = new Pen(DarkPalette.BorderSubtle, 1f);
                    g.DrawLine(linePen, padX, ry, w - padX, ry);
                }

                PaintSessionRow(g, rowRect, sess, columns, sessionTitleFont, titleFormat, nowLocal, dpi);
            }

            if (_filteredSessions.Count > DefaultVisibleSessions)
            {
                float btnAreaTop = _rowHitBoxes[^1].Rect.Bottom;
                using var sep = new Pen(DarkPalette.BorderSubtle, 1f);
                g.DrawLine(sep, padX, btnAreaTop, w - padX, btnAreaTop);

                string btnText = _showAllSessions
                    ? $"收起其余 {_filteredSessions.Count - DefaultVisibleSessions} 个会话"
                    : $"展开全部 {_filteredSessions.Count} 个会话";
                using var btnFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
                float tw = g.MeasureString(btnText, btnFont, 320, StringFormat.GenericTypographic).Width;
                float btnW = tw + DarkPalette.Sf(24f, dpi);
                float btnH = DarkPalette.Sf(26f, dpi);
                _toggleSessionsBtnRect = new RectangleF((w - btnW) * 0.5f, btnAreaTop + DarkPalette.Sf(8f, dpi), btnW, btnH);

                PaintActionPill(g, _toggleSessionsBtnRect, btnText, btnFont, isPrimary: false, _hoverToggleSessions, dpi);
            }

            g.Restore(clipState);
        }

        private static void PaintSessionRow(Graphics g, RectangleF row, SessionSummary s,
            SessionColumns columns, Font titleFont, StringFormat titleFormat, DateTimeOffset nowLocal, int dpi)
        {
            float S(float v) => DarkPalette.Sf(v, dpi);
            float left = row.Left + S(Gutter);
            float x = left + S(TagWidth + TagGap);
            float topY = row.Top + S(12);
            float maxW = columns.TitleWidth;
            float titleH = row.Height - columns.OtherHeight(dpi);
            float costX = row.Right - S(Gutter) - columns.CostWidth;
            float gaugeX = costX - S(16) - columns.GaugeWidth;
            float gaugeY = columns.Narrow ? row.Bottom - S(43) : row.Top + (row.Height - S(31)) / 2;
            PaintSessionContextGauge(g, gaugeX, gaugeY, columns.GaugeWidth, s, dpi);
            PaintSessionCostColumn(g, costX, gaugeY, columns.CostWidth, s, dpi);

            Color toolColor = DarkPalette.GetToolColor(s.Tool);
            string toolTag = DarkPalette.GetToolShortCode(s.Tool);
            using (var tagFont = DarkPalette.CreateMonoPixelFont(12, dpi, FontStyle.Bold))
            {
                var tagRect = new RectangleF(left, topY + S(1), S(TagWidth), S(18));

                using var tBg = new SolidBrush(DarkPalette.BadgeFill(toolColor));
                using var tPen = new Pen(DarkPalette.WithAlpha(toolColor, DarkPalette.Current.IsLight ? 80 : 100), 1f);
                using var tTxt = new SolidBrush(DarkPalette.ReadableText(toolColor, tBg.Color));
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

                DarkPalette.FillRoundedRect(g, tBg, tagRect, DarkPalette.Sf(4f, dpi));
                DarkPalette.DrawRoundedRect(g, tPen, tagRect, DarkPalette.Sf(4f, dpi));
                g.DrawString(toolTag, tagFont, tTxt, tagRect, sfC);
            }
            using var titleBrush = new SolidBrush(DarkPalette.TextPrimary);
            // 让中等长度的标题末行不至于只剩一两个字。仅在全部字符仍放得下时收窄。
            float wrapW = maxW;
            if (titleH > S(28) && titleH <= S(96))
            {
                float balanced = maxW * .88f;
                g.MeasureString(s.Title, titleFont, new SizeF(balanced, titleH), titleFormat, out int fit, out _);
                if (fit == s.Title.Length) wrapW = balanced;
            }
            g.DrawString(s.Title, titleFont, titleBrush, new RectangleF(x, topY, wrapW, titleH), titleFormat);

            float line2Y = topY + titleH + S(5);
            float line2H = S(19);
            using var metaFont = DarkPalette.CreateUiPixelFont(13, dpi);
            using var secBrush = new SolidBrush(DarkPalette.TextSecondary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var liveBrush = new SolidBrush(DarkPalette.Current.IsLight ? DarkPalette.CacheHigh : DarkPalette.LiveGreen);
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            string timeStr = FormatRelativeTime(s.LastActivityAt, s.IsActiveNow, nowLocal);
            string prefix = $"{s.WorkspaceName}  ·  {s.ModelName}";

            float timeW = g.MeasureString(timeStr, metaFont, 140, StringFormat.GenericTypographic).Width + DarkPalette.Sf(4f, dpi);
            float dotReserve = s.IsActiveNow ? DarkPalette.Sf(10f, dpi) : 0f;
            float prefixMaxW = Math.Max(40f, maxW - timeW - dotReserve - DarkPalette.Sf(4f, dpi));
            float measuredPrefixW = g.MeasureString(prefix, metaFont, int.MaxValue, sfL).Width;
            float drawPrefixW = Math.Min(measuredPrefixW + DarkPalette.Sf(10f, dpi), prefixMaxW);

            g.DrawString(prefix, metaFont, secBrush, new RectangleF(x, line2Y, prefixMaxW, line2H), sfL);

            float tx = x + drawPrefixW;
            if (s.IsActiveNow)
            {
                float d = DarkPalette.Sf(5.5f, dpi);
                using var b = new SolidBrush(DarkPalette.LiveGreen);
                g.FillEllipse(b, tx, line2Y + (line2H - d) * 0.5f, d, d);
                tx += d + DarkPalette.Sf(4f, dpi);
            }

            g.DrawString(timeStr, metaFont, s.IsActiveNow ? liveBrush : mutBrush, new RectangleF(tx, line2Y, Math.Max(20f, x + maxW - tx), line2H), sfL);
        }

        private static void PaintSessionContextGauge(Graphics g, float x, float topY, float width, SessionSummary s, int dpi)
        {
            bool hasCtx = s.LastContextTokens > 0 && s.ContextWindowTokens > 0;
            double rawRatio = hasCtx ? (double)s.LastContextTokens / s.ContextWindowTokens : 0.0;
            int rawPct = hasCtx ? (int)Math.Round(rawRatio * 100.0) : 0;
            bool exceedsWindow = hasCtx && s.LastContextTokens > s.ContextWindowTokens;

            float row1H = DarkPalette.Sf(19f, dpi);
            using var lblFont = DarkPalette.CreateUiPixelFont(12.5f, dpi, FontStyle.Regular);
            using var valFont = DarkPalette.CreateMonoPixelFont(13f, dpi, (s.IsContextBloated || exceedsWindow) ? FontStyle.Bold : FontStyle.Regular);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var valBrush = new SolidBrush(DarkPalette.ReadableText(exceedsWindow ? DarkPalette.DangerRed : (s.IsContextBloated ? DarkPalette.WarningAmber : DarkPalette.TextSecondary), DarkPalette.SurfaceHover));
            using var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            // 超出估算/观测窗口时如实显示真实百分比（如 232%），绝不伪造 100%
            string source = s.ContextWindowObserved ? "实测" : "估算";
            if (exceedsWindow) source = $"超出{source}";
            string leftLabel = hasCtx ? $"上下文  ·  {source}" : "上下文未报告";
            if (hasCtx && s.IsContextBloated && !exceedsWindow) leftLabel = $"上下文偏高  ·  {source}";
            string rightLabel = hasCtx
                ? $"{FormatContextK(s.LastContextTokens)} / {FormatContextK(s.ContextWindowTokens)}   {rawPct}%"
                : $"{s.Calls:N0} 次调用";
            float rightW = g.MeasureString(rightLabel, valFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(5, dpi);
            float availableW = width - rightW;
            if (hasCtx && g.MeasureString(leftLabel, lblFont, int.MaxValue, sfMeasure).Width > availableW)
                leftLabel = source;
            g.DrawString(leftLabel, lblFont, s.IsContextBloated ? valBrush : mutBrush, new RectangleF(x, topY, Math.Max(1, availableW), row1H), sfL);
            g.DrawString(rightLabel, valFont, valBrush, new RectangleF(x, topY, width, row1H), sfR);

            // 进度条（视觉填充宽度单独截断到 100%，上方文字保留真实比例）
            float barY = topY + row1H + DarkPalette.Sf(6f, dpi);
            float barH = DarkPalette.Sf(6f, dpi);
            var trackRect = new RectangleF(x, barY, width, barH);
            float radius = barH * 0.5f;

            using (var trackBrush = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, trackBrush, trackRect, radius);
            }

            if (hasCtx && rawRatio > 0.001)
            {
                float fillW = Math.Max(barH, width * (float)Math.Clamp(rawRatio, 0.0, 1.0));
                var fillRect = new RectangleF(x, barY, Math.Min(width, fillW), barH);

                Color cStart;
                Color cEnd;
                if (exceedsWindow)
                {
                    cStart = DarkPalette.DangerRed;
                    cEnd = Color.FromArgb(0xFB, 0x71, 0x85);
                }
                else if (s.IsContextBloated)
                {
                    cStart = Color.FromArgb(0xF5, 0x9E, 0x0B);
                    cEnd = Color.FromArgb(0xFB, 0x92, 0x3C);
                }
                else if (DarkPalette.Current.ShowHudCorners)
                {
                    cStart = DarkPalette.ToolCodex;
                    cEnd = DarkPalette.CyanAccent;
                }
                else
                {
                    cStart = DarkPalette.ToolAntigravity;
                    cEnd = DarkPalette.CyanAccent;
                }

                using var grad = new LinearGradientBrush(
                    new PointF(fillRect.Left, fillRect.Top),
                    new PointF(fillRect.Right + 1f, fillRect.Top),
                    cStart,
                    cEnd);
                DarkPalette.FillRoundedRect(g, grad, fillRect, radius);
            }
        }

        private static void PaintSessionCostColumn(Graphics g, float x, float topY, float width, SessionSummary s, int dpi)
        {
            using var costFont = DarkPalette.CreateMonoPixelFont(13f, dpi, FontStyle.Bold);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            g.DrawString(FormatUsdCompact(s.EstimatedCostUsd), costFont, priBrush, new RectangleF(x, topY, width, DarkPalette.Sf(18f, dpi)), sfR);
        }

        private static string FormatContextK(long tokens)
        {
            if (tokens >= 1_000_000L)
            {
                double m = tokens / 1_000_000.0;
                return m == Math.Floor(m) ? $"{m:0}M" : $"{m:0.0}M";
            }

            if (tokens >= 1_000L)
            {
                double k = tokens / 1_000.0;
                return k >= 100.0 ? $"{k:0}k" : $"{k:0.0}k";
            }

            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatRelativeTime(DateTimeOffset lastActivity, bool isActiveNow, DateTimeOffset nowLocal)
        {
            if (isActiveNow)
            {
                return "活跃中 · 刚刚";
            }

            TimeSpan diff = nowLocal - lastActivity.ToLocalTime();
            if (diff.TotalMinutes < 1.0)
            {
                return "刚刚";
            }

            if (diff.TotalMinutes < 60.0)
            {
                return $"{(int)Math.Floor(diff.TotalMinutes)} 分钟前";
            }

            if (diff.TotalHours < 24.0)
            {
                return $"{(int)Math.Floor(diff.TotalHours)} 小时前";
            }

            if (diff.TotalDays < 7.0)
            {
                return $"{(int)Math.Floor(diff.TotalDays)} 天前";
            }

            return lastActivity.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
    }

    // ==================== 自绘极简垂直滚动条 ====================

    private sealed class ProjectsSlimScrollBar : Control
    {
        private int _contentHeight;
        private int _viewportHeight;
        private int _scrollOffset;
        private bool _hovered;
        private bool _dragging;
        private int _dragStartY;
        private int _dragStartOffset;

        public event Action<int>? ScrollChanged;

        public ProjectsSlimScrollBar()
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
            _scrollOffset = Math.Max(0, scrollOffset);
            Invalidate();
        }

        private RectangleF GetThumbRect()
        {
            int dpi = DeviceDpi;
            float trackPad = DarkPalette.Sf(4f, dpi);
            float trackH = Math.Max(20f, Height - trackPad * 2f);
            float minThumbH = Math.Min(trackH, DarkPalette.Sf(36f, dpi));
            float thumbH = Math.Clamp(trackH * (_viewportHeight / (float)_contentHeight), minThumbH, trackH);
            int maxScroll = Math.Max(1, _contentHeight - _viewportHeight);
            float ratio = Math.Clamp(_scrollOffset / (float)maxScroll, 0f, 1f);
            float thumbY = trackPad + (trackH - thumbH) * ratio;
            float thumbW = DarkPalette.Sf(_hovered || _dragging ? 6.5f : 5f, dpi);
            float thumbX = (Width - thumbW) * 0.5f;
            return new RectangleF(thumbX, thumbY, thumbW, thumbH);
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
            if (!_dragging)
            {
                _hovered = false;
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

            RectangleF thumb = GetThumbRect();
            if (e.Y >= thumb.Top && e.Y <= thumb.Bottom)
            {
                _dragging = true;
                _dragStartY = e.Y;
                _dragStartOffset = _scrollOffset;
                Capture = true;
                Invalidate();
            }
            else
            {
                int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
                float ratio = Math.Clamp((e.Y - thumb.Height * 0.5f) / Math.Max(1f, Height - thumb.Height), 0f, 1f);
                ScrollChanged?.Invoke((int)Math.Round(maxScroll * ratio));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging)
            {
                return;
            }

            RectangleF thumb = GetThumbRect();
            int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
            float trackSpan = Math.Max(1f, Height - DarkPalette.Sf(8f, DeviceDpi) - thumb.Height);
            int dy = e.Y - _dragStartY;
            int target = _dragStartOffset + (int)Math.Round(dy / trackSpan * maxScroll);
            ScrollChanged?.Invoke(Math.Clamp(target, 0, maxScroll));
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

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_contentHeight <= _viewportHeight)
            {
                return;
            }

            DarkPalette.ConfigureHighQuality(e.Graphics);
            RectangleF thumb = GetThumbRect();
            Color col = _dragging
                ? DarkPalette.Accent
                : _hovered
                    ? DarkPalette.WithAlpha(DarkPalette.TextSecondary, 175)
                    : DarkPalette.Current.ShowHudCorners
                        ? DarkPalette.WithAlpha(DarkPalette.Accent, 130)
                        : DarkPalette.WithAlpha(DarkPalette.TextMuted, 115);
            using var brush = new SolidBrush(col);
            DarkPalette.FillRoundedRect(e.Graphics, brush, thumb, thumb.Width * 0.5f);
        }
    }
}
