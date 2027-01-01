namespace Line.Framework.Audio;

/// <summary>
/// 「拿来放声音的音频环境」：把播放要用的 system / output / group 打包成一个能力，
/// 由宿主写进 <c>UIContext</c>（键就是本接口类型），控件侧从上下文里取。
/// <para>
/// <b>为什么是抽象接口</b>：控件（例如 <c>VideoPlayer</c> 放视频里的音轨）不想知道
/// 宿主到底建了几个设备、走的哪个后端、声音挂在哪个总线组上 —— 只要有人把
/// 「往哪儿出声」这件事按这个接口放进上下文即可。
/// </para>
/// <para>
/// 默认由 <c>AudioModule</c> 挂一个基于 <see cref="IAudioSystem"/> 的实现
/// （懒创建默认设备 → Output → Group；后端/设备起不来时 <see cref="Available"/> 为 false，
/// 调用方应静默地不放声音，而不影响画面）。
/// </para>
/// </summary>
public interface IAudioPlaybackContext : IDisposable
{
    /// <summary>底层音频系统（创建 Channel / Audio 要用）。</summary>
    IAudioSystem System { get; }

    /// <summary>是否可用（后端或设备起不来时为 false）。</summary>
    bool Available { get; }

    /// <summary>输出端（混音树根）。</summary>
    IAudioOutput Output { get; }

    /// <summary>默认总线 Group（声音挂在这上面；null = 直接挂 Output 根）。</summary>
    IAudioGroup Group { get; }
}
