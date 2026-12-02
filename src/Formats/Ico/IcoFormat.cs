using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Ico;

/// <summary>ICO / CUR 格式描述与探测。</summary>
public sealed class IcoFormat : IImageFormat
{
    private static readonly string[] s_extensions = [".ico", ".cur"];
    /// <summary>
    /// 获取或设置 Name。
    /// </summary>
    public string Name => "ICO";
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
            return b[0] == 0 && b[1] == 0 && (b[2] == 1 || b[2] == 2) && b[3] == 0;
        }
        finally
        {
            if (s.CanSeek) s.Position = origin;
        }
    }
}
