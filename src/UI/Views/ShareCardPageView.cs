#nullable enable

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

public enum SharePosterStyle
{
    Cyber,
    Gold,
    Paper
}

/// <summary>
/// 页签 4：AI 算力战绩卡（Share Card）。
/// - 海报舞台合入页面单一双缓冲画布，彻底消除切页背景瞬闪与残影；
/// - 页面隐藏时由 UI 线程分步预热三套 1x 底图和彗星资源，显示时停止预热。
/// - 静止态直接复制舞台底图，沿 480 点轨道插值绘制双彗星。
/// - 倾斜态基于 1x 预乘像素做透视变换和圆角抗锯齿。
/// - 100% 绑定当前时间范围与工具筛选的真实本地统计，支持复制摘要与 2 倍高清 PNG 导出。
/// </summary>
public sealed partial class ShareCardPageView : Panel
{
    private const float StagePaddingLogicalPx = 26f;
    private const float MaxTiltDeg = 7.5f;
    private const int PerimeterSampleCount = 480;
    private const int CometChunks = 24;
    private const int PrimaryCometSteps = 168;   // 168 / 24 = 7 步/段（固定 8 顶点）
    private const int SecondaryCometSteps = 144; // 144 / 24 = 6 步/段（固定 7 顶点）

    private readonly SegmentedPillBar<SharePosterStyle> _styleBar;
    private readonly PillActionButton _copyButton;
    private readonly PrimaryGradientButton _exportPngButton;
    private readonly FloatingToastPopup _toastPopup;

    private readonly System.Windows.Forms.Timer _animTimer;
    private ShareCardFrameClock? _frameClock;
    private bool AnimationRunning => _frameClock != null || _animTimer.Enabled;
    private readonly System.Windows.Forms.Timer _idleWarmupTimer;
    private readonly Stopwatch _flowClock = new();
    private long _lastClockTicks;

    private TokenSnapshot? _snapshot;
    private TokenUnitMode _unitMode = TokenUnitMode.Chinese;
    private string? _rangeDisplayLabel;
    private SharePosterStyle _posterStyle = SharePosterStyle.Gold;

    // 舞台与卡片区域（位于当前 ShareCardPageView 本地坐标系，零额外子 HWND）
    private Rectangle _stageBounds;
    private RectangleF _cardRect;
    private RectangleF _previewRect;
    private int _previewTop;

    // 3D 倾斜与四周流光动画状态
    private bool _hovered;
    private bool _captureFrozen;
    private PointF _mouseNorm = new(0.5f, 0.5f);
    private float _targetRx;
    private float _targetRy;
    private float _currentRx;
    private float _currentRy;
    private float _targetSheen;
    private float _currentSheen;
    private float _flowPhase = 0.08f;

    // 三套皮肤 1x 底图 + 静态舞台合成缓存 + 数据脏检查
    private readonly Dictionary<SharePosterStyle, CachedSkinBuffers> _skinCache = new(3);
    private PosterRenderData _lastRenderedData;
    private bool _hasRenderedData;
    private int _cachedTargetW;
    private int _cachedTargetH;
    private int _cachedDpi;
    private int _warmupStep;
    private bool _jitWarmedUp;

    // 双彗星零分配渲染资源缓存（按 DPI 缓存画笔组与头部星芒精灵贴图）
    private readonly Dictionary<SharePosterStyle, CometRenderCache> _cometCache = new(3);
    private int _cometCacheDpi;
    private readonly PointF[] _primarySegPts = new PointF[PrimaryCometSteps / CometChunks + 1];
    private readonly PointF[] _secondarySegPts = new PointF[SecondaryCometSteps / CometChunks + 1];
    private readonly PointF[] _warpedTrack = new PointF[PerimeterSampleCount];

    // 顶部标题栏缓存字体（杜绝 OnPaint 内重复创建销毁 Font）
    private Font? _headerTitleFont;
    private Font? _headerSubFont;
    private int _headerFontDpi;

    // 圆角卡片周长等弧长采样轨道（仅尺寸或 DPI 改变时重算）
    private PointF[]? _perimeterPts;
    private RectangleF _perimeterRect;
    private float _perimeterRad;

    // 复用 3D 透视舞台帧缓冲（仅覆盖 _stageBounds，精准脏行清零，零每帧 GC 分配）
    private Bitmap? _warpBitmap;
    private int[]? _warpPixels;
    private int _warpW;
    private int _warpH;
    private int _warpDirtyMinY;
    private int _warpDirtyMaxY = -1;
    private readonly record struct WarpKey(CachedSkinBuffers Skin, RectangleF Card, Rectangle Stage,
        PointF Mouse, float Rx, float Ry, float Sheen);
    private WarpKey? _lastWarp;

    private Form? _hookedForm;

    private sealed class CachedSkinBuffers : IDisposable
    {
        public readonly Bitmap Base1x;
        public readonly int[] Base1xPixels;
        public readonly int BaseW;
        public readonly int BaseH;
        public readonly int Dpi;

        public Bitmap? StaticStage1x;
        public Rectangle StageBounds;
        public RectangleF StageCardRect;
        public AppThemeSkin StageAppSkin;

        public CachedSkinBuffers(Bitmap base1x, int[] base1xPixels, int baseW, int baseH, int dpi)
        {
            Base1x = base1x;
            Base1xPixels = base1xPixels;
            BaseW = baseW;
            BaseH = baseH;
            Dpi = dpi;
        }

        public void InvalidateStaticStage()
        {
            if (StaticStage1x is not null)
            {
                StaticStage1x.Dispose();
                StaticStage1x = null;
            }
        }

        public void Dispose()
        {
            InvalidateStaticStage();
            Base1x.Dispose();
        }
    }

    private sealed class CometPenGroup : IDisposable
    {
        public readonly Pen?[] OuterPens = new Pen?[CometChunks];
        public readonly Pen?[] MidPens = new Pen?[CometChunks];
        public readonly Pen?[] CorePens = new Pen?[CometChunks];

        public void Dispose()
        {
            for (int i = 0; i < CometChunks; i++)
            {
                OuterPens[i]?.Dispose();
                MidPens[i]?.Dispose();
                CorePens[i]?.Dispose();
            }
        }
    }

    private sealed class CometTrackResources : IDisposable
    {
        public readonly int TotalSteps;
        public readonly CometPenGroup NormalPens;
        public readonly CometPenGroup BoostedPens;
        public readonly Bitmap HeadSprite;
        public readonly float BaseSpriteSize;

        public CometTrackResources(
            int totalSteps,
            CometPenGroup normalPens,
            CometPenGroup boostedPens,
            Bitmap headSprite,
            float baseSpriteSize)
        {
            TotalSteps = totalSteps;
            NormalPens = normalPens;
            BoostedPens = boostedPens;
            HeadSprite = headSprite;
            BaseSpriteSize = baseSpriteSize;
        }

        public void Dispose()
        {
            NormalPens.Dispose();
            BoostedPens.Dispose();
            HeadSprite.Dispose();
        }
    }

    private sealed class CometRenderCache : IDisposable
    {
        public readonly Color BaseEdgeColor;
        public readonly Pen WarpedEdgePen;
        public readonly CometTrackResources Primary;
        public readonly CometTrackResources Secondary;

        public CometRenderCache(
            Color baseEdgeColor,
            Pen warpedEdgePen,
            CometTrackResources primary,
            CometTrackResources secondary)
        {
            BaseEdgeColor = baseEdgeColor;
            WarpedEdgePen = warpedEdgePen;
            Primary = primary;
            Secondary = secondary;
        }

        public void Dispose()
        {
            WarpedEdgePen.Dispose();
            Primary.Dispose();
            Secondary.Dispose();
        }
    }

    /// <summary>
    /// 纯值快照（自带值相等比较，当统计刷新但展示文字未变时直接短路跳过重绘）。
    /// </summary>
    private readonly record struct PosterRenderData(
        string PeriodLabel,
        string RankLabel,
        string TotalStr,
        string CallsCountStr,
        string HitPillStr,
        string SavedStr,
        string CostSub,
        string? SaveRatioPill,
        string TopModel,
        Color TopModelToolCol,
        int StreakDays,
        string StreakLabel,
        long DshTokens,
        long CodexTokens,
        long AgyTokens,
        long ClaudeCodeTokens,
        string DateStamp);

    public ShareCardPageView(ThemedToolTip sharedToolTip)
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = DarkPalette.WindowBg;

