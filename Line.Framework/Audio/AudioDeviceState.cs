namespace Line.Framework.Audio;

/// <summary>
/// 音频设备状态。
/// </summary>
public enum AudioDeviceState
{
    /// <summary>设备可用。</summary>
    Active,

    /// <summary>
    /// 设备丢失（拔出/被系统回收等）。
    /// <para>
    /// 丢失期间设备上的树、播放状态、位置等全部保留；后端不能保持时用无声时钟
    /// 模拟继续推进，<see cref="AudioDeviceState.Active"/> 恢复后按逻辑位置对齐。
    /// </para>
    /// </summary>
    Lost,
}
