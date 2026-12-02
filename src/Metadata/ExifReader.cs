using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace SharpImageConverter.Metadata;

/// <summary>
/// EXIF APP1 段的轻量解析：只取 <see cref="ExifMetadata"/> 中的可查询字段。
/// 原始 APP1 仍保存在 <see cref="ImageMetadata.ExifRaw"/> 中原样透传。
/// 解析失败时返回已取到的部分或 null，不抛异常（输入可能来自不受信任的上传）。
/// </summary>
public static class ExifReader
{
    private readonly record struct IfdEntry(ushort Tag, ushort Type, uint Count, uint Value);

    /// <summary>解析标准的 "Exif\0\0" + TIFF 结构的 APP1 段。</summary>
    public static ExifMetadata? Parse(ReadOnlySpan<byte> app1)
    {
        if (app1.Length < 14 || app1[0] != (byte)'E' || app1[1] != (byte)'x'
            || app1[2] != (byte)'i' || app1[3] != (byte)'f' || app1[4] != 0 || app1[5] != 0)
            return null;

        const int tiff = 6;
        bool little = app1[tiff] == (byte)'I' && app1[tiff + 1] == (byte)'I';
        if (!little && !(app1[tiff] == (byte)'M' && app1[tiff + 1] == (byte)'M')) return null;
        if (ReadU16(app1, tiff + 2, little) != 42) return null;
        uint ifd0 = ReadU32(app1, tiff + 4, little);
        if (ifd0 == 0 || tiff + ifd0 >= app1.Length) return null;

        var result = new ExifMetadata();
        uint exifIfd = 0, gpsIfd = 0;
        foreach (var e in ReadIfd(app1, tiff + (int)ifd0, little))
        {
            switch (e.Tag)
            {
                case 0x010F: result.Make = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x0110: result.Model = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x0131: result.Software = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x0132: result.DateTime = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x013B: result.Artist = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x8298: result.Copyright = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                case 0x0128: result.ResolutionUnit = (int)ReadFirstUInt(app1, tiff, e.Type, e.Value, little); break;
                case 0x8769: exifIfd = ReadFirstUInt(app1, tiff, e.Type, e.Value, little); break;
                case 0x8825: gpsIfd = ReadFirstUInt(app1, tiff, e.Type, e.Value, little); break;
            }
        }

        if (exifIfd != 0 && tiff + exifIfd < app1.Length)
        {
            foreach (var e in ReadIfd(app1, tiff + (int)exifIfd, little))
            {
                switch (e.Tag)
                {
                    case 0x9003: result.DateTimeOriginal = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                    case 0x8827: result.Iso = (int)ReadFirstUInt(app1, tiff, e.Type, e.Value, little); break;
                    case 0x829D: result.FNumber = ReadFirstRational(app1, tiff, e.Type, e.Count, e.Value, little); break;
                    case 0x829A: result.ExposureTime = ReadFirstRational(app1, tiff, e.Type, e.Count, e.Value, little); break;
                    case 0xA434: result.LensModel = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little); break;
                }
            }
        }

