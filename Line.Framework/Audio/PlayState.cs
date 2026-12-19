namespace Line.Framework.Audio;

/// <summary>
/// 播放状态。
/// </summary>
public enum PlayState
{
    /// <summary>正在播放。</summary>
    Playing,

    /// <summary>已暂停（保留播放位置）。</summary>
    Paused,

    /// <summary>已停止（位置回到开头或自然播完停在末尾）。</summary>
    Stopped,
}
