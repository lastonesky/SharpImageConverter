using SharpImageConverter.Metadata;

namespace SharpImageConverter.Formats.Jpeg;

/// <summary>
/// 表示 JpegPixelFormat。
/// </summary>
public enum JpegPixelFormat
{
    /// <summary>
    /// 获取或设置 Gray8。
    /// </summary>
    Gray8,
    /// <summary>
    /// 获取或设置 Rgb24。
    /// </summary>
    Rgb24,
    /// <summary>
    /// 获取或设置 Rgba32。
    /// </summary>
    Rgba32,
    /// <summary>
    /// 获取或设置 YCbCr24。
    /// </summary>
    YCbCr24,
    /// <summary>
    /// 获取或设置 Cmyk32。
    /// </summary>
    Cmyk32,
    /// <summary>
    /// 获取或设置 Ycck32。
    /// </summary>
    Ycck32,
    /// <summary>
    /// 获取或设置 Unknown32。
    /// </summary>
    Unknown32
}

/// <summary>
/// 表示 JpegColorSpace。
/// </summary>
public enum JpegColorSpace
{
    /// <summary>
    /// 获取或设置 Gray。
    /// </summary>
    Gray,
    /// <summary>
    /// 获取或设置 Rgb。
    /// </summary>
    Rgb,
    /// <summary>
    /// 获取或设置 YCbCr。
    /// </summary>
    YCbCr,
    /// <summary>
    /// 获取或设置 Cmyk。
    /// </summary>
    Cmyk,
    /// <summary>
    /// 获取或设置 Ycck。
    /// </summary>
    Ycck,
    /// <summary>
    /// 获取或设置 Unknown4。
    /// </summary>
    Unknown4
}

/// <summary>
/// 表示 JpegCmykConversionMode。
/// </summary>
public enum JpegCmykConversionMode
{
    /// <summary>
    /// 获取或设置 Fast。
    /// </summary>
    Fast,
    /// <summary>
    /// 获取或设置 Accurate。
    /// </summary>
    Accurate
}

/// <summary>
/// 执行 JpegColorInfo 操作。
/// </summary>
public readonly record struct JpegColorInfo(JpegColorSpace ColorSpace, bool HasAdobeTransform, byte AdobeTransform, ReadOnlyMemory<byte>? IccProfile);

/// <summary>
/// 表示 JpegImage。
/// </summary>
public sealed class JpegImage
{
    private readonly byte[] pixelData;
    /// <summary>
    /// 获取或设置 CmykConversionMode。
    /// </summary>
    public JpegCmykConversionMode CmykConversionMode { get; init; } = JpegCmykConversionMode.Fast;

    /// <summary>
    /// 执行 JpegImage 操作。
    /// </summary>
    public JpegImage(int width, int height, byte[] rgba32)
        : this(width, height, JpegPixelFormat.Rgba32, 8, new JpegColorInfo(JpegColorSpace.Rgb, false, 0, null), rgba32)
    {
    }

