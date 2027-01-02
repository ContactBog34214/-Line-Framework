using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>帧像素的排布格式（默认后端统一输出 <see cref="Rgba8"/>）。</summary>
public enum VideoPixelFormat
{
    /// <summary>R,G,B,A 字节序（每像素 4 字节）。</summary>
    Rgba8,

    /// <summary>B,G,R,A 字节序（每像素 4 字节）。</summary>
    Bgra8,

    /// <summary>R,G,B 字节序（每像素 3 字节）。</summary>
    Rgb24,

    /// <summary>B,G,R 字节序（每像素 3 字节）。</summary>
    Bgr24,
}

/// <summary><see cref="VideoPixelFormat"/> 的换算辅助。</summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public static class VideoPixelFormatInfo
{
    /// <summary>每像素字节数。</summary>
    public static int BytesPerPixel(this VideoPixelFormat format) =>
        format switch
        {
            VideoPixelFormat.Rgba8 or VideoPixelFormat.Bgra8 => 4,
            VideoPixelFormat.Rgb24 or VideoPixelFormat.Bgr24 => 3,
            _ => throw new NotSupportedException($"不支持的像素格式：{format}"),
        };

    /// <summary>是否带 Alpha 通道。</summary>
    public static bool HasAlpha(this VideoPixelFormat format) =>
        format is VideoPixelFormat.Rgba8 or VideoPixelFormat.Bgra8;
}
