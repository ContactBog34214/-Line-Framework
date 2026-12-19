namespace Line.Framework.Audio;

/// <summary>
/// 音频后端能力位。
/// <para>
/// 核心契约里必须实现的能力（播放控制、相对增益继承、dB 电平、级联释放等）不在这里列；
/// 这里只声明「由具体后端决定支不支持」的可选能力。
/// </para>
/// </summary>
[Flags]
public enum AudioCapabilities
{
    /// <summary>无附加能力。</summary>
    None = 0,

    /// <summary>支持一个 Output 同时扇出到多个设备。</summary>
    MultiOutput = 1 << 0,

    /// <summary>支持可移植的 PCM 插件（在混音回调里处理样本）。</summary>
    DspPlugins = 1 << 1,

    /// <summary>支持变速不变调（tempo）。</summary>
    Tempo = 1 << 2,

    /// <summary>支持音频输入（采集）。</summary>
    Capture = 1 << 3,

    /// <summary>支持系统回环输入（如 PulseAudio 的 monitor 源）。</summary>
    Loopback = 1 << 4,
}
