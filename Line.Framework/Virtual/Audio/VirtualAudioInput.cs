using System.Runtime.InteropServices;
using Line.Framework.Audio;
using Line.Framework.Types;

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

    private InputRingBuffer ring;
    private readonly List<IAudioPlugin> plugins = new();
    private float[] peaks;

    private AudioDeviceState state = AudioDeviceState.Active;
    private bool running;
    private bool disposed;

    // 虚拟输入的时钟与测试音
    private readonly System.Diagnostics.Stopwatch clock = new();
    private double lastTickSeconds;
    private double tonePhase;

    public IAudioSystem System { get; }

    public AudioDeviceInfo Info { get; protected set; }

    public int ChannelCount { get; protected set; }

    public int SampleRate { get; protected set; }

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

    private DynamicValue<double> volume = new(1.0);

    /// <inheritdoc />
    public DynamicValue<double> Volume
    {
        get => volume;
        set => volume = value ?? new DynamicValue<double>(1.0);
    }

    /// <summary>虚拟输入的测试音频率（Hz，0 = 静音）。仅 <see cref="SoftwareAudioSystem"/> 用。</summary>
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
        SoftwareAudioSystem system,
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
    }

    /// <summary>
    /// 更新实际协商到的采集格式（声道数/采样率）。用于后端起设备时才知道真实格式的场景
    /// （例如自动格式：单声道麦克风）。环缓冲与电平表按新格式重建。
    /// </summary>
    protected void ApplyFormat(int channels, int sampleRate)
    {
        if (channels <= 0)
            channels = 1;
        if (sampleRate <= 0)
            return;

        lock (Gate)
        {
            if (channels == ChannelCount && sampleRate == SampleRate)
                return;
            ChannelCount = channels;
            SampleRate = sampleRate;
            ring = new InputRingBuffer(channels, 48000 * 2);
            peaks = new float[channels];
        }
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

        // 输入音量（在插件之后、算电平/入环缓冲之前）
        float inputVol = (float)AudioMath.ReadVolume(volume);
        if (inputVol != 1f)
        {
            for (int i = 0; i < frames * ChannelCount; i++)
                work[i] *= inputVol;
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

    public Stream OpenStream() => new InputStream(this);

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
        (System as SoftwareAudioSystem)?.RemoveInput(this);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 把输入当浮点 PCM 字节流：<see cref="IPollablePcmStream"/> 非阻塞轮询（欠载返回 0 但不结束），
    /// 普通 <see cref="Stream.Read"/> 为阻塞版（没有数据会等回调；输入停止且读空后返回 0）。
    /// </summary>
    private sealed class InputStream : Stream, IPollablePcmStream
    {
        private readonly VirtualAudioInput input;
        private float[] floatScratch = [];

        // 字节队列：PollRead 请求的字节数可能不是整帧（例如 3 字节），
        // 从环缓冲按整帧取到的字节放这里，下次继续吐，避免「凑不齐一帧就永远等」。
        private byte[] queue = [];
        private int qHead;
        private int qTail;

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

        public bool IsEnded
        {
            get
            {
                lock (input.Gate)
                    return input.disposed
                        || (!input.running && input.ring.FramesAvailable == 0 && qHead == qTail);
            }
        }

        public int PollRead(Span<byte> destination)
        {
            lock (input.Gate)
            {
                if (input.disposed)
                    return 0;

                input.PumpVirtualClock();

                if (destination.Length == 0)
                    return 0;

                FillQueueLocked(destination.Length);

                int available = qTail - qHead;
                if (available <= 0)
                    return 0;

                int n = Math.Min(destination.Length, available);
                queue.AsSpan(qHead, n).CopyTo(destination);
                qHead += n;
                if (qHead == qTail)
                {
                    qHead = 0;
                    qTail = 0;
                }
                else if (qHead > 4096 && qHead * 2 > queue.Length)
                {
                    // 压缩队列头部，避免缓慢增长
                    int rest = qTail - qHead;
                    Buffer.BlockCopy(queue, qHead, queue, 0, rest);
                    qHead = 0;
                    qTail = rest;
                }
                return n;
            }
        }

        /// <summary>从环缓冲取帧补进字节队列，直到队列至少 minBytes 字节或环缓冲暂时没有数据。</summary>
        private void FillQueueLocked(int minBytes)
        {
            int frameBytes = input.ChannelCount * sizeof(float);
            if (frameBytes <= 0)
                return;

            while (qTail - qHead < minBytes)
            {
                int needBytes = minBytes - (qTail - qHead);
                int needFrames = (needBytes + frameBytes - 1) / frameBytes;
                if (needFrames <= 0)
                    break;

                int needFloats = needFrames * input.ChannelCount;
                if (floatScratch.Length < needFloats)
                    floatScratch = new float[needFloats];

                int frames = input.ring.Read(floatScratch.AsSpan(0, needFloats));
                if (frames <= 0)
                    break;

                int bytes = frames * frameBytes;
                if (qTail + bytes > queue.Length)
                {
                    int rest = qTail - qHead;
                    if (qHead > 0)
                    {
                        Buffer.BlockCopy(queue, qHead, queue, 0, rest);
                        qHead = 0;
                        qTail = rest;
                    }
                    if (qTail + bytes > queue.Length)
                        Array.Resize(ref queue, Math.Max(qTail + bytes, queue.Length * 2 + 1024));
                }

                MemoryMarshal.AsBytes(floatScratch.AsSpan(0, frames * input.ChannelCount))
                    .CopyTo(queue.AsSpan(qTail));
                qTail += bytes;
            }
        }

        public override int Read(Span<byte> destination)
        {
            // 阻塞版：有数据就返回；没数据等回调（Monitor.Wait 会释放 Gate）；结束返回 0。
            int written = 0;
            lock (input.Gate)
            {
                while (written < destination.Length)
                {
                    int n = PollRead(destination[written..]);
                    if (n > 0)
                    {
                        written += n;
                        continue;
                    }
                    if (IsEnded)
                        break;
                    Monitor.Wait(input.Gate, 50);
                }
            }
            return written;
        }
    }
}
