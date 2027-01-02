using Line.Framework.Audio;
using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Audio;

/// <summary>
/// 音频输入（采集）：从输入设备读取 PCM 帧。
/// <para>
/// 数据格式与管线一致：交错 float32（<see cref="AudioFormat.Float32"/>），范围 [-1,1]；
/// 通过 <see cref="FramesAvailable"/> + <see cref="Read"/> 拉取（或 <see cref="OpenStream"/>
/// 当成 PCM 流直接交给 <see cref="IAudioSystem.CreateChannel(Stream, AudioFormat, int, int)"/> 串进播放）。
/// </para>
/// <para>
/// 生命周期：由 <see cref="IAudioSystem.CreateInput"/> 创建，需显式 <see cref="IDisposable.Dispose"/>。
/// 设备丢失期间 <see cref="State"/> 为 <see cref="AudioDeviceState.Lost"/>，环缓冲里已有数据仍可读出。
/// </para>
/// </summary>
public interface IAudioInput : IDisposable, IVariableVolume
{
    /// <summary>所属音频系统。</summary>
    [return: Borrow]
    IAudioSystem System { get; }

    /// <summary>输入设备描述。</summary>
    AudioDeviceInfo Info { get; }

    /// <summary>声道数。</summary>
    int ChannelCount { get; }

    /// <summary>采样率（Hz）。</summary>
    int SampleRate { get; }

    /// <summary>设备状态。</summary>
    AudioDeviceState State { get; }

    /// <summary>是否正在采集。</summary>
    bool IsRunning { get; }

    /// <summary>环缓冲里当前可读的帧数。</summary>
    int FramesAvailable { get; }

    /// <summary>开始采集。</summary>
    void Start();

    /// <summary>停止采集（已缓冲的数据仍可读出）。</summary>
    void Stop();

    /// <summary>
    /// 拉取交错 float32 帧（按 <paramref name="destination"/> 长度整除声道数或部分帧）。
    /// 返回实际读到的帧数（0 = 暂无数据）。
    /// </summary>
    int Read(Span<float> destination);

    /// <summary>最近一次读取到数据的每声道电平（dB，经输入插件后）。</summary>
    IReadOnlyList<float> LevelsDb { get; }

    /// <summary>把每声道电平（dB）填进 <paramref name="destination"/>。</summary>
    void GetLevels(Span<float> destination);

    /// <summary>
    /// 把输入当作浮点 PCM 字节流（<see cref="AudioFormat.Float32"/> 交错）暴露，
    /// 可直接传给 <c>CreateChannel(stream, AudioFormat.Float32, ChannelCount, SampleRate)</c>。
    /// <para>
    /// 流的 <see cref="Stream.Read"/> 在没有数据时会等待（短暂阻塞）直到有帧到来或输入停止；
    /// 输入停止/释放后返回 0（流结束）。不要与 <see cref="Read"/> 同时消费同一输入。
    /// </para>
    /// </summary>
    Stream OpenStream();

    /// <summary>输入插件链（按挂载顺序处理捕获到的帧）。</summary>
    [return: Borrow]
    IReadOnlyList<IAudioPlugin> Plugins { get; }

    /// <summary>挂一个插件。</summary>
    void AddPlugin(IAudioPlugin plugin);

    /// <summary>摘除插件。</summary>
    bool RemovePlugin(IAudioPlugin plugin);

    /// <summary>设备丢失。</summary>
    event Action<IAudioInput> Lost;

    /// <summary>设备恢复。</summary>
    event Action<IAudioInput> Recovered;
}
