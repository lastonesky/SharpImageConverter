namespace SharpImageConverter.Metadata
{
    /// <summary>
    /// 表示 ImageMetadata。
    /// </summary>
    public sealed class ImageMetadata
    {
        /// <summary>
        /// 获取或设置 Orientation。
        /// </summary>
        public int Orientation { get; set; } = 1;

        /// <summary>
        /// 获取或设置 ExifRaw。
        /// </summary>
        public byte[]? ExifRaw { get; set; }
        /// <summary>
        /// 获取或设置 Exif。
        /// </summary>
        public ExifMetadata? Exif { get; set; }

        /// <summary>
        /// XMP 原始 XML 字节（容器内原样保存，重编码时透传）。
        /// </summary>
        public byte[]? XmpRaw { get; set; }

        /// <summary>
        /// XMP 的可查询字段（由 <see cref="XmpRaw"/> 解析出的少量常用项）。
        /// 修改这些字段不会改写 <see cref="XmpRaw"/>——要真正写回文件需另行更新 XML。
        /// </summary>
        public XmpMetadata? Xmp { get; set; }

        /// <summary>
        /// 获取或设置 IccProfile。
        /// </summary>
        public byte[]? IccProfile { get; set; }
        /// <summary>
        /// 获取或设置 IccProfileKind。
        /// </summary>
        public IccProfileKind IccProfileKind { get; set; } = IccProfileKind.Unknown;

        /// <summary>
        /// 水平分辨率（DPI），0 表示未知。
        /// </summary>
        public double HorizontalDpi { get; set; }

        /// <summary>
        /// 垂直分辨率（DPI），0 表示未知。
        /// </summary>
        public double VerticalDpi { get; set; }

        /// <summary>
        /// 浅拷贝一份元数据（<see cref="Exif"/>、<see cref="ExifRaw"/>、<see cref="IccProfile"/>
        /// 仍是同一引用——它们体积大且极少被原地改）。
        /// </summary>
        /// <remarks>
        /// 用于「要返回新帧，但原帧的元数据不能被改」的场景：
        /// <see cref="ImageFrame.ApplyExifOrientation(int)"/> 需要把方向重置为 1，
        /// 而两个帧默认共享同一个 <see cref="ImageMetadata"/> 实例。
        /// </remarks>
        public ImageMetadata Clone() => new()
        {
            Orientation = Orientation,
            ExifRaw = ExifRaw,
            Exif = Exif?.Clone(),
            XmpRaw = XmpRaw,
            Xmp = Xmp?.Clone(),
            IccProfile = IccProfile,
            IccProfileKind = IccProfileKind,
            HorizontalDpi = HorizontalDpi,
            VerticalDpi = VerticalDpi,
        };
    }

    /// <summary>
    /// 表示 IccProfileKind。
    /// </summary>
    public enum IccProfileKind
    {
        /// <summary>
        /// 获取或设置 Unknown。
        /// </summary>
        Unknown = 0,
        /// <summary>
        /// 获取或设置 SRgb。
        /// </summary>
        SRgb = 1,
        /// <summary>
        /// 获取或设置 AdobeRgb。
        /// </summary>
        AdobeRgb = 2,
        /// <summary>
        /// 获取或设置 DisplayP3。
        /// </summary>
        DisplayP3 = 3,
        /// <summary>
        /// 获取或设置 ProPhotoRgb。
        /// </summary>
        ProPhotoRgb = 4
    }

    /// <summary>
    /// 可查询的 EXIF 字段（"保留/可查询"两层中的可查询层）。
    /// 未解析的字段仍原样保存在 <see cref="ImageMetadata.ExifRaw"/> 中，重编码时一并透传。
    /// </summary>
    public sealed class ExifMetadata
    {
        /// <summary>
        /// 获取或设置 Make。
        /// </summary>
        public string? Make { get; set; }
        /// <summary>
        /// 获取或设置 Model。
        /// </summary>
        public string? Model { get; set; }
        /// <summary>
        /// 获取或设置 DateTime。
        /// </summary>
        public string? DateTime { get; set; }
        /// <summary>
        /// 获取或设置 DateTimeOriginal。
        /// </summary>
        public string? DateTimeOriginal { get; set; }
        /// <summary>
        /// 获取或设置 GpsLatitude。
        /// </summary>
        public double? GpsLatitude { get; set; }
        /// <summary>
        /// 获取或设置 GpsLongitude。
        /// </summary>
        public double? GpsLongitude { get; set; }

        /// <summary>作者 / 版权（IFD0 的 Artist / Copyright）。</summary>
        public string? Artist { get; set; }
        /// <summary>
        /// 获取或设置 Copyright。
        /// </summary>
        public string? Copyright { get; set; }

        /// <summary>软件（IFD0 的 Software）与镜头型号（ExifIFD 的 LensModel）。</summary>
        public string? Software { get; set; }
        /// <summary>
        /// 获取或设置 LensModel。
        /// </summary>
        public string? LensModel { get; set; }

        /// <summary>曝光参数：ISO、光圈 f 值、曝光时间（秒）。</summary>
        public int? Iso { get; set; }
        /// <summary>
        /// 获取或设置 FNumber。
        /// </summary>
        public double? FNumber { get; set; }
        /// <summary>
        /// 获取或设置 ExposureTime。
        /// </summary>
        public double? ExposureTime { get; set; }

        /// <summary>原始拍摄方向与分辨率单位（1=无, 2=英寸, 3=厘米）。</summary>
        public int? ResolutionUnit { get; set; }

        /// <summary>
        /// 执行 Clone 操作。
        /// </summary>
        public ExifMetadata Clone() => (ExifMetadata)MemberwiseClone();
    }

    /// <summary>
    /// XMP 的可查询层：只解析最常用的 Dublin Core 字段，整段 XML 仍保存在
    /// <see cref="ImageMetadata.XmpRaw"/> 中原样透传。
    /// </summary>
    public sealed class XmpMetadata
    {
        /// <summary>
        /// 获取或设置 Title。
        /// </summary>
        public string? Title { get; set; }
        /// <summary>
        /// 获取或设置 Description。
        /// </summary>
        public string? Description { get; set; }
        /// <summary>
        /// 获取或设置 Creator。
        /// </summary>
        public string? Creator { get; set; }
        /// <summary>
        /// 获取或设置 Rights。
        /// </summary>
        public string? Rights { get; set; }

        /// <summary>
        /// 执行 Clone 操作。
        /// </summary>
        public XmpMetadata Clone() => (XmpMetadata)MemberwiseClone();
    }
}
