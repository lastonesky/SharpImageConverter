using System;
using System.IO;
using SharpImageConverter;
using SharpImageConverter.Compression;
using SharpImageConverter.Core;
using SharpImageConverter.Formats.Bmp;
using SharpImageConverter.Formats.Jpeg;
using SharpImageConverter.Formats.Png;
using SharpImageConverter.Formats.Webp;
using SharpImageConverter.Formats.Gif;
using SharpImageConverter.Processing;
using Xunit;

namespace SharpImageConverter.Tests
{
    /// <summary>
    /// 流式转换（逐行读、逐行写）与内存守卫：产物必须与整幅编解码一致，预算不足时必须拒绝。
    /// </summary>
    [Collection(JpegSimdStateCollection.Name)]
    public class StreamingConversionTests
    {
        private static string NewTemp(string ext) => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ext);

        private static byte[] GradientRgba(int w, int h)
        {
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    rgba[o] = (byte)(x * 255 / Math.Max(1, w - 1));
                    rgba[o + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                    rgba[o + 2] = (byte)((x * 3 + y * 5) & 0xFF);
                    rgba[o + 3] = 255;
                }
            }
            return rgba;
        }

        private static byte[] GradientRgb(int w, int h)
        {
            byte[] rgba = GradientRgba(w, h);
            var rgb = new byte[w * h * 3];
            SimdHelper.PackRgbaToRgb(rgba, rgb);
            return rgb;
        }


        [Fact]
        public void StreamingConversion_PngToJpeg_ProducesDecodableImage()
        {
            int w = 64, h = 48;
            byte[] rgb = GradientRgb(w, h);
            string input = NewTemp(".png");
            string output = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, rgb);
                StreamingConversion.Convert(input, output, ImageFormatKind.Jpeg, gray: false, jpegQuality: 80);
                var decoded = Configuration.Default.LoadRgb24(output);
                Assert.Equal(w, decoded.Width);
                Assert.Equal(h, decoded.Height);
                var score = QualityMetrics.Compare(rgb, decoded.Buffer, w, h, 3);
                Assert.True(score.Psnr > 25, $"streaming JPEG 画质异常: {score}");
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void StreamingConversion_PngToProgressiveJpeg_EmitsSof2()
        {
            int w = 48, h = 32;
            string input = NewTemp(".png");
            string output = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, GradientRgb(w, h));
                StreamingConversion.Convert(input, output, ImageFormatKind.Jpeg, gray: false,
                    jpegQuality: 75, jpegSubsampling: JpegChromaSubsampling.Yuv420, jpegProgressive: true);
                byte[] bytes = File.ReadAllBytes(output);
                Assert.True(bytes.AsSpan(0, Math.Min(bytes.Length, 2048)).IndexOf(new byte[] { 0xFF, 0xC2 }) >= 0);
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Theory]
        [InlineData(JpegChromaSubsampling.Yuv420)]
        [InlineData(JpegChromaSubsampling.Yuv422)]
        [InlineData(JpegChromaSubsampling.Yuv444)]
        public void JpegRowSource_MatchesFullDecode(JpegChromaSubsampling subsampling)
        {
            int w = 800, h = 600;
            byte[] rgb = GradientRgb(w, h);
            string input = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(input))
                {
                    JpegEncoder.Write(fs, w, h, rgb, new JpegEncoderOptions(90, subsampling, keepMetadata: false));
                }
                var full = Configuration.Default.LoadRgb24(input);
                using var rows = JpegRowSource.Open(input);
                var row = new byte[rows.Width * 3];
                var actual = new byte[rows.Width * rows.Height * 3];
                for (int y = 0; y < rows.Height; y++)
                {
                    try
                    {
                        Assert.True(rows.ReadRow(row));
                    }
                    catch (Exception ex)
                    {
                        throw new Xunit.Sdk.XunitException($"读取第 {y} 行失败: {ex}");
                    }
                    row.CopyTo(actual, y * rows.Width * 3);
                }
                Assert.False(rows.ReadRow(row));
                var score = QualityMetrics.Compare(full.Buffer, actual, rows.Width, rows.Height, 3);
                // 行级路径用标量 IDCT + 线性色度上采样，与整幅 SIMD 融合路径存在舍入/边缘差异。
                Assert.True(score.Psnr > 40, $"行级 JPEG 解码与全量解码差异过大: {score}");
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
            }
        }

        [Fact]
        public void JpegRowSource_HonorsFloatingPointIdct()
        {
            // 回归：JpegRowSource 曾收下 useFloatingPointIdct 却从不透传，--stream --idct float 静默无效。
            // 4:4:4 没有色度上采样，浮点路径必须与整幅浮点解码一致。
            int w = 320, h = 240;
            byte[] rgb = GradientRgb(w, h);
            string input = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(input))
                {
                    JpegEncoder.Write(fs, w, h, rgb, new JpegEncoderOptions(90, JpegChromaSubsampling.Yuv444, keepMetadata: false));
                }

                byte[] fixedPoint = ReadAllRows(input, useFloatingPointIdct: false);
                byte[] floating = ReadAllRows(input, useFloatingPointIdct: true);
                Assert.False(fixedPoint.AsSpan().SequenceEqual(floating),
                    "浮点 IDCT 与定点 IDCT 输出完全相同 ⇒ 标志没有真正生效");

                byte[] expected = JpegDecoder.Decode(File.ReadAllBytes(input), useFloatingPointIdct: true).ToRgb24();
                Assert.True(expected.AsSpan().SequenceEqual(floating),
                    "4:4:4 的行级浮点 IDCT 与整幅浮点解码应当逐字节一致");
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
            }
        }

        [Fact]
        public void JpegRowSource_RejectsFloatingPointIdctOnSubsampled420()
        {
            // 4:2:0 的浮点路径会把 fancy 上采样换成双线性，明确拒绝而不是静默降质。
            int w = 320, h = 240;
            byte[] rgb = GradientRgb(w, h);
            string input = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(input))
                {
                    JpegEncoder.Write(fs, w, h, rgb, new JpegEncoderOptions(90, JpegChromaSubsampling.Yuv420, keepMetadata: false));
                }
                Assert.Throws<NotSupportedException>(() => JpegRowSource.Open(input, useFloatingPointIdct: true));
                using var rows = JpegRowSource.Open(input);   // 整数 IDCT 照旧可用
                Assert.Equal(w, rows.Width);
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
            }
        }

        private static byte[] ReadAllRows(string path, bool useFloatingPointIdct)
        {
            using var rows = JpegRowSource.Open(path, useFloatingPointIdct);
            var row = new byte[rows.Width * 3];
            var all = new byte[rows.Width * rows.Height * 3];
            for (int y = 0; y < rows.Height; y++)
            {
                Assert.True(rows.ReadRow(row));
                row.CopyTo(all, y * rows.Width * 3);
            }
            Assert.False(rows.ReadRow(row));
            return all;
        }

        [Fact]
        public void StreamingConversion_PreservesPngAlpha()
        {
            int w = 41, h = 27;
            byte[] rgba = GradientRgba(w, h);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    rgba[(y * w + x) * 4 + 3] = (byte)(x * 255 / (w - 1));
                }
            }
            string input = NewTemp(".png");
            string output = NewTemp(".png");
            try
            {
                using (var fs = File.Create(input)) PngWriter.WriteRgba(fs, w, h, rgba);
                StreamingConversion.Convert(input, output, ImageFormatKind.Png, gray: false);
                var expected = Configuration.Default.LoadRgba32(input);
                var actual = Configuration.Default.LoadRgba32(output);
                Assert.Equal(expected.Buffer, actual.Buffer);
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void StreamingConversion_PngToGif_ProducesValidGif()
        {
            int w = 41, h = 27;
            string input = NewTemp(".png");
            string output = NewTemp(".gif");
            try
            {
                using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, GradientRgb(w, h));
                StreamingConversion.Convert(input, output, ImageFormatKind.Gif, gray: false);
                Assert.True(MemoryGuard.TryReadDimensions(output, ImageFormatKind.Gif, out int ow, out int oh));
                Assert.Equal((w, h), (ow, oh));
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void WebpRowSource_MatchesFullDecode()
        {
            int w = 41, h = 27;
            byte[] rgba = GradientRgba(w, h);
            string input = NewTemp(".webp");
            try
            {
                using (var fs = File.Create(input))
                {
                    new WebpEncoderAdapterRgba { Options = new WebpEncoderOptions(90f, WebpConcurrencyStrategy.Parallel) }
                        .EncodeRgba32(fs, new Image<Rgba32>(w, h, rgba));
                }
                var full = Configuration.Default.LoadRgba32(input);
                using var rows = new WebpRowSource(input);
                Assert.Equal(full.Width, rows.Width);
                Assert.Equal(full.Height, rows.Height);
                var row = new byte[rows.Width * 4];
                for (int y = 0; y < rows.Height; y++)
                {
                    Assert.True(rows.ReadRow(row));
                    for (int x = 0; x < rows.Width; x++)
                    {
                        int e = (y * rows.Width + x) * 4;
                        int a = x * rows.Channels;
                        if (full.Buffer[e] != row[a] || full.Buffer[e + 1] != row[a + 1] || full.Buffer[e + 2] != row[a + 2])
                        {
                            throw new Xunit.Sdk.XunitException(
                                $"y={y} x={x} channels={rows.Channels} full=({full.Buffer[e]},{full.Buffer[e + 1]},{full.Buffer[e + 2]}) " +
                                $"row=({row[a]},{row[a + 1]},{row[a + 2]}) firstRowBytes={BitConverter.ToString(row, 0, Math.Min(16, row.Length))}");
                        }
                    }
                }
                Assert.False(rows.ReadRow(row));
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
            }
        }

        [Theory]
        [InlineData(".png", ".bmp")]
        [InlineData(".bmp", ".png")]
        [InlineData(".png", ".png")]
        [InlineData(".webp", ".png")]
        [InlineData(".gif", ".png")]
        public void StreamingConversion_MatchesSourcePixels(string sourceExt, string targetExt)
        {
            int w = 41, h = 27;
            byte[] rgb = GradientRgb(w, h);
            byte[] rgba = GradientRgba(w, h);
            string input = NewTemp(sourceExt);
            string output = NewTemp(targetExt);
            try
            {
                switch (sourceExt)
                {
                    case ".png":
                        using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, rgb);
                        break;
                    case ".bmp":
                        using (var fs = File.Create(input)) BmpWriter.Write24(fs, w, h, rgb);
                        break;
                    case ".webp":
                        using (var fs = File.Create(input))
                        {
                            new WebpEncoderAdapterRgba { Options = new WebpEncoderOptions(90f, WebpConcurrencyStrategy.Parallel) }
                                .EncodeRgba32(fs, new Image<Rgba32>(w, h, rgba));
                        }
                        break;
                    case ".gif":
                        {
                            using var fs = File.Create(input);
                            new GifEncoderAdapter().EncodeRgb24(fs, new Image<Rgb24>(w, h, rgb));
                            break;
                        }
                    case ".jpg":
                        using (var fs = File.Create(input))
                        {
                            JpegEncoder.Write(fs, w, h, rgb, new JpegEncoderOptions(90, JpegChromaSubsampling.Yuv420, keepMetadata: false));
                        }
                        break;
                }

                StreamingConversion.Convert(input, output, ImageOptimizer.DetectKindByExtension(targetExt), gray: false);

                var expected = Configuration.Default.LoadRgba32(input);
                var actual = Configuration.Default.LoadRgba32(output);
                Assert.Equal(expected.Width, actual.Width);
                Assert.Equal(expected.Height, actual.Height);
                for (int i = 0; i < expected.Buffer.Length; i += 4)
                {
                    if (expected.Buffer[i] != actual.Buffer[i]
                        || expected.Buffer[i + 1] != actual.Buffer[i + 1]
                        || expected.Buffer[i + 2] != actual.Buffer[i + 2]
                        || (targetExt == ".png" && expected.Buffer[i + 3] != actual.Buffer[i + 3]))
                    {
                        throw new Xunit.Sdk.XunitException(
                            $"first mismatch at pixel {i / 4} (x={i / 4 % w}, y={i / 4 / w}): " +
                            $"exp=({expected.Buffer[i]},{expected.Buffer[i + 1]},{expected.Buffer[i + 2]},{expected.Buffer[i + 3]}) " +
                            $"act=({actual.Buffer[i]},{actual.Buffer[i + 1]},{actual.Buffer[i + 2]},{actual.Buffer[i + 3]})");
                    }
                }
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void TryReadDimensions_ReadsAllSupportedHeaders()
        {
            int w = 37, h = 23;
            byte[] rgb = GradientRgb(w, h);
            byte[] rgba = GradientRgba(w, h);

            string png = NewTemp(".png");
            string jpg = NewTemp(".jpg");
            string bmp = NewTemp(".bmp");
            string webp = NewTemp(".webp");
            string gif = NewTemp(".gif");
            try
            {
                using (var fs = File.Create(png)) PngWriter.Write(fs, w, h, rgb);
                using (var fs = File.Create(jpg))
                {
                    JpegEncoder.Write(fs, w, h, rgb, new JpegEncoderOptions(70, JpegChromaSubsampling.Yuv420, keepMetadata: false));
                }
                using (var fs = File.Create(bmp)) BmpWriter.Write24(fs, w, h, rgb);
                using (var fs = File.Create(webp))
                {
                    new WebpEncoderAdapterRgba { Options = new WebpEncoderOptions(60f, WebpConcurrencyStrategy.Parallel) }
                        .EncodeRgba32(fs, new Image<Rgba32>(w, h, rgba));
                }
                File.WriteAllBytes(gif, MinimalGif(w, h));

                Assert.True(MemoryGuard.TryReadDimensions(png, ImageFormatKind.Png, out int pw, out int ph));
                Assert.Equal((w, h), (pw, ph));
                Assert.True(MemoryGuard.TryReadDimensions(jpg, ImageFormatKind.Jpeg, out int jw, out int jh));
                Assert.Equal((w, h), (jw, jh));
                Assert.True(MemoryGuard.TryReadDimensions(bmp, ImageFormatKind.Bmp, out int bw, out int bh));
                Assert.Equal((w, h), (bw, bh));
                Assert.True(MemoryGuard.TryReadDimensions(webp, ImageFormatKind.Webp, out int ww, out int wh));
                Assert.Equal((w, h), (ww, wh));
                Assert.True(MemoryGuard.TryReadDimensions(gif, ImageFormatKind.Gif, out int gw, out int gh, out int gf));
                Assert.Equal((w, h), (gw, gh));
                Assert.Equal(1, gf);
            }
            finally
            {
                foreach (string p in new[] { png, jpg, bmp, webp, gif })
                {
                    if (File.Exists(p)) File.Delete(p);
                }
            }
        }

        [Fact]
        public void Optimize_RefusesWhenBudgetTooSmall()
        {
            int w = 64, h = 48;
            string input = NewTemp(".png");
            string output = NewTemp(".png");
            try
            {
                using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, GradientRgb(w, h));

                var result = ImageOptimizer.Optimize(input, output, new OptimizeOptions { MemoryLimitBytes = 1 });
                Assert.True(result.KeptOriginal);
                Assert.Contains("内存", result.Reason);
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void Optimize_DisableMemoryGuard_BypassesRefusal()
        {
            int w = 64, h = 48;
            string input = NewTemp(".png");
            string output = NewTemp(".png");
            try
            {
                using (var fs = File.Create(input)) PngWriter.Write(fs, w, h, GradientRgb(w, h));

                var result = ImageOptimizer.Optimize(input, output, new OptimizeOptions
                {
                    MemoryLimitBytes = 1,
                    DisableMemoryGuard = true,
                });
                Assert.False(result.KeptOriginal);
                Assert.True(File.Exists(output));
            }
            finally
            {
                if (File.Exists(input)) File.Delete(input);
                if (File.Exists(output)) File.Delete(output);
            }
        }

        [Fact]
        public void CheckPlain_Jpeg_EstimatesFusedStreamingLowerThanFullRows()
        {
            int w = 256, h = 256;
            string jpg = NewTemp(".jpg");
            try
            {
                using (var fs = File.Create(jpg))
                {
                    JpegEncoder.Write(fs, w, h, GradientRgb(w, h), new JpegEncoderOptions(95, JpegChromaSubsampling.Yuv422, keepMetadata: false));
                }

                long fullRows = MemoryGuard.EstimateStreamingPlainBytes(
                    ImageFormatKind.Jpeg, ImageFormatKind.Png, 10000, 10000, 1);
                long fused = MemoryGuard.EstimateStreamingPlainBytes(
                    ImageFormatKind.Jpeg, ImageFormatKind.Png, 10000, 10000, 1, jpegFusedRow: true);
                Assert.True(fused < fullRows);

                var ok = MemoryGuard.CheckPlain(ImageFormatKind.Jpeg, ImageFormatKind.Png, jpg, long.MaxValue / 2);
                Assert.Equal(MemoryGuard.Action.Ok, ok.Action);
                var refused = MemoryGuard.CheckPlain(ImageFormatKind.Jpeg, ImageFormatKind.Png, jpg, 1);
                Assert.Equal(MemoryGuard.Action.Refuse, refused.Action);
            }
            finally
            {
                if (File.Exists(jpg)) File.Delete(jpg);
            }
        }

        [Fact]
        public void CheckPlain_WebpPolicyPixelLimit_FallsBackToStreaming()
        {
            // 只写 RIFF + VP8 帧：内存预检只读文件头宽高（8000×9000 = 7200 万像素），
            // 超出 WebpDecoder.MaxDecodedPixels 默认 6400 万，但远低于数组表示边界。
            int w = 8000, h = 9000;
            byte[] header =
            [
                (byte)'R', (byte)'I', (byte)'F', (byte)'F',
                22, 0, 0, 0,
                (byte)'W', (byte)'E', (byte)'B', (byte)'P',
                (byte)'V', (byte)'P', (byte)'8', (byte)' ',
                10, 0, 0, 0,
                0x00, 0x00, 0x00,             // 帧标记（关键帧）
                0x9D, 0x01, 0x2A,             // 起始码
                (byte)(w & 0xFF), (byte)((w >> 8) & 0xFF),
                (byte)(h & 0xFF), (byte)((h >> 8) & 0xFF),
            ];
            string webp = NewTemp(".webp");
            try
            {
                File.WriteAllBytes(webp, header);

                // 预算给足：以前会放行整幅解码、随后被 64 MP 像素上限拒绝；
                // 现在预检按 WebP 实际上限判定，直接切到流式。
                var streaming = MemoryGuard.CheckPlain(ImageFormatKind.Webp, ImageFormatKind.Png, webp, long.MaxValue / 4);
                Assert.Equal(MemoryGuard.Action.UseStreaming, streaming.Action);
                Assert.Contains("WebP 解码像素上限", streaming.Reason, StringComparison.Ordinal);

                // 目标 WebP 需要整幅输入：必须直接拒绝，而不是先挑流式再失败。
                var refused = MemoryGuard.CheckPlain(ImageFormatKind.Webp, ImageFormatKind.Webp, webp, long.MaxValue / 4);
                Assert.Equal(MemoryGuard.Action.Refuse, refused.Action);
                Assert.Contains("超出单幅解码上限", refused.Reason, StringComparison.Ordinal);
            }
            finally
            {
                if (File.Exists(webp)) File.Delete(webp);
            }
        }

        [Fact]
        public void CheckPlain_OversizePixels_PrefersStreamingOnlyWhenTargetSupportsIt()
        {
            string png = NewTemp(".png");
            try
            {
                // 只写签名 + IHDR：内存预检只需要文件头，不需要可解码的像素数据。
                byte[] header =
                [
                    0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                    0x00, 0x00, 0x00, 0x0D,
                    (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                    0x00, 0x00, 0x9C, 0x40, 0x00, 0x00, 0x61, 0xA8, // 40000×25000
                    0x08, 0x02, 0x00, 0x00, 0x00,
                    0x00, 0x00, 0x00, 0x00
                ];
                File.WriteAllBytes(png, header);

                // 预算给足，但 10 亿像素超出单幅解码上限（≈7.15 亿 RGB）：应选流式而不是放行整幅解码。
                var streaming = MemoryGuard.CheckPlain(ImageFormatKind.Png, ImageFormatKind.Png, png, long.MaxValue / 4);
                Assert.Equal(MemoryGuard.Action.UseStreaming, streaming.Action);

                // 目标不支持逐行编码（WebP 需要整幅输入）：必须直接拒绝，而不是先挑流式再失败。
                var refused = MemoryGuard.CheckPlain(ImageFormatKind.Png, ImageFormatKind.Webp, png, long.MaxValue / 4);
                Assert.Equal(MemoryGuard.Action.Refuse, refused.Action);
                Assert.Contains("超出单幅解码上限", refused.Reason);
            }
            finally
            {
                if (File.Exists(png)) File.Delete(png);
            }
        }

        private static byte[] MinimalGif(int w, int h)
        {
            using var ms = new MemoryStream();
            ms.Write("GIF89a"u8);
            ms.WriteByte((byte)(w & 0xFF));
            ms.WriteByte((byte)(w >> 8));
            ms.WriteByte((byte)(h & 0xFF));
            ms.WriteByte((byte)(h >> 8));
            ms.WriteByte(0x80); // global color table, 2 entries
            ms.WriteByte(0);
            ms.WriteByte(0);
            ms.Write([0, 0, 0, 255, 255, 255]);
            ms.WriteByte(0x2C); // image descriptor
            ms.Write([0, 0, 0, 0]);
            ms.WriteByte((byte)(w & 0xFF));
            ms.WriteByte((byte)(w >> 8));
            ms.WriteByte((byte)(h & 0xFF));
            ms.WriteByte((byte)(h >> 8));
            ms.WriteByte(0);
            ms.WriteByte(2);
            ms.WriteByte(2);
            ms.Write([0x44, 0x01]);
            ms.WriteByte(0);
            ms.WriteByte(0x3B);
            return ms.ToArray();
        }
    }
}
