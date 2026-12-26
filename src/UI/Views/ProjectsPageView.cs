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
/// 上半区展示跨工具自动合并的工作区 / 项目算力归因卡片（支持点击联动筛选下方会话），
/// 下半区展示活跃与近期 Agent 会话列表及真实单轮上下文窗口占用与膨胀预警。
/// </summary>
public sealed class ProjectsPageView : Panel
{
    private readonly ProjectsGridSection _projectsSection;
    private readonly SessionsListCard _sessionsCard;
    private readonly ProjectsSlimScrollBar _scrollBar;
    private readonly FloatingToastPopup _toastPopup;

    private TokenSnapshot? _snapshot;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private string? _selectedWorkspaceKey; // null 表示全部，空串表示未关联工作区
    private string? _selectedProjectLabel;
    private bool _showAllProjects;
    private int _scrollOffset;
    private int _contentHeight;
    private double _wheelRemainder;
    private bool _layoutSuspended;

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

        _sessionsCard = new SessionsListCard(sharedToolTip);
        _sessionsCard.ClearFilterClicked += ClearProjectFilter;
        _sessionsCard.WorkspaceCopyRequested += CopyWorkspacePath;
        _sessionsCard.ExpandToggleClicked += () => LayoutSections();

        _scrollBar = new ProjectsSlimScrollBar { Visible = false };
        _scrollBar.ScrollChanged += SetScrollOffset;
        _toastPopup = new FloatingToastPopup();

        Controls.AddRange([_scrollBar, _projectsSection, _sessionsCard]);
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

