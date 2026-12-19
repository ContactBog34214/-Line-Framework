using System.Collections.Concurrent;
using System.Diagnostics;
using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频系统：核心自带的纯托管实现（不依赖任何原生库）。
/// <para>
/// 用软件混音在静音时钟上推进所有 Audio 的位置并计算峰值电平，用于无头环境、
/// 测试语义，同时作为薄后端的参考实现（真实后端替换设备 I/O 与解码即可）。
/// </para>
/// <para>
/// 能力：<see cref="AudioCapabilities.MultiOutput"/>、<see cref="AudioCapabilities.DspPlugins"/>；
/// 不支持 <see cref="AudioCapabilities.Tempo"/>。
/// </para>
/// </summary>
public sealed class VirtualAudioSystem : IAudioSystem
{
    /// <summary>系统内部同步锁（混音线程与所有公共操作共用）。</summary>
    internal readonly object Sync = new();

    private readonly List<VirtualAudioDevice> devices = new();
    private readonly List<VirtualAudioOutput> outputs = new();
    private readonly List<VirtualAudioChannel> channels = new();
    private readonly BlockingCollection<Action> postQueue = new();
    private readonly Thread mixThread;
    private readonly Thread postThread;

    private volatile float minDb = AudioMath.DefaultMinDb;
    private volatile bool disposed;

    private const int DefaultChannels = 2;
    private const int DefaultSampleRate = 48000;

    public AudioCapabilities Capabilities =>
        AudioCapabilities.MultiOutput | AudioCapabilities.DspPlugins;

    public float MinDb
    {
        get => minDb;
        set => minDb = float.IsNaN(value) ? AudioMath.DefaultMinDb : Math.Min(0f, value);
    }

    public VirtualAudioSystem()
    {
        mixThread = new Thread(MixLoop) { IsBackground = true, Name = "VirtualAudio.Mix" };
        postThread = new Thread(PostLoop) { IsBackground = true, Name = "VirtualAudio.Post" };
        mixThread.Start();
        postThread.Start();
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        return new[]
        {
            new AudioDeviceInfo { Id = 0, Name = "Virtual Audio Device", IsDefault = true, IsEnabled = true },
        };
    }

    public IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null)
    {
        int deviceId = info?.DeviceId ?? -1;
        if (deviceId != -1 && deviceId != 0)
            throw new ArgumentOutOfRangeException(nameof(info), $"不存在的设备编号：{deviceId}");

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
                throw new ObjectDisposedException(nameof(VirtualAudioSystem));

            VirtualAudioDevice device = new(this, new AudioDeviceInfo
            {
                Id = 0,
                Name = "Virtual Audio Device",
                IsDefault = true,
                IsEnabled = true,
            }, channels, sampleRate);
            devices.Add(device);
            return device;
        }
    }

    public IAudioChannel CreateChannel(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到音频文件。", path);
        using var fs = File.OpenRead(path);
        return CreateChannel(fs);
    }

    public IAudioChannel CreateChannel(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        var decoded = VirtualWavDecoder.Decode(stream);
        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(VirtualAudioSystem));
            VirtualAudioChannel channel = new(this, decoded.Samples, decoded.Channels, decoded.SampleRate);
            channels.Add(channel);
            return channel;
        }
    }

    public IAudioOutput CreateOutput(params IAudioDevice[] devices)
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
            }
        }

        lock (Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(VirtualAudioSystem));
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

    internal void RemoveChannel(VirtualAudioChannel channel)
    {
        lock (Sync)
            channels.Remove(channel);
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

    public void Dispose()
    {
        List<VirtualAudioOutput> outs;
        List<VirtualAudioChannel> chans;
        List<VirtualAudioDevice> devs;
        lock (Sync)
        {
            if (disposed)
                return;
            disposed = true;
            outs = new(outputs);
            chans = new(channels);
            devs = new(devices);
            outputs.Clear();
            channels.Clear();
            devices.Clear();
        }

        postQueue.CompleteAdding();

        foreach (var output in outs)
        {
            try { output.Dispose(); }
            catch (Exception ex) { Log.Error($"[VirtualAudio] 释放 Output 异常：{ex}"); }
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

        if (Thread.CurrentThread != mixThread)
            mixThread.Join(1000);
        if (Thread.CurrentThread != postThread)
            postThread.Join(1000);

        GC.SuppressFinalize(this);
    }
}
