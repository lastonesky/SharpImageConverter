using System.IO.Compression;
using SharpImageConverter.Formats.Gif;
using SharpImageConverter.Formats.Jpeg;
using SharpImageConverter.Formats.Png;

namespace SharpImageConverter.Core
{
    /// <summary>
    /// 保存选项：**只在需要覆盖已注册编码器的默认值时**提供对应项，未设置的项沿用编码器自身的设置。
    /// </summary>
    /// <remarks>
    /// 选项按调用传入、不写回注册表里的编码器实例——<see cref="Configuration.Default"/> 是进程级单例，
    /// 改它的属性会让并发保存互相踩（这正是 <see cref="JpegEncoderAdapter.Quality"/> 这类
    /// 可变属性的老问题）。因此本类型刻意保持"参数包"形态。
    /// </remarks>
    public sealed class SaveOptions
    {
        /// <summary>
        /// JPEG 参数（质量 / 子采样 / 是否保留元数据 / 优化 Huffman / trellis 量化）。
        /// </summary>
        /// <remarks>
        /// 为 null 时使用已注册 JPEG 编码器的当前设置（默认 q75、4:2:0、保留元数据）。
        /// 目标是 JPEG 以外的格式时该字段被忽略。
        /// </remarks>
        public JpegEncoderOptions? Jpeg { get; set; }

        /// <summary>
        /// WebP 有损质量（0-100）。为 null 时使用已注册 WebP 编码器的当前设置（默认 75）。
        /// </summary>
        public float? WebpQuality { get; set; }

        /// <summary>是否输出无损 WebP（VP8L）；为 null 时沿用编码器设置。</summary>
        public bool? WebpLossless { get; set; }

        /// <summary>
        /// PNG 参数（行滤波策略 / Deflate 压缩级别）。
        /// 为 null 时使用 <see cref="PngFilterMode.Up"/> + <see cref="CompressionLevel.Optimal"/>。
        /// </summary>
        public PngSaveOptions? Png { get; set; }

        /// <summary>
        /// GIF 参数（量化器 / 抖动）。
        /// 为 null 时沿用已注册 GIF 编码器的当前设置。
        /// </summary>
        public GifSaveOptions? Gif { get; set; }

        /// <summary>
        /// BMP 参数（输出位深）。为 null 时输出 24bpp。
        /// </summary>
        public BmpSaveOptions? Bmp { get; set; }

        /// <summary>
        /// 复制一份选项，避免调用方在保存过程中继续改同一个实例。
        /// </summary>
        /// <returns>浅拷贝；各子选项对象仍共享引用</returns>
        public SaveOptions Clone() => (SaveOptions)MemberwiseClone();
    }

    /// <summary>
    /// PNG 写出时的颜色类型策略。
    /// </summary>
    public enum PngColorTypeMode
    {
        /// <summary>自动（RGB24 写真彩色，RGBA32 有 alpha 写真彩+alpha，全不透明降真彩色）。</summary>
        Auto = 0,
        /// <summary>灰度（颜色类型 0）。RGB24 会先转灰度。</summary>
        Grayscale = 1,
        /// <summary>真彩色（颜色类型 2）。</summary>
        Truecolor = 2,
        /// <summary>索引色（颜色类型 3），用 <see cref="PngSaveOptions.MaxColors"/> 量化。</summary>
        Palette = 3,
    }

    /// <summary>
    /// PNG 编码参数。所有字段为 null 时取默认值。
    /// </summary>
    public sealed class PngSaveOptions
    {
        /// <summary>行滤波策略；默认 <see cref="PngFilterMode.Up"/>（速度最快）。</summary>
        public PngFilterMode? Filter { get; set; }

        /// <summary>Deflate 压缩级别；默认 <see cref="CompressionLevel.Optimal"/>。</summary>
        public CompressionLevel? CompressionLevel { get; set; }

        /// <summary>颜色类型；默认 <see cref="PngColorTypeMode.Auto"/>。</summary>
        public PngColorTypeMode? ColorType { get; set; }

        /// <summary>索引色调色板颜色上限（2-256），仅 <see cref="PngColorTypeMode.Palette"/> 有效；默认 256。</summary>
        public int? MaxColors { get; set; }

        /// <summary>索引色量化是否启用 Floyd–Steinberg 抖动；默认 true。</summary>
        public bool? EnableDithering { get; set; }
    }

    /// <summary>
    /// GIF 编码参数。所有字段为 null 时沿用编码器默认。
    /// </summary>
    public sealed class GifSaveOptions
    {
        /// <summary>是否启用抖动；默认 true。</summary>
        public bool? EnableDithering { get; set; }

        /// <summary>量化方案；默认 <see cref="GifQuantizerKind.OctreeBayer"/>。</summary>
        public GifQuantizerKind? QuantizerKind { get; set; }

        /// <summary>Bayer 抖动幅度；默认 8。</summary>
        public int? DitherStrength { get; set; }
    }

    /// <summary>
    /// BMP 编码参数。
    /// </summary>
    public sealed class BmpSaveOptions
    {
        /// <summary>
        /// 输出位深：8（灰度）或 24（RGB），默认 24。
        /// 只有 <see cref="Image{Rgb24}"/> 支持 8bpp（先转灰度再写）；RGBA32 恒为 24bpp。
        /// </summary>
        public int? BitsPerPixel { get; set; }
    }
}
