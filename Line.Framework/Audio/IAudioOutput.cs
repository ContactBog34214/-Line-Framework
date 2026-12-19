using Line.Framework.Types;

namespace Line.Framework.Audio;

/// <summary>
/// 混音输出端：一棵混音树的根。
/// <para>
/// 释放时级联释放树内 Group / Audio / 插件挂载，<b>不释放</b>它引用的 Device。
/// </para>
/// </summary>
public interface IAudioOutput : IDisposable
{
    /// <summary>所属系统。</summary>
    IAudioSystem System { get; }

    /// <summary>输出到的设备（长度 1 = 单输出；>1 = 多输出）。</summary>
    IReadOnlyList<IAudioDevice> Devices { get; }

    /// <summary>混音格式的声道数（= 设备输出声道数）。</summary>
    int ChannelCount { get; }

    /// <summary>树根增益（0~1）。</summary>
    DynamicValue<float> Volume { get; }

    /// <summary>
    /// 创建一个总线 Group；<paramref name="parent"/> 为 null 时挂在 Output 根下。
    /// </summary>
    IAudioGroup CreateGroup(IAudioGroup parent = null);

    /// <summary>设备最终混音输出的每声道电平（dB，长度 = <see cref="ChannelCount"/>）。</summary>
    IReadOnlyList<float> LevelsDb { get; }

    /// <summary>把每声道电平（dB）填进 <paramref name="destination"/>。</summary>
    void GetLevels(Span<float> destination);
}