    /// <summary>
    /// 执行 JpegImage 操作。
    /// </summary>
    public JpegImage(int width, int height, JpegPixelFormat pixelFormat, int bitsPerSample, JpegColorInfo colorInfo, byte[] pixelData)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitsPerSample);

        int bytesPerPixel = pixelFormat switch
        {
            JpegPixelFormat.Gray8 => 1,
            JpegPixelFormat.Rgb24 => 3,
            JpegPixelFormat.Rgba32 => 4,
            JpegPixelFormat.YCbCr24 => 3,
            JpegPixelFormat.Cmyk32 => 4,
            JpegPixelFormat.Ycck32 => 4,
            JpegPixelFormat.Unknown32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat))
        };

        int expected = checked(width * height * bytesPerPixel);
        if (pixelData.Length < expected)
        {
            throw new ArgumentException("像素数据长度不足。", nameof(pixelData));
        }

        Width = width;
        Height = height;
        PixelFormat = pixelFormat;
        BitsPerSample = bitsPerSample;
        ColorInfo = colorInfo;
        this.pixelData = pixelData;
    }

    /// <summary>
    /// 获取或设置 Width。
    /// </summary>
    public int Width { get; }
    /// <summary>
    /// 获取或设置 Height。
    /// </summary>
    public int Height { get; }
    /// <summary>
    /// 获取或设置 PixelFormat。
    /// </summary>
    public JpegPixelFormat PixelFormat { get; }
    /// <summary>
    /// 获取或设置 BitsPerSample。
    /// </summary>
    public int BitsPerSample { get; }
    /// <summary>
    /// 获取或设置 ColorInfo。
    /// </summary>
    public JpegColorInfo ColorInfo { get; }
    /// <summary>
    /// 获取或设置 Metadata。
    /// </summary>
    public ImageMetadata Metadata { get; set; } = new ImageMetadata();

    /// <summary>
    /// 获取或设置 PixelData。
    /// </summary>
    public ReadOnlySpan<byte> PixelData => pixelData;
    /// <summary>
    /// 获取或设置 Buffer。
    /// </summary>
    public byte[] Buffer => pixelData;

    /// <summary>
    /// 执行 ToRgb24 操作。
    /// </summary>
    public byte[] ToRgb24()
    {
        if (PixelFormat == JpegPixelFormat.Rgb24)
        {
            return pixelData;
        }

        int width = Width;
        int height = Height;
        int count = checked(width * height);
        byte[] dst = new byte[checked(count * 3)];
        bool useParallel = count >= 200000 && Environment.ProcessorCount > 1;
        int di = 0;

        if (PixelFormat == JpegPixelFormat.Gray8)
        {
            if (useParallel)
            {
                byte[] srcArray = pixelData;
                Parallel.For(0, height, y =>
                {
                    int srcRow = y * width;
                    int dstRow = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        byte lum = srcArray[srcRow + x];
                        int d = dstRow + x * 3;
                        dst[d] = lum;
                        dst[d + 1] = lum;
                        dst[d + 2] = lum;
                    }
                });
            }
            else
            {
                ReadOnlySpan<byte> src = pixelData.AsSpan(0, count);
                for (int i = 0; i < count; i++)
                {
                    byte lum = src[i];
                    dst[di++] = lum;
                    dst[di++] = lum;
                    dst[di++] = lum;
                }
            }
            return dst;
        }

        if (PixelFormat == JpegPixelFormat.YCbCr24)
        {
            if (useParallel)
            {
                byte[] srcArray = pixelData;
                int rowStride = width * 3;
                Parallel.For(0, height, y =>
                {
                    int si = y * rowStride;
                    int diLocal = y * rowStride;
                    for (int x = 0; x < width; x++)
                    {
                        byte yy = srcArray[si++];
                        byte cb = srcArray[si++];
                        byte cr = srcArray[si++];
                        YCbCrToRgb(yy, cb, cr, out byte r, out byte g, out byte b);
                        dst[diLocal++] = r;
                        dst[diLocal++] = g;
                        dst[diLocal++] = b;
                    }
                });
            }
            else
            {
                ReadOnlySpan<byte> src = pixelData.AsSpan(0, checked(count * 3));
                int si = 0;
                for (int i = 0; i < count; i++)
                {
                    byte y = src[si++];
                    byte cb = src[si++];
                    byte cr = src[si++];
                    YCbCrToRgb(y, cb, cr, out byte r, out byte g, out byte b);
                    dst[di++] = r;
                    dst[di++] = g;
                    dst[di++] = b;
                }
            }
            return dst;
        }

        if (PixelFormat == JpegPixelFormat.Cmyk32)
        {
            // 原写法 `HasAdobeTransform || !HasAdobeTransform` 是**恒真的重言式**，
            // 容易被误读成笔误（也可能被"顺手修正"成 HasAdobeTransform 而改变输出）。
            // 这里显式写成常量：当前策略是"CMYK/YCCK 一律按反相存储处理"。
            // 理由：有 Adobe APP14 时反相是规范行为；没有 APP14 时是否反相取决于编码器，
            // 本库沿用"一律反相"。若要改成按 HasAdobeTransform 分支，必须先用真实样本建立 golden。
            bool invert = true;
            bool accurate = CmykConversionMode == JpegCmykConversionMode.Accurate;
            if (useParallel)
            {
                byte[] srcArray = pixelData;
                int rowStride = width * 4;
                Parallel.For(0, height, y =>
                {
                    int si = y * rowStride;
                    int diLocal = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int c = srcArray[si++];
                        int m = srcArray[si++];
                        int yy = srcArray[si++];
                        int k = srcArray[si++];
                        if (invert)
                        {
                            c = 255 - c;
                            m = 255 - m;
                            yy = 255 - yy;
                            k = 255 - k;
                        }
                        ConvertCmykToRgb(c, m, yy, k, accurate, out byte r, out byte g, out byte b);
                        dst[diLocal++] = r;
                        dst[diLocal++] = g;
                        dst[diLocal++] = b;
                    }
                });
            }
            else
            {
                ReadOnlySpan<byte> src = pixelData.AsSpan(0, checked(count * 4));
                int si = 0;
                for (int i = 0; i < count; i++)
                {
                    int c = src[si++];
                    int m = src[si++];
                    int y = src[si++];
                    int k = src[si++];
                    if (invert)
                    {
                        c = 255 - c;
                        m = 255 - m;
                        y = 255 - y;
                        k = 255 - k;
                    }
                    ConvertCmykToRgb(c, m, y, k, accurate, out byte r, out byte g, out byte b);
                    dst[di++] = r;
                    dst[di++] = g;
                    dst[di++] = b;
                }
            }
            return dst;
        }

        if (PixelFormat == JpegPixelFormat.Ycck32)
        {
            // 原写法 `HasAdobeTransform || !HasAdobeTransform` 是**恒真的重言式**，
            // 容易被误读成笔误（也可能被"顺手修正"成 HasAdobeTransform 而改变输出）。
            // 这里显式写成常量：当前策略是"CMYK/YCCK 一律按反相存储处理"。
            // 理由：有 Adobe APP14 时反相是规范行为；没有 APP14 时是否反相取决于编码器，
            // 本库沿用"一律反相"。若要改成按 HasAdobeTransform 分支，必须先用真实样本建立 golden。
            bool invert = true;
            bool accurate = CmykConversionMode == JpegCmykConversionMode.Accurate;
            if (useParallel)
            {
                byte[] srcArray = pixelData;
                int rowStride = width * 4;
                Parallel.For(0, height, y =>
                {
                    int si = y * rowStride;
                    int diLocal = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int yy = srcArray[si++];
                        int cb = srcArray[si++];
                        int cr = srcArray[si++];
                        int k = srcArray[si++];
                        if (invert)
                        {
                            yy = 255 - yy;
                            cb = 255 - cb;
                            cr = 255 - cr;
                            k = 255 - k;
                        }
                        ConvertYcckToRgb(yy, cb, cr, k, accurate, out byte r, out byte g, out byte b);
                        dst[diLocal++] = r;
                        dst[diLocal++] = g;
                        dst[diLocal++] = b;
                    }
                });
            }
            else
            {
                ReadOnlySpan<byte> src = pixelData.AsSpan(0, checked(count * 4));
                int si = 0;
                for (int i = 0; i < count; i++)
                {
                    int y = src[si++];
                    int cb = src[si++];
                    int cr = src[si++];
                    int k = src[si++];
                    if (invert)
                    {
                        y = 255 - y;
                        cb = 255 - cb;
                        cr = 255 - cr;
                        k = 255 - k;
                    }
                    ConvertYcckToRgb(y, cb, cr, k, accurate, out byte r, out byte g, out byte b);
                    dst[di++] = r;
                    dst[di++] = g;
                    dst[di++] = b;
                }
            }
            return dst;
        }

        if (PixelFormat == JpegPixelFormat.Rgba32)
        {
            if (useParallel)
            {
                byte[] srcArray = pixelData;
                int rowStride = width * 4;
                Parallel.For(0, height, y =>
                {
                    int si = y * rowStride;
                    int diLocal = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        dst[diLocal++] = srcArray[si++];
                        dst[diLocal++] = srcArray[si++];
                        dst[diLocal++] = srcArray[si++];
                        si++;
                    }
                });
            }
            else
            {
                ReadOnlySpan<byte> src = pixelData.AsSpan(0, checked(count * 4));
                int si = 0;
                for (int i = 0; i < count; i++)
                {
                    dst[di++] = src[si++];
                    dst[di++] = src[si++];
                    dst[di++] = src[si++];
                    si++;
                }
            }
            return dst;
        }

        if (PixelFormat == JpegPixelFormat.Unknown32)
        {
            ReadOnlySpan<byte> src = pixelData.AsSpan(0, checked(count * 4));
            GuessUnknown32(src, count, out bool treatAsYcck, out bool invert);
            bool accurate = CmykConversionMode == JpegCmykConversionMode.Accurate;

            if (useParallel)
            {
                byte[] srcArray = pixelData;
                int rowStride = width * 4;
                Parallel.For(0, height, y =>
                {
                    int si = y * rowStride;
                    int diLocal = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int v0 = srcArray[si++];
                        int v1 = srcArray[si++];
                        int v2 = srcArray[si++];
                        int v3 = srcArray[si++];
                        if (invert)
                        {
                            v0 = 255 - v0;
                            v1 = 255 - v1;
                            v2 = 255 - v2;
                            v3 = 255 - v3;
                        }

                        if (treatAsYcck)
                        {
                            ConvertYcckToRgb(v0, v1, v2, v3, accurate, out byte r, out byte g, out byte b);
                            dst[diLocal++] = r;
                            dst[diLocal++] = g;
                            dst[diLocal++] = b;
                        }
                        else
                        {
                            ConvertCmykToRgb(v0, v1, v2, v3, accurate, out byte r, out byte g, out byte b);
                            dst[diLocal++] = r;
                            dst[diLocal++] = g;
                            dst[diLocal++] = b;
                        }
                    }
                });
            }
            else
            {
                int si = 0;
                for (int i = 0; i < count; i++)
                {
                    int v0 = src[si++];
                    int v1 = src[si++];
                    int v2 = src[si++];
                    int v3 = src[si++];
                    if (invert)
                    {
                        v0 = 255 - v0;
                        v1 = 255 - v1;
                        v2 = 255 - v2;
                        v3 = 255 - v3;
                    }

                    if (treatAsYcck)
                    {
                        ConvertYcckToRgb(v0, v1, v2, v3, accurate, out byte r, out byte g, out byte b);
                        dst[di++] = r;
                        dst[di++] = g;
                        dst[di++] = b;
                    }
                    else
                    {
                        ConvertCmykToRgb(v0, v1, v2, v3, accurate, out byte r, out byte g, out byte b);
                        dst[di++] = r;
                        dst[di++] = g;
                        dst[di++] = b;
                    }
                }
            }

            return dst;
        }

        throw new InvalidOperationException($"Unsupported pixel format: {PixelFormat}.");
    }

    private static void YCbCrToRgb(int y, int cb, int cr, out byte r, out byte g, out byte b)
    {
        int cbShift = cb - 128;
        int crShift = cr - 128;

        // 移位前加 ONE_HALF（1 << 15）四舍五入，与 libjpeg jdcolor.c 一致，消除普遍的 ±1 色差。
        int rr = y + ((91881 * crShift + 32768) >> 16);
        int gg = y - ((22554 * cbShift + 46802 * crShift + 32768) >> 16);
        int bb = y + ((116130 * cbShift + 32768) >> 16);

        r = ClampToByte(rr);
        g = ClampToByte(gg);
        b = ClampToByte(bb);
    }

    private static void YCbCrToRgbAccurate(int y, int cb, int cr, out byte r, out byte g, out byte b)
    {
        float yv = y;
        float cbv = cb - 128f;
        float crv = cr - 128f;
        int rr = (int)MathF.Round(yv + (1.402f * crv));
        int gg = (int)MathF.Round(yv - (0.344136f * cbv) - (0.714136f * crv));
        int bb = (int)MathF.Round(yv + (1.772f * cbv));
        r = ClampToByte(rr);
        g = ClampToByte(gg);
        b = ClampToByte(bb);
    }

    private static void ConvertCmykToRgb(int c, int m, int y, int k, bool accurate, out byte r, out byte g, out byte b)
    {
        if (!accurate)
        {
            int invK = 255 - k;
            int rr = ((255 - c) * invK + 127) / 255;
            int gg = ((255 - m) * invK + 127) / 255;
            int bb = ((255 - y) * invK + 127) / 255;
            r = (byte)rr;
            g = (byte)gg;
            b = (byte)bb;
            return;
        }

        float cf = c / 255f;
        float mf = m / 255f;
        float yf = y / 255f;
        float kf = k / 255f;
        float rf = (1f - cf) * (1f - kf);
        float gf = (1f - mf) * (1f - kf);
        float bf = (1f - yf) * (1f - kf);
        r = ClampToByte((int)MathF.Round(rf * 255f));
        g = ClampToByte((int)MathF.Round(gf * 255f));
        b = ClampToByte((int)MathF.Round(bf * 255f));
    }

    private static void ConvertYcckToRgb(int y, int cb, int cr, int k, bool accurate, out byte r, out byte g, out byte b)
    {
        if (accurate)
        {
            YCbCrToRgbAccurate(y, cb, cr, out byte r0, out byte g0, out byte b0);
            float kf = 1f - (k / 255f);
            r = ClampToByte((int)MathF.Round(r0 * kf));
            g = ClampToByte((int)MathF.Round(g0 * kf));
            b = ClampToByte((int)MathF.Round(b0 * kf));
            return;
        }

        YCbCrToRgb(y, cb, cr, out byte r1, out byte g1, out byte b1);
        int invK = 255 - k;
        int rr = (r1 * invK + 127) / 255;
        int gg = (g1 * invK + 127) / 255;
        int bb = (b1 * invK + 127) / 255;
        r = (byte)rr;
        g = (byte)gg;
        b = (byte)bb;
    }

    private static byte ClampToByte(int v)
    {
        if ((uint)v <= 255u)
        {
            return (byte)v;
        }

        return v < 0 ? (byte)0 : (byte)255;
    }

    private static void GuessUnknown32(ReadOnlySpan<byte> src, int pixelCount, out bool treatAsYcck, out bool invert)
    {
        int samples = pixelCount;
        if (samples > 4096) samples = 4096;
        if (samples <= 0)
        {
            treatAsYcck = false;
            invert = false;
            return;
        }

        int step = pixelCount / samples;
        if (step <= 0) step = 1;

        long s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        int taken = 0;
        for (int i = 0; i < pixelCount && taken < samples; i += step)
        {
            int o = i * 4;
            s0 += src[o + 0];
            s1 += src[o + 1];
            s2 += src[o + 2];
            s3 += src[o + 3];
            taken++;
        }

        int m0 = (int)((s0 + (taken / 2)) / taken);
        int m1 = (int)((s1 + (taken / 2)) / taken);
        int m2 = (int)((s2 + (taken / 2)) / taken);
        int m3 = (int)((s3 + (taken / 2)) / taken);

        long d1 = 0, d2 = 0;
        int taken2 = 0;
        for (int i = 0; i < pixelCount && taken2 < samples; i += step)
        {
            int o = i * 4;
            d1 += Math.Abs(src[o + 1] - m1);
            d2 += Math.Abs(src[o + 2] - m2);
            taken2++;
        }

        int mad1 = (int)((d1 + (taken2 / 2)) / taken2);
        int mad2 = (int)((d2 + (taken2 / 2)) / taken2);

        bool cbCrCentered =
            Math.Abs(m1 - 128) <= 20 &&
            Math.Abs(m2 - 128) <= 20 &&
            mad1 <= 55 &&
            mad2 <= 55;

        treatAsYcck = cbCrCentered;

        if (treatAsYcck)
        {
            invert = m0 < 96;
        }
        else
        {
            invert = ((m0 + m1 + m2) / 3) > 160 && m3 > 160;
        }
    }
}
