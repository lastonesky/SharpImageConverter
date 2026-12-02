using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats.Gif;

/// <summary>
/// GIF 编码使用的量化/抖动方案。
/// </summary>
public enum GifQuantizerKind
{
    /// <summary>八叉树量化 + Bayer 有序抖动（默认，速度更快，输出与原实现不同）。</summary>
    OctreeBayer = 0,
    /// <summary>Wu 量化 + Floyd–Steinberg 误差扩散（原实现，输出逐字节稳定）。</summary>
    WuFloydSteinberg = 1,
}

/// <summary>
/// GIF 编码器，支持 RGB24 与 RGBA32 编码（含量化与 LZW 压缩）
/// </summary>
public class GifEncoder
{
    /// <summary>GIF 调色板最多 256 项（2^8）。</summary>
    private const int MaxQuantizeColors = 256;

    /// <summary>
    /// 带透明时量化颜色的上限：要给透明索引预留 1 个槽位，所以实际颜色只能有 255 种。
    /// </summary>
    /// <remarks>
    /// 少了这个限制，量化器产出满 256 色时，调色板需要 1（透明）+ 256 = 257 个槽位，
    /// 超出 GIF 格式上限，写调色板时会数组越界。
    /// </remarks>
    private const int MaxQuantizeColorsWithAlpha = 255;

    private readonly byte[] _headerBuf = new byte[1024];

    /// <summary>
    /// 是否开启 Floyd-Steinberg 抖动，默认开启。
    /// </summary>
    public bool EnableDithering { get; set; } = true;

    /// <summary>
    /// 量化/抖动方案。默认 <see cref="GifQuantizerKind.OctreeBayer"/>（八叉树 + Bayer 有序抖动，更快）；
    /// 设回 <see cref="GifQuantizerKind.WuFloydSteinberg"/> 可复用原 Wu + Floyd–Steinberg 实现。
    /// </summary>
    public GifQuantizerKind QuantizerKind { get; set; } = GifQuantizerKind.OctreeBayer;

    /// <summary>
    /// Bayer 有序抖动幅度（仅 <see cref="GifQuantizerKind.OctreeBayer"/> 生效），默认 8 = 一个量化步长。
    /// 调大会显著放大颗粒与缩放摩尔纹，详见 <see cref="OctreeQuantizer.DitherStrength"/>。
    /// </summary>
    public int DitherStrength { get; set; } = 8;

    /// <summary>
    /// 是否采集编码各阶段耗时并输出诊断日志，默认关闭。
    /// 关闭时不会调用 Stopwatch，热路径无额外开销。
    /// </summary>
    public bool EnableDiagnostics { get; set; }

    /// <summary>
    /// 诊断日志输出委托，为 null 时回落到 <see cref="Trace"/>。
    /// </summary>
    public Action<string>? DiagnosticsLog { get; set; }

    /// <summary>
    /// 最近一次编码的耗时统计，未开启诊断时为 null。
    /// </summary>
    public GifTiming? LastTiming { get; private set; }

    /// <summary>
    /// 取当前时间戳；未开启诊断时返回 0，避免无谓的计时开销。
    /// </summary>
    private static long Now(GifTiming? timing) => timing is null ? 0 : Stopwatch.GetTimestamp();

    private GifTiming? BeginTiming(int pixelCount, int frameCount)
    {
        return EnableDiagnostics ? new GifTiming(GifTimingKind.Encode, pixelCount, frameCount) : null;
    }

    private void FinishTiming(GifTiming? timing)
    {
        if (timing is null) return;
        LastTiming = timing;
        GifTiming.Emit(timing, DiagnosticsLog);
    }

