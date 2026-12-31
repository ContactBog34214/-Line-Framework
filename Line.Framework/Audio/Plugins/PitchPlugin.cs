namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 变调插件（保持时长、改变音高）：WSOLA（波形相似重叠相加）流式移调器。
/// <para>
/// 与 <see cref="SpeedPlugin"/> 的区别：SpeedPlugin 变速同时变调（重采样）；
/// 本插件不改时长、只改音高（±半音）。两者叠加可「抵消变速变调」：
/// 例如 <c>Speed = 2</c> 时音高升高 12 个半音，挂
/// <c>PitchPlugin(-12)</c> 即可把音高拉回原调（公式 <c>semitones = -12·log2(rate)</c>）。
/// </para>
/// <para>
/// 实现：分析帧长 30ms、50% 重叠的 Hann 窗；每帧按 <c>2^(semitones/12)</c> 的比例
/// 重采样读取输入，并用互相关在 ±5ms 内搜索最佳对齐位置，使相邻帧重叠部分平滑衔接。
/// 稳态处理不分配托管内存（环形缓冲预分配）。有约一个分析帧（30ms 量级）的算法延迟。
/// </para>
/// </summary>
public sealed class PitchPlugin : AudioPlugin, IPcmAudioPlugin
{
    private volatile float semitones;
    private volatile float mix = 1f;

    private readonly Lock _lock = new();

    // 配置缓存
    private int cachedChannels = -1;
    private int cachedSampleRate = -1;
    private float cachedSemitones = float.NaN;
    private int frameLen; // L
    private int hopLen; // H = L/2
    private int searchLen; // S
    private float[] window = [];
    private double ratio = 1.0;

    // 环形输入（交错样本，帧取模寻址）
    private float[] inRing = [];
    private int inRingFrames;
    private long inputTotal; // 已喂入的总帧数

    // 输出累加环形缓冲
    private float[] outRing = [];
    private int outRingFrames;
    private long outProducedUntil; // 已累加到该绝对帧（不含）
    private long outConsumePos; // 下一次 Process 从这里取输出
    private long prevGrainStart; // 上一帧的输入起始帧
    private long nextOutPos; // 下一帧的输出放置位置（固定 hop 推进）
    private bool hasGrain;

    public PitchPlugin(float semitones = 0f)
    {
        Semitones = semitones;
    }

    /// <inheritdoc />
    public override string Name => "Pitch";

    /// <summary>音高偏移（半音，-24~24；0 = 不变）。</summary>
    public float Semitones
    {
        get => semitones;
        set => semitones = float.IsNaN(value) ? 0f : Math.Clamp(value, -24f, 24f);
    }

    /// <summary>干湿混合（0 = 原声，1 = 全变调；默认 1）。</summary>
    public float Mix
    {
        get => mix;
        set => mix = float.IsNaN(value) ? 1f : Math.Clamp(value, 0f, 1f);
    }

    public void Process(Span<float> samples, int channels, int sampleRate)
    {
        lock (_lock)
            ProcessCore(samples, channels, sampleRate);
    }

    private void ProcessCore(Span<float> samples, int channels, int sampleRate)
    {
        if (channels <= 0 || sampleRate <= 0)
            return;
        int frames = samples.Length / channels;
        if (frames <= 0)
            return;

        float semi = semitones;
        EnsureConfig(channels, sampleRate, semi);

        // 干声副本（mix < 1 时用）
        float w = mix;
        float[] dry = null;
        if (w < 1f)
        {
            dry = new float[frames * channels];
            samples.Slice(0, frames * channels).CopyTo(dry);
        }

        // 音高为 0：直通（保持状态推进以免切换时爆音 —— 直接清空累积状态即可）
        if (Math.Abs(semi) < 0.001f)
        {
            ResetState();
            return;
        }

        // 1) 输入写入环形缓冲
        int needCapacity = (int)Math.Ceiling(frameLen * Math.Max(ratio, 1.0)) + searchLen + 64;
        for (int f = 0; f < frames; f++)
        {
            long pos = inputTotal + f;
            int slot = (int)(pos % inRingFrames) * channels;
            int src = f * channels;
            for (int c = 0; c < channels; c++)
                inRing[slot + c] = samples[src + c];
        }
        inputTotal += frames;

        // 2) 尽量生成分析帧
        TryGenerateGrains(channels);

        // 3) 从输出环形缓冲取 frames 帧
        float[] wet = new float[frames * channels];
        for (int f = 0; f < frames; f++)
        {
            long pos = outConsumePos + f;
            if (pos < outProducedUntil)
            {
                int slot = (int)(pos % outRingFrames) * channels;
                int dst = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    wet[dst + c] = outRing[slot + c];
                    outRing[slot + c] = 0f; // 消费后清零，供后续帧复用
                }
            }
            // 还没产生的部分保持 0（启动预卷期间的静音）
        }
        outConsumePos += frames;

