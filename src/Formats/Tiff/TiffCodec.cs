using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using SharpImageConverter.Core;
using SharpImageConverter.Metadata;

namespace SharpImageConverter.Formats.Tiff;

/// <summary>
/// TIFF 基础读写：支持 8-bit 灰度 / RGB、Strip 组织、无压缩 / PackBits / LZW（含 Predictor=2）。
/// 多页 TIFF 只读第一页；不支持 CCITT/JPEG/ZIP 压缩、PlanarConfiguration=2、Palette 色彩。
/// </summary>
public static class TiffCodec
{
    private const ushort TagWidth = 256;
    private const ushort TagHeight = 257;
    private const ushort TagBitsPerSample = 258;
    private const ushort TagCompression = 259;
    private const ushort TagPhotometric = 262;
    private const ushort TagStripOffsets = 273;
    private const ushort TagSamplesPerPixel = 277;
    private const ushort TagRowsPerStrip = 278;
    private const ushort TagStripByteCounts = 279;
    private const ushort TagPlanarConfig = 284;
    private const ushort TagPredictor = 317;
    private const ushort TagXResolution = 282;
    private const ushort TagYResolution = 283;
    private const ushort TagResolutionUnit = 296;

    /// <summary>读取第一页 TIFF 为 RGB24 图像。</summary>
    public static Image<Rgb24> DecodeRgb24(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> head = stackalloc byte[8];
        stream.ReadExactly(head);
        bool little = head[0] == (byte)'I' && head[1] == (byte)'I';
        if ((!little && !(head[0] == (byte)'M' && head[1] == (byte)'M'))
            || ReadU16(head[2..4], little) != 42)
            throw new InvalidDataException("不是有效的 TIFF 文件");
        uint ifdOffset = ReadU32(head[4..8], little);
        if (ifdOffset == 0) throw new InvalidDataException("TIFF 没有 IFD");

        var entries = ReadIfd(stream, ifdOffset, little);
        int width = GetInt(entries, TagWidth, little, required: true);
        int height = GetInt(entries, TagHeight, little, required: true);
        if (width <= 0 || height <= 0 || width > 100000 || height > 100000)
            throw new InvalidDataException("TIFF 尺寸无效");

        int samples = GetInt(entries, TagSamplesPerPixel, little, 1);
        int bits = GetFirstInt(entries, TagBitsPerSample, little, 8);
        int compression = GetInt(entries, TagCompression, little, 1);
        int photometric = GetInt(entries, TagPhotometric, little, 1);
        int planar = GetInt(entries, TagPlanarConfig, little, 1);
        int predictor = GetInt(entries, TagPredictor, little, 1);
        if (bits != 8) throw new NotSupportedException($"TIFF 位深 {bits} 暂不支持（当前仅 8-bit）");
        if (samples is not (1 or 3)) throw new NotSupportedException($"TIFF 每像素 {samples} 个分量暂不支持");
        if (planar != 1) throw new NotSupportedException("TIFF PlanarConfiguration=2 暂不支持");
        if (photometric is not (0 or 1 or 2)) throw new NotSupportedException($"TIFF PhotometricInterpretation={photometric} 暂不支持");

        uint[] offsets = GetArrayU32(stream, entries, TagStripOffsets, little);
        uint[] counts = GetArrayU32(stream, entries, TagStripByteCounts, little);
        int rowsPerStrip = GetInt(entries, TagRowsPerStrip, little, height);
        if (offsets.Length == 0 || offsets.Length != counts.Length)
            throw new InvalidDataException("TIFF Strip 偏移/长度不匹配");

        int stride = width * samples;
        byte[] raw = new byte[checked(stride * height)];
        int row = 0;
        for (int s = 0; s < offsets.Length && row < height; s++)
        {
            stream.Position = offsets[s];
            byte[] compressed = new byte[counts[s]];
            stream.ReadExactly(compressed);
            byte[] strip = compression switch
            {
                1 => compressed,
                32773 => DecodePackBits(compressed, Math.Min(rowsPerStrip, height - row) * stride),
                5 => DecodeLzw(compressed, Math.Min(rowsPerStrip, height - row) * stride),
                _ => throw new NotSupportedException($"TIFF 压缩方式 {compression} 暂不支持"),
            };
            if (predictor == 2 && compression is 5 or 32946 or 8)
                UndoHorizontalDifferencing(strip, width, samples);
            int take = Math.Min(strip.Length, raw.Length - row * stride);
            Buffer.BlockCopy(strip, 0, raw, row * stride, take);
            row += Math.Min(rowsPerStrip, height - row);
        }

        byte[] rgb = samples == 1 ? GrayToRgb(raw, photometric == 0) : (byte[])raw.Clone();
        var metadata = new ImageMetadata();
        double xr = GetRational(stream, entries, TagXResolution, little);
        double yr = GetRational(stream, entries, TagYResolution, little);
        int unit = GetInt(entries, TagResolutionUnit, little, 0);
        if (xr > 0 && yr > 0)
        {
            double factor = unit switch { 2 => 0.0254, 3 => 0.01, _ => 1.0 };
            metadata.HorizontalDpi = unit == 0 ? 0 : xr / factor;
            metadata.VerticalDpi = unit == 0 ? 0 : yr / factor;
        }
        return new Image<Rgb24>(width, height, rgb, metadata);
    }

