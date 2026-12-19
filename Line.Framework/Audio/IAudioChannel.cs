namespace Line.Framework.Audio;

/// <summary>
/// 音频数据（数据源），由 <see cref="IAudioSystem.CreateChannel(string)"/> 创建，
/// 可被多个 <see cref="IAudio"/> 复用（每个实例各自持有播放状态）。
/// <para>
/// <b>不自动清理</b>：需显式 <see cref="IDisposable.Dispose"/>。Dispose 后若有存活的
/// Audio 仍在用它，则保活到最后一个 Audio 被 Dispose 时才真正释放底层数据。
/// </para>
/// </summary>
public interface IAudioChannel : IDisposable
{
    /// <summary>源声道数。</summary>
    int ChannelCount { get; }

    /// <summary>源采样率（Hz）。</summary>
    int SampleRate { get; }

    /// <summary>总时长。</summary>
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
