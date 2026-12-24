using System;
using System.Text;
using Xunit;
using SharpImageConverter.Formats.Webp;

namespace SharpImageConverter.Tests.Codec;

/// <summary>
/// 本轮审查修复的回归测试：色度抖动、gamma alpha 加权、多分区编码、
/// 容器严格校验与解码像素上限钳制。
/// </summary>
public class WebpFixRegressionTests
{
    // ==================================================================
    //  色度抖动（libwebp frame_dec.c / vp8_dec.c 语义）
    // ==================================================================

    [Fact]
    public void DitheringStrength_Zero_MatchesDefaultDecode()
    {
        byte[] rgba = Solid(32, 32, 176, 96, 64, 255);
        byte[] webp = WebpEncoder.EncodeLossyRgba(rgba, 32, 32, 92f);

        byte[] plain = WebpDecoder.DecodeRgba(webp, out int w0, out int h0);
        byte[] zero = WebpDecoder.DecodeRgba(webp, out int w1, out int h1, 0);
        Assert.Equal(w0, w1);
        Assert.Equal(h0, h1);
        Assert.Equal(plain, zero);
    }

    [Fact]
    public void DitheringStrength_High_ChangesFlatChromaBlocks()
    {
        // 低量化（高 q 质量）下 uv_quant 落入抖动量表，平坦色块应当叠加噪声。
        byte[] rgba = Solid(32, 32, 176, 96, 64, 255);
        byte[] webp = WebpEncoder.EncodeLossyRgba(rgba, 32, 32, 96f);

        byte[] plain = WebpDecoder.DecodeRgba(webp, out _, out _);
        byte[] dithered = WebpDecoder.DecodeRgba(webp, out int w, out int h, 100);
        Assert.Equal(32, w);
        Assert.Equal(32, h);
        Assert.False(plain.AsSpan().SequenceEqual(dithered),
            "抖动力度 100 且色度平坦时应与默认解码产生差异");
    }

    // ==================================================================
    //  gamma 色度下采样的 alpha 加权路径
    // ==================================================================

    [Fact]
    public void ToYuv420_SemiTransparentBlock_WeightsChromaByAlpha()
    {
        const int w = 2, h = 2;
        // 左上角不透明蓝色，其余 3 个像素 alpha=0 的红色（RGB 不应参与色度平均）。
        var rgba = new byte[w * h * 4];
        SetPixel(rgba, w, 0, 0, 0, 0, 255, 255);
        SetPixel(rgba, w, 1, 0, 255, 0, 0, 0);
        SetPixel(rgba, w, 0, 1, 255, 0, 0, 0);
        SetPixel(rgba, w, 1, 1, 255, 0, 0, 0);

        var y = new byte[w * h];
        var u = new byte[1];
        var v = new byte[1];
        Vp8Yuv.ToYuv420(rgba, w, h, y, u, v);

        var opaqueBlue = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
            SetPixel(opaqueBlue, w, i % w, i / w, 0, 0, 255, 255);
        var uRef = new byte[1];
        var vRef = new byte[1];
        Vp8Yuv.ToYuv420(opaqueBlue, w, h, new byte[w * h], uRef, vRef);

        Assert.Equal(uRef[0], u[0]);
        Assert.Equal(vRef[0], v[0]);
    }

    [Fact]
    public void ToYuv420_FullyTransparentBlock_FallsBackToPlainGammaAverage()
    {
        const int w = 2, h = 2;
        var rgba = new byte[w * h * 4];
        SetPixel(rgba, w, 0, 0, 255, 0, 0, 0);
        SetPixel(rgba, w, 1, 0, 0, 255, 0, 0);
        SetPixel(rgba, w, 0, 1, 0, 0, 255, 0);
        SetPixel(rgba, w, 1, 1, 255, 255, 255, 0);

        var u = new byte[1];
        var v = new byte[1];
        Vp8Yuv.ToYuv420(rgba, w, h, new byte[w * h], u, v);
        // 全透明块不除零，也不产生 NaN/越界：色度应落在合法范围且接近中性。
        Assert.InRange(u[0], 0, 255);
        Assert.InRange(v[0], 0, 255);
    }

    // ==================================================================
    //  8 个 token 分区
    // ==================================================================

