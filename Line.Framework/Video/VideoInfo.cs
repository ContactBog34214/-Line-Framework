namespace Line.Framework.Video;

/// <summary>视频流的基本信息（解码器打开后给出；未知量用负值或 0 表示）。</summary>
public sealed class VideoInfo
{
    /// <summary>帧宽（像素）。</summary>
    public int Width { get; init; }

    /// <summary>帧高（像素）。</summary>
    public int Height { get; init; }

    /// <summary>帧率（帧/秒）；未知时为 0。</summary>
    public double FrameRate { get; init; }

    /// <summary>总时长；未知时为负值。</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(-1);

    /// <summary>总帧数；未知时为 -1。</summary>
    public long FrameCount { get; init; } = -1;

    /// <summary>输出像素格式（固定为交错 RGBA8，每像素 4 字节）。</summary>
    public string PixelFormat => "RGBA32";

    /// <summary>时长是否已知。</summary>
    public bool HasKnownDuration => Duration >= TimeSpan.Zero;

    /// <summary>每帧字节数（Width * Height * 4）。</summary>
    public int FrameBytes => Width * Height * 4;
}
