using System;
using SharpImageConverter.Core;

namespace SharpImageConverter.Metadata;

/// <summary>
/// 已知 RGB 色彩空间之间的转换（sRGB / Adobe RGB / Display P3 / ProPhoto RGB）。
/// 走线性光 → XYZ(D65) → 目标线性光路径，矩阵为各空间的 sRGB/D65 适配值。
/// </summary>
/// <remarks>
/// 这是**空间级**转换，不是任意 ICC profile 的完整色彩管理：输入 profile 为
/// <see cref="IccProfileKind.Unknown"/> 时原样返回。要与特定 ICC 文件精确匹配仍需 lcms 之类的引擎。
/// </remarks>
public static class ColorProfileConverter
{
    // 各空间 primaries → XYZ(D65)。ProPhoto 原始矩阵是 D50，乘 Bradford 适配后转到 D65。
    private static readonly double[,] SrgbToXyz =
    {
        { 0.4124564, 0.3575761, 0.1804375 },
        { 0.2126729, 0.7151522, 0.0721750 },
        { 0.0193339, 0.1191920, 0.9503041 },
    };
    private static readonly double[,] AdobeToXyz =
    {
        { 0.5767309, 0.1855540, 0.1881852 },
        { 0.2973769, 0.6273491, 0.0752741 },
        { 0.0270343, 0.0706872, 0.9911085 },
    };
    private static readonly double[,] P3ToXyz =
    {
        { 0.4865709, 0.2656677, 0.1982173 },
        { 0.2289746, 0.6917385, 0.0792869 },
        { 0.0000000, 0.0451134, 1.0439444 },
    };
    private static readonly double[,] ProPhotoToXyzD50 =
    {
        { 0.7976749, 0.1351917, 0.0313534 },
        { 0.2880402, 0.7118741, 0.0000857 },
        { 0.0000000, 0.0000000, 0.8252100 },
    };
    private static readonly double[,] BradfordD50ToD65 =
    {
        { 0.9554734, 0.0232594, -0.0983715 },
        { 0.0630370, 0.9699548, -0.0277789 },
        { -0.0059160, 0.0114440, 1.0947825 },
    };
    private static readonly double[,] ProPhotoToXyzD65 = Multiply(ProPhotoToXyzD50, BradfordD50ToD65);

    /// <summary>转换 RGB24 图像到目标色彩空间，返回新图像（原图不变）。</summary>
    public static Image<Rgb24> Convert(Image<Rgb24> image, IccProfileKind target)
    {
        ArgumentNullException.ThrowIfNull(image);
        IccProfileKind source = image.Metadata.IccProfileKind;
        if (source == target || source == IccProfileKind.Unknown || target == IccProfileKind.Unknown)
        {
            // 无源 profile 信息时不能可靠转换；返回浅拷贝，语义仍是「不修改原图」
            return new Image<Rgb24>(image.Width, image.Height, (byte[])image.Buffer.Clone(), image.Metadata.Clone());
        }
        double[,] toXyz = GetToXyz(source);
        double[,] fromXyz = Invert3(GetToXyz(target));
        byte[] dst = (byte[])image.Buffer.Clone();
        ConvertInPlace(dst, toXyz, fromXyz, source, target);
        var metadata = image.Metadata.Clone();
        metadata.IccProfileKind = target;
        metadata.IccProfile = null; // 旧 profile 与新像素不匹配，清除后由写出端按 kind 重建
        return new Image<Rgb24>(image.Width, image.Height, dst, metadata);
    }

    /// <summary>原地转换 RGB24 像素缓冲区。</summary>
    public static void ConvertInPlace(Span<byte> rgb, IccProfileKind source, IccProfileKind target)
    {
        if (source == target || source == IccProfileKind.Unknown || target == IccProfileKind.Unknown) return;
        ConvertInPlace(rgb, GetToXyz(source), Invert3(GetToXyz(target)), source, target);
    }

    private static void ConvertInPlace(Span<byte> rgb, double[,] toXyz, double[,] fromXyz, IccProfileKind source, IccProfileKind target)
    {
        for (int p = 0; p < rgb.Length; p += 3)
        {
            double r = ToLinear(rgb[p] / 255.0, source);
            double g = ToLinear(rgb[p + 1] / 255.0, source);
            double b = ToLinear(rgb[p + 2] / 255.0, source);

            double x = toXyz[0, 0] * r + toXyz[0, 1] * g + toXyz[0, 2] * b;
            double y = toXyz[1, 0] * r + toXyz[1, 1] * g + toXyz[1, 2] * b;
            double z = toXyz[2, 0] * r + toXyz[2, 1] * g + toXyz[2, 2] * b;

            double tr = fromXyz[0, 0] * x + fromXyz[0, 1] * y + fromXyz[0, 2] * z;
            double tg = fromXyz[1, 0] * x + fromXyz[1, 1] * y + fromXyz[1, 2] * z;
            double tb = fromXyz[2, 0] * x + fromXyz[2, 1] * y + fromXyz[2, 2] * z;

            rgb[p] = (byte)Math.Clamp((int)Math.Round(FromLinear(tr, target) * 255.0), 0, 255);
            rgb[p + 1] = (byte)Math.Clamp((int)Math.Round(FromLinear(tg, target) * 255.0), 0, 255);
            rgb[p + 2] = (byte)Math.Clamp((int)Math.Round(FromLinear(tb, target) * 255.0), 0, 255);
        }
    }

    private static double[,] GetToXyz(IccProfileKind kind) => kind switch
    {
        IccProfileKind.SRgb => SrgbToXyz,
        IccProfileKind.AdobeRgb => AdobeToXyz,
        IccProfileKind.DisplayP3 => P3ToXyz,
        IccProfileKind.ProPhotoRgb => ProPhotoToXyzD65,
        _ => throw new NotSupportedException($"色彩空间 {kind} 不支持转换"),
    };

    private static double ToLinear(double v, IccProfileKind kind)
    {
        return kind switch
        {
            IccProfileKind.ProPhotoRgb => Math.Pow(v, 1.8),
            IccProfileKind.AdobeRgb => Math.Pow(v, 2.2),
            _ => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4),
        };
    }

    private static double FromLinear(double v, IccProfileKind kind)
    {
        v = Math.Clamp(v, 0, 1);
        return kind switch
        {
            IccProfileKind.ProPhotoRgb => Math.Pow(v, 1.0 / 1.8),
            IccProfileKind.AdobeRgb => Math.Pow(v, 1.0 / 2.2),
            _ => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055,
        };
    }

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        var result = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int k = 0; k < 3; k++)
                    result[i, j] += a[i, k] * b[k, j];
        return result;
    }

    private static double[,] Invert3(double[,] m)
    {
        double a = m[0, 0], b = m[0, 1], c = m[0, 2];
        double d = m[1, 0], e = m[1, 1], f = m[1, 2];
        double g = m[2, 0], h = m[2, 1], i = m[2, 2];
        double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
        double det = a * A + b * B + c * C;
        if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("色彩矩阵不可逆");
        double inv = 1.0 / det;
        return new double[,]
        {
            { A * inv, -(b * i - c * h) * inv, (b * f - c * e) * inv },
            { B * inv, (a * i - c * g) * inv, -(a * f - c * d) * inv },
            { C * inv, -(a * h - b * g) * inv, (a * e - b * d) * inv },
        };
    }
}
