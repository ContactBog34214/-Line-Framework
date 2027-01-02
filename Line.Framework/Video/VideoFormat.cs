using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>
/// 帧格式：宽 / 高 / 像素格式 / 帧率。
/// <para>不可变的值对象；帧、通道、实例都携带它。</para>
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public sealed class VideoFormat
{
    /// <summary>帧宽（像素）。</summary>
    public int Width { get; init; }

    /// <summary>帧高（像素）。</summary>
    public int Height { get; init; }

    /// <summary>像素排布格式。</summary>
    public VideoPixelFormat PixelFormat { get; init; } = VideoPixelFormat.Rgba8;

    /// <summary>帧率（帧/秒）；未知时为 0。</summary>
    public double FrameRate { get; init; }

    /// <summary>每像素字节数（由 <see cref="PixelFormat"/> 决定）。</summary>
    public int BytesPerPixel => PixelFormat.BytesPerPixel();

    /// <summary>每帧字节数（Width * Height * BytesPerPixel）。</summary>
    public int FrameBytes => Width * Height * BytesPerPixel;

    /// <summary>一帧的时长；帧率未知时按 0 计。</summary>
    public TimeSpan FrameDuration => FrameRate > 0 ? TimeSpan.FromSeconds(1.0 / FrameRate) : TimeSpan.Zero;

    /// <summary>把时间换算成帧序号（按帧率，四舍五入）。</summary>
    public long TimeToIndex(TimeSpan time) =>
        FrameRate > 0 ? (long)Math.Round(time.TotalSeconds * FrameRate) : 0;

    /// <summary>把帧序号换算成时间。</summary>
    public TimeSpan IndexToTime(long index) =>
        FrameRate > 0 ? TimeSpan.FromSeconds(index / FrameRate) : TimeSpan.Zero;

    public override string ToString() =>
        $"{Width}x{Height} {PixelFormat} @{FrameRate:0.##}fps";
}
