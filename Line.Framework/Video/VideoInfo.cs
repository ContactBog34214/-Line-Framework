using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>
/// 视频元数据（通道上可读；未知量用 0 / 负值表示）。
/// <para>不可变值对象。</para>
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public sealed class VideoInfo
{
    /// <summary>帧格式（宽高 / 像素格式 / 帧率）。</summary>
    public VideoFormat Format { get; init; } = new();

    /// <summary>帧宽（像素）。</summary>
    public int Width => Format.Width;

    /// <summary>帧高（像素）。</summary>
    public int Height => Format.Height;

    /// <summary>像素格式。</summary>
    public VideoPixelFormat PixelFormat => Format.PixelFormat;

    /// <summary>帧率（帧/秒）；未知时为 0。</summary>
    public double FrameRate => Format.FrameRate;

    /// <summary>总时长；未知时为负值。</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(-1);

    /// <summary>总帧数；未知时为 -1。</summary>
    public long FrameCount { get; init; } = -1;

    /// <summary>源码率（bps）；未知时为 0。</summary>
    public long Bitrate { get; init; }

    /// <summary>容器/封装名（如 <c>mp4</c> / <c>matroska,webm</c>）；未知时为 null。</summary>
    public string Container { get; init; }

    /// <summary>是否带音频轨（至少一条）。</summary>
    public bool HasAudio { get; init; }

    /// <summary>默认音轨（第 0 条）的声道数（无音频为 0）。</summary>
    public int AudioChannels { get; init; }

    /// <summary>默认音轨（第 0 条）的采样率（Hz；无音频为 0）。</summary>
    public int AudioSampleRate { get; init; }

    /// <summary>全部音轨（按 <see cref="VideoAudioTrackInfo.Index"/> 升序；没有音频时为空）。</summary>
    public IReadOnlyList<VideoAudioTrackInfo> AudioTracks { get; init; } = [];

    /// <summary>音轨数量。</summary>
    public int AudioTrackCount => AudioTracks.Count;

    /// <summary>时长是否已知。</summary>
    public bool HasKnownDuration => Duration >= TimeSpan.Zero;

    /// <summary>每帧字节数。</summary>
    public int FrameBytes => Format.FrameBytes;
}
