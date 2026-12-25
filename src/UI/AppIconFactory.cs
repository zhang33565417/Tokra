#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Theme;

namespace Tokra.UI;

public static class AppIconFactory
{
    private const string EmbeddedResourceName = "Tokra.AppIcon";
    private const string EmbeddedLogoPngName = "Tokra.AppLogoPng";

    private static readonly object LogoSync = new();
    private static bool _logoLoaded;
    private static Bitmap? _cachedLogoPng;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateAppIcon()
    {
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using Stream? stream = asm.GetManifestResourceStream(EmbeddedResourceName);
            if (stream is not null)
            {
                return new Icon(stream);
            }
        }
        catch
        {
            // 若未嵌入图标则降级为内存动态生成多分辨率 ICO
        }

        byte[] icoBytes = BuildMultiSizeIcoBytes(16, 32, 48);
        using var ms = new MemoryStream(icoBytes);
        return new Icon(ms);
    }

    public static Icon CreateTrayIcon()
    {
        Size smallSize = SystemInformation.SmallIconSize;
        int targetSize = Math.Clamp(Math.Max(smallSize.Width, smallSize.Height), 16, 64);

        // 16 / 32 / 48 直接命中多分辨率 ICO 内置 DIB 帧，避免额外缩放
        if (targetSize is 16 or 32 or 48)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using Stream? stream = asm.GetManifestResourceStream(EmbeddedResourceName);
                if (stream is not null)
                {
                    return new Icon(stream, targetSize, targetSize);
                }
            }
            catch
            {
                // 降级从高清透明 PNG 精准缩放生成
            }
        }

        // 非整档 DPI（如 125% -> 20px、150% -> 24px）优先从 512px 透明 PNG 精确缩放生成 HICON，保证托盘边缘干净锐利
        try
        {
            using Bitmap bmp = CreateLogoBitmap(targetSize);
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var tempIcon = Icon.FromHandle(hIcon);
                return (Icon)tempIcon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            return CreateAppIcon();
        }
    }

    public static bool TryPaintAppLogo(Graphics g, RectangleF rect)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return false;
        }

        lock (LogoSync)
        {
            Bitmap? logo = GetOrLoadEmbeddedLogoPngLocked();
            if (logo is null)
            {
                return false;
            }

            GraphicsState state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;

                using var attrs = new ImageAttributes();
                attrs.SetWrapMode(WrapMode.TileFlipXY);
                PointF[] destPoints =
                [
                    new PointF(rect.Left, rect.Top),
                    new PointF(rect.Right, rect.Top),
                    new PointF(rect.Left, rect.Bottom)
                ];
                g.DrawImage(
                    logo,
                    destPoints,
                    new RectangleF(0f, 0f, logo.Width, logo.Height),
                    GraphicsUnit.Pixel,
                    attrs);
                return true;
            }
            finally
            {
                g.Restore(state);
            }
        }
    }

    public static Bitmap CreateLogoBitmap(int pixelSize)
    {
        int size = Math.Clamp(pixelSize, 16, 512);
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        DarkPalette.ConfigureHighQuality(g);

        if (TryPaintAppLogo(g, new RectangleF(0f, 0f, size, size)))
        {
            return bmp;
        }

        float s = size;
        float margin = Math.Max(1f, s * 0.055f);
        var tileRect = new RectangleF(margin, margin, s - margin * 2f, s - margin * 2f);
        float radius = s * 0.24f;

        // 1. 深海暗蓝灰圆角底砖
        using (var bgBrush = new LinearGradientBrush(
                   tileRect,
                   Color.FromArgb(0x16, 0x20, 0x33),
                   Color.FromArgb(0x0B, 0x11, 0x1D),
                   45f))
        {
            DarkPalette.FillRoundedRect(g, bgBrush, tileRect, radius);
        }

        // 2. 左上微弱蓝青环境辉光
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(s * 0.08f, s * 0.04f, s * 0.84f, s * 0.72f);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(46, 0x5B, 0x8C, 0xFF),
                SurroundColors = [Color.Transparent]
            };
            using var tilePath = DarkPalette.CreateRoundedRect(tileRect, radius);
            g.SetClip(tilePath);
            g.FillPath(pgb, glowPath);
            g.ResetClip();
        }

        // 3. 外框细腻高光描边
        float borderW = Math.Max(1f, s * 0.032f);
        var borderRect = new RectangleF(
            tileRect.X + borderW * 0.5f,
            tileRect.Y + borderW * 0.5f,
            tileRect.Width - borderW,
            tileRect.Height - borderW);
        using (var borderBrush = new LinearGradientBrush(
                   borderRect,
                   Color.FromArgb(145, 0x60, 0xA5, 0xFA),
                   Color.FromArgb(85, 0x28, 0x34, 0x46),
                   45f))
        using (var borderPen = new Pen(borderBrush, borderW))
        {
            DarkPalette.DrawRoundedRect(g, borderPen, borderRect, Math.Max(2f, radius - borderW * 0.5f));
        }

        // 4. 三色开放式环形 Token 仪表弧
        float stroke = size <= 20 ? Math.Max(2.2f, s * 0.145f) : Math.Max(2.4f, s * 0.115f);
        float arcInset = margin + s * 0.19f;
        var arcRect = new RectangleF(arcInset, arcInset, s - arcInset * 2f, s - arcInset * 2f);

        using (var trackPen = new Pen(Color.FromArgb(140, 0x1E, 0x29, 0x3B), stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        })
        {
            g.DrawArc(trackPen, arcRect, 135f, 270f);
        }

        // 三工具分色弧段（留小间隔增强现代工业辨识度）
        DrawArcSegment(g, arcRect, stroke, DarkPalette.ToolAntigravity, 138f, 114f);
        DrawArcSegment(g, arcRect, stroke, DarkPalette.ToolCodex, 264f, 84f);
        DrawArcSegment(g, arcRect, stroke, DarkPalette.ToolDsh, 360f, 44f);

        // 5. 中心发光菱形 Token 火花
        float cx = s * 0.5f;
        float cy = s * 0.51f;
        float sparkR = size <= 20 ? s * 0.17f : s * 0.155f;

        using (var haloPath = new GraphicsPath())
        {
            float hr = sparkR * 2.1f;
            haloPath.AddEllipse(cx - hr, cy - hr, hr * 2f, hr * 2f);
            using var haloBrush = new PathGradientBrush(haloPath)
            {
                CenterColor = Color.FromArgb(95, 0x38, 0xBD, 0xF8),
                SurroundColors = [Color.Transparent]
            };
            g.FillPath(haloBrush, haloPath);
        }

        PointF[] diamond =
        [
            new PointF(cx, cy - sparkR),
            new PointF(cx + sparkR * 0.82f, cy),
            new PointF(cx, cy + sparkR),
            new PointF(cx - sparkR * 0.82f, cy)
        ];

        using (var sparkBrush = new LinearGradientBrush(
                   new RectangleF(cx - sparkR, cy - sparkR, sparkR * 2f, sparkR * 2f),
                   Color.FromArgb(0xF0, 0xF9, 0xFF),
                   Color.FromArgb(0x38, 0xBD, 0xF8),
                   90f))
        {
            g.FillPolygon(sparkBrush, diamond);
        }

        return bmp;
    }

    public static byte[] BuildMultiSizeIcoBytes(params int[] sizes)
    {
        int[] targetSizes = sizes.Length > 0 ? sizes : [16, 32, 48, 256];
        var pngFrames = new List<(int Size, byte[] Data)>(targetSizes.Length);

        foreach (int sz in targetSizes)
        {
            using Bitmap bmp = CreateLogoBitmap(sz);
            using var pngMs = new MemoryStream();
            bmp.Save(pngMs, ImageFormat.Png);
            pngFrames.Add((sz, pngMs.ToArray()));
        }

        using var icoMs = new MemoryStream();
        using var writer = new BinaryWriter(icoMs);

        // ICONDIR (6 bytes)
        writer.Write((ushort)0); // reserved
        writer.Write((ushort)1); // type = icon
        writer.Write((ushort)pngFrames.Count);

        int dataOffset = 6 + pngFrames.Count * 16;

        // ICONDIRENTRY (16 bytes each)
        foreach (var frame in pngFrames)
        {
            byte dim = frame.Size >= 256 ? (byte)0 : (byte)frame.Size;
            writer.Write(dim); // width
            writer.Write(dim); // height
            writer.Write((byte)0); // color count
            writer.Write((byte)0); // reserved
            writer.Write((ushort)1); // planes
            writer.Write((ushort)32); // bit count
            writer.Write((uint)frame.Data.Length); // bytes in res
            writer.Write((uint)dataOffset); // image offset
            dataOffset += frame.Data.Length;
        }

        foreach (var frame in pngFrames)
        {
            writer.Write(frame.Data);
        }

        writer.Flush();
        return icoMs.ToArray();
    }

    public static void SaveMultiSizeIco(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] data = BuildMultiSizeIcoBytes(16, 32, 48, 256);
        File.WriteAllBytes(filePath, data);
    }

    private static Bitmap? GetOrLoadEmbeddedLogoPngLocked()
    {
        if (_logoLoaded)
        {
            return _cachedLogoPng;
        }

        _logoLoaded = true;
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using Stream? stream = asm.GetManifestResourceStream(EmbeddedLogoPngName);
            if (stream is not null)
            {
                using var decoded = new Bitmap(stream);
                // 预缩放至 128px 缓存，降低常驻非托管位图占用同时对 28-56px 顶栏图标保持 2x+ 超采样清晰度
                int targetDim = Math.Min(128, Math.Max(decoded.Width, decoded.Height));
                int w = Math.Max(1, (int)Math.Round(decoded.Width * (targetDim / (double)Math.Max(1, Math.Max(decoded.Width, decoded.Height)))));
                int h = Math.Max(1, (int)Math.Round(decoded.Height * (targetDim / (double)Math.Max(1, Math.Max(decoded.Width, decoded.Height)))));
                _cachedLogoPng = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using var g = Graphics.FromImage(_cachedLogoPng);
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(decoded, 0, 0, w, h);
            }
        }
        catch
        {
            _cachedLogoPng = null;
        }

        return _cachedLogoPng;
    }

    private static void DrawArcSegment(
        Graphics g,
        RectangleF arcRect,
        float strokeWidth,
        Color color,
        float startAngle,
        float sweepAngle)
    {
        using var pen = new Pen(color, strokeWidth)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(pen, arcRect, startAngle, sweepAngle);
    }
}
