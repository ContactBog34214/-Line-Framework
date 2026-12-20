using Line.Framework.Audio;
using Line.Framework.Types;
namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频设备：不出声，只承载设备参数、状态与音量；
/// 可通过 <see cref="SimulateLost"/> / <see cref="SimulateRecovered"/> 模拟设备丢失与恢复。
/// </summary>
public class VirtualAudioDevice : IAudioDevice
{
    private readonly SoftwareAudioSystem system;
    private bool disposed;

    public AudioDeviceInfo Info { get; protected set; }

    public int Channels { get; protected set; }

    public int SampleRate { get; protected set; }

    public AudioDeviceState State { get; private set; } = AudioDeviceState.Active;

    /// <summary>设备当前是否处于丢失态（派生后端判断用）。</summary>
    protected bool IsLost => State == AudioDeviceState.Lost;

    private DynamicValue<double> volume = new(1.0);

    /// <inheritdoc />
    public DynamicValue<double> Volume
    {
        get => volume;
        set => volume = value ?? new DynamicValue<double>(1.0);
    }

    public event Action<IAudioDevice> Lost;

    public event Action<IAudioDevice> Recovered;

    protected internal SoftwareAudioSystem System => system;

    protected internal bool IsDisposed => disposed;

    protected internal VirtualAudioDevice(SoftwareAudioSystem system, AudioDeviceInfo info, int channels, int sampleRate)
    {
        this.system = system;
        Info = info;
        Channels = channels;
        SampleRate = sampleRate;
    }

    /// <summary>模拟设备丢失（测试用）：状态变为 <see cref="AudioDeviceState.Lost"/>。</summary>
    public virtual void SimulateLost() => MarkLost();

    /// <summary>模拟设备恢复（测试用）：状态回到 <see cref="AudioDeviceState.Active"/>。</summary>
    public virtual void SimulateRecovered() => MarkRecovered();

    /// <summary>切到丢失态并（经逻辑线程）发出 <see cref="Lost"/>；已丢失/已释放则忽略。</summary>
    protected void MarkLost()
    {
        lock (system.Sync)
        {
            if (disposed || State == AudioDeviceState.Lost)
                return;
            State = AudioDeviceState.Lost;
        }
        system.Post(() => Lost?.Invoke(this));
    }

    /// <summary>切回可用态并（经逻辑线程）发出 <see cref="Recovered"/>；已可用/已释放则忽略。</summary>
    protected void MarkRecovered()
    {
        lock (system.Sync)
        {
            if (disposed || State == AudioDeviceState.Active)
                return;
            State = AudioDeviceState.Active;
        }
        system.Post(() => Recovered?.Invoke(this));
    }

    public virtual void Dispose()
    {
        lock (system.Sync)
        {
            if (disposed)
                return;
            disposed = true;
            system.RemoveDevice(this);
        }
        GC.SuppressFinalize(this);
    }
}
