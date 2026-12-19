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

    /// <summary>枚举当前系统可用的音频设备。</summary>
    IReadOnlyList<AudioDeviceInfo> GetDevices();

    /// <summary>
    /// 打开一个音频设备。参数为 null 时全部自动决定；
    /// 各项 <c>-1</c> 表示该项由后端自动决定。
    /// </summary>
    IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null);

    /// <summary>从文件路径创建音频数据（Channel）。</summary>
    IAudioChannel CreateChannel(string path);

    /// <summary>从流创建音频数据（Channel）。</summary>
    IAudioChannel CreateChannel(Stream stream);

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
