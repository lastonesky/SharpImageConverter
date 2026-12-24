using System;
using System.Collections.Generic;
using System.IO;
using SharpImageConverter.Metadata;

namespace SharpImageConverter.Formats.Webp;

/// <summary>ANMF 帧结束后对画布的处理方式。</summary>
public enum WebpAnimationDispose
{
    /// <summary>保留该帧像素（dispose = none）。</summary>
    None = 0,

    /// <summary>把该帧矩形清除为本帧之前的背景（dispose = background）。</summary>
    Background = 1,
}

/// <summary>
/// 动图编码的一帧输入。RGBA 为整幅画布快照（CanvasWidth × CanvasHeight，非预乘 alpha）。
/// </summary>
/// <param name="Rgba">整幅画布快照，每像素 R,G,B,A 连续 4 字节。</param>
/// <param name="DurationMs">该帧显示时长（0..16777215 毫秒）。</param>
/// <param name="Blend">是否允许与上一帧混合；无法用混合精确表达目标像素时编码器会自动改写为不混合。</param>
/// <param name="Dispose">该帧结束后的画布处理方式；除末帧外编码器会按相邻帧的变化矩形面积重新择优，
/// 可能改写为更省体积的方式。</param>
public sealed record WebpAnimationFrameInput(
    byte[] Rgba, int DurationMs, bool Blend = true, WebpAnimationDispose Dispose = WebpAnimationDispose.None);

/// <summary>
/// 动图编码参数。关键帧与候选择优的语义对照 libwebp <c>WebPAnimEncoderOptions</c>：
/// 默认不插入关键帧（<c>KeyFrameMax = int.MaxValue</c>），与 libwebp 的默认一致。
/// </summary>
/// <param name="Lossless">true 时每帧使用 VP8L 无损编码，false 时使用 VP8 有损编码（带 alpha 时写 ALPH）。</param>
/// <param name="Quality">有损编码质量（0..100），无损模式下忽略。</param>
/// <param name="AllowMixed">逐帧按颜色数在无损/有损间择优（libwebp <c>allow_mixed</c>）：
/// 颜色数 &lt;31 只试无损，≥194 只试有损，中间区间两种都试并取体积较小者。</param>
/// <param name="KeyFrameMin">关键帧最小间隔，窗口内不比较；默认 int.MaxValue（禁用）。</param>
/// <param name="KeyFrameMax">关键帧最大间隔，每这么多帧强制一个；≤0 表示禁用（libwebp 默认）。</param>
public sealed record WebpAnimationEncodeOptions(
    bool Lossless = false, float Quality = 75f, bool AllowMixed = false,
    int KeyFrameMin = int.MaxValue, int KeyFrameMax = int.MaxValue);

/// <summary>
/// 纯 C# 动图 WebP 编码器（VP8X + ANIM + 多帧 ANMF）。
///
/// 逐帧编码采用 libwebp <c>anim_encode.c</c> 的候选择优骨架：
/// - 与解码端将呈现的画布状态做差，取最小变化矩形并向下对齐到 2 像素；
/// - 完全不变的帧被跳过，其时长并入前一帧（libwebp 的相同帧合并）；
/// - dispose 方式按「下一帧差集矩形面积」前瞻择优，并回写上一帧（libwebp 的 dispose 候选）；
/// - 无损/有损可按颜色数逐帧择优（<see cref="WebpAnimationEncodeOptions.AllowMixed"/>）；
/// - 可选地按 keyframe penalty 在窗口内挑最划算的一帧编为全画布关键帧。
///
/// 关键正确性不变量：画布状态始终用每帧的目标快照 <c>frame.Rgba</c> 精确推进。
/// 关键帧（全画布、NO_BLEND、dispose=none）解码后画布仍等于 <c>frame.Rgba</c>，
/// 因此与差集帧产生相同的状态，可安全替换而不影响后续帧。
/// </summary>
public static class WebpAnimationWriter
{
    /// <summary>VP8 帧宽高上限（14 位）；动图逐帧复用 VP8/VP8L 编码器。</summary>
    private const int MaxDimension = 16383;