    /// <summary>写一个单页、无压缩、8-bit RGB 的 TIFF。</summary>
    public static void WriteRgb24(Stream stream, Image<Rgb24> image, ImageMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(image);
        WriteTiffLittle(stream, image.Width, image.Height, image.Buffer, metadata);
    }

    private static void WriteTiffLittle(Stream stream, int w, int h, byte[] rgb, ImageMetadata? metadata)
    {
        const int samples = 3;
        const int rowsPerStrip = 8;
        int strips = (h + rowsPerStrip - 1) / rowsPerStrip;
        int stripBytes = rowsPerStrip * w * samples;
        const int entryCount = 11;
        uint ifdEnd = (uint)(8 + 2 + entryCount * 12 + 4);
        uint bitsOffset = ifdEnd;
        uint stripOffsetsArray = bitsOffset + 6;
        uint stripCountsArray = stripOffsetsArray + (uint)strips * 4;
        uint stripDataOffset = stripCountsArray + (uint)strips * 4;

        Span<byte> head = stackalloc byte[8];
        head[0] = (byte)'I'; head[1] = (byte)'I';
        WriteU16(head[2..4], 42, true);
        WriteU32(head[4..8], 8, true);
        stream.Write(head);

        byte[] buf = new byte[12];
        void Entry(ushort tag, ushort type, uint count, uint value)
        {
            Array.Clear(buf);
            WriteU16(buf.AsSpan(), tag, true);
            WriteU16(buf.AsSpan(2, 2), type, true);
            WriteU32(buf.AsSpan(4, 4), count, true);
            WriteU32(buf.AsSpan(8, 4), value, true);
            stream.Write(buf);
        }
        WriteU16(buf.AsSpan(0, 2), (ushort)entryCount, true);
        stream.Write(buf, 0, 2);

        Entry(TagWidth, 3, 1, (uint)w);
        Entry(TagHeight, 3, 1, (uint)h);
        Entry(TagBitsPerSample, 3, 3, bitsOffset);
        Entry(TagCompression, 3, 1, 1);
        Entry(TagPhotometric, 3, 1, 2);
        Entry(TagStripOffsets, 4, (uint)strips, stripOffsetsArray);
        Entry(TagSamplesPerPixel, 3, 1, samples);
        Entry(TagRowsPerStrip, 3, 1, rowsPerStrip);
        Entry(TagStripByteCounts, 4, (uint)strips, stripCountsArray);
        Entry(TagPlanarConfig, 3, 1, 1);
        Entry(TagResolutionUnit, 3, 1, metadata != null ? (ushort)2 : (ushort)0);

        Span<byte> tail = stackalloc byte[4];
        WriteU32(tail, 0, true);
        stream.Write(tail);

        Span<byte> bits = stackalloc byte[6];
        WriteU16(bits, 8, true); WriteU16(bits[2..4], 8, true); WriteU16(bits[4..6], 8, true);
        stream.Write(bits);
        for (int i = 0; i < strips; i++)
            WriteU32(stream, stripDataOffset + (uint)(i * stripBytes), true);
        for (int i = 0; i < strips; i++)
            WriteU32(stream, (uint)Math.Min(stripBytes, (h - i * rowsPerStrip) * w * samples), true);

        for (int i = 0; i < strips; i++)
        {
            int rowStart = i * rowsPerStrip;
            int rows = Math.Min(rowsPerStrip, h - rowStart);
            stream.Write(rgb, rowStart * w * samples, rows * w * samples);
        }
    }

