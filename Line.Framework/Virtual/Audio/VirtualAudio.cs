using System.Runtime.InteropServices;
using Line.Framework.Audio;
using Line.Framework.Types;
using Line.Framework.Audio.Plugins;
namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频播放实例：在虚拟时钟推进时按 Speed/Pitch 重采样读取 Channel 的 PCM，
/// 经自身插件与音量后向所属 Group 混音。
/// </summary>
public sealed class VirtualAudio : IAudio
{
    private DynamicValue<double> volume = new(1.0);

    /// <inheritdoc />
    public DynamicValue<double> Volume
    {
        get => volume;
        set => volume = value ?? new DynamicValue<double>(1.0);
    }

    private readonly SoftwareAudioSystem system;
    private readonly IPcmChannelSource channel;
    private readonly VirtualAudioOutput output;
    private VirtualAudioGroup group;

    private readonly List<IAudioPlugin> plugins = new();
    private readonly float[] peaks;
    private float[] scratch = [];
    private int tailRemaining;

    // 最近窗口（用于瞬时 dB 与频点 dB）：原始（插件/音量之前）与处理后两份。
    private const int SpectrumWindowFrames = 2048;
    private readonly float[][] rawWindow;
    private readonly float[][] processedWindow;
    private int windowWrite;
    private int windowFill;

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
                if (channel.IsSeekable)
                {
                    positionFrames = Math.Clamp(frames, 0, channel.SeekUpperBound);
                }
                else
                {
                    // 流式 Channel 只能定位到当前缓冲窗口 [BaseFrame, BufferedFrames] 内；
                    // 已被自动卸载的历史帧不可回放。
                    if (frames < channel.BaseFrame)
                    {
                        if (frames < 0 && channel.BaseFrame == 0)
                            frames = 0;
                        else
                            throw new NotSupportedException("流式 Channel 的这段历史已被卸载，无法定位。");
                    }
                    if (frames > channel.BufferedFrames)
                        throw new NotSupportedException("流式 Channel 只能定位到已缓冲的位置。");
                    positionFrames = frames;
                }
                // 定位后清掉尾音排空计数与插件内部状态（避免上一次位置的幽灵尾音）
                tailRemaining = 0;
                ResetPlugins();
                // 立即上报新位置：显式 seek 后、下次混音前，别的实例不能把目标位置的帧卸掉
                channel.ReportPosition(this, positionFrames);
            }
        }
    }

    public TimeSpan Length => channel.Length;


    public DynamicValue<float> Speed { get; } = new(1f);

    public DynamicValue<float> Pitch { get; } = new(0f);

    public DynamicValue<bool> Loop { get; } = new(false);

    public int ChannelCount => channel.ChannelCount;

    private volatile Stream outputWriter;

    /// <inheritdoc />
    public Stream OutputWriter
    {
        get => outputWriter;
        set
        {
            lock (system.Sync)
            {
                if (disposed)
                {
                    if (value == null)
                        return;
                    throw new ObjectDisposedException(nameof(IAudio));
                }
                outputWriter = value;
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

    public float GetInstantDb(bool includeEffects = false)
    {
        lock (system.Sync)
        {
            int fill = windowFill;
            if (fill <= 0)
                return system.MinDb;
            var windows = includeEffects ? processedWindow : rawWindow;
            double sum = 0;
            int channels = windows.Length;
            for (int c = 0; c < channels; c++)
            {
                float[] w = windows[c];
                for (int i = 0; i < fill; i++)
                {
                    int idx = (windowWrite - fill + i + SpectrumWindowFrames * 2) % SpectrumWindowFrames;
                    float v = w[idx];
                    sum += v * v;
                }
            }
            double rms = Math.Sqrt(sum / Math.Max(1, fill * channels));
            return AudioMath.LinearToDb((float)rms, system.MinDb);
        }
    }

    public float GetFrequencyDb(float frequencyHz, bool includeEffects = false)
    {
        lock (system.Sync)
        {
            int fill = windowFill;
            // 窗口在 MixInto 里按输出帧率采集（scratch 已重采样到 outSampleRate），
            // 频率分析必须用输出采样率，而不是源 Channel 的采样率。
            int sr = output.SampleRate;
            if (fill <= 0 || frequencyHz <= 0f || sr <= 0 || frequencyHz >= sr * 0.5f)
                return system.MinDb;

            var windows = includeEffects ? processedWindow : rawWindow;
            double w0 = 2.0 * Math.PI * frequencyHz / sr;
            double coeff = 2.0 * Math.Cos(w0);

            // Hann 窗及其相干增益
            int n = Math.Min(fill, SpectrumWindowFrames);
            double windowSum = 0;
            double maxAmp = 0;
            int start = windowWrite - n;
            for (int c = 0; c < windows.Length; c++)
            {
                float[] w = windows[c];
                double s1 = 0, s2 = 0;
                for (int i = 0; i < n; i++)
                {
                    int idx = (start + i + SpectrumWindowFrames * 2) % SpectrumWindowFrames;
                    double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / Math.Max(1, n - 1)));
                    double x = w[idx] * hann;
                    double s0 = x + coeff * s1 - s2;
                    s2 = s1;
                    s1 = s0;
                }
                double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
                double mag = Math.Sqrt(Math.Max(0.0, power));
                if (windowSum == 0)
                    windowSum = 0.5 * n; // Hann 窗的系数和（近似）
                double amp = mag / (windowSum * 0.5); // 单边幅度归一化
                if (amp > maxAmp)
                    maxAmp = amp;
            }
            return AudioMath.LinearToDb((float)maxAmp, system.MinDb);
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

    /// <summary>是否已释放（Channel 的活跃位置表据此清掉自己）。</summary>
    public bool IsDisposed => disposed;

    internal VirtualAudio(SoftwareAudioSystem system, IPcmChannelSource channel,
        VirtualAudioOutput output, VirtualAudioGroup group)
    {
        this.system = system;
        this.channel = channel;
        this.output = output;
        this.group = group;
        peaks = new float[channel.ChannelCount];
        rawWindow = new float[channel.ChannelCount][];
        processedWindow = new float[channel.ChannelCount][];
        for (int c = 0; c < channel.ChannelCount; c++)
        {
            rawWindow[c] = new float[SpectrumWindowFrames];
            processedWindow[c] = new float[SpectrumWindowFrames];
        }
        // 流式 Channel 已卸载的历史不可回放：新实例从当前窗口起点开始。
        positionFrames = channel.BaseFrame;
    }

    public void Play(bool restart = false)
    {
        lock (system.Sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(IAudio));

            long total = channel.BufferedFrames;
            bool resetPosition = false;
            if (restart)
            {
                positionFrames = channel.BaseFrame;
                resetPosition = true;
            }
            else if (!Loop.Value && channel.IsComplete && total > 0 && positionFrames >= total)
            {
                positionFrames = channel.BaseFrame;
                resetPosition = true;
            }
            // 从头/播完重播时清掉尾音排空计数并复位插件内部状态
            if (resetPosition)
            {
                tailRemaining = 0;
                ResetPlugins();
            }

            // 从头/自然播完后复位也立即上报，避免被其它实例的卸载越过重启点
            channel.ReportPosition(this, positionFrames);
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
            positionFrames = channel.BaseFrame;
            tailRemaining = 0;
            ResetPlugins();
            channel.ReportPosition(this, positionFrames);
            Array.Clear(peaks);
            ClearWindows();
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
            tailRemaining = 0;
            outputWriter = null;
            Array.Clear(peaks);
            ClearWindows();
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
    /// 调用方必须持有 <see cref="SoftwareAudioSystem.Sync"/>。
    /// </summary>
    internal void MixInto(float[] target, int frames, double outSampleRate, double rateScale = 1.0)
    {
        if (disposed || state != PlayState.Playing)
        {
            Array.Clear(peaks);
            // 暂停/停止后实例输出静音：分析窗口也要清掉，否则瞬时/频点 dB 会一直报最后的信号。
            if (windowFill > 0)
                ClearWindows();
            return;
        }

        int srcCh = channel.ChannelCount;
        if (srcCh <= 0)
        {
            Array.Clear(peaks);
            return;
        }

        int outCh = output.ChannelCount;
        int needed = frames * srcCh;
        if (scratch.Length < needed)
            scratch = new float[needed];
        Array.Clear(scratch, 0, needed);

        float speedValue = Speed.Value;
        if (float.IsNaN(speedValue) || speedValue <= 0f)
            speedValue = 1f;
        float pitchValue = Pitch.Value;
        if (float.IsNaN(pitchValue))
            pitchValue = 0f;
        float speed = Math.Clamp(speedValue, 0.01f, 16f);
        float pitch = Math.Clamp(pitchValue, -48f, 48f);

        // 挂在 Audio 上的变速插件（SpeedPlugin）：与本实例 Speed、父 Group 传下来的 rateScale 叠乘
        double pluginScale = rateScale;
        var pluginSnapshot = plugins.ToArray();
        for (int pi = 0; pi < pluginSnapshot.Length; pi++)
        {
            if (pluginSnapshot[pi] is SpeedPlugin sp && !sp.IsDisposed && sp.Enabled)
                pluginScale *= sp.Speed;
        }

        double rate = speed * Math.Pow(2.0, pitch / 12.0) * pluginScale * channel.SampleRate / outSampleRate;

        bool loop = Loop.Value;
        bool ended = false;
        int rendered = 0;
        int i = 0;
        while (i < frames)
        {
            long idx = (long)Math.Floor(positionFrames);
            // 需要第 idx 帧及（插值用的）下一帧；流式数据不够时按需从流里读。
            bool hasFrame = channel.EnsureFrame(idx);
            if (!hasFrame)
            {
                if (!channel.IsComplete)
                    break; // 流暂时没有数据（欠载）：剩余帧保持静音

                long total = channel.BufferedFrames;
                if (loop && channel.IsSeekable && total > 0)
                {
                    positionFrames %= total;
                    continue;
                }

                positionFrames = total;
                ended = true;
                break;
            }

            double frac = positionFrames - idx;
            long idx2 = idx + 1;
            if (!channel.EnsureFrame(idx2))
            {
                if (loop && channel.IsSeekable && channel.IsComplete && channel.BufferedFrames > 0)
                    idx2 = 0;
                else
                    idx2 = idx; // 最后一帧或下一帧还没到：不插值
            }

            int dst = i * srcCh;
            for (int c = 0; c < srcCh; c++)
            {
                float a = channel.GetSample(idx, c);
                float b = channel.GetSample(idx2, c);
                scratch[dst + c] = a + (float)((b - a) * frac);
            }

            positionFrames += rate;
            i++;
            rendered = i;
        }

        // 尾音排空：源播完后，带尾音的插件（混响/延迟等）继续处理静音块，
        // 直到尾音衰完才真正进入 Stopped / 触发 Ended。
        if (ended && tailRemaining <= 0)
        {
            int tailFrames = 0;
            // tailRemaining 按输出帧（outSampleRate）递减，尾音长度也必须按输出采样率算，
            // 否则素材采样率与设备采样率不同时尾音长度会被拉长/缩短。
            int tailRate = (int)Math.Max(1.0, Math.Round(outSampleRate));
            foreach (var p in pluginSnapshot)
            {
                if (!p.IsDisposed && p.Enabled && p is IAudioTailPlugin tp)
                    tailFrames = Math.Max(tailFrames, tp.TailFrames(tailRate));
            }
            if (tailFrames > 0)
                tailRemaining = tailFrames;
        }
        if (ended && tailRemaining > 0)
        {
            int remaining = frames - rendered;
            if (remaining > 0)
            {
                // scratch 的未渲染部分在块开始时已清零：直接把整块交给插件链生成尾音
                rendered = frames;
                tailRemaining -= remaining;
            }
        }

        // 上报当前位置：流式 Channel 据此自动卸载所有存活 Audio 都已消费的历史帧。
        channel.ReportPosition(this, positionFrames);

        if (rendered == 0)
        {
            Array.Clear(peaks);
            if (!channel.IsComplete)
            {
                // 欠载（流暂时没数据）：本块输出静音，分析窗口必须跟着推进/清零，
                // 否则 GetInstantDb / GetFrequencyDb 会一直报最后一次非静音信号。
                PushSilenceWindows(frames, srcCh);
            }
            else
            {
                // 已到末尾/没有可播数据：窗口记为静音
                ClearWindows();
            }
            if (ended)
                RaiseEnded();
            return;
        }

        // 保存原始窗口（插件/音量之前）；与处理后窗口共用同一写起点
        int windowWriteStart = windowWrite;
        PushWindowAt(rawWindow, scratch, rendered, srcCh, windowWriteStart);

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
        float gain = (float)AudioMath.ReadVolume(volume);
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

        // 保存处理后窗口（插件 + 自身音量之后），与原始窗口同一时间轴
        PushWindowAt(processedWindow, scratch, rendered, srcCh, windowWriteStart);
        windowWrite = (windowWriteStart + rendered) % SpectrumWindowFrames;
        windowFill = Math.Min(SpectrumWindowFrames, windowFill + rendered);
        // 本块只渲染出前缀（流欠载）：剩余帧实际输出静音，也要计入分析窗口
        if (rendered < frames && !channel.IsComplete)
            PushSilenceWindows(frames - rendered, srcCh);

        // 输出录制：把最终输出（经插件与自身音量后、源声道/源采样率）写入传入的流
        Stream writer = outputWriter;
        if (writer != null)
        {
            try
            {
                writer.Write(MemoryMarshal.AsBytes(scratch.AsSpan(0, rendered * srcCh)));
            }
            catch (Exception ex)
            {
                Log.Error($"[VirtualAudio] 写入录制流失败：{ex}");
                outputWriter = null;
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

        if (ended && tailRemaining <= 0)
            RaiseEnded();
    }

    private void PushSilenceWindows(int frames, int channels)
    {
        if (frames <= 0 || rawWindow == null)
            return;
        int start = windowWrite;
        for (int f = 0; f < frames; f++)
        {
            int idx = (start + f) % SpectrumWindowFrames;
            for (int c = 0; c < channels; c++)
            {
                rawWindow[c][idx] = 0f;
                processedWindow[c][idx] = 0f;
            }
        }
        windowWrite = (start + frames) % SpectrumWindowFrames;
        windowFill = Math.Min(SpectrumWindowFrames, windowFill + frames);
    }

    private static void PushWindowAt(float[][] window, float[] data, int frames, int channels, int startWrite)
    {
        if (window == null || window.Length != channels)
            return;
        for (int f = 0; f < frames; f++)
        {
            int idx = (startWrite + f) % SpectrumWindowFrames;
            int src = f * channels;
            for (int c = 0; c < channels; c++)
                window[c][idx] = data[src + c];
        }
    }

    private void ClearWindows()
    {
        foreach (var w in rawWindow)
            Array.Clear(w);
        foreach (var w in processedWindow)
            Array.Clear(w);
        windowWrite = 0;
        windowFill = 0;
    }

    /// <summary>
    /// 复位带内部状态的插件（混响延迟线/EQ 滤波状态/变调环形缓冲），
    /// 用于定位/停止/从头重播时清掉上一次播放位置残留的音频（避免「幽灵尾音」）。
    /// 调用方需持有 system.Sync（与音频线程「先 system.Sync 再插件锁」的顺序一致）。
    /// </summary>
    private void ResetPlugins()
    {
        foreach (var plugin in plugins)
        {
            if (plugin.IsDisposed)
                continue;
            if (plugin is IAudioResetPlugin resettable)
                resettable.ResetState();
        }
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