    /// <summary>libwebp MAX_DURATION = 1&lt;&lt;24，时长溢出时插入 1×1 帧拆分。</summary>
    private const int MaxDuration = 1 << 24;

    /// <summary>libwebp MIN_COLORS_LOSSY / MAX_COLORS_LOSSLESS 颜色数启发式。</summary>
    private const int MinColorsLossy = 31;
    private const int MaxColorsLossless = 194;

    /// <summary>
    /// 编码动图为完整 WebP 字节。
    /// </summary>
    /// <param name="frames">帧序列（每帧为整幅画布 RGBA 快照）。</param>
    /// <param name="canvasWidth">画布宽度（1..16383）。</param>
    /// <param name="canvasHeight">画布高度（1..16383）。</param>
    /// <param name="loopCount">循环次数，0 表示无限循环（0..65535）。</param>
    /// <param name="options">编码参数；null 表示有损 q75。</param>
    /// <param name="metadata">需要透传的 ICCP / EXIF / XMP 原始字节；null 表示不写扩展 chunk。</param>
    public static byte[] Encode(IReadOnlyList<WebpAnimationFrameInput> frames, int canvasWidth, int canvasHeight,
        int loopCount, WebpAnimationEncodeOptions? options = null, ImageMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0) throw new ArgumentOutOfRangeException(nameof(frames), "动图至少需要一帧");
        if (canvasWidth < 1 || canvasWidth > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(canvasWidth), $"画布宽度必须在 1..{MaxDimension} 之间");
        if (canvasHeight < 1 || canvasHeight > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(canvasHeight), $"画布高度必须在 1..{MaxDimension} 之间");

        var opt = options ?? new WebpAnimationEncodeOptions();
        if (opt.Quality < 0f || opt.Quality > 100f)
            throw new ArgumentOutOfRangeException(nameof(options), "质量必须在 0..100 之间");
        if (loopCount < 0 || loopCount > 0xFFFF)
            throw new ArgumentOutOfRangeException(nameof(loopCount), "循环次数必须在 0..65535 之间");

        int pixelCount = checked(canvasWidth * canvasHeight);
        int canvasBytes = checked(pixelCount * 4);
        bool anyAlpha = false;