    /// <summary>
    /// 编码单帧图像为 GIF。
    /// </summary>
    /// <remarks>
    /// 只接受 RGB24 帧：量化按「3 字节/像素、行间无填充」直接切缓冲区，
    /// 传入 32 位帧会静默按错误步长取样（得到错位的花屏）。GIF 的逐像素
    /// 不透明度只有「全透明 / 全不透明」两态，无法表达半透明，
    /// 故不在此做 alpha 降级，交由调用方决定（见 <see cref="ImageFrame.SaveAsGif(Stream)"/>）。
    /// </remarks>
    /// <param name="image">输入帧（必须为 RGB24）</param>
    /// <param name="stream">输出流</param>
    /// <exception cref="ArgumentException">帧的像素格式不是 RGB24</exception>
    public void Encode(ImageFrame image, Stream stream)
    {
        if (image.PixelFormat != ImagePixelFormat.Rgb24)
        {
            throw new ArgumentException(
                $"GIF 单帧编码只接受 RGB24，当前为 {image.PixelFormat}；请先调用 ToRgb24()。",
                nameof(image));
        }
        ValidateDimensions(image.Width, image.Height);

        var timing = BeginTiming(image.Width * image.Height, 1);
        long t0 = Now(timing);
        EncodeCore(image, stream, timing);
        long t1 = Now(timing);

        if (timing is not null)
        {
            timing.TotalTicks = t1 - t0;
            timing.Label = "rgb24";
        }
        FinishTiming(timing);
    }