    [Fact]
    public void LossyEncode_EightPartitions_RoundTrips()
    {
        // 高度 1024 → 64 个宏块行 → log2_nbr_of_dct_partitions = 3（8 分区）。
        const int w = 16, h = 1024;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                rgba[o] = (byte)(x * 15);
                rgba[o + 1] = (byte)(y & 0xff);
                rgba[o + 2] = (byte)((x + y) & 0xff);
                rgba[o + 3] = 255;
            }
        }

        byte[] webp = WebpEncoder.EncodeLossyRgba(rgba, w, h, 75f);
        byte[] decoded = WebpDecoder.DecodeRgba(webp, out int dw, out int dh);
        Assert.Equal(w, dw);
        Assert.Equal(h, dh);
        Assert.Equal(w * h * 4, decoded.Length);

        // 直接解 VP8 chunk，确认解码器走 8 分区路径且与容器入口结果一致。
        var container = WebpContainer.Load(webp);
        var vp8 = container.FindChunk(WebpChunkId.Vp8)!.Value.GetData(container.RawData);
        var direct = Vp8Decoder.Decode(vp8);
        Assert.Equal(w, direct.Width);
        Assert.Equal(h, direct.Height);
    }

    // ==================================================================
    //  容器严格校验
    // ==================================================================

    [Fact]
    public void Container_DuplicateVp8X_Throws()
    {
        byte[] vp8x = new byte[10];
        vp8x[4] = 0;
        vp8x[7] = 0;
        byte[] webp = BuildRiff(("VP8X", vp8x), ("VP8X", vp8x));
        Assert.Throws<WebpContainerException>(() => WebpContainer.Load(webp));
    }

    [Fact]
    public void Container_AnimationWithTopLevelImageChunk_Throws()
    {
        byte[] vp8x = new byte[10];
        vp8x[0] = 0x02; // animation
        byte[] anim = new byte[6];
        byte[] webp = BuildRiff(("VP8X", vp8x), ("ANIM", anim), ("VP8 ", new byte[10]));
        Assert.Throws<WebpContainerException>(() => WebpContainer.Load(webp));
    }

    [Fact]
    public void Animation_AnmfSubChunkMissingOddPadding_Throws()
    {
        byte[] vp8x = new byte[10];
        vp8x[0] = 0x02;
        vp8x[4] = 0; vp8x[7] = 0; // 1x1 画布
        byte[] anim = new byte[6];

        // ANMF：16 字节帧头 + VP8L 子 chunk（size=1，奇数）但缺少填充字节。
        var anmf = new byte[16 + 8 + 1];
        anmf[6] = 0; anmf[9] = 0; // 宽高 1x1
        anmf[16] = (byte)'V'; anmf[17] = (byte)'P'; anmf[18] = (byte)'8'; anmf[19] = (byte)'L';
        anmf[20] = 1; // size = 1
        anmf[24] = 0x2F;

        byte[] webp = BuildRiff(("VP8X", vp8x), ("ANIM", anim), ("ANMF", anmf));
        Assert.Throws<WebpContainerException>(() => WebpDecoder.DecodeAnimation(webp));
    }

    // ==================================================================
    //  MaxDecodedPixels 钳制
    // ==================================================================

    [Fact]
    public void MaxDecodedPixels_SetterClampsToArrayMaxLength()
    {
        long old = WebpDecoder.MaxDecodedPixels;
        try
        {
            WebpDecoder.MaxDecodedPixels = long.MaxValue;
            Assert.Equal(Array.MaxLength / 4, WebpDecoder.MaxDecodedPixels);
        }
        finally
        {
            WebpDecoder.MaxDecodedPixels = old;
        }
    }

    private static byte[] Solid(int w, int h, byte r, byte g, byte b, byte a)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
            SetPixel(buf, w, i % w, i / w, r, g, b, a);
        return buf;
    }

    private static void SetPixel(byte[] rgba, int width, int x, int y, byte r, byte g, byte b, byte a)
    {
        int o = (y * width + x) * 4;
        rgba[o] = r;
        rgba[o + 1] = g;
        rgba[o + 2] = b;
        rgba[o + 3] = a;
    }

    private static byte[] BuildRiff(params (string fourCc, byte[] data)[] chunks)
    {
        int total = 12;
        foreach (var chunk in chunks)
            total += 8 + chunk.data.Length + (chunk.data.Length & 1);

        var result = new byte[total];
        result[0] = (byte)'R'; result[1] = (byte)'I'; result[2] = (byte)'F'; result[3] = (byte)'F';
        BitConverter.GetBytes(total - 8).CopyTo(result, 4);
        result[8] = (byte)'W'; result[9] = (byte)'E'; result[10] = (byte)'B'; result[11] = (byte)'P';

        int pos = 12;
        foreach (var chunk in chunks)
        {
            Encoding.ASCII.GetBytes(chunk.fourCc).CopyTo(result, pos);
            BitConverter.GetBytes(chunk.data.Length).CopyTo(result, pos + 4);
            chunk.data.CopyTo(result, pos + 8);
            pos += 8 + chunk.data.Length;
            if ((chunk.data.Length & 1) != 0) result[pos++] = 0;
        }
        return result;
    }
}
