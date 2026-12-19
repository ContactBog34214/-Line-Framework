using Line.Framework.Audio;
using Line.Framework.Types;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频播放实例：在虚拟时钟推进时按 Speed/Pitch 重采样读取 Channel 的 PCM，
/// 经自身插件与音量后向所属 Group 混音。
/// </summary>
public sealed class VirtualAudio : IAudio
{
    private readonly VirtualAudioSystem system;
    private readonly VirtualAudioChannel channel;
    private readonly VirtualAudioOutput output;
    private VirtualAudioGroup group;

    private readonly List<IAudioPlugin> plugins = new();
    private readonly float[] peaks;
    private float[] scratch = [];

    private double positionFrames;
    private PlayState state = PlayState.Stopped;
    private bool disposed;

    public IAudioChannel Channel => channel;

    public IAudioOutput Output => output;

    public IAudioGroup Group
    {
        get => group;
        set
        {
            lock (system.Sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(IAudio));
                if (ReferenceEquals(group, value))
                    return;

                if (value != null)
                {
                    if (value is not VirtualAudioGroup vGroup || vGroup.Output != output)
                        throw new ArgumentException("Group 必须属于同一个 Output。", nameof(value));
                    if (vGroup.IsDisposed)
                        throw new ObjectDisposedException(nameof(IAudioGroup));
                }

                group?.RemoveAudio(this);
                group = (VirtualAudioGroup)value;
                group?.AddAudio(this);
            }
        }
    }

    public PlayState State => state;

    public TimeSpan Position
    {
        get => TimeSpan.FromSeconds(positionFrames / channel.SampleRate);
        set
        {
            lock (system.Sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(IAudio));
                double frames = value.TotalSeconds * channel.SampleRate;
                positionFrames = Math.Clamp(frames, 0, channel.TotalFrames);
            }
        }
    }

    public TimeSpan Length => channel.Length;

    public DynamicValue<float> Volume { get; } = new(1f);

    public DynamicValue<float> Speed { get; } = new(1f);

    public DynamicValue<float> Pitch { get; } = new(0f);

    public DynamicValue<bool> Loop { get; } = new(false);

    public int ChannelCount => channel.ChannelCount;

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

    public event Action<IAudio> Ended;

    public IReadOnlyList<IAudioPlugin> Plugins
    {
        get
        {
            lock (system.Sync)
                return plugins.ToArray();
        }
    }

    internal bool IsDisposed => disposed;

    internal VirtualAudio(VirtualAudioSystem system, VirtualAudioChannel channel,
        VirtualAudioOutput output, VirtualAudioGroup group)
    {
        this.system = system;
        this.channel = channel;
        this.output = output;
        this.group = group;
        peaks = new float[channel.ChannelCount];
    }

    public void Play(bool restart = false)
    {
        lock (system.Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudio));

            int total = channel.TotalFrames;
            if (restart || (!Loop.Value && positionFrames >= total))
                positionFrames = 0;

            state = PlayState.Playing;
        }
    }

    public void Pause()
    {
        lock (system.Sync)
        {
            if (disposed)
                return;
            if (state == PlayState.Playing)
                state = PlayState.Paused;
        }
    }

    public void Stop()
    {
        lock (system.Sync)
        {
            if (disposed)
                return;
            state = PlayState.Stopped;
            positionFrames = 0;
            Array.Clear(peaks);
        }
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
                throw new ObjectDisposedException(nameof(IAudio));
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
            state = PlayState.Stopped;
            Array.Clear(peaks);
            group?.RemoveAudio(this);
            group = null;
            foreach (var p in plugins)
                p.Disposed -= OnPluginDisposed;
            plugins.Clear();
            channel.OnAudioDisposed();
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 推进一个混音时钟步：更新位置、渲染本步样本（经插件与自身音量），
    /// 计算自身电平并叠加到 <paramref name="target"/>。
    /// 调用方必须持有 <see cref="VirtualAudioSystem.Sync"/>。
    /// </summary>
    internal void MixInto(float[] target, int frames, double outSampleRate)
    {
        if (disposed || state != PlayState.Playing)
        {
            Array.Clear(peaks);
            return;
        }

        float[] src = channel.Samples;
        int srcCh = channel.ChannelCount;
        int srcFrames = channel.TotalFrames;
        if (src == null || srcFrames <= 0)
        {
            Array.Clear(peaks);
            return;
        }

        int outCh = output.ChannelCount;
        int needed = frames * srcCh;
        if (scratch.Length < needed)
            scratch = new float[needed];
        Array.Clear(scratch, 0, needed);

        float speed = Math.Clamp(Speed.Value, 0.01f, 16f);
        float pitch = Math.Clamp(Pitch.Value, -48f, 48f);
        double rate = speed * Math.Pow(2.0, pitch / 12.0) * channel.SampleRate / outSampleRate;

        bool loop = Loop.Value;
        bool ended = false;
        int rendered = 0;
        int i = 0;
        while (i < frames)
        {
            if (positionFrames >= srcFrames)
            {
                if (loop)
                {
                    positionFrames %= srcFrames;
                }
                else
                {
                    positionFrames = srcFrames;
                    ended = true;
                    break;
                }
            }

            int idx = (int)positionFrames;
            double frac = positionFrames - idx;
            int idx2 = idx + 1 < srcFrames ? idx + 1 : (loop ? 0 : idx);
            int baseA = idx * srcCh;
            int baseB = idx2 * srcCh;
            int dst = i * srcCh;
            for (int c = 0; c < srcCh; c++)
            {
                float a = src[baseA + c];
                float b = src[baseB + c];
                scratch[dst + c] = a + (float)((b - a) * frac);
            }

            positionFrames += rate;
            i++;
            rendered = i;
        }

        if (rendered == 0)
        {
            Array.Clear(peaks);
            if (ended)
                RaiseEnded();
            return;
        }

        // 音频级插件（源声道、源采样率）
        int sampleCount = rendered * srcCh;
        foreach (var plugin in plugins.ToArray())
        {
            if (plugin.IsDisposed || !plugin.Enabled)
                continue;
            if (plugin is IPcmAudioPlugin pcm)
                pcm.Process(scratch.AsSpan(0, sampleCount), srcCh, channel.SampleRate);
        }

        // 自身音量
        float gain = Math.Clamp(Volume.Value, 0f, 1f);
        Array.Clear(peaks);
        for (int f = 0; f < rendered; f++)
        {
            int b = f * srcCh;
            for (int c = 0; c < srcCh; c++)
            {
                float v = scratch[b + c] * gain;
                scratch[b + c] = v;
                float abs = MathF.Abs(v);
                if (abs > peaks[c])
                    peaks[c] = abs;
            }
        }

        // 声道映射并叠加到 Group 缓冲
        if (srcCh == 1)
        {
            for (int f = 0; f < rendered; f++)
            {
                float v = scratch[f];
                int b = f * outCh;
                for (int c = 0; c < outCh; c++)
                    target[b + c] += v;
            }
        }
        else if (outCh == 1)
        {
            float inv = 1f / srcCh;
            for (int f = 0; f < rendered; f++)
            {
                int b = f * srcCh;
                float sum = 0f;
                for (int c = 0; c < srcCh; c++)
                    sum += scratch[b + c];
                target[f] += sum * inv;
            }
        }
        else
        {
            int copy = Math.Min(srcCh, outCh);
            for (int f = 0; f < rendered; f++)
            {
                int b = f * srcCh;
                int o = f * outCh;
                for (int c = 0; c < copy; c++)
                    target[o + c] += scratch[b + c];
            }
        }

        if (ended)
            RaiseEnded();
    }

    private void RaiseEnded()
    {
        state = PlayState.Stopped;
        var handler = Ended;
        if (handler != null)
            system.Post(() =>
            {
                if (!disposed)
                    handler(this);
            });
    }
}
