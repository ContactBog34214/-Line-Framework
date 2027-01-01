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
    /// 用视频通道的音频轨创建音频 <see cref="IAudioChannel"/>（等价于
    /// <c>system.CreateChannel(channel.OpenAudioStream(), AudioFormat, AudioChannelCount, AudioSampleRate)</c>）。
    /// </summary>
    /// <exception cref="InvalidOperationException">通道没有音频轨。</exception>
    public static IAudioChannel CreateAudioChannel(this IVideoChannel channel, IAudioSystem system)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(system);
        if (!channel.HasAudio)
            throw new InvalidOperationException("该视频没有音频轨（HasAudio = false）。");

        Stream pcm = channel.OpenAudioStream();
        try
        {
            return system.CreateChannel(
                pcm,
                channel.AudioFormat,
                channel.GetAudioChannelCount(0),
                channel.GetAudioSampleRate(0)
            );
        }
        catch
        {
            // 创建失败：流的所有权还没交接出去，自己收尾
            pcm.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 用视频通道默认音轨从 <paramref name="start"/> 开始的音频轨创建音频 <see cref="IAudioChannel"/>
    /// （视频定位后重新对齐声音用：音频流不可定位，只能按目标时间重开一条）。
    /// </summary>
    public static IAudioChannel CreateAudioChannel(this IVideoChannel channel, IAudioSystem system, TimeSpan start) =>
        channel.CreateAudioChannel(system, 0, start);

    /// <summary>
    /// 用视频通道<b>指定音轨</b>从 <paramref name="start"/> 开始的音频轨创建音频 <see cref="IAudioChannel"/>。
    /// </summary>
    /// <param name="track">音轨序号（<see cref="IVideoChannel.AudioTracks"/> 里的 <c>Index</c>）。</param>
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
            throw new ArgumentOutOfRangeException(nameof(track), $"音轨序号越界：{track}（共 {channel.AudioTrackCount} 条）。");

        Stream pcm = channel.OpenAudioStream(track, start);
        try
        {
            return system.CreateChannel(
                pcm,
                channel.AudioFormat,
                channel.GetAudioChannelCount(track),
                channel.GetAudioSampleRate(track)
            );
        }
        catch
        {
            pcm.Dispose();
            throw;
        }
    }

    /// <summary>用视频实例所在通道的音频轨创建音频 <see cref="IAudioChannel"/>。</summary>
    public static IAudioChannel CreateAudioChannel(this IVideo video, IAudioSystem system)
    {
        ArgumentNullException.ThrowIfNull(video);
        return video.Channel.CreateAudioChannel(system);
    }
}