        // 4) 写回（干湿混合）
        if (dry == null)
        {
            wet.AsSpan().CopyTo(samples);
        }
        else
        {
            int total = frames * channels;
            for (int i = 0; i < total; i++)
                samples[i] = dry[i] * (1f - w) + wet[i] * w;
        }
    }

    private void EnsureConfig(int channels, int sampleRate, float semi)
    {
        if (
            cachedChannels == channels
            && cachedSampleRate == sampleRate
            && cachedSemitones.Equals(semi)
        )
            return;

        bool sameRate = cachedChannels == channels && cachedSampleRate == sampleRate;
        cachedChannels = channels;
        cachedSampleRate = sampleRate;
        cachedSemitones = semi;
        ratio = Math.Pow(2.0, semi / 12.0);

        // 帧长约 30ms，取偶数；hop = L/2
        int l = Math.Max(64, (int)Math.Round(sampleRate * 0.03));
        l += l & 1;
        frameLen = l;
        hopLen = l / 2;
        searchLen = Math.Max(16, (int)Math.Round(sampleRate * 0.005));

        window = new float[frameLen];
        for (int i = 0; i < frameLen; i++)
            window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / frameLen));

        // 输入环形缓冲：容量取 2 的幂，至少容纳 2 倍最大分析读取窗口
        int maxSpan = (int)Math.Ceiling(frameLen * Math.Max(ratio, 1.0)) + searchLen * 2 + 256;
        inRingFrames = NextPow2(maxSpan * 2);
        inRing = new float[inRingFrames * channels];

        int outSpan = frameLen + 4096;
        outRingFrames = NextPow2(outSpan * 2);
        outRing = new float[outRingFrames * channels];

        // 采样率/声道数变了才重置时间轴；只是 Semitones 变化时保持连续
        if (!sameRate)
            ResetState();
        else
        {
            // 重新对齐：从当前输入位置继续
            prevGrainStart = inputTotal - Math.Min(inputTotal, frameLen);
            hasGrain = false;
        }
    }

    private static int NextPow2(int v)
    {
        int p = 1;
        while (p < v)
            p <<= 1;
        return p;
    }

    private void ResetState()
    {
        Array.Clear(inRing);
        Array.Clear(outRing);
        inputTotal = 0;
        outProducedUntil = 0;
        outConsumePos = 0;
        nextOutPos = 0;
        prevGrainStart = 0;
        hasGrain = false;
    }

    private float ReadInput(long frame, int channel, int channels)
    {
        if (frame < 0 || frame >= inputTotal)
            return 0f;
        int slot = (int)(frame % inRingFrames) * channels + channel;
        return inRing[slot];
    }

    private double ReadInputInterpolated(double frame, int channel, int channels)
    {
        long i0 = (long)Math.Floor(frame);
        float a = ReadInput(i0, channel, channels);
        float b = ReadInput(i0 + 1, channel, channels);
        double frac = frame - i0;
        return a + (b - a) * frac;
    }

    /// <summary>在 ring 里读取过会被覆盖的旧数据吗？只要写入总帧数 - 读取位置 &lt; 容量就安全。</summary>
    private bool IsAvailable(double frame)
    {
        return frame + 2 < inputTotal && inputTotal - frame < inRingFrames - 4;
    }

    private void TryGenerateGrains(int channels)
    {
        int safety = 0;
        while (safety++ < 4096)
        {
            long target = hasGrain ? prevGrainStart + hopLen : 0;
            // 需要的输入：候选帧窗口 + 参考对齐段
            double readEnd = target + frameLen * ratio + 2;
            double refEnd = hasGrain ? prevGrainStart + hopLen * ratio + 256 + 2 : 0;
            if (!IsAvailable(Math.Max(readEnd, refEnd)))
                break;

            long start = target;
            if (hasGrain)
            {
                // WSOLA 对齐：参考点是上一帧在 H 输出处的输入内容
                double refPos = prevGrainStart + hopLen * ratio;
                start = FindBestAlignment(target, refPos, channels);
            }

            GenerateGrain(start, channels);
            prevGrainStart = start;
            hasGrain = true;
        }
    }

    private long FindBestAlignment(long target, double refPos, int channels)
    {
        int compareLen = Math.Min(hopLen, Math.Max(32, (int)(hopLen * Math.Min(ratio, 1.0))));
        double bestScore = double.NegativeInfinity;
        long best = target;
        // 搜索范围 ±searchLen，步长 2 帧（足够且省算力）
        for (int d = -searchLen; d <= searchLen; d += 2)
        {
            long cand = target + d;
            if (cand < 0)
                continue;
            if (!IsAvailable(cand + compareLen + 1) || !IsAvailable(refPos + compareLen + 1))
                continue;

            double dot = 0, energy = 0;
            for (int i = 0; i < compareLen; i += 2)
            {
                double r = ReadInputInterpolated(refPos + i, 0, channels);
                double c = ReadInput(cand + i, 0, channels);
                dot += r * c;
                energy += c * c;
            }
            double score = dot / Math.Sqrt(energy + 1e-9);
            if (score > bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private void GenerateGrain(long start, int channels)
    {
        // 输出放置位置固定按 hop 推进（时间轴不随对齐搜索抖动）
        long outStart = nextOutPos;
        nextOutPos += hopLen;
        if (outStart + frameLen > outProducedUntil)
            outProducedUntil = outStart + frameLen;

        for (int i = 0; i < frameLen; i++)
        {
            double srcPos = start + i * ratio;
            float wi = window[i];
            long outPos = outStart + i;
            int slot = (int)(outPos % outRingFrames) * channels;
            for (int c = 0; c < channels; c++)
            {
                float v = (float)ReadInputInterpolated(srcPos, c, channels);
                outRing[slot + c] += v * wi;
            }
        }
    }

    protected override void OnDispose()
    {
        lock (_lock)
        {
            inRing = [];
            outRing = [];
            window = [];
            inRingFrames = outRingFrames = 0;
            cachedChannels = -1;
            cachedSampleRate = -1;
        }
    }
}
