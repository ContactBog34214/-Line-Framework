using System.Collections.Concurrent;
using System.Diagnostics;
using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 软件混音音频系统：核心自带的纯托管实现（不依赖任何原生库）。
/// <para>
/// 用软件混音在静音时钟上推进所有 Audio 的位置并计算峰值电平，用于无头环境、
/// 测试语义，同时作为薄后端的基类（miniaudio 后端继承它，替换设备 I/O 与解码，
/// 复用整套软件混音/插件/插件/电平逻辑）。
/// </para>
/// <para>
/// 能力：<see cref="AudioCapabilities.MultiOutput"/>、<see cref="AudioCapabilities.DspPlugins"/>、
/// <see cref="AudioCapabilities.Capture"/>；不支持 <see cref="AudioCapabilities.Tempo"/>。
/// </para>
/// <para>
/// 需要「只负责释放自己的对象、不影响父系统」的子作用域时，用套壳
/// <see cref="VirtualAudioSystem"/> 包一层。
/// </para>
/// </summary>
public class SoftwareAudioSystem : IAudioSystem, IAudioSystemLifetime
{
    /// <inheritdoc />
    public event Action<IAudioSystem> Disposing;

    /// <summary>系统内部同步锁（混音线程与所有公共操作共用）。</summary>
    protected internal readonly object Sync = new();

    protected readonly List<VirtualAudioDevice> devices = new();
    protected readonly List<IAudioInput> inputs = new();
    protected readonly List<VirtualAudioOutput> outputs = new();
    protected readonly List<IAudioChannel> channels = new();
    private readonly BlockingCollection<Action> postQueue = new();
    private readonly Thread mixThread;
    private readonly Thread postThread;

    private volatile float minDb = AudioMath.DefaultMinDb;
    private volatile bool disposed;

    private const int DefaultChannels = 2;
    private const int DefaultSampleRate = 48000;

    public virtual AudioCapabilities Capabilities =>
        AudioCapabilities.MultiOutput | AudioCapabilities.DspPlugins | AudioCapabilities.Capture;

    /// <summary>是否已释放。</summary>
    protected bool IsDisposed => disposed;

    /// <summary>跨程序集派生后端用的同步根（lock 它即可与混音树互斥）。</summary>
    public object SyncRoot => Sync;

    public float MinDb
    {
        get => minDb;
        set => minDb = float.IsNaN(value) ? AudioMath.DefaultMinDb : Math.Min(0f, value);
    }

    /// <summary>
    /// 纯托管系统带静音混音时钟；薄后端（如 miniaudio）可传
    /// <paramref name="autoClock"/> = false，由设备回调驱动混音。
    /// </summary>
    public SoftwareAudioSystem(bool autoClock = true)
    {
        if (autoClock)
        {
            mixThread = new Thread(MixLoop) { IsBackground = true, Name = "VirtualAudio.Mix" };
            mixThread.Start();
        }
        postThread = new Thread(PostLoop) { IsBackground = true, Name = "VirtualAudio.Post" };
        postThread.Start();
    }

