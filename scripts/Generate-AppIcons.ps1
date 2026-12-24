param(
    [string]$SourcePath = (Join-Path $PSScriptRoot '..\assets\icon.png'),
    [string]$OutputPngPath = (Join-Path $PSScriptRoot '..\assets\TokenStatistic.png'),
    [string]$OutputIcoPath = (Join-Path $PSScriptRoot '..\assets\TokenStatistic.ico'),
    [string]$PreviewSheetPath = ''
)

$ErrorActionPreference = 'Stop'

$resolvedSource = (Resolve-Path -LiteralPath $SourcePath).Path
$resolvedPng = [System.IO.Path]::GetFullPath($OutputPngPath)
$resolvedIco = [System.IO.Path]::GetFullPath($OutputIcoPath)

$code = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

public static class IconAssetBuilder
{
    public sealed class BuildReport
    {
        public int SourceWidth { get; set; }
        public int SourceHeight { get; set; }
        public int CropX { get; set; }
        public int CropY { get; set; }
        public int CropWidth { get; set; }
        public int CropHeight { get; set; }
        public int BackgroundClearedCount { get; set; }
        public int DefringedEdgeCount { get; set; }
        public long PngBytes { get; set; }
        public long IcoBytes { get; set; }
    }

    public static BuildReport Build(string sourcePath, string outputPngPath, string outputIcoPath, string previewSheetPath)
    {
        using (var srcBmp = new Bitmap(sourcePath))
        {
        int w = srcBmp.Width;
        int h = srcBmp.Height;

        byte[] rgba = ReadRgbaBytes(srcBmp);

        // 1. 从四边做连通域泛洪，精准清除外部纯白/近白背景以及极低 Alpha 残余噪点
        bool[] isBg = new bool[w * h];
        var queue = new Queue<int>(w * 4 + h * 4);

        Action<int, int> tryEnqueue = (x, y) =>
        {
            int idx = y * w + x;
            if (isBg[idx]) return;
            int p = idx * 4;
            byte r = rgba[p], g = rgba[p + 1], b = rgba[p + 2], a = rgba[p + 3];
            if (IsExteriorBackgroundPixel(r, g, b, a))
            {
                isBg[idx] = true;
                queue.Enqueue(idx);
            }
        };

        for (int x = 0; x < w; x++)
        {
            tryEnqueue(x, 0);
            tryEnqueue(x, h - 1);
        }
        for (int y = 0; y < h; y++)
        {
            tryEnqueue(0, y);
            tryEnqueue(w - 1, y);
        }

        int[] dx = { -1, 1, 0, 0 };
        int[] dy = { 0, 0, -1, 1 };

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            int cx = cur % w;
            int cy = cur / w;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + dx[d];
                int ny = cy + dy[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int nIdx = ny * w + nx;
                if (isBg[nIdx]) continue;
                int np = nIdx * 4;
                if (IsExteriorBackgroundPixel(rgba[np], rgba[np + 1], rgba[np + 2], rgba[np + 3]))
                {
                    isBg[nIdx] = true;
                    queue.Enqueue(nIdx);
                }
            }
        }

        int cleared = 0;
        for (int i = 0; i < isBg.Length; i++)
        {
            int p = i * 4;
            if (isBg[i] || rgba[p + 3] <= 12)
            {
                isBg[i] = true;
                rgba[p] = 0;
                rgba[p + 1] = 0;
                rgba[p + 2] = 0;
                rgba[p + 3] = 0;
                cleared++;
            }
        }

        // 2. 计算与外部背景的欧氏/切比雪夫近邻距离（只看最外圈 3px 过渡带），用于精准去白边溢色
        byte[] origRgba = (byte[])rgba.Clone();
        int defringed = 0;

        // 找出距离外部背景 1..3 像素的边界带
        byte[] distToBg = new byte[w * h];
        for (int i = 0; i < distToBg.Length; i++) distToBg[i] = 255;

        var ringQueue = new Queue<int>();
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x;
                if (isBg[idx]) continue;
                if (isBg[idx - 1] || isBg[idx + 1] || isBg[idx - w] || isBg[idx + w])
                {
                    distToBg[idx] = 1;
                    ringQueue.Enqueue(idx);
                }
            }
        }

        while (ringQueue.Count > 0)
        {
            int cur = ringQueue.Dequeue();
            byte cd = distToBg[cur];
            if (cd >= 3) continue;
            int cx = cur % w;
            int cy = cur / w;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + dx[d];
                int ny = cy + dy[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int nIdx = ny * w + nx;
                if (isBg[nIdx] || distToBg[nIdx] <= cd + 1) continue;
                distToBg[nIdx] = (byte)(cd + 1);
                ringQueue.Enqueue(nIdx);
            }
        }

        // 对最外圈 1..2px 过渡边（含半透明像素和可能混入白底的极外层抗锯齿像素）执行颜色去污染：
        // 取内侧实心边框（dist >= 3 且 A >= 250）的局部参考色，替换被白底污染的浅灰/白边色，同时保留自然平滑抗锯齿 Alpha
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x;
                byte dist = distToBg[idx];
                if (dist == 255 || dist > 2) continue;

                int p = idx * 4;
                byte r = origRgba[p];
                byte g = origRgba[p + 1];
                byte b = origRgba[p + 2];
                byte a = origRgba[p + 3];

                // 寻找局部 5x5 内侧实心像素参考色
                int sumR = 0, sumG = 0, sumB = 0, count = 0;
                for (int oy = -3; oy <= 3; oy++)
                {
                    int sy = y + oy;
                    if ((uint)sy >= (uint)h) continue;
                    int sRow = sy * w;
                    for (int ox = -3; ox <= 3; ox++)
                    {
                        int sx = x + ox;
                        if ((uint)sx >= (uint)w) continue;
                        int sIdx = sRow + sx;
                        if (isBg[sIdx] || distToBg[sIdx] < 3) continue;
                        int sp = sIdx * 4;
                        if (origRgba[sp + 3] < 250) continue;
                        sumR += origRgba[sp];
                        sumG += origRgba[sp + 1];
                        sumB += origRgba[sp + 2];
                        count++;
                    }
                }

                if (count == 0) continue;
                double refR = (double)sumR / count;
                double refG = (double)sumG / count;
                double refB = (double)sumB / count;
                double refLum = 0.299 * refR + 0.587 * refG + 0.114 * refB;
                double curLum = 0.299 * r + 0.587 * g + 0.114 * b;

                if (a < 252)
                {
                    // 半透明抗锯齿边缘：若颜色明显比内侧金属边框更亮（被白底或浅灰底污染），直接还原为内侧边框色
                    if (curLum > refLum + 4.0)
                    {
                        rgba[p] = ClampByte(refR);
                        rgba[p + 1] = ClampByte(refG);
                        rgba[p + 2] = ClampByte(refB);
                        // 若极外层第1圈像素本身极微弱，稍微收紧防灰边
                        if (dist == 1 && a < 40)
                        {
                            rgba[p + 3] = ClampByte(a * 0.75);
                        }
                        defringed++;
                    }
                }
                else if (dist == 1 && IsNearWhiteFringe(r, g, b, refLum))
                {
                    // 原始不透明白底抗锯齿情况（针对不带 alpha 的纯白底源图）：
                    // 根据当前像素在 refColor 与纯白(255) 之间的混合比例反推覆盖率 Alpha，并还原颜色
                    double denom = 255.0 - refLum;
                    if (denom > 20.0)
                    {
                        double alphaRatio = Math.Max(0.0, Math.Min(1.0, (255.0 - curLum) / denom));
                        rgba[p] = ClampByte(refR);
                        rgba[p + 1] = ClampByte(refG);
                        rgba[p + 2] = ClampByte(refB);
                        rgba[p + 3] = ClampByte(alphaRatio * 255.0);
                        defringed++;
                    }
                }
            }
        }

        // 3. 计算主体精确包围盒（排除极弱噪声，以 A >= 24 判定主体边界，并向外保留 1px 抗锯齿）
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                byte a = rgba[(row + x) * 4 + 3];
                if (a >= 24)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            throw new InvalidOperationException("未能检测到有效图标主体区域。");
        }

        // 向外多保留 1px 抗锯齿边界（在图像范围内）
        minX = Math.Max(0, minX - 1);
        minY = Math.Max(0, minY - 1);
        maxX = Math.Min(w - 1, maxX + 1);
        maxY = Math.Min(h - 1, maxY + 1);

        int cropW = maxX - minX + 1;
        int cropH = maxY - minY + 1;

        // 4. 构造居中极窄边距的正方形高精度画布（先归一化到正方形，再按不同目标尺寸使用精确面积平均降采样）
        // 512 PNG 和 256/48/32 使用极窄边距（每边约 2.5%，主体占 95%）
        // 16x16 使用更紧凑的边距（主体占 96.5%），保证小尺寸托盘清晰饱满且四角圆角完整
        byte[] png512 = RenderCenteredResampled(rgba, w, h, minX, minY, cropW, cropH, 512, 0.025);
        byte[] ico256 = RenderCenteredResampled(rgba, w, h, minX, minY, cropW, cropH, 256, 0.025);
        byte[] ico48  = RenderCenteredResampled(rgba, w, h, minX, minY, cropW, cropH, 48,  0.024);
        byte[] ico32  = RenderCenteredResampled(rgba, w, h, minX, minY, cropW, cropH, 32,  0.022);
        byte[] ico16  = RenderCenteredResampled(rgba, w, h, minX, minY, cropW, cropH, 16,  0.015);

        string pngDir = Path.GetDirectoryName(outputPngPath);
        if (!string.IsNullOrEmpty(pngDir)) Directory.CreateDirectory(pngDir);
        string icoDir = Path.GetDirectoryName(outputIcoPath);
        if (!string.IsNullOrEmpty(icoDir)) Directory.CreateDirectory(icoDir);

        using (var bmp512 = CreateBitmapFromRgba(png512, 512, 512))
        {
            bmp512.Save(outputPngPath, ImageFormat.Png);
        }

        // 组装多档分辨率 ICO：
        // 16 / 32 / 48 使用标准 32-bit BGRA BMP DIB + 1-bit AND Mask（Win32/WinForms 兼容性最佳）
        // 256 使用标准 PNG 压缩帧
        var frames = new List<Tuple<int, byte[]>>
        {
            Tuple.Create(16,  BuildIcoDibFrame(ico16, 16)),
            Tuple.Create(32,  BuildIcoDibFrame(ico32, 32)),
            Tuple.Create(48,  BuildIcoDibFrame(ico48, 48)),
            Tuple.Create(256, EncodePngBytes(ico256, 256))
        };

        byte[] icoData = PackMultiSizeIco(frames);
        File.WriteAllBytes(outputIcoPath, icoData);

        if (!string.IsNullOrWhiteSpace(previewSheetPath))
        {
            string prevDir = Path.GetDirectoryName(previewSheetPath);
            if (!string.IsNullOrEmpty(prevDir)) Directory.CreateDirectory(prevDir);
            SavePreviewSheet(previewSheetPath, png512, ico256, ico48, ico32, ico16);
        }

        return new BuildReport
        {
            SourceWidth = w,
            SourceHeight = h,
            CropX = minX,
            CropY = minY,
            CropWidth = cropW,
            CropHeight = cropH,
            BackgroundClearedCount = cleared,
            DefringedEdgeCount = defringed,
            PngBytes = new FileInfo(outputPngPath).Length,
            IcoBytes = icoData.Length
        };
        }
    }

    private static bool IsExteriorBackgroundPixel(byte r, byte g, byte b, byte a)
    {
        if (a <= 12) return true;
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        // 纯白/近白且近无色差（同时兼容不透明白底 PNG）
        return min >= 238 && (max - min) <= 14;
    }

    private static bool IsNearWhiteFringe(byte r, byte g, byte b, double refLum)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        double lum = 0.299 * r + 0.587 * g + 0.114 * b;
        return (max - min) <= 18 && lum > refLum + 24.0 && lum >= 175.0;
    }

    // 预乘 Alpha 精确面积平均（Exact Area Box-Filter），彻底杜绝缩放白边/黑边振铃
    private static byte[] RenderCenteredResampled(
        byte[] src,
        int srcW,
        int srcH,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        int targetSize,
        double marginRatio)
    {
        byte[] dst = new byte[targetSize * targetSize * 4];
        double contentSize = targetSize * (1.0 - marginRatio * 2.0);
        double maxSide = Math.Max(cropW, cropH);
        double scale = contentSize / maxSide; // dst px per src px
        double drawW = cropW * scale;
        double drawH = cropH * scale;
        double offsetX = (targetSize - drawW) * 0.5;
        double offsetY = (targetSize - drawH) * 0.5;

        for (int ty = 0; ty < targetSize; ty++)
        {
            double sy0 = (ty - offsetY) / scale + cropY;
            double sy1 = (ty + 1.0 - offsetY) / scale + cropY;
            int iy0 = Math.Max(cropY, (int)Math.Floor(sy0));
            int iy1 = Math.Min(cropY + cropH - 1, (int)Math.Ceiling(sy1) - 1);
            if (iy1 < iy0) continue;

            for (int tx = 0; tx < targetSize; tx++)
            {
                double sx0 = (tx - offsetX) / scale + cropX;
                double sx1 = (tx + 1.0 - offsetX) / scale + cropX;
                int ix0 = Math.Max(cropX, (int)Math.Floor(sx0));
                int ix1 = Math.Min(cropX + cropW - 1, (int)Math.Ceiling(sx1) - 1);
                if (ix1 < ix0) continue;

                double cellArea = (sx1 - sx0) * (sy1 - sy0);
                double sumA = 0.0;
                double sumPr = 0.0;
                double sumPg = 0.0;
                double sumPb = 0.0;

                for (int sy = iy0; sy <= iy1; sy++)
                {
                    double oy0 = Math.Max(sy0, sy);
                    double oy1 = Math.Min(sy1, sy + 1.0);
                    double wy = oy1 - oy0;
                    if (wy <= 0.0) continue;

                    int row = sy * srcW;
                    for (int sx = ix0; sx <= ix1; sx++)
                    {
                        double ox0 = Math.Max(sx0, sx);
                        double ox1 = Math.Min(sx1, sx + 1.0);
                        double wx = ox1 - ox0;
                        if (wx <= 0.0) continue;

                        double weight = wx * wy;
                        int p = (row + sx) * 4;
                        double a = src[p + 3] / 255.0;
                        if (a <= 0.0) continue;

                        double wa = weight * a;
                        sumA += wa;
                        sumPr += wa * src[p];
                        sumPg += wa * src[p + 1];
                        sumPb += wa * src[p + 2];
                    }
                }

                if (sumA <= 1e-6) continue;
                double outA = Math.Max(0.0, Math.Min(1.0, sumA / cellArea));
                int dp = (ty * targetSize + tx) * 4;
                dst[dp]     = ClampByte(sumPr / sumA);
                dst[dp + 1] = ClampByte(sumPg / sumA);
                dst[dp + 2] = ClampByte(sumPb / sumA);
                dst[dp + 3] = ClampByte(outA * 255.0);
            }
        }

        return dst;
    }

    private static byte[] EncodePngBytes(byte[] rgba, int size)
    {
        using (var bmp = CreateBitmapFromRgba(rgba, size, size))
        using (var ms = new MemoryStream())
        {
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }

    private static byte[] BuildIcoDibFrame(byte[] rgba, int size)
    {
        int xorStride = size * 4;
        int andRowBytes = ((size + 31) / 32) * 4;
        int xorSize = xorStride * size;
        int andSize = andRowBytes * size;

        using (var ms = new MemoryStream(40 + xorSize + andSize))
        using (var bw = new BinaryWriter(ms))
        {

        // BITMAPINFOHEADER (40 bytes)
        bw.Write(40);                  // biSize
        bw.Write(size);                // biWidth
        bw.Write(size * 2);            // biHeight (XOR + AND)
        bw.Write((ushort)1);           // biPlanes
        bw.Write((ushort)32);          // biBitCount
        bw.Write(0);                   // biCompression = BI_RGB
        bw.Write(xorSize + andSize);   // biSizeImage
        bw.Write(0);                   // biXPelsPerMeter
        bw.Write(0);                   // biYPelsPerMeter
        bw.Write(0);                   // biClrUsed
        bw.Write(0);                   // biClrImportant

        // XOR mask: bottom-up BGRA
        for (int y = size - 1; y >= 0; y--)
        {
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                int p = (row + x) * 4;
                byte a = rgba[p + 3];
                if (a == 0)
                {
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                }
                else
                {
                    bw.Write(rgba[p + 2]); // B
                    bw.Write(rgba[p + 1]); // G
                    bw.Write(rgba[p]);     // R
                    bw.Write(a);           // A
                }
            }
        }

        // AND mask: bottom-up 1bpp (1 = transparent, 0 = opaque)
        byte[] andRow = new byte[andRowBytes];
        for (int y = size - 1; y >= 0; y--)
        {
            Array.Clear(andRow, 0, andRowBytes);
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                byte a = rgba[(row + x) * 4 + 3];
                if (a == 0)
                {
                    andRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
            bw.Write(andRow);
        }

        bw.Flush();
        return ms.ToArray();
        }
    }

    private static byte[] PackMultiSizeIco(List<Tuple<int, byte[]>> frames)
    {
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {

        // ICONDIR
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)frames.Count);

        int offset = 6 + frames.Count * 16;
        foreach (var frame in frames)
        {
            int sz = frame.Item1;
            byte[] data = frame.Item2;
            byte dim = sz >= 256 ? (byte)0 : (byte)sz;
            bw.Write(dim);
            bw.Write(dim);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)data.Length);
            bw.Write((uint)offset);
            offset += data.Length;
        }

        foreach (var frame in frames)
        {
            bw.Write(frame.Item2);
        }

        bw.Flush();
        return ms.ToArray();
        }
    }

    private static void SavePreviewSheet(string path, byte[] png512, byte[] ico256, byte[] ico48, byte[] ico32, byte[] ico16)
    {
        int W = 1280, H = 560;
        using (var sheet = new Bitmap(W, H, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(sheet))
        {
        g.Clear(Color.FromArgb(0x12, 0x16, 0x1F));

        // 4 种背景测试区：深黑 (#0B111D)、Windows深灰任务栏 (#202020)、纯白 (#FFFFFF)、透明棋盘格
        Rectangle[] panels =
        {
            new Rectangle(20,  20, 295, 360),
            new Rectangle(335, 20, 295, 360),
            new Rectangle(650, 20, 295, 360),
            new Rectangle(965, 20, 295, 360)
        };
        Color[] bgColors =
        {
            Color.FromArgb(0x0B, 0x11, 0x1D),
            Color.FromArgb(0x20, 0x20, 0x20),
            Color.FromArgb(0xFF, 0xFF, 0xFF),
            Color.Transparent
        };

        using (var b256 = CreateBitmapFromRgba(ico256, 256, 256))
        using (var b48  = CreateBitmapFromRgba(ico48, 48, 48))
        using (var b32  = CreateBitmapFromRgba(ico32, 32, 32))
        using (var b16  = CreateBitmapFromRgba(ico16, 16, 16))
        using (var b512 = CreateBitmapFromRgba(png512, 512, 512))
        {
        for (int i = 0; i < 4; i++)
        {
            Rectangle r = panels[i];
            if (i == 3)
            {
                DrawCheckerboard(g, r, 12);
            }
            else
            {
                using (var br = new SolidBrush(bgColors[i]))
                {
                    g.FillRectangle(br, r);
                }
            }

            g.DrawImage(b256, r.X + 20, r.Y + 20, 256, 256);
            g.DrawImage(b48,  r.X + 24, r.Y + 292, 48, 48);
            g.DrawImage(b32,  r.X + 92, r.Y + 300, 32, 32);
            g.DrawImage(b16,  r.X + 144, r.Y + 308, 16, 16);

            // 放大 4 倍检查 16x16 像素级边缘（NearestNeighbor）
            var oldInterp = g.InterpolationMode;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(b16, r.X + 186, r.Y + 286, 64, 64);
            g.InterpolationMode = oldInterp;
        }

        // 底部放大展示 256 左上圆角局部（4x）在黑底与白底上的边缘
        Rectangle zoomDark = new Rectangle(20, 400, 610, 140);
        Rectangle zoomLight = new Rectangle(650, 400, 610, 140);
        using (var brD = new SolidBrush(Color.FromArgb(0x0B, 0x11, 0x1D))) g.FillRectangle(brD, zoomDark);
        using (var brL = new SolidBrush(Color.White)) g.FillRectangle(brL, zoomLight);

        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.DrawImage(b512, new Rectangle(40, 410, 120, 120), new Rectangle(0, 0, 80, 80), GraphicsUnit.Pixel);
        g.DrawImage(b32,  new Rectangle(200, 410, 120, 120), new Rectangle(0, 0, 32, 32), GraphicsUnit.Pixel);
        g.DrawImage(b16,  new Rectangle(360, 410, 120, 120), new Rectangle(0, 0, 16, 16), GraphicsUnit.Pixel);

        g.DrawImage(b512, new Rectangle(670, 410, 120, 120), new Rectangle(0, 0, 80, 80), GraphicsUnit.Pixel);
        g.DrawImage(b32,  new Rectangle(830, 410, 120, 120), new Rectangle(0, 0, 32, 32), GraphicsUnit.Pixel);
        g.DrawImage(b16,  new Rectangle(990, 410, 120, 120), new Rectangle(0, 0, 16, 16), GraphicsUnit.Pixel);

        sheet.Save(path, ImageFormat.Png);
        }
        }
    }

    private static void DrawCheckerboard(Graphics g, Rectangle rect, int cell)
    {
        using (var b1 = new SolidBrush(Color.FromArgb(0xCC, 0xCC, 0xCC)))
        using (var b2 = new SolidBrush(Color.FromArgb(0x99, 0x99, 0x99)))
        {
            for (int y = rect.Top; y < rect.Bottom; y += cell)
            {
                for (int x = rect.Left; x < rect.Right; x += cell)
                {
                    bool even = (((x - rect.Left) / cell) + ((y - rect.Top) / cell)) % 2 == 0;
                    int cw = Math.Min(cell, rect.Right - x);
                    int ch = Math.Min(cell, rect.Bottom - y);
                    g.FillRectangle(even ? b1 : b2, x, y, cw, ch);
                }
            }
        }
    }

    private static byte[] ReadRgbaBytes(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        using (var argb = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(argb))
            {
                g.DrawImage(bmp, 0, 0, w, h);
            }

            var rect = new Rectangle(0, 0, w, h);
            BitmapData data = argb.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] bgra = new byte[Math.Abs(data.Stride) * h];
                Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                byte[] rgba = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    int srcRow = y * data.Stride;
                    int dstRow = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int sp = srcRow + x * 4;
                        int dp = dstRow + x * 4;
                        rgba[dp]     = bgra[sp + 2]; // R
                        rgba[dp + 1] = bgra[sp + 1]; // G
                        rgba[dp + 2] = bgra[sp];     // B
                        rgba[dp + 3] = bgra[sp + 3]; // A
                    }
                }
                return rgba;
            }
            finally
            {
                argb.UnlockBits(data);
            }
        }
    }

    private static Bitmap CreateBitmapFromRgba(byte[] rgba, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] bgra = new byte[Math.Abs(data.Stride) * h];
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * w * 4;
                int dstRow = y * data.Stride;
                for (int x = 0; x < w; x++)
                {
                    int sp = srcRow + x * 4;
                    int dp = dstRow + x * 4;
                    bgra[dp]     = rgba[sp + 2]; // B
                    bgra[dp + 1] = rgba[sp + 1]; // G
                    bgra[dp + 2] = rgba[sp];     // R
                    bgra[dp + 3] = rgba[sp + 3]; // A
                }
            }
            Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private static byte ClampByte(double v)
    {
        if (v <= 0.0) return 0;
        if (v >= 255.0) return 255;
        return (byte)Math.Round(v);
    }
}
'@

Add-Type -TypeDefinition $code -ReferencedAssemblies @('System.Drawing')
$report = [IconAssetBuilder]::Build($resolvedSource, $resolvedPng, $resolvedIco, $PreviewSheetPath)
Write-Output ("Source: {0}x{1} | Crop: ({2},{3}) {4}x{5}" -f $report.SourceWidth, $report.SourceHeight, $report.CropX, $report.CropY, $report.CropWidth, $report.CropHeight)
Write-Output ("BgCleared: {0} px | Defringed: {1} px" -f $report.BackgroundClearedCount, $report.DefringedEdgeCount)
Write-Output ("Output PNG: {0} ({1:N1} KB)" -f $resolvedPng, ($report.PngBytes / 1024.0))
Write-Output ("Output ICO: {0} ({1:N1} KB)" -f $resolvedIco, ($report.IcoBytes / 1024.0))
