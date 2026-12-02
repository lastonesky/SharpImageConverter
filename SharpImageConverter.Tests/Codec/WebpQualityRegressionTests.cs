using System;
using SharpImageConverter.Formats.Webp;
using Xunit;

namespace SharpImageConverter.Tests.Codec;

/// <summary>WebP 有损编码的画质护栏：平坦内容不应因分段量化过度加粗而掉 PSNR。</summary>
public class WebpQualityRegressionTests
{
    [Theory]
    [InlineData(50f)]
    [InlineData(75f)]
    public void SolidColor_Psnr_StaysCloseToLibwebp(float quality)
    {
        const int w = 256, h = 256;
        byte[] rgb = new byte[w * h * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 176; rgb[i + 1] = 96; rgb[i + 2] = 64;
        }

        var options = new WebpEncoderOptions(quality, method: 6);
        byte[] encoded = WebpCodec.EncodeRgb(rgb, w, h, options);
        byte[] decoded = WebpCodec.DecodeRgba(encoded, out int dw, out int dh);
        Assert.Equal(w, dw);
        Assert.Equal(h, dh);

        double mse = 0;
        for (int p = 0, q = 0; p < rgb.Length; p += 3, q += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = rgb[p + c] - decoded[q + c];
                mse += d * d;
            }
        }
        mse /= (w * h * 3);
        double psnr = mse <= 0 ? 100 : 10 * Math.Log10(255.0 * 255.0 / mse);

        // 平坦段 +2 时 q50 约 40.3 dB（docs/WebpEncoder.md §2）；
        // 取消过度加粗后约 42 dB。libwebp 同 q 约 49 dB，剩余差距来自色度 DC 粒度与
        // 色度模式选择（非 RD），不靠再把色度 delta 调到 -4 解决（已实测无系统性收益）。
        Assert.True(psnr >= 41.5, $"q{quality} 纯色 PSNR {psnr:F2} dB 偏低，平坦段量化可能又被加粗");
    }
}
