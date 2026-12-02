using System;
using SharpImageConverter.Core;
using SharpImageConverter;
using SharpImageConverter.Compression;
using System.IO;
using System.IO.Compression;

namespace SharpImageConverter.Formats.Png
{
    /// <summary>
    /// PNG 解码适配器（RGB24）。
    /// </summary>
    public sealed class PngDecoderAdapter : IImageDecoder
    {
        /// <summary>
        /// 解码 PNG 为 Rgb24 图像
        /// </summary>
        /// <param name="path">输入文件路径</param>
        /// <returns>Rgb24 图像</returns>
        public Image<Rgb24> DecodeRgb24(string path)
        {
            var dec = new PngDecoder();
            var rgb = dec.DecodeToRGB(path);
            return new Image<Rgb24>(dec.Width, dec.Height, rgb, dec.Metadata);
        }

        /// <summary>
        /// 解码 PNG 流为 Rgb24 图像
        /// </summary>
        /// <param name="stream">输入流</param>
        /// <returns>Rgb24 图像</returns>
        public Image<Rgb24> DecodeRgb24(Stream stream)
        {
            var dec = new PngDecoder();
            var rgb = dec.DecodeToRGB(stream);
            return new Image<Rgb24>(dec.Width, dec.Height, rgb, dec.Metadata);
        }
    }

    /// <summary>
    /// PNG 解码适配器（RGBA32）。
    /// </summary>
    public sealed class PngDecoderAdapterRgba : IImageDecoderRgba
    {
        /// <summary>
        /// 解码 PNG 为 Rgba32 图像
        /// </summary>
        /// <param name="path">输入文件路径</param>
        /// <returns>Rgba32 图像</returns>
        public Image<Rgba32> DecodeRgba32(string path)
        {
            var dec = new PngDecoder();
            var rgba = dec.DecodeToRGBA(path);
            return new Image<Rgba32>(dec.Width, dec.Height, rgba, dec.Metadata);
        }

        /// <summary>
        /// 解码 PNG 流为 Rgba32 图像
        /// </summary>
        /// <param name="stream">输入流</param>
        /// <returns>Rgba32 图像</returns>
        public Image<Rgba32> DecodeRgba32(Stream stream)
        {
            var dec = new PngDecoder();
            var rgba = dec.DecodeToRGBA(stream);
            return new Image<Rgba32>(dec.Width, dec.Height, rgba, dec.Metadata);
        }
    }

    /// <summary>
    /// PNG 编码适配器（RGB24）。
    /// </summary>
    public sealed class PngEncoderAdapter : IImageEncoder
    {
        /// <summary>
        /// 保存 Rgb24 图像为 PNG 文件
        /// </summary>
        /// <param name="path">输出路径</param>
        /// <param name="image">Rgb24 图像</param>
        public void EncodeRgb24(string path, Image<Rgb24> image)
        {
            PngWriter.Write(path, image.Width, image.Height, image.Buffer, image.Metadata);
        }

        /// <summary>
        /// 保存 Rgb24 图像为 PNG 流
        /// </summary>
        /// <param name="stream">输出流</param>
        /// <param name="image">Rgb24 图像</param>
        public void EncodeRgb24(Stream stream, Image<Rgb24> image)
        {
            PngWriter.Write(stream, image.Width, image.Height, image.Buffer, image.Metadata);
        }