    private static Dictionary<ushort, (ushort Type, uint Count, uint Value)> ReadIfd(Stream stream, uint offset, bool little)
    {
        stream.Position = offset;
        Span<byte> countBuf = stackalloc byte[2];
        stream.ReadExactly(countBuf);
        int count = ReadU16(countBuf, little);
        var result = new Dictionary<ushort, (ushort, uint, uint)>();
        Span<byte> buf = stackalloc byte[12];
        for (int i = 0; i < count; i++)
        {
            stream.ReadExactly(buf);
            ushort tag = ReadU16(buf, little);
            ushort type = ReadU16(buf[2..4], little);
            uint n = ReadU32(buf[4..8], little);
            uint value = ReadU32(buf[8..12], little);
            result[tag] = (type, n, value);
        }
        return result;
    }

    private static int GetInt(Dictionary<ushort, (ushort Type, uint Count, uint Value)> e, ushort tag, bool little, int fallback = 0, bool required = false)
    {
        if (!e.TryGetValue(tag, out var v)) { if (required) throw new InvalidDataException($"TIFF 缺少必要标签 {tag}"); return fallback; }
        return v.Type switch
        {
            3 => ReadU16(BitConverter.GetBytes(v.Value), little),
            4 => (int)ReadU32(BitConverter.GetBytes(v.Value), little),
            _ => fallback,
        };
    }

    private static int GetFirstInt(Dictionary<ushort, (ushort Type, uint Count, uint Value)> e, ushort tag, bool little, int fallback)
        => GetInt(e, tag, little, fallback);

