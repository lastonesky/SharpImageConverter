using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Ico;

/// <summary>
/// ICO / CUR 容器读写。图像数据优先使用嵌入的 PNG（Vista+ 标准），
/// 也支持传统 DIB（用 <see cref="Bmp.BmpReader"/> 解码位图部分，忽略 AND mask）。
/// </summary>
public static class IcoCodec
{
    /// <summary>读取 ICO/CUR 中最大的一幅图，解码为 RGBA32。</summary>
    public static Image<Rgba32> DecodeRgba32(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long start = stream.Position;
        Span<byte> header = stackalloc byte[6];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
            throw new InvalidDataException("ICO 文件头截断");
        if (BinaryPrimitives.ReadUInt16LittleEndian(header) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) is not (1 or 2))
            throw new InvalidDataException("不是有效的 ICO/CUR 文件头");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        if (count == 0) throw new InvalidDataException("ICO 中没有图像目录项");

        Span<byte> entryBuf = stackalloc byte[16];
        int bestIndex = -1, bestArea = -1;
        for (int i = 0; i < count; i++)
        {
            stream.Position = start + 6 + i * 16;
            if (stream.ReadAtLeast(entryBuf, entryBuf.Length, throwOnEndOfStream: false) < entryBuf.Length)
                throw new InvalidDataException("ICO 目录项截断");
            int w = entryBuf[0] == 0 ? 256 : entryBuf[0];
            int h = entryBuf[1] == 0 ? 256 : entryBuf[1];
            int area = w * h;
            if (area > bestArea) { bestArea = area; bestIndex = i; }
        }

        stream.Position = start + 6 + bestIndex * 16;
        stream.ReadExactly(entryBuf);
        int size = BinaryPrimitives.ReadInt32LittleEndian(entryBuf[8..12]);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(entryBuf[12..16]);
        if (size <= 0 || offset < 0) throw new InvalidDataException("ICO 目录项的图像数据范围无效");
        stream.Position = start + offset;
        byte[] payload = new byte[size];
        stream.ReadExactly(payload);

        if (payload.Length >= 8 && payload.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            var dec = new Png.PngDecoder();
            byte[] rgba = dec.DecodeToRGBA(new MemoryStream(payload, writable: false));
            return new Image<Rgba32>(dec.Width, dec.Height, rgba, dec.Metadata);
        }

        // 传统 DIB：BITMAPINFOHEADER 在前，高度字段包含 XOR+AND 两部分的 2 倍
        using var dib = new MemoryStream(payload, writable: false);
        Span<byte> dibHead = stackalloc byte[40];
        if (dib.ReadAtLeast(dibHead, dibHead.Length, throwOnEndOfStream: false) < dibHead.Length)
            throw new InvalidDataException("ICO 内的 DIB 头截断");
        int dibH = BinaryPrimitives.ReadInt32LittleEndian(dibHead[8..12]) / 2;
        if (dibH <= 0) throw new InvalidDataException("ICO 内的 DIB 高度无效");
        // 还原成 BmpReader 能识别的 BITMAPFILEHEADER + DIB，且把高度改回 XOR 部分的高度
        using var bmp = new MemoryStream();
        Span<byte> fileHeader = stackalloc byte[14];
        fileHeader[0] = (byte)'B'; fileHeader[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader[2..6], 14 + payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader[10..14], 14 + 40);
        bmp.Write(fileHeader);
        byte[] payloadCopy = (byte[])payload.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(payloadCopy.AsSpan(8, 4), dibH);
        bmp.Write(payloadCopy);
        bmp.Position = 0;
        var reader = new Bmp.BmpDecoderAdapter();
        Image<Rgb24> rgb = reader.DecodeRgb24(bmp);
        var rgbaOut = new byte[rgb.Buffer.Length / 3 * 4];
        Core.SimdHelper.ExpandRgbToRgba(rgb.Buffer, rgbaOut);
        return new Image<Rgba32>(rgb.Width, rgb.Height, rgbaOut, rgb.Metadata);
    }

    /// <summary>用一组 PNG 图像（按尺寸从大到小）写 ICO 文件。</summary>
    public static void Write(Stream stream, IReadOnlyList<byte[]> pngImages)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(pngImages);
        if (pngImages.Count == 0 || pngImages.Count > ushort.MaxValue)
            throw new ArgumentException("ICO 图像数量必须在 1 到 65535 之间", nameof(pngImages));

        Span<byte> header = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(header, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)pngImages.Count);
        stream.Write(header);

        int offset = 6 + 16 * pngImages.Count;
        Span<byte> entry = stackalloc byte[16];
        for (int i = 0; i < pngImages.Count; i++)
        {
            byte[] png = pngImages[i];
            if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(PngSignature))
                throw new ArgumentException($"第 {i} 项不是有效的 PNG 数据", nameof(pngImages));
            int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            if (w <= 0 || h <= 0 || w > 256 || h > 256)
                throw new ArgumentException("ICO 内嵌 PNG 的宽高必须在 1..256", nameof(pngImages));

            entry.Clear();
            entry[0] = w == 256 ? (byte)0 : (byte)w;
            entry[1] = h == 256 ? (byte)0 : (byte)h;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..6], 1);  // planes
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..8], 32); // bit count
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..12], png.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..16], offset);
            stream.Write(entry);
            offset += png.Length;
        }
        foreach (byte[] png in pngImages) stream.Write(png);
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
}
