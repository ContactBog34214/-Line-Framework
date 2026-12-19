using Line.Framework.Audio;
using Line.Framework.Types;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟混音输出端：混音树根节点。内部用软件混音计算峰值电平（静音时钟，不出声）。
/// </summary>
public sealed class VirtualAudioOutput : IAudioOutput
{
    private readonly SoftwareAudioSystem system;
    private readonly VirtualAudioDevice[] devices;
    private readonly List<VirtualAudioGroup> rootGroups = new();
    private readonly InputRingBuffer[] followerQueues; // [0] = 主设备（null），其余为跟随设备的待播队列
    private readonly float[] peaks;
    private float[] scratch = [];
    private bool disposed;

    public IAudioSystem System => system;

    public IReadOnlyList<IAudioDevice> Devices => devices;

    public int ChannelCount { get; }

    public int SampleRate { get; }

    public DynamicValue<float> Volume { get; } = new(1f);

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

    internal bool IsDisposed => disposed;

    internal VirtualAudioOutput(SoftwareAudioSystem system, VirtualAudioDevice[] devices)
    {
        this.system = system;
        this.devices = devices;
        ChannelCount = devices[0].Channels;
        SampleRate = devices[0].SampleRate;
        peaks = new float[ChannelCount];

        if (devices.Length > 1)
        {
            // 多输出：设备 0 当「时钟主设备」触发混音，其余设备回调从各自队列取同一份结果。
            followerQueues = new InputRingBuffer[devices.Length];
            for (int i = 1; i < devices.Length; i++)
                followerQueues[i] = new InputRingBuffer(ChannelCount, SampleRate / 2);
        }
    }

    public IAudioGroup CreateGroup(IAudioGroup parent = null)
    {
        lock (system.Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudioOutput));

            VirtualAudioGroup parentGroup = null;
            if (parent != null)
            {
                if (parent is not VirtualAudioGroup g)
                    throw new ArgumentException("只能挂到同一系统内的 Group。", nameof(parent));
                if (g.Output != this)
                    throw new ArgumentException("Group 必须属于同一个 Output。", nameof(parent));
                if (g.IsDisposed)
                    throw new ObjectDisposedException(nameof(IAudioGroup));
                parentGroup = g;
            }

            return new VirtualAudioGroup(system, this, parentGroup);
        }
    }

    internal void AddRootGroup(VirtualAudioGroup group)
    {
        lock (system.Sync)
        {
            if (!rootGroups.Contains(group))
                rootGroups.Add(group);
        }
    }

    internal void RemoveRootGroup(VirtualAudioGroup group)
    {
        lock (system.Sync)
            rootGroups.Remove(group);
    }

    /// <summary>混音一个时钟步（系统混音线程调用，已持锁）。</summary>
    internal void Mix(double dt)
    {
        int frames = (int)Math.Round(dt * SampleRate);
        if (frames < 1)
            frames = 1;
        if (frames > SampleRate) // 最多一次补 1 秒，避免卡顿时巨量分配
            frames = SampleRate;
        if (scratch.Length < frames * ChannelCount)
            scratch = new float[frames * ChannelCount];
        RenderInto(scratch.AsSpan(), frames);
    }

    /// <summary>
    /// 渲染一个块并写入 <paramref name="buffer"/>（长度 ≥ frames * ChannelCount）。
    /// 单输出 / 静音时钟用。
    /// </summary>
    public void Render(Span<float> buffer, int frames)
    {
        lock (system.Sync)
            RenderInto(buffer, frames);
    }

    /// <summary>
    /// 某个设备回调拉取一个块（多输出时按设备扇出）：
    /// 设备 0（主设备）触发混音并把结果同时写入跟随设备的队列；
    /// 跟随设备只从自己的队列取同一份数据，不会重复推进混音状态。
    /// </summary>
    public void RenderFor(IAudioDevice device, Span<float> buffer, int frames)
    {
        lock (system.Sync)
        {
            int needed = frames * ChannelCount;
            if (buffer.Length < needed)
                throw new ArgumentException("目标缓冲长度不足。", nameof(buffer));

            if (followerQueues == null)
            {
                RenderInto(buffer, frames);
                return;
            }

            int index = Array.IndexOf(devices, device);
            if (index < 0)
            {
                buffer[..needed].Clear();
                return;
            }

            if (index == 0)
            {
                RenderInto(buffer, frames);
                for (int i = 1; i < followerQueues.Length; i++)
                    followerQueues[i].Write(buffer[..needed]);
            }
            else
            {
                int framesRead = followerQueues[index].Read(buffer);
                int consumed = framesRead * ChannelCount;
                if (consumed < needed)
                    buffer[consumed..needed].Clear();
            }
        }
    }

    private void RenderInto(Span<float> target, int frames)
    {
        int ch = ChannelCount;
        int needed = frames * ch;
        if (target.Length < needed)
            throw new ArgumentException("目标缓冲长度不足。", nameof(target));

        if (disposed)
        {
            target[..needed].Clear();
            return;
        }

        if (scratch.Length < needed)
            scratch = new float[needed];
        Array.Clear(scratch, 0, needed);

        foreach (var g in rootGroups.ToArray())
            g.MixInto(scratch, frames, SampleRate);

        float gain = Math.Clamp(Volume.Value, 0f, 1f);
        Array.Clear(peaks);
        for (int f = 0; f < frames; f++)
        {
            int b = f * ch;
            for (int c = 0; c < ch; c++)
            {
                float v = scratch[b + c] * gain;
                target[b + c] = v;
                float abs = MathF.Abs(v);
                if (abs > peaks[c])
                    peaks[c] = abs;
            }
        }
    }

    public void Dispose()
    {
        lock (system.Sync)
        {
            if (disposed)
                return;
            disposed = true;

            foreach (var g in rootGroups.ToArray())
                g.Dispose();
            rootGroups.Clear();

            system.RemoveOutput(this);
            Array.Clear(peaks);
        }
        GC.SuppressFinalize(this);
    }
}