    private static uint[] GetArrayU32(Stream stream, Dictionary<ushort, (ushort Type, uint Count, uint Value)> e, ushort tag, bool little)
    {
        if (!e.TryGetValue(tag, out var v)) return [];
        if (v.Type == 3 && v.Count == 1) return [(uint)ReadU16(BitConverter.GetBytes(v.Value), little)];
        if (v.Type == 4 && v.Count == 1) return [v.Value];
        if (v.Type != 4 || v.Count == 0 || v.Count > 1_000_000) return [];
        uint[] arr = new uint[v.Count];
        stream.Position = v.Value;
        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < arr.Length; i++) { stream.ReadExactly(buf); arr[i] = ReadU32(buf, little); }
        return arr;
    }

    private static double GetRational(Stream stream, Dictionary<ushort, (ushort Type, uint Count, uint Value)> e, ushort tag, bool little)
    {
        if (!e.TryGetValue(tag, out var v) || v.Type != 5) return 0;
        stream.Position = v.Value;
        Span<byte> buf = stackalloc byte[8];
        stream.ReadExactly(buf);
        uint num = ReadU32(buf, little), den = ReadU32(buf[4..], little);
        return den == 0 ? 0 : (double)num / den;
    }

    private static byte[] GrayToRgb(byte[] gray, bool invert)
    {
        var rgb = GC.AllocateUninitializedArray<byte>(gray.Length * 3);
        for (int i = 0, p = 0; i < gray.Length; i++, p += 3)
        {
            byte v = invert ? (byte)(255 - gray[i]) : gray[i];
            rgb[p] = rgb[p + 1] = rgb[p + 2] = v;
        }
        return rgb;
    }

    private static void UndoHorizontalDifferencing(byte[] strip, int width, int samples)
    {
        int stride = width * samples;
        for (int y = 0; y < strip.Length / stride; y++)
        {
            int row = y * stride;
            for (int x = samples; x < stride; x++)
                strip[row + x] = unchecked((byte)(strip[row + x] + strip[row + x - samples]));
        }
    }

    private static byte[] DecodePackBits(byte[] src, int expected)
    {
        var dst = new List<byte>(expected);
        int p = 0;
        while (p < src.Length && dst.Count < expected)
        {
            sbyte n = unchecked((sbyte)src[p++]);
            if (n >= 0)
            {
                int len = n + 1;
                if (p + len > src.Length) break;
                for (int i = 0; i < len && dst.Count < expected; i++) dst.Add(src[p++]);
            }
            else if (n != -128)
            {
                int len = 1 - n;
                if (p >= src.Length) break;
                byte b = src[p++];
                for (int i = 0; i < len && dst.Count < expected; i++) dst.Add(b);
            }
        }
        return dst.ToArray();
    }

    private static byte[] DecodeLzw(byte[] src, int expected)
    {
        var dst = new List<byte>(expected);
        int bitPos = 0;
        int codeSize = 9, next = 258;
        int[] prefix = new int[4096], suffix = new int[4096], stack = new int[4096];
        for (int i = 0; i < 256; i++) suffix[i] = i;
        int oldCode = -1;
        while (bitPos + codeSize <= src.Length * 8 && dst.Count < expected)
        {
            int code = ReadBitsMsb(src, ref bitPos, codeSize);
            if (code == 256) { for (int i = 0; i < 256; i++) suffix[i] = i; codeSize = 9; next = 258; oldCode = -1; continue; }
            if (code == 257) break;
            int inCode = code;
            if (oldCode >= 0)
            {
                if (next < 4096) { prefix[next] = oldCode; suffix[next] = (byte)(code == next ? suffix[oldCode] : suffix[code]); next++; }
            }
            int sp = 0;
            int c = inCode;
            while (c >= 256 && sp < stack.Length) { stack[sp++] = suffix[c]; c = prefix[c]; }
            stack[sp++] = (byte)c;
            while (sp > 0 && dst.Count < expected) dst.Add((byte)stack[--sp]);
            oldCode = code;
            // TIFF LZW 的 Early Change：下一个码达到 (1<<codeSize)-1 时提前加位
            if (next == (1 << codeSize) - 1 && codeSize < 12) codeSize++;
        }
        return dst.ToArray();
    }

    private static int ReadBitsMsb(byte[] src, ref int bitPos, int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
        {
            int bit = (src[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
            value = (value << 1) | bit;
            bitPos++;
        }
        return value;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> b, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
    private static uint ReadU32(ReadOnlySpan<byte> b, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
    private static void WriteU16(Span<byte> b, ushort v, bool little)
    {
        if (little) BinaryPrimitives.WriteUInt16LittleEndian(b, v); else BinaryPrimitives.WriteUInt16BigEndian(b, v);
    }
    private static void WriteU32(Span<byte> b, uint v, bool little)
    {
        if (little) BinaryPrimitives.WriteUInt32LittleEndian(b, v); else BinaryPrimitives.WriteUInt32BigEndian(b, v);
    }
    private static void WriteU32(Stream s, uint v, bool little)
    {
        Span<byte> buf = stackalloc byte[4];
        WriteU32(buf, v, little);
        s.Write(buf);
    }
}
