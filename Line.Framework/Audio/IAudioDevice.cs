using Line.Framework.Types;

namespace Line.Framework.Audio;

/// <summary>
/// 已打开的音频设备实例。
/// <para>
/// 生命周期独立：Output 释放不碰 Device，Device 由创建者显式释放。
/// </para>
/// </summary>
public interface IAudioDevice : IDisposable
{
    /// <summary>设备描述（含实际生效的设备编号）。</summary>
    AudioDeviceInfo Info { get; }

    /// <summary>实际生效的输出声道数。</summary>
    int Channels { get; }

    /// <summary>实际生效的输出采样率（Hz）。</summary>
    int SampleRate { get; }

    /// <summary>设备状态（丢失期间状态保持，恢复后继续）。</summary>
    AudioDeviceState State { get; }

    /// <summary>设备级输出音量（0~1），叠加在 Output 根增益之后。</summary>
    DynamicValue<float> Volume { get; }

    /// <summary>设备丢失。</summary>
    event Action<IAudioDevice> Lost;

    /// <summary>设备重新可用（已按逻辑位置恢复）。</summary>
    event Action<IAudioDevice> Recovered;
}
