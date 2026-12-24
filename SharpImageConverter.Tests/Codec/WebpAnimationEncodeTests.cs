using System;
using System.Linq;
using Xunit;
using SharpImageConverter.Formats.Webp;

namespace SharpImageConverter.Tests.Codec;

/// <summary>
/// 纯 C# 动图编码（VP8X + ANIM + ANMF）的输入校验与逐帧时序回归测试。
/// </summary>
public class WebpAnimationEncodeTests
{
    [Fact]
    public void FrameSizeMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            WebpAnimationWriter.Encode(
                new[] { new WebpAnimationFrameInput(new byte[10], 10) }, 8, 8, 0));
    }

    [Fact]
    public void InvalidDurationOrLoopCount_ThrowsBeforeEncoding()
    {
        byte[] frame = Solid(4, 4, 255, 0, 0, 255);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WebpAnimationWriter.Encode(
                new[] { new WebpAnimationFrameInput(frame, -1) }, 4, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WebpAnimationWriter.Encode(
                new[] { new WebpAnimationFrameInput(frame, 1 << 24) }, 4, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WebpAnimationWriter.Encode(
                new[] { new WebpAnimationFrameInput(frame, 10) }, 4, 4, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WebpAnimationWriter.Encode(
                new[] { new WebpAnimationFrameInput(frame, 10) }, 4, 4, 0x10000));
    }

    /// <summary>
    /// 红色帧后接全透明帧：透明帧恰好等于「上一帧 dispose=background 清空后的画布」，
    /// 但上一帧实际显示时画布是红色，因此绝不能把透明帧当成重复帧吞掉并合并时长。
    /// </summary>
    [Fact]
    public void TransparentFrameAfterOpaque_IsNotSwallowedAsDuplicate()
    {
        const int size = 16;
        var frames = new[]
        {
            new WebpAnimationFrameInput(Solid(size, size, 255, 0, 0, 255), 100),
            new WebpAnimationFrameInput(Solid(size, size, 0, 0, 0, 0), 500),
        };

        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, new WebpAnimationEncodeOptions(Lossless: true));
        var anim = WebpDecoder.DecodeAnimation(webp);

        Assert.Equal(2, anim.Frames.Length);
        Assert.Equal(100, anim.Frames[0].DurationMs);
        Assert.Equal(500, anim.Frames[1].DurationMs);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, anim.Frames[0].Rgba.AsSpan(0, 4).ToArray());
        Assert.All(anim.Frames[1].Rgba, b => Assert.Equal(0, b));
    }

    [Fact]
    public void IdenticalFrame_MergesDuration_AndKeepsDisplay()
    {
        const int size = 8;
        var frames = new[]
        {
            new WebpAnimationFrameInput(Solid(size, size, 10, 200, 30, 255), 100),
            new WebpAnimationFrameInput(Solid(size, size, 10, 200, 30, 255), 200),
        };

        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, new WebpAnimationEncodeOptions(Lossless: true));
        var anim = WebpDecoder.DecodeAnimation(webp);

        Assert.Single(anim.Frames);
        Assert.Equal(300, anim.Frames[0].DurationMs);
        Assert.Equal(new byte[] { 10, 200, 30, 255 }, anim.Frames[0].Rgba.AsSpan(0, 4).ToArray());
    }

    /// <summary>
    /// 相同帧合并导致时长超过 24 位上限时，会插入 1×1 全透明拆分帧；
    /// 后续仍可继续编码真实帧（此前合成帧只有 4 字节像素，后续帧处理会越界崩溃）。
    /// </summary>
    [Fact]
    public void DurationOverflowInsertSyntheticFrame_ThenRealFrame_RoundTrips()
    {
        const int size = 8;
        const int maxDuration = (1 << 24) - 1;
        var frames = new[]
        {
            new WebpAnimationFrameInput(Solid(size, size, 255, 0, 0, 255), maxDuration),
            new WebpAnimationFrameInput(Solid(size, size, 255, 0, 0, 255), 2),
            new WebpAnimationFrameInput(Solid(size, size, 0, 255, 0, 255), 100),
        };

        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, new WebpAnimationEncodeOptions(Lossless: true));
        var anim = WebpDecoder.DecodeAnimation(webp);

        Assert.Equal(3, anim.Frames.Length);
        Assert.Equal(new[] { maxDuration, 2, 100 }, anim.Frames.Select(f => f.DurationMs).ToArray());
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, anim.Frames[0].Rgba.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, anim.Frames[1].Rgba.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, anim.Frames[2].Rgba.AsSpan(0, 4).ToArray());
    }

    /// <summary>溢出拆分帧位于末尾时，关键帧候选扫描也不能越界。</summary>
    [Fact]
    public void DurationOverflowAtEnd_WithKeyFrames_RoundTrips()
    {
        const int size = 8;
        const int maxDuration = (1 << 24) - 1;
        byte[] f0 = Solid(size, size, 200, 10, 10, 255);
        byte[] f1 = Solid(size, size, 10, 200, 10, 255);
        byte[] f2 = Solid(size, size, 10, 10, 200, 255);
        var frames = new[]
        {
            new WebpAnimationFrameInput(f0, 50),
            new WebpAnimationFrameInput(f1, 50),
            new WebpAnimationFrameInput(f2, maxDuration),
            new WebpAnimationFrameInput(f2, 10),
        };

        var opts = new WebpAnimationEncodeOptions(Lossless: true, KeyFrameMin: 1, KeyFrameMax: 2);
        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, opts);
        var anim = WebpDecoder.DecodeAnimation(webp);

        Assert.Equal(4, anim.Frames.Length);
        Assert.Equal(new[] { 50, 50, maxDuration, 10 }, anim.Frames.Select(f => f.DurationMs).ToArray());
        Assert.Equal(new byte[] { 10, 10, 200, 255 }, anim.Frames[^1].Rgba.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public void KeyFrameWindow_Lossless_RoundTripsEveryFrame()
    {
        const int size = 16;
        byte[][] canvases = Enumerable.Range(0, 6).Select(i =>
        {
            var rgba = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int o = (y * size + x) * 4;
                    rgba[o] = (byte)(x * 16 + i * 7);
                    rgba[o + 1] = (byte)(y * 16 + i * 3);
                    rgba[o + 2] = (byte)(i * 40);
                    rgba[o + 3] = 255;
                }
            }
            return rgba;
        }).ToArray();

        var frames = canvases.Select((c, i) => new WebpAnimationFrameInput(c, 20 + i)).ToArray();
        var opts = new WebpAnimationEncodeOptions(Lossless: true, KeyFrameMin: 1, KeyFrameMax: 3);
        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, opts);
        var anim = WebpDecoder.DecodeAnimation(webp);

        WebpAnimationFrameInput[] effective = frames;
        if (anim.Frames.Length != frames.Length)
        {
            // 差集编码理论上每帧都不同，不应触发相同帧合并。
            Assert.Fail($"期望 {frames.Length} 帧，实际 {anim.Frames.Length} 帧");
        }
        for (int i = 0; i < effective.Length; i++)
        {
            Assert.Equal(effective[i].DurationMs, anim.Frames[i].DurationMs);
            Assert.Equal(effective[i].Rgba, anim.Frames[i].Rgba);
        }
    }

    [Fact]
    public void AllowMixed_TriesBothCodecsAndRoundTrips()
    {
        const int size = 24;
        var frames = new[]
        {
            new WebpAnimationFrameInput(TwoColor(size), 40),
            new WebpAnimationFrameInput(Gradient(size, 60), 50),
            new WebpAnimationFrameInput(Gradient(size, 220), 60),
        };

        var opts = new WebpAnimationEncodeOptions(Lossless: false, Quality: 80f, AllowMixed: true);
        byte[] webp = WebpAnimationWriter.Encode(frames, size, size, 0, opts);
        var anim = WebpDecoder.DecodeAnimation(webp);

        Assert.Equal(size, anim.CanvasWidth);
        Assert.Equal(size, anim.CanvasHeight);
        Assert.Equal(3, anim.Frames.Length);
        Assert.Equal(40, anim.Frames[0].DurationMs);
        Assert.Equal(50, anim.Frames[1].DurationMs);
        Assert.Equal(60, anim.Frames[2].DurationMs);
        // 第一帧只有 2 色，按 allow_mixed 启发式走无损，应逐字节还原。
        Assert.Equal(frames[0].Rgba, anim.Frames[0].Rgba);
    }

    private static byte[] Solid(int w, int h, byte r, byte g, byte b, byte a)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            buf[i * 4] = r;
            buf[i * 4 + 1] = g;
            buf[i * 4 + 2] = b;
            buf[i * 4 + 3] = a;
        }
        return buf;
    }

    private static byte[] TwoColor(int size)
    {
        var buf = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            bool even = (i & 1) == 0;
            buf[i * 4] = even ? (byte)255 : (byte)0;
            buf[i * 4 + 1] = even ? (byte)0 : (byte)255;
            buf[i * 4 + 2] = 0;
            buf[i * 4 + 3] = 255;
        }
        return buf;
    }

    private static byte[] Gradient(int size, int colors)
    {
        var buf = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            int c = i % colors;
            buf[i * 4] = (byte)((c * 37) & 0xff);
            buf[i * 4 + 1] = (byte)((c * 73 + 11) & 0xff);
            buf[i * 4 + 2] = (byte)((c * 19 + 5) & 0xff);
            buf[i * 4 + 3] = 255;
        }
        return buf;
    }
}
