
using System;
using System.IO;
using SharpImageConverter.Core;

namespace SharpImageConverter.Formats
{

    /// <summary>
    /// 表示 JpegFormat。
    /// </summary>
    public sealed class JpegFormat : IImageFormat
    {
        private static readonly string[] s_extensions = [".jpg", ".jpeg"];
        /// <summary>
        /// 获取或设置 Name。
        /// </summary>
        public string Name => "JPEG";
        /// <summary>
        /// 获取或设置 Extensions。
        /// </summary>
        public string[] Extensions => (string[])s_extensions.Clone();
        /// <summary>
        /// 指示是否 IsMatch。
        /// </summary>
        public bool IsMatch(Stream s)
        {
            long origin = 0;
            bool restorePosition = s.CanSeek;
            if (restorePosition)
            {
                origin = s.Position;
            }

            Span<byte> b = stackalloc byte[2];
            try
            {
                if (s.Read(b) != b.Length) return false;
                return b[0] == 0xFF && b[1] == 0xD8;
            }
            finally
            {
                if (restorePosition)
                {
                    s.Position = origin;
                }
            }
        }
    }
}
