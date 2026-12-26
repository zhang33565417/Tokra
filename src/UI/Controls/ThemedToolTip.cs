#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Tokra.Theme;

namespace Tokra.UI.Controls;

/// <summary>
/// 现代化自绘 Tooltip 引擎（全面替代 WinForms 原生系统 ToolTip）：
/// - 基于 Win32 UpdateLayeredWindow 每像素 Alpha 透明，支持真正抗锯齿圆角、多层柔和投影与 120ms 淡入微上浮动画；
/// - WS_EX_TRANSPARENT | WS_EX_NOACTIVATE 鼠标完全穿透、绝不抢焦点、绝不挡点击；
/// - 跟随全站 5 套主题（曜石赛博 / 极客终端 HUD 角标 / 晨纸 Pro / 青雾 / 暖沙）；
/// - 智能结构化排版：自动识别单行快捷键徽章 (F5)、多行标题与分割线、键值对双色层级、工具品牌色点与尾行操作指引。
/// </summary>
public sealed class ThemedToolTip : IDisposable
{
    private readonly Dictionary<Control, string> _captions = new();
    private readonly HashSet<Control> _hooked = new();
    private readonly System.Windows.Forms.Timer _delayTimer;
    private readonly System.Windows.Forms.Timer _autoPopTimer;
    private readonly System.Windows.Forms.Timer _guardTimer;

    private LayeredToolTipForm? _popup;
    private Control? _hoveredControl;
    private Control? _dynamicOwner;
    private string? _pendingText;
    private string? _shownText;
    private DateTime _lastHiddenUtc = DateTime.MinValue;
    private bool _disposed;

    public int InitialDelay { get; set; } = 260;
    public int ReshowDelay { get; set; } = 110;
    public int AutoPopDelay { get; set; } = 12000;
    public float MaxWidthLogical { get; set; } = 368f;

    public ThemedToolTip()
    {
        _delayTimer = new System.Windows.Forms.Timer { Interval = InitialDelay };
        _delayTimer.Tick += (_, _) =>
        {
            _delayTimer.Stop();
            ShowNow();
        };

        _autoPopTimer = new System.Windows.Forms.Timer { Interval = AutoPopDelay };
        _autoPopTimer.Tick += (_, _) => Hide();

        _guardTimer = new System.Windows.Forms.Timer { Interval = 160 };
        _guardTimer.Tick += (_, _) => VerifyHoverStillValid();
    }

    /// <summary>
    /// 兼容 System.Windows.Forms.ToolTip.SetToolTip 签名；支持悬停期间动态更新内容。
    /// </summary>
    public void SetToolTip(Control control, string? caption)
    {
        if (_disposed || control.IsDisposed)
        {
            return;
        }

        string normalized = caption?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(normalized))
        {
            _captions.Remove(control);
            if (_hoveredControl == control)
            {
                _pendingText = null;
                Hide();
            }

            return;
        }

        bool isNewControl = _hooked.Add(control);
        _captions[control] = normalized;

        if (isNewControl)
        {
            control.MouseEnter += OnControlMouseEnter;
            control.MouseMove += OnControlMouseMove;
            control.MouseLeave += OnControlMouseLeave;
            control.MouseDown += OnControlMouseDown;
            control.VisibleChanged += OnControlVisibleChanged;
            control.Disposed += OnControlDisposed;
        }

