using Line.Framework.Audio;
using Line.Framework.Audio.Plugins;
using Line.Framework.Types;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟总线条：父子嵌套、相对增益继承（<see cref="Volume"/> 为 null = 1.0 透传），
/// 可挂 PCM 插件；混音时先汇总子节点与 Audio，再过自身插件与自身增益。
/// </summary>
public sealed class VirtualAudioGroup : IAudioGroup
{
    private readonly SoftwareAudioSystem system;
    private readonly VirtualAudioOutput output;
    private VirtualAudioGroup parent;

    private readonly List<VirtualAudioGroup> children = new();
    private readonly List<WeakReference<VirtualAudio>> audios = new();
    private readonly List<IAudioPlugin> plugins = new();
    private readonly float[] peaks;
    private float[] scratch = [];

    private double volume = 1.0;
    private volatile float effectiveVolume = 1f;
    private bool disposed;

    public VirtualAudioGroup(SoftwareAudioSystem system, VirtualAudioOutput output, VirtualAudioGroup parent)
    {
        this.system = system;
        this.output = output;
        peaks = new float[output.ChannelCount];
        AttachToParent(parent);
    }

    public IAudioOutput Output => output;

    public IAudioGroup Parent
    {
        get => parent;
        set
        {
            lock (system.Sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(IAudioGroup));
                if (ReferenceEquals(parent, value))
                    return;

                VirtualAudioGroup target = null;
                if (value != null)
                {
                    if (value is not VirtualAudioGroup g)
                        throw new ArgumentException("只能挂到同一系统内的 Group。", nameof(value));
                    if (g.output != output)
                        throw new ArgumentException("Group 只能在同一 Output 内改父。", nameof(value));
                    if (g.disposed)
                        throw new ObjectDisposedException(nameof(IAudioGroup));

                    for (var p = g; p != null; p = p.parent)
                        if (ReferenceEquals(p, this))
                            throw new ArgumentException("不能把 Group 挂到自己的子孙下。", nameof(value));

                    target = g;
                }

                DetachFromParent();
                AttachToParent(target);
                RecalculateEffectiveVolume();
            }
        }
    }

    public IReadOnlyList<IAudioGroup> Children
    {
        get
        {
            lock (system.Sync)
            {
                VirtualAudioGroup[] arr = children.ToArray();
                IAudioGroup[] res = new IAudioGroup[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                    res[i] = arr[i];
                return res;
            }
        }
    }

    /// <inheritdoc />
    public double Volume
    {
        get => volume;
        set
        {
            double v = double.IsNaN(value) ? 1.0 : Math.Clamp(value, 0.0, 1.0);
            if (v == volume)
                return;
            volume = v;
            lock (system.Sync)
            {
                if (!disposed)
                    RecalculateEffectiveVolume();
            }
        }
    }

    public float EffectiveVolume => effectiveVolume;

    public int ChannelCount => output.ChannelCount;

    public IReadOnlyList<IAudio> Audios
    {
        get
        {
            lock (system.Sync)
            {
                List<IAudio> list = [];
                foreach (var wr in audios)
                    if (wr.TryGetTarget(out var a) && !a.IsDisposed)
                        list.Add(a);
                return list;
            }
        }
    }

    public IReadOnlyList<float> LevelsDb
    {
        get
        {
            float[] result = new float[ChannelCount];
            GetLevels(result);
            return result;
        }
    }

    public void GetLevels(Span<float> destination)
    {
        lock (system.Sync)
        {
            float minDb = system.MinDb;
            int n = Math.Min(destination.Length, peaks.Length);
            for (int i = 0; i < n; i++)
                destination[i] = AudioMath.LinearToDb(peaks[i], minDb);
        }
    }

    public IReadOnlyList<IAudioPlugin> Plugins
    {
        get
        {
            lock (system.Sync)
                return plugins.ToArray();
        }
    }

    internal bool IsDisposed => disposed;

    internal void AddAudio(VirtualAudio audio)
    {
        lock (system.Sync)
        {
            audios.RemoveAll(wr => !wr.TryGetTarget(out var a) || a.IsDisposed);
            audios.Add(new WeakReference<VirtualAudio>(audio));
        }
    }

    internal void RemoveAudio(VirtualAudio audio)
    {
        lock (system.Sync)
            audios.RemoveAll(wr => !wr.TryGetTarget(out var a) || ReferenceEquals(a, audio) || a.IsDisposed);
    }

    public void AddPlugin(IAudioPlugin plugin)
    {
        if (plugin == null)
            throw new ArgumentNullException(nameof(plugin));
        if (plugin.IsDisposed)
            throw new ObjectDisposedException(nameof(IAudioPlugin));

        lock (system.Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudioGroup));
            if (plugins.Contains(plugin))
                throw new InvalidOperationException("同一插件不能重复挂到同一个节点。");
            plugins.Add(plugin);
        }
        plugin.Disposed += OnPluginDisposed;
    }

    public bool RemovePlugin(IAudioPlugin plugin)
    {
        lock (system.Sync)
        {
            if (!plugins.Remove(plugin))
                return false;
        }
        plugin.Disposed -= OnPluginDisposed;
        return true;
    }

    private void OnPluginDisposed(IAudioPlugin plugin)
    {
        lock (system.Sync)
        {
            if (!plugins.Remove(plugin))
                return;
        }
        plugin.Disposed -= OnPluginDisposed;
    }

    public void Dispose()
    {
        lock (system.Sync)
        {
            if (disposed)
                return;
            disposed = true;

            foreach (var child in children.ToArray())
                child.Dispose();
            children.Clear();

            foreach (var wr in audios.ToArray())
                if (wr.TryGetTarget(out var a) && !a.IsDisposed)
                    a.Dispose();
            audios.Clear();

            foreach (var p in plugins.ToArray())
                p.Disposed -= OnPluginDisposed;
            plugins.Clear();

            DetachFromParent();
            Array.Clear(peaks);
        }
        GC.SuppressFinalize(this);
    }

    private void AttachToParent(VirtualAudioGroup target)
    {
        parent = target;
        if (target != null)
            target.children.Add(this);
        else
            output.AddRootGroup(this);
    }

    private void DetachFromParent()
    {
        if (parent != null)
        {
            parent.children.Remove(this);
            parent = null;
        }
        else
        {
            output.RemoveRootGroup(this);
        }
    }

    private void RecalculateEffectiveVolume()
    {
        double own = double.IsNaN(volume) ? 1.0 : Math.Clamp(volume, 0.0, 1.0);
        float parentEffective = parent?.effectiveVolume ?? 1f;
        effectiveVolume = (float)(parentEffective * own);
        foreach (var child in children)
            child.RecalculateEffectiveVolume();
    }

    /// <summary>
    /// 混音一个时钟步：汇总子 Group 与 Audio、过自身插件与增益、记录自身峰值，
    /// 再叠加进 <paramref name="target"/>。调用方必须持有系统锁。
    /// </summary>
    internal void MixInto(float[] target, int frames, double outSampleRate, double rateScale = 1.0)
    {
        if (disposed)
            return;

        // 挂在 Group 上的变速插件：整棵子树速率 × Speed（可嵌套叠乘）
        var pluginSnapshot = plugins.ToArray();
        double groupScale = rateScale;
        for (int pi = 0; pi < pluginSnapshot.Length; pi++)
        {
            if (pluginSnapshot[pi] is SpeedPlugin sp && !sp.IsDisposed && sp.Enabled)
                groupScale *= sp.Speed;
        }

        int ch = ChannelCount;
        int needed = frames * ch;
        if (scratch.Length < needed)
            scratch = new float[needed];
        Array.Clear(scratch, 0, needed);

        foreach (var child in children.ToArray())
            child.MixInto(scratch, frames, outSampleRate, groupScale);

        audios.RemoveAll(wr => !wr.TryGetTarget(out var a) || a.IsDisposed);
        foreach (var wr in audios.ToArray())
            if (wr.TryGetTarget(out var a))
                a.MixInto(scratch, frames, outSampleRate, groupScale);

        foreach (var plugin in plugins.ToArray())
        {
            if (plugin.IsDisposed || !plugin.Enabled)
                continue;
            if (plugin is IPcmAudioPlugin pcm)
                pcm.Process(scratch.AsSpan(0, needed), ch, output.SampleRate);
        }

        float gain = (float)(double.IsNaN(volume) ? 1.0 : Math.Clamp(volume, 0.0, 1.0));
        Array.Clear(peaks);
        for (int f = 0; f < frames; f++)
        {
            int b = f * ch;
            for (int c = 0; c < ch; c++)
            {
                float v = scratch[b + c] * gain;
                scratch[b + c] = v;
                float abs = MathF.Abs(v);
                if (abs > peaks[c])
                    peaks[c] = abs;
            }
        }

        for (int i = 0; i < needed; i++)
            target[i] += scratch[i];
    }
}
