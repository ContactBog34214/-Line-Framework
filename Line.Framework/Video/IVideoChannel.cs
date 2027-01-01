using Line.Framework.Audio;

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

    // ---------------- 音频轨（解码后的 PCM） ----------------

    /// <summary>是否带音频轨。</summary>
    bool HasAudio { get; }

    /// <summary>音频样本格式（目前固定为 <see cref="AudioFormat.Float32"/>，交错）。</summary>
    AudioFormat AudioFormat { get; }

    /// <summary>音频声道数（无音频为 0）。</summary>
    int AudioChannelCount { get; }

    /// <summary>音频采样率（Hz；无音频为 0）。</summary>
    int AudioSampleRate { get; }

    /// <summary>
    /// 打开一条<b>新的</b> PCM 流（每次调用都得到独立的一条，互不影响）。
    /// <para>
    /// 流是<b>只读、不可定位</b>的（长度未知）；流的所有权交给调用方，用完 Dispose。
    /// 格式由 <see cref="AudioFormat"/> / <see cref="AudioChannelCount"/> /
    /// <see cref="AudioSampleRate"/> 描述。
    /// </para>
    /// </summary>
    Stream OpenAudioStream();

    /// <summary>
    /// 打开一条<b>从 <paramref name="start"/> 开始</b>的 PCM 流（用于视频定位后重新对齐声音：
    /// 流不可定位，只能重新开一条从目标时间开始的）。
    /// </summary>
    /// <param name="start">起始时间（负数按 0 处理）。</param>
    Stream OpenAudioStream(TimeSpan start);

    // ---------------- 播放实例 ----------------

    /// <summary>
    /// 创建播放实例。视频不是混音树的一部分，所以<b>不需要</b> group / output，
    /// 直接创建即可。<paramref name="options"/> 为 null 时用默认参数。
    /// </summary>
    IVideo CreateVideo(VideoInstanceOptions options = null);
}
