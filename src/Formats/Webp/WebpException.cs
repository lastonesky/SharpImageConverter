namespace SharpImageConverter.Formats.Webp;

/// <summary>
/// WebP 纯 C# 解码实现抛出的异常基类。
/// </summary>
public class WebpException : Exception
{
    /// <summary>
    /// 执行 WebpException 操作。
    /// </summary>
    public WebpException() { }

    /// <summary>
    /// 执行 WebpException 操作。
    /// </summary>
    public WebpException(string message) : base(message) { }

    /// <summary>
    /// 执行 WebpException 操作。
    /// </summary>
    public WebpException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// RIFF/WEBP 容器或 chunk 解析异常。
/// </summary>
public class WebpContainerException : WebpException
{
    /// <summary>
    /// 执行 WebpContainerException 操作。
    /// </summary>
    public WebpContainerException() { }

    /// <summary>
    /// 执行 WebpContainerException 操作。
    /// </summary>
    public WebpContainerException(string message) : base(message) { }
}

/// <summary>
/// VP8/VP8L 位流解码异常（截断、损坏、超出规格）。
/// </summary>
public class WebpBitstreamException : WebpException
{
    /// <summary>
    /// 执行 WebpBitstreamException 操作。
    /// </summary>
    public WebpBitstreamException() { }

    /// <summary>
    /// 执行 WebpBitstreamException 操作。
    /// </summary>
    public WebpBitstreamException(string message) : base(message) { }
}

/// <summary>
/// 遇到当前实现不支持的 WebP 特性时抛出。
/// </summary>
public class WebpUnsupportedException : WebpException
{
    /// <summary>
    /// 执行 WebpUnsupportedException 操作。
    /// </summary>
    public WebpUnsupportedException() { }

    /// <summary>
    /// 执行 WebpUnsupportedException 操作。
    /// </summary>
    public WebpUnsupportedException(string message) : base(message) { }
}