    public virtual IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        return new[]
        {
            new AudioDeviceInfo { Id = "Virtual:Default", Name = "Virtual Audio Device", IsDefault = true, IsEnabled = true },
        };
    }

    public virtual IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null)
    {
        string deviceId = info?.DeviceId;
        if (!string.IsNullOrEmpty(deviceId) && deviceId != "Virtual:Default")
            throw new ArgumentOutOfRangeException(nameof(info), $"不存在的设备：{deviceId}");

        int channels = info?.Channels ?? -1;
        if (channels == -1)
            channels = DefaultChannels;
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "声道数必须大于 0。");

        int sampleRate = info?.SampleRate ?? -1;
        if (sampleRate == -1)
            sampleRate = DefaultSampleRate;
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "采样率必须大于 0。");

        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(SoftwareAudioSystem));

            VirtualAudioDevice device = new(this, new AudioDeviceInfo
            {
                Id = "Virtual:Default",
                Name = "Virtual Audio Device",
                IsDefault = true,
                IsEnabled = true,
            }, channels, sampleRate);
            devices.Add(device);
            return device;
        }
    }

    public virtual IReadOnlyList<AudioDeviceInfo> GetInputDevices()
    {
        return new[]
        {
            new AudioDeviceInfo { Id = "Virtual:Default", Name = "Virtual Audio Input", IsDefault = true, IsEnabled = true },
        };
    }

    public virtual IAudioInput CreateInput(AudioDeviceCreateInfo info = null)
    {
        string deviceId = info?.DeviceId;
        if (!string.IsNullOrEmpty(deviceId) && deviceId != "Virtual:Default")
            throw new ArgumentOutOfRangeException(nameof(info), $"不存在的输入设备：{deviceId}");

        int channels = info?.Channels ?? -1;
        if (channels == -1)
            channels = DefaultChannels;
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "声道数必须大于 0。");

        int sampleRate = info?.SampleRate ?? -1;
        if (sampleRate == -1)
            sampleRate = DefaultSampleRate;
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "采样率必须大于 0。");

        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(SoftwareAudioSystem));

            VirtualAudioInput input = new(
                this,
                new AudioDeviceInfo
                {
                    Id = "Virtual:Default",
                    Name = "Virtual Audio Input",
                    IsDefault = true,
                    IsEnabled = true,
                },
                channels,
                sampleRate
            );
            inputs.Add(input);
            return input;
        }
    }

    internal void RemoveInput(IAudioInput input)
    {
        lock (Sync)
            inputs.Remove(input);
    }

    public virtual IAudioChannel CreateChannel(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到音频文件。", path);
        using var fs = File.OpenRead(path);
        return CreateChannel(fs);
    }

    public virtual IAudioChannel CreateChannel(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        var decoded = VirtualWavDecoder.Decode(stream);
        return RegisterChannel(decoded.Samples, decoded.Channels, decoded.SampleRate);
    }

    public virtual IAudioChannel CreateChannel(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        return CreateChannel(new MemoryStream(data, writable: false));
    }

    public virtual IAudioChannel CreateChannel(Stream pcm, AudioFormat format, int channels, int sampleRate)
    {
        if (pcm == null)
            throw new ArgumentNullException(nameof(pcm));
        _ = format.BytesPerSample(); // 校验格式有效

        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(SoftwareAudioSystem));
            VirtualAudioChannel channel = new(this, pcm, format, channels, sampleRate);
            this.channels.Add(channel);
            return channel;
        }
    }

    public virtual IAudioChannel CreateChannel(byte[] pcm, AudioFormat format, int channels, int sampleRate)
    {
        if (pcm == null)
            throw new ArgumentNullException(nameof(pcm));
        return CreateChannel(new MemoryStream(pcm, writable: false), format, channels, sampleRate);
    }

    /// <summary>把解码好的 PCM 登记成一个 Channel（供派生后端复用软件混音层）。</summary>
    protected IAudioChannel RegisterChannel(float[] samples, int channels, int sampleRate)
    {
        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(SoftwareAudioSystem));
            VirtualAudioChannel channel = new(
                this,
                new PcmFloatStream(samples),
                AudioFormat.Float32,
                channels,
                sampleRate,
                ownsStream: false
            );
            this.channels.Add(channel);
            return channel;
        }
    }

    /// <summary>查找正在使用指定设备的 Output（派生后端的设备回调据此取混音树根）。</summary>
    public VirtualAudioOutput FindOutputForDevice(VirtualAudioDevice device)
    {
        lock (Sync)
        {
            foreach (var output in outputs)
            {
                var devs = output.Devices;
                for (int i = 0; i < devs.Count; i++)
                    if (ReferenceEquals(devs[i], device))
                        return output;
            }
            return null;
        }
    }

    public virtual IAudioOutput CreateOutput(params IAudioDevice[] devices)
    {
        if (devices == null || devices.Length == 0)
            throw new ArgumentException("至少需要一个设备。", nameof(devices));

        VirtualAudioDevice[] arr = new VirtualAudioDevice[devices.Length];
        for (int i = 0; i < devices.Length; i++)
        {
            if (devices[i] is not VirtualAudioDevice d || d.System != this)
                throw new ArgumentException("设备必须属于同一音频系统。", nameof(devices));
            if (d.IsDisposed)
                throw new ObjectDisposedException(nameof(IAudioDevice));
            arr[i] = d;
        }

        if (arr.Length > 1)
        {
            if (!Capabilities.HasFlag(AudioCapabilities.MultiOutput))
                throw new NotSupportedException("当前后端不支持多输出。");
            for (int i = 1; i < arr.Length; i++)
            {
                if (arr[i].Channels != arr[0].Channels || arr[i].SampleRate != arr[0].SampleRate)
                    throw new ArgumentException("多输出要求所有设备同声道数、同采样率。", nameof(devices));
                if (Array.IndexOf(arr, arr[i], 0, i) >= 0)
                    throw new ArgumentException("多输出不能重复传入同一个设备实例。", nameof(devices));
            }
        }

        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(SoftwareAudioSystem));
            VirtualAudioOutput output = new(this, arr);
            outputs.Add(output);
            return output;
        }
    }

    public void Post(Action action)
    {
        if (action == null || disposed)
            return;
        try
        {
            postQueue.Add(action);
        }
        catch (InvalidOperationException)
        {
            // 队列已关闭（系统正在释放）
        }
    }

    internal void RemoveOutput(VirtualAudioOutput output)
    {
        lock (Sync)
            outputs.Remove(output);
    }

    internal void RemoveDevice(VirtualAudioDevice device)
    {
        lock (Sync)
            devices.Remove(device);
    }

    public void RemoveChannel(IAudioChannel channel)
    {
        lock (Sync)
            channels.Remove(channel);
    }

    /// <summary>
    /// 供各 Channel 实现复用的播放实例创建：校验 Output/Group 归属并挂到树上。
    /// 调用方需已持有 <see cref="Sync"/> 锁。
    /// </summary>
    public VirtualAudio CreateAudioCore(IPcmChannelSource channel, IAudioOutput output, IAudioGroup group)
    {
        if (output is not VirtualAudioOutput vOutput || vOutput.System != this)
            throw new ArgumentException("Output 必须属于同一音频系统。", nameof(output));
        if (vOutput.IsDisposed)
            throw new ObjectDisposedException(nameof(IAudioOutput));

        VirtualAudioGroup vGroup = null;
        if (group != null)
        {
            if (group is not VirtualAudioGroup g || g.Output != output)
                throw new ArgumentException("Group 必须属于同一个 Output。", nameof(group));
            if (g.IsDisposed)
                throw new ObjectDisposedException(nameof(IAudioGroup));
            vGroup = g;
        }

        VirtualAudio audio = new(this, channel, vOutput, vGroup);
        vGroup?.AddAudio(audio);
        return audio;
    }

    private void MixLoop()
    {
        Stopwatch sw = Stopwatch.StartNew();
        double last = sw.Elapsed.TotalSeconds;
        while (!disposed)
        {
            Thread.Sleep(10);
            double now = sw.Elapsed.TotalSeconds;
            double dt = now - last;
            last = now;
            if (dt <= 0 || disposed)
                continue;

            lock (Sync)
            {
                if (disposed)
                    break;
                foreach (var output in outputs.ToArray())
                    output.Mix(dt);
            }
        }
    }

    private void PostLoop()
    {
        foreach (var action in postQueue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error($"[VirtualAudio] 事件回调异常：{ex}");
            }
        }
    }

    public virtual void Dispose()
    {
        List<VirtualAudioOutput> outs;
        List<IAudioChannel> chans;
        List<VirtualAudioDevice> devs;
        List<IAudioInput> ins;
        lock (Sync)
        {
            if (disposed)
                return;
            disposed = true;
        }

        // 先通知订阅者（虚拟套壳）：让它们在自己名下对象还活着时先释放
        Disposing?.Invoke(this);

        lock (Sync)
        {
            outs = new(outputs);
            ins = new(inputs);
            chans = new(channels);
            devs = new(devices);
            outputs.Clear();
            inputs.Clear();
            channels.Clear();
            devices.Clear();
        }

        postQueue.CompleteAdding();

        foreach (var output in outs)
        {
            try { output.Dispose(); }
            catch (Exception ex) { Log.Error($"[VirtualAudio] 释放 Output 异常：{ex}"); }
        }
        foreach (var input in ins)
        {
            try { input.Dispose(); }
            catch (Exception ex) { Log.Error($"[VirtualAudio] 释放 Input 异常：{ex}"); }
        }
        foreach (var channel in chans)
        {
            try { channel.Dispose(); }
            catch (Exception ex) { Log.Error($"[VirtualAudio] 释放 Channel 异常：{ex}"); }
        }
        foreach (var device in devs)
        {
            try { device.Dispose(); }
            catch (Exception ex) { Log.Error($"[VirtualAudio] 释放 Device 异常：{ex}"); }
        }

        if (mixThread != null && Thread.CurrentThread != mixThread)
            mixThread.Join(1000);
        if (Thread.CurrentThread != postThread)
            postThread.Join(1000);

        GC.SuppressFinalize(this);
    }
}
