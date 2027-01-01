using System.Diagnostics;
using System.Drawing.Drawing2D;
using Tokra.Models;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI.Views;

public sealed partial class ShareCardPageView
{
    private enum DisplayMode { Automatic, Preview, Cycle, Plain }

    private readonly ShareCardFormSlider _characterBar = new();
    private readonly ShareCardMeter _meter = new();
    private readonly PillActionButton _automaticButton = new() { Text = "自动变身", IsActive = true };
    private readonly PillActionButton _plainButton = new() { Text = "纯数据" };
    private readonly PillActionButton _pauseButton = new() { Text = "暂停" };
    private readonly PillActionButton _cycleButton = new() { Text = "轮播" };
    private readonly Stopwatch _characterClock = new();
    private ShareCharacter _character = ShareCharacter.Super1;
    private ShareCardAnimation? _animation;
    private DisplayMode _mode;
    private DateOnly _levelDay = DateOnly.FromDateTime(DateTime.Today);
    private ShareCardLevel _level;
    private bool _haveDailyUsage;
    private bool _paused;
    private bool _previewMoved;
    private long _cycleStart;
    private long? _burstStart;
    private bool HasCharacter => _character != ShareCharacter.None;

    private void WireCharacterControls(ThemedToolTip toolTip)
    {
        _characterBar.Preview += form =>
        {
            _previewMoved = true;
            ShowCharacter(form, DisplayMode.Preview, transform: false);
        };
        _characterBar.Commit += form =>
        {
            bool moved = _previewMoved;
            _previewMoved = false;
            SetCharacter(form);
            if (moved) StartTransformation();
        };
        _automaticButton.Click += (_, _) => RestoreAutomatic();
        _plainButton.Click += (_, _) =>
        {
            if (HasCharacter) SetCharacter(ShareCharacter.None);
            else RestoreAutomatic();
        };
        _pauseButton.Click += (_, _) => SetPaused(!_paused);
        _cycleButton.Click += (_, _) =>
        {
            bool play = _mode != DisplayMode.Cycle;
            ShowCharacter(_character, play ? DisplayMode.Cycle : DisplayMode.Preview, transform: false);
            _cycleStart = _characterClock.ElapsedMilliseconds;
            if (play) SetPaused(false);
        };
        toolTip.SetToolTip(_automaticButton, "跟随今日全部工具的 Token 消耗量自动变身（数字键 0）");
        toolTip.SetToolTip(_plainButton, "显示或隐藏人物，保留原有统计数据");
        toolTip.SetToolTip(_pauseButton, "暂停或播放角色动效（空格键）");
        toolTip.SetToolTip(_cycleButton, "每播放两轮切换形态，点击恢复自动即可回到今日等级");
        toolTip.SetToolTip(_meter, "按今日全部工具的累计用量计算，进度从当前档位起算。每天零点重置。");
    }