        if (gpsIfd != 0 && tiff + gpsIfd < app1.Length)
        {
            char latRef = 'N', lonRef = 'E';
            double lat = 0, lon = 0;
            bool hasLat = false, hasLon = false;
            foreach (var e in ReadIfd(app1, tiff + (int)gpsIfd, little))
            {
                if (e.Tag == 0x0001)
                {
                    string? r = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little);
                    if (!string.IsNullOrEmpty(r)) latRef = r[0];
                }
                else if (e.Tag == 0x0003)
                {
                    string? r = ReadAscii(app1, tiff, e.Type, e.Count, e.Value, little);
                    if (!string.IsNullOrEmpty(r)) lonRef = r[0];
                }
                else if (e.Tag == 0x0002) { lat = ReadGpsCoordinate(app1, tiff, e.Type, e.Count, e.Value, little); hasLat = true; }
                else if (e.Tag == 0x0004) { lon = ReadGpsCoordinate(app1, tiff, e.Type, e.Count, e.Value, little); hasLon = true; }
            }
            if (hasLat) result.GpsLatitude = latRef == 'S' ? -lat : lat;
            if (hasLon) result.GpsLongitude = lonRef == 'W' ? -lon : lon;
        }

        return result;
    }

    private static List<IfdEntry> ReadIfd(ReadOnlySpan<byte> data, int ifdPos, bool little)
    {
        var entries = new List<IfdEntry>();
        if (ifdPos < 0 || ifdPos + 2 > data.Length) return entries;
        int count = ReadU16(data, ifdPos, little);
        int p = ifdPos + 2;
        for (int i = 0; i < count && p + 12 <= data.Length; i++, p += 12)
        {
            entries.Add(new IfdEntry(
                ReadU16(data, p, little),
                ReadU16(data, p + 2, little),
                ReadU32(data, p + 4, little),
                ReadU32(data, p + 8, little)));
        }
        return entries;
    }

    private static string? ReadAscii(ReadOnlySpan<byte> data, int tiffBase, ushort type, uint count, uint value, bool le)
    {
        if (type != 2 || count == 0 || count > 4096) return null;
        int offset = count <= 4 ? tiffBase + 8 : tiffBase + (int)value;
        if (offset < 0 || offset + count > data.Length) return null;
        string s = Encoding.ASCII.GetString(data.Slice(offset, (int)count));
        int nul = s.IndexOf('\0');
        if (nul >= 0) s = s[..nul];
        return s.Trim();
    }

    private static uint ReadFirstUInt(ReadOnlySpan<byte> data, int tiffBase, ushort type, uint value, bool le)
    {
        if (type == 3) return le ? (ushort)value : (uint)(ushort)(value >> 16);
        if (type == 4 || type == 13) return value;
        if (type == 9 || type == 10)
        {
            int offset = tiffBase + (int)value;
            if (offset >= 0 && offset + 4 <= data.Length)
                return le ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        }
        return 0;
    }

    private static double ReadFirstRational(ReadOnlySpan<byte> data, int tiffBase, ushort type, uint count, uint value, bool le)
    {
        if (type != 5 || count == 0) return 0;
        int offset = tiffBase + (int)value;
        if (offset < 0 || offset + 8 > data.Length) return 0;
        uint num = le ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        uint den = le ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
        return den == 0 ? 0 : (double)num / den;
    }

    private static double ReadGpsCoordinate(ReadOnlySpan<byte> data, int tiffBase, ushort type, uint count, uint value, bool le)
    {
        if (type != 5 || count != 3) return 0;
        int offset = tiffBase + (int)value;
        if (offset < 0 || offset + 24 > data.Length) return 0;
        // 展开三次，避免局部函数捕获 ReadOnlySpan（ref-like 不能被闭包捕获）
        double d0 = ReadRationalDirect(data, offset, le);
        double d1 = ReadRationalDirect(data, offset + 8, le);
        double d2 = ReadRationalDirect(data, offset + 16, le);
        return d0 + d1 / 60.0 + d2 / 3600.0;
    }

    private static double ReadRationalDirect(ReadOnlySpan<byte> data, int offset, bool le)
    {
        uint num = le ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        uint den = le ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
        return den == 0 ? 0 : (double)num / den;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> s, int offset, bool le)
    {
        if (offset < 0 || offset + 2 > s.Length) return 0;
        return le ? (ushort)(s[offset] | (s[offset + 1] << 8)) : (ushort)((s[offset] << 8) | s[offset + 1]);
    }

    private static uint ReadU32(ReadOnlySpan<byte> s, int offset, bool le)
    {
        if (offset < 0 || offset + 4 > s.Length) return 0;
        return le
            ? (uint)(s[offset] | (s[offset + 1] << 8) | (s[offset + 2] << 16) | (s[offset + 3] << 24))
            : (uint)((s[offset] << 24) | (s[offset + 1] << 16) | (s[offset + 2] << 8) | s[offset + 3]);
    }
}