    public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode)
    {
        _snapshot = snap;
        _unitMode = unitMode;

        // 若当前选中的工作区在新快照中已不存在，则自动清空筛选
        if (_selectedWorkspaceKey is not null)
        {
            var projs = snap?.Analytics?.ProjectList;
            bool exists = projs is not null && projs.Any(p =>
                string.Equals(p.WorkspacePath, _selectedWorkspaceKey, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                _selectedWorkspaceKey = null;
                _selectedProjectLabel = null;
            }
        }

        _layoutSuspended = true;
        try
        {
            _projectsSection.UpdateData(snap, unitMode, _selectedWorkspaceKey, _showAllProjects);
            _sessionsCard.UpdateData(snap, unitMode, _selectedWorkspaceKey, _selectedProjectLabel);
        }
        finally
        {
            _layoutSuspended = false;
        }

        LayoutSections();
    }

    public void ApplyTheme()
    {
        _projectsSection.Invalidate();
        _sessionsCard.Invalidate();
        _scrollBar.Invalidate();
        _toastPopup.RefreshTheme();
        Invalidate(true);
    }

    public void ScrollToTop() => SetScrollOffset(0);

    public void ScrollToSessionsTop()
    {
        LayoutSections();
        int target = Math.Max(0, _projectsSection.Height + DarkPalette.S(16f, DeviceDpi) - DarkPalette.S(6f, DeviceDpi));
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
        bool narrow = _sessionsCard.Width < DarkPalette.S(820f, dpi);
        int headerH = DarkPalette.S(narrow ? 68f : 60f, dpi);
        int rowH = DarkPalette.S(narrow ? 98f : 68f, dpi);
        int sessionsTop = _projectsSection.Height + DarkPalette.S(16f, dpi);
        int target = Math.Max(0, sessionsTop + headerH + Math.Max(0, idx - 1) * rowH);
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
        if (_selectedWorkspaceKey is not null &&
            string.Equals(_selectedWorkspaceKey, project.WorkspacePath, StringComparison.OrdinalIgnoreCase))
        {
            ClearProjectFilter();
            return;
        }

        _selectedWorkspaceKey = project.WorkspacePath;
        _selectedProjectLabel = project.ProjectName;
        _projectsSection.SetSelectedWorkspace(_selectedWorkspaceKey);
        _sessionsCard.UpdateData(_snapshot, _unitMode, _selectedWorkspaceKey, _selectedProjectLabel);
        LayoutSections();
    }

    private void ClearProjectFilter()
    {
        _selectedWorkspaceKey = null;
        _selectedProjectLabel = null;
        _projectsSection.SetSelectedWorkspace(null);
        _sessionsCard.UpdateData(_snapshot, _unitMode, null, null);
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
        int gap = DarkPalette.S(16f, DeviceDpi);
        int y0 = -_scrollOffset;
        int y1 = y0 + _projectsSection.Height + gap;

        Span<(Control Child, int Top)> moves =
        [
            (_projectsSection, y0),
            (_sessionsCard, y1)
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
        int gap = DarkPalette.S(16f, dpi);
        int scrollW = DarkPalette.S(12f, dpi);
        int bottomPad = DarkPalette.S(10f, dpi);

        // 先按无滚动条试算高度
        int projH = _projectsSection.ComputeRequiredHeight(w, dpi);
        int sessH = _sessionsCard.ComputeRequiredHeight(w, dpi);
        int totalH = projH + gap + sessH + bottomPad;

        bool needScroll = totalH > h;
        int contentW = needScroll ? Math.Max(320, w - scrollW - DarkPalette.S(4f, dpi)) : w;
        if (needScroll)
        {
            projH = _projectsSection.ComputeRequiredHeight(contentW, dpi);
            sessH = _sessionsCard.ComputeRequiredHeight(contentW, dpi);
            totalH = projH + gap + sessH + bottomPad;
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
        _projectsSection.Bounds = new Rectangle(0, y, contentW, projH);
        y += projH + gap;
        _sessionsCard.Bounds = new Rectangle(0, y, contentW, sessH);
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

    // ==================== 上半区：工作区 / 项目算力归因 Bento 网格 ====================

    private sealed class ProjectsGridSection : Control
    {
        private const int DefaultVisibleCount = 8;

        private readonly ThemedToolTip _toolTip;
        private readonly List<(RectangleF Rect, ProjectSummary Project)> _cardHitBoxes = [];
        private RectangleF _toggleBtnRect = RectangleF.Empty;

        private IReadOnlyList<ProjectSummary> _projects = Array.Empty<ProjectSummary>();
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private string? _selectedWorkspaceKey;
        private bool _showAll;
        private int _hoveredIndex = -1;
        private bool _hoverToggleBtn;
        private string _lastToolTipKey = string.Empty;

        public event Action<ProjectSummary>? ProjectClicked;
        public event Action<string>? WorkspaceCopyRequested;
        public event Action? ExpandToggleClicked;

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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, string? selectedWorkspaceKey, bool showAll)
        {
            _projects = snap?.Analytics?.ProjectList ?? Array.Empty<ProjectSummary>();
            _unitMode = unitMode;
            _selectedWorkspaceKey = selectedWorkspaceKey;
            _showAll = showAll;
            _hoveredIndex = -1;
            Invalidate();
        }

        public void SetSelectedWorkspace(string? key)
        {
            _selectedWorkspaceKey = key;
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
                return headerH + DarkPalette.S(92f, dpi);
            }

            int cols = ResolveColumnCount(availableWidth, dpi);
            int rows = (visibleCount + cols - 1) / cols;
            int cardH = DarkPalette.S(126f, dpi);
            int gap = DarkPalette.S(12f, dpi);
            int toggleH = _projects.Count > DefaultVisibleCount ? DarkPalette.S(32f, dpi) : 0;

            return headerH + rows * cardH + Math.Max(0, rows - 1) * gap + toggleH;
        }

        private static int ResolveColumnCount(int width, int dpi)
        {
            if (width >= DarkPalette.S(960f, dpi))
            {
                return 4;
            }

            if (width >= DarkPalette.S(560f, dpi))
            {
                return 2;
            }

            return 1;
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
            Cursor = (hitIdx >= 0 || hitToggle) ? Cursors.Hand : Cursors.Default;

            if (hitIdx != _hoveredIndex || hitToggle != _hoverToggleBtn)
            {
                _hoveredIndex = hitIdx;
                _hoverToggleBtn = hitToggle;
                Invalidate();
            }

            if (hitIdx >= 0)
            {
                var p = _cardHitBoxes[hitIdx].Project;
                string key = p.WorkspacePath + "|" + p.TotalTokens;
                if (!string.Equals(key, _lastToolTipKey, StringComparison.Ordinal))
                {
                    _lastToolTipKey = key;
                    string pathLine = string.IsNullOrEmpty(p.WorkspacePath) ? p.DisplayPath : p.WorkspacePath;
                    string split = BuildToolSplitTip(p, _unitMode);
                    string tip =
                        $"{p.ProjectName}\n"
                        + $"路径：{pathLine}\n"
                        + $"累计消耗：{p.TotalTokens:N0} tokens（{p.Calls:N0} 次调用）\n"
                        + $"缓存命中率：{TokenAggregatorService.FormatPercent(p.CacheHitRate)} · 估算 {ModelPricingService.FormatUsd(p.EstimatedCostUsd)}\n"
                        + $"{split}\n"
                        + "点击卡片筛选下方会话 · 双击复制工作区路径";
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
            if (_hoveredIndex != -1 || _hoverToggleBtn)
            {
                _hoveredIndex = -1;
                _hoverToggleBtn = false;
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

            // 1. 分区标题行
            using var titleFont = DarkPalette.CreateUiPixelFont(13.2f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Regular);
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
                FormatFlags = StringFormatFlags.NoWrap
            };

            string titleText = "工作区 / 项目算力归因";
            float titleW = g.MeasureString(titleText, titleFont, 320, StringFormat.GenericTypographic).Width + DarkPalette.Sf(8f, dpi);
            g.DrawString(titleText, titleFont, titleBrush, new RectangleF(0, 0, titleW, headerH - DarkPalette.Sf(4f, dpi)), sfLeft);

            string hintText = w >= DarkPalette.S(760f, dpi)
                ? $"自动关联本地工作区目录与 Agent 会话 · 共 {_projects.Count} 项（点击卡片可联动筛选）"
                : $"共 {_projects.Count} 个工作区 · 点击卡片筛选";
            g.DrawString(hintText, subFont, mutBrush, new RectangleF(titleW, 0, Math.Max(40f, w - titleW), headerH - DarkPalette.Sf(4f, dpi)), sfRight);

            // 2. 空状态
            if (_projects.Count == 0)
            {
                var emptyRect = new RectangleF(0.5f, headerH + 0.5f, w - 1f, DarkPalette.S(84f, dpi));
                DarkPalette.PaintBentoCard(g, emptyRect, dpi);
                using var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("当前时间范围暂无工作区算力记录", subFont, mutBrush, emptyRect, sfCenter);
                return;
            }

            // 3. 响应式 Bento 项目卡片网格（跳过滚出视口的不可见卡片，同时完整维护命中盒）
            int visibleCount = _showAll ? _projects.Count : Math.Min(_projects.Count, DefaultVisibleCount);
            int cols = ResolveColumnCount(w, dpi);
            float gap = DarkPalette.Sf(12f, dpi);
            float cardW = (w - gap * (cols - 1)) / cols;
            float cardH = DarkPalette.Sf(126f, dpi);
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

                bool isSelected = _selectedWorkspaceKey is not null &&
                    string.Equals(_selectedWorkspaceKey, proj.WorkspacePath, StringComparison.OrdinalIgnoreCase);
                bool isHovered = i == _hoveredIndex;

                PaintProjectCard(g, rect, proj, isHovered, isSelected, dpi);
            }

            // 4. 展开 / 收起全部按钮（仅在项目超过 8 个时出现）
            if (_projects.Count > DefaultVisibleCount)
            {
                int rows = (visibleCount + cols - 1) / cols;
                float btnY = headerH + rows * cardH + Math.Max(0, rows - 1) * gap + DarkPalette.Sf(8f, dpi);
                string btnText = _showAll
                    ? $"收起其余 {_projects.Count - DefaultVisibleCount} 个项目"
                    : $"展开全部 {_projects.Count} 个工作区项目";

                using var btnFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Regular);
                float tw = g.MeasureString(btnText, btnFont, 320, StringFormat.GenericTypographic).Width;
                float btnW = tw + DarkPalette.Sf(24f, dpi);
                float btnH = DarkPalette.Sf(24f, dpi);
                _toggleBtnRect = new RectangleF((w - btnW) * 0.5f, btnY, btnW, btnH);

                using var bg = new SolidBrush(_hoverToggleBtn ? DarkPalette.SubtleHover : DarkPalette.SubtleBg);
                using var pen = new Pen(_hoverToggleBtn ? DarkPalette.BorderHover : DarkPalette.Border, 1f);
                using var txt = new SolidBrush(_hoverToggleBtn ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

                float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
                DarkPalette.FillRoundedRect(g, bg, _toggleBtnRect, r);
                DarkPalette.DrawRoundedRect(g, pen, _toggleBtnRect, r);
                g.DrawString(btnText, btnFont, txt, _toggleBtnRect, sfC);
            }
        }

        private void PaintProjectCard(
            Graphics g,
            RectangleF rect,
            ProjectSummary proj,
            bool isHovered,
            bool isSelected,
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

            // 右上：缓存效率分胶囊
            bool hasIn = proj.TotalInputTokens > 0;
            string effText = hasIn ? $"效率 {proj.EfficiencyScore}%" : "效率 --";
            Color effColor = DarkPalette.GetCacheRateColor(proj.CacheHitRate, hasIn);

            float pillW;
            using (var pillFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold))
            {
                float textW = g.MeasureString(effText, pillFont, 120, StringFormat.GenericTypographic).Width;
                pillW = textW + DarkPalette.Sf(14f, dpi);
                float pillH = DarkPalette.Sf(19f, dpi);
                var pillRect = new RectangleF(rect.Right - padX - pillW, rect.Y + padTop, pillW, pillH);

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
            float nameMaxW = Math.Max(30f, rect.Right - padX - pillW - DarkPalette.Sf(8f, dpi) - nameX);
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
                g.DrawString(proj.ProjectName, nameFont, nameBrush, new RectangleF(nameX, titleRowY, nameMaxW, titleRowH), sfName);
            }

            // 第二行：紧凑工作区路径
            float pathY = titleRowY + titleRowH + DarkPalette.Sf(4f, dpi);
            float pathH = DarkPalette.Sf(16f, dpi);
            string displayPath = string.IsNullOrWhiteSpace(proj.DisplayPath) ? "未关联工作区" : proj.DisplayPath;
            using (var pathFont = ContainsNonAscii(displayPath)
                ? DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Regular)
                : DarkPalette.CreateMonoPixelFont(9.8f, dpi, FontStyle.Regular))
            using (var pathBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfPath = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.DrawString(displayPath, pathFont, pathBrush, new RectangleF(rect.X + padX, pathY, innerW, pathH), sfPath);
            }

            // 细分隔线
            float divY = rect.Bottom - DarkPalette.Sf(54f, dpi);
            using (var divPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(divPen, rect.X + padX, divY, rect.Right - padX, divY);
            }

            // 底部左侧：累计消耗 + 大号数值
            float footTop = divY + DarkPalette.Sf(6f, dpi);
            using (var lblFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular))
            using (var lblBrush = new SolidBrush(DarkPalette.TextMuted))
            using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString("累计消耗", lblFont, lblBrush, new RectangleF(rect.X + padX, footTop, DarkPalette.Sf(80f, dpi), DarkPalette.Sf(13f, dpi)), sfL);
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

            // 底部右侧：估算美元 + 会话数/调用数
            string costText = ModelPricingService.FormatUsd(proj.EstimatedCostUsd);
            string countText = proj.SessionCount > 0
                ? $"{proj.SessionCount} 个会话"
                : $"{proj.Calls:N0} 次调用";
            using (var costFont = DarkPalette.CreateMonoPixelFont(11.2f, dpi, FontStyle.Bold))
            using (var cntFont = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Regular))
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

    // ==================== 下半区：活跃与近期 Agent 会话 Bento 卡 ====================

    private sealed class SessionsListCard : Control
    {
        private const int DefaultVisibleSessions = 30;

        private readonly ThemedToolTip _toolTip;
        private readonly List<(RectangleF Rect, SessionSummary Session)> _rowHitBoxes = [];
        private RectangleF _clearFilterRect = RectangleF.Empty;
        private RectangleF _toggleSessionsBtnRect = RectangleF.Empty;

        private IReadOnlyList<SessionSummary> _filteredSessions = Array.Empty<SessionSummary>();
        private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
        private ToolSource? _activeToolFilter;
        private string? _filterProjectLabel;
        private bool _showAllSessions;
        private int _bloatedCount;
        private int _hoveredRow = -1;
        private bool _hoverClearFilter;
        private bool _hoverToggleSessions;
        private string _lastToolTipId = string.Empty;

        public event Action? ClearFilterClicked;
        public event Action<string>? WorkspaceCopyRequested;
        public event Action? ExpandToggleClicked;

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

        public void UpdateData(TokenSnapshot? snap, TokenUnitMode unitMode, string? workspaceFilterKey, string? filterProjectLabel)
        {
            _unitMode = unitMode;
            _activeToolFilter = snap?.ToolFilter;
            _filterProjectLabel = filterProjectLabel;

            var allSessions = snap?.Analytics?.SessionList ?? Array.Empty<SessionSummary>();
            if (workspaceFilterKey is null)
            {
                _filteredSessions = allSessions;
            }
            else
            {
                var list = new List<SessionSummary>();
                for (int i = 0; i < allSessions.Count; i++)
                {
                    if (string.Equals(allSessions[i].WorkspacePath, workspaceFilterKey, StringComparison.OrdinalIgnoreCase))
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

        public int ComputeRequiredHeight(int availableWidth, int dpi)
        {
            bool narrow = availableWidth < DarkPalette.S(820f, dpi);
            int headerH = DarkPalette.S(narrow ? 68f : 60f, dpi);
            if (_filteredSessions.Count == 0)
            {
                return headerH + DarkPalette.S(96f, dpi);
            }

            int visibleCount = _showAllSessions
                ? _filteredSessions.Count
                : Math.Min(_filteredSessions.Count, DefaultVisibleSessions);
            int rowH = DarkPalette.S(narrow ? 98f : 68f, dpi);
            int toggleH = _filteredSessions.Count > DefaultVisibleSessions ? DarkPalette.S(42f, dpi) : 0;
            return headerH + visibleCount * rowH + toggleH + DarkPalette.S(6f, dpi);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            bool hitClear = !_clearFilterRect.IsEmpty && _clearFilterRect.Contains(e.Location);
            bool hitToggle = !_toggleSessionsBtnRect.IsEmpty && _toggleSessionsBtnRect.Contains(e.Location);
            int hitRow = -1;
            for (int i = 0; i < _rowHitBoxes.Count; i++)
            {
                if (_rowHitBoxes[i].Rect.Contains(e.Location))
                {
                    hitRow = i;
                    break;
                }
            }

            Cursor = (hitClear || hitToggle || hitRow >= 0) ? Cursors.Hand : Cursors.Default;

            if (hitRow != _hoveredRow || hitClear != _hoverClearFilter || hitToggle != _hoverToggleSessions)
            {
                _hoveredRow = hitRow;
                _hoverClearFilter = hitClear;
                _hoverToggleSessions = hitToggle;
                Invalidate();
            }

            if (hitRow >= 0)
            {
                var s = _rowHitBoxes[hitRow].Session;
                if (!string.Equals(s.SessionId, _lastToolTipId, StringComparison.Ordinal))
                {
                    _lastToolTipId = s.SessionId;
                    string path = string.IsNullOrEmpty(s.WorkspacePath) ? "未关联工作区" : s.WorkspacePath;
                    string ctxInfo = s.LastContextTokens > 0 && s.ContextWindowTokens > 0
                        ? $"{FormatContextK(s.LastContextTokens)} / {FormatContextK(s.ContextWindowTokens)} ({Math.Round(s.ContextOccupancy * 100.0):0}%)"
                        : "暂无单轮上下文采样";
                    string tip =
                        $"{s.Title}\n"
                        + $"工具：{DarkPalette.GetToolDisplayName(s.Tool)} · 模型：{s.ModelName}\n"
                        + $"工作区：{path}\n"
                        + $"累计消耗：{s.TotalTokens:N0} tokens（{s.Calls:N0} 次调用 · 缓存 {TokenAggregatorService.FormatPercent(s.CacheHitRate)}）\n"
                        + $"最近上下文窗口：{ctxInfo}\n"
                        + $"估算费用：{ModelPricingService.FormatUsd(s.EstimatedCostUsd)}（缓存已省 {ModelPricingService.FormatUsd(s.CacheSavedUsd)}）\n"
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
            if (_hoveredRow != -1 || _hoverClearFilter || _hoverToggleSessions)
            {
                _hoveredRow = -1;
                _hoverClearFilter = false;
                _hoverToggleSessions = false;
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
            if (e.Button == MouseButtons.Left)
            {
                if (!_clearFilterRect.IsEmpty && _clearFilterRect.Contains(e.Location))
                {
                    ClearFilterClicked?.Invoke();
                    return;
                }

                if (!_toggleSessionsBtnRect.IsEmpty && _toggleSessionsBtnRect.Contains(e.Location))
                {
                    _showAllSessions = !_showAllSessions;
                    ExpandToggleClicked?.Invoke();
                    Invalidate();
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
            int h = ClientSize.Height;
            bool narrow = w < DarkPalette.S(820f, dpi);

            _rowHitBoxes.Clear();
            _clearFilterRect = RectangleF.Empty;
            _toggleSessionsBtnRect = RectangleF.Empty;

            var cardRect = new RectangleF(0.5f, 0.5f, w - 1f, h - 1f);
            DarkPalette.PaintBentoCard(g, cardRect, dpi);

            float padX = DarkPalette.Sf(18f, dpi);
            float headerH = DarkPalette.Sf(narrow ? 68f : 60f, dpi);

            // 1. 卡片头部：左标题与说明 + 右膨胀告警/健康状态胶囊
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
            using (var badgeFont = DarkPalette.CreateUiPixelFont(10.5f, dpi, FontStyle.Bold))
            {
                float tw = g.MeasureString(badgeText, badgeFont, 260, StringFormat.GenericTypographic).Width;
                badgeW = tw + DarkPalette.Sf(20f, dpi);
                float badgeH = DarkPalette.Sf(23f, dpi);
                var badgeRect = new RectangleF(w - padX - badgeW, (headerH - badgeH) * 0.5f, badgeW, badgeH);

                using var bBg = new SolidBrush(DarkPalette.WithAlpha(badgeColor, DarkPalette.Current.IsLight ? 24 : 30));
                using var bPen = new Pen(DarkPalette.WithAlpha(badgeColor, DarkPalette.Current.IsLight ? 85 : 95), 1f);
                using var bTxt = new SolidBrush(badgeColor);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

                DarkPalette.FillRoundedRect(g, bBg, badgeRect, badgeH * 0.5f);
                DarkPalette.DrawRoundedRect(g, bPen, badgeRect, badgeH * 0.5f);
                g.DrawString(badgeText, badgeFont, bTxt, badgeRect, sfC);
            }

            float headerTextMaxW = Math.Max(120f, w - padX * 2f - badgeW - DarkPalette.Sf(12f, dpi));
            using (var titleFont = DarkPalette.CreateUiPixelFont(13.2f, dpi, FontStyle.Bold))
            using (var subFont = DarkPalette.CreateUiPixelFont(10.4f, dpi, FontStyle.Regular))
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
                string titleStr = "活跃与近期 Agent 会话";
                float titleTop = DarkPalette.Sf(11f, dpi);
                float titleH = DarkPalette.Sf(20f, dpi);
                float titleMeasuredW = g.MeasureString(titleStr, titleFont, 280, StringFormat.GenericTypographic).Width + DarkPalette.Sf(6f, dpi);
                g.DrawString(titleStr, titleFont, titleBrush, new RectangleF(padX, titleTop, Math.Min(titleMeasuredW, headerTextMaxW), titleH), sfL);

                // 项目筛选清除胶囊
                if (!string.IsNullOrWhiteSpace(_filterProjectLabel))
                {
                    string fText = $"工作区: {_filterProjectLabel}  ×";
                    using var fFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Bold);
                    float fw = Math.Min(DarkPalette.Sf(200f, dpi), g.MeasureString(fText, fFont, 220, StringFormat.GenericTypographic).Width + DarkPalette.Sf(16f, dpi));
                    float fx = padX + Math.Min(titleMeasuredW, headerTextMaxW) + DarkPalette.Sf(8f, dpi);
                    if (fx + fw < w - padX - badgeW - DarkPalette.Sf(8f, dpi))
                    {
                        float fh = DarkPalette.Sf(20f, dpi);
                        _clearFilterRect = new RectangleF(fx, titleTop, fw, fh);
                        using var fBg = new SolidBrush(_hoverClearFilter ? DarkPalette.SurfacePressed : DarkPalette.PillActiveBg);
                        using var fPen = new Pen(DarkPalette.PillActiveBorder, 1f);
                        using var fTxt = new SolidBrush(DarkPalette.PillActiveText);
                        using var sfFC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                        DarkPalette.FillRoundedRect(g, fBg, _clearFilterRect, fh * 0.5f);
                        DarkPalette.DrawRoundedRect(g, fPen, _clearFilterRect, fh * 0.5f);
                        g.DrawString(fText, fFont, fTxt, _clearFilterRect, sfFC);
                    }
                }

                string subStr = "实时监测最近单轮上下文窗口占用，定位高消耗长对话（>= 70% 自动触发膨胀提醒）";
                g.DrawString(subStr, subFont, mutBrush, new RectangleF(padX, titleTop + titleH + DarkPalette.Sf(4f, dpi), headerTextMaxW, DarkPalette.Sf(18f, dpi)), sfL);
            }

            // 顶栏底分隔线
            using (var sepPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(sepPen, 1f, headerH, w - 1f, headerH);
            }

            // 2. 空状态
            if (_filteredSessions.Count == 0)
            {
                string emptyMsg = _activeToolFilter == ToolSource.Dsh
                    ? "dsh 通过 Magpie 代理与 Ledger 按日汇总记账，暂无单会话上下文窗口明细"
                    : (!string.IsNullOrWhiteSpace(_filterProjectLabel)
                        ? $"工作区「{_filterProjectLabel}」在当前范围内暂无可追踪的单会话明细"
                        : "当前时间范围暂无可追踪的 Agent 会话记录");
                using var eFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular);
                using var eBrush = new SolidBrush(DarkPalette.TextMuted);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(emptyMsg, eFont, eBrush, new RectangleF(padX, headerH, w - padX * 2f, h - headerH), sfC);
                return;
            }

            // 3. 会话行列表（内嵌裁剪防底圆角溢出 + 跳过滚出视口的不可见行）
            float cardRad = DarkPalette.Sf(DarkPalette.CardRadius, dpi);
            using var clipPath = DarkPalette.CreateRoundedRect(cardRect, cardRad);
            GraphicsState clipState = g.Save();
            g.SetClip(clipPath);

            float rowH = DarkPalette.Sf(narrow ? 98f : 68f, dpi);
            DateTimeOffset nowLocal = DateTimeOffset.Now;
            RectangleF visibleBounds = ScrollPerformanceHelper.GetVisibleLocalBounds(this, e.ClipRectangle);
            int visibleCount = _showAllSessions
                ? _filteredSessions.Count
                : Math.Min(_filteredSessions.Count, DefaultVisibleSessions);

            for (int i = 0; i < visibleCount; i++)
            {
                float ry = headerH + i * rowH;
                var rowRect = new RectangleF(1f, ry, w - 2f, rowH);
                var sess = _filteredSessions[i];
                _rowHitBoxes.Add((rowRect, sess));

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

                if (narrow)
                {
                    PaintSessionRowNarrow(g, rowRect, sess, padX, nowLocal, dpi);
                }
                else
                {
                    PaintSessionRowWide(g, rowRect, sess, padX, nowLocal, dpi);
                }
            }

            if (_filteredSessions.Count > DefaultVisibleSessions)
            {
                float btnAreaTop = headerH + visibleCount * rowH;
                using var sep = new Pen(DarkPalette.BorderSubtle, 1f);
                g.DrawLine(sep, padX, btnAreaTop, w - padX, btnAreaTop);

                string btnText = _showAllSessions
                    ? $"收起其余 {_filteredSessions.Count - DefaultVisibleSessions} 个会话"
                    : $"展开全部 {_filteredSessions.Count} 个会话";
                using var btnFont = DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Regular);
                float tw = g.MeasureString(btnText, btnFont, 320, StringFormat.GenericTypographic).Width;
                float btnW = tw + DarkPalette.Sf(24f, dpi);
                float btnH = DarkPalette.Sf(26f, dpi);
                _toggleSessionsBtnRect = new RectangleF((w - btnW) * 0.5f, btnAreaTop + DarkPalette.Sf(8f, dpi), btnW, btnH);

                using var bg = new SolidBrush(_hoverToggleSessions ? DarkPalette.SubtleHover : DarkPalette.SubtleBg);
                using var pen = new Pen(_hoverToggleSessions ? DarkPalette.BorderHover : DarkPalette.Border, 1f);
                using var txt = new SolidBrush(_hoverToggleSessions ? DarkPalette.TextPrimary : DarkPalette.TextSecondary);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
                DarkPalette.FillRoundedRect(g, bg, _toggleSessionsBtnRect, r);
                DarkPalette.DrawRoundedRect(g, pen, _toggleSessionsBtnRect, r);
                g.DrawString(btnText, btnFont, txt, _toggleSessionsBtnRect, sfC);
            }

            g.Restore(clipState);
        }

        private void PaintSessionRowWide(
            Graphics g,
            RectangleF row,
            SessionSummary s,
            float padX,
            DateTimeOffset nowLocal,
            int dpi)
        {
            float costColW = DarkPalette.Sf(78f, dpi);
            float ctxColW = DarkPalette.Sf(198f, dpi);
            float colGap = DarkPalette.Sf(18f, dpi);
            float rightZoneW = ctxColW + colGap + costColW;
            float rightStartX = row.Right - padX - rightZoneW;

            float leftX = row.X + padX;
            float leftMaxW = Math.Max(140f, rightStartX - leftX - DarkPalette.Sf(16f, dpi));

            PaintSessionLeftInfo(g, leftX, row.Y + DarkPalette.Sf(13f, dpi), leftMaxW, s, nowLocal, dpi);
            PaintSessionContextGauge(g, rightStartX, row.Y + DarkPalette.Sf(15f, dpi), ctxColW, s, dpi);
            PaintSessionCostColumn(g, row.Right - padX - costColW, row.Y + DarkPalette.Sf(14f, dpi), costColW, s, dpi);
        }

        private void PaintSessionRowNarrow(
            Graphics g,
            RectangleF row,
            SessionSummary s,
            float padX,
            DateTimeOffset nowLocal,
            int dpi)
        {
            float leftX = row.X + padX;
            float innerW = Math.Max(160f, row.Width - padX * 2f);

            PaintSessionLeftInfo(g, leftX, row.Y + DarkPalette.Sf(10f, dpi), innerW, s, nowLocal, dpi);

            float bottomY = row.Y + DarkPalette.Sf(54f, dpi);
            float costColW = DarkPalette.Sf(86f, dpi);
            float ctxColW = Math.Max(130f, innerW - costColW - DarkPalette.Sf(16f, dpi));
            PaintSessionContextGauge(g, leftX, bottomY, ctxColW, s, dpi);
            PaintSessionCostColumn(g, row.Right - padX - costColW, bottomY - DarkPalette.Sf(1f, dpi), costColW, s, dpi);
        }

        private static void PaintSessionLeftInfo(
            Graphics g,
            float x,
            float topY,
            float maxW,
            SessionSummary s,
            DateTimeOffset nowLocal,
            int dpi)
        {
            float line1H = DarkPalette.Sf(20f, dpi);
            Color toolColor = DarkPalette.GetToolColor(s.Tool);

            // 工具微标签胶囊（AGY / Codex）
            string toolTag = DarkPalette.GetToolShortCode(s.Tool);
            float curX = x;
            using (var tagFont = DarkPalette.CreateMonoPixelFont(8.8f, dpi, FontStyle.Bold))
            {
                float tagTextW = g.MeasureString(toolTag, tagFont, 60, StringFormat.GenericTypographic).Width;
                float tagW = tagTextW + DarkPalette.Sf(10f, dpi);
                float tagH = DarkPalette.Sf(16f, dpi);
                var tagRect = new RectangleF(curX, topY + (line1H - tagH) * 0.5f, tagW, tagH);

                using var tBg = new SolidBrush(DarkPalette.WithAlpha(toolColor, DarkPalette.Current.IsLight ? 24 : 34));
                using var tPen = new Pen(DarkPalette.WithAlpha(toolColor, DarkPalette.Current.IsLight ? 80 : 100), 1f);
                using var tTxt = new SolidBrush(toolColor);
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

                DarkPalette.FillRoundedRect(g, tBg, tagRect, DarkPalette.Sf(4f, dpi));
                DarkPalette.DrawRoundedRect(g, tPen, tagRect, DarkPalette.Sf(4f, dpi));
                g.DrawString(toolTag, tagFont, tTxt, tagRect, sfC);
                curX += tagW + DarkPalette.Sf(8f, dpi);
            }

            // 预留膨胀提醒胶囊空间（确保标题截断在徽章左侧，绝不重叠）
            float warnPillW = 0f;
            float warnGap = DarkPalette.Sf(8f, dpi);
            string warnText = "上下文膨胀提醒";
            using var warnFont = DarkPalette.CreateUiPixelFont(9.6f, dpi, FontStyle.Bold);
            if (s.IsContextBloated)
            {
                float wt = g.MeasureString(warnText, warnFont, 140, StringFormat.GenericTypographic).Width;
                warnPillW = DarkPalette.Sf(24f, dpi) + wt;
            }

            float availTitleW = Math.Max(40f, x + maxW - curX - (s.IsContextBloated ? warnPillW + warnGap : 0f));
            using (var titleFont = DarkPalette.CreateUiPixelFont(12.2f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextPrimary))
            using (var sfTitle = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                float measuredTitleW = g.MeasureString(s.Title, titleFont, (int)Math.Ceiling(availTitleW) + 2, StringFormat.GenericTypographic).Width;
                float drawTitleW = Math.Min(measuredTitleW + DarkPalette.Sf(4f, dpi), availTitleW);
                g.DrawString(s.Title, titleFont, titleBrush, new RectangleF(curX, topY, availTitleW, line1H), sfTitle);

                if (s.IsContextBloated)
                {
                    float wx = Math.Min(curX + drawTitleW + warnGap, x + maxW - warnPillW);
                    float wh = DarkPalette.Sf(18f, dpi);
                    var wRect = new RectangleF(wx, topY + (line1H - wh) * 0.5f, warnPillW, wh);
                    PaintBloatWarningPill(g, wRect, warnText, warnFont, dpi);
                }
            }

            // 第二行：项目名 · 模型 · 相对时间
            float line2Y = topY + line1H + DarkPalette.Sf(4f, dpi);
            float line2H = DarkPalette.Sf(16f, dpi);

            using var metaFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Regular);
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
            string prefix = $"{s.WorkspaceName}  ·  {s.ModelName}  ·  ";

            float timeW = g.MeasureString(timeStr, metaFont, 140, StringFormat.GenericTypographic).Width + DarkPalette.Sf(4f, dpi);
            float dotReserve = s.IsActiveNow ? DarkPalette.Sf(10f, dpi) : 0f;
            float prefixMaxW = Math.Max(40f, maxW - timeW - dotReserve - DarkPalette.Sf(4f, dpi));
            float measuredPrefixW = g.MeasureString(prefix, metaFont, 800, StringFormat.GenericTypographic).Width;
            float drawPrefixW = Math.Min(measuredPrefixW + DarkPalette.Sf(2f, dpi), prefixMaxW);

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

        private static void PaintBloatWarningPill(Graphics g, RectangleF rect, string text, Font font, int dpi)
        {
            Color col = DarkPalette.WarningAmber;
            using var bg = new SolidBrush(DarkPalette.WithAlpha(col, DarkPalette.Current.IsLight ? 24 : 32));
            using var pen = new Pen(DarkPalette.WithAlpha(col, DarkPalette.Current.IsLight ? 85 : 105), 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, rect.Height * 0.5f);
            DarkPalette.DrawRoundedRect(g, pen, rect, rect.Height * 0.5f);

            // 自绘矢量警告三角图标
            float iconSize = DarkPalette.Sf(9.5f, dpi);
            float ix = rect.X + DarkPalette.Sf(7f, dpi);
            float iy = rect.Y + (rect.Height - iconSize) * 0.5f;
            PointF[] tri =
            [
                new PointF(ix + iconSize * 0.5f, iy),
                new PointF(ix + iconSize, iy + iconSize),
                new PointF(ix, iy + iconSize)
            ];
            using var iconPen = new Pen(col, DarkPalette.Sf(1.3f, dpi)) { LineJoin = LineJoin.Round };
            g.DrawPolygon(iconPen, tri);
            using var dotBrush = new SolidBrush(col);
            g.FillRectangle(dotBrush, ix + iconSize * 0.5f - 0.6f, iy + iconSize * 0.34f, 1.2f, iconSize * 0.34f);
            g.FillEllipse(dotBrush, ix + iconSize * 0.5f - 0.7f, iy + iconSize * 0.76f, 1.4f, 1.4f);

            using var txtBrush = new SolidBrush(col);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(text, font, txtBrush, new RectangleF(ix + iconSize + DarkPalette.Sf(4.5f, dpi), rect.Y, rect.Width - iconSize - DarkPalette.Sf(10f, dpi), rect.Height), sf);
        }

        private static void PaintSessionContextGauge(Graphics g, float x, float topY, float width, SessionSummary s, int dpi)
        {
            float row1H = DarkPalette.Sf(16f, dpi);
            using var lblFont = DarkPalette.CreateUiPixelFont(10.0f, dpi, FontStyle.Regular);
            using var valFont = DarkPalette.CreateMonoPixelFont(10.2f, dpi, s.IsContextBloated ? FontStyle.Bold : FontStyle.Regular);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var valBrush = new SolidBrush(s.IsContextBloated ? DarkPalette.WarningAmber : DarkPalette.TextSecondary);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            bool hasCtx = s.LastContextTokens > 0 && s.ContextWindowTokens > 0;
            int pct = hasCtx ? (int)Math.Round(s.ContextOccupancy * 100.0) : 0;

            g.DrawString("上下文窗口", lblFont, mutBrush, new RectangleF(x, topY, DarkPalette.Sf(72f, dpi), row1H), sfL);

            string rightLabel = hasCtx
                ? $"{FormatContextK(s.LastContextTokens)} / {FormatContextK(s.ContextWindowTokens)} ({pct}%)"
                : $"{s.Calls:N0} 次调用";
            g.DrawString(rightLabel, valFont, valBrush, new RectangleF(x + DarkPalette.Sf(64f, dpi), topY, width - DarkPalette.Sf(64f, dpi), row1H), sfR);

            // 进度条
            float barY = topY + row1H + DarkPalette.Sf(6f, dpi);
            float barH = DarkPalette.Sf(6f, dpi);
            var trackRect = new RectangleF(x, barY, width, barH);
            float radius = barH * 0.5f;

            using (var trackBrush = new SolidBrush(DarkPalette.TrackBg))
            {
                DarkPalette.FillRoundedRect(g, trackBrush, trackRect, radius);
            }

            if (hasCtx && s.ContextOccupancy > 0.001)
            {
                float fillW = Math.Max(barH, width * (float)Math.Clamp(s.ContextOccupancy, 0.0, 1.0));
                var fillRect = new RectangleF(x, barY, Math.Min(width, fillW), barH);

                Color cStart;
                Color cEnd;
                if (s.IsContextBloated)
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
            using var costFont = DarkPalette.CreateMonoPixelFont(11.8f, dpi, FontStyle.Bold);
            using var subFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var priBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var mutBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

            g.DrawString(ModelPricingService.FormatUsd(s.EstimatedCostUsd), costFont, priBrush, new RectangleF(x, topY, width, DarkPalette.Sf(18f, dpi)), sfR);
            g.DrawString("会话估算", subFont, mutBrush, new RectangleF(x, topY + DarkPalette.Sf(19f, dpi), width, DarkPalette.Sf(14f, dpi)), sfR);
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