        if (_hoveredControl == control)
        {
            if (_popup is { IsShown: true })
            {
                if (!string.Equals(_shownText, normalized, StringComparison.Ordinal))
                {
                    _pendingText = normalized;
                    ShowNow(reposition: true, animate: false);
                }
            }
            else
            {
                _pendingText = normalized;
                if (!_delayTimer.Enabled)
                {
                    ScheduleShow();
                }
            }
        }
    }

    public void Hide(IWin32Window? _ = null)
    {
        Hide();
    }

    public void Hide()
    {
        _delayTimer.Stop();
        _autoPopTimer.Stop();
        _guardTimer.Stop();
        _shownText = null;
        _dynamicOwner = null;

        if (_popup is { IsShown: true })
        {
            _popup.HidePopup();
            _lastHiddenUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 图表/矩阵数据点专用的顶层实时悬浮模式：零延迟即时弹出、免重绘丝滑跟随光标，永远位于所有子控件之上，彻底杜绝 Z-Order 压盖与卡片边缘裁切。
    /// </summary>
    public void ShowDynamic(Control owner, string caption, Point screenCursor)
    {
        if (_disposed || owner.IsDisposed || !owner.Visible)
        {
            return;
        }

        string normalized = caption?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(normalized))
        {
            HideDynamic(owner);
            return;
        }

        Form? hostForm = owner.FindForm();
        if (hostForm is null || hostForm.IsDisposed || !hostForm.Visible || hostForm.WindowState == FormWindowState.Minimized)
        {
            HideDynamic(owner);
            return;
        }

        _delayTimer.Stop();
        _hoveredControl = owner;
        _dynamicOwner = owner;

        int dpi = owner.DeviceDpi;
        bool alreadyShown = _popup is { IsShown: true };

        if (alreadyShown && string.Equals(_shownText, normalized, StringComparison.Ordinal))
        {
            _popup!.MoveToCursor(screenCursor, dpi);
        }
        else
        {
            _popup ??= new LayeredToolTipForm();
            _shownText = normalized;
            _popup.RenderAndShow(normalized, screenCursor, dpi, MaxWidthLogical, reposition: true, animate: !alreadyShown);
        }

        _autoPopTimer.Stop();
        _autoPopTimer.Interval = Math.Max(15000, AutoPopDelay);
        _autoPopTimer.Start();

        if (!_guardTimer.Enabled)
        {
            _guardTimer.Start();
        }
    }

    /// <summary>
    /// 关闭指定图表控件驱动的顶层动态悬浮卡（不会误关鼠标移入子控件触发的新提示）。
    /// </summary>
    public void HideDynamic(Control owner)
    {
        if (_dynamicOwner == owner)
        {
            _hoveredControl = null;
            Hide();
        }
    }

    /// <summary>
    /// 主题切换时刷新当前可见的 Tooltip 表面。
    /// </summary>
    public void RefreshTheme()
    {
        if (_disposed || _popup is not { IsShown: true } || string.IsNullOrEmpty(_shownText))
        {
            return;
        }

        int dpi = _hoveredControl is { IsDisposed: false } ? _hoveredControl.DeviceDpi : 96;
        _popup.RenderAndShow(_shownText, Cursor.Position, dpi, MaxWidthLogical, reposition: false, animate: false);
    }

    /// <summary>
    /// 使用与真实弹窗完全一致的排版与 GDI+ 渲染管线生成预览位图（供截图 QA 校验）。
    /// </summary>
    public Bitmap RenderPreviewBitmap(string caption, int dpi = 96)
    {
        return TooltipRenderer.RenderBitmap(caption, dpi, MaxWidthLogical, out _, out _);
    }

    private void OnControlMouseEnter(object? sender, EventArgs e)
    {
        if (_disposed || sender is not Control control || control.IsDisposed)
        {
            return;
        }

        _hoveredControl = control;
        if (_captions.TryGetValue(control, out string? text) && !string.IsNullOrEmpty(text))
        {
            _pendingText = text;
            ScheduleShow();
        }
    }

    private void OnControlMouseMove(object? sender, MouseEventArgs e)
    {
        if (_disposed || sender is not Control control || control.IsDisposed)
        {
            return;
        }

        if (_hoveredControl != control)
        {
            _hoveredControl = control;
            if (_captions.TryGetValue(control, out string? text) && !string.IsNullOrEmpty(text))
            {
                _pendingText = text;
                ScheduleShow();
            }
        }
    }

    private void OnControlMouseLeave(object? sender, EventArgs e)
    {
        if (sender is Control control && _hoveredControl == control)
        {
            _hoveredControl = null;
            _pendingText = null;
            Hide();
        }
    }

    private void OnControlMouseDown(object? sender, MouseEventArgs e)
    {
        Hide();
    }

    private void OnControlVisibleChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && (!control.Visible || !control.IsHandleCreated) && _hoveredControl == control)
        {
            _hoveredControl = null;
            _pendingText = null;
            Hide();
        }
    }

    private void OnControlDisposed(object? sender, EventArgs e)
    {
        if (sender is Control control)
        {
            _captions.Remove(control);
            _hooked.Remove(control);
            if (_hoveredControl == control)
            {
                _hoveredControl = null;
                _pendingText = null;
                Hide();
            }
        }
    }

    private void ScheduleShow()
    {
        _delayTimer.Stop();
        bool withinReshow = (DateTime.UtcNow - _lastHiddenUtc).TotalMilliseconds <= 550;
        int delay = withinReshow ? Math.Max(40, ReshowDelay) : Math.Max(60, InitialDelay);
        _delayTimer.Interval = delay;
        _delayTimer.Start();
        if (!_guardTimer.Enabled)
        {
            _guardTimer.Start();
        }
    }

    private void ShowNow(bool reposition = true, bool animate = true)
    {
        if (_disposed || _hoveredControl is null || _hoveredControl.IsDisposed || !_hoveredControl.Visible)
        {
            Hide();
            return;
        }

        Form? hostForm = _hoveredControl.FindForm();
        if (hostForm is null || hostForm.IsDisposed || !hostForm.Visible || hostForm.WindowState == FormWindowState.Minimized)
        {
            Hide();
            return;
        }

        if (!_captions.TryGetValue(_hoveredControl, out string? text) || string.IsNullOrEmpty(text))
        {
            text = _pendingText;
        }

        if (string.IsNullOrEmpty(text))
        {
            Hide();
            return;
        }

        // 确认鼠标仍位于目标控件屏幕范围内
        Point cursor = Cursor.Position;
        Rectangle ctrlScreenRect = _hoveredControl.RectangleToScreen(_hoveredControl.ClientRectangle);
        if (!ctrlScreenRect.Contains(cursor))
        {
            _hoveredControl = null;
            Hide();
            return;
        }

        _popup ??= new LayeredToolTipForm();
        _shownText = text;
        int dpi = _hoveredControl.DeviceDpi;
        _popup.RenderAndShow(text, cursor, dpi, MaxWidthLogical, reposition, animate);

        _autoPopTimer.Stop();
        _autoPopTimer.Interval = Math.Max(2000, AutoPopDelay);
        _autoPopTimer.Start();

        if (!_guardTimer.Enabled)
        {
            _guardTimer.Start();
        }
    }

    private void VerifyHoverStillValid()
    {
        if (_disposed || _hoveredControl is null || _hoveredControl.IsDisposed || !_hoveredControl.Visible)
        {
            _hoveredControl = null;
            Hide();
            return;
        }

        Form? hostForm = _hoveredControl.FindForm();
        if (hostForm is null || hostForm.IsDisposed || !hostForm.Visible || hostForm.WindowState == FormWindowState.Minimized)
        {
            _hoveredControl = null;
            Hide();
            return;
        }

        try
        {
            Rectangle ctrlScreenRect = _hoveredControl.RectangleToScreen(_hoveredControl.ClientRectangle);
            if (!ctrlScreenRect.Contains(Cursor.Position))
            {
                _hoveredControl = null;
                Hide();
            }
        }
        catch
        {
            _hoveredControl = null;
            Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _delayTimer.Stop();
        _delayTimer.Dispose();
        _autoPopTimer.Stop();
        _autoPopTimer.Dispose();
        _guardTimer.Stop();
        _guardTimer.Dispose();

        foreach (Control control in _hooked.ToList())
        {
            if (!control.IsDisposed)
            {
                control.MouseEnter -= OnControlMouseEnter;
                control.MouseMove -= OnControlMouseMove;
                control.MouseLeave -= OnControlMouseLeave;
                control.MouseDown -= OnControlMouseDown;
                control.VisibleChanged -= OnControlVisibleChanged;
                control.Disposed -= OnControlDisposed;
            }
        }

        _hooked.Clear();
        _captions.Clear();
        _popup?.Dispose();
        _popup = null;
    }

    // ==================== 结构化富文本渲染引擎 ====================

    private static class TooltipRenderer
    {
        private static readonly Regex TrailingShortcutRegex = new(@"\s*\(([A-Za-z0-9+\- ]{1,12})\)\s*$", RegexOptions.Compiled);
        private static readonly Regex DividerLineRegex = new(@"^[\s─━\-_=·•]{4,}$", RegexOptions.Compiled);

        private enum LineKind
        {
            Divider,
            Header,
            KeyValue,
            Plain,
            FooterHint,
            SingleWithShortcut
        }

        private sealed record ParsedLine(
            LineKind Kind,
            string Primary,
            string Secondary,
            Color? DotColor,
            Color? ValueColor);

        public static Bitmap RenderBitmap(
            string rawText,
            int dpi,
            float maxWidthLogical,
            out Size cardLogicalSize,
            out int shadowMarginPx)
        {
            var pal = DarkPalette.GetTooltipPalette();
            List<ParsedLine> lines = ParseLines(rawText);

            float padX = DarkPalette.Sf(12f, dpi);
            float padY = DarkPalette.Sf(9f, dpi);
            float maxContentW = DarkPalette.Sf(maxWidthLogical, dpi) - padX * 2f;
            float minCardW = DarkPalette.Sf(54f, dpi);

            using var headerFont = DarkPalette.CreateUiPixelFont(11.0f, dpi, FontStyle.Bold);
            using var bodyFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Regular);
            using var boldBodyFont = DarkPalette.CreateUiPixelFont(10.3f, dpi, FontStyle.Bold);
            using var monoValFont = DarkPalette.CreateMonoPixelFont(10.2f, dpi, FontStyle.Regular);
            using var kbdFont = DarkPalette.CreateMonoPixelFont(9.2f, dpi, FontStyle.Bold);
            using var hintFont = DarkPalette.CreateUiPixelFont(9.5f, dpi, FontStyle.Regular);
            using var sfMeasure = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 预测量每行宽高
            using var measureBmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
            using var mg = Graphics.FromImage(measureBmp);
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            float lineGap = DarkPalette.Sf(4.5f, dpi);
            float dividerHeight = DarkPalette.Sf(9f, dpi);
            float dotDiameter = DarkPalette.Sf(5.8f, dpi);
            float dotGap = DarkPalette.Sf(6.5f, dpi);

            var rowMetrics = new List<(ParsedLine Line, float Height, float Width, float KeyWidth)>(lines.Count);
            float maxRowW = 0f;
            float totalContentH = 0f;

            for (int i = 0; i < lines.Count; i++)
            {
                ParsedLine ln = lines[i];
                float h;
                float w;
                float keyW = 0f;

                switch (ln.Kind)
                {
                    case LineKind.Divider:
                        h = dividerHeight;
                        w = 0f;
                        break;

                    case LineKind.SingleWithShortcut:
                    {
                        float textW = MeasureSingleLineWidth(mg, ln.Primary, bodyFont, sfMeasure);
                        float kbdTextW = MeasureSingleLineWidth(mg, ln.Secondary, kbdFont, sfMeasure);
                        float kbdW = kbdTextW + DarkPalette.Sf(11f, dpi);
                        w = textW + DarkPalette.Sf(8f, dpi) + kbdW;
                        h = DarkPalette.Sf(18f, dpi);
                        break;
                    }

                    case LineKind.Header:
                    {
                        SizeF sz = MeasureWrapped(mg, ln.Primary, headerFont, maxContentW);
                        w = Math.Min(maxContentW, sz.Width);
                        h = Math.Max(DarkPalette.Sf(17f, dpi), sz.Height);
                        break;
                    }

                    case LineKind.FooterHint:
                    {
                        SizeF sz = MeasureWrapped(mg, ln.Primary, hintFont, maxContentW);
                        w = Math.Min(maxContentW, sz.Width);
                        h = Math.Max(DarkPalette.Sf(15f, dpi), sz.Height);
                        break;
                    }

                    case LineKind.KeyValue:
                    {
                        float prefixOffset = ln.DotColor.HasValue ? (dotDiameter + dotGap) : 0f;
                        string keyWithColon = ln.Primary + ":";
                        float keyGap = DarkPalette.Sf(5.5f, dpi);
                        keyW = MeasureSingleLineWidth(mg, keyWithColon, bodyFont, sfMeasure) + keyGap;
                        float availValW = Math.Max(DarkPalette.Sf(96f, dpi), maxContentW - prefixOffset - keyW);
                        Font valFont = i == 0 && lines.Count > 1 ? boldBodyFont : bodyFont;
                        SizeF valSz = MeasureWrapped(mg, ln.Secondary, valFont, availValW);

                        if (valSz.Height > DarkPalette.Sf(22f, dpi) && keyW > maxContentW * 0.34f)
                        {
                            // 超长值整行回落测量，确保完整展示
                            SizeF fullSz = MeasureWrapped(mg, keyWithColon + " " + ln.Secondary, valFont, maxContentW - prefixOffset);
                            w = Math.Min(maxContentW, prefixOffset + fullSz.Width);
                            h = Math.Max(DarkPalette.Sf(16.5f, dpi), fullSz.Height);
                            keyW = -1f; // 标记为合并换行模式
                        }
                        else
                        {
                            w = Math.Min(maxContentW, prefixOffset + keyW + valSz.Width);
                            h = Math.Max(DarkPalette.Sf(16.5f, dpi), valSz.Height);
                        }

                        break;
                    }

                    default:
                    {
                        SizeF sz = MeasureWrapped(mg, ln.Primary, bodyFont, maxContentW);
                        w = Math.Min(maxContentW, sz.Width);
                        h = Math.Max(DarkPalette.Sf(16.5f, dpi), sz.Height);
                        break;
                    }
                }

                rowMetrics.Add((ln, h, w, keyW));
                if (w > maxRowW)
                {
                    maxRowW = w;
                }

                totalContentH += h;
                if (i < lines.Count - 1 && ln.Kind != LineKind.Divider && lines[i + 1].Kind != LineKind.Divider)
                {
                    totalContentH += lineGap;
                }
            }

            // 单行精简垂直内边距，使胶囊更利落
            if (lines.Count == 1)
            {
                padX = DarkPalette.Sf(11.5f, dpi);
                padY = DarkPalette.Sf(7.5f, dpi);
            }

            float cardW = Math.Max(minCardW, MathF.Ceiling(maxRowW + padX * 2f + DarkPalette.Sf(2f, dpi)));
            float cardH = MathF.Ceiling(totalContentH + padY * 2f);
            cardLogicalSize = new Size((int)cardW, (int)cardH);

            shadowMarginPx = Math.Max(16, DarkPalette.S(18, dpi));
            int bmpW = (int)cardW + shadowMarginPx * 2;
            int bmpH = (int)cardH + shadowMarginPx * 2;

            var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            DarkPalette.ConfigureHighQuality(g);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            var cardRect = new RectangleF(shadowMarginPx, shadowMarginPx, cardW - 1f, cardH - 1f);
            DarkPalette.PaintTooltipSurface(g, cardRect, dpi, drawSoftShadow: true);

            using var titleBrush = new SolidBrush(pal.TitleAccent);
            using var primaryBrush = new SolidBrush(pal.TextPrimary);
            using var secondaryBrush = new SolidBrush(pal.TextSecondary);
            using var mutedBrush = new SolidBrush(pal.TextMuted);
            using var dividerPen = new Pen(pal.Divider, 1f);
            using var sfWrap = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter
            };
            using var sfSingle = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            float curY = cardRect.Y + padY;
            float leftX = cardRect.X + padX;
            float contentW = cardRect.Width - padX * 2f;

            for (int i = 0; i < rowMetrics.Count; i++)
            {
                var (ln, h, _, keyW) = rowMetrics[i];

                switch (ln.Kind)
                {
                    case LineKind.Divider:
                    {
                        float dy = curY + h * 0.5f;
                        g.DrawLine(dividerPen, leftX, dy, cardRect.Right - padX, dy);
                        break;
                    }

                    case LineKind.SingleWithShortcut:
                    {
                        float textW = MeasureSingleLineWidth(g, ln.Primary, bodyFont, sfMeasure);
                        g.DrawString(ln.Primary, bodyFont, primaryBrush, new RectangleF(leftX, curY, textW + 4f, h), sfSingle);

                        float kbdTextW = MeasureSingleLineWidth(g, ln.Secondary, kbdFont, sfMeasure);
                        float kbdW = kbdTextW + DarkPalette.Sf(11f, dpi);
                        float kbdH = DarkPalette.Sf(16f, dpi);
                        var kbdRect = new RectangleF(
                            leftX + textW + DarkPalette.Sf(7.5f, dpi),
                            curY + (h - kbdH) * 0.5f,
                            kbdW,
                            kbdH);

                        Color kbdBgColor = pal.ShowMiniHudCorners
                            ? Color.FromArgb(34, 0x10, 0xB9, 0x81)
                            : Color.FromArgb(30, 0xFF, 0xFF, 0xFF);
                        Color kbdBdColor = pal.ShowMiniHudCorners
                            ? Color.FromArgb(128, 0x10, 0xB9, 0x81)
                            : Color.FromArgb(62, 0xFF, 0xFF, 0xFF);
                        using var kbdFill = new SolidBrush(kbdBgColor);
                        using var kbdBorder = new Pen(kbdBdColor, 1f);
                        float kbdRad = DarkPalette.Sf(pal.ShowMiniHudCorners ? 2.5f : 4.5f, dpi);
                        DarkPalette.FillRoundedRect(g, kbdFill, kbdRect, kbdRad);
                        DarkPalette.DrawRoundedRect(g, kbdBorder, kbdRect, kbdRad);

                        using var sfCenter = new StringFormat(StringFormat.GenericTypographic)
                        {
                            Alignment = StringAlignment.Center,
                            LineAlignment = StringAlignment.Center,
                            FormatFlags = StringFormatFlags.NoWrap
                        };
                        var kbdTextRect = new RectangleF(kbdRect.X, kbdRect.Y + DarkPalette.Sf(0.7f, dpi), kbdRect.Width, kbdRect.Height);
                        g.DrawString(ln.Secondary, kbdFont, titleBrush, kbdTextRect, sfCenter);
                        break;
                    }

                    case LineKind.Header:
                    {
                        g.DrawString(ln.Primary, headerFont, titleBrush, new RectangleF(leftX, curY, contentW, h + 2f), sfWrap);
                        break;
                    }

                    case LineKind.FooterHint:
                    {
                        g.DrawString(ln.Primary, hintFont, mutedBrush, new RectangleF(leftX, curY, contentW, h + 2f), sfWrap);
                        break;
                    }

                    case LineKind.KeyValue:
                    {
                        float x = leftX;
                        if (ln.DotColor.HasValue)
                        {
                            float dotY = curY + (DarkPalette.Sf(15.5f, dpi) - dotDiameter) * 0.5f;
                            using var dotBrush = new SolidBrush(ln.DotColor.Value);
                            g.FillEllipse(dotBrush, x, dotY, dotDiameter, dotDiameter);
                            x += dotDiameter + dotGap;
                        }

                        Font valFont = i == 0 && rowMetrics.Count > 1 ? boldBodyFont : bodyFont;
                        if (keyW < 0f)
                        {
                            using var vb = new SolidBrush(ln.ValueColor ?? pal.TextPrimary);
                            g.DrawString(ln.Primary + ": " + ln.Secondary, valFont, vb, new RectangleF(x, curY, Math.Max(40f, cardRect.Right - padX - x), h + 2f), sfWrap);
                        }
                        else
                        {
                            string keyText = ln.Primary + ":";
                            g.DrawString(keyText, bodyFont, secondaryBrush, new RectangleF(x, curY, keyW + 3f, DarkPalette.Sf(16.5f, dpi)), sfSingle);

                            float vx = x + keyW;
                            float vw = Math.Max(32f, cardRect.Right - padX - vx);
                            if (h <= DarkPalette.Sf(19f, dpi))
                            {
                                DrawSegmentedValue(
                                    g,
                                    ln.Primary,
                                    ln.Secondary,
                                    valFont,
                                    ln.ValueColor ?? pal.TextPrimary,
                                    pal.TextMuted,
                                    vx,
                                    curY,
                                    vw + 4f,
                                    h,
                                    sfMeasure,
                                    sfSingle);
                            }
                            else
                            {
                                using var vb = new SolidBrush(ln.ValueColor ?? pal.TextPrimary);
                                g.DrawString(ln.Secondary, valFont, vb, new RectangleF(vx, curY, vw, h + 2f), sfWrap);
                            }
                        }

                        break;
                    }

                    default:
                    {
                        g.DrawString(ln.Primary, bodyFont, primaryBrush, new RectangleF(leftX, curY, contentW, h + 2f), sfWrap);
                        break;
                    }
                }

                curY += h;
                if (i < rowMetrics.Count - 1 && ln.Kind != LineKind.Divider && rowMetrics[i + 1].Line.Kind != LineKind.Divider)
                {
                    curY += lineGap;
                }
            }

            return bmp;
        }

        private static List<ParsedLine> ParseLines(string rawText)
        {
            string[] rawLines = rawText
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');

            var cleaned = new List<string>(rawLines.Length);
            foreach (string raw in rawLines)
            {
                string trimmed = raw.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    cleaned.Add(trimmed);
                }
            }

            var result = new List<ParsedLine>();
            if (cleaned.Count == 0)
            {
                return result;
            }

            // 单行快速路径
            if (cleaned.Count == 1)
            {
                string single = cleaned[0];
                Match m = TrailingShortcutRegex.Match(single);
                if (m.Success && m.Index > 0)
                {
                    string main = single[..m.Index].TrimEnd();
                    string key = m.Groups[1].Value.Trim();
                    result.Add(new ParsedLine(LineKind.SingleWithShortcut, main, key, null, null));
                    return result;
                }

                int colonIdx = single.IndexOf('：');
                if (colonIdx > 0 && colonIdx <= 6 && colonIdx < single.Length - 1)
                {
                    string k = single[..colonIdx].Trim();
                    string v = single[(colonIdx + 1)..].Trim();
                    result.Add(new ParsedLine(LineKind.KeyValue, k, v, null, Color.FromArgb(0xF8, 0xFA, 0xFC)));
                    return result;
                }

                result.Add(new ParsedLine(LineKind.Plain, single, string.Empty, null, null));
                return result;
            }

            // 多行结构化解析
            for (int i = 0; i < cleaned.Count; i++)
            {
                string line = cleaned[i];
                if (DividerLineRegex.IsMatch(line))
                {
                    if (result.Count > 0 && result[^1].Kind != LineKind.Divider)
                    {
                        result.Add(new ParsedLine(LineKind.Divider, string.Empty, string.Empty, null, null));
                    }

                    continue;
                }

                bool isLast = i == cleaned.Count - 1;
                if (isLast && (line.StartsWith("点击", StringComparison.Ordinal) || line.StartsWith("左键", StringComparison.Ordinal)))
                {
                    if (result.Count > 0 && result[^1].Kind != LineKind.Divider)
                    {
                        result.Add(new ParsedLine(LineKind.Divider, string.Empty, string.Empty, null, null));
                    }

                    result.Add(new ParsedLine(LineKind.FooterHint, line, string.Empty, null, null));
                    continue;
                }

                int colonIdx = line.IndexOf('：');
                bool hasKv = colonIdx > 0 && colonIdx <= 20 && colonIdx < line.Length - 1;

                if (i == 0 && !hasKv)
                {
                    result.Add(new ParsedLine(LineKind.Header, line, string.Empty, null, null));
                    result.Add(new ParsedLine(LineKind.Divider, string.Empty, string.Empty, null, null));
                    continue;
                }

                if (hasKv)
                {
                    string key = line[..colonIdx].Trim();
                    string val = line[(colonIdx + 1)..].Trim();
                    Color? dotColor = ResolveToolDotColor(key);
                    Color? valColor = ResolveSemanticValueColor(key, val, i == 0);
                    result.Add(new ParsedLine(LineKind.KeyValue, key, val, dotColor, valColor));

                    // 首行若是汇总键值对，下面自动加一条轻分割线
                    if (i == 0 && cleaned.Count >= 3 && !DividerLineRegex.IsMatch(cleaned[1]))
                    {
                        bool nextIsSummary = cleaned[1].StartsWith("Prompt Cache", StringComparison.OrdinalIgnoreCase);
                        if (!nextIsSummary)
                        {
                            result.Add(new ParsedLine(LineKind.Divider, string.Empty, string.Empty, null, null));
                        }
                    }

                    continue;
                }

                result.Add(new ParsedLine(LineKind.Plain, line, string.Empty, null, null));
            }

            // 清理末尾多余分割线
            while (result.Count > 0 && result[^1].Kind == LineKind.Divider)
            {
                result.RemoveAt(result.Count - 1);
            }

            return result;
        }

        private static Color? ResolveToolDotColor(string key)
        {
            if (key.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "AGY", StringComparison.OrdinalIgnoreCase))
            {
                return DarkPalette.ToolAntigravity;
            }

            if (key.Contains("Codex", StringComparison.OrdinalIgnoreCase))
            {
                return DarkPalette.ToolCodex;
            }

            if (key.Contains("dsh", StringComparison.OrdinalIgnoreCase) || key.Contains("Magpie", StringComparison.OrdinalIgnoreCase))
            {
                return DarkPalette.ToolDsh;
            }

            if (key.Contains("Claude", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "CLD", StringComparison.OrdinalIgnoreCase))
            {
                return DarkPalette.ToolClaudeCode;
            }

            return null;
        }

        private static Color? ResolveSemanticValueColor(string key, string value, bool isLeadRow)
        {
            if (isLeadRow)
            {
                return Color.FromArgb(0xF8, 0xFA, 0xFC);
            }

            if (key.Contains("缓存", StringComparison.Ordinal) || key.Contains("已省", StringComparison.Ordinal) || key.Contains("Prompt Cache", StringComparison.OrdinalIgnoreCase))
            {
                return Color.FromArgb(0x34, 0xD3, 0x99);
            }

            if (key.Contains("费用", StringComparison.Ordinal) || key.Contains("支出", StringComparison.Ordinal) || key.Contains("账单", StringComparison.Ordinal) || key.Contains("新输入", StringComparison.Ordinal) || value.StartsWith("$", StringComparison.Ordinal))
            {
                return Color.FromArgb(0xFB, 0xBF, 0x24);
            }

            if (key.Contains("上下文", StringComparison.Ordinal) || key.Contains("活跃度", StringComparison.Ordinal))
            {
                return Color.FromArgb(0x38, 0xBD, 0xF8);
            }

            if (key.Contains("思考", StringComparison.Ordinal) || key.Contains("输出", StringComparison.Ordinal) || key.Contains("Reasoning", StringComparison.OrdinalIgnoreCase))
            {
                return Color.FromArgb(0xC0, 0x84, 0xFC);
            }

            return null;
        }

        private static void DrawSegmentedValue(
            Graphics g,
            string key,
            string value,
            Font font,
            Color defaultColor,
            Color sepColor,
            float x,
            float y,
            float maxW,
            float h,
            StringFormat sfMeasure,
            StringFormat sfSingle)
        {
            const string sep = " · ";
            if (!value.Contains(sep, StringComparison.Ordinal))
            {
                using var vb = new SolidBrush(defaultColor);
                g.DrawString(value, font, vb, new RectangleF(x, y, maxW, h), sfSingle);
                return;
            }

            string[] parts = value.Split(sep, StringSplitOptions.None);
            float dotW = MeasureSingleLineWidth(g, "·", font, sfMeasure);
            float sideGap = Math.Max(3.5f, font.Size * 0.42f);
            float curX = x;
            float rightLimit = x + maxW;

            using var sepBrush = new SolidBrush(sepColor);
            for (int idx = 0; idx < parts.Length; idx++)
            {
                string part = parts[idx];
                Color segColor = ResolveSegmentColor(key, part, idx, defaultColor);
                float segW = MeasureSingleLineWidth(g, part, font, sfMeasure);
                using var sb = new SolidBrush(segColor);
                g.DrawString(part, font, sb, new RectangleF(curX, y, Math.Max(4f, rightLimit - curX), h), sfSingle);
                curX += segW;

                if (idx < parts.Length - 1 && curX < rightLimit - 4f)
                {
                    curX += sideGap;
                    g.DrawString("·", font, sepBrush, new RectangleF(curX, y, Math.Max(4f, rightLimit - curX), h), sfSingle);
                    curX += dotW + sideGap;
                }
            }
        }

        private static Color ResolveSegmentColor(string key, string segment, int index, Color defaultColor)
        {
            if (segment.Contains('$') || segment.Contains("估算", StringComparison.Ordinal) || segment.Contains("费用", StringComparison.Ordinal) || segment.Contains("支出", StringComparison.Ordinal))
            {
                return Color.FromArgb(0xFB, 0xBF, 0x24);
            }

            if (segment.Contains("缓存", StringComparison.Ordinal) || segment.Contains("已省", StringComparison.Ordinal))
            {
                return Color.FromArgb(0x34, 0xD3, 0x99);
            }

            if (index == 0 && (key.Contains("缓存", StringComparison.Ordinal) || key.Contains("Prompt Cache", StringComparison.OrdinalIgnoreCase)))
            {
                return Color.FromArgb(0x34, 0xD3, 0x99);
            }

            return defaultColor;
        }

        private static float MeasureSingleLineWidth(Graphics g, string text, Font font, StringFormat sf)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0f;
            }

            return g.MeasureString(text, font, 1600, sf).Width;
        }

        private static SizeF MeasureWrapped(Graphics g, string text, Font font, float maxWidth)
        {
            if (string.IsNullOrEmpty(text))
            {
                return SizeF.Empty;
            }

            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Trimming = StringTrimming.None
            };
            return g.MeasureString(text, font, new SizeF(maxWidth, 2000f), sf);
        }
    }

    // ==================== UpdateLayeredWindow 每像素透明浮窗 ====================

    private sealed class LayeredToolTipForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_HIDE = 0;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        private readonly System.Windows.Forms.Timer _fadeTimer;
        private Bitmap? _surfaceBitmap;
        private Size _lastCardSize;
        private int _lastShadowMargin;
        private Point _targetLocation;
        private float _fadeProgress = 1f;
        private int _slideOffsetPx;
        private bool _isShown;

        public bool IsShown => _isShown;

        public LayeredToolTipForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(1, 1);

            _fadeTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _fadeTimer.Tick += OnFadeTick;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }

            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = (IntPtr)HTTRANSPARENT;
                return;
            }

            base.WndProc(ref m);
        }

        public void RenderAndShow(string text, Point cursorScreen, int dpi, float maxWidthLogical, bool reposition, bool animate)
        {
            if (!IsHandleCreated)
            {
                CreateHandle();
            }

            Bitmap bmp = TooltipRenderer.RenderBitmap(text, dpi, maxWidthLogical, out Size cardSize, out int shadowMargin);
            _surfaceBitmap?.Dispose();
            _surfaceBitmap = bmp;
            _lastCardSize = cardSize;
            _lastShadowMargin = shadowMargin;
            _slideOffsetPx = Math.Max(3, DarkPalette.S(4, dpi));

            if (reposition || !_isShown)
            {
                _targetLocation = ComputeBestLocation(cursorScreen, cardSize, shadowMargin, dpi);
            }

            if (animate)
            {
                _fadeProgress = 0.12f;
                ApplyLayeredSurface(alpha: (byte)(_fadeProgress * 255f), offsetY: _slideOffsetPx);
                if (!_isShown)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    _isShown = true;
                }

                _fadeTimer.Start();
            }
            else
            {
                _fadeTimer.Stop();
                _fadeProgress = 1f;
                ApplyLayeredSurface(alpha: 255, offsetY: 0);
                if (!_isShown)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    _isShown = true;
                }
            }
        }

        public void MoveToCursor(Point cursorScreen, int dpi)
        {
            if (!_isShown || _surfaceBitmap is null || !IsHandleCreated)
            {
                return;
            }

            Point nextLoc = ComputeBestLocation(cursorScreen, _lastCardSize, _lastShadowMargin, dpi);
            if (nextLoc == _targetLocation)
            {
                return;
            }

            _targetLocation = nextLoc;
            float eased = 1f - MathF.Pow(1f - _fadeProgress, 3f);
            byte alpha = (byte)Math.Clamp((int)MathF.Round(eased * 255f), 0, 255);
            int dy = _fadeTimer.Enabled ? (int)MathF.Round((1f - eased) * _slideOffsetPx) : 0;
            ApplyLayeredSurface(alpha, dy);
        }

        public void HidePopup()
        {
            _fadeTimer.Stop();
            if (_isShown && IsHandleCreated)
            {
                ShowWindow(Handle, SW_HIDE);
            }

            _isShown = false;
        }

        private void OnFadeTick(object? sender, EventArgs e)
        {
            if (!_isShown || _surfaceBitmap is null)
            {
                _fadeTimer.Stop();
                return;
            }

            _fadeProgress = Math.Min(1f, _fadeProgress + 0.15f);
            // Ease-out cubic
            float eased = 1f - MathF.Pow(1f - _fadeProgress, 3f);
            byte alpha = (byte)Math.Clamp((int)MathF.Round(eased * 255f), 0, 255);
            int dy = (int)MathF.Round((1f - eased) * _slideOffsetPx);
            ApplyLayeredSurface(alpha, dy);

            if (_fadeProgress >= 1f)
            {
                _fadeTimer.Stop();
            }
        }

        private static Point ComputeBestLocation(Point cursor, Size cardSize, int shadowMargin, int dpi)
        {
            Rectangle work = Screen.FromPoint(cursor).WorkingArea;
            int offsetX = DarkPalette.S(14, dpi);
            int offsetY = DarkPalette.S(20, dpi);
            int edgePad = DarkPalette.S(8, dpi);

            int cardX = cursor.X + offsetX;
            int cardY = cursor.Y + offsetY;

            // 右侧越界则翻到光标左侧
            if (cardX + cardSize.Width > work.Right - edgePad)
            {
                cardX = cursor.X - cardSize.Width - DarkPalette.S(12, dpi);
            }

            // 底部越界则翻到光标上方
            if (cardY + cardSize.Height > work.Bottom - edgePad)
            {
                cardY = cursor.Y - cardSize.Height - DarkPalette.S(12, dpi);
            }

            cardX = Math.Clamp(cardX, work.Left + edgePad, Math.Max(work.Left + edgePad, work.Right - cardSize.Width - edgePad));
            cardY = Math.Clamp(cardY, work.Top + edgePad, Math.Max(work.Top + edgePad, work.Bottom - cardSize.Height - edgePad));

            return new Point(cardX - shadowMargin, cardY - shadowMargin);
        }

        private void ApplyLayeredSurface(byte alpha, int offsetY)
        {
            if (_surfaceBitmap is null || !IsHandleCreated)
            {
                return;
            }

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                hBitmap = _surfaceBitmap.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                var size = new NativeSize(_surfaceBitmap.Width, _surfaceBitmap.Height);
                var srcPt = new NativePoint(0, 0);
                var dstPt = new NativePoint(_targetLocation.X, _targetLocation.Y + offsetY);
                var blend = new BlendFunction
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = alpha,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero)
                {
                    SelectObject(memDc, oldBitmap);
                }

                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                }

                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _fadeTimer.Stop();
                _fadeTimer.Dispose();
                _surfaceBitmap?.Dispose();
                _surfaceBitmap = null;
            }

            base.Dispose(disposing);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;

            public NativePoint(int x, int y)
            {
                X = x;
                Y = y;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize
        {
            public int Cx;
            public int Cy;

            public NativeSize(int cx, int cy)
            {
                Cx = cx;
                Cy = cy;
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr hdcDst,
            ref NativePoint pptDst,
            ref NativeSize psize,
            IntPtr hdcSrc,
            ref NativePoint pptSrc,
            int crKey,
            ref BlendFunction pblend,
            int dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
