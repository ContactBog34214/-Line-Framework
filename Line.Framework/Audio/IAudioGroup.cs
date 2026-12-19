using Line.Framework.Types;

namespace Line.Framework.Audio;

/// <summary>
/// 总线节点：可嵌套父子；<see cref="Volume"/> 为 null 时按相对继承（= 1.0 透传父级）。
/// <para>
/// 创建时归属某个 Output，<see cref="Output"/> 只读；改父只能在同一个 Output 内。
/// </para>
/// </summary>
public interface IAudioGroup : IDisposable
{
    /// <summary>所属输出端（只读）。</summary>
    IAudioOutput Output { get; }

    /// <summary>
    /// 父 Group；null 表示挂在 Output 根下。只能改成同一 Output 内的 Group。
    /// </summary>
    IAudioGroup Parent { get; set; }

    /// <summary>子 Group。</summary>
    IReadOnlyList<IAudioGroup> Children { get; }

    /// <summary>
    /// 本节点音量（0~1），null = 相对继承（= 1.0 透传）。
    /// </summary>
    DynamicValue<float?> Volume { get; }

    /// <summary>沿父链相乘后的有效增益。</summary>
    float EffectiveVolume { get; }

    /// <summary>声道数（= 所属 Output 的混音格式）。</summary>
    int ChannelCount { get; }

    /// <summary>挂在本节点下的 Audio（弱引用快照；在播的由实现钉住）。</summary>
    IReadOnlyList<IAudio> Audios { get; }

    /// <summary>本节点自己最终输出的每声道电平（dB）。</summary>
    IReadOnlyList<float> LevelsDb { get; }

    /// <summary>把每声道电平（dB）填进 <paramref name="destination"/>。</summary>
    void GetLevels(Span<float> destination);

    /// <summary>已挂插件（链序）。</summary>
    IReadOnlyList<IAudioPlugin> Plugins { get; }

    /// <summary>挂一个插件（同一插件重复挂抛 <see cref="InvalidOperationException"/>）。</summary>
    void AddPlugin(IAudioPlugin plugin);

    /// <summary>摘除插件。</summary>
    bool RemovePlugin(IAudioPlugin plugin);
}
