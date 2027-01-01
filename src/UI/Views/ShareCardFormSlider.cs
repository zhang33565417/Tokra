using System.Drawing.Drawing2D;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

/// <summary>A discrete, draggable preview selector. Its thumb is independent of today's usage.</summary>
internal sealed class ShareCardFormSlider : Control
{
    private ShareCharacter _selected = ShareCharacter.Super1;
    private int _hover = -1;
    private bool _dragging;
    private float _dragX;
    private float Step => Width / (float)ShareCardLevel.Count;
    private float StopX(int index) => (index + .5f) * Step;
    private int At(int x) => Math.Clamp((int)(x / Math.Max(1f, Step)), 0, ShareCardLevel.Count - 1);

    internal event Action<ShareCharacter>? Preview;
    internal event Action<ShareCharacter>? Commit;

    internal ShareCharacter Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            AccessibleDescription = ShareCardLevel.NameOf(value);
            if (IsHandleCreated && Visible) AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            Invalidate();
        }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new SliderAccessibility(this);

    private sealed class SliderAccessibility(ShareCardFormSlider slider) : ControlAccessibleObject(slider)
    {
        public override string? Value
        {
            get => ((int)slider.Selected).ToString();
            set
            {
                if (int.TryParse(value, out int index) && index >= 1 && index <= ShareCardLevel.Count)
                    slider.Commit?.Invoke((ShareCharacter)index);
            }
        }
    }

    internal ShareCardFormSlider()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.Slider;
        AccessibleName = "手动预览形态";
        AccessibleDescription = ShareCardLevel.NameOf(_selected);
        TabStop = true;
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Modifiers != Keys.None || e.Handled) return;
        int index = e.KeyCode switch
        {
            Keys.Left => Math.Max(1, (int)_selected - 1),
            Keys.Right => Math.Min(ShareCardLevel.Count, (int)_selected + 1),
            Keys.Home => 1,
            Keys.End => ShareCardLevel.Count,
            _ => 0
        };
        if (index == 0) return;
        Commit?.Invoke((ShareCharacter)index);
        e.SuppressKeyPress = true;
    }

    private void Scrub(int x)
    {
        _dragX = Math.Clamp(x, StopX(0), StopX(ShareCardLevel.Count - 1));
        _hover = At(x);
        var form = (ShareCharacter)(_hover + 1);
        // Leaving the full-width data-only view also changes the rail width.
        // Defer that layout change until release so the target stays under the cursor.
        if (_selected != ShareCharacter.None && form != _selected) Preview?.Invoke(form);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        Capture = _dragging = true;
        Scrub(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) Scrub(e.X);
        else if (_hover != At(e.X)) { _hover = At(e.X); Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_dragging) return;
        _dragging = false;
        Capture = false;
        Commit?.Invoke((ShareCharacter)(At(e.X) + 1));
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !_dragging) return;
        _dragging = false;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_dragging) { _hover = -1; Invalidate(); }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaintBackground(PaintEventArgs e) =>
        AppCanvasPanel.PaintHostBackgroundFor(this, e.Graphics, e.ClipRectangle);

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 8 || Height < 8) return;
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        float S(float amount) => DarkPalette.Sf(amount, DeviceDpi);
        bool light = DarkPalette.Current.IsLight;
        var bounds = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        using var background = new SolidBrush(DarkPalette.SubtleBg);
        using var border = new Pen(_dragging || Focused && ShowFocusCues ? DarkPalette.PillActiveBorder : DarkPalette.Border);
        DarkPalette.FillRoundedRect(g, background, bounds, S(12));
        DarkPalette.DrawRoundedRect(g, border, bounds, S(12));

        int selected = _dragging ? _hover : (int)_selected - 1;
        float lineY = Height * .31f;
        float start = StopX(0), end = StopX(ShareCardLevel.Count - 1);
        float thumb = _dragging ? _dragX : StopX(selected);
        Color accent = selected < 0 ? DarkPalette.TextMuted : ShareCardLevel.Accent((ShareCharacter)(selected + 1), light);
        using var rail = new Pen(DarkPalette.BorderHover, S(2));
        g.DrawLine(rail, start, lineY, end, lineY);
        if (thumb > start)
        {
            using var filled = new Pen(DarkPalette.Blend(accent, DarkPalette.Border, .78f), S(2.4f));
            g.DrawLine(filled, start, lineY, thumb, lineY);
        }

        float fontSize = Step < S(64) ? 10.5f : 11.5f;
        using var normal = DarkPalette.CreateUiPixelFont(fontSize, DeviceDpi);
        using var bold = DarkPalette.CreateUiPixelFont(fontSize, DeviceDpi, FontStyle.Bold);
        using var align = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        for (int i = 0; i < ShareCardLevel.Count; i++)
        {
            bool active = i == selected;
            var form = (ShareCharacter)(i + 1);
            float x = StopX(i);
            Color tone = ShareCardLevel.Accent(form, light);
            bool hot = i == _hover;
            float r = S(hot && !active ? 4f : 3f);
            using var dot = new SolidBrush(hot ? tone : x < thumb ? accent : DarkPalette.TextMuted);
            g.FillEllipse(dot, x - r, lineY - r, 2 * r, 2 * r);
            using var label = new SolidBrush(active || hot ? tone : DarkPalette.TextSecondary);
            g.DrawString(ShareCardLevel.NameOf(form), active ? bold : normal, label,
                new RectangleF(i * Step, Height * .48f, Step, Height * .44f), align);
        }
        if (selected < 0) return;
        float knob = S(_dragging ? 6.4f : 5.8f);
        using var halo = new SolidBrush(Color.FromArgb(48, accent));
        using var fill = new SolidBrush(accent);
        using var ring = new Pen(Color.White, S(1.6f));
        float glow = knob + S(3.2f);
        g.FillEllipse(halo, thumb - glow, lineY - glow, glow * 2, glow * 2);
        g.FillEllipse(fill, thumb - knob, lineY - knob, knob * 2, knob * 2);
        g.DrawEllipse(ring, thumb - knob, lineY - knob, knob * 2, knob * 2);
    }
}
