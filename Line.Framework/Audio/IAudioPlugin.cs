using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Audio;

/// <summary>
/// 音频插件（效果器）：可挂到 <see cref="IAudioGroup"/> 或 <see cref="IAudio"/> 上，
/// 链序即挂载顺序。
/// <para>
/// <b>释放由开发者控制</b>：核心不自动 Dispose 插件。插件 <see cref="IDisposable.Dispose"/>
/// 时通过 <see cref="Disposed"/> 通知各挂载点把自己摘除，避免留下悬空引用。
/// </para>
/// <para>
/// 可移植的 DSP 插件实现 <see cref="IPcmAudioPlugin"/>；后端原生效果也可以实现本接口
/// 作为逃生口（不承诺跨后端）。
/// </para>
/// </summary>
public interface IAudioPlugin : IDisposable
{
    /// <summary>插件名（显示/调试用）。</summary>
    string Name { get; }

    /// <summary>是否启用；禁用时等同旁路。</summary>
    bool Enabled { get; set; }

    /// <summary>是否已释放。</summary>
    bool IsDisposed { get; }

    /// <summary>释放时触发，挂载点据此把自己摘掉。</summary>
    event Action<IAudioPlugin> Disposed;
}

/// <summary>
/// 可移植的 PCM 插件：在混音回调里对一段交错浮点样本做就地处理。
/// <para>
/// 音频线程会调用 <see cref="Process"/>，参数（<see cref="IAudioPlugin.Enabled"/> 等）
/// 可能来自逻辑线程，实现方需保证读写安全。
/// </para>
/// </summary>
public interface IPcmAudioPlugin : IAudioPlugin
{
    /// <summary>
    /// 处理一段样本（交错浮点，就地修改）。
    /// </summary>
    /// <param name="samples">样本缓冲，长度 = 帧数 * <paramref name="channels"/>。</param>
    /// <param name="channels">声道数。</param>
    /// <param name="sampleRate">采样率（Hz）。</param>
    void Process(Span<float> samples, int channels, int sampleRate);
}

/// <summary>
/// 带尾音的 PCM 插件（如混响/延迟）：源播完后还需要继续处理静音帧把内部状态衰完。
/// <para>实现本接口后，<see cref="IAudio"/> 在素材播完时会额外渲染
/// <see cref="TailFrames"/> 帧静音再真正进入 Stopped 并触发 Ended。</para>
/// </summary>
public interface IAudioTailPlugin : IPcmAudioPlugin
{
    /// <summary>源播完后建议继续渲染的尾音帧数（按采样率计算）。</summary>
    int TailFrames(int sampleRate);
}

/// <summary>
/// 带内部状态、可复位的 PCM 插件（混响延迟线、EQ 滤波器状态、变调环形缓冲等）。
/// <para>实现本接口后，Audio 在定位/停止/从头重播时会调用 <see cref="ResetState"/>，
/// 清掉上一次播放位置残留的状态（避免「幽灵尾音」）。</para>
/// </summary>
public interface IAudioResetPlugin : IPcmAudioPlugin
{
    /// <summary>清空内部音频状态（延迟线、滤波器历史、环形缓冲等），不改参数。</summary>
    void ResetState();
}

/// <summary>
/// 插件基类：实现 <see cref="IAudioPlugin"/> 的通用部分（启用开关、释放通知）。
/// </summary>
public abstract class AudioPlugin : IAudioPlugin
{
    /// <inheritdoc />
    public virtual string Name => GetType().Name;

    /// <inheritdoc />
    public bool Enabled { get; set; } = true;

    /// <inheritdoc />
    public bool IsDisposed { get; protected set; }

    /// <inheritdoc />
    public event Action<IAudioPlugin> Disposed;

    /// <inheritdoc />
    public void Dispose()
    {
        if (IsDisposed)
            return;
        IsDisposed = true;
        Disposed?.Invoke(this);
        OnDispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>子类释放后端/自有资源的钩子。</summary>
    [Release]
    protected virtual void OnDispose() { }
}
