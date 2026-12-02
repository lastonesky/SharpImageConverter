using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Tiff;

/// <summary>TIFF 解码适配器（RGB24）。</summary>
public sealed class TiffDecoderAdapter : IImageDecoder
{
    /// <summary>
    /// 执行 DecodeRgb24 操作。
    /// </summary>
    public Image<Rgb24> DecodeRgb24(string path)
    {
        using var fs = File.OpenRead(path);
        return DecodeRgb24(fs);
    }

    /// <summary>
    /// 执行 DecodeRgb24 操作。
    /// </summary>
    public Image<Rgb24> DecodeRgb24(Stream stream) => TiffCodec.DecodeRgb24(stream);
}

/// <summary>TIFF 编码适配器（RGB24）：无压缩 8-bit RGB，单页。</summary>
public sealed class TiffEncoderAdapter : IImageEncoder
{
    /// <summary>
    /// 执行 EncodeRgb24 操作。
    /// </summary>
    public void EncodeRgb24(string path, Image<Rgb24> image)
    {
        using var fs = File.Create(path);
        EncodeRgb24(fs, image);
    }

    /// <summary>
    /// 执行 EncodeRgb24 操作。
    /// </summary>
    public void EncodeRgb24(Stream stream, Image<Rgb24> image) => TiffCodec.WriteRgb24(stream, image, image.Metadata);
}
