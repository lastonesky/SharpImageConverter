using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Tiff;

/// <summary>TIFF 格式描述与探测。</summary>
public sealed class TiffFormat : IImageFormat
{
    private static readonly string[] s_extensions = [".tif", ".tiff"];
    /// <summary>
    /// 获取或设置 Name。
    /// </summary>
    public string Name => "TIFF";
    /// <summary>
    /// 获取或设置 Extensions。
    /// </summary>
    public string[] Extensions => (string[])s_extensions.Clone();

    /// <summary>
    /// 指示是否 IsMatch。
    /// </summary>
    public bool IsMatch(Stream s)
    {
        long origin = s.CanSeek ? s.Position : 0;
        Span<byte> b = stackalloc byte[4];
        try
        {
            if (s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) < b.Length) return false;
            return (b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A && b[3] == 0x00)
                || (b[0] == 0x4D && b[1] == 0x4D && b[2] == 0x00 && b[3] == 0x2A);
        }
        finally
        {
            if (s.CanSeek) s.Position = origin;
        }
    }
}
