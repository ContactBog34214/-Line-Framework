using Line.Framework.Audio;

namespace Line.Framework.Video;

/// <summary>
/// 视频里的一条音轨（数据入口）：描述 + 「按时间打开一条 PCM 流」。
/// <para>
/// 通道通过 <see cref="IVideoChannel.AudioTracks"/> 把全部音轨交出去；
/// 播放器可以给每条轨建一个 <c>IAudioChannel</c>/<c>IAudio</c>（都挂在同一个 Group 下），
/// 切轨时只切谁出声 —— 不用重开音频流。
/// </para>
/// </summary>
public interface IVideoAudioTrack
{
    /// <summary>这条音轨的描述（语言 / 标题 / 编码 / 声道 / 采样率…）。</summary>
    VideoAudioTrackInfo Info { get; }

    /// <summary>PCM 样本格式（目前固定 <see cref="AudioFormat.Float32"/>，交错）。</summary>
    AudioFormat Format { get; }

    /// <summary>声道数。</summary>
    int Channels { get; }

    /// <summary>采样率（Hz）。</summary>
    int SampleRate { get; }

    /// <summary>
    /// 打开这条音轨从 <paramref name="start"/> 开始的 PCM 流（每次调用都得到独立的一条）。
    /// <para>流只读、不可定位、长度未知；所有权交给调用方。</para>
    /// </summary>
    Stream OpenStream(TimeSpan start);
}
