using System;
using System.Text;
using System.Text.RegularExpressions;

namespace SharpImageConverter.Metadata;

/// <summary>
/// XMP 的可查询层解析：从原始 XML 中提取最常用的 Dublin Core 字段。
/// 使用受限的正则（带超时），不构造完整 XML DOM——输入可能来自不受信任的上传文件。
/// </summary>
public static class XmpReader
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>解析 XMP XML；无法解析时返回 null（不抛异常）。</summary>
    public static XmpMetadata? Parse(ReadOnlySpan<byte> xmp)
    {
        if (xmp.Length == 0) return null;
        try
        {
            string xml = Encoding.UTF8.GetString(xmp);
            var result = new XmpMetadata
            {
                Title = ReadAlt(xml, "dc:title"),
                Description = ReadAlt(xml, "dc:description"),
                Creator = ReadSeqLi(xml, "dc:creator"),
                Rights = ReadAlt(xml, "dc:rights"),
            };
            return result;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? ReadAlt(string xml, string tag) => ReadFirst(xml, tag, "rdf:Alt");

    private static string? ReadSeqLi(string xml, string tag) => ReadFirst(xml, tag, "rdf:Seq");

    private static string? ReadFirst(string xml, string tag, string container)
    {
        string pattern = $"<{Regex.Escape(tag)}\\b[^>]*>\\s*<{Regex.Escape(container)}\\b[^>]*>\\s*<rdf:li\\b[^>]*>(?<v>[^<]*)</rdf:li>";
        var match = Regex.Match(xml, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase, RegexTimeout);
        if (!match.Success) return null;
        string value = match.Groups["v"].Value.Trim();
        return value.Length == 0 ? null : value;
    }
}