    /// <summary>
    /// GIF 的逻辑屏幕与帧矩形都是 u16；超出会在写头时被截断，产出无法解码的文件。
    /// </summary>
    private static void ValidateDimensions(int width, int height)
    {
        if (width is <= 0 or > 65535 || height is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width), $"GIF 尺寸必须是 1..65535，当前 {width}×{height}");
        }
    }

    /// <summary>
    /// 单帧编码核心：量化 → 头与调色板 → LZW。各阶段耗时累加进 <paramref name="timing"/>。
    /// </summary>
    private void EncodeCore(ImageFrame image, Stream stream, GifTiming? timing)
    {
        long t0 = Now(timing);
        var (palette, indices) = QuantizePixels(image.Pixels, image.Width, image.Height);
        long t1 = Now(timing);

        int paletteCount = palette.Length / 3;
        int depth = GetColorDepth(paletteCount);
        int actualTableSize = 1 << (depth + 1);

        // Header & LSD
        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, image.Width);
        WriteShort(_headerBuf, ref ptr, image.Height);
        _headerBuf[ptr++] = (byte)(0x80 | (0x07 << 4) | depth); // GCT Flag, 8-bit res, size
        _headerBuf[ptr++] = 0; // BG index
        _headerBuf[ptr++] = 0; // Aspect
        stream.Write(_headerBuf, 0, ptr);

        // Global Color Table
        stream.Write(palette);
        if (actualTableSize * 3 > palette.Length)
        {
            byte[] padding = new byte[actualTableSize * 3 - palette.Length];
            stream.Write(padding);
        }

        // Image Descriptor
        ptr = 0;
        _headerBuf[ptr++] = 0x2C;
        WriteShort(_headerBuf, ref ptr, 0);
        WriteShort(_headerBuf, ref ptr, 0);
        WriteShort(_headerBuf, ref ptr, image.Width);
        WriteShort(_headerBuf, ref ptr, image.Height);
        _headerBuf[ptr++] = 0; // No local table
        stream.Write(_headerBuf, 0, ptr);
        long t2 = Now(timing);

        // LZW
        using var lzwEncoder = new LzwEncoder(stream);
        lzwEncoder.Encode(indices, image.Width, image.Height, Math.Max(2, depth + 1));
        long t3 = Now(timing);
        stream.WriteByte(0x3B); // Trailer
        long t4 = Now(timing);

        if (timing is not null)
        {
            timing.QuantizeTicks += t1 - t0;
            timing.HeaderTicks += (t2 - t1) + (t4 - t3);
            timing.LzwTicks += t3 - t2;
            timing.PaletteColors = paletteCount;
        }
    }

    /// <summary>
    /// 执行 EncodeRgba 操作。
    /// </summary>
    public void EncodeRgba(int width, int height, byte[] rgba, Stream stream)
    {
        ValidateDimensions(width, height);
        long expected = (long)width * height * 4;
        if (rgba.Length != expected)
        {
            throw new ArgumentException(
                $"RGBA 缓冲区长度 {rgba.Length} 与尺寸 {width}×{height} 不匹配（应为 {expected}）。",
                nameof(rgba));
        }

        var timing = BeginTiming(width * height, 1);
        long t0 = Now(timing);

        bool hasTransparent = false;
        for (int i = 3; i < rgba.Length; i += 4) { if (rgba[i] < 128) { hasTransparent = true; break; } }
        long tScanEnd = Now(timing);

        if (!hasTransparent)
        {
            byte[] rgb = new byte[width * height * 3];
            for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 3)
            {
                rgb[j] = rgba[i]; rgb[j + 1] = rgba[i + 1]; rgb[j + 2] = rgba[i + 2];
            }
            long tPrepEnd = Now(timing);

            EncodeCore(new ImageFrame(width, height, rgb), stream, timing);
            long tEnd = Now(timing);

            if (timing is not null)
            {
                timing.PrepareTicks = tPrepEnd - t0;
                timing.TotalTicks = tEnd - t0;
                timing.Label = "rgba32(opaque)";
            }
            FinishTiming(timing);
            return;
        }

        long t1 = Now(timing);
        QuantizeRgbaWithTransparency(width, height, rgba, out var palette, out var indices, out int depth);
        long t2 = Now(timing);

        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, width);
        WriteShort(_headerBuf, ref ptr, height);
        _headerBuf[ptr++] = (byte)(0x80 | (0x07 << 4) | depth);
        _headerBuf[ptr++] = 0; _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);

        stream.Write(palette);

        // GCE for transparency
        ptr = 0;
        _headerBuf[ptr++] = 0x21; _headerBuf[ptr++] = 0xF9; _headerBuf[ptr++] = 4;
        _headerBuf[ptr++] = 0x01; // Transparent flag
        _headerBuf[ptr++] = 0; _headerBuf[ptr++] = 0; // Delay
        _headerBuf[ptr++] = 0; // Transparent index
        _headerBuf[ptr++] = 0; // Terminator

        // Image Descriptor
        _headerBuf[ptr++] = 0x2C;
        WriteShort(_headerBuf, ref ptr, 0); WriteShort(_headerBuf, ref ptr, 0);
        WriteShort(_headerBuf, ref ptr, width); WriteShort(_headerBuf, ref ptr, height);
        _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);
        long t3 = Now(timing);

        using var lzwEncoder = new LzwEncoder(stream);
        lzwEncoder.Encode(indices, width, height, Math.Max(2, depth + 1));
        long t4 = Now(timing);
        stream.WriteByte(0x3B);
        long t5 = Now(timing);

        if (timing is not null)
        {
            timing.PrepareTicks = tScanEnd - t0;
            timing.QuantizeTicks = t2 - t1;
            timing.HeaderTicks = (t3 - t2) + (t5 - t4);
            timing.LzwTicks = t4 - t3;
            timing.TotalTicks = t5 - t0;
            timing.PaletteColors = palette.Length / 3;
            timing.Label = "rgba32(alpha)";
        }
        FinishTiming(timing);
    }

    /// <summary>
    /// 编码多帧动画为 GIF。要求各帧都是 RGB24，且尺寸一致。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Encode(ImageFrame, Stream)"/> 同样的步长前提：量化按「3 字节/像素」直接切
    /// 缓冲区，逐帧都不做 alpha 降级。尺寸上 GIF 只有一份逻辑屏幕尺寸，循环里统一取首帧的
    /// 宽高——尺寸不一的帧会被按首帧尺寸重新解释，得到错位的花屏，所以在入口就拒掉。
    /// </remarks>
    /// <param name="frames">帧列表（每帧必须为 RGB24，且尺寸相同）</param>
    /// <param name="frameDurationsMs">每帧时长（毫秒），数量必须与帧数一致</param>
    /// <param name="loopCount">循环次数，0 表示无限</param>
    /// <param name="stream">输出流</param>
    /// <exception cref="ArgumentException">帧与时长数量不一致；某帧不是 RGB24；某帧尺寸与首帧不一致</exception>
    public void EncodeAnimation(IReadOnlyList<ImageFrame> frames, IReadOnlyList<int> frameDurationsMs, int loopCount, Stream stream)
    {
        if (frames.Count == 0) return;
        if (frameDurationsMs.Count != frames.Count)
        {
            throw new ArgumentException(
                $"帧数（{frames.Count}）与时长数（{frameDurationsMs.Count}）不一致。",
                nameof(frameDurationsMs));
        }

        int w = frames[0].Width, h = frames[0].Height;
        for (int i = 0; i < frames.Count; i++)
        {
            ImageFrame frame = frames[i];
            if (frame.PixelFormat != ImagePixelFormat.Rgb24)
            {
                throw new ArgumentException(
                    $"GIF 动画编码只接受 RGB24 帧，第 {i} 帧为 {frame.PixelFormat}；请先调用 ToRgb24()。",
                    nameof(frames));
            }
            if (frame.Width != w || frame.Height != h)
            {
                throw new ArgumentException(
                    $"GIF 动画编码要求各帧尺寸一致（首帧 {w}x{h}），第 {i} 帧为 {frame.Width}x{frame.Height}。",
                    nameof(frames));
            }
        }


        var timing = BeginTiming(w * h * frames.Count, frames.Count);
        long t0 = Now(timing);

        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, w); WriteShort(_headerBuf, ref ptr, h);
        _headerBuf[ptr++] = 0x70; // No GCT, 8-bit res
        _headerBuf[ptr++] = 0; _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);

        WriteNetscapeExtension(stream, loopCount);
        long tHeaderEnd = Now(timing);
        if (timing is not null) timing.HeaderTicks = tHeaderEnd - t0;

        using var lzwEncoder = new LzwEncoder(stream);

        for (int i = 0; i < frames.Count; i++)
        {
            long tq0 = Now(timing);
            var (pal, inds) = QuantizePixels(frames[i].Pixels, w, h);
            long tq1 = Now(timing);
            int depth = GetColorDepth(pal.Length / 3);

            ptr = 0;
            // GCE
            _headerBuf[ptr++] = 0x21; _headerBuf[ptr++] = 0xF9; _headerBuf[ptr++] = 4;
            _headerBuf[ptr++] = 0; // Disposal=0
            int delay = (frameDurationsMs[i] + 5) / 10;
            WriteShort(_headerBuf, ref ptr, Math.Clamp(delay, 0, 65535));
            _headerBuf[ptr++] = 0; _headerBuf[ptr++] = 0;

            // Image Descriptor
            _headerBuf[ptr++] = 0x2C;
            WriteShort(_headerBuf, ref ptr, 0); WriteShort(_headerBuf, ref ptr, 0);
            WriteShort(_headerBuf, ref ptr, w); WriteShort(_headerBuf, ref ptr, h);
            _headerBuf[ptr++] = (byte)(0x80 | depth);
            stream.Write(_headerBuf, 0, ptr);

            // Local Color Table
            stream.Write(pal);
            int pad = (1 << (depth + 1)) * 3 - pal.Length;
            if (pad > 0) stream.Write(new byte[pad]);
            long tq2 = Now(timing);

            lzwEncoder.Encode(inds, w, h, Math.Max(2, depth + 1));
            long tq3 = Now(timing);

            if (timing is not null)
            {
                timing.QuantizeTicks += tq1 - tq0;
                timing.HeaderTicks += tq2 - tq1;
                timing.LzwTicks += tq3 - tq2;
                timing.PaletteColors = Math.Max(timing.PaletteColors, pal.Length / 3);
            }
        }
        stream.WriteByte(0x3B);
        long t1 = Now(timing);

        if (timing is not null)
        {
            timing.TotalTicks = t1 - t0;
            timing.Label = "animation";
        }
        FinishTiming(timing);
    }

    /// <summary>
    /// 执行 EncodeAnimationRgba 操作。
    /// </summary>
    public void EncodeAnimationRgba(int width, int height, IReadOnlyList<byte[]> rgbaFrames, IReadOnlyList<int> frameDurationsMs, int loopCount, Stream stream)
    {
        if (rgbaFrames.Count == 0) return;

        var timing = BeginTiming(width * height * rgbaFrames.Count, rgbaFrames.Count);
        long t0 = Now(timing);

        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, width); WriteShort(_headerBuf, ref ptr, height);
        _headerBuf[ptr++] = 0x70;
        _headerBuf[ptr++] = 0; _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);

        WriteNetscapeExtension(stream, loopCount);
        long tHeaderEnd = Now(timing);
        if (timing is not null) timing.HeaderTicks = tHeaderEnd - t0;

        using var lzwEncoder = new LzwEncoder(stream);

        for (int i = 0; i < rgbaFrames.Count; i++)
        {
            long tq0 = Now(timing);
            QuantizeRgbaWithTransparency(width, height, rgbaFrames[i], out var pal, out var inds, out int depth);
            long tq1 = Now(timing);

            ptr = 0;
            // GCE
            _headerBuf[ptr++] = 0x21; _headerBuf[ptr++] = 0xF9; _headerBuf[ptr++] = 4;
            _headerBuf[ptr++] = 0x09; // Disposal=2 (restore to BG), HasTrans=1
            int delay = (frameDurationsMs[i] + 5) / 10;
            WriteShort(_headerBuf, ref ptr, Math.Clamp(delay, 0, 65535));
            _headerBuf[ptr++] = 0; // TransIndex=0
            _headerBuf[ptr++] = 0;

            // Image Descriptor
            _headerBuf[ptr++] = 0x2C;
            WriteShort(_headerBuf, ref ptr, 0); WriteShort(_headerBuf, ref ptr, 0);
            WriteShort(_headerBuf, ref ptr, width); WriteShort(_headerBuf, ref ptr, height);
            _headerBuf[ptr++] = (byte)(0x80 | depth);
            stream.Write(_headerBuf, 0, ptr);

            stream.Write(pal);
            long tq2 = Now(timing);
            lzwEncoder.Encode(inds, width, height, Math.Max(2, depth + 1));
            long tq3 = Now(timing);

            if (timing is not null)
            {
                timing.QuantizeTicks += tq1 - tq0;
                timing.HeaderTicks += tq2 - tq1;
                timing.LzwTicks += tq3 - tq2;
                timing.PaletteColors = Math.Max(timing.PaletteColors, pal.Length / 3);
            }
        }
        stream.WriteByte(0x3B);
        long t1 = Now(timing);

        if (timing is not null)
        {
            timing.TotalTicks = t1 - t0;
            timing.Label = "animation(rgba)";
        }
        FinishTiming(timing);
    }

    /// <summary>
    /// 用「已有的调色板 + 索引」直写 GIF，跳过编码器内部的二次量化。
    /// 智能压缩在外部完成量化与本轮画质评估后走这条路，避免量化两次导致质量不可控。
    /// </summary>
    /// <param name="width">宽度</param>
    /// <param name="height">高度</param>
    /// <param name="paletteRgb">调色板 RGB，长度 3*颜色数（≤768）</param>
    /// <param name="indexFrames">每帧的调色板索引，长度均为 width*height</param>
    /// <param name="frameDurationsMs">每帧时长（毫秒），单帧时可传 null</param>
    /// <param name="loopCount">循环次数，0 表示无限循环</param>
    /// <param name="stream">输出流</param>
    /// <param name="transparentIndex">透明色索引，-1 表示无透明</param>
    public void EncodeIndexed(
        int width,
        int height,
        byte[] paletteRgb,
        IReadOnlyList<byte[]> indexFrames,
        IReadOnlyList<int>? frameDurationsMs,
        int loopCount,
        Stream stream,
        int transparentIndex = -1,
        int disposalMode = -1)
    {
        ArgumentNullException.ThrowIfNull(paletteRgb);
        ArgumentNullException.ThrowIfNull(indexFrames);
        if (indexFrames.Count == 0) return;
        if (paletteRgb.Length == 0 || paletteRgb.Length % 3 != 0 || paletteRgb.Length > 768)
        {
            throw new ArgumentException("调色板长度必须是 3 的倍数且不超过 768 字节", nameof(paletteRgb));
        }

        var timing = BeginTiming(width * height * indexFrames.Count, indexFrames.Count);
        long t0 = Now(timing);

        int palCount = paletteRgb.Length / 3;
        int depth = GetColorDepth(palCount);
        int tableSize = 1 << (depth + 1);
        byte[] palette = paletteRgb.Length == tableSize * 3 ? paletteRgb : PadPalette(paletteRgb, tableSize);
        bool animated = indexFrames.Count > 1;

        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, width);
        WriteShort(_headerBuf, ref ptr, height);
        _headerBuf[ptr++] = (byte)(0x80 | (0x07 << 4) | depth); // 全局色表
        _headerBuf[ptr++] = 0;
        _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);
        stream.Write(palette);

        if (animated) WriteNetscapeExtension(stream, loopCount);
        long tHeaderEnd = Now(timing);
        if (timing is not null) timing.HeaderTicks = tHeaderEnd - t0;

        using var lzw = new LzwEncoder(stream);
        int minCodeSize = Math.Max(2, depth + 1);
        for (int i = 0; i < indexFrames.Count; i++)
        {
            int delayCs = 0;
            if (animated && frameDurationsMs != null && i < frameDurationsMs.Count)
            {
                delayCs = Math.Clamp((frameDurationsMs[i] + 5) / 10, 0, 65535);
            }
            // 默认：有透明色时 disposal=2（恢复背景），与既有 rgba 动画路径一致。
            // 帧间差分需要 disposal=1（保留上一帧），由调用方显式传入。
            int disposal = disposalMode >= 0
                ? disposalMode
                : (transparentIndex >= 0 && animated ? 2 : 0);
            WriteFrameHeader(stream, width, height, transparentIndex, delayCs, disposal);

            long tl0 = Now(timing);
            lzw.Encode(indexFrames[i], width, height, minCodeSize);
            long tl1 = Now(timing);
            if (timing is not null) timing.LzwTicks += tl1 - tl0;
        }

        stream.WriteByte(0x3B);
        long t1 = Now(timing);
        if (timing is not null)
        {
            timing.TotalTicks = t1 - t0;
            timing.PaletteColors = palCount;
            timing.Label = animated ? "indexed(animation)" : "indexed";
        }
        FinishTiming(timing);
    }

    /// <summary>
    /// 高级索引帧编码：支持每帧局部调色板、帧矩形（crop）与各自位深；globalPalette 为 null 时不写全局表。
    /// </summary>
    internal void EncodeIndexedFrames(
        int canvasWidth,
        int canvasHeight,
        byte[]? globalPalette,
        IReadOnlyList<byte[]> frames,
        IReadOnlyList<(int X, int Y, int W, int H)> rects,
        IReadOnlyList<byte[]?>? localPalettes,
        IReadOnlyList<int>? frameDurationsMs,
        int loopCount,
        int transparentIndex,
        int disposalMode,
        Stream stream)
    {
        if (frames.Count == 0) return;
        if (frames.Count != rects.Count) throw new ArgumentException("帧与矩形数量不一致");
        if (localPalettes != null && localPalettes.Count != frames.Count) throw new ArgumentException("局部调色板数量不一致");

        int globalDepth = 0;
        byte[]? globalPadded = null;
        if (globalPalette != null)
        {
            int colors = globalPalette.Length / 3;
            globalDepth = GetColorDepth(colors);
            int tableSize = 1 << (globalDepth + 1);
            globalPadded = globalPalette.Length == tableSize * 3 ? globalPalette : PadPalette(globalPalette, tableSize);
        }

        int ptr = 0;
        WriteAscii(_headerBuf, ref ptr, "GIF89a");
        WriteShort(_headerBuf, ref ptr, canvasWidth);
        WriteShort(_headerBuf, ref ptr, canvasHeight);
        _headerBuf[ptr++] = globalPadded != null
            ? (byte)(0x80 | (0x07 << 4) | globalDepth)
            : (byte)0;
        _headerBuf[ptr++] = 0;
        _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);
        if (globalPadded != null) stream.Write(globalPadded);

        bool animated = frames.Count > 1;
        if (animated) WriteNetscapeExtension(stream, loopCount);

        using var lzw = new LzwEncoder(stream);
        for (int i = 0; i < frames.Count; i++)
        {
            var rect = rects[i];
            byte[]? local = localPalettes?[i];
            byte[] palette = local ?? globalPalette ?? throw new ArgumentException("帧没有可用调色板");
            int depth = GetColorDepth(palette.Length / 3);
            int tableSize = 1 << (depth + 1);
            byte[] padded = palette.Length == tableSize * 3 ? palette : PadPalette(palette, tableSize);
            int delayCs = animated && frameDurationsMs != null && i < frameDurationsMs.Count
                ? Math.Clamp((frameDurationsMs[i] + 5) / 10, 0, 65535)
                : 0;

            int hptr = 0;
            if (transparentIndex >= 0 || delayCs > 0 || disposalMode != 0)
            {
                _headerBuf[hptr++] = 0x21;
                _headerBuf[hptr++] = 0xF9;
                _headerBuf[hptr++] = 4;
                _headerBuf[hptr++] = (byte)(((disposalMode & 0x07) << 2) | (transparentIndex >= 0 ? 1 : 0));
                WriteShort(_headerBuf, ref hptr, delayCs);
                _headerBuf[hptr++] = (byte)(transparentIndex >= 0 ? transparentIndex : 0);
                _headerBuf[hptr++] = 0;
            }

            _headerBuf[hptr++] = 0x2C;
            WriteShort(_headerBuf, ref hptr, rect.X);
            WriteShort(_headerBuf, ref hptr, rect.Y);
            WriteShort(_headerBuf, ref hptr, rect.W);
            WriteShort(_headerBuf, ref hptr, rect.H);
            _headerBuf[hptr++] = local != null ? (byte)(0x80 | depth) : (byte)0;
            stream.Write(_headerBuf, 0, hptr);
            if (local != null) stream.Write(padded);

            int expected = checked(rect.W * rect.H);
            if (frames[i].Length < expected) throw new ArgumentException("帧索引缓冲区长度不足");
            lzw.Encode(frames[i], rect.W, rect.H, Math.Max(2, depth + 1));
        }

        stream.WriteByte(0x3B);
    }

    private void WriteFrameHeader(Stream stream, int width, int height, int transparentIndex, int delayCs, int disposal)
    {
        int ptr = 0;
        if (transparentIndex >= 0 || delayCs > 0 || disposal != 0)
        {
            _headerBuf[ptr++] = 0x21;
            _headerBuf[ptr++] = 0xF9;
            _headerBuf[ptr++] = 4;
            _headerBuf[ptr++] = (byte)(((disposal & 0x07) << 2) | (transparentIndex >= 0 ? 1 : 0));
            WriteShort(_headerBuf, ref ptr, delayCs);
            _headerBuf[ptr++] = (byte)(transparentIndex >= 0 ? transparentIndex : 0);
            _headerBuf[ptr++] = 0;
        }

        _headerBuf[ptr++] = 0x2C;
        WriteShort(_headerBuf, ref ptr, 0);
        WriteShort(_headerBuf, ref ptr, 0);
        WriteShort(_headerBuf, ref ptr, width);
        WriteShort(_headerBuf, ref ptr, height);
        _headerBuf[ptr++] = 0; // 无局部色表
        stream.Write(_headerBuf, 0, ptr);
    }

    private static byte[] PadPalette(byte[] paletteRgb, int tableSize)
    {
        var padded = new byte[tableSize * 3];
        Buffer.BlockCopy(paletteRgb, 0, padded, 0, paletteRgb.Length);
        return padded;
    }

    /// <summary>
    /// 按 <see cref="QuantizerKind"/> 选择量化器，对 RGB24 像素生成调色板与索引。
    /// 新方案（八叉树 + Bayer）为默认；原 Wu + Floyd–Steinberg 保留作可切换项。
    /// </summary>
    private (byte[] Palette, byte[] Indices) QuantizePixels(ReadOnlySpan<byte> pixels, int width, int height)
    {
        return QuantizePixels(pixels, width, height, MaxQuantizeColors);
    }

    /// <summary>
    /// 量化像素，限制调色板颜色数上限。
    /// </summary>
    /// <param name="maxColors">颜色数上限（1..256）。</param>
    private (byte[] Palette, byte[] Indices) QuantizePixels(ReadOnlySpan<byte> pixels, int width, int height, int maxColors)
    {
        return QuantizerKind == GifQuantizerKind.WuFloydSteinberg
            ? Quantizer.Quantize(pixels, width, height, EnableDithering, maxColors)
            : OctreeQuantizer.Quantize(pixels, width, height, EnableDithering, DitherStrength, maxColors);
    }

    private static int GetColorDepth(int count)
    {
        int depth = 0;
        while ((1 << (depth + 1)) < count) depth++;
        return Math.Min(depth, 7);
    }

    private void WriteNetscapeExtension(Stream stream, int loopCount)
    {
        int ptr = 0;
        _headerBuf[ptr++] = 0x21; _headerBuf[ptr++] = 0xFF; _headerBuf[ptr++] = 11;
        WriteAscii(_headerBuf, ref ptr, "NETSCAPE2.0");
        _headerBuf[ptr++] = 3; _headerBuf[ptr++] = 1;
        WriteShort(_headerBuf, ref ptr, Math.Clamp(loopCount, 0, 65535));
        _headerBuf[ptr++] = 0;
        stream.Write(_headerBuf, 0, ptr);
    }

    private void WriteAscii(byte[] buf, ref int ptr, string s)
    {
        for (int i = 0; i < s.Length; i++) buf[ptr++] = (byte)s[i];
    }

    private void WriteShort(byte[] buf, ref int ptr, int v)
    {
        buf[ptr++] = (byte)(v & 0xFF);
        buf[ptr++] = (byte)((v >> 8) & 0xFF);
    }

    private void QuantizeRgbaWithTransparency(int width, int height, byte[] rgba, out byte[] palette, out byte[] indices, out int depth)
    {
        int pixelCount = width * height;
        using var opaqueOwner = NativeBufferOwner<byte>.Allocate(pixelCount * 3);
        var opaque = opaqueOwner.Span;
        using var maskOwner = NativeBufferOwner<byte>.Allocate(pixelCount);
        var mask = maskOwner.Span;
        int opPtr = 0;
        for (int i = 0; i < pixelCount; i++)
        {
            int s = i * 4;
            if (rgba[s + 3] < 128) mask[i] = 0;
            else
            {
                mask[i] = 1;
                opaque[opPtr] = rgba[s]; opaque[opPtr + 1] = rgba[s + 1]; opaque[opPtr + 2] = rgba[s + 2];
                opPtr += 3;
            }
        }

        var (pal, indsOpaque) = QuantizePixels(opaque, width, height, MaxQuantizeColorsWithAlpha);
        int palCount = pal.Length / 3;
        depth = GetColorDepth(palCount + 1);
        int actualSize = 1 << (depth + 1);
        palette = new byte[actualSize * 3];
        Array.Copy(pal, 0, palette, 3, pal.Length);

        indices = new byte[pixelCount];
        for (int i = 0; i < pixelCount; i++)
        {
            indices[i] = mask[i] == 0 ? (byte)0 : (byte)(indsOpaque[i] + 1);
        }
    }
}
