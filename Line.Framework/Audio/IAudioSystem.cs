using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Documentations;

namespace Line.Framework.Audio;

/// <summary>
/// 音频系统：整套音频对象树的根（相当于图形层的 <c>IGraphicsDevice</c>）。
/// <para>
/// <b>多个实例可共存</b>：多后端、多系统各自独立，核心不持有任何静态状态。
/// 进程级共享资源（如原生引擎的全局初始化）由具体实现自己用静态引用计数管理。
/// </para>
/// <para>
/// <b>所有权</b>：Device / Output / Channel / Group / Audio 都从本系统派生；
/// 不同系统的对象不能混用。
/// </para>
/// </summary>
public interface IAudioSystem : IDisposable
{
    /// <summary>本后端支持的可选能力。</summary>
    AudioCapabilities Capabilities { get; }

    /// <summary>
    /// dB 电平下限（静音值），默认 <see cref="AudioMath.DefaultMinDb"/>（-120）。
    /// <para>调整后所有通过的 <c>LevelsDb</c> 统一按新下限钳位。</para>
    /// </summary>
    float MinDb { get; set; }

    /// <summary>枚举当前系统可用的输出设备。</summary>
    IReadOnlyList<AudioDeviceInfo> GetDevices();

    /// <summary>枚举当前系统可用的输入设备（采集）。</summary>
    IReadOnlyList<AudioDeviceInfo> GetInputDevices();

    /// <summary>
    /// 打开一个音频设备。参数为 null 时全部自动决定；
    /// 各项 <c>-1</c> 表示该项由后端自动决定。
    /// </summary>
    [MayBlock(MayBlockKind.INPUT_OUTPUT, "打开音频设备可能阻塞几十到几百毫秒。")]
    [SideEffect(SideEffectKind.RESOURCE_ACQUISITION, "返回新打开的音频设备，调用方负责 Dispose。")]
    IAudioDevice CreateDevice([Const(ConstDepth.DEPTH1_OR_GREATER)] AudioDeviceCreateInfo info = null);

    /// <summary>
    /// 打开一个音频输入（采集）。参数为 null 时全部自动决定；
    /// <see cref="AudioDeviceCreateInfo.DeviceId"/> 取 <see cref="GetInputDevices"/> 里的标识。
    /// </summary>
    [MayBlock(MayBlockKind.INPUT_OUTPUT, "打开音频输入设备可能阻塞。")]
    [SideEffect(SideEffectKind.RESOURCE_ACQUISITION, "返回新打开的音频输入，调用方负责 Dispose。")]
    IAudioInput CreateInput([Const(ConstDepth.DEPTH1_OR_GREATER)] AudioDeviceCreateInfo info = null);

    /// <summary>从（编码过的）音频流创建 Channel：解码为内存 PCM 流。</summary>
    IAudioChannel CreateChannel(Stream stream);

    /// <summary>从（编码过的）音频字节创建 Channel：解码为内存 PCM 流。</summary>
    IAudioChannel CreateChannel(byte[] data);

    /// <summary>
    /// 从调用方提供的 <b>PCM 流</b>创建 Channel（流式；不可定位的流长度未知）。
    /// <paramref name="pcm"/> 的所有权交给 Channel（Dispose 时释放）。
    /// </summary>
    /// <param name="pcm">PCM 数据流（<paramref name="format"/> 描述样本编码）。</param>
    IAudioChannel CreateChannel(Stream pcm, AudioFormat format, int channels, int sampleRate);

    /// <summary>从调用方提供的 PCM 字节创建 Channel。</summary>
    IAudioChannel CreateChannel(byte[] pcm, AudioFormat format, int channels, int sampleRate);

    /// <summary>
    /// 创建一个混音输出端。传入多个设备时表示多输出（同一份混音扇出），
    /// 后端不支持（<see cref="AudioCapabilities.MultiOutput"/>）或设备格式不一致时抛
    /// <see cref="NotSupportedException"/> / <see cref="ArgumentException"/>。
    /// </summary>
    IAudioOutput CreateOutput(params IAudioDevice[] devices);

    /// <summary>
    /// 把动作封送到逻辑线程（后端事件、<see cref="IAudio.Ended"/> 等经它发出）。
    /// </summary>
    void Post(Action action);
}
