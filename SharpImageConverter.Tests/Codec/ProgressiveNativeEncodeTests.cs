using System;
using System.IO;
using SharpImageConverter.Core;
using SharpImageConverter.Formats.Jpeg;
using Xunit;

namespace SharpImageConverter.Tests.Codec;

/// <summary>原生渐进式 JPEG 编码（系数旁路）的正确性回归。</summary>
[Collection(JpegSimdStateCollection.Name)]
public class ProgressiveNativeEncodeTests
{
    [Fact]
    public void NativeProgressive_HasSof2_AndDecodesToSamePixelsAsBaseline()
    {
        var random = new Random(12345);
        var image = new Image<Rgb24>(37, 29, new byte[37 * 29 * 3]);
        random.NextBytes(image.Buffer);

        using var baselineStream = new MemoryStream();
        JpegEncoder.Encode(image, baselineStream, new JpegEncoderOptions(quality: 80, subsample420: false, keepMetadata: false, progressive: false));

        using var progressiveStream = new MemoryStream();
        JpegEncoder.Encode(image, progressiveStream, new JpegEncoderOptions(quality: 80, subsample420: false, keepMetadata: false, progressive: true));

        byte[] baseline = baselineStream.ToArray();
        byte[] progressive = progressiveStream.ToArray();

        Assert.True(HasMarker(baseline, 0xC0), "基线应为 SOF0");
        Assert.False(HasMarker(baseline, 0xC2), "基线不应有 SOF2");
        Assert.True(HasMarker(progressive, 0xC2), "渐进式应为 SOF2");
        Assert.False(HasMarker(progressive, 0xC0), "渐进式不应有 SOF0");

        var baselineDecoded = JpegDecoder.Decode(new MemoryStream(baseline), false);
        var progressiveDecoded = JpegDecoder.Decode(new MemoryStream(progressive), false);
        Assert.Equal(baselineDecoded.Width, progressiveDecoded.Width);
        Assert.Equal(baselineDecoded.Height, progressiveDecoded.Height);
        Assert.Equal(baselineDecoded.ToRgb24(), progressiveDecoded.ToRgb24());
    }

    private static bool HasMarker(byte[] jpeg, byte marker)
    {
        for (int i = 0; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == marker) return true;
        }
        return false;
    }
}
