namespace Line.Framework.Audio;

/// <summary>
/// 枚举得到的音频设备描述（只读信息，不是打开的 <see cref="IAudioDevice"/>）。
/// </summary>
public sealed class AudioDeviceInfo
{
    /// <summary>后端设备编号，作为 <see cref="AudioDeviceCreateInfo.DeviceId"/> 传入。</summary>
    public int Id { get; init; }

    /// <summary>设备名称。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>是否是系统默认设备。</summary>
    public bool IsDefault { get; init; }

    /// <summary>设备当前是否可用。</summary>
    public bool IsEnabled { get; init; } = true;
}
