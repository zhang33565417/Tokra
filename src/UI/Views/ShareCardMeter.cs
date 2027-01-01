using System.Drawing.Drawing2D;
using Tokra.Models;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

internal sealed class ShareCardMeter : Control
{
    private ShareCardLevel _level;
    private TokenUnitMode _units;
    private bool _loaded;
    private double Percent => Math.Floor(_level.Fraction * 1000) / 10;
    private string ProgressLabel => _level.IsMax ? "满级 100%" : _level.Fraction is > 0 and < .001
        ? "本级 <0.1%" : $"本级 {Percent:0.#}%";

    internal ShareCardMeter()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = false;
        AccessibleName = "今日全部工具的变身进度";
        AccessibleRole = AccessibleRole.ProgressBar;
    }

    internal void SetProgress(ShareCardLevel level, TokenUnitMode units, bool loaded)
    {
        if (_level == level && _units == units && _loaded == loaded) return;
        _level = level;
        _units = units;
        _loaded = loaded;
        AccessibleName = loaded ? $"今日全部工具的变身进度，{level.Name}，{ProgressLabel}" : "今日全部工具的变身进度";
        AccessibleDescription = loaded ? $"今日共 {level.Tokens:N0} Token，{Hint()}" : "正在读取今日用量";
        if (IsHandleCreated && Visible) AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
        Invalidate();
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new MeterAccessibility(this);

    private sealed class MeterAccessibility(ShareCardMeter meter) : ControlAccessibleObject(meter)
    {
        public override AccessibleStates State => base.State | AccessibleStates.ReadOnly;
        public override string? Value { get => $"{meter.Percent:0.#}"; set { } }
    }

    private string Hint()
    {
        if (!_loaded) return "正在读取今日用量";
        if (_level.IsMax) return "已达今日最高等级";
        string gap = ShareCardLevel.Format(_level.Remaining, _units);
        return $"还差 {gap} Token 升至{_level.NextName}";
    }

    protected override void OnPaintBackground(PaintEventArgs e) =>
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 10 || Height < 10) return;
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;
        float S(float x) => DarkPalette.Sf(x, dpi);
        bool compact = Width < S(391);
        var accent = ShareCardLevel.Accent(_level.Form, DarkPalette.Current.IsLight);
        using var title = DarkPalette.CreateUiPixelFont(compact ? 16 : 18, dpi, FontStyle.Bold);
        using var label = DarkPalette.CreateUiPixelFont(compact ? 11 : 12, dpi);
        using var badge = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold);
        using var primary = new SolidBrush(DarkPalette.TextPrimary);
        using var secondary = new SolidBrush(DarkPalette.TextSecondary);
        using var ink = new SolidBrush(accent);
        using var near = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter
        };
        using var far = new StringFormat(near) { Alignment = StringAlignment.Far };
        using var center = new StringFormat(near) { Alignment = StringAlignment.Center };

        float mid = Height * .52f;
        float cap = S(23);
        var levelBox = new RectangleF(1, 1, S(45), cap);
        using var tagFill = new SolidBrush(Color.FromArgb(25, accent));
        using var tagBorder = new Pen(Color.FromArgb(126, accent), 1f);
        DarkPalette.FillRoundedRect(g, tagFill, levelBox, S(7));
        DarkPalette.DrawRoundedRect(g, tagBorder, levelBox, S(7));
        g.DrawString(_loaded ? $"Lv.{_level.Index + 1}" : "Lv.–", badge, ink, levelBox, center);
        float nameX = levelBox.Right + S(9);
        float nameWidth = S(compact ? 86 : 106);
        g.DrawString(_loaded ? _level.Name : "今日形态", title, primary,
            new RectangleF(nameX, 0, nameWidth, cap + 2), near);
        // An abbreviated bill can round to the next threshold before it is met.
        // Keep the exact count here, including the very last token in each band.
        string total = _loaded ? _level.Tokens.ToString("N0") : "—";
        string scope = compact ? "今日" : "今日全部工具";
        g.DrawString($"{scope}  {total} Token", label, secondary,
            new RectangleF(nameX + nameWidth, 0, Width - nameX - nameWidth, cap + 2), far);

        float h = S(6);
        var track = new RectangleF(1, mid - h / 2, Width - 2, h);
        using var trackBrush = new SolidBrush(DarkPalette.Blend(accent, DarkPalette.TrackBg, .09f));
        DarkPalette.FillRoundedRect(g, trackBrush, track, h / 2);
        if (_loaded && _level.Fraction > 0)
        {
            var active = track;
            active.Width = Math.Max(h, (float)(track.Width * _level.Fraction));
            using var gradient = new LinearGradientBrush(active, DarkPalette.Blend(accent, DarkPalette.WindowBg, .66f),
                accent, 0f);
            DarkPalette.FillRoundedRect(g, gradient, active, h / 2);
            float x = active.Right - h / 2;
            using var halo = new SolidBrush(Color.FromArgb(50, accent));
            g.FillEllipse(halo, x - h, mid - h, 2 * h, 2 * h);
            g.FillEllipse(ink, x - h / 2, mid - h / 2, h, h);
            using var dot = new SolidBrush(Color.White);
            g.FillEllipse(dot, x - h / 4, mid - h / 4, h / 2, h / 2);
        }

        float row = S(19);
        g.DrawString(Hint(), label, secondary, new RectangleF(0, Height - row, Width - S(94), row), near);
        if (_loaded) g.DrawString(ProgressLabel, badge, ink, new RectangleF(0, Height - row, Width, row), far);
    }
}
