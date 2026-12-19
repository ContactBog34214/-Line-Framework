namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 变速插件（重采样实现，<b>变调</b>）：把所在节点（<see cref="IAudio"/> 或 <see cref="IAudioGroup"/>）
/// 的播放速率乘以 <see cref="Speed"/>。速度变高音调也变高（不保调），等价于模拟磁带拉伸/加快。
/// <para>
/// 挂在 <see cref="IAudio"/> 上：该实例的播速率 × Speed（等价于乘到 <c>IAudio.Speed</c>）。
/// 挂在 <see cref="IAudioGroup"/> 上：整个子树所有 Audio 的速率都 × Speed（可嵌套叠乘）。
/// </para>
/// <para>
/// 它是「速率调节」类插件，不需要处理样帧（不实现 <see cref="IPcmAudioPlugin"/>），
/// 由核心软件混音层读取并折算进重采样读取速率；输入（<see cref="IAudioInput"/>）没有播放速率，
/// 挂上去不生效。
/// </para>
/// </summary>
public sealed class SpeedPlugin : AudioPlugin
{
    private volatile float speed = 1f;

    public SpeedPlugin(float speed = 1f)
    {
        Speed = speed;
    }

    /// <inheritdoc />
    public override string Name => "Speed";

    /// <summary>速率倍率（0.05~8，1 = 不变）。</summary>
    public float Speed
    {
        get => speed;
        set => speed = float.IsNaN(value) ? 1f : Math.Clamp(value, 0.05f, 8f);
    }
}
