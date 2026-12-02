using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Ico;

/// <summary>ICO/CUR 解码适配器（RGBA32）。</summary>
public sealed class IcoDecoderAdapter : IImageDecoderRgba
{
    /// <summary>
    /// 执行 DecodeRgba32 操作。
    /// </summary>
    public Image<Rgba32> DecodeRgba32(string path)
    {
        using var fs = File.OpenRead(path);
        return DecodeRgba32(fs);
    }

    /// <summary>
    /// 执行 DecodeRgba32 操作。
    /// </summary>
    public Image<Rgba32> DecodeRgba32(Stream stream) => IcoCodec.DecodeRgba32(stream);
}

/// <summary>ICO 编码适配器（RGBA32）：以嵌入 PNG 的方式写单尺寸图标。</summary>
public sealed class IcoEncoderAdapter : IImageEncoderRgba
{
    /// <summary>
    /// 执行 EncodeRgba32 操作。
    /// </summary>
    public void EncodeRgba32(string path, Image<Rgba32> image)
    {
        using var fs = File.Create(path);
        EncodeRgba32(fs, image);
    }

    /// <summary>
    /// 执行 EncodeRgba32 操作。
    /// </summary>
    public void EncodeRgba32(Stream stream, Image<Rgba32> image)
    {
        using var png = new MemoryStream();
        Png.PngWriter.WriteRgba(png, image.Width, image.Height, image.Buffer, image.Metadata);
        IcoCodec.Write(stream, [png.ToArray()]);
    }
}
