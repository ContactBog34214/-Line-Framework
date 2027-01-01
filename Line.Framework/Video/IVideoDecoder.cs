namespace Line.Framework.Video;

/// <summary>
/// 视频解码器：把一个视频源顺序解码成 RGBA8 帧，支持（可选的）时间定位。
/// <para>
/// 核心只定义契约，具体实现（如默认后端的 FFmpeg）由 <see cref="VideoDecoders"/> 的工厂提供。
/// </para>
/// </summary>
public interface IVideoDecoder : IDisposable
{
    /// <summary>视频信息（打开后即可读）。</summary>
    VideoInfo Info { get; }

    /// <summary>
    /// 解码下一帧；已到末尾返回 <c>null</c>。
    /// <para>
    /// <b>缓冲生命周期</b>：实现可以复用 <see cref="VideoFrame.Pixels"/> 的底层缓冲
    /// （避免每帧 8MB 的分配，例如 1080p@30fps 是 250MB/s 的 GC 压力）——
    /// 该缓冲在<b>下次调用 <see cref="ReadFrame"/></b> 之前有效。
    /// 需要跨帧保留像素的调用方应自行复制（<c>VideoHandle</c> 发布前会复制）。
    /// </para>
    /// </summary>
    VideoFrame ReadFrame();

    /// <summary>
    /// 定位到指定时间（从该时间处或之后最近的一帧开始解码）。返回是否定位成功；
    /// 不支持定位的实现返回 <c>false</c>。
    /// </summary>
    bool Seek(TimeSpan position);

    /// <summary>回到开头（下一帧从第 0 帧开始）。</summary>
    void Reset();
}