        _styleBar = new SegmentedPillBar<SharePosterStyle>(
            [
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Cyber, "赛博霓虹"),
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Gold, "极简黑金"),
                new SegmentItem<SharePosterStyle>(SharePosterStyle.Paper, "晨纸清新")
            ],
            _posterStyle,
            sharedToolTip)
        {
            FontLogicalPx = 12f,
            HorizontalItemPadPx = 9.5f
        };
        _styleBar.SelectionChanged += style =>
        {
            _posterStyle = style;
            if (Visible && _previewRect.Width > 10f && _previewRect.Height > 10f)
            {
                int dpi = ResolveEffectiveDpi();
                CachedSkinBuffers skin = EnsureSkin1xSync(style, _previewRect, dpi);
                EnsureCometCache(style, dpi);
                if (_stageBounds.Width > 2 && _stageBounds.Height > 2)
                {
                    EnsureStaticStage1x(skin, style, _stageBounds, _previewRect, dpi);
                }
            }

            InvalidateStage();
        };

        _copyButton = new PillActionButton { Text = "复制摘要" };
        _copyButton.Click += (_, _) => CopySummaryToClipboard();
        sharedToolTip.SetToolTip(_copyButton, "将当前真实算力战绩摘要复制到剪贴板");

        _exportPngButton = new PrimaryGradientButton { Text = "保存高清 PNG" };
        _exportPngButton.Click += (_, _) => ExportPosterPng();
        sharedToolTip.SetToolTip(_exportPngButton, "将战绩海报以 2 倍高清 PNG 导出到本地");

        WireCharacterControls(sharedToolTip);
        Controls.AddRange([_styleBar, _copyButton, _exportPngButton, _characterBar, _pauseButton, _cycleButton,
            _automaticButton, _plainButton, _meter]);

        _toastPopup = new FloatingToastPopup();

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimationTick;

        _idleWarmupTimer = new System.Windows.Forms.Timer { Interval = 140 };
        _idleWarmupTimer.Tick += OnIdleWarmupTick;
    }

    public void SetPosterStyle(SharePosterStyle style)
    {
        _posterStyle = style;
        _styleBar.SelectedValue = style;
        InvalidateStage();
    }

    public void SetTiltPreviewForCapture(float? normX, float? normY)
    {
        _captureFrozen = true;
        ReleaseCharacter();
        _idleWarmupTimer.Stop();
        StopAnimationTimers();
        _flowPhase = 0.09f;
        if (normX.HasValue && normY.HasValue)
        {
            float nx = Math.Clamp(normX.Value, 0f, 1f);
            float ny = Math.Clamp(normY.Value, 0f, 1f);
            _hovered = true;
            _mouseNorm = new PointF(nx, ny);
            _targetRx = _currentRx = (0.5f - ny) * (MaxTiltDeg * 2f);
            _targetRy = _currentRy = (nx - 0.5f) * (MaxTiltDeg * 2f);
            _targetSheen = _currentSheen = 1f;
        }
        else
        {
            _hovered = false;
            _mouseNorm = new PointF(0.5f, 0.5f);
            _targetRx = _currentRx = 0f;
            _targetRy = _currentRy = 0f;
            _targetSheen = _currentSheen = 0f;
        }

        InvalidateStage();
    }

    public void UpdateData(
        TokenSnapshot? snapshot,
        TokenUnitMode unitMode,
        string? rangeDisplayLabel = null)
    {
        _snapshot = snapshot;
        _unitMode = unitMode;
        _rangeDisplayLabel = string.IsNullOrWhiteSpace(rangeDisplayLabel) ? null : rangeDisplayLabel.Trim();
        UpdateDailyUsage(snapshot);
        _meter.SetProgress(_level, _unitMode, _haveDailyUsage);

        PosterRenderData nextData = BuildRenderData();
        if (_hasRenderedData && nextData == _lastRenderedData)
        {
            // 战绩卡上展示的所有文本、周期、金额、命中率、模型与比例完全未变：直接短路，保留全部现成缓存！
            return;
        }

        InvalidateAllSkinCaches();
        if (Visible)
        {
            InvalidateStage();
        }
        else if (FindForm() is { Visible: true, WindowState: not FormWindowState.Minimized })
        {
            // 合并短时间内的多次刷新，按最新数据预热。
            RestartIdleWarmup(initialDelayMs: 320);
        }
    }

    /// <summary>
    /// 供主窗体在首次显示后的空闲期调用：利用 UI 空闲帧分 4 小步静默预热 3 套 1x 底图、彗星画笔精灵与 JIT 热路径。
    /// 一旦用户切到战绩卡页面立即停手让路，彻底杜绝后台线程争抢 GDI+ 进程锁导致的流光卡顿。
    /// </summary>
    public void ScheduleIdleWarmup1x(Size hostClientSize)
    {
        if (_captureFrozen || IsDisposed || Visible || hostClientSize.Width <= 0 || hostClientSize.Height <= 0)
        {
            return;
        }

        if (Size != hostClientSize)
        {
            Size = hostClientSize;
        }

        LayoutControls();
        RestartIdleWarmup(initialDelayMs: 140);
    }

    public void LayoutSections()
    {
        LayoutControls();
    }

    /// <summary>
    /// 若用户在预热结束前切入，只同步补齐当前皮肤所需的资源。
    /// </summary>
    public void PrepareForReveal()
    {
        CheckDailyReset(DateOnly.FromDateTime(DateTime.Today));
        _idleWarmupTimer.Stop();
        ResetTiltImmediate();
        LayoutControls();
        if (_previewRect.Width > 10f && _previewRect.Height > 10f)
        {
            int dpi = ResolveEffectiveDpi();
            WarmupJitOnce(dpi);
            CachedSkinBuffers skin = EnsureSkin1xSync(_posterStyle, _previewRect, dpi);
            EnsureCometCache(_posterStyle, dpi);
            EnsurePerimeterTrack(_previewRect, DarkPalette.Sf(20f, dpi));
            if (_stageBounds.Width > 2 && _stageBounds.Height > 2)
            {
                EnsureStaticStage1x(skin, _posterStyle, _stageBounds, _previewRect, dpi);
            }
        }
    }

    public void ApplyTheme()
    {
        BackColor = DarkPalette.WindowBg;
        InvalidateStaticStagesOnly();
        LayoutControls();
        _toastPopup.RefreshTheme();
        Invalidate(true);
    }

    public void HideToast()
    {
        _toastPopup.HideImmediate();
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SyncAnimationState();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (!Disposing && !IsDisposed) StopAnimationTimers();
        ReleaseCharacter();
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _toastPopup.HideImmediate();
            ResetTiltImmediate();
            if (FindForm() is { Visible: true, WindowState: not FormWindowState.Minimized })
            {
                // 离开战绩卡回到其他页签时，若有尚未预热的其余皮肤可利用空闲帧补齐
                if (_skinCache.Count < 3 || !_jitWarmedUp)
                {
                    RestartIdleWarmup(initialDelayMs: 260);
                }
            }
            else
            {
                _idleWarmupTimer.Stop();
            }
        }
        else
        {
            _idleWarmupTimer.Stop();
            LayoutControls();
        }

        SyncAnimationState();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // 即使卡片已达到最大尺寸，宿主渐变背景也会随窗口尺寸变化。
        InvalidateStaticStagesOnly();
        LayoutControls();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (_captureFrozen) return;
        if (!AnimationRunning)
        {
            SyncAnimationState();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_captureFrozen) return;

        if (_previewRect.Width <= 1f || _previewRect.Height <= 1f)
        {
            return;
        }

        if (_previewRect.Contains(e.X, e.Y))
        {
            _hovered = true;
            float nx = Math.Clamp((e.X - _previewRect.X) / _previewRect.Width, 0f, 1f);
            float ny = Math.Clamp((e.Y - _previewRect.Y) / _previewRect.Height, 0f, 1f);
            _mouseNorm = new PointF(nx, ny);
            _targetRx = (0.5f - ny) * (MaxTiltDeg * 2f);
            _targetRy = (nx - 0.5f) * (MaxTiltDeg * 2f);
            _targetSheen = 1f;
        }
        else if (_hovered)
        {
            ResetTiltTarget();
        }

        if (!AnimationRunning)
        {
            SyncAnimationState();
        }
        else if (AdvanceAnimationIfDue(minStepSeconds: 0.014))
        {
            InvalidateStage();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_captureFrozen) return;
        if (_hovered)
        {
            ResetTiltTarget();
            if (!AnimationRunning)
            {
                SyncAnimationState();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UnhookHostForm();
            ReleaseCharacter();
            _idleWarmupTimer.Stop();
            _idleWarmupTimer.Dispose();
            StopAnimationTimers();
            _animTimer.Dispose();
            DisposeSkinCacheEntries();
            DisposeCometCacheEntries();
            _headerTitleFont?.Dispose();
            _headerSubFont?.Dispose();
            _warpBitmap?.Dispose();
            _toastPopup.Dispose();
        }

        base.Dispose(disposing);
    }

    private int ResolveEffectiveDpi()
    {
        if (IsHandleCreated && DeviceDpi > 0)
        {
            return DeviceDpi;
        }

        Form? form = _hookedForm ?? FindForm();
        if (form is { IsHandleCreated: true, DeviceDpi: > 0 })
        {
            return form.DeviceDpi;
        }

        return DeviceDpi > 0 ? DeviceDpi : 96;
    }

    private void EnsureHeaderFonts(int dpi)
    {
        if (_headerTitleFont is not null && _headerSubFont is not null && _headerFontDpi == dpi)
        {
            return;
        }

        Font? oldTitle = _headerTitleFont;
        Font? oldSub = _headerSubFont;
        _headerTitleFont = DarkPalette.CreateUiPixelFont(15f, dpi, FontStyle.Bold);
        _headerSubFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular);
        _headerFontDpi = dpi;
        oldTitle?.Dispose();
        oldSub?.Dispose();
    }

    private void LayoutControls()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        int dpi = ResolveEffectiveDpi();
        int ctrlH = DarkPalette.S(30f, dpi);
        int gap = DarkPalette.S(8f, dpi);
        int stagePad = DarkPalette.S(HasCharacter ? 52 : StagePaddingLogicalPx, dpi);
        int baseWidth = DarkPalette.S(828, dpi);
        int baseHeight = DarkPalette.S(366, dpi);
        Size exportSz = _exportPngButton.GetPreferredSizePx(ctrlH, dpi);
        Size copySz = _copyButton.GetPreferredButtonSize(ctrlH);
        Size styleSz = _styleBar.GetPreferredBarSize(ctrlH);

        int maxWidth = Math.Max(260, w - 2 * stagePad);
        bool narrow = maxWidth < exportSz.Width + copySz.Width + styleSz.Width + DarkPalette.S(217, dpi);
        int headerH = DarkPalette.S(narrow ? 74 : 38, dpi);
        int rowH = DarkPalette.S(52, dpi);
        int below = DarkPalette.S(StagePaddingLogicalPx, dpi);
        int room = Math.Max(120, h - headerH - rowH - 2 * gap - below);
        // Reserve enough room for the tallest moving tips, including tilt.
        const float headroom = .52f;
        int maxH = HasCharacter ? (int)(room / (1f + headroom)) : Math.Max(120, room - below);
        float zoom = Math.Clamp(Math.Min(w / DarkPalette.Sf(1024, dpi), maxH / (float)baseHeight), 1f, 4f / 3f);
        int maxContentW = Math.Min(maxWidth, (int)Math.Round(baseWidth * zoom));
        int cardH = Math.Min(maxH, HasCharacter
            ? (int)Math.Round(maxContentW * 366d / 828)
            : (int)Math.Round(baseHeight * zoom));
        int above = HasCharacter ? (int)Math.Ceiling(cardH * headroom) : below;
        int stageH = above + cardH + below;
        // The last few translucent sparks extend 64px beyond the right edge at
        // design size. Include them and the parallax movement in every repaint.
        int repaintPad = HasCharacter ? DarkPalette.S(82f, dpi) : stagePad;
        int stageW = Math.Min(w, maxContentW + 2 * (int)Math.Ceiling(repaintPad * zoom));
        int stageLeft = (w - stageW) / 2;
        int left = (w - maxContentW) / 2;
        if (HasCharacter)
        {
            int rightRoom = (int)Math.Ceiling(cardH * 74f / 366f);
            left = Math.Min(left, Math.Max(0, w - maxContentW - rightRoom));
        }
        int top = Math.Max(0, (h - headerH - stageH - rowH) / 2);
        _previewTop = top;
        int controlsY = narrow ? top + DarkPalette.S(40f, dpi) : top + DarkPalette.S(4f, dpi);
        int rightEdge = left + maxContentW;

        Rectangle exportBounds = new(rightEdge - exportSz.Width, controlsY, exportSz.Width, ctrlH);
        Rectangle copyBounds = new(exportBounds.Left - gap - copySz.Width, controlsY, copySz.Width, ctrlH);
        Rectangle styleBounds = new(Math.Max(left, copyBounds.Left - gap - styleSz.Width), controlsY, styleSz.Width, ctrlH);

        if (_exportPngButton.Bounds != exportBounds) _exportPngButton.Bounds = exportBounds;
        if (_copyButton.Bounds != copyBounds) _copyButton.Bounds = copyBounds;
        if (_styleBar.Bounds != styleBounds) _styleBar.Bounds = styleBounds;

        int posterTop = top + headerH;
        Rectangle nextStage = new(stageLeft, posterTop, stageW, stageH);
        RectangleF nextCard = new(left, posterTop + above, maxContentW, cardH);
        LayoutCharacterBar(nextStage, nextCard, rowH, dpi);

        bool sizeChanged = Math.Abs(_previewRect.Width - nextCard.Width) > 0.5f
            || Math.Abs(_previewRect.Height - nextCard.Height) > 0.5f
            || (_cachedDpi != 0 && _cachedDpi != dpi);
        bool posChanged = Math.Abs(_previewRect.X - nextCard.X) > 0.5f
            || Math.Abs(_previewRect.Y - nextCard.Y) > 0.5f
            || _stageBounds != nextStage;

        _stageBounds = nextStage;
        _previewRect = nextCard;
        _cardRect = zoom > 1 ? new RectangleF(nextCard.Location, new SizeF(baseWidth, baseHeight)) : nextCard;
        if (sizeChanged)
        {
            InvalidateAllSkinCaches();
            _perimeterPts = null;
        }
        else if (posChanged)
        {
            InvalidateStaticStagesOnly();
            _perimeterPts = null;
        }
    }

    private void InvalidateStage()
    {
        if (_stageBounds.Width > 0 && _stageBounds.Height > 0)
        {
            Invalidate(_stageBounds);
        }
        else
        {
            Invalidate();
        }
    }

    private void EnsureHostFormHooked()
    {
        Form? form = FindForm();
        if (ReferenceEquals(form, _hookedForm))
        {
            return;
        }

        UnhookHostForm();
        _hookedForm = form;
        if (_hookedForm is not null)
        {
            _hookedForm.VisibleChanged += OnHostFormStateChanged;
            _hookedForm.Resize += OnHostFormStateChanged;
            _hookedForm.KeyDown += OnCharacterKey;
        }
    }

    private void UnhookHostForm()
    {
        if (_hookedForm is not null)
        {
            _hookedForm.VisibleChanged -= OnHostFormStateChanged;
            _hookedForm.Resize -= OnHostFormStateChanged;
            _hookedForm.KeyDown -= OnCharacterKey;
            _hookedForm = null;
        }
    }

    private void OnHostFormStateChanged(object? sender, EventArgs e)
    {
        Form? form = _hookedForm;
        if (form is not null && (!form.Visible || form.WindowState == FormWindowState.Minimized))
        {
            _idleWarmupTimer.Stop();
        }
        else if (!Visible && (_skinCache.Count < 3 || !_jitWarmedUp))
        {
            RestartIdleWarmup(initialDelayMs: 220);
        }

        SyncAnimationState();
    }

    private bool ShouldRunAnimation()
    {
        if (_captureFrozen || !IsHandleCreated || !Visible)
        {
            return false;
        }

        Form? form = _hookedForm ?? FindForm();
        if (form is not null && (!form.Visible || form.WindowState == FormWindowState.Minimized))
        {
            return false;
        }

        return true;
    }

    private void StopAnimationTimers()
    {
        _frameClock?.Dispose();
        _frameClock = null;
        _animTimer.Stop();
    }

    private void SyncAnimationState()
    {
        EnsureHostFormHooked();
        if (ShouldRunAnimation())
        {
            if (!_flowClock.IsRunning)
            {
                _flowClock.Start();
            }

            if (!AnimationRunning)
            {
                _lastClockTicks = _flowClock.ElapsedTicks;
            }

            if (HasCharacter && !_paused)
                _frameClock ??= ShareCardFrameClock.TryStart(this, () => OnAnimationTick(this, EventArgs.Empty));
            else if (_frameClock != null)
                StopAnimationTimers();

            // Keep the original border and tilt timer in plain/paused mode.
            _animTimer.Enabled = _frameClock == null;
        }
        else
        {
            StopAnimationTimers();
            ReleaseCharacter();
        }
    }

    private void ResetTiltTarget()
    {
        _hovered = false;
        _targetRx = 0f;
        _targetRy = 0f;
        _targetSheen = 0f;
    }

    private void ResetTiltImmediate()
    {
        _hovered = false;
        _targetRx = _currentRx = 0f;
        _targetRy = _currentRy = 0f;
        _targetSheen = _currentSheen = 0f;
    }

    private bool IsCurrentlyTilted =>
        Math.Abs(_currentRx) > 0.04f || Math.Abs(_currentRy) > 0.04f || _currentSheen > 0.01f;

    private bool AdvanceAnimationIfDue(double minStepSeconds)
    {
        if (_captureFrozen)
        {
            return false;
        }

        if (!_flowClock.IsRunning)
        {
            _flowClock.Start();
            _lastClockTicks = _flowClock.ElapsedTicks;
            return false;
        }

        long nowTicks = _flowClock.ElapsedTicks;
        double rawDt = (nowTicks - _lastClockTicks) / (double)Stopwatch.Frequency;
        if (rawDt < minStepSeconds)
        {
            return false;
        }

        _lastClockTicks = nowTicks;
        double dt = Math.Clamp(rawDt, 0.001, 0.08);

        double cycleSeconds = 5.0 - _currentSheen * 1.9;
        _flowPhase = (float)((_flowPhase + dt / cycleSeconds) % 1.0);

        float ease = 1f - MathF.Pow(1f - 0.22f, (float)(dt * 60.0));
        float sheenEase = 1f - MathF.Pow(1f - 0.20f, (float)(dt * 60.0));
        _currentRx += (_targetRx - _currentRx) * ease;
        _currentRy += (_targetRy - _currentRy) * ease;
        _currentSheen += (_targetSheen - _currentSheen) * sheenEase;

        if (Math.Abs(_targetRx - _currentRx) < 0.03f) _currentRx = _targetRx;
        if (Math.Abs(_targetRy - _currentRy) < 0.03f) _currentRy = _targetRy;
        if (Math.Abs(_targetSheen - _currentSheen) < 0.01f) _currentSheen = _targetSheen;
        AdvanceCharacter();
        return true;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (!ShouldRunAnimation())
        {
            StopAnimationTimers();
            ReleaseCharacter();
            return;
        }

        if (_frameClock != null && !_frameClock.ScheduleNext())
        {
            StopAnimationTimers();
            _animTimer.Start();
        }

        if (AdvanceAnimationIfDue(minStepSeconds: 0.006))
        {
            InvalidateStage();
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 仅当本帧的静态舞台能覆盖整个脏区时才跳过背景。动画状态只在计时器和鼠标事件中推进，
        // 避免 OnPaint 临时切到透明的倾斜帧，露出未初始化的双缓冲区。
        if (!IsCurrentlyTilted
            && _previewRect.Width > 10f && _previewRect.Height > 10f
            && _stageBounds.Width > 2
            && _stageBounds.Height > 2
            && _stageBounds.Contains(e.ClipRectangle))
        {
            return;
        }

        AppCanvasPanel.PaintBackgroundFor(this, e.Graphics, e.ClipRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int dpi = ResolveEffectiveDpi();

        int headerBottom = _stageBounds.Top > 0 ? _stageBounds.Top : DarkPalette.S(54f, dpi);
        if (e.ClipRectangle.Top < headerBottom)
        {
            DarkPalette.ConfigureHighQuality(g);
            EnsureHeaderFonts(dpi);

            int left = (int)_previewRect.Left;
            int maxContentW = (int)_previewRect.Width;
            int top = _previewTop;
            bool narrow = _styleBar.Top > top + DarkPalette.S(30f, dpi);
            float titleMaxW = narrow ? maxContentW : Math.Max(120f, _styleBar.Left - left - DarkPalette.Sf(14f, dpi));

            using var tBrush = new SolidBrush(DarkPalette.TextPrimary);
            using var sBrush = new SolidBrush(DarkPalette.TextMuted);
            using var sfL = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            string heading = _mode switch
            {
                DisplayMode.Preview => $"手动预览 · {ShareCardLevel.NameOf(_character)}",
                DisplayMode.Cycle => $"轮播 · {ShareCardLevel.NameOf(_character)}",
                _ => "海报预览"
            };
            string note = !HasCharacter ? "移动鼠标可查看倾斜效果"
                : _mode == DisplayMode.Automatic ? "拖动选档或按 1–7 · 空格暂停"
                : ShareCardLevel.RangeLabel(_character, _unitMode) + " Token · 0 恢复自动";
            g.DrawString(heading, _headerTitleFont!, tBrush, new RectangleF(left, top, titleMaxW, DarkPalette.Sf(19f, dpi)), sfL);
            g.DrawString(note,
                _headerSubFont!, sBrush, new RectangleF(left, top + DarkPalette.Sf(21f, dpi), titleMaxW, DarkPalette.Sf(16f, dpi)), sfL);
        }

        if (_previewRect.Width <= 10f || _previewRect.Height <= 10f)
        {
            return;
        }

        if (_stageBounds.Width > 0 && !e.ClipRectangle.IntersectsWith(_stageBounds))
        {
            return;
        }

        CachedSkinBuffers skin = EnsureSkin1xSync(_posterStyle, _previewRect, dpi);
        CometRenderCache comet = EnsureCometCache(_posterStyle, dpi);

        float rad = DarkPalette.Sf(20f, dpi);
        PointF[] baseTrack = EnsurePerimeterTrack(_previewRect, rad);
        bool isTilted = IsCurrentlyTilted;

        if (!isTilted)
        {
            Bitmap stageBmp = EnsureStaticStage1x(skin, _posterStyle, _stageBounds, _previewRect, dpi);
            BlitOpaqueFast(g, stageBmp, _stageBounds, e.ClipRectangle);
            PaintOrbitingFlowBorderWithCache(
                g,
                comet,
                baseTrack,
                _previewRect,
                rad,
                _flowPhase,
                hoverBoost: 0f,
                drawBaseEdge: false,
                isWarped: false);
            PaintCharacter(g);
            return;
        }

        DarkPalette.ConfigureHighQuality(g);
        // The moving shadow consists of three translucent full-card fills.
        // Keep antialiased edges without gamma-correcting the entire stage.
        g.CompositingQuality = CompositingQuality.HighSpeed;
        PaintDynamicShadow(g, _previewRect, dpi);

        float cx = _previewRect.X + _previewRect.Width * 0.5f;
        float cy = _previewRect.Y + _previewRect.Height * 0.5f;
        float hw = skin.BaseW * 0.5f;
        float hh = skin.BaseH * 0.5f;
        float perspD = DarkPalette.Sf(1100f, dpi);

        double radX = _currentRx * (Math.PI / 180.0);
        double radY = _currentRy * (Math.PI / 180.0);
        double cosX = Math.Cos(radX);
        double sinX = Math.Sin(radX);
        double cosY = Math.Cos(radY);
        double sinY = Math.Sin(radY);

        PointF ProjectOffset(float u0, float v0)
        {
            double x1 = u0;
            double y1 = v0 * cosX;
            double z1 = v0 * sinX;

            double x2 = x1 * cosY + z1 * sinY;
            double y2 = y1;
            double z2 = -x1 * sinY + z1 * cosY;

            double scale = perspD / Math.Max(200.0, perspD - z2);
            return new PointF((float)(cx + x2 * scale), (float)(cy + y2 * scale));
        }

        float ox = _stageBounds.X;
        float oy = _stageBounds.Y;
        PointF p0 = ProjectOffset(-hw, -hh);
        PointF p1 = ProjectOffset(hw, -hh);
        PointF p2 = ProjectOffset(hw, hh);
        PointF p3 = ProjectOffset(-hw, hh);

        // The character and border keep moving while the mouse is still. Reuse
        // the projected data layer until its content, geometry or lighting changes.
        var warp = new WarpKey(skin, _previewRect, _stageBounds, _mouseNorm, _currentRx, _currentRy, _currentSheen);
        bool reuse = _lastWarp == warp;
        if (reuse || RenderPerspectiveWarp(
            skin.Base1xPixels,
            skin.BaseW,
            skin.BaseH,
            dpi,
            rad,
            new PointF(p0.X - ox, p0.Y - oy),
            new PointF(p1.X - ox, p1.Y - oy),
            new PointF(p2.X - ox, p2.Y - oy),
            new PointF(p3.X - ox, p3.Y - oy)))
        {
            BlitAlphaFast(g, _warpBitmap!, _stageBounds.X, _stageBounds.Y, _warpW, _warpH);

            if (!reuse)
            {
                for (int i = 0; i < baseTrack.Length; i++)
                    _warpedTrack[i] = ProjectOffset(baseTrack[i].X - cx, baseTrack[i].Y - cy);
                _lastWarp = warp;
            }

            PaintOrbitingFlowBorderWithCache(
                g,
                comet,
                _warpedTrack,
                _previewRect,
                rad,
                _flowPhase,
                hoverBoost: _currentSheen,
                drawBaseEdge: true,
                isWarped: true);

            // Move the raised character with the card at the contact point.
            // Keeping the artwork separate allows hair and aura to break the edge.
            float anchorX = _previewRect.Right - CharacterBounds(_previewRect).Width * .39f;
            float anchorY = _previewRect.Bottom - _previewRect.Height * .065f;
            PointF contact = ProjectOffset(anchorX - cx, anchorY - cy);
            PaintCharacter(g, new PointF(contact.X - anchorX, contact.Y - anchorY));
        }
        else
        {
            g.DrawImageUnscaled(skin.Base1x, (int)Math.Round(_previewRect.X) - 1, (int)Math.Round(_previewRect.Y) - 1);
            PaintOrbitingFlowBorderWithCache(
                g,
                comet,
                baseTrack,
                _previewRect,
                rad,
                _flowPhase,
                hoverBoost: _currentSheen,
                drawBaseEdge: true,
                isWarped: false);
            PaintCharacter(g);
        }
    }

    // ==================== 三皮肤无锁缓存、静态舞台预合成与分步空闲预热 ====================

    private void InvalidateAllSkinCaches()
    {
        // 首次建立尺寸键也会走到这里。让正在执行的预热从当前皮肤重新开始，保留后续 tick。
        _warmupStep = 0;
        _hasRenderedData = false;
        DisposeSkinCacheEntries();
    }

    private void InvalidateStaticStagesOnly()
    {
        foreach (var kv in _skinCache)
        {
            kv.Value.InvalidateStaticStage();
        }
    }

    private void DisposeSkinCacheEntries()
    {
        _lastWarp = null;
        foreach (var kv in _skinCache)
        {
            kv.Value.Dispose();
        }

        _skinCache.Clear();
    }

    private void DisposeCometCacheEntries()
    {
        foreach (var kv in _cometCache)
        {
            kv.Value.Dispose();
        }

        _cometCache.Clear();
        _cometCacheDpi = 0;
    }

    private void RestartIdleWarmup(int initialDelayMs)
    {
        if (_captureFrozen || IsDisposed || Visible)
        {
            return;
        }

        _idleWarmupTimer.Stop();
        _warmupStep = 0;
        _idleWarmupTimer.Interval = Math.Max(30, initialDelayMs);
        _idleWarmupTimer.Start();
    }

    private void OnIdleWarmupTick(object? sender, EventArgs e)
    {
        // 一旦用户已切到战绩卡页面，立即终止空闲预热，100% 保证流光动画绝不被任何额外绘图打断！
        if (_captureFrozen || IsDisposed || Visible)
        {
            _idleWarmupTimer.Stop();
            return;
        }

        EnsureHostFormHooked();
        Form? form = _hookedForm ?? FindForm();
        if (form is null || !form.Visible || form.WindowState == FormWindowState.Minimized)
        {
            _idleWarmupTimer.Stop();
            return;
        }

        if (Parent is Control parentHost && parentHost.ClientSize.Width > 0 && parentHost.ClientSize.Height > 0)
        {
            if (Size != parentHost.ClientSize)
            {
                Size = parentHost.ClientSize;
            }
        }

        LayoutControls();
        if (_previewRect.Width <= 10f || _previewRect.Height <= 10f)
        {
            _idleWarmupTimer.Stop();
            return;
        }

        int dpi = ResolveEffectiveDpi();
        SharePosterStyle[] order = BuildPrebakeOrder(_posterStyle);

        if (_warmupStep < order.Length)
        {
            SharePosterStyle style = order[_warmupStep];
            CachedSkinBuffers skin = EnsureSkin1xSync(style, _previewRect, dpi);
            EnsureCometCache(style, dpi);
            if (style == _posterStyle && _stageBounds.Width > 2 && _stageBounds.Height > 2)
            {
                EnsureStaticStage1x(skin, style, _stageBounds, _previewRect, dpi);
            }

            _warmupStep++;
            _idleWarmupTimer.Interval = 38;
            return;
        }

        EnsurePerimeterTrack(_previewRect, DarkPalette.Sf(20f, dpi));
        WarmupJitOnce(dpi);
        _idleWarmupTimer.Stop();
    }

    private void WarmupJitOnce(int dpi)
    {
        if (_jitWarmedUp)
        {
            return;
        }

        _jitWarmedUp = true;
        try
        {
            using var tinyBmp = new Bitmap(24, 24, PixelFormat.Format32bppPArgb);
            tinyBmp.SetResolution(dpi, dpi);
            using var tg = Graphics.FromImage(tinyBmp);
            var tinyRect = new Rectangle(0, 0, 24, 24);
            using var tinySource = new Bitmap(24, 24, PixelFormat.Format32bppPArgb);
            BlitOpaqueFast(tg, tinySource, tinyRect, tinyRect);

            var sampleCard = _previewRect.Width > 10f ? _previewRect : new RectangleF(2f, 2f, 20f, 20f);
            float rad = DarkPalette.Sf(20f, dpi);
            PointF[] track = EnsurePerimeterTrack(sampleCard, rad);
            CometRenderCache comet = EnsureCometCache(_posterStyle, dpi);
            PaintOrbitingFlowBorderWithCache(tg, comet, track, sampleCard, rad, 0.12f, 0f, drawBaseEdge: false, isWarped: false);

            int[] dummySrc = new int[16 * 16];
            Array.Fill(dummySrc, unchecked((int)0xFF224466));
            int[] dummyDst = new int[16 * 16];
            RasterizePerspectiveBuffer(
                dummySrc,
                16,
                16,
                dummyDst,
                16,
                16,
                cardRadPx: 3.0,
                _mouseNorm.X,
                _mouseNorm.Y,
                sheenStrength: 0.1,
                tiltShadeX: 0.1,
                tiltShadeY: 0.1,
                isGold: false,
                new PointF(1f, 1f),
                new PointF(15f, 1.5f),
                new PointF(14.5f, 15f),
                new PointF(1.5f, 14.5f),
                out _,
                out _);
        }
        catch
        {
            // JIT 热身容错，绝不影响正常逻辑
        }
    }

    private PosterRenderData BuildRenderData()
    {
        ResolvedRangeInfo rangeInfo = ResolveRangeInfo(_snapshot, _rangeDisplayLabel);
        return BuildRenderData(_snapshot, _unitMode, rangeInfo);
    }

    private static PosterRenderData BuildRenderData(
        TokenSnapshot? snapshot,
        TokenUnitMode unitMode,
        ResolvedRangeInfo rangeInfo)
    {
        string periodLabel = rangeInfo.PosterPillText;
        double hitRate = snapshot?.CacheHitRate ?? 0.0;
        string rankLabel = hitRate >= 0.92 ? "★ 缓存大师 · 极速复用"
            : hitRate >= 0.80 ? "★ 缓存达人 · 高效复用"
            : hitRate >= 0.50 ? "★ 算力极客 · 稳步进化"
            : "★ 本地算力先锋";

        string totalStr = snapshot is not null ? TokenAggregatorService.FormatTokens(snapshot.TotalTokens, unitMode) : "--";
        string callsCountStr = snapshot is not null ? $"{snapshot.TotalCalls:N0} 次调用" : "等待本地数据";
        string hitPillStr = snapshot is not null ? $"缓存命中 {TokenAggregatorService.FormatPercent(snapshot.CacheHitRate)}" : "缓存 --";

        double savedUsd = snapshot?.CacheSavedUsd ?? 0.0;
        double estUsd = snapshot?.EstimatedCostUsd ?? 0.0;
        double fullUsd = savedUsd + estUsd;
        string savedStr = snapshot is not null ? FormatShareUsd(savedUsd) : "$0.00";
        string costSub = snapshot is not null
            ? $"预估 API 费用  {FormatShareUsd(estUsd)}"
            : "预估 API 费用 $0.00";
        string? saveRatioPill = fullUsd > 1e-6 && savedUsd > 1e-6
            ? $"已省 {savedUsd * 100.0 / fullUsd:0.0}%"
            : null;

        var topModelRow = snapshot?.ByModel.FirstOrDefault();
        string topModel = topModelRow?.ModelName ?? "-";
        Color topModelToolCol = topModelRow is not null ? DarkPalette.GetToolColor(topModelRow.Tool) : Color.FromArgb(0x38, 0xBD, 0xF8);
        int streakDays = snapshot?.Analytics?.CurrentStreakDays ?? 0;

        // 连续活跃天数来自近一年滚动记录，非「今日 / 全部时间」范围时明确标明「截至今日连续活跃」，消除短周期语义歧义
        bool isDirectStreakScope = snapshot is null || snapshot.Range is TimeRangePreset.Today or TimeRangePreset.AllTime;
        string streakLabel = streakDays >= 2
            ? (isDirectStreakScope ? $"◆ 连续活跃 {streakDays} 天" : $"◆ 截至今日连续活跃 {streakDays} 天")
            : string.Empty;

        long dsh = snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Dsh)?.TotalTokens ?? 0;
        long cdx = snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Codex)?.TotalTokens ?? 0;
        long agy = snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.Antigravity)?.TotalTokens ?? 0;
        long claude = snapshot?.ByTool.FirstOrDefault(t => t.Tool == ToolSource.ClaudeCode)?.TotalTokens ?? 0;

        return new PosterRenderData(
            PeriodLabel: periodLabel,
            RankLabel: rankLabel,
            TotalStr: totalStr,
            CallsCountStr: callsCountStr,
            HitPillStr: hitPillStr,
            SavedStr: savedStr,
            CostSub: costSub,
            SaveRatioPill: saveRatioPill,
            TopModel: topModel,
            TopModelToolCol: topModelToolCol,
            StreakDays: streakDays,
            StreakLabel: streakLabel,
            DshTokens: dsh,
            CodexTokens: cdx,
            AgyTokens: agy,
            ClaudeCodeTokens: claude,
            DateStamp: rangeInfo.FooterStamp);
    }

    private CachedSkinBuffers EnsureSkin1xSync(SharePosterStyle style, RectangleF cardRect, int dpi)
    {
        int targetW = Math.Max(4, (int)Math.Round(cardRect.Width) + 2);
        int targetH = Math.Max(4, (int)Math.Round(cardRect.Height) + 2);

        if (_cachedTargetW != targetW || _cachedTargetH != targetH || _cachedDpi != dpi)
        {
            InvalidateAllSkinCaches();
            _cachedTargetW = targetW;
            _cachedTargetH = targetH;
            _cachedDpi = dpi;
        }

        if (_skinCache.TryGetValue(style, out CachedSkinBuffers? existing))
        {
            return existing;
        }

        PosterRenderData data = BuildRenderData();
        CachedSkinBuffers created = BuildSkin1xBuffers(style, targetW, targetH, dpi, in data, HasCharacter);
        _skinCache[style] = created;
        _lastRenderedData = data;
        _hasRenderedData = true;
        return created;
    }

    private Bitmap EnsureStaticStage1x(
        CachedSkinBuffers skin,
        SharePosterStyle style,
        Rectangle stageBounds,
        RectangleF cardRect,
        int dpi)
    {
        AppThemeSkin appSkin = DarkPalette.CurrentSkin;
        if (skin.StaticStage1x is not null
            && skin.StageBounds == stageBounds
            && skin.StageAppSkin == appSkin
            && Math.Abs(skin.StageCardRect.X - cardRect.X) < 0.25f
            && Math.Abs(skin.StageCardRect.Y - cardRect.Y) < 0.25f
            && Math.Abs(skin.StageCardRect.Width - cardRect.Width) < 0.25f
            && Math.Abs(skin.StageCardRect.Height - cardRect.Height) < 0.25f)
        {
            return skin.StaticStage1x;
        }

        skin.InvalidateStaticStage();

        int sw = Math.Max(4, stageBounds.Width);
        int sh = Math.Max(4, stageBounds.Height);
        var stageBmp = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
        stageBmp.SetResolution(dpi, dpi);

        using (var sg = Graphics.FromImage(stageBmp))
        {
            // 1. 贴入宿主 AppCanvasPanel 对应坐标的背景切片（含极光与点阵网格）
            sg.TranslateTransform(-stageBounds.X, -stageBounds.Y);
            AppCanvasPanel.PaintBackgroundFor(this, sg, stageBounds);

            // 2. 预烘焙静态 3 层圆角柔影
            DarkPalette.ConfigureHighQuality(sg);
            PaintShadowCore(sg, cardRect, dpi, shiftX: 0f, shiftY: DarkPalette.Sf(7.5f, dpi), sheen: 0f);

            // 3. 1:1 整数像素无损贴入海报本体
            int drawX = (int)Math.Round(cardRect.X) - 1;
            int drawY = (int)Math.Round(cardRect.Y) - 1;
            sg.InterpolationMode = InterpolationMode.NearestNeighbor;
            sg.PixelOffsetMode = PixelOffsetMode.None;
            sg.SmoothingMode = SmoothingMode.None;
            sg.DrawImage(
                skin.Base1x,
                new Rectangle(drawX, drawY, skin.BaseW, skin.BaseH),
                0,
                0,
                skin.BaseW,
                skin.BaseH,
                GraphicsUnit.Pixel);

            // 4. 预烘焙卡片四周微光细边（静止态每帧无需重复创建 GraphicsPath 画边框）
            DarkPalette.ConfigureHighQuality(sg);
            CometRenderCache comet = EnsureCometCache(style, dpi);
            using var edgePen = new Pen(comet.BaseEdgeColor, Math.Max(1f, DarkPalette.Sf(1.1f, dpi)));
            DarkPalette.DrawRoundedRect(sg, edgePen, cardRect, DarkPalette.Sf(20f, dpi));
        }

        skin.StaticStage1x = stageBmp;
        skin.StageBounds = stageBounds;
        skin.StageCardRect = cardRect;
        skin.StageAppSkin = appSkin;
        return stageBmp;
    }

    private static void BlitOpaqueFast(Graphics g, Bitmap src, Rectangle destBounds, Rectangle clipRect)
    {
        Rectangle dirty = Rectangle.Intersect(destBounds, clipRect);
        if (dirty.Width <= 0 || dirty.Height <= 0)
        {
            dirty = destBounds;
        }

        int srcX = dirty.X - destBounds.X;
        int srcY = dirty.Y - destBounds.Y;
        if (srcX < 0 || srcY < 0 || srcX + dirty.Width > src.Width || srcY + dirty.Height > src.Height)
        {
            dirty = new Rectangle(destBounds.X, destBounds.Y, Math.Min(destBounds.Width, src.Width), Math.Min(destBounds.Height, src.Height));
            srcX = 0;
            srcY = 0;
        }

        CompositingMode oldCompMode = g.CompositingMode;
        CompositingQuality oldCompQual = g.CompositingQuality;
        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldOffset = g.PixelOffsetMode;
        SmoothingMode oldSmooth = g.SmoothingMode;

        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.None;
        g.SmoothingMode = SmoothingMode.None;

        g.DrawImage(src, dirty, srcX, srcY, dirty.Width, dirty.Height, GraphicsUnit.Pixel);

        g.CompositingMode = oldCompMode;
        g.CompositingQuality = oldCompQual;
        g.InterpolationMode = oldInterp;
        g.PixelOffsetMode = oldOffset;
        g.SmoothingMode = oldSmooth;
    }

    private static void BlitAlphaFast(Graphics g, Bitmap src, int destX, int destY, int width, int height)
    {
        CompositingQuality oldCompQual = g.CompositingQuality;
        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldOffset = g.PixelOffsetMode;
        SmoothingMode oldSmooth = g.SmoothingMode;

        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.None;
        g.SmoothingMode = SmoothingMode.None;

        g.DrawImage(src, new Rectangle(destX, destY, width, height), 0, 0, width, height, GraphicsUnit.Pixel);

        g.CompositingQuality = oldCompQual;
        g.InterpolationMode = oldInterp;
        g.PixelOffsetMode = oldOffset;
        g.SmoothingMode = oldSmooth;
    }

    private static SharePosterStyle[] BuildPrebakeOrder(SharePosterStyle active) => active switch
    {
        SharePosterStyle.Gold => [SharePosterStyle.Gold, SharePosterStyle.Cyber, SharePosterStyle.Paper],
        SharePosterStyle.Paper => [SharePosterStyle.Paper, SharePosterStyle.Cyber, SharePosterStyle.Gold],
        _ => [SharePosterStyle.Cyber, SharePosterStyle.Gold, SharePosterStyle.Paper]
    };

    private static CachedSkinBuffers BuildSkin1xBuffers(SharePosterStyle style, int targetW, int targetH, int dpi, in PosterRenderData data, bool withCharacter)
    {
        var bmp = new Bitmap(targetW, targetH, PixelFormat.Format32bppPArgb);
        bmp.SetResolution(dpi, dpi);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            // 直接按预览分辨率绘制文字及图形，避免放大位图时小字发虚。
            int byWidth = (int)Math.Round((targetW - 2) * 96d / 828);
            int renderDpi = withCharacter ? Math.Max(60, byWidth) : Math.Max(dpi, byWidth);
            renderDpi = Math.Min(renderDpi, Math.Max(48, (int)((targetH - 2) * 96d / 298)));
            PaintPosterCore(g, new RectangleF(1f, 1f, targetW - 2f, targetH - 2f), renderDpi, style, in data, withCharacter);
        }

        int[] pixels = CopyPArgbPixels(bmp);
        return new CachedSkinBuffers(bmp, pixels, targetW, targetH, dpi);
    }

    private static int[] CopyPArgbPixels(Bitmap bmp)
    {
        var pixels = new int[bmp.Width * bmp.Height];
        var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            Marshal.Copy(bd.Scan0, pixels, 0, pixels.Length);
        }
        finally
        {
            bmp.UnlockBits(bd);
        }

        return pixels;
    }

    private void CopySummaryToClipboard()
    {
        if (_snapshot is null)
        {
            ShowToast("暂无可复制的本地统计数据", isWarning: true);
            return;
        }

        ResolvedRangeInfo info = ResolveRangeInfo(_snapshot, _rangeDisplayLabel);
        string topModel = _snapshot.ByModel.FirstOrDefault()?.ModelName ?? "-";
        var sb = new StringBuilder();
        sb.AppendLine($"Tokra Pro · {info.SummaryTitle}");
        if (!string.IsNullOrEmpty(info.ExactDateSpan)
            && !info.SummaryTitle.Contains(info.ExactDateSpan, StringComparison.Ordinal))
        {
            sb.AppendLine($"统计周期: {info.ExactDateSpan}");
        }

        if (!string.IsNullOrEmpty(info.ToolDisplayName))
        {
            sb.AppendLine($"筛选工具: {info.ToolDisplayName}");
        }

        sb.AppendLine($"总消耗: {TokenAggregatorService.FormatTokens(_snapshot.TotalTokens, _unitMode)} ({_snapshot.TotalCalls:N0} 次调用)");
        sb.AppendLine($"缓存命中率: {TokenAggregatorService.FormatPercent(_snapshot.CacheHitRate)} (缓存已省 {FormatShareUsdForText(_snapshot.CacheSavedUsd)})");
        sb.AppendLine($"预估 API 费用: {FormatShareUsdForText(_snapshot.EstimatedCostUsd)}");
        sb.Append($"主力模型: {topModel}");

        try
        {
            Clipboard.SetText(sb.ToString());
            ShowToast("已复制算力战绩摘要到剪贴板！", isWarning: false);
        }
        catch
        {
            ShowToast("剪贴板暂时被占用，请重试", isWarning: true);
        }
    }

    private void ExportPosterPng()
    {
        TokenSnapshot? lockedSnapshot = _snapshot;
        if (lockedSnapshot is null)
        {
            ShowToast("暂无可导出的本地统计数据", isWarning: true);
            return;
        }

        // 在弹出保存对话框之前一次性锁定数据快照、周期信息与海报风格，杜绝弹窗期间后台刷新造成文件名与图像错位
        TokenUnitMode lockedUnitMode = _unitMode;
        string? lockedRangeLabel = _rangeDisplayLabel;
        SharePosterStyle lockedStyle = _posterStyle;
        using Bitmap? lockedCharacter = SnapshotCharacter();
        ResolvedRangeInfo lockedInfo = ResolveRangeInfo(lockedSnapshot, lockedRangeLabel);
        PosterRenderData lockedData = BuildRenderData(lockedSnapshot, lockedUnitMode, lockedInfo);

        using var dlg = new SaveFileDialog
        {
            Title = "保存 AI 算力战绩卡 (2x 高清 PNG)",
            Filter = "PNG 图像 (*.png)|*.png",
            FileName = $"Tokra-Card-{lockedInfo.FileNameSlug}.png"
        };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        try
        {
            using Bitmap bmp = RenderHighResExport(in lockedData, lockedStyle, lockedCharacter, scale: 2);
            bmp.Save(dlg.FileName, ImageFormat.Png);
            ShowToast("已保存 2x 高清战绩卡 PNG！", isWarning: false);
        }
        catch (Exception ex)
        {
            ShowToast($"导出失败：{ex.Message}", isWarning: true);
        }
    }

    private Bitmap RenderHighResExport(in PosterRenderData lockedData, SharePosterStyle lockedStyle, Bitmap? character, int scale = 2)
    {
        int exportDpi = ResolveEffectiveDpi() * scale;
        bool withCharacter = character is not null;
        int margin = DarkPalette.S(withCharacter ? 42f : 16f, exportDpi);
        int top = withCharacter ? DarkPalette.S(194, exportDpi) : margin;
        int cardW = withCharacter ? DarkPalette.S(828, exportDpi) : Math.Max(640, (int)Math.Round(_cardRect.Width)) * scale;
        int cardH = withCharacter ? DarkPalette.S(366, exportDpi) : Math.Max(348, (int)Math.Round(_cardRect.Height)) * scale;
        int totalW = withCharacter ? DarkPalette.S(960, exportDpi) : cardW + margin * 2;
        int totalH = withCharacter ? DarkPalette.S(600, exportDpi) : top + cardH + margin;

        var bmp = new Bitmap(totalW, totalH, PixelFormat.Format32bppArgb);
        bmp.SetResolution(exportDpi, exportDpi);
        using var g = Graphics.FromImage(bmp);
        DarkPalette.ConfigureHighQuality(g);
        g.Clear(Color.Transparent);

        var destRect = new RectangleF(margin, top, cardW, cardH);
        float rad = DarkPalette.Sf(20f, exportDpi);
        PaintExportShadow(g, destRect, rad, exportDpi);
        PaintPosterCore(g, destRect, exportDpi, lockedStyle, in lockedData, withCharacter);

        PointF[] exportTrack = BuildPerimeterPoints(destRect, rad);
        using CometRenderCache exportComet = BuildCometRenderCache(lockedStyle, exportDpi);
        PaintOrbitingFlowBorderWithCache(
            g,
            exportComet,
            exportTrack,
            destRect,
            rad,
            phase: 0.09f,
            hoverBoost: 0.55f,
            drawBaseEdge: true,
            isWarped: false);
        if (character is not null) DrawCharacter(g, character, CharacterBounds(destRect), export: true);
        return bmp;
    }

    private void ShowToast(string msg, bool isWarning = false)
    {
        _toastPopup.Show(this, msg, isWarning);
    }

    private readonly record struct ResolvedRangeInfo(
        string RangeTitle,
        string PosterPillText,
        string SummaryTitle,
        string FooterStamp,
        string? ExactDateSpan,
        string? ToolDisplayName,
        string FileNameSlug);

    private static ResolvedRangeInfo ResolveRangeInfo(TokenSnapshot? snapshot, string? rangeDisplayLabel)
    {
        string? toolDisplay = snapshot?.ToolFilter is ToolSource tf ? DarkPalette.GetToolDisplayName(tf) : null;
        string toolSuffix = toolDisplay is not null ? $" · {toolDisplay}" : string.Empty;

        string? exactSpan = FormatDateSpan(snapshot?.From, snapshot?.To);
        string? compactSpanForFile = FormatCompactDateSpanForFile(snapshot?.From, snapshot?.To);

        string rangeTitle;
        if (!string.IsNullOrWhiteSpace(rangeDisplayLabel))
        {
            rangeTitle = rangeDisplayLabel.Trim();
        }
        else if (snapshot is null)
        {
            rangeTitle = "今日";
        }
        else if (snapshot.Range == TimeRangePreset.Custom)
        {
            rangeTitle = exactSpan ?? "自定义范围";
        }
        else
        {
            rangeTitle = snapshot.Range switch
            {
                TimeRangePreset.Today => "今日",
                TimeRangePreset.Last7Days => "近 7 天",
                TimeRangePreset.Last30Days => "近 30 天",
                TimeRangePreset.AllTime => "全部时间",
                _ => exactSpan ?? "当前范围"
            };
        }

        // 海报胶囊文案：短预设保留「xxx算力账单」，具体日期区间直接展示日期范围，绝不回落为「全部」
        bool looksLikeDateSpan = rangeTitle.Contains('-', StringComparison.Ordinal)
            || rangeTitle.Contains('/', StringComparison.Ordinal)
            || rangeTitle.Contains('至', StringComparison.Ordinal);

        string basePeriodText = looksLikeDateSpan
            ? rangeTitle
            : (rangeTitle.EndsWith("算力账单", StringComparison.Ordinal) ? rangeTitle : $"{rangeTitle}算力账单");

        string posterPillText = toolDisplay is not null ? $"{basePeriodText} · {toolDisplay}" : basePeriodText;
        string summaryTitle = basePeriodText;

        // 海报底部右侧注脚：明确体现真实统计周期与工具口径
        string footerStamp;
        if (exactSpan is not null)
        {
            if (rangeTitle.Contains(exactSpan, StringComparison.Ordinal))
            {
                footerStamp = $"{exactSpan}{toolSuffix}";
            }
            else
            {
                footerStamp = $"{rangeTitle} ({exactSpan}){toolSuffix}";
            }
        }
        else
        {
            string todayStamp = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            footerStamp = $"{rangeTitle} · {todayStamp}{toolSuffix}";
        }

        // 安全默认导出文件名段（优先包含真实日期范围或预设名称）
        string slugCore;
        if (compactSpanForFile is not null)
        {
            slugCore = looksLikeDateSpan
                ? compactSpanForFile
                : $"{SanitizeFileNameSegment(rangeTitle)}-{compactSpanForFile}";
        }
        else
        {
            string sanitized = SanitizeFileNameSegment(rangeTitle);
            slugCore = string.IsNullOrEmpty(sanitized)
                ? DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)
                : $"{sanitized}-{DateTime.Now:yyyyMMdd}";
        }

        if (toolDisplay is not null)
        {
            string toolSlug = SanitizeFileNameSegment(toolDisplay);
            if (!string.IsNullOrEmpty(toolSlug))
            {
                slugCore = $"{slugCore}-{toolSlug}";
            }
        }

        return new ResolvedRangeInfo(
            RangeTitle: rangeTitle,
            PosterPillText: posterPillText,
            SummaryTitle: summaryTitle,
            FooterStamp: footerStamp,
            ExactDateSpan: exactSpan,
            ToolDisplayName: toolDisplay,
            FileNameSlug: slugCore);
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

    private static string? FormatCompactDateSpanForFile(DateOnly? from, DateOnly? to)
    {
        if (from.HasValue && to.HasValue)
        {
            DateOnly start = from.Value <= to.Value ? from.Value : to.Value;
            DateOnly end = from.Value <= to.Value ? to.Value : from.Value;
            return start == end
                ? start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : $"{start:yyyyMMdd}-{end:yyyyMMdd}";
        }

        if (from.HasValue) return from.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (to.HasValue) return to.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return null;
    }

    private static string SanitizeFileNameSegment(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(text.Length);
        bool prevDash = false;
        foreach (char ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch) || ch == '至' || ch == '/' || ch == '\\' || ch == ':' || Array.IndexOf(invalid, ch) >= 0)
            {
                if (!prevDash && sb.Length > 0)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevDash = false;
            }
        }

        return sb.ToString().Trim('-');
    }

    private static string FormatShareUsd(double usd)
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

    private static string FormatShareUsdForText(double usd)
    {
        if (double.IsNaN(usd) || double.IsInfinity(usd) || usd <= 0.0)
        {
            return "$0.00";
        }

        if (usd < 0.01)
        {
            return $"< $0.01 (${usd.ToString("0.0000", CultureInfo.InvariantCulture)})";
        }

        return ModelPricingService.FormatUsd(usd);
    }

    // ==================== 480 点周长轨道、零分配彗星流光与解析圆角 SDF 3D 透视 ====================

    private PointF[] EnsurePerimeterTrack(RectangleF cardRect, float rad)
    {
        if (_perimeterPts is not null
            && Math.Abs(_perimeterRect.X - cardRect.X) < 0.25f
            && Math.Abs(_perimeterRect.Y - cardRect.Y) < 0.25f
            && Math.Abs(_perimeterRect.Width - cardRect.Width) < 0.25f
            && Math.Abs(_perimeterRect.Height - cardRect.Height) < 0.25f
            && Math.Abs(_perimeterRad - rad) < 0.25f)
        {
            return _perimeterPts;
        }

        _perimeterRect = cardRect;
        _perimeterRad = rad;
        _perimeterPts = BuildPerimeterPoints(cardRect, rad);
        return _perimeterPts;
    }

    private static PointF[] BuildPerimeterPoints(RectangleF rect, float radius)
    {
        float maxRadius = Math.Max(0f, Math.Min(rect.Width, rect.Height) * 0.48f);
        float r = Math.Clamp(radius, Math.Min(1f, maxRadius), maxRadius);
        float topLen = Math.Max(0f, rect.Width - 2f * r);
        float sideLen = Math.Max(0f, rect.Height - 2f * r);
        float arcLen = (float)(Math.PI * 0.5 * r);
        float totalLen = topLen * 2f + sideLen * 2f + arcLen * 4f;

        var pts = new PointF[PerimeterSampleCount];
        float s0 = topLen;
        float s1 = s0 + arcLen;
        float s2 = s1 + sideLen;
        float s3 = s2 + arcLen;
        float s4 = s3 + topLen;
        float s5 = s4 + arcLen;
        float s6 = s5 + sideLen;

        float x = rect.X;
        float y = rect.Y;
        float right = rect.Right;
        float bottom = rect.Bottom;

        for (int i = 0; i < PerimeterSampleCount; i++)
        {
            float d = (i / (float)PerimeterSampleCount) * totalLen;
            if (d < s0)
            {
                pts[i] = new PointF(x + r + d, y);
            }
            else if (d < s1)
            {
                double a = -Math.PI * 0.5 + (d - s0) / Math.Max(0.001f, r);
                pts[i] = new PointF((float)(right - r + Math.Cos(a) * r), (float)(y + r + Math.Sin(a) * r));
            }
            else if (d < s2)
            {
                pts[i] = new PointF(right, y + r + (d - s1));
            }
            else if (d < s3)
            {
                double a = (d - s2) / Math.Max(0.001f, r);
                pts[i] = new PointF((float)(right - r + Math.Cos(a) * r), (float)(bottom - r + Math.Sin(a) * r));
            }
            else if (d < s4)
            {
                pts[i] = new PointF(right - r - (d - s3), bottom);
            }
            else if (d < s5)
            {
                double a = Math.PI * 0.5 + (d - s4) / Math.Max(0.001f, r);
                pts[i] = new PointF((float)(x + r + Math.Cos(a) * r), (float)(bottom - r + Math.Sin(a) * r));
            }
            else if (d < s6)
            {
                pts[i] = new PointF(x, bottom - r - (d - s5));
            }
            else
            {
                double a = Math.PI + (d - s6) / Math.Max(0.001f, r);
                pts[i] = new PointF((float)(x + r + Math.Cos(a) * r), (float)(y + r + Math.Sin(a) * r));
            }
        }

        return pts;
    }

    private void PaintDynamicShadow(Graphics g, RectangleF cardRect, int dpi)
    {
        float shiftX = -_currentRy * DarkPalette.Sf(1.4f, dpi);
        float shiftY = DarkPalette.Sf(7.5f, dpi) + _currentRx * DarkPalette.Sf(1.1f, dpi);
        PaintShadowCore(g, cardRect, dpi, shiftX, shiftY, _currentSheen);
    }

    private static void PaintShadowCore(Graphics g, RectangleF cardRect, int dpi, float shiftX, float shiftY, float sheen)
    {
        float rad = DarkPalette.Sf(20f, dpi);
        float baseAlpha = DarkPalette.Current.IsLight ? 22f : 62f;
        float liftBoost = sheen * (DarkPalette.Current.IsLight ? 14f : 28f);

        for (int layer = 3; layer >= 1; layer--)
        {
            float inflate = DarkPalette.Sf(layer * 3.5f, dpi);
            var shRect = new RectangleF(
                cardRect.X + shiftX - inflate * 0.5f,
                cardRect.Y + shiftY - inflate * 0.25f,
                cardRect.Width + inflate,
                cardRect.Height + inflate * 0.72f);
            int alpha = Math.Clamp((int)Math.Round((baseAlpha + liftBoost) / (layer * 1.42f)), 4, 96);
            using var b = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
            DarkPalette.FillRoundedRect(g, b, shRect, rad + inflate * 0.3f);
        }
    }

    private static void PaintExportShadow(Graphics g, RectangleF cardRect, float rad, int dpi)
    {
        for (int layer = 3; layer >= 1; layer--)
        {
            float inflate = DarkPalette.Sf(layer * 3.0f, dpi);
            var shRect = new RectangleF(
                cardRect.X - inflate * 0.5f,
                cardRect.Y + DarkPalette.Sf(4f, dpi) - inflate * 0.2f,
                cardRect.Width + inflate,
                cardRect.Height + inflate * 0.65f);
            int alpha = Math.Clamp((int)Math.Round(52f / (layer * 1.45f)), 6, 70);
            using var b = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
            DarkPalette.FillRoundedRect(g, b, shRect, rad + inflate * 0.25f);
        }
    }

    private CometRenderCache EnsureCometCache(SharePosterStyle style, int dpi)
    {
        if (_cometCacheDpi != dpi)
        {
            DisposeCometCacheEntries();
            _cometCacheDpi = dpi;
        }

        if (_cometCache.TryGetValue(style, out CometRenderCache? existing))
        {
            return existing;
        }

        CometRenderCache created = BuildCometRenderCache(style, dpi);
        _cometCache[style] = created;
        return created;
    }

    private static CometRenderCache BuildCometRenderCache(SharePosterStyle style, int dpi)
    {
        GetFlowColors(
            style,
            out Color pTail, out Color pMid, out Color pHead, out Color pCore,
            out Color sTail, out Color sMid, out Color sHead, out Color sCore,
            out Color baseEdge);

        bool isLight = style == SharePosterStyle.Paper;
        var warpedEdgePen = new Pen(baseEdge, Math.Max(1f, DarkPalette.Sf(1.1f, dpi)))
        {
            LineJoin = LineJoin.Round
        };

        float baseOuterScale = isLight ? 1.15f : 0.94f;
        float baseMidScale = isLight ? 1.18f : 1.0f;

        CometTrackResources primary = BuildCometTrackResources(
            PrimaryCometSteps,
            pTail, pMid, pHead, pCore,
            dpi,
            baseOuterScale,
            baseMidScale,
            isLight);

        CometTrackResources secondary = BuildCometTrackResources(
            SecondaryCometSteps,
            sTail, sMid, sHead, sCore,
            dpi,
            baseOuterScale * 0.95f,
            baseMidScale * 0.98f,
            isLight);

        return new CometRenderCache(baseEdge, warpedEdgePen, primary, secondary);
    }

    private static CometTrackResources BuildCometTrackResources(
        int totalSteps,
        Color tailCol,
        Color midCol,
        Color headCol,
        Color coreCol,
        int dpi,
        float baseOuterScale,
        float baseMidScale,
        bool isLight)
    {
        CometPenGroup normalPens = BuildCometPenGroup(
            tailCol, midCol, headCol, coreCol,
            dpi,
            outerAlphaScale: baseOuterScale,
            midAlphaScale: baseMidScale,
            hoverBoost: 0f,
            isLight);

        CometPenGroup boostedPens = BuildCometPenGroup(
            tailCol, midCol, headCol, coreCol,
            dpi,
            outerAlphaScale: baseOuterScale * 1.35f,
            midAlphaScale: baseMidScale * 1.35f,
            hoverBoost: 1f,
            isLight);

        float flareR = DarkPalette.Sf(isLight ? 9.5f : 8.0f, dpi);
        float sparkArm = DarkPalette.Sf(isLight ? 8.6f : 7.6f, dpi);
        float halfSpan = Math.Max(flareR, sparkArm) + DarkPalette.Sf(2.5f, dpi);
        int spritePx = Math.Max(20, (int)Math.Ceiling(halfSpan * 2f));
        if ((spritePx & 1) == 1)
        {
            spritePx++;
        }

        var sprite = new Bitmap(spritePx, spritePx, PixelFormat.Format32bppPArgb);
        sprite.SetResolution(dpi, dpi);
        using (var sg = Graphics.FromImage(sprite))
        {
            DarkPalette.ConfigureHighQuality(sg);
            sg.Clear(Color.Transparent);
            float c = spritePx * 0.5f;

            Color flareCenter = isLight ? headCol : coreCol;
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(c - flareR, c - flareR, flareR * 2f, flareR * 2f);
                using var pgb = new PathGradientBrush(gp)
                {
                    CenterColor = Color.FromArgb(Math.Clamp((int)Math.Round((isLight ? 205f : 185f) * baseMidScale), 80, 240), flareCenter),
                    SurroundColors = [Color.FromArgb(0, headCol)],
                    FocusScales = new PointF(0.14f, 0.14f)
                };
                sg.FillPath(pgb, gp);
            }

            Color sparkCol = isLight ? headCol : coreCol;
            using (var sparkPen = new Pen(
                Color.FromArgb(Math.Clamp((int)Math.Round((isLight ? 235f : 210f) * baseMidScale), 100, 255), sparkCol),
                Math.Max(1f, DarkPalette.Sf(isLight ? 1.25f : 1.05f, dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            })
            {
                sg.DrawLine(sparkPen, c - sparkArm, c, c + sparkArm, c);
                sg.DrawLine(sparkPen, c, c - sparkArm * 0.88f, c, c + sparkArm * 0.88f);
            }

            if (isLight)
            {
                float dotR = DarkPalette.Sf(1.8f, dpi);
                using var hiDot = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
                sg.FillEllipse(hiDot, c - dotR, c - dotR, dotR * 2f, dotR * 2f);
            }
        }

        return new CometTrackResources(totalSteps, normalPens, boostedPens, sprite, spritePx);
    }

    private static CometPenGroup BuildCometPenGroup(
        Color tailCol,
        Color midCol,
        Color headCol,
        Color coreCol,
        int dpi,
        float outerAlphaScale,
        float midAlphaScale,
        float hoverBoost,
        bool isLight)
    {
        var group = new CometPenGroup();
        float outerW = DarkPalette.Sf((isLight ? 10.5f : 9.5f) + hoverBoost * 3.0f, dpi);
        float midW = DarkPalette.Sf((isLight ? 3.4f : 2.8f) + hoverBoost * 0.7f, dpi);
        float coreW = DarkPalette.Sf((isLight ? 1.55f : 1.3f) + hoverBoost * 0.25f, dpi);

        for (int c = 0; c < CometChunks; c++)
        {
            float t = (c + 0.5f) / CometChunks;
            float intensity = MathF.Pow(t, isLight ? 1.50f : 1.75f);
            Color col = t < 0.55f
                ? LerpColor(tailCol, midCol, t / 0.55f)
                : LerpColor(midCol, headCol, (t - 0.55f) / 0.45f);

            int aOuter = Math.Clamp((int)Math.Round(intensity * (isLight ? 72f : 62f) * outerAlphaScale), 0, 145);
            if (aOuter >= 3)
            {
                group.OuterPens[c] = new Pen(Color.FromArgb(aOuter, col), outerW)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
            }

            int aMid = Math.Clamp((int)Math.Round(intensity * 242f * midAlphaScale), 0, 255);
            if (aMid >= 6)
            {
                group.MidPens[c] = new Pen(Color.FromArgb(aMid, col), midW)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
            }

            if (t > 0.58f)
            {
                float coreT = (t - 0.58f) / 0.42f;
                int aCore = Math.Clamp((int)Math.Round(MathF.Pow(coreT, 1.3f) * 245f), 0, 255);
                if (aCore >= 6)
                {
                    group.CorePens[c] = new Pen(Color.FromArgb(aCore, coreCol), coreW)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                }
            }
        }

        return group;
    }

    private void PaintOrbitingFlowBorderWithCache(
        Graphics g,
        CometRenderCache comet,
        PointF[] track,
        RectangleF cardRect,
        float rad,
        float phase,
        float hoverBoost,
        bool drawBaseEdge,
        bool isWarped)
    {
        if (track.Length < PerimeterSampleCount)
        {
            return;
        }

        SmoothingMode oldSmooth = g.SmoothingMode;
        CompositingQuality oldCompQual = g.CompositingQuality;
        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldOffset = g.PixelOffsetMode;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        if (drawBaseEdge)
        {
            if (!isWarped)
            {
                DarkPalette.DrawRoundedRect(g, comet.WarpedEdgePen, cardRect, rad);
            }
            else
            {
                g.DrawClosedCurve(comet.WarpedEdgePen, track, 0f, FillMode.Alternate);
            }
        }

        PaintCachedComet(g, track, comet.Primary, _primarySegPts, phase, hoverBoost);
        PaintCachedComet(g, track, comet.Secondary, _secondarySegPts, (phase + 0.5f) % 1f, hoverBoost);

        g.SmoothingMode = oldSmooth;
        g.CompositingQuality = oldCompQual;
        g.InterpolationMode = oldInterp;
        g.PixelOffsetMode = oldOffset;
    }

    private static void PaintCachedComet(
        Graphics g,
        PointF[] track,
        CometTrackResources res,
        PointF[] segPts,
        float headPhase,
        float hoverBoost)
    {
        int n = track.Length;
        int totalSteps = res.TotalSteps;
        int stepsPerChunk = totalSteps / CometChunks;
        int ptCount = stepsPerChunk + 1;

        float wrappedPhase = headPhase - MathF.Floor(headPhase);
        float exactHead = wrappedPhase * n;
        int headBase = (int)MathF.Floor(exactHead);
        float frac = exactHead - headBase;

        CometPenGroup pens = hoverBoost > 0.35f ? res.BoostedPens : res.NormalPens;

        for (int c = 0; c < CometChunks; c++)
        {
            int stepStart = c * stepsPerChunk;
            for (int k = 0; k < ptCount; k++)
            {
                int stepFromHead = stepStart + k - totalSteps;
                int i0 = ((headBase + stepFromHead) % n + n) % n;
                int i1 = i0 + 1;
                if (i1 == n)
                {
                    i1 = 0;
                }

                PointF p0 = track[i0];
                PointF p1 = track[i1];
                segPts[k] = new PointF(
                    p0.X + (p1.X - p0.X) * frac,
                    p0.Y + (p1.Y - p0.Y) * frac);
            }

            if (pens.OuterPens[c] is Pen pOuter)
            {
                g.DrawLines(pOuter, segPts);
            }

            if (pens.MidPens[c] is Pen pMid)
            {
                g.DrawLines(pMid, segPts);
            }

            if (pens.CorePens[c] is Pen pCore)
            {
                g.DrawLines(pCore, segPts);
            }
        }

        int h0 = ((headBase % n) + n) % n;
        int h1 = h0 + 1;
        if (h1 == n)
        {
            h1 = 0;
        }

        PointF hp0 = track[h0];
        PointF hp1 = track[h1];
        float headX = hp0.X + (hp1.X - hp0.X) * frac;
        float headY = hp0.Y + (hp1.Y - hp0.Y) * frac;

        float drawSize = res.BaseSpriteSize * (1f + hoverBoost * 0.22f);
        g.DrawImage(
            res.HeadSprite,
            new RectangleF(headX - drawSize * 0.5f, headY - drawSize * 0.5f, drawSize, drawSize));
    }

    private static void GetFlowColors(
        SharePosterStyle style,
        out Color pTail, out Color pMid, out Color pHead, out Color pCore,
        out Color sTail, out Color sMid, out Color sHead, out Color sCore,
        out Color baseEdge)
    {
        switch (style)
        {
            case SharePosterStyle.Gold:
                pTail = Color.FromArgb(0xB4, 0x53, 0x09);
                pMid = Color.FromArgb(0xF5, 0x9E, 0x0B);
                pHead = Color.FromArgb(0xFD, 0xE0, 0x47);
                pCore = Color.FromArgb(0xFF, 0xFB, 0xEB);
                sTail = Color.FromArgb(0x92, 0x40, 0x0E);
                sMid = Color.FromArgb(0xEA, 0xB3, 0x08);
                sHead = Color.FromArgb(0xFE, 0xF0, 0x8A);
                sCore = Color.FromArgb(0xFF, 0xFF, 0xFF);
                baseEdge = Color.FromArgb(82, 0xF5, 0x9E, 0x0B);
                break;
            case SharePosterStyle.Paper:
                pTail = Color.FromArgb(0x7C, 0x3A, 0xED);
                pMid = Color.FromArgb(0x25, 0x63, 0xEB);
                pHead = Color.FromArgb(0x02, 0x84, 0xC7);
                pCore = Color.FromArgb(0x38, 0xBD, 0xF8);
                sTail = Color.FromArgb(0x4F, 0x46, 0xE5);
                sMid = Color.FromArgb(0x08, 0x91, 0xB2);
                sHead = Color.FromArgb(0x05, 0x96, 0x69);
                sCore = Color.FromArgb(0x34, 0xD3, 0x99);
                baseEdge = Color.FromArgb(145, 0x94, 0xA3, 0xB8);
                break;
            default:
                pTail = Color.FromArgb(0xA8, 0x55, 0xF7);
                pMid = Color.FromArgb(0x3B, 0x82, 0xF6);
                pHead = Color.FromArgb(0x22, 0xD3, 0xEE);
                pCore = Color.FromArgb(0xEC, 0xFE, 0xFF);
                sTail = Color.FromArgb(0x8B, 0x5C, 0xF6);
                sMid = Color.FromArgb(0x06, 0xB6, 0xD4);
                sHead = Color.FromArgb(0x34, 0xD3, 0x99);
                sCore = Color.FromArgb(0xEC, 0xFD, 0xF5);
                baseEdge = Color.FromArgb(64, 0x94, 0xC5, 0xFF);
                break;
        }
    }

    private static Color LerpColor(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t),
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    private bool RenderPerspectiveWarp(
        int[] src,
        int srcW,
        int srcH,
        int dpi,
        float cardRadPx,
        PointF p0,
        PointF p1,
        PointF p2,
        PointF p3)
    {
        _lastWarp = null;
        int dstW = _stageBounds.Width;
        int dstH = _stageBounds.Height;
        if (dstW <= 2 || dstH <= 2 || srcW < 6 || srcH < 6)
        {
            return false;
        }

        if (_warpBitmap is null || _warpPixels is null || _warpW != dstW || _warpH != dstH)
        {
            _warpBitmap?.Dispose();
            _warpW = dstW;
            _warpH = dstH;
            _warpBitmap = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
            _warpBitmap.SetResolution(dpi, dpi);
            _warpPixels = new int[dstW * dstH];
            _warpDirtyMinY = 0;
            _warpDirtyMaxY = -1;
        }
        else if (_warpDirtyMaxY >= _warpDirtyMinY)
        {
            int clearStart = Math.Clamp(_warpDirtyMinY, 0, dstH - 1) * dstW;
            int clearRows = Math.Clamp(_warpDirtyMaxY, 0, dstH - 1) - Math.Clamp(_warpDirtyMinY, 0, dstH - 1) + 1;
            if (clearRows > 0)
            {
                Array.Clear(_warpPixels, clearStart, clearRows * dstW);
            }
        }

        double sheenStrength = _currentSheen * (_posterStyle == SharePosterStyle.Paper ? 0.06 : 0.08);
        double tiltShadeX = _currentRy / MaxTiltDeg;
        double tiltShadeY = _currentRx / MaxTiltDeg;
        bool isGold = _posterStyle == SharePosterStyle.Gold;

        if (!RasterizePerspectiveBuffer(
            src,
            srcW,
            srcH,
            _warpPixels,
            dstW,
            dstH,
            cardRadPx,
            _mouseNorm.X,
            _mouseNorm.Y,
            sheenStrength,
            tiltShadeX,
            tiltShadeY,
            isGold,
            p0,
            p1,
            p2,
            p3,
            out int minY,
            out int maxY))
        {
            return false;
        }

        _warpDirtyMinY = minY;
        _warpDirtyMaxY = maxY;

        var bd = _warpBitmap.LockBits(new Rectangle(0, 0, dstW, dstH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            Marshal.Copy(_warpPixels, 0, bd.Scan0, _warpPixels.Length);
        }
        finally
        {
            _warpBitmap.UnlockBits(bd);
        }

        return true;
    }

    private static bool RasterizePerspectiveBuffer(
        int[] src,
        int srcW,
        int srcH,
        int[] dst,
        int dstW,
        int dstH,
        double cardRadPx,
        double mx,
        double my,
        double sheenStrength,
        double tiltShadeX,
        double tiltShadeY,
        bool isGold,
        PointF p0,
        PointF p1,
        PointF p2,
        PointF p3,
        out int outMinY,
        out int outMaxY)
    {
        outMinY = 0;
        outMaxY = -1;

        if (srcW < 6 || srcH < 6 || dstW <= 0 || dstH <= 0)
        {
            return false;
        }

        double dx1 = p1.X - p2.X;
        double dx2 = p3.X - p2.X;
        double sx = p0.X - p1.X + p2.X - p3.X;
        double dy1 = p1.Y - p2.Y;
        double dy2 = p3.Y - p2.Y;
        double sy = p0.Y - p1.Y + p2.Y - p3.Y;

        double denom = dx1 * dy2 - dx2 * dy1;
        if (Math.Abs(denom) < 1e-6)
        {
            return false;
        }

        double gCol = (sx * dy2 - dx2 * sy) / denom;
        double hCol = (dx1 * sy - sx * dy1) / denom;

        double a = p1.X - p0.X + gCol * p1.X;
        double b = p3.X - p0.X + hCol * p3.X;
        double c = p0.X;
        double d = p1.Y - p0.Y + gCol * p1.Y;
        double e = p3.Y - p0.Y + hCol * p3.Y;
        double f = p0.Y;

        double i00 = e - f * hCol;
        double i01 = c * hCol - b;
        double i02 = b * f - c * e;
        double i10 = f * gCol - d;
        double i11 = a - c * gCol;
        double i12 = c * d - a * f;
        double i20 = d * hCol - e * gCol;
        double i21 = b * gCol - a * hCol;
        double i22 = a * e - b * d;

        int minX = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X))) - 2, 0, dstW - 1);
        int maxX = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X))) + 2, 0, dstW - 1);
        int minY = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y))) - 2, 0, dstH - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y))) + 2, 0, dstH - 1);

        outMinY = minY;
        outMaxY = maxY;

        int srcMaxX = srcW - 2;
        int srcMaxY = srcH - 2;

        // 解析圆角矩形 SDF 几何定义（卡片本体位于 Base1x 内的 [1, srcW-1] x [1, srcH-1]）
        double centerX = srcW * 0.5;
        double centerY = srcH * 0.5;
        double extX = Math.Max(2.0, srcW * 0.5 - 1.0);
        double extY = Math.Max(2.0, srcH * 0.5 - 1.0);
        double maxRad = Math.Max(0.0, Math.Min(extX, extY) * 0.48);
        double rad = Math.Clamp(cardRadPx, Math.Min(1.0, maxRad), maxRad);
        double innerX = extX - rad;
        double innerY = extY - rad;
        const double aaHalf = 0.62;
        const double interiorThreshold = -1.25;

        Parallel.For(minY, maxY + 1, y =>
        {
            int rowOffset = y * dstW;
            double cy = y + 0.5;
            double y01 = i01 * cy + i02;
            double y11 = i11 * cy + i12;
            double y21 = i21 * cy + i22;

            for (int x = minX; x <= maxX; x++)
            {
                double cx = x + 0.5;
                double rw0 = i20 * cx + y21;
                if (Math.Abs(rw0) <= 1e-8)
                {
                    continue;
                }

                double invW0 = 1.0 / rw0;
                double u0 = (i00 * cx + y01) * invW0;
                double v0 = (i10 * cx + y11) * invW0;

                if (u0 < -0.015 || u0 > 1.015 || v0 < -0.025 || v0 > 1.025)
                {
                    continue;
                }

                double gx = u0 * srcW;
                double gy = v0 * srcH;

                double dxC = gx - centerX;
                double dyC = gy - centerY;
                double qx = Math.Abs(dxC) - innerX;
                double qy = Math.Abs(dyC) - innerY;

                double sdf;
                bool inCorner = qx > 0.0 || qy > 0.0;
                double ox = qx > 0.0 ? qx : 0.0;
                double oy = qy > 0.0 ? qy : 0.0;
                double cornerLen = 0.0;
                if (!inCorner)
                {
                    sdf = (qx > qy ? qx : qy) - rad;
                }
                else
                {
                    cornerLen = Math.Sqrt(ox * ox + oy * oy);
                    sdf = cornerLen - rad;
                }

                if (sdf >= aaHalf)
                {
                    continue;
                }

                double sampleGx = gx;
                double sampleGy = gy;
                double edgeCov = 1.0;

                if (sdf > interiorThreshold)
                {
                    edgeCov = Math.Clamp(0.5 - sdf / (aaHalf * 2.0), 0.0, 1.0);
                    if (edgeCov <= 0.002)
                    {
                        continue;
                    }

                    // 边缘羽化带向内微推至纯实色区采样，避免源图原始 1x 栅格边缘被二次半透明衰减或产生旋转阶梯
                    double push = sdf - interiorThreshold;
                    if (inCorner && cornerLen > 1e-5)
                    {
                        double nx = (dxC >= 0.0 ? ox : -ox) / cornerLen;
                        double ny = (dyC >= 0.0 ? oy : -oy) / cornerLen;
                        sampleGx -= nx * push;
                        sampleGy -= ny * push;
                    }
                    else if (qx > qy)
                    {
                        sampleGx = Math.Clamp(sampleGx, 2.25, srcW - 2.25);
                    }
                    else
                    {
                        sampleGy = Math.Clamp(sampleGy, 2.25, srcH - 2.25);
                    }
                }

                double sxPos = Math.Clamp(sampleGx - 0.5, 0.0, srcW - 1.001);
                double syPos = Math.Clamp(sampleGy - 0.5, 0.0, srcH - 1.001);
                int ix = (int)sxPos;
                int iy = (int)syPos;
                if (ix > srcMaxX) ix = srcMaxX;
                if (iy > srcMaxY) iy = srcMaxY;

                int fx = (int)((sxPos - ix) * 256.0);
                int fy = (int)((syPos - iy) * 256.0);
                int ifx = 256 - fx;
                int ify = 256 - fy;

                int idx = iy * srcW + ix;
                int c00 = src[idx];
                int c10 = src[idx + 1];
                int c01 = src[idx + srcW];
                int c11 = src[idx + srcW + 1];

                int w00 = ifx * ify;
                int w10 = fx * ify;
                int w01 = ifx * fy;
                int w11 = fx * fy;

                int pa = ((c00 >>> 24) * w00 + (c10 >>> 24) * w10 + (c01 >>> 24) * w01 + (c11 >>> 24) * w11) >>> 16;
                if (pa <= 0)
                {
                    continue;
                }

                int pr = (((c00 >> 16) & 0xFF) * w00 + ((c10 >> 16) & 0xFF) * w10 + ((c01 >> 16) & 0xFF) * w01 + ((c11 >> 16) & 0xFF) * w11) >>> 16;
                int pg = (((c00 >> 8) & 0xFF) * w00 + ((c10 >> 8) & 0xFF) * w10 + ((c01 >> 8) & 0xFF) * w01 + ((c11 >> 8) & 0xFF) * w11) >>> 16;
                int pb = ((c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 + (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11) >>> 16;

                if (edgeCov < 0.999)
                {
                    if (pa < 255)
                    {
                        double invA = 255.0 / pa;
                        pr = Math.Min(255, (int)(pr * invA + 0.5));
                        pg = Math.Min(255, (int)(pg * invA + 0.5));
                        pb = Math.Min(255, (int)(pb * invA + 0.5));
                    }

                    pa = (int)(255.0 * edgeCov + 0.5);
                    if (pa <= 0)
                    {
                        continue;
                    }

                    pr = (pr * pa + 127) / 255;
                    pg = (pg * pa + 127) / 255;
                    pb = (pb * pa + 127) / 255;
                }

                double du = (u0 - mx) * 1.45;
                double dv = v0 - my;
                double dist2 = du * du + dv * dv;
                double spot = dist2 < 0.40 ? (1.0 - dist2 / 0.40) : 0.0;
                double diagBand = 1.0 - Math.Min(1.0, Math.Abs((u0 * 0.72 + v0 * 0.48) - (mx * 0.72 + my * 0.48)) * 3.5);
                double lightBoost = (spot * spot * 0.85 + diagBand * 0.30) * sheenStrength;

                double planeShade = 1.0 + (-(u0 - 0.5) * tiltShadeX + (v0 - 0.5) * tiltShadeY) * 0.10;
                double addLight = lightBoost * pa;

                int nr = (int)(pr * planeShade + addLight * (isGold ? 1.10 : 0.94));
                int ng = (int)(pg * planeShade + addLight * (isGold ? 0.96 : 1.04));
                int nb = (int)(pb * planeShade + addLight * (isGold ? 0.76 : 1.15));

                if (nr < 0) nr = 0; else if (nr > pa) nr = pa;
                if (ng < 0) ng = 0; else if (ng > pa) ng = pa;
                if (nb < 0) nb = 0; else if (nb > pa) nb = pa;

                dst[rowOffset + x] = (pa << 24) | (nr << 16) | (ng << 8) | nb;
            }
        });

        return true;
    }

    // ==================== 纯静态线程安全海报本体绘制 ====================

    private static void PaintPosterCore(
        Graphics g,
        RectangleF rect,
        int dpi,
        SharePosterStyle posterStyle,
        in PosterRenderData data,
        bool withCharacter)
    {
        DarkPalette.ConfigureHighQuality(g);
        float rad = DarkPalette.Sf(20f, dpi);
        bool isLightPoster = posterStyle == SharePosterStyle.Paper;

        Color bgStart, bgMid, bgEnd, orbA, orbB, orbC;
        Color textPri, textSub, textMut;
        Color heroLTop, heroLBot, heroLGlow;
        Color savedTop, savedBot, savedGlow;
        Color podFillTop, podFillBot, podBorder, podTopHighlight;
        Color badgeBgL, badgeBgR, badgeBd, badgeFg, badgeGlow;
        Color accentPrimary, reticleCol, gridDotCol, foilCol;

        switch (posterStyle)
        {
            case SharePosterStyle.Gold:
                bgStart = Color.FromArgb(0x07, 0x07, 0x0A);
                bgMid = Color.FromArgb(0x16, 0x11, 0x0C);
                bgEnd = Color.FromArgb(0x36, 0x1B, 0x06);
                orbA = Color.FromArgb(52, 0xF5, 0x9E, 0x0B);
                orbB = Color.FromArgb(40, 0xD9, 0x77, 0x06);
                orbC = Color.FromArgb(24, 0xFE, 0xF0, 0x8A);
                textPri = Color.FromArgb(0xFE, 0xF3, 0xC7);
                textSub = Color.FromArgb(0xD6, 0xC3, 0x9A);
                textMut = Color.FromArgb(0x9E, 0x8A, 0x64);
                heroLTop = Color.FromArgb(0xFF, 0xFD, 0xF2);
                heroLBot = Color.FromArgb(0xFD, 0xE6, 0x8A);
                heroLGlow = Color.FromArgb(52, 0xFB, 0xBF, 0x24);
                savedTop = Color.FromArgb(0xFE, 0xF0, 0x8A);
                savedBot = Color.FromArgb(0xF5, 0x9E, 0x0B);
                savedGlow = Color.FromArgb(68, 0xF5, 0x9E, 0x0B);
                podFillTop = Color.FromArgb(24, 0xFF, 0xE7, 0xA8);
                podFillBot = Color.FromArgb(10, 0x00, 0x00, 0x00);
                podBorder = Color.FromArgb(52, 0xFB, 0xBF, 0x24);
                podTopHighlight = Color.FromArgb(95, 0xFE, 0xF3, 0xC7);
                badgeBgL = Color.FromArgb(62, 0xF5, 0x9E, 0x0B);
                badgeBgR = Color.FromArgb(30, 0xB4, 0x53, 0x09);
                badgeBd = Color.FromArgb(150, 0xFD, 0xE0, 0x47);
                badgeFg = Color.FromArgb(0xFE, 0xF0, 0x8A);
                badgeGlow = Color.FromArgb(48, 0xF5, 0x9E, 0x0B);
                accentPrimary = Color.FromArgb(0xFB, 0xBF, 0x24);
                reticleCol = Color.FromArgb(72, 0xFD, 0xE6, 0x8A);
                gridDotCol = Color.FromArgb(24, 0xFD, 0xE6, 0x8A);
                foilCol = Color.FromArgb(14, 0xFE, 0xF3, 0xC7);
                break;

            case SharePosterStyle.Paper:
                bgStart = Color.FromArgb(0xFF, 0xFF, 0xFF);
                bgMid = Color.FromArgb(0xF3, 0xF7, 0xFC);
                bgEnd = Color.FromArgb(0xDF, 0xF0, 0xFE);
                orbA = Color.FromArgb(42, 0x63, 0x66, 0xF1);
                orbB = Color.FromArgb(44, 0x06, 0xB6, 0xD4);
                orbC = Color.FromArgb(34, 0x10, 0xB9, 0x81);
                textPri = Color.FromArgb(0x0F, 0x17, 0x2A);
                textSub = Color.FromArgb(0x47, 0x55, 0x69);
                textMut = Color.FromArgb(0x64, 0x74, 0x8B);
                heroLTop = Color.FromArgb(0x0F, 0x17, 0x2A);
                heroLBot = Color.FromArgb(0x1E, 0x3A, 0x8A);
                heroLGlow = Color.FromArgb(26, 0x3B, 0x82, 0xF6);
                savedTop = Color.FromArgb(0x04, 0x78, 0x57);
                savedBot = Color.FromArgb(0x05, 0x96, 0x69);
                savedGlow = Color.FromArgb(28, 0x10, 0xB9, 0x81);
                podFillTop = Color.FromArgb(185, 0xFF, 0xFF, 0xFF);
                podFillBot = Color.FromArgb(120, 0xF1, 0xF5, 0xF9);
                podBorder = Color.FromArgb(135, 0xCB, 0xD5, 0xE1);
                podTopHighlight = Color.FromArgb(230, 0xFF, 0xFF, 0xFF);
                badgeBgL = Color.FromArgb(36, 0x10, 0xB9, 0x81);
                badgeBgR = Color.FromArgb(24, 0x06, 0xB6, 0xD4);
                badgeBd = Color.FromArgb(128, 0x05, 0x96, 0x69);
                badgeFg = Color.FromArgb(0x04, 0x78, 0x57);
                badgeGlow = Color.FromArgb(26, 0x10, 0xB9, 0x81);
                accentPrimary = Color.FromArgb(0x25, 0x63, 0xEB);
                reticleCol = Color.FromArgb(88, 0x64, 0x74, 0x8B);
                gridDotCol = Color.FromArgb(34, 0x3B, 0x82, 0xF6);
                foilCol = Color.FromArgb(28, 0xFF, 0xFF, 0xFF);
                break;

            default:
                bgStart = Color.FromArgb(0x06, 0x0A, 0x19);
                bgMid = Color.FromArgb(0x13, 0x14, 0x3A);
                bgEnd = Color.FromArgb(0x05, 0x32, 0x34);
                orbA = Color.FromArgb(26, 0x3B, 0x82, 0xF6);
                orbB = Color.FromArgb(21, 0x10, 0xB9, 0x81);
                orbC = Color.FromArgb(12, 0xA8, 0x55, 0xF7);
                textPri = Color.FromArgb(0xF8, 0xFA, 0xFC);
                textSub = Color.FromArgb(0xCB, 0xD5, 0xE1);
                textMut = Color.FromArgb(0x94, 0xA3, 0xB8);
                heroLTop = Color.FromArgb(0xFF, 0xFF, 0xFF);
                heroLBot = Color.FromArgb(0xBA, 0xE6, 0xFD);
                heroLGlow = Color.FromArgb(54, 0x38, 0xBD, 0xF8);
                savedTop = Color.FromArgb(0x6E, 0xE7, 0xB7);
                savedBot = Color.FromArgb(0x49, 0xDC, 0xAB);
                savedGlow = Color.FromArgb(66, 0x10, 0xB9, 0x81);
                podFillTop = Color.FromArgb(0x15, 0x23, 0x43);
                podFillBot = Color.FromArgb(0x10, 0x1C, 0x36);
                podBorder = Color.FromArgb(46, 0x94, 0xC5, 0xFF);
                podTopHighlight = Color.FromArgb(84, 0xE0, 0xF2, 0xFE);
                badgeBgL = Color.FromArgb(58, 0x10, 0xB9, 0x81);
                badgeBgR = Color.FromArgb(42, 0x06, 0xB6, 0xD4);
                badgeBd = Color.FromArgb(148, 0x34, 0xD3, 0x99);
                badgeFg = Color.FromArgb(0xA7, 0xF3, 0xD0);
                badgeGlow = Color.FromArgb(54, 0x10, 0xB9, 0x81);
                accentPrimary = Color.FromArgb(0x38, 0xBD, 0xF8);
                reticleCol = Color.FromArgb(72, 0x38, 0xBD, 0xF8);
                gridDotCol = Color.FromArgb(26, 0x94, 0xC5, 0xFF);
                foilCol = Color.FromArgb(13, 0xFF, 0xFF, 0xFF);
                break;
        }

        using (var bgGrad = new LinearGradientBrush(rect, bgStart, bgEnd, 32f))
        {
            bgGrad.InterpolationColors = new ColorBlend
            {
                Colors = [bgStart, bgMid, bgEnd],
                Positions = [0f, 0.48f, 1f]
            };
            DarkPalette.FillRoundedRect(g, bgGrad, rect, rad);
        }

        using var clip = DarkPalette.CreateRoundedRect(rect, rad);
        GraphicsState st = g.Save();
        g.SetClip(clip);

        // 色光限制在边缘，避免扫过两项主数字。
        PaintRadialOrb(g, rect.Left, rect.Top, rect.Width * .42f, rect.Height * .7f, orbA);
        PaintRadialOrb(g, rect.Right, rect.Bottom, rect.Width * .45f, rect.Height * .85f, orbB);
        PaintRadialOrb(g, rect.Right, rect.Top, rect.Width * .28f, rect.Height * .35f, orbC);

        PaintHoloFoilStripes(g, rect, foilCol, dpi);
        PaintTechDotMatrix(g, rect, gridDotCol, dpi);

        using (var topShine = new LinearGradientBrush(
            new PointF(rect.Left, rect.Top),
            new PointF(rect.Right, rect.Top),
            Color.FromArgb(0, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255)))
        {
            topShine.InterpolationColors = new ColorBlend
            {
                Colors =
                [
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(isLightPoster ? 180 : 95, 255, 255, 255),
                    Color.FromArgb(isLightPoster ? 120 : 50, accentPrimary),
                    Color.FromArgb(0, 255, 255, 255)
                ],
                Positions = [0f, 0.28f, 0.72f, 1f]
            };
            using var shinePen = new Pen(topShine, Math.Max(1f, DarkPalette.Sf(1.3f, dpi)));
            g.DrawLine(shinePen, rect.Left + rad * 0.8f, rect.Top + DarkPalette.Sf(1.1f, dpi), rect.Right - rad * 0.8f, rect.Top + DarkPalette.Sf(1.1f, dpi));
        }

        if (withCharacter)
        {
            RectangleF art = CharacterBounds(rect);
            float centerX = art.X + art.Width * .456f;
            float centerY = rect.Top + rect.Height * .53f;
            using var orbit = new Pen(Color.FromArgb(isLightPoster ? 43 : 35, accentPrimary), DarkPalette.Sf(.85f, dpi));
            foreach (float k in new[] { .395f, .47f })
            {
                float radius = rect.Height * k;
                g.DrawEllipse(orbit, centerX - radius, centerY - radius, radius * 2, radius * 2);
            }
        }
        else PaintCardCornerReticles(g, rect, reticleCol, dpi);

        float vScale = Math.Clamp(rect.Height / Math.Max(1f, DarkPalette.Sf(356f, dpi)), 0.74f, 1.0f);
        float padX = DarkPalette.Sf(28f, dpi);
        float padY = DarkPalette.Sf(22f * vScale, dpi);
        float contentRight = withCharacter ? CharacterBounds(rect).Left : rect.Right - padX;
        float contentW = Math.Max(120f, contentRight - rect.Left - padX);
        float curY = rect.Y + padY;

        // ===== 顶栏 =====
        using (var badgeFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold))
        using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        {
            float bw = g.MeasureString(data.RankLabel, badgeFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(26f, dpi);
            float bh = DarkPalette.Sf(28f, dpi);
            var bRect = new RectangleF(contentRight - bw, curY + DarkPalette.Sf(4f, dpi), bw, bh);

            var bGlowRect = RectangleF.Inflate(bRect, DarkPalette.Sf(3.5f, dpi), DarkPalette.Sf(3.5f, dpi));
            using (var bgGlowBrush = new SolidBrush(badgeGlow))
            {
                DarkPalette.FillRoundedRect(g, bgGlowBrush, bGlowRect, bGlowRect.Height * 0.5f);
            }

            using (var bGrad = new LinearGradientBrush(bRect, badgeBgL, badgeBgR, 0f))
            using (var bPen = new Pen(badgeBd, Math.Max(1f, DarkPalette.Sf(1.05f, dpi))))
            using (var bFg = new SolidBrush(badgeFg))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                DarkPalette.FillRoundedRect(g, bGrad, bRect, bh * 0.5f);
                DarkPalette.DrawRoundedRect(g, bPen, bRect, bh * 0.5f);
                using var bHi = new Pen(Color.FromArgb(isLightPoster ? 160 : 95, 255, 255, 255), Math.Max(1f, DarkPalette.Sf(0.9f, dpi)));
                g.DrawLine(bHi, bRect.Left + bh * 0.5f, bRect.Top + DarkPalette.Sf(1.1f, dpi), bRect.Right - bh * 0.5f, bRect.Top + DarkPalette.Sf(1.1f, dpi));
                g.DrawString(data.RankLabel, badgeFont, bFg, bRect, sfC);
            }

            float leftX = rect.X + padX;
            float titleMaxW = Math.Max(100f, bRect.Left - leftX - DarkPalette.Sf(14f, dpi));
            float chipD = DarkPalette.Sf(9f, dpi);
            float chipCy = curY + DarkPalette.Sf(8.5f, dpi);
            PaintDiamondSpark(g, leftX + chipD * 0.5f, chipCy, chipD * 0.5f, accentPrimary, isLightPoster ? Color.White : heroLTop);

            using var capFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Bold);
            using var capBrush = new SolidBrush(accentPrimary);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            string brandStr = "Tokra";
            float brandW = g.MeasureString(brandStr, capFont, int.MaxValue, sfMeasure).Width;
            float brandX = leftX + chipD + DarkPalette.Sf(6f, dpi);
            g.DrawString(brandStr, capFont, capBrush, new RectangleF(brandX, curY, brandW + DarkPalette.Sf(6f, dpi), DarkPalette.Sf(17f, dpi)), sfL);

            float perPillX = brandX + brandW + DarkPalette.Sf(9f, dpi);
            float maxPerPillW = bRect.Left - DarkPalette.Sf(10f, dpi) - perPillX;
            float perPillH = DarkPalette.Sf(17.5f, dpi);
            if (maxPerPillW >= DarkPalette.Sf(60f, dpi))
            {
                float perFontPx = 9.5f;
                float perTextW;
                using (var probePer = DarkPalette.CreateUiPixelFont(perFontPx, dpi, FontStyle.Regular))
                {
                    perTextW = g.MeasureString(data.PeriodLabel, probePer, int.MaxValue, sfMeasure).Width;
                }

                if (perTextW + DarkPalette.Sf(18f, dpi) > maxPerPillW)
                {
                    perFontPx = 8.6f;
                    using var probeSmall = DarkPalette.CreateUiPixelFont(perFontPx, dpi, FontStyle.Regular);
                    perTextW = g.MeasureString(data.PeriodLabel, probeSmall, int.MaxValue, sfMeasure).Width;
                }

                float perPillW = Math.Min(maxPerPillW, perTextW + DarkPalette.Sf(18f, dpi));
                var pRect = new RectangleF(perPillX, curY, perPillW, perPillH);
                using var perFont = DarkPalette.CreateUiPixelFont(perFontPx, dpi, FontStyle.Regular);
                using var pBg = new SolidBrush(isLightPoster ? Color.FromArgb(18, 15, 23, 42) : Color.FromArgb(24, 255, 255, 255));
                using var pBd = new Pen(isLightPoster ? Color.FromArgb(55, 100, 116, 139) : Color.FromArgb(42, 255, 255, 255), Math.Max(1f, DarkPalette.Sf(0.9f, dpi)));
                using var pFg = new SolidBrush(textSub);
                using var sfC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, pBg, pRect, perPillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, pBd, pRect, perPillH * 0.5f);
                g.DrawString(data.PeriodLabel, perFont, pFg, RectangleF.Inflate(pRect, -DarkPalette.Sf(5f, dpi), 0f), sfC);
            }

            using var hFont = DarkPalette.CreateUiPixelFont(23f * Math.Max(0.86f, vScale), dpi, FontStyle.Bold);
            var titleRect = new RectangleF(leftX, curY + DarkPalette.Sf(20f * vScale, dpi), titleMaxW, DarkPalette.Sf(32f * vScale, dpi));
            using var hBrush = new SolidBrush(textPri);
            g.DrawString("算力战绩", hFont, hBrush, titleRect, sfL);
        }

        curY += DarkPalette.Sf(66f * vScale, dpi);

        // ===== 双玻璃态核心数据舱 =====
        float podGap = DarkPalette.Sf(14f, dpi);
        float podW = (contentW - podGap) * 0.5f;
        float podH = DarkPalette.Sf(124f * vScale, dpi);
        var leftPod = new RectangleF(rect.X + padX, curY, podW, podH);
        var rightPod = new RectangleF(leftPod.Right + podGap, curY, podW, podH);

        PaintGlassMetricPod(
            g, leftPod, dpi, vScale, isLightPoster,
            podFillTop, podFillBot, podBorder, podTopHighlight,
            accentBar: accentPrimary,
            label: "总消耗 Token",
            topRightPill: null,
            heroText: data.TotalStr,
            heroTop: heroLTop, heroBot: heroLBot, heroGlow: heroLGlow,
            subLeft: data.CallsCountStr,
            subBadge: data.HitPillStr,
            subBadgeColor: accentPrimary,
            textSub: textSub);

        PaintGlassMetricPod(
            g, rightPod, dpi, vScale, isLightPoster,
            podFillTop, podFillBot, podBorder, podTopHighlight,
            accentBar: savedBot,
            label: "缓存节省",
            topRightPill: data.SaveRatioPill,
            heroText: data.SavedStr,
            heroTop: savedTop, heroBot: savedBot, heroGlow: savedGlow,
            subLeft: data.CostSub,
            subBadge: null,
            subBadgeColor: savedBot,
            textSub: textSub);

        curY += podH + DarkPalette.Sf(20f * vScale, dpi);

        // ===== 主力模型铭牌 + Tool DNA 发光能量槽 =====
        using (var lblFont = DarkPalette.CreateUiPixelFont(12f, dpi, FontStyle.Regular))
        using (var valFont = DarkPalette.CreateUiPixelFont(14f, dpi, FontStyle.Bold))
        using (var miniFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
        using (var subBrush = new SolidBrush(textSub))
        using (var priBrush = new SolidBrush(textPri))
        using (var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (var sfEllip = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            float row1H = DarkPalette.Sf(22f, dpi);
            string mainLbl = "主力模型";
            float mainLblW = g.MeasureString(mainLbl, lblFont, int.MaxValue, sfMeasure).Width;
            g.DrawString(mainLbl, lblFont, subBrush, new RectangleF(rect.X + padX, curY, mainLblW + DarkPalette.Sf(6f, dpi), row1H), sfL);

            float leftCursor = rect.X + padX + mainLblW + DarkPalette.Sf(10f, dpi);
            float maxModelRight = contentRight;
            if (data.StreakDays >= 2 && !string.IsNullOrEmpty(data.StreakLabel))
            {
                string streakText = data.StreakLabel;
                float maxStreakRight = contentRight;
                float stW = g.MeasureString(streakText, miniFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(14f, dpi);
                if (leftCursor + DarkPalette.Sf(145, dpi) + stW >= maxStreakRight)
                {
                    streakText = $"◆ 近一年连击 {data.StreakDays} 天";
                    stW = g.MeasureString(streakText, miniFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(14f, dpi);
                }

                float stH = DarkPalette.Sf(18.5f, dpi);
                if (leftCursor + DarkPalette.Sf(145, dpi) + stW < maxStreakRight)
                {
                    var stRect = new RectangleF(maxStreakRight - stW, curY + (row1H - stH) * 0.5f, stW, stH);
                    Color stTint = posterStyle == SharePosterStyle.Gold ? Color.FromArgb(0xFB, 0xBF, 0x24) : accentPrimary;
                    using var stBg = new SolidBrush(Color.FromArgb(isLightPoster ? 24 : 34, stTint));
                    using var stBd = new Pen(Color.FromArgb(isLightPoster ? 95 : 110, stTint), Math.Max(1f, DarkPalette.Sf(0.9f, dpi)));
                    using var stFg = new SolidBrush(isLightPoster ? stTint : LerpColor(stTint, Color.White, 0.35f));
                    using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                    DarkPalette.FillRoundedRect(g, stBg, stRect, stH * 0.5f);
                    DarkPalette.DrawRoundedRect(g, stBd, stRect, stH * 0.5f);
                    g.DrawString(streakText, miniFont, stFg, stRect, sfC);
                    maxModelRight -= stW + DarkPalette.Sf(10, dpi);
                }
            }

            float maxModelPillW = Math.Max(DarkPalette.Sf(120f, dpi), maxModelRight - leftCursor);
            float modelDot = DarkPalette.Sf(6.5f, dpi);
            float modelTextW = g.MeasureString(data.TopModel, valFont, int.MaxValue, sfMeasure).Width;
            float pillPadX = DarkPalette.Sf(10f, dpi);
            float modelPillW = Math.Min(maxModelPillW, pillPadX * 2f + modelDot + DarkPalette.Sf(6f, dpi) + modelTextW + DarkPalette.Sf(4f, dpi));
            float modelPillH = DarkPalette.Sf(22f, dpi);
            var mRect = new RectangleF(leftCursor, curY + (row1H - modelPillH) * 0.5f, modelPillW, modelPillH);

            Color modelPillBgCol = isLightPoster
                ? Color.FromArgb(175, 255, 255, 255)
                : (posterStyle == SharePosterStyle.Gold
                    ? Color.FromArgb(110, 0x24, 0x15, 0x05)
                    : Color.FromArgb(26, 255, 255, 255));
            Color modelPillBdCol = isLightPoster
                ? Color.FromArgb(120, 0xCB, 0xD5, 0xE1)
                : (posterStyle == SharePosterStyle.Gold
                    ? Color.FromArgb(110, 0xFB, 0xBF, 0x24)
                    : Color.FromArgb(56, data.TopModelToolCol));
            using (var mBg = new SolidBrush(modelPillBgCol))
            using (var mBd = new Pen(modelPillBdCol, Math.Max(1f, DarkPalette.Sf(1f, dpi))))
            {
                DarkPalette.FillRoundedRect(g, mBg, mRect, modelPillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, mBd, mRect, modelPillH * 0.5f);
            }

            float dotX = mRect.X + pillPadX;
            float dotY = mRect.Y + (modelPillH - modelDot) * 0.5f;
            using (var dg = new SolidBrush(Color.FromArgb(70, data.TopModelToolCol)))
            {
                g.FillEllipse(dg, dotX - DarkPalette.Sf(2f, dpi), dotY - DarkPalette.Sf(2f, dpi), modelDot + DarkPalette.Sf(4f, dpi), modelDot + DarkPalette.Sf(4f, dpi));
            }
            using (var db = new SolidBrush(data.TopModelToolCol))
            {
                g.FillEllipse(db, dotX, dotY, modelDot, modelDot);
            }

            float mTextX = dotX + modelDot + DarkPalette.Sf(6f, dpi);
            g.DrawString(data.TopModel, valFont, priBrush, new RectangleF(mTextX, mRect.Y, Math.Max(20f, mRect.Right - pillPadX - mTextX + DarkPalette.Sf(2f, dpi)), modelPillH), sfEllip);

            curY += DarkPalette.Sf(36f * vScale, dpi);

            var slices = OverviewFormatHelper.ToolSlices(data.AgyTokens, data.CodexTokens, data.DshTokens, data.ClaudeCodeTokens);
            long sum = slices.Sum(t => t.Val);
            var active = slices.Where(t => t.Val > 0).ToArray();
            float lineH = DarkPalette.Sf(17, dpi);
            var legend = new RectangleF(rect.X + padX, curY, contentW, lineH);
            string heading = sum > 0 ? "工具占比" : "暂无工具用量";
            float headingW = g.MeasureString(heading, lblFont, int.MaxValue, sfMeasure).Width;
            g.DrawString(heading, lblFont, subBrush, legend, sfL);

            // 图例与下方色带一一对应。仅有一个来源时直接强调名称与 100%。
            var legendFont = active.Length == 1 ? valFont : lblFont;
            float dot = DarkPalette.Sf(active.Length == 1 ? 8 : 6.5f, dpi);
            float dotSpace = dot + DarkPalette.Sf(5, dpi);
            var labels = active.Select(t =>
            {
                string label = withCharacter && active.Length >= 3 ? t.Label switch
                {
                    "Antigravity" => "AGY",
                    "Claude Code" => "Claude",
                    _ => t.Label
                } : t.Label;
                return $"{label} {OverviewFormatHelper.FormatShare(t.Val / (double)sum)}";
            }).ToArray();
            var widths = labels.Select(label => g.MeasureString(label, legendFont, int.MaxValue, sfMeasure).Width).ToArray();
            float itemWidths = widths.Sum() + labels.Length * dotSpace;
            float gapW = Math.Clamp((contentW - itemWidths - headingW - DarkPalette.Sf(12, dpi)) / Math.Max(1, labels.Length - 1),
                DarkPalette.Sf(4, dpi), DarkPalette.Sf(16, dpi));
            float dx = legend.Right - itemWidths - Math.Max(0, labels.Length - 1) * gapW;
            for (int i = 0; i < labels.Length; i++)
            {
                using var marker = new SolidBrush(active[i].Color);
                g.FillEllipse(marker, dx, curY + (lineH - dot) / 2, dot, dot);
                dx += dotSpace;
                g.DrawString(labels[i], legendFont, priBrush, new RectangleF(dx, curY, widths[i] + 2, lineH), sfL);
                dx += widths[i] + gapW;
            }

            curY += DarkPalette.Sf(24f * vScale, dpi);
            float barH = DarkPalette.Sf(8f * Math.Max(0.85f, vScale), dpi);
            var barRect = new RectangleF(rect.X + padX, curY, contentW, barH);
            float br = barH * 0.5f;

            using (var track = new SolidBrush(isLightPoster ? Color.FromArgb(0xE2, 0xE8, 0xF0) : Color.FromArgb(44, 0, 0, 0)))
            using (var trackBd = new Pen(isLightPoster ? Color.FromArgb(0xCB, 0xD5, 0xE1) : Color.FromArgb(32, 255, 255, 255), Math.Max(1f, DarkPalette.Sf(0.9f, dpi))))
            {
                DarkPalette.FillRoundedRect(g, track, barRect, br);
                DarkPalette.DrawRoundedRect(g, trackBd, barRect, br);
            }

            if (sum > 0)
            {
                float gap = active.Length > 1 ? DarkPalette.Sf(1.5f, dpi) : 0f;
                float avail = Math.Max(1f, contentW - gap * (active.Length - 1));

                using var barClip = DarkPalette.CreateRoundedRect(barRect, br);
                GraphicsState bst = g.Save();
                g.SetClip(barClip);

                float cx = barRect.X;
                for (int i = 0; i < active.Length; i++)
                {
                    float sw = i == active.Length - 1 ? Math.Max(0f, barRect.Right - cx) : avail * (float)((double)active[i].Val / sum);
                    var segRect = new RectangleF(cx, barRect.Y, Math.Max(1f, sw), barRect.Height);
                    using var fill = new SolidBrush(active[i].Color);
                    g.FillRectangle(fill, segRect);
                    cx += sw + gap;
                }

                g.Restore(bst);
            }
        }

        // ===== 页脚 =====
        float footY = rect.Bottom - DarkPalette.Sf(27f * vScale, dpi);
        using (var fFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Regular))
        using (var fBrush = new SolidBrush(textMut))
        using (var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        using (var sfR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            float fH = DarkPalette.Sf(16f, dpi);
            float sDot = DarkPalette.Sf(5.5f, dpi);
            Color safeGreen = isLightPoster ? Color.FromArgb(0x05, 0x96, 0x69) : Color.FromArgb(0x34, 0xD3, 0x99);
            using (var sg = new SolidBrush(Color.FromArgb(70, safeGreen)))
            {
                g.FillEllipse(sg, rect.X + padX - DarkPalette.Sf(1.5f, dpi), footY + (fH - sDot) * 0.5f - DarkPalette.Sf(1.5f, dpi), sDot + DarkPalette.Sf(3f, dpi), sDot + DarkPalette.Sf(3f, dpi));
            }
            using (var sb = new SolidBrush(safeGreen))
            {
                g.FillEllipse(sb, rect.X + padX, footY + (fH - sDot) * 0.5f, sDot, sDot);
            }

            float leftTextX = rect.X + padX + sDot + DarkPalette.Sf(6.5f, dpi);
            float leftZoneW = contentW * 0.42f;
            float rightZoneX = leftTextX + leftZoneW + DarkPalette.Sf(8f, dpi);
            float rightZoneW = Math.Max(80f, contentRight - rightZoneX);
            g.DrawString("100% 本地统计 · 零云端遥测", fFont, fBrush, new RectangleF(leftTextX, footY, leftZoneW, fH), sfL);
            g.DrawString($"{data.DateStamp} · Tokra Local", fFont, fBrush, new RectangleF(rightZoneX, footY, rightZoneW, fH), sfR);
        }

        g.Restore(st);
    }

    private static void PaintGlassMetricPod(
        Graphics g,
        RectangleF pod,
        int dpi,
        float vScale,
        bool isLight,
        Color fillTop,
        Color fillBot,
        Color borderCol,
        Color topHighlight,
        Color accentBar,
        string label,
        string? topRightPill,
        string heroText,
        Color heroTop,
        Color heroBot,
        Color heroGlow,
        string subLeft,
        string? subBadge,
        Color subBadgeColor,
        Color textSub)
    {
        float podRad = DarkPalette.Sf(14f, dpi);

        using (var bg = new LinearGradientBrush(pod, fillTop, fillBot, 90f))
        {
            DarkPalette.FillRoundedRect(g, bg, pod, podRad);
        }

        using (var clip = DarkPalette.CreateRoundedRect(pod, podRad))
        {
            GraphicsState ps = g.Save();
            g.SetClip(clip);


            using (var hiPen = new Pen(topHighlight, Math.Max(1f, DarkPalette.Sf(1f, dpi))))
            {
                g.DrawLine(hiPen, pod.Left + podRad * 0.7f, pod.Top + DarkPalette.Sf(0.9f, dpi), pod.Right - podRad * 0.7f, pod.Top + DarkPalette.Sf(0.9f, dpi));
            }

            g.Restore(ps);
        }

        using (var bdPen = new Pen(borderCol, Math.Max(1f, DarkPalette.Sf(1f, dpi))))
        {
            DarkPalette.DrawRoundedRect(g, bdPen, pod, podRad);
        }

        float inX = pod.X + DarkPalette.Sf(16f, dpi);
        float inW = Math.Max(60f, pod.Width - DarkPalette.Sf(32f, dpi));
        float row1Y = pod.Y + DarkPalette.Sf(12f * vScale, dpi);
        float row1H = DarkPalette.Sf(17f, dpi);

        using var lblFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
        using var subFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Regular);
        using var pillFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold);
        using var subBrush = new SolidBrush(textSub);
        using var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
        using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        float barW = DarkPalette.Sf(3f, dpi);
        float barH = DarkPalette.Sf(11.5f, dpi);
        using (var ab = new SolidBrush(accentBar))
        {
            DarkPalette.FillRoundedRect(g, ab, new RectangleF(inX, row1Y + (row1H - barH) * 0.5f, barW, barH), barW * 0.5f);
        }

        float rightReserved = 0f;
        if (!string.IsNullOrEmpty(topRightPill))
        {
            float pw = g.MeasureString(topRightPill, pillFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(13f, dpi);
            float ph = DarkPalette.Sf(17.5f, dpi);
            var pRect = new RectangleF(pod.Right - DarkPalette.Sf(14f, dpi) - pw, row1Y, pw, ph);
            using var pBg = new SolidBrush(Color.FromArgb(isLight ? 28 : 42, accentBar));
            using var pBd = new Pen(Color.FromArgb(isLight ? 115 : 135, accentBar), Math.Max(1f, DarkPalette.Sf(0.9f, dpi)));
            using var pFg = new SolidBrush(isLight ? accentBar : LerpColor(accentBar, Color.White, 0.42f));
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            DarkPalette.FillRoundedRect(g, pBg, pRect, ph * 0.5f);
            DarkPalette.DrawRoundedRect(g, pBd, pRect, ph * 0.5f);
            g.DrawString(topRightPill, pillFont, pFg, pRect, sfC);
            rightReserved = pw + DarkPalette.Sf(8f, dpi);
        }

        g.DrawString(label, lblFont, subBrush, new RectangleF(inX + barW + DarkPalette.Sf(7f, dpi), row1Y, Math.Max(40f, inW - barW - DarkPalette.Sf(7f, dpi) - rightReserved), row1H), sfL);

        float heroY = row1Y + DarkPalette.Sf(23f * vScale, dpi);
        float heroH = DarkPalette.Sf(53f * vScale, dpi);
        float baseHeroPt = 40f * Math.Max(0.84f, vScale);
        float chosenPt = baseHeroPt;
        while (chosenPt > 20f)
        {
            using var probe = DarkPalette.CreateUiPixelFont(chosenPt, dpi, FontStyle.Bold);
            if (g.MeasureString(heroText, probe, int.MaxValue, sfMeasure).Width <= inW)
            {
                break;
            }

            chosenPt -= 2f;
        }

        using (var bigFont = DarkPalette.CreateUiPixelFont(chosenPt, dpi, FontStyle.Bold))
        {
            var heroRect = new RectangleF(inX - DarkPalette.Sf(1.5f, dpi), heroY, inW + DarkPalette.Sf(4f, dpi), heroH);

            if (!isLight)
            {
                using var gBrush = new SolidBrush(heroGlow);
                var gRect = heroRect;
                gRect.Offset(0f, DarkPalette.Sf(1.6f, dpi));
                g.DrawString(heroText, bigFont, gBrush, gRect, sfL);
            }

            using var heroGrad = new LinearGradientBrush(
                new RectangleF(heroRect.X, heroRect.Y, Math.Max(10f, heroRect.Width), Math.Max(10f, heroRect.Height)),
                heroTop,
                heroBot,
                90f);
            g.DrawString(heroText, bigFont, heroGrad, heroRect, sfL);
        }

        float subY = pod.Bottom - DarkPalette.Sf(27f * vScale, dpi);
        float subH = DarkPalette.Sf(18f, dpi);
        if (!string.IsNullOrEmpty(subBadge))
        {
            float subLW = g.MeasureString(subLeft, subFont, int.MaxValue, sfMeasure).Width;
            float badgeW = g.MeasureString(subBadge, pillFont, int.MaxValue, sfMeasure).Width + DarkPalette.Sf(12f, dpi);
            if (subLW + DarkPalette.Sf(8f, dpi) + badgeW <= inW)
            {
                g.DrawString(subLeft, subFont, subBrush, new RectangleF(inX, subY, subLW + DarkPalette.Sf(4f, dpi), subH), sfL);
                float bH = DarkPalette.Sf(17f, dpi);
                var sbRect = new RectangleF(inX + subLW + DarkPalette.Sf(8f, dpi), subY + (subH - bH) * 0.5f, badgeW, bH);
                using var sBg = new SolidBrush(Color.FromArgb(isLight ? 24 : 36, subBadgeColor));
                using var sBd = new Pen(Color.FromArgb(isLight ? 95 : 115, subBadgeColor), Math.Max(1f, DarkPalette.Sf(0.9f, dpi)));
                using var sFg = new SolidBrush(isLight ? subBadgeColor : LerpColor(subBadgeColor, Color.White, 0.40f));
                using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                DarkPalette.FillRoundedRect(g, sBg, sbRect, bH * 0.5f);
                DarkPalette.DrawRoundedRect(g, sBd, sbRect, bH * 0.5f);
                g.DrawString(subBadge, pillFont, sFg, sbRect, sfC);
            }
            else
            {
                g.DrawString($"{subLeft} · {subBadge}", subFont, subBrush, new RectangleF(inX, subY, inW, subH), sfL);
            }
        }
        else
        {
            g.DrawString(subLeft, subFont, subBrush, new RectangleF(inX, subY, inW, subH), sfL);
        }
    }

    private static void PaintRadialOrb(Graphics g, float cx, float cy, float rx, float ry, Color centerColor)
    {
        if (rx <= 1f || ry <= 1f || centerColor.A <= 0)
        {
            return;
        }

        using var path = new GraphicsPath();
        path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = centerColor,
            SurroundColors = [Color.FromArgb(0, centerColor)],
            FocusScales = new PointF(0.12f, 0.12f)
        };
        g.FillPath(brush, path);
    }

    private static void PaintHoloFoilStripes(Graphics g, RectangleF rect, Color foilCol, int dpi)
    {
        float w1 = DarkPalette.Sf(72f, dpi);
        float w2 = DarkPalette.Sf(26f, dpi);
        float shift = rect.Height * 0.62f;

        void DrawBand(float xTop, float bandW, int peakAlpha)
        {
            PointF[] poly =
            [
                new(xTop, rect.Top - 2f),
                new(xTop + bandW, rect.Top - 2f),
                new(xTop + bandW - shift, rect.Bottom + 2f),
                new(xTop - shift, rect.Bottom + 2f)
            ];
            using var gp = new GraphicsPath();
            gp.AddPolygon(poly);
            using var lg = new LinearGradientBrush(
                new PointF(xTop, rect.Top),
                new PointF(xTop + bandW, rect.Top + bandW * 0.45f),
                Color.FromArgb(0, foilCol),
                Color.FromArgb(0, foilCol));
            lg.InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, foilCol), Color.FromArgb(peakAlpha, foilCol), Color.FromArgb(0, foilCol)],
                Positions = [0f, 0.5f, 1f]
            };
            g.FillPath(lg, gp);
        }

        DrawBand(rect.X + rect.Width * 0.10f, w1, foilCol.A / 3);
        DrawBand(rect.Right + w2, w2, foilCol.A / 3);
    }

    private static void PaintTechDotMatrix(Graphics g, RectangleF rect, Color dotCol, int dpi)
    {
        float step = DarkPalette.Sf(16f, dpi);
        float d = Math.Max(1.2f, DarkPalette.Sf(1.6f, dpi));
        const int cols = 10;
        const int rows = 6;
        float startX = rect.Right - DarkPalette.Sf(18f, dpi) - (cols - 1) * step;
        float startY = rect.Top + DarkPalette.Sf(18f, dpi);

        // 复用单支 SolidBrush 动态切换颜色，避免 60 次 GDI+ 画刷创建/销毁
        using var b = new SolidBrush(dotCol);
        for (int r = 0; r < rows; r++)
        {
            float rowFade = 1f - r / (float)(rows + 1);
            float py = startY + r * step;
            for (int c = 0; c < cols; c++)
            {
                int alpha = (int)Math.Round(dotCol.A * ((c + 1f) / cols) * rowFade);
                if (alpha < 4)
                {
                    continue;
                }

                b.Color = Color.FromArgb(alpha, dotCol);
                g.FillEllipse(b, startX + c * step, py, d, d);
            }
        }
    }

    private static void PaintCardCornerReticles(Graphics g, RectangleF rect, Color col, int dpi)
    {
        float inset = DarkPalette.Sf(10f, dpi);
        float arm = DarkPalette.Sf(10f, dpi);
        using var pen = new Pen(col, Math.Max(1f, DarkPalette.Sf(1f, dpi)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        g.DrawLine(pen, rect.Left + inset, rect.Top + inset, rect.Left + inset + arm, rect.Top + inset);
        g.DrawLine(pen, rect.Left + inset, rect.Top + inset, rect.Left + inset, rect.Top + inset + arm);
        g.DrawLine(pen, rect.Right - inset, rect.Bottom - inset, rect.Right - inset - arm, rect.Bottom - inset);
        g.DrawLine(pen, rect.Right - inset, rect.Bottom - inset, rect.Right - inset, rect.Bottom - inset - arm);
    }

    private static void PaintDiamondSpark(Graphics g, float cx, float cy, float r, Color outerCol, Color innerCol)
    {
        using (var glow = new SolidBrush(Color.FromArgb(72, outerCol)))
        {
            g.FillEllipse(glow, cx - r * 1.6f, cy - r * 1.6f, r * 3.2f, r * 3.2f);
        }

        PointF[] diamond =
        [
            new(cx, cy - r),
            new(cx + r, cy),
            new(cx, cy + r),
            new(cx - r, cy)
        ];
        using (var b = new SolidBrush(outerCol))
        {
            g.FillPolygon(b, diamond);
        }

        float ir = r * 0.45f;
        PointF[] core =
        [
            new(cx, cy - ir),
            new(cx + ir, cy),
            new(cx, cy + ir),
            new(cx - ir, cy)
        ];
        using (var cb = new SolidBrush(innerCol))
        {
            g.FillPolygon(cb, core);
        }
    }

    // ==================== 蓝紫渐变主行动按钮 ====================

    private sealed class PrimaryGradientButton : Control
    {
        private bool _hovered;
        private bool _pressed;
        private Font? _cachedFont;
        private int _cachedFontDpi;
        private string? _measuredText;
        private int _measuredDpi;
        private int _measuredWidth;

        public PrimaryGradientButton()
        {
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw,
                true);
            Cursor = Cursors.Hand;
            BackColor = DarkPalette.WindowBg;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);
        }

        private Font EnsureButtonFont(int dpi)
        {
            if (_cachedFont is not null && _cachedFontDpi == dpi)
            {
                return _cachedFont;
            }

            Font? old = _cachedFont;
            _cachedFont = DarkPalette.CreateUiPixelFont(11.1f, dpi, FontStyle.Bold);
            _cachedFontDpi = dpi;
            old?.Dispose();
            return _cachedFont;
        }

        public Size GetPreferredSizePx(int height, int dpiOverride = 0)
        {
            int dpi = dpiOverride > 0 ? dpiOverride : (DeviceDpi > 0 ? DeviceDpi : 96);
            string text = Text ?? string.Empty;
            if (_measuredWidth > 0 && _measuredDpi == dpi && _measuredText == text)
            {
                return new Size(_measuredWidth, height);
            }

            Font font = EnsureButtonFont(dpi);
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            using var sfMeasure = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
            float tw = g.MeasureString(text, font, int.MaxValue, sfMeasure).Width;
            _measuredWidth = (int)Math.Ceiling(tw + DarkPalette.Sf(28f, dpi));
            _measuredDpi = dpi;
            _measuredText = text;
            return new Size(_measuredWidth, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

            Color fill = _pressed ? DarkPalette.Blend(Color.Black, DarkPalette.Accent, .16f)
                : _hovered ? DarkPalette.Blend(Color.White, DarkPalette.Accent, .10f) : DarkPalette.Accent;
            using var background = new SolidBrush(fill);
            DarkPalette.FillRoundedRect(g, background, rect, r);
            Font font = EnsureButtonFont(dpi);
            using var brush = new SolidBrush(DarkPalette.TextOnFill(fill));
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(Text, font, brush, rect, sfC);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _cachedFont?.Dispose();
                _cachedFont = null;
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    }
}
