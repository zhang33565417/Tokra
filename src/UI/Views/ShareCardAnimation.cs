using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tokra.UI.Win32;

namespace Tokra.UI.Views;

internal enum ShareCharacter
{
    None, Super1, Super2, Super3, God, Blue, Daima, Instinct
}

/// <summary>
/// An on-demand three-frame queue. The decoder never draws, calls into WinForms,
/// or holds the lock while reading a sample. Only the UI thread owns the bitmap.
/// </summary>
internal sealed class ShareCardAnimation : IDisposable
{
    private const int Width = PosterVideoReader.Width;
    private const int Height = PosterVideoReader.Height;
    internal const int FrameMs = 25;
    internal const int LoopMs = 90 * FrameMs;
    private const int Capacity = 3;

    private readonly int[][] _frames = new int[Capacity][];
    private readonly ShareCharacter _character;
    private int _head;
    private int _count;
    private bool _disposed;
    private long _nextFrameMs;
    internal Bitmap Frame { get; }
    internal bool HasMotion { get; private set; }

    internal ShareCardAnimation(ShareCharacter character, bool animate)
    {
        _character = character;
        Frame = LoadStill(character);
        if (!animate) return;

        var thread = new Thread(Decode) { Name = "Tokra.Poster", IsBackground = true };
        thread.Start();
    }

    internal static Bitmap LoadStill(ShareCharacter character)
    {
        using var stream = Open(character, "png");
        using var still = Image.FromStream(stream);
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.DrawImageUnscaled(still, 0, 0);
        return bitmap;
    }

    private static Stream Open(ShareCharacter character, string extension) =>
        typeof(ShareCardAnimation).Assembly.GetManifestResourceStream($"Tokra.ShareCard.{character}.{extension}")
        ?? throw new InvalidDataException($"战绩卡缺少 {character}.{extension}");

    private void Decode()
    {
        try
        {
            lock (_frames) { if (_disposed) return; }
            using var source = Open(_character, "mp4");
            using var reader = new PosterVideoReader(source);
            // The lossless still is frame 2. Continue with frame 3 to avoid a
            // backwards jump while the Windows video decoder starts.
            int write = 0;
            bool starting = true;
            while (true)
            {
                lock (_frames)
                {
                    while (!_disposed && _count == Capacity) Monitor.Wait(_frames);
                    if (_disposed) return;
                }

                int[] buffer = _frames[write] ??= new int[Width * Height];
                if (starting)
                {
                    for (int i = 0; i < 3; i++) reader.ReadFrame(buffer);
                    starting = false;
                }
                reader.ReadFrame(buffer);
                write = (write + 1) % Capacity;
                lock (_frames) _count++;
            }
        }
        catch (Exception ex)
        {
            // Never let a background decoder error terminate the tray application.
            // Windows N without the media components can still display/export the PNG.
            Debug.WriteLine($"Poster video unavailable: {ex.Message}");
        }
    }

    internal void Advance(long elapsedMs)
    {
        // A timer wakeup can fall just before a whole millisecond boundary.
        // Accept a little jitter without discarding the next 25 ms slot.
        if (elapsedMs + 4 < _nextFrameMs) return;
        int[] pixels;
        int take;
        lock (_frames)
        {
            if (_count == 0) return;
            // Use elapsed time, not the WinForms timer tick rate. On a slow
            // paint skip stale frames, but never spend a UI tick decoding.
            long late = elapsedMs - _nextFrameMs;
            if (!HasMotion || late >= Capacity * FrameMs) _nextFrameMs = elapsedMs;
            take = Math.Min(_count, 1 + (int)((elapsedMs - _nextFrameMs) / FrameMs));
            pixels = _frames[(_head + take - 1) % Capacity];
        }

        var data = Frame.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, Frame.PixelFormat);
        try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { Frame.UnlockBits(data); }

        lock (_frames)
        {
            _head = (_head + take) % Capacity;
            _count -= take;
            Monitor.Pulse(_frames);
        }
        HasMotion = true;
        _nextFrameMs += take * FrameMs;
    }

    public void Dispose()
    {
        lock (_frames)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.Pulse(_frames);
        }
        Frame.Dispose();
    }
}

/// <summary>
/// A local clock for the visible 40 fps character. The kernel timer avoids
/// rounding WM_TIMER up to two scheduler ticks and leaves system resolution
/// alone. Only one notification can be pending while the UI is busy.
/// </summary>
internal sealed class ShareCardFrameClock : WaitHandle
{
    private readonly Control _owner;
    private readonly Action _dispatch;
    private RegisteredWaitHandle? _wait;
    private volatile bool _stopped;
    private readonly long _origin = Stopwatch.GetTimestamp();
    private long _deadline;

    private ShareCardFrameClock(SafeWaitHandle handle, Control owner, Action tick)
    {
        SafeWaitHandle = handle;
        _owner = owner;
        _dispatch = () => { if (!_stopped) tick(); };
    }

    internal static ShareCardFrameClock? TryStart(Control owner, Action tick)
    {
        const uint highResolution = 0x2, synchronizeAndModify = 0x00100002;
        var handle = CreateWaitableTimerExW(0, null, highResolution, synchronizeAndModify);
        var clock = new ShareCardFrameClock(handle, owner, tick);
        if (handle.IsInvalid || !clock.ScheduleNext())
        {
            clock.Dispose();
            return null; // Older systems retain the existing WinForms clock.
        }
        clock._wait = ThreadPool.RegisterWaitForSingleObject(clock, clock.Pulse, null, Timeout.Infinite, false);
        return clock;
    }

    internal bool ScheduleNext()
    {
        // Use one-shot waits on a fixed timeline. A recurring timer adds its
        // wakeup latency every frame and eventually skips a source frame.
        const long period = ShareCardAnimation.FrameMs * TimeSpan.TicksPerMillisecond;
        long now = Stopwatch.GetElapsedTime(_origin).Ticks;
        _deadline = Math.Max(_deadline + period, (now / period + 1) * period);
        long due = now - _deadline;
        return SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false);
    }

    private void Pulse(object? state, bool timedOut)
    {
        if (_stopped) return;
        try { _owner.BeginInvoke(_dispatch); }
        catch (InvalidOperationException) { } // Handle destroyed while posting.
    }

    protected override void Dispose(bool disposing)
    {
        _stopped = true;
        if (disposing) _wait?.Unregister(null);
        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        nint callback, nint argument, bool resume);
}
