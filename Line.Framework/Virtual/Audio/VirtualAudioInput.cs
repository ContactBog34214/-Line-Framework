using System.Runtime.InteropServices;
using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频输入：不出声地「采集」——运行时按真实时钟产出静音帧（可选测试音），
/// 写入有界环形缓冲，供 <see cref="Read"/> 拉取或 <see cref="OpenStream"/> 串进播放。
/// <para>也是 miniaudio 输入（<c>MiniaudioAudioInput</c>）的基类：后端回调里调用
/// <see cref="PushFrames"/> 把采集到的帧喂进同一套缓冲 / 插件 / 电平逻辑。</para>
/// </summary>
public class VirtualAudioInput : IAudioInput
{
    /// <summary>输入自己的锁（状态 + 环缓冲 + 电平），与系统混音锁独立，避免回调/流读取死锁。</summary>
    protected readonly object Gate = new();

    private readonly Stream stream;
    private readonly InputRingBuffer ring;
    private readonly List<IAudioPlugin> plugins = new();
    private readonly float[] peaks;

    private AudioDeviceState state = AudioDeviceState.Active;
    private bool running;
    private bool disposed;

    // 虚拟输入的时钟与测试音
    private readonly System.Diagnostics.Stopwatch clock = new();
    private double lastTickSeconds;
    private double tonePhase;

    public IAudioSystem System { get; }

    public AudioDeviceInfo Info { get; protected set; }

    public int ChannelCount { get; }

    public int SampleRate { get; }

    public AudioDeviceState State
    {
        get
        {
            lock (Gate)
                return state;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (Gate)
                return running;
        }
    }

    public int FramesAvailable => ring.FramesAvailable;

    /// <summary>虚拟输入的测试音频率（Hz，0 = 静音）。仅 <see cref="VirtualAudioSystem"/> 用。</summary>
    public float ToneFrequency { get; set; }