        // 先校验所有帧尺寸、时长并计算容器级 alpha 标志；时长在编码前一次性校验，
        // 避免耗时编码完成后才在组装 ANMF 头时抛异常。
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.Rgba is null)
                throw new ArgumentException($"第 {i} 帧像素为 null", nameof(frames));
            if (frame.Rgba.Length != canvasBytes)
                throw new ArgumentException($"第 {i} 帧像素长度与画布 {canvasWidth}x{canvasHeight} 不匹配", nameof(frames));
            if (frame.DurationMs < 0 || frame.DurationMs > MaxDuration - 1)
                throw new ArgumentOutOfRangeException(nameof(frames),
                    $"第 {i} 帧时长 {frame.DurationMs} 必须在 0..{MaxDuration - 1} 毫秒之间");
            if (!anyAlpha)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    if (frame.Rgba[p * 4 + 3] != 255)
                    {
                        anyAlpha = true;
                        break;
                    }
                }
            }
        }

        // ---- 第一遍：为每个输入帧生成差集候选，并前瞻择优 dispose / 合并相同帧 ----
        var plans = new List<FramePlan>(frames.Count);
        byte[] initialCanvas = new byte[canvasBytes]; // 初始画布全透明
        var seenColors = new HashSet<uint>();

        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];

            // 上一帧绘制完成后的画布状态即 prev.Rgba（目标快照精确推进）。
            byte[] before = plans.Count == 0 ? initialCanvas : plans[^1].Rgba;
            FindChangeRect(frame.Rgba, before, canvasWidth, canvasHeight,
                out int x, out int y, out int w, out int h);

            // 完全不变的非首帧跳过并合并时长（libwebp empty_rect_allowed_none）。
            // 必须在 dispose 候选比较之前判断：dispose=background 的候选禁止空矩形，
            // 不能因「清空上一帧后恰好等于目标」把该帧吞掉。
            if (w == 0 && plans.Count > 0)
            {
                MergeDuration(plans, frame.DurationMs, canvasWidth, canvasHeight);
                continue;
            }
            if (w == 0) { x = 0; y = 0; w = 1; h = 1; } // 首帧不可跳过，强制 1×1。
            SnapRect(ref x, ref y, ref w, ref h, canvasWidth, canvasHeight);

            // 前瞻：比较上一帧 dispose=none 与 dispose=background 下当前帧的变化矩形面积，
            // 回写上一帧的 dispose 并确定当前帧绘制前应使用的画布（libwebp SetPreviousDisposeMethod）。
            // 合成帧（1×1 透明拆分）与关键帧不参与背景 dispose 候选。
            if (plans.Count > 0)
            {
                FramePlan prev = plans[^1];
                if (!prev.IsSynthetic)
                {
                    byte[] afterBg = (byte[])prev.Rgba.Clone();
                    ClearRect(afterBg, canvasWidth, prev.X, prev.Y, prev.W, prev.H);
                    FindChangeRect(frame.Rgba, afterBg, canvasWidth, canvasHeight,
                        out int bgX, out int bgY, out int bgW, out int bgH);
                    if (bgW == 0)
                    {
                        // libwebp empty_rect_allowed_bg = 0：即使像素与清空后的画布完全一致，
                        // 也必须强制 1×1 帧来还原目标，而不能跳过。
                        bgX = 0;
                        bgY = 0;
                        bgW = 1;
                        bgH = 1;
                    }
                    else
                    {
                        SnapRect(ref bgX, ref bgY, ref bgW, ref bgH, canvasWidth, canvasHeight);
                    }

                    if ((long)bgW * bgH < (long)w * h)
                    {
                        prev.Dispose = WebpAnimationDispose.Background;
                        before = afterBg;
                        x = bgX;
                        y = bgY;
                        w = bgW;
                        h = bgH;
                    }
                    else
                    {
                        prev.Dispose = WebpAnimationDispose.None;
                    }
                }
                else
                {
                    // 合成帧绘制的是 1×1 全透明 BLEND，清除其矩形会破坏真实画布像素。
                    prev.Dispose = WebpAnimationDispose.None;
                }
            }

            bool noBlend = !frame.Blend || !CanBlendExactly(frame.Rgba, before, canvasWidth, x, y, w, h);
            byte[] rectChunks = EncodeBestRect(frame.Rgba, canvasWidth, x, y, w, h, opt, noBlend,
                seenColors, out bool useLossless);

            plans.Add(new FramePlan
            {
                Rgba = frame.Rgba,
                DurationMs = frame.DurationMs,
                Dispose = frame.Dispose,
                X = x,
                Y = y,
                W = w,
                H = h,
                NoBlend = noBlend,
                Chunks = rectChunks,
                UseLossless = useLossless,
            });
        }

        if (plans.Count == 0)
            throw new WebpContainerException("动图缺少可编码的帧");

        // ---- 关键帧择优（可选）----
        SelectKeyFrames(plans, opt, canvasWidth, canvasHeight);

        // ---- 组装 chunk ----
        var chunks = new List<WebpOutputChunk>();
        byte flags = (byte)(Vp8XFlags.Animation | (anyAlpha ? Vp8XFlags.Alpha : 0));
        chunks.Add(new WebpOutputChunk(WebpChunkId.Vp8X,
            WebpChunkWriter.BuildVp8X(flags, canvasWidth, canvasHeight)));
        // libwebp 默认背景色为不透明白（0xffffffff），而解码端合成时忽略 bgcolor。
        chunks.Add(new WebpOutputChunk(WebpChunkId.Anim, WebpChunkWriter.BuildAnim(loopCount, 0xFFFFFFFFu)));

        foreach (var plan in plans)
        {
            int x = plan.IsKeyFrame ? 0 : plan.X;
            int y = plan.IsKeyFrame ? 0 : plan.Y;
            int w = plan.IsKeyFrame ? canvasWidth : plan.W;
            int h = plan.IsKeyFrame ? canvasHeight : plan.H;
            bool noBlend = plan.IsKeyFrame || plan.NoBlend;
            byte[] payload = plan.IsKeyFrame ? plan.KeyChunks! : plan.Chunks;

            byte[] anmf = new byte[16 + payload.Length];
            WebpChunkWriter.BuildAnmfHeader(x, y, w, h, plan.DurationMs,
                plan.Dispose == WebpAnimationDispose.Background, noBlend).CopyTo(anmf, 0);
            payload.CopyTo(anmf, 16);
            chunks.Add(new WebpOutputChunk(WebpChunkId.Anmf, anmf));
        }

        byte[] assembled = WebpChunkWriter.Assemble(chunks);
        return WebpMetadataWriter.Apply(assembled, canvasWidth, canvasHeight, metadata);
    }

    /// <summary>
    /// 编码动图并写入流。
    /// </summary>
    public static void EncodeToStream(Stream stream, IReadOnlyList<WebpAnimationFrameInput> frames,
        int canvasWidth, int canvasHeight, int loopCount, WebpAnimationEncodeOptions? options = null,
        ImageMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] bytes = Encode(frames, canvasWidth, canvasHeight, loopCount, options, metadata);
        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>libwebp SnapToEvenOffsets 与画布边界裁剪。</summary>
    private static void SnapRect(ref int x, ref int y, ref int w, ref int h,
        int canvasWidth, int canvasHeight)
    {
        w += x & 1;
        h += y & 1;
        x &= ~1;
        y &= ~1;
        w = Math.Min(w, canvasWidth - x);
        h = Math.Min(h, canvasHeight - y);
    }

    /// <summary>计算目标相对画布的最小变化矩形；无变化时 w/h 为 0。</summary>
    private static void FindChangeRect(byte[] target, byte[] state, int canvasWidth, int canvasHeight,
        out int minX, out int minY, out int width, out int height)
    {
        int minXv = canvasWidth, minYv = canvasHeight, maxX = -1, maxY = -1;
        for (int y = 0; y < canvasHeight; y++)
        {
            int rowBase = y * canvasWidth;
            for (int x = 0; x < canvasWidth; x++)
            {
                int o = (rowBase + x) * 4;
                if (target[o] == state[o] && target[o + 1] == state[o + 1]
                    && target[o + 2] == state[o + 2] && target[o + 3] == state[o + 3])
                    continue;
                if (x < minXv) minXv = x;
                if (x > maxX) maxX = x;
                if (y < minYv) minYv = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0)
        {
            minX = minY = width = height = 0;
            return;
        }
        minX = minXv; minY = minYv;
        width = maxX + 1 - minXv;
        height = maxY + 1 - minYv;
    }

    /// <summary>
    /// 选择编码方式并生成矩形子 chunk（libwebp allow_mixed）：
    /// 颜色数 &lt;31 只试无损，≥194 只试有损，中间区间两种都试并取体积较小者。
    /// </summary>
    private static byte[] EncodeBestRect(byte[] rgba, int canvasWidth, int x, int y, int w, int h,
        WebpAnimationEncodeOptions opt, bool noBlend, HashSet<uint> seenColors, out bool useLossless)
    {
        if (!opt.AllowMixed)
        {
            useLossless = opt.Lossless;
            return EncodeRectChunks(rgba, canvasWidth, x, y, w, h, opt, useLossless, noBlend);
        }

        int colors = CountColors(rgba, x, y, w, h, canvasWidth, MaxColorsLossless, seenColors);
        bool tryLossless = colors < MaxColorsLossless;
        bool tryLossy = colors >= MinColorsLossy;
        if (tryLossless && tryLossy)
        {
            byte[] lossless = EncodeRectChunks(rgba, canvasWidth, x, y, w, h, opt, true, noBlend);
            byte[] lossy = EncodeRectChunks(rgba, canvasWidth, x, y, w, h, opt, false, noBlend);
            if (lossless.Length <= lossy.Length)
            {
                useLossless = true;
                return lossless;
            }
            useLossless = false;
            return lossy;
        }

        useLossless = tryLossless;
        return EncodeRectChunks(rgba, canvasWidth, x, y, w, h, opt, useLossless, noBlend);
    }

    /// <summary>统计矩形内不同 ARGB 颜色数，达到 cap 提前返回。</summary>
    private static int CountColors(byte[] rgba, int x, int y, int w, int h, int canvasWidth, int cap,
        HashSet<uint> seen)
    {
        seen.Clear();
        for (int row = 0; row < h; row++)
        {
            int baseIndex = ((y + row) * canvasWidth + x) * 4;
            for (int col = 0; col < w; col++)
            {
                int o = baseIndex + col * 4;
                uint color = (uint)(rgba[o] | (rgba[o + 1] << 8) | (rgba[o + 2] << 16) | (rgba[o + 3] << 24));
                if (seen.Add(color) && seen.Count > cap) return seen.Count;
            }
        }
        return seen.Count;
    }

    /// <summary>把矩形编码为 VP8L / VP8(+ALPH) 子 chunk 字节（不含 ANMF 头）。</summary>
    private static byte[] EncodeRectChunks(byte[] frameRgba, int canvasWidth, int x, int y, int w, int h,
        WebpAnimationEncodeOptions opt, bool useLossless, bool noBlend)
    {
        var rectRgba = new byte[checked(w * h * 4)];
        for (int row = 0; row < h; row++)
        {
            int src = ((y + row) * canvasWidth + x) * 4;
            Array.Copy(frameRgba, src, rectRgba, row * w * 4, w * 4);
        }

        var sub = new List<byte>(64);
        if (useLossless)
        {
            byte[] vp8l = Vp8LEncoder.EncodeVp8L(rectRgba, w, h, Vp8LEncoderOptions.Auto);
            WebpChunkWriter.AppendChunk(sub, WebpChunkId.Vp8L, vp8l);
        }
        else
        {
            bool rectHasAlpha = HasTransparency(rectRgba, w * h);
            if (rectHasAlpha)
            {
                var alpha = new byte[w * h];
                for (int p = 0; p < alpha.Length; p++) alpha[p] = rectRgba[p * 4 + 3];
                byte[] alph = AlphEncoder.Encode(alpha, w, h);
                WebpChunkWriter.AppendChunk(sub, WebpChunkId.Alph, alph);
            }
            // 对照 libwebp anim_encode.c:872：有损混合帧关闭环内滤波。
            byte[] vp8 = Vp8Encoder.Encode(rectRgba, w, h, opt.Quality,
                method: 4, disableLoopFilter: !noBlend);
            WebpChunkWriter.AppendChunk(sub, WebpChunkId.Vp8, vp8);
        }
        return sub.ToArray();
    }

    /// <summary>
    /// 按 libwebp 的 keyframe penalty 策略在窗口内挑最划算的一帧编为全画布关键帧。
    /// </summary>
    private static void SelectKeyFrames(List<FramePlan> plans, WebpAnimationEncodeOptions opt,
        int canvasWidth, int canvasHeight)
    {
        int kmax = opt.KeyFrameMax;
        if (kmax <= 0 || kmax == int.MaxValue) return; // libwebp 默认禁用关键帧

        int kmin = opt.KeyFrameMin;
        if (kmin >= kmax) kmin = kmax - 1;
        if (kmin < kmax / 2 + 1) kmin = kmax / 2 + 1;
        if (kmax - kmin > 30) kmin = kmax - 30; // MAX_CACHED_FRAMES

        int countSinceKey = 0;
        int keyIndex = -1;
        long bestDelta = long.MaxValue;
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            countSinceKey++;
            // 关键帧候选强制 dispose=none（libwebp），故仅对当前 dispose=none 的真实帧考虑；
            // 合成的 1×1 透明拆分帧不参与。
            if (!plan.IsSynthetic && countSinceKey > kmin && plan.Dispose == WebpAnimationDispose.None)
            {
                byte[] keyChunks = EncodeRectChunks(plan.Rgba, canvasWidth, 0, 0,
                    canvasWidth, canvasHeight, opt, plan.UseLossless, noBlend: true);
                long delta = (16L + keyChunks.Length) - (16L + plan.Chunks.Length);
                if (delta <= bestDelta)
                {
                    if (keyIndex >= 0) plans[keyIndex].IsKeyFrame = false;
                    plan.IsKeyFrame = true;
                    plan.KeyChunks = keyChunks;
                    keyIndex = i;
                    bestDelta = delta;
                }
            }
            if (countSinceKey >= kmax)
            {
                countSinceKey = 0;
                bestDelta = long.MaxValue;
                keyIndex = -1;
            }
        }
    }

    /// <summary>把跳过帧的时长并入最后一帧；超过 24 位时按 libwebp 插入 1×1 拆分帧。</summary>
    private static void MergeDuration(List<FramePlan> plans, int duration, int canvasWidth, int canvasHeight)
    {
        if (plans.Count == 0) return;
        var last = plans[^1];
        long sum = (long)last.DurationMs + duration;
        if (sum < MaxDuration)
        {
            last.DurationMs = (int)sum;
            return;
        }
        last.DurationMs = MaxDuration - 1;
        int rest = (int)(sum - (MaxDuration - 1));

        // 1×1 全透明 BLEND 帧承载溢出时长（libwebp IncreasePreviousDuration）。
        // Rgba 必须保存整幅画布的绘制后快照：透明 BLEND 不改变画布内容，故等于上一帧绘制后的状态。
        // 该帧标记为合成帧，后续帧的 dispose/关键帧择优会跳过它。
        var one = new byte[4];
        byte[] vp8l = Vp8LEncoder.EncodeVp8L(one, 1, 1, Vp8LEncoderOptions.Auto);
        var sub = new List<byte>(16);
        WebpChunkWriter.AppendChunk(sub, WebpChunkId.Vp8L, vp8l);
        plans.Add(new FramePlan
        {
            Rgba = (byte[])last.Rgba.Clone(),
            DurationMs = rest,
            Dispose = WebpAnimationDispose.None,
            X = 0,
            Y = 0,
            W = 1,
            H = 1,
            NoBlend = false,
            Chunks = sub.ToArray(),
            UseLossless = true,
            IsSynthetic = true,
        });
    }

    /// <summary>矩形内所有像素是否都能用规范混合公式精确还原为目标值。</summary>
    private static bool CanBlendExactly(byte[] target, byte[] state, int canvasWidth,
        int x, int y, int w, int h)
    {
        for (int row = 0; row < h; row++)
        {
            int baseIndex = ((y + row) * canvasWidth + x) * 4;
            for (int col = 0; col < w; col++)
            {
                int o = baseIndex + col * 4;
                int alpha = target[o + 3];
                if (alpha == 255) continue;
                if (alpha == 0
                    && target[o] == state[o] && target[o + 1] == state[o + 1]
                    && target[o + 2] == state[o + 2] && target[o + 3] == state[o + 3])
                    continue;
                return false;
            }
        }
        return true;
    }

    private static bool HasTransparency(byte[] rgba, int pixelCount)
    {
        for (int i = 0; i < pixelCount; i++)
            if (rgba[i * 4 + 3] != 255) return true;
        return false;
    }

    private static void ClearRect(byte[] canvas, int canvasWidth, int x, int y, int w, int h)
    {
        for (int row = 0; row < h; row++)
            Array.Clear(canvas, ((y + row) * canvasWidth + x) * 4, w * 4);
    }

    /// <summary>一帧的编码计划：矩形、dispose/blend、子帧与关键帧字节。</summary>
    private sealed class FramePlan
    {
        public byte[] Rgba = Array.Empty<byte>();
        public int DurationMs;
        public WebpAnimationDispose Dispose;
        public int X, Y, W, H;
        public bool NoBlend;
        public byte[] Chunks = Array.Empty<byte>();
        public byte[]? KeyChunks;
        public bool IsKeyFrame;
        public bool UseLossless;
        public bool IsSynthetic;
    }
}
