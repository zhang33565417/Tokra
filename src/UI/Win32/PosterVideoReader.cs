using System.Runtime.InteropServices;

namespace Tokra.UI.Win32;

/// <summary>
/// Decodes the fixed-size, silent, embedded poster clips on one worker thread.
/// Each frame contains premultiplied colour on the left and a grey opacity
/// mask on the right. Only the resulting PArgb pixels go to the WinForms UI.
/// </summary>
internal sealed class PosterVideoReader : IDisposable
{
    internal const int Width = 544;
    internal const int Height = 736;
    private const int Video = -4; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private const int EndOfStream = 2;

    private readonly byte[] _packed = new byte[Width * Height * 3];
    private nint _reader;
    private bool _started;
    private readonly ReadSample _read;

    public PosterVideoReader(Stream clip)
    {
        byte[] bytes = new byte[checked((int)clip.Length)];
        clip.ReadExactly(bytes);

        Check(MFStartup(0x20070, 1)); // MF_VERSION, MFSTARTUP_NOSOCKET
        _started = true;
        try
        {
            OpenStream(bytes);
            _read = Method<ReadSample>(_reader, 9);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OpenStream(byte[] bytes)
    {
        nint memory = 0, stream = 0, format = 0;
        try
        {
            memory = SHCreateMemStream(bytes, bytes.Length);
            if (memory == 0) throw new InvalidOperationException("无法创建动效流。");
            Check(MFCreateMFByteStreamOnStream(memory, out stream));
            Check(MFCreateSourceReaderFromByteStream(stream, 0, out _reader));
            Check(MFCreateMediaType(out format));
            var setGuid = Method<SetGuid>(format, 24); // IMFAttributes::SetGUID
            // MF_MT_MAJOR_TYPE = MFMediaType_Video
            Check(setGuid(format, new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), new Guid("73646976-0000-0010-8000-00aa00389b71")));
            // MF_MT_SUBTYPE = MFVideoFormat_NV12, without a second conversion for the mask.
            Check(setGuid(format, new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"), new Guid("3231564e-0000-0010-8000-00aa00389b71")));
            Check(Method<SetMediaType>(_reader, 7)(_reader, Video, 0, format));
        }
        finally
        {
            Release(format);
            Release(stream);
            Release(memory);
        }
    }

    public void ReadFrame(int[] pixels)
    {
        ObjectDisposedException.ThrowIf(_reader == 0, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(pixels.Length, Width * Height);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            Check(_read(_reader, Video, 0, out _, out int flags, out _, out nint sample));
            if (sample != 0)
            {
                try { CopyFrame(sample, pixels); }
                finally { Release(sample); }
                return;
            }
            if ((flags & EndOfStream) != 0)
            {
                var start = new Position { Type = 20 }; // VT_I8, time = 0
                Check(Method<SetPosition>(_reader, 8)(_reader, Guid.Empty, start));
            }
        }
        throw new InvalidDataException("动效没有可用帧。");
    }

    private void CopyFrame(nint sample, int[] pixels)
    {
        Check(Method<ContiguousBuffer>(sample, 41)(sample, out nint buffer));
        try
        {
            Check(Method<LockBuffer>(buffer, 3)(buffer, out nint data, out _, out int length));
            try
            {
                if (length != _packed.Length)
                    throw new InvalidDataException("动效尺寸与战绩卡不匹配。");
                Marshal.Copy(data, _packed, 0, _packed.Length);
            }
            finally { Check(Method<UnlockBuffer>(buffer, 4)(buffer)); }
        }
        finally { Release(buffer); }

        // The clips are BT.601 limited range. The right half of the Y plane
        // directly supplies opacity. Keep even the soft fringe premultiplied.
        for (int y = 0; y < Height; y++)
        {
            int src = y * 2 * Width;
            int uv = (Height + y / 2) * 2 * Width;
            int dst = y * Width;
            for (int x = 0; x < Width; x++)
            {
                int alpha = (298 * (_packed[src + Width + x] - 16) + 128) >> 8;
                if (alpha <= 2) { pixels[dst + x] = 0; continue; }
                if (alpha >= 253) alpha = 255;
                int luma = 298 * (_packed[src + x] - 16) + 128;
                int chroma = uv + (x & ~1);
                int u = _packed[chroma] - 128;
                int v = _packed[chroma + 1] - 128;
                int red = Math.Clamp((luma + 409 * v) >> 8, 0, alpha);
                int green = Math.Clamp((luma - 100 * u - 208 * v) >> 8, 0, alpha);
                int blue = Math.Clamp((luma + 516 * u) >> 8, 0, alpha);
                pixels[dst + x] = (alpha << 24) | (red << 16) | (green << 8) | blue;
            }
        }
    }

    public void Dispose()
    {
        Release(_reader);
        _reader = 0;
        if (_started) { MFShutdown(); _started = false; }
    }

    private static void Release(nint obj) { if (obj != 0) Marshal.Release(obj); }
    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    // The few COM entries used here follow mfobjects.h and mfreadwrite.h,
    // counting IUnknown's three slots. No codec installation or temporary files.
    private static T Method<T>(nint obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Position { [FieldOffset(0)] public short Type; [FieldOffset(8)] public long Time; }
    private delegate int SetGuid(nint attributes, in Guid key, in Guid value);
    private delegate int SetMediaType(nint reader, int index, nint reserved, nint mediaType);
    private delegate int SetPosition(nint reader, in Guid format, in Position time);
    private delegate int ReadSample(nint reader, int index, int flags, out int streamIndex, out int status, out long timestamp, out nint sample);
    private delegate int ContiguousBuffer(nint sample, out nint buffer);
    private delegate int LockBuffer(nint buffer, out nint data, out int capacity, out int length);
    private delegate int UnlockBuffer(nint buffer);

    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint format);
    [DllImport("mfplat.dll")] private static extern int MFCreateMFByteStreamOnStream(nint stream, out nint byteStream);
    [DllImport("mfreadwrite.dll")] private static extern int MFCreateSourceReaderFromByteStream(nint stream, nint attributes, out nint reader);
    [DllImport("shlwapi.dll")] private static extern nint SHCreateMemStream(byte[] initial, int size);
}