    internal void UpdateDailyUsage(TokenSnapshot? source)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        CheckDailyReset(today);
        if (ShareCardLevel.ReadToday(source, today) is not long tokens) return;
        var next = new ShareCardLevel(tokens);
        bool upgraded = _haveDailyUsage && (next.Index > _level.Index || next.IsMax && !_level.IsMax);
        _level = next;
        _haveDailyUsage = true;
        _meter.SetProgress(_level, _unitMode, true);
        if (_mode == DisplayMode.Automatic)
        {
            ShowCharacter(next.Form, DisplayMode.Automatic, transform: false);
            if (upgraded) StartTransformation();
        }
    }

    // Also checked on each visible animation tick, including pause, so an old
    // snapshot can never keep yesterday's level alive until the next refresh.
    internal void CheckDailyReset(DateOnly today)
    {
        if (today == _levelDay) return;
        _levelDay = today;
        _level = new ShareCardLevel(0);
        _haveDailyUsage = true;
        _meter.SetProgress(_level, _unitMode, true);
        _burstStart = null;
        if (HasCharacter) ShowCharacter(_level.Form, DisplayMode.Automatic, transform: false);
    }

    internal void SetCharacter(ShareCharacter form)
    {
        ShowCharacter(form, form == ShareCharacter.None ? DisplayMode.Plain : DisplayMode.Preview, transform: true);
    }

    private void RestoreAutomatic()
    {
        CheckDailyReset(DateOnly.FromDateTime(DateTime.Today));
        ShowCharacter(_level.Form, DisplayMode.Automatic, transform: true);
    }

    private void ShowCharacter(ShareCharacter form, DisplayMode mode, bool transform)
    {
        if (_character == form && _mode == mode) return;
        bool reflow = HasCharacter != (form != ShareCharacter.None);
        bool changed = _character != form;
        if (changed) ReleaseCharacter();
        _character = form;
        _mode = mode;
        _characterBar.Selected = form;
        _automaticButton.IsActive = mode == DisplayMode.Automatic;
        _automaticButton.Text = _automaticButton.IsActive ? "自动变身" : "恢复自动";
        _plainButton.IsActive = !HasCharacter;
        _cycleButton.IsActive = mode == DisplayMode.Cycle;
        if (reflow)
        {
            SetPaused(false);
            InvalidateAllSkinCaches();
            LayoutControls();
            Invalidate(true);
        }
        else
        {
            Invalidate(new Rectangle(0, _previewTop, Width, Math.Max(0, _stageBounds.Top - _previewTop)));
            InvalidateStage();
        }
        if (transform && changed) StartTransformation();
    }

    private void StartTransformation()
    {
        // An upgrade received while on another page is shown once on return.
        // The clock only advances when this view is playing.
        if (HasCharacter && !_captureFrozen && !_paused)
            _burstStart = _characterClock.ElapsedMilliseconds;
    }

    private void SetPaused(bool paused)
    {
        _paused = paused;
        _pauseButton.Text = paused ? "播放" : "暂停";
        _pauseButton.IsActive = paused;
        if (paused) _characterClock.Stop();
        else if (HasCharacter && ShouldRunAnimation()) _characterClock.Start();
        if (AnimationRunning) SyncAnimationState();
        _pauseButton.Invalidate();
    }

    private void OnCharacterKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Modifiers != Keys.None || !ShouldRunAnimation()) return;
        if (e.KeyCode is Keys.D0 or Keys.NumPad0) RestoreAutomatic();
        else if (e.KeyCode is >= Keys.D1 and <= Keys.D7)
            SetCharacter((ShareCharacter)(e.KeyCode - Keys.D0));
        else if (e.KeyCode is >= Keys.NumPad1 and <= Keys.NumPad7)
            SetCharacter((ShareCharacter)(e.KeyCode - Keys.NumPad0));
        else if (e.KeyCode == Keys.Space && HasCharacter) SetPaused(!_paused);
        else return;
        e.SuppressKeyPress = true;
    }

    private void AdvanceCharacter()
    {
        CheckDailyReset(DateOnly.FromDateTime(DateTime.Today));
        if (!HasCharacter || _paused || _animation is null) return;
        long now = _characterClock.ElapsedMilliseconds;
        if (_mode == DisplayMode.Cycle && now - _cycleStart >= ShareCardAnimation.LoopMs * 2)
        {
            var next = _character == ShareCharacter.Instinct ? ShareCharacter.Super1 : _character + 1;
            ShowCharacter(next, DisplayMode.Cycle, transform: true);
            return;
        }
        _animation.Advance(now);
    }

    private void ReleaseCharacter()
    {
        _animation?.Dispose();
        _animation = null;
        _characterClock.Reset();
        _cycleStart = 0;
        _burstStart = null;
    }

    private void LayoutCharacterBar(Rectangle stage, RectangleF card, int height, int dpi)
    {
        int S(float px) => DarkPalette.S(px, dpi);
        int gap = S(8);
        int actionHeight = S(32);
        int top = stage.Bottom;
        int buttonY = top + (height - actionHeight) / 2;
        int width = Math.Min(ClientSize.Width - 2 * gap, Math.Max((int)card.Width, S(735)));
        int x = (ClientSize.Width - width) / 2;
        int right = x + width;
        _automaticButton.Bounds = new Rectangle(x, buttonY, S(80), actionHeight);
        _pauseButton.Visible = _cycleButton.Visible = HasCharacter;
        if (HasCharacter)
        {
            _cycleButton.Bounds = new Rectangle(right - S(50), buttonY, S(50), actionHeight);
            _pauseButton.Bounds = new Rectangle(_cycleButton.Left - gap - S(50), buttonY, S(50), actionHeight);
            right = _pauseButton.Left - gap;
        }
        _plainButton.Bounds = new Rectangle(right - S(62), buttonY, S(62), actionHeight);
        int start = _automaticButton.Right + gap;
        _characterBar.Bounds = new Rectangle(start, top, Math.Max(1, _plainButton.Left - gap - start), height);
        _meter.Visible = HasCharacter;
        if (HasCharacter)
        {
            int room = (int)card.Top - stage.Top;
            int meterH = Math.Min(S(78), room - S(21));
            int meterW = (int)(CharacterBounds(card).Left - card.Left) - S(14);
            _meter.Bounds = new Rectangle((int)card.Left, stage.Top + (room - meterH) / 2,
                Math.Max(1, meterW), Math.Max(1, meterH));
        }
    }

    // In the 828 x 366 reference design the cropped, transparent artwork is
    // 408 x 552. Anchor it at the feet, including the glow below the soles.
    private static RectangleF CharacterBounds(RectangleF card)
    {
        float scale = Math.Min(card.Width / 828f, card.Height / 366f);
        return new RectangleF(card.Right - 344f * scale, card.Bottom - 541f * scale, 408f * scale, 552f * scale);
    }

    private void PaintCharacter(Graphics g, PointF offset = default)
    {
        if (!HasCharacter) return;
        if (_animation is null)
        {
            if (!_captureFrozen && !ShouldRunAnimation()) return;
            _animation = new ShareCardAnimation(_character, !_captureFrozen);
            if (!_paused && !_captureFrozen) _characterClock.Start();
        }

        RectangleF art = CharacterBounds(_previewRect);
        art.Offset(offset);
        if (_burstStart is long start)
        {
            float t = (_characterClock.ElapsedMilliseconds - start) / 850f;
            if (t < 1f) PaintTransformation(g, art, t);
            else _burstStart = null;
        }
        DrawCharacter(g, _animation.Frame, art, export: false);
    }

    private Bitmap? SnapshotCharacter()
    {
        if (!HasCharacter) return null;
        // A quick save just after a switch may precede the next paint.
        return _animation is null ? ShareCardAnimation.LoadStill(_character) : (Bitmap)_animation.Frame.Clone();
    }

    private static void DrawCharacter(Graphics g, Bitmap frame, RectangleF art, bool export)
    {
        var saved = g.Save();
        g.CompositingMode = CompositingMode.SourceOver;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.InterpolationMode = export ? InterpolationMode.HighQualityBicubic : InterpolationMode.Bilinear;
        g.DrawImage(frame, art, new RectangleF(0, 0, frame.Width, frame.Height), GraphicsUnit.Pixel);
        g.Restore(saved);
    }
}