    /// <summary>测试音幅值（0~1）。</summary>
    public float ToneAmplitude { get; set; } = 0.5f;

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
        lock (Gate)
        {
            float minDb = System.MinDb;
            int n = Math.Min(destination.Length, peaks.Length);
            for (int i = 0; i < n; i++)
                destination[i] = AudioMath.LinearToDb(peaks[i], minDb);
        }
    }

    public IReadOnlyList<IAudioPlugin> Plugins
    {
        get
        {
            lock (Gate)
                return plugins.ToArray();
        }
    }

    public event Action<IAudioInput> Lost;

    public event Action<IAudioInput> Recovered;

    protected internal bool IsDisposed => disposed;

    protected internal VirtualAudioInput(
        VirtualAudioSystem system,
        AudioDeviceInfo info,
        int channels,
        int sampleRate,
        int capacityFrames = 48000 * 2
    )
    {
        System = system ?? throw new ArgumentNullException(nameof(system));
        Info = info;
        ChannelCount = channels;
        SampleRate = sampleRate;
        ring = new InputRingBuffer(channels, capacityFrames);
        peaks = new float[channels];
        stream = new InputStream(this);
    }

    public void Start()
    {
        lock (Gate)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudioInput));
            if (running)
                return;
            running = true;
            clock.Restart();
            lastTickSeconds = 0;
            OnStartCore();
        }
    }

    public void Stop()
    {
        lock (Gate)
        {
            if (!running)
                return;
            running = false;
            OnStopCore();
            Monitor.PulseAll(Gate);
        }
    }

    /// <summary>子类启动原生采集的钩子（在 Gate 内调用——不要在这里阻塞等待回调）。</summary>
    protected virtual void OnStartCore() { }

    /// <summary>子类停止原生采集的钩子。</summary>
    protected virtual void OnStopCore() { }

    public int Read(Span<float> destination)
    {
        lock (Gate)
        {
            if (disposed)
                return 0;
            // 虚拟输入按真实时钟补帧
            PumpVirtualClock();
            return ring.Read(destination);
        }
    }

    /// <summary>
    /// 虚拟实现：按流逝时间生成静音/测试音帧并写入环缓冲。
    /// 持有 Gate。派生后端（miniaudio）不生成帧，由回调调 <see cref="PushFrames"/>。
    /// </summary>
    private void PumpVirtualClock()
    {
        if (!running || !IsVirtualGenerator)
            return;

        double now = clock.Elapsed.TotalSeconds;
        double dt = now - lastTickSeconds;
        if (dt <= 0)
            return;
        // 一次最多补 200ms，避免长时间没读时一次生成巨量数据
        if (dt > 0.2)
            dt = 0.2;
        lastTickSeconds = now;

        int frames = (int)Math.Round(dt * SampleRate);
        if (frames < 1)
            return;

        float amp = ToneAmplitude;
        float freq = ToneFrequency;
        int needed = frames * ChannelCount;
        float[] buf = new float[needed];
        if (freq > 0f && amp > 0f)
        {
            for (int f = 0; f < frames; f++)
            {
                float s = MathF.Sin((float)(2.0 * Math.PI * freq * tonePhase)) * amp;
                tonePhase += 1.0 / SampleRate;
                for (int c = 0; c < ChannelCount; c++)
                    buf[f * ChannelCount + c] = s;
            }
            if (tonePhase > 1e6)
                tonePhase %= 1.0;
        }
        PushFramesInner(buf, frames);
    }

    /// <summary>是否由虚拟时钟生成帧（虚拟输入 true；真实后端由回调推帧，改 false）。</summary>
    protected virtual bool IsVirtualGenerator => true;

    /// <summary>后端把采集到的帧喂进来（应用插件、更新电平、写入环缓冲并唤醒等待的流读取）。</summary>
    protected void PushFrames(ReadOnlySpan<float> samples, int frames)
    {
        lock (Gate)
        {
            if (disposed || !running || state != AudioDeviceState.Active)
                return;
            PushFramesInner(samples, frames);
            Monitor.PulseAll(Gate);
        }
    }

    /// <summary>持有 Gate：插件 → 电平 → 环缓冲。samples 已转成 float32 交错。</summary>
    protected void PushFramesInner(ReadOnlySpan<float> samples, int frames)
    {
        if (frames <= 0)
            return;

        // 拷贝一份再交给插件（就地修改）
        float[] work = new float[frames * ChannelCount];
        samples[..(frames * ChannelCount)].CopyTo(work);

        var list = plugins;
        for (int i = 0; i < list.Count; i++)
        {
            var plugin = list[i];
            if (plugin.IsDisposed || !plugin.Enabled)
                continue;
            if (plugin is IPcmAudioPlugin pcm)
                pcm.Process(work, ChannelCount, SampleRate);
        }

        Array.Clear(peaks);
        for (int f = 0; f < frames; f++)
        {
            int b = f * ChannelCount;
            for (int c = 0; c < ChannelCount; c++)
            {
                float abs = MathF.Abs(work[b + c]);
                if (abs > peaks[c])
                    peaks[c] = abs;
            }
        }

        ring.Write(work);
    }

    public void AddPlugin(IAudioPlugin plugin)
    {
        if (plugin == null)
            throw new ArgumentNullException(nameof(plugin));
        if (plugin.IsDisposed)
            throw new ObjectDisposedException(nameof(IAudioPlugin));

        lock (Gate)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudioInput));
            if (plugins.Contains(plugin))
                throw new InvalidOperationException("同一插件不能重复挂到同一个节点。");
            plugins.Add(plugin);
        }
        plugin.Disposed += OnPluginDisposed;
    }

    public bool RemovePlugin(IAudioPlugin plugin)
    {
        lock (Gate)
        {
            if (!plugins.Remove(plugin))
                return false;
        }
        plugin.Disposed -= OnPluginDisposed;
        return true;
    }

    private void OnPluginDisposed(IAudioPlugin plugin)
    {
        lock (Gate)
            plugins.Remove(plugin);
        plugin.Disposed -= OnPluginDisposed;
    }

    /// <summary>切到丢失态并（经逻辑线程）发出 <see cref="Lost"/>。</summary>
    protected void MarkLost()
    {
        lock (Gate)
        {
            if (disposed || state == AudioDeviceState.Lost)
                return;
            state = AudioDeviceState.Lost;
        }
        System.Post(() => Lost?.Invoke(this));
    }

    /// <summary>切回可用态并（经逻辑线程）发出 <see cref="Recovered"/>。</summary>
    protected void MarkRecovered()
    {
        lock (Gate)
        {
            if (disposed || state == AudioDeviceState.Active)
                return;
            state = AudioDeviceState.Active;
        }
        System.Post(() => Recovered?.Invoke(this));
    }

    public Stream OpenStream() => stream;

    public virtual void Dispose()
    {
        lock (Gate)
        {
            if (disposed)
                return;
            disposed = true;
            running = false;
            OnStopCore();
            foreach (var p in plugins)
                p.Disposed -= OnPluginDisposed;
            plugins.Clear();
            ring.Clear();
            Monitor.PulseAll(Gate);
        }
        (System as VirtualAudioSystem)?.RemoveInput(this);
        GC.SuppressFinalize(this);
    }

    /// <summary>把输入当浮点 PCM 字节流：有帧就返回，没有就等待；输入停止/释放后返回 0。</summary>
    private sealed class InputStream : Stream
    {
        private readonly VirtualAudioInput input;
        private float[] floatScratch = [];
        private byte[] bytePending = [];
        private int pendingOffset;
        private int pendingCount;

        public InputStream(VirtualAudioInput input) => this.input = input;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> destination)
        {
            if (destination.Length == 0)
                return 0;

            int written = 0;
            lock (input.Gate)
            {
                while (true)
                {
                    // 先把上次没拷完的字节吐出来
                    if (pendingCount > 0)
                    {
                        int take = Math.Min(pendingCount, destination.Length - written);
                        bytePending.AsSpan(pendingOffset, take).CopyTo(destination[written..]);
                        pendingOffset += take;
                        pendingCount -= take;
                        written += take;
                        if (written >= destination.Length)
                            return written;
                    }

                    if (input.disposed || !input.running)
                    {
                        // 停止且环缓冲已空 → 流结束
                        int frames = 0;
                        if (!input.disposed)
                        {
                            int maxFrames = destination.Length / (input.ChannelCount * sizeof(float));
                            if (maxFrames > 0)
                            {
                                int needFloats = maxFrames * input.ChannelCount;
                                if (floatScratch.Length < needFloats)
                                    floatScratch = new float[needFloats];
                                frames = input.ring.Read(floatScratch.AsSpan(0, needFloats));
                            }
                        }
                        if (frames <= 0)
                            return written;
                        int bytes = frames * input.ChannelCount * sizeof(float);
                        if (bytePending.Length < bytes)
                            bytePending = new byte[bytes];
                        MemoryMarshal.AsBytes(
                            floatScratch.AsSpan(0, frames * input.ChannelCount)
                        ).CopyTo(bytePending);
                        pendingOffset = 0;
                        pendingCount = bytes;
                        continue;
                    }

                    input.PumpVirtualClock();
                    int maxF = destination.Length / (input.ChannelCount * sizeof(float));
                    if (maxF <= 0)
                    {
                        // 目标不足一帧：给一个临时缓冲解一帧
                        maxF = 1;
                    }
                    int need = maxF * input.ChannelCount;
                    if (floatScratch.Length < need)
                        floatScratch = new float[need];
                    int readFrames = input.ring.Read(floatScratch.AsSpan(0, need));
                    if (readFrames <= 0)
                    {
                        // 没数据：等一下回调（Monitor.Wait 会释放 Gate）
                        Monitor.Wait(input.Gate, 50);
                        continue;
                    }

                    int readBytes = readFrames * input.ChannelCount * sizeof(float);
                    if (bytePending.Length < readBytes)
                        bytePending = new byte[readBytes];
                    MemoryMarshal.AsBytes(
                        floatScratch.AsSpan(0, readFrames * input.ChannelCount)
                    ).CopyTo(bytePending);
                    pendingOffset = 0;
                    pendingCount = readBytes;
                }
            }
        }
    }
}
