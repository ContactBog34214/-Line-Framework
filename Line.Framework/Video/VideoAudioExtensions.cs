using Line.Framework.Audio;

namespace Line.Framework.Video;

/// <summary>
/// 视频 → 音频的桥接扩展（依赖方向：<b>Video 认识 Audio</b>，Audio 不认识 Video）。
/// <para>
/// 视频通道里的音频轨已经是解码好的 PCM（float32 交错），直接交给音频系统即可，
/// 不需要再解一次码。
/// </para>
/// </summary>
public static class VideoAudioExtensions
{
    /// <summary>
    /// 用一条音轨创建音频 <see cref="IAudioChannel"/>：
    /// <c>system.CreateChannel(track.OpenStream(start), track.Format, track.Channels, track.SampleRate)</c>。
    /// </summary>
    public static IAudioChannel CreateAudioChannel(
        this IVideoAudioTrack track,
        IAudioSystem system,
        TimeSpan start = default
    )
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(system);

        Stream pcm = track.OpenStream(start);
        try
        {
            return system.CreateChannel(pcm, track.Format, track.Channels, track.SampleRate);
        }
        catch
        {
            pcm.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 用视频通道默认音轨（第 0 条）创建音频 <see cref="IAudioChannel"/>。
    /// </summary>
    public static IAudioChannel CreateAudioChannel(this IVideoChannel channel, IAudioSystem system)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(system);
        if (channel.AudioTrackCount == 0)
            throw new InvalidOperationException("该视频没有音频轨（HasAudio = false）。");
        return channel.AudioTracks[0].CreateAudioChannel(system, TimeSpan.Zero);
    }

    /// <summary>用视频通道默认音轨（第 0 条）从 <paramref name="start"/> 开始创建音频 <see cref="IAudioChannel"/>。</summary>
    public static IAudioChannel CreateAudioChannel(this IVideoChannel channel, IAudioSystem system, TimeSpan start) =>
        channel.CreateAudioChannel(system, 0, start);

    /// <summary>用视频通道指定音轨从 <paramref name="start"/> 开始创建音频 <see cref="IAudioChannel"/>。</summary>
    public static IAudioChannel CreateAudioChannel(
        this IVideoChannel channel,
        IAudioSystem system,
        int track,
        TimeSpan start
    )
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(system);
        if (channel.AudioTrackCount == 0)
            throw new InvalidOperationException("该视频没有音频轨（HasAudio = false）。");
        if (track < 0 || track >= channel.AudioTrackCount)
            throw new ArgumentOutOfRangeException(
                nameof(track),
                $"音轨序号越界：{track}（共 {channel.AudioTrackCount} 条）。"
            );
        return channel.AudioTracks[track].CreateAudioChannel(system, start);
    }

    /// <summary>用视频实例所在通道的音频轨创建音频 <see cref="IAudioChannel"/>。</summary>
    public static IAudioChannel CreateAudioChannel(this IVideo video, IAudioSystem system)
    {
        ArgumentNullException.ThrowIfNull(video);
        return video.Channel.CreateAudioChannel(system);
    }
}
