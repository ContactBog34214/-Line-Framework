namespace Line.Framework.Video;

/// <summary>视频播放实例的状态。</summary>
public enum VideoPlayerState
{
    /// <summary>已打开但未播放（停在当前帧）。</summary>
    Stopped,

    /// <summary>正在播放（解码线程按帧率推进）。</summary>
    Playing,

    /// <summary>已暂停（保持当前帧）。</summary>
    Paused,

    /// <summary>已播完（停在最后一帧；<see cref="IVideo.Position"/> 设为别处后可继续播）。</summary>
    Ended,
}
