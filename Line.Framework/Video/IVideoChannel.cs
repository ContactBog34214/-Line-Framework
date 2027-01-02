using Line.Framework.Audio;
using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Video;

/// <summary>
/// 视频数据源：元数据 + 帧数据 + 解码后的音频轨。
/// <para>
/// 与 <see cref="IAudioChannel"/> 同构：它是<b>数据</b>（不含播放状态），
/// 由 <see cref="IVideoBackend"/> 创建，可被多个 <see cref="IVideo"/> 复用
/// （每个实例各自一份解码进度）。
/// </para>
/// <para>
/// 音频轨直接给「已解码的 PCM 流 + 格式」，可以原样喂给音频系统
/// （<c>CreateAudioChannel(IAudioSystem)</c> 扩展方法，或自己调
/// <see cref="IAudioSystem.CreateChannel(Stream, AudioFormat, int, int)"/>），不需要再解码。
/// </para>
/// </summary>
public interface IVideoChannel : IDisposable
{
    /// <summary>元数据（宽高 / 帧率 / 时长 / 帧数 / 码率 / 音频信息…）。</summary>
    VideoInfo Info { get; }

    /// <summary>帧格式。</summary>
    VideoFormat Format { get; }

    /// <summary>总时长；未知为负值。</summary>
    TimeSpan Duration { get; }

    /// <summary>总帧数；未知为 -1。</summary>
    long FrameCount { get; }

    // ---------------- 音轨（每条都自带「格式 + 开流」） ----------------

    /// <summary>是否带音轨（至少一条）。</summary>
    bool HasAudio { get; }

    /// <summary>
    /// 全部音轨（按 <see cref="VideoAudioTrackInfo.Index"/> 升序；没有音频时为空）。
    /// <para>
    /// 每条音轨都带自己的格式并能按时间开 PCM 流 —— 播放器可以给每条轨各建一个
    /// <c>IAudioChannel</c>/<c>IAudio</c>（挂同一个 Group），切轨只切谁出声，不重开流。
    /// </para>
    /// </summary>
    [return: Borrow]
    IReadOnlyList<IVideoAudioTrack> AudioTracks { get; }

    /// <summary>音轨数量。</summary>
    int AudioTrackCount => AudioTracks.Count;

    /// <summary>PCM 样本格式（目前固定为 <see cref="AudioFormat.Float32"/>，交错）。</summary>
    AudioFormat AudioFormat { get; }

    /// <summary>默认音轨（第 0 条）的声道数（无音频为 0）。</summary>
    int AudioChannelCount => AudioTracks.Count > 0 ? AudioTracks[0].Channels : 0;

    /// <summary>默认音轨（第 0 条）的采样率（Hz；无音频为 0）。</summary>
    int AudioSampleRate => AudioTracks.Count > 0 ? AudioTracks[0].SampleRate : 0;

    /// <summary>指定音轨的声道数。</summary>
    int GetAudioChannelCount(int track) => AudioTrack(track).Channels;

    /// <summary>指定音轨的采样率（Hz）。</summary>
    int GetAudioSampleRate(int track) => AudioTrack(track).SampleRate;

    /// <summary>打开默认音轨（第 0 条）从 0 开始的 PCM 流。</summary>
    Stream OpenAudioStream() => OpenAudioStream(0, TimeSpan.Zero);

    /// <summary>打开默认音轨（第 0 条）从 <paramref name="start"/> 开始的 PCM 流。</summary>
    Stream OpenAudioStream(TimeSpan start) => OpenAudioStream(0, start);

    /// <summary>
    /// 打开<b>指定音轨</b>从 <paramref name="start"/> 开始的 PCM 流
    /// （等价于 <c>AudioTracks[track].OpenStream(start)</c>）。
    /// </summary>
    Stream OpenAudioStream(int track, TimeSpan start) => AudioTrack(track).OpenStream(start);

    private IVideoAudioTrack AudioTrack(int track)
    {
        if (track < 0 || track >= AudioTracks.Count)
            throw new ArgumentOutOfRangeException(
                nameof(track),
                $"音轨序号越界：{track}（共 {AudioTracks.Count} 条）。"
            );
        return AudioTracks[track];
    }

    // ---------------- 播放实例 ----------------

    /// <summary>
    /// 创建播放实例。视频不是混音树的一部分，所以<b>不需要</b> group / output，
    /// 直接创建即可。<paramref name="options"/> 为 null 时用默认参数。
    /// </summary>
    IVideo CreateVideo(VideoInstanceOptions options = null);
}
