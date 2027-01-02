using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Audio;

/// <summary>
/// 音频数据（数据源）：一段 PCM 流 + 格式描述，由 <see cref="IAudioSystem"/> 创建，
/// 可被多个 <see cref="IAudio"/> 复用（每个实例各自持有播放状态）。
/// <para>
/// <b>数据源就是流</b>：文件/字节解码后是内存 PCM 流，也可以直接传入调用方的
/// PCM 流（例如输入采集流），从而把「输出」和「输入」串起来。
/// </para>
/// <para>
/// <b>不自动清理</b>：需显式 <see cref="IDisposable.Dispose"/>。Dispose 后若有存活的
/// Audio 仍在用它，则保活到最后一个 Audio 被 Dispose 时才真正释放底层数据（并释放流）。
/// </para>
/// </summary>
public interface IAudioChannel : IDisposable
{
    /// <summary>底层 PCM 数据流（编码由 <see cref="Format"/> 描述）。</summary>
    [return: Borrow]
    Stream Stream { get; }

    /// <summary>PCM 样本格式（目前为交错 float32）。</summary>
    AudioFormat Format { get; }

    /// <summary>源声道数。</summary>
    int ChannelCount { get; }

    /// <summary>源采样率（Hz）。</summary>
    int SampleRate { get; }

    /// <summary>
    /// 总时长。
    /// <para>
    /// 有固定长度的数据（文件、字节数组、可定位流）返回实际时长；
    /// 长度未知的流（不可定位、尚未结束）返回<b>负值</b>——miniaudio 后端约定为 -1 秒，
    /// 其他后端不强制（同用 -1 秒）。可用 <see cref="AudioMath.UnknownLength"/> 比较。
    /// </para>
    /// </summary>
    TimeSpan Length { get; }

    /// <summary>是否已请求释放（待释放态）。</summary>
    bool IsDisposeRequested { get; }

    /// <summary>
    /// 创建一个播放实例。<paramref name="group"/> 为 null 表示未绑定（静音）；
    /// 非 null 时必须属于 <paramref name="output"/>，否则抛 <see cref="ArgumentException"/>。
    /// 实例从创建起全程绑定 <paramref name="output"/>。
    /// </summary>
    IAudio CreateAudio(IAudioOutput output, IAudioGroup group = null);
}
