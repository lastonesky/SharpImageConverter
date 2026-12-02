using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using SharpImageConverter.Metadata;

namespace SharpImageConverter.Formats.Png;

/// <summary>
/// APNG 动画的一帧（RGBA32 像素 + 显示控制）。
/// </summary>
public sealed class ApngFrame
{
    /// <summary>帧像素（RGBA32，长度 width*height*4）。</summary>
    public byte[] Rgba { get; }

    /// <summary>本帧显示时长（毫秒）。</summary>
    public int DelayMs { get; }

    /// <summary>处置操作：0=不处理，1=清为背景，2=恢复前一帧。</summary>
    public byte DisposeOp { get; }

    /// <summary>混合操作：0=替换，1=与背景 alpha 混合。</summary>
    public byte BlendOp { get; }

    /// <summary>
    /// 执行 ApngFrame 操作。
    /// </summary>
    public ApngFrame(byte[] rgba, int delayMs = 100, byte disposeOp = 0, byte blendOp = 0)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (delayMs < 0) throw new ArgumentOutOfRangeException(nameof(delayMs));
        if (disposeOp > 2) throw new ArgumentOutOfRangeException(nameof(disposeOp), "处置操作只能是 0/1/2");
        if (blendOp > 1) throw new ArgumentOutOfRangeException(nameof(blendOp), "混合操作只能是 0/1");
        Rgba = rgba;
        DelayMs = delayMs;
        DisposeOp = disposeOp;
        BlendOp = blendOp;
    }
}

/// <summary>
/// APNG（Animated Portable Network Graphics）写入器。
/// 在标准 PNG 基础上增加 <c>acTL</c>（动画控制）、<c>fcTL</c>（帧控制）与 <c>fdAT</c>（帧数据）块；
/// 首帧复用 IDAT，之后每帧用 fdAT。生成的文件可被普通 PNG 解码器当作静态首帧读取。
/// </summary>
public static class ApngWriter
{
    private static readonly byte[] TypeActl = [(byte)'a', (byte)'c', (byte)'T', (byte)'L'];
    private static readonly byte[] TypeFctl = [(byte)'f', (byte)'c', (byte)'T', (byte)'L'];
    private static readonly byte[] TypeFdat = [(byte)'f', (byte)'d', (byte)'A', (byte)'T'];
    private static readonly byte[] TypeIend = [(byte)'I', (byte)'E', (byte)'N', (byte)'D'];
    private static readonly byte[] TypeIdat = [(byte)'I', (byte)'D', (byte)'A', (byte)'T'];
    private static readonly byte[] TypeIhdr = [(byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    /// <summary>写一个 APNG 文件。</summary>
    public static void Write(string path, int width, int height, IReadOnlyList<ApngFrame> frames,
        int loopCount = 0, ImageMetadata? metadata = null,
        PngFilterMode filter = PngFilterMode.Up, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        Write(fs, width, height, frames, loopCount, metadata, filter, level);
    }

    /// <summary>写一个 APNG 流。</summary>
    public static void Write(Stream stream, int width, int height, IReadOnlyList<ApngFrame> frames,
        int loopCount = 0, ImageMetadata? metadata = null,
        PngFilterMode filter = PngFilterMode.Up, CompressionLevel level = CompressionLevel.Optimal)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0) throw new ArgumentException("至少需要一帧", nameof(frames));
        if (loopCount < 0) throw new ArgumentOutOfRangeException(nameof(loopCount));

        stream.Write(PngWriter.Signature, 0, PngWriter.Signature.Length);
        PngWriter.WriteChunk(stream, TypeIhdr, PngWriter.CreateIHDRRgba(width, height), 0, 13);
        PngWriter.WriteMetadataForApng(stream, metadata);

        // acTL：num_frames + num_plays（0 表示无限循环）
        Span<byte> actl = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(actl[..4], (uint)frames.Count);
        BinaryPrimitives.WriteUInt32BigEndian(actl[4..], (uint)Math.Clamp(loopCount, 0, int.MaxValue));
        PngWriter.WriteChunk(stream, TypeActl, actl.ToArray(), 0, actl.Length);

        uint sequence = 0;

        // 首帧：fcTL(seq=0) + IDAT(压缩像素)
        WriteFctl(stream, ref sequence, width, height, frames[0], 0);
        byte[] first = PngWriter.CompressScanlines(frames[0].Rgba, width, height, 4, filter, level);
        PngWriter.WriteChunk(stream, TypeIdat, first, 0, first.Length);

        // 后续帧：fcTL(seq=n) + fdAT(seq=n+1, 4字节序号前缀 + 压缩像素)
        for (int i = 1; i < frames.Count; i++)
        {
            ApngFrame frame = frames[i];
            WriteFctl(stream, ref sequence, width, height, frame, i);
            byte[] compressed = PngWriter.CompressScanlines(frame.Rgba, width, height, 4, filter, level);
            byte[] fdat = new byte[compressed.Length + 4];
            BinaryPrimitives.WriteUInt32BigEndian(fdat, sequence);
            compressed.CopyTo(fdat, 4);
            PngWriter.WriteChunk(stream, TypeFdat, fdat, 0, fdat.Length);
            sequence++;
        }

        PngWriter.WriteChunk(stream, TypeIend, [], 0, 0);
    }

    private static void WriteFctl(Stream stream, ref uint sequence, int width, int height, ApngFrame frame, int index)
    {
        Span<byte> data = stackalloc byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(data[..4], sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(data.Slice(4, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.Slice(8, 4), (uint)height);
        BinaryPrimitives.WriteUInt32BigEndian(data.Slice(12, 4), 0);  // x_offset
        BinaryPrimitives.WriteUInt32BigEndian(data.Slice(16, 4), 0);  // y_offset
        ushort delay = (ushort)Math.Clamp(frame.DelayMs, 0, ushort.MaxValue);
        // APNG 的 delay 以 1/1000 秒为单位；无法精确表示的用 1 代替 0，避免某些解码器当作 0 帧
        BinaryPrimitives.WriteUInt16BigEndian(data.Slice(20, 2), delay == 0 ? (ushort)1 : delay);
        data[22] = frame.DisposeOp;
        data[23] = frame.BlendOp;
        data[24] = 0; // reserved bits
        data[25] = 0;
        _ = index;
        PngWriter.WriteChunk(stream, TypeFctl, data.ToArray(), 0, data.Length);
    }
}
