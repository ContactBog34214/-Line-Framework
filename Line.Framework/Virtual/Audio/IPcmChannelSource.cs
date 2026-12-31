using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 混音引擎（<see cref="VirtualAudio"/>）读取 PCM 数据源的数据源协议。
/// <para>
/// 由核心的 <see cref="VirtualAudioChannel"/> 与后端自己的 Channel（如
/// <c>MiniaudioChannel</c>）实现；只实现 <see cref="IAudioChannel"/> 的第三方
/// Channel 若想接入核心软件混音，也需要实现本接口。通常不需要直接调用这些成员。
/// </para>
/// </summary>
public interface IPcmChannelSource : IAudioChannel
{
    /// <summary>已从流里读取的总帧数（绝对上界，64 位）。</summary>
    long BufferedFrames { get; }

    /// <summary>数据源是否已读完。</summary>
    bool IsComplete { get; }

    /// <summary>逻辑上是否可定位（支持任意 seek / 循环）。</summary>
    bool IsSeekable { get; }

    /// <summary>长度是否已知。</summary>
    bool HasFiniteLength { get; }

    /// <summary>可定位时允许 seek 的上界（帧，64 位）。</summary>
    long SeekUpperBound { get; }

    /// <summary>确保第 <paramref name="frameIndex"/> 帧已缓冲；返回是否可用。</summary>
    bool EnsureFrame(long frameIndex);

    /// <summary>读取样本；越界返回 0。</summary>
    float GetSample(long frame, int channel);

    /// <summary>已请求释放。</summary>
    bool IsDisposeRequested { get; }

    /// <summary>某个 Audio 实例释放时通知（用于最后释放时回收数据）。</summary>
    void OnAudioDisposed();

    /// <summary>
    /// 当前缓冲窗口的起始帧（绝对帧号）。可定位/全量载入的 Channel 恒为 0；
    /// 流式 Channel 卸载已消费历史后大于 0，新创建的 Audio 从这里开始播放。
    /// </summary>
    long BaseFrame => 0;

    /// <summary>
    /// 混音步之后由 <see cref="VirtualAudio"/> 上报自己的当前播放位置（帧，绝对时间轴）。
    /// 流式 Channel 据此卸载所有存活 Audio 都已消费的历史帧；可定位 Channel 忽略。
    /// 调用方必须持有系统锁。
    /// </summary>
    void ReportPosition(VirtualAudio audio, double positionFrames) { }
}