        /// <summary>
        /// 按调用方选项写入 PNG，不读任何进程级可变状态（并发安全）。
        /// </summary>
        public void EncodeRgb24(Stream stream, Image<Rgb24> image, SaveOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var o = options.Png ?? new PngSaveOptions();
            var filter = o.Filter ?? PngFilterMode.Up;
            var level = o.CompressionLevel ?? CompressionLevel.Optimal;
            switch (o.ColorType ?? PngColorTypeMode.Auto)
            {
                case PngColorTypeMode.Auto:
                case PngColorTypeMode.Truecolor:
                    PngWriter.Write(stream, image.Width, image.Height, image.Buffer, image.Metadata, filter, level);
                    return;
                case PngColorTypeMode.Grayscale:
                    PngWriter.WriteGray(stream, image.Width, image.Height, ToGray8(image.Buffer), image.Metadata, filter, level);
                    return;
                case PngColorTypeMode.Palette:
                    WritePalette(stream, image.Width, image.Height, ToRgba(image.Buffer), image.Metadata, o, filter, level);
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options), "不支持的 PNG 颜色类型");
            }
        }

        internal static byte[] ToGray8(byte[] rgb)
        {
            var copy = (byte[])rgb.Clone();
            SimdHelper.GrayscaleRgb24InPlace(copy);
            var gray = GC.AllocateUninitializedArray<byte>(copy.Length / 3);
            for (int i = 0, p = 0; i < gray.Length; i++, p += 3) gray[i] = copy[p];
            return gray;
        }

        internal static byte[] ToRgba(byte[] rgb)
        {
            var rgba = GC.AllocateUninitializedArray<byte>(rgb.Length / 3 * 4);
            SimdHelper.ExpandRgbToRgba(rgb, rgba);
            return rgba;
        }

        internal static void WritePalette(Stream stream, int width, int height, byte[] rgba, SharpImageConverter.Metadata.ImageMetadata? metadata, PngSaveOptions o, PngFilterMode filter, CompressionLevel level)
        {
            var result = PaletteQuantizer.Quantize(rgba, width, height, new QuantizeOptions
            {
                MaxColors = o.MaxColors ?? 256,
                EnableDithering = o.EnableDithering ?? true,
            });
            PngWriter.WritePalette(stream, width, height, result.Indices, result.PaletteRgb, result.PaletteAlpha, metadata, filter, level);
        }
    }

    /// <summary>
    /// PNG 编码适配器（RGBA32）。
    /// </summary>
    public sealed class PngEncoderAdapterRgba : IImageEncoderRgba
    {
        /// <summary>
        /// 保存 Rgba32 图像为 PNG 文件
        /// </summary>
        /// <param name="path">输出路径</param>
        /// <param name="image">Rgba32 图像</param>
        public void EncodeRgba32(string path, Image<Rgba32> image)
        {
            PngWriter.WriteRgba(path, image.Width, image.Height, image.Buffer, image.Metadata);
        }

        /// <summary>
        /// 保存 Rgba32 图像为 PNG 流
        /// </summary>
        /// <param name="stream">输出流</param>
        /// <param name="image">Rgba32 图像</param>
        public void EncodeRgba32(Stream stream, Image<Rgba32> image)
        {
            PngWriter.WriteRgba(stream, image.Width, image.Height, image.Buffer, image.Metadata);
        }

        /// <summary>
        /// 按调用方选项写入 PNG，不读任何进程级可变状态（并发安全）。
        /// </summary>
        public void EncodeRgba32(Stream stream, Image<Rgba32> image, SaveOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var o = options.Png ?? new PngSaveOptions();
            var filter = o.Filter ?? PngFilterMode.Up;
            var level = o.CompressionLevel ?? CompressionLevel.Optimal;
            switch (o.ColorType ?? PngColorTypeMode.Auto)
            {
                case PngColorTypeMode.Auto:
                case PngColorTypeMode.Truecolor:
                    PngWriter.WriteRgba(stream, image.Width, image.Height, image.Buffer, image.Metadata, filter, level);
                    return;
                case PngColorTypeMode.Grayscale:
                    PngWriter.WriteGray(stream, image.Width, image.Height, ToGray8Rgba(image.Buffer), image.Metadata, filter, level);
                    return;
                case PngColorTypeMode.Palette:
                    PngEncoderAdapter.WritePalette(stream, image.Width, image.Height, image.Buffer, image.Metadata, o, filter, level);
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options), "不支持的 PNG 颜色类型");
            }
        }

        private static byte[] ToGray8Rgba(byte[] rgba)
        {
            var gray = GC.AllocateUninitializedArray<byte>(rgba.Length / 4);
            for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
            {
                gray[i] = (byte)((rgba[p] * 299 + rgba[p + 1] * 587 + rgba[p + 2] * 114) / 1000);
            }
            return gray;
        }
    }
}
