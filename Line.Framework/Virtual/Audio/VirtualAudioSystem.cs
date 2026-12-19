using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频系统（套壳）：共享父音频系统的后端，但拥有独立的对象所有权
/// （对照图形层的 <c>VirtualGPUDevice</c>）。
/// <para>
/// <b>解决的问题</b>：一个底层 <see cref="IAudioSystem"/> 往往被多个使用方共享
/// （场景、模块、小游戏……）。谁创建的对象由谁释放，在只有一个系统对象时只能靠约定；
/// 虚拟系统把「所有权」变成对象边界 —— 通过本套壳创建的每个对象（Device / Output /
/// Channel / Input）都记在它名下，<see cref="Dispose"/> 时逆序统一释放，
/// <b>不会释放父系统</b>，父系统及其它套壳不受影响。
/// </para>
/// <para>
/// <b>它不复制后端，也不隔离混音状态</b>：对象仍属于同一个父后端（<see cref="IAudioOutput.System"/>
/// 等返回的是父系统），跨套壳互相引用在技术上是合法的；隔离的只是「谁负责释放」。
/// </para>
/// <para>
/// <b>与父系统的生命周期</b>：父系统实现 <see cref="IAudioSystemLifetime"/> 时，
/// 本套壳会在父系统开始释放之前自动 <see cref="Dispose"/>（先于父系统的对象回收）；
/// 没有实现该接口的父系统只能由调用方保证先释放套壳（构造时会告警）。
/// 套壳可以再套套壳（订阅父套壳的 <see cref="Disposing"/>，释放顺序自然是最内层先释放）。
/// </para>
/// </summary>
public sealed class VirtualAudioSystem : IAudioSystem, IAudioSystemLifetime
{
    private readonly IAudioSystem parent;
    private readonly List<IDisposable> owned = new();
    private readonly object gate = new();
    private readonly Action<IAudioSystem> parentDisposing;
    private bool disposed;

    /// <summary>
    /// 创建套壳。
    /// </summary>
    /// <param name="parent">真正持有后端的系统。</param>
    /// <param name="name">诊断用名字；留空时按 <c>Virtual(父系统名)</c> 生成。</param>
    public VirtualAudioSystem(IAudioSystem parent, string name = null)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        Name = string.IsNullOrWhiteSpace(name) ? "Virtual(Audio)" : name;

        parentDisposing = _ => Dispose();

        if (parent is IAudioSystemLifetime lifetime)
            lifetime.Disposing += parentDisposing;
        else
            Log.Warning(
                $"[VirtualAudio] parent does not implement {nameof(IAudioSystemLifetime)}; "
                    + $"'{Name}' will not be disposed automatically with it. Release the virtual system first."
            );
    }

    /// <summary>诊断用名字。</summary>
    public string Name { get; }

    /// <summary>被共享的底层系统。<b>不拥有</b>它，释放时不会带走。</summary>
    public IAudioSystem Parent => parent;

    /// <summary>当前仍登记在本套壳名下的对象数量（诊断用）。</summary>
    public int TrackedCount
    {
        get
        {
            lock (gate)
                return owned.Count;
        }
    }

    /// <summary>是否已经释放。</summary>
    public bool IsDisposed => Volatile.Read(ref disposed);

    /// <summary>本套壳即将释放时触发（在自身对象被回收之前，供再下一层套壳订阅）。</summary>
    public event Action<IAudioSystem> Disposing;

    // ---- IAudioSystem：后端相关全部转发给父系统 ----

    /// <inheritdoc />
    public AudioCapabilities Capabilities => parent.Capabilities;

    /// <inheritdoc />
    public float MinDb
    {
        get => parent.MinDb;
        set => parent.MinDb = value;
    }

    /// <inheritdoc />
    public IReadOnlyList<AudioDeviceInfo> GetDevices() => parent.GetDevices();

    /// <inheritdoc />
    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => parent.GetInputDevices();

    /// <inheritdoc />
    public void Post(Action action) => parent.Post(action);

    /// <inheritdoc />
    public IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null)
    {
        ThrowIfDisposed();
        var device = parent.CreateDevice(info);
        Track(device);
        return device;
    }

    /// <inheritdoc />
    public IAudioInput CreateInput(AudioDeviceCreateInfo info = null)
    {
        ThrowIfDisposed();
        var input = parent.CreateInput(info);
        Track(input);
        return input;
    }

    /// <inheritdoc />
    public IAudioChannel CreateChannel(string path)
    {
        ThrowIfDisposed();
        var channel = parent.CreateChannel(path);
        Track(channel);
        return channel;
    }

    /// <inheritdoc />
    public IAudioChannel CreateChannel(Stream stream)
    {
        ThrowIfDisposed();
        var channel = parent.CreateChannel(stream);
        Track(channel);
        return channel;
    }

    /// <inheritdoc />
    public IAudioChannel CreateChannel(byte[] data)
    {
        ThrowIfDisposed();
        var channel = parent.CreateChannel(data);
        Track(channel);
        return channel;
    }

    /// <inheritdoc />
    public IAudioChannel CreateChannel(Stream pcm, AudioFormat format, int channels, int sampleRate)
    {
        ThrowIfDisposed();
        var channel = parent.CreateChannel(pcm, format, channels, sampleRate);
        Track(channel);
        return channel;
    }

    /// <inheritdoc />
    public IAudioChannel CreateChannel(byte[] pcm, AudioFormat format, int channels, int sampleRate)
    {
        ThrowIfDisposed();
        var channel = parent.CreateChannel(pcm, format, channels, sampleRate);
        Track(channel);
        return channel;
    }

    /// <inheritdoc />
    public IAudioOutput CreateOutput(params IAudioDevice[] devices)
    {
        ThrowIfDisposed();
        var output = parent.CreateOutput(devices);
        Track(output);
        return output;
    }

    /// <summary>该对象是否登记在本套壳名下（由它负责释放）。</summary>
    public bool Owns(IDisposable resource)
    {
        if (resource == null)
            return false;
        lock (gate)
            return owned.Contains(resource);
    }

    private void Track(IDisposable resource)
    {
        if (resource == null)
            return;
        lock (gate)
        {
            if (disposed)
            {
                // 与创建竞态：已经释放就立即释放新对象
                try { resource.Dispose(); } catch (Exception ex) { Log.Error($"[VirtualAudio] 释放对象异常：{ex}"); }
                throw new ObjectDisposedException(nameof(VirtualAudioSystem));
            }
            owned.Add(resource);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed))
            throw new ObjectDisposedException(nameof(VirtualAudioSystem));
    }

    public void Dispose()
    {
        List<IDisposable> snapshot;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            snapshot = new List<IDisposable>(owned);
            snapshot.Reverse(); // 逆序释放（后建的先释放）
            owned.Clear();
        }

        // 先通知再下一层套壳（内层先释放），再回收自己的对象
        Disposing?.Invoke(this);

        if (parent is IAudioSystemLifetime lifetime)
            lifetime.Disposing -= parentDisposing;

        foreach (var resource in snapshot)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"[VirtualAudio] 释放对象异常：{ex}");
            }
        }

        GC.SuppressFinalize(this);
    }
}
