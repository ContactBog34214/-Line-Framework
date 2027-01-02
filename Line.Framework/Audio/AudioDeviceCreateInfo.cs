using TedToolkit.Annotations.Const;

namespace Line.Framework.Audio;

/// <summary>
/// 打开音频设备的参数。各项为 <c>-1</c> 表示由后端自动决定。
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public sealed class AudioDeviceCreateInfo
{
    /// <summary>
    /// 设备标识（如 <c>PulseAudio:Default</c>）；null / 空 = 系统默认设备。
    /// </summary>
    public string DeviceId { get; init; }

    /// <summary>输出声道数；-1 = 设备默认。</summary>
    public int Channels { get; init; } = -1;

    /// <summary>输出采样率（Hz）；-1 = 设备默认。</summary>
    public int SampleRate { get; init; } = -1;
}
