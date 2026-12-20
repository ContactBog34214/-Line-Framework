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
    private readonly InputRingBuffer[] followerQueues; // 多输出时各设备的待播队列（时钟设备的那个位置为空）
    private readonly float[] peaks;
    private int clockIndex; // 多输出时当前「时钟设备」下标（触发混音并填队列；默认 0，主设备丢失时切到存活设备）
    private float[] scratch = [];
    private bool disposed;

    public IAudioSystem System => system;

    public IReadOnlyList<IAudioDevice> Devices => devices;

    public int ChannelCount { get; }

    public int SampleRate { get; }

    private DynamicValue<double> volume = new(1.0);

    /// <inheritdoc />
    public DynamicValue<double> Volume
    {
        get => volume;
        set => volume = value ?? new DynamicValue<double>(1.0);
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
            // 多输出：时钟设备（默认 0）触发混音，其余设备回调从各自队列取同一份结果。
            followerQueues = new InputRingBuffer[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                followerQueues[i] = new InputRingBuffer(ChannelCount, SampleRate / 2);
            clockIndex = 0;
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
        RenderInto(scratch.AsSpan(), frames, applyDeviceVolume: true);
    }

    /// <summary>
    /// 渲染一个块并写入 <paramref name="buffer"/>（长度 ≥ frames * ChannelCount）。
    /// 单输出 / 静音时钟用。
    /// </summary>
    public void Render(Span<float> buffer, int frames)
    {
        lock (system.Sync)
            RenderInto(buffer, frames, applyDeviceVolume: true);
    }

    /// <summary>
    /// 某个设备回调拉取一个块（多输出时按设备扇出）：
    /// 当前时钟设备触发混音并把结果同时写入其余设备的队列；
    /// 跟随设备只从自己的队列取同一份数据，不会重复推进混音状态。
    /// <para>
    /// 时钟设备丢失时会自动切到第一个空闲（Active）的设备；全部设备都不可用时返回静音，
    /// 由 <see cref="SilentClock"/> 推进混音树。
    /// </para>
    /// </summary>
    public void RenderFor(IAudioDevice device, Span<float> buffer, int frames)
    {
        lock (system.Sync)
        {
            int needed = frames * ChannelCount;
            if (buffer.Length < needed)
                throw new ArgumentException("目标缓冲长度不足。", nameof(buffer));

            if (disposed)
            {
                buffer[..needed].Clear();
                return;
            }

            int index = Array.IndexOf(devices, device);
            if (index < 0)
            {
                buffer[..needed].Clear();
                return;
            }

            if (followerQueues == null)
            {
                // 单设备：设备不可用（丢失）时不渲染 —— 由静音时钟负责推进。
                if (devices[0] is VirtualAudioDevice d && d.State != AudioDeviceState.Active)
                {
                    buffer[..needed].Clear();
                    return;
                }
                RenderInto(buffer, frames, applyDeviceVolume: true);
                return;
            }

            // 多输出：选时钟设备（优先保持当前时钟若仍 Active；否则第一个 Active 的设备）
            int active = PickClockIndex();
            if (active < 0)
            {
                buffer[..needed].Clear();
                return;
            }
            if (active != clockIndex)
                SwitchClock(active);

            if (index == clockIndex)
            {
                RenderInto(buffer, frames, applyDeviceVolume: true);
                for (int i = 0; i < followerQueues.Length; i++)
                {
                    if (i == clockIndex)
                        continue;
                    followerQueues[i].Write(buffer[..needed]);
                }
            }
            else
            {
                int framesRead = followerQueues[index].Read(buffer);
                int consumed = framesRead * ChannelCount;
                if (consumed < needed)
                    buffer[consumed..needed].Clear();

                // 每个设备自己的音量：在出队后乘上，与共享混音/其它设备互不影响。
                double devGain = DeviceVolume(index);
                if (devGain != 1.0)
                {
                    float g = (float)devGain;
                    for (int i = 0; i < needed; i++)
                        buffer[i] *= g;
                }
            }
        }
    }

    private static double ClampGain(double v) => double.IsNaN(v) ? 1.0 : Math.Clamp(v, 0.0, 1.0);

    private double DeviceVolume(int index)
    {
        var d = devices[index];
        return d != null ? AudioMath.ReadVolume(d.Volume) : 1.0;
    }

    private int PickClockIndex()
    {
        if (devices[clockIndex] is VirtualAudioDevice current && current.State == AudioDeviceState.Active)
            return clockIndex;
        for (int i = 0; i < devices.Length; i++)
            if (devices[i] is VirtualAudioDevice d && d.State == AudioDeviceState.Active)
                return i;
        return -1;
    }

    private void SwitchClock(int index)
    {
        clockIndex = index;
        // 换时钟设备：旧队列里的数据是按旧的时钟节奏填的，清掉避免错位
        for (int i = 0; i < followerQueues.Length; i++)
            followerQueues[i].Clear();
    }

    /// <summary>
    /// 设备丢失时的静音时钟推进：只有该输出<b>没有任何活跃设备</b>（全部丢失 / 单设备丢失）时才推进，
    /// 否则让活跃设备的回调正常驱动（避免同一棵混音树被推进两次）。
    /// </summary>
    public void SilentClock(double dt)
    {
        lock (system.Sync)
        {
            if (disposed)
                return;

            if (followerQueues != null && PickClockIndex() >= 0)
                return; // 还有活跃设备当主时钟，不要在这里重复推进

            Mix(dt);
        }
    }

    private void RenderInto(Span<float> target, int frames, bool applyDeviceVolume = false)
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

        double gain = AudioMath.ReadVolume(volume);
        // 单设备 / 时钟设备：Output 根增益 × 该设备音量（设备级输出音量叠加在根增益之后）
        double devGain = applyDeviceVolume ? DeviceVolume(clockIndex) : 1.0;
        float totalGain = (float)(gain * devGain);

        Array.Clear(peaks);
        for (int f = 0; f < frames; f++)
        {
            int b = f * ch;
            for (int c = 0; c < ch; c++)
            {
                float v = scratch[b + c] * totalGain;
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
