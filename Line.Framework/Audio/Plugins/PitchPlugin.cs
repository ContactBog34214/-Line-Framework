namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 变调插件（保持时长、改变音高）：两阶段流式移调器 —— WSOLA 时间伸缩 + 线性重采样。
/// <para>
/// 与 <see cref="SpeedPlugin"/> 的区别：SpeedPlugin 变速同时变调（重采样）；
/// 本插件不改时长、只改音高（±半音）。两者叠加可「抵消变速变调」：
/// 例如 <c>Speed = 2</c> 时音高升高 12 个半音，挂
/// <c>PitchPlugin(-12)</c> 即可把音高拉回原调（公式 <c>semitones = -12·log2(rate)</c>）。
/// </para>
/// <para>
/// 实现：分析帧长 30ms、50% 重叠 Hann 窗的 WSOLA 按步长 <c>hop / ratio</c> 读取输入
/// （时间伸缩 ratio 倍），再用步长 <c>ratio</c> 线性插值重采样回原时长（音高 × ratio），
/// 两阶段合成后时长不变。WSOLA 的搜索中心是上一帧延续位置，搜索范围覆盖伸缩偏移。
/// 稳态处理不分配托管内存（环形缓冲与 dry/wet 缓冲预分配）。有约一个分析帧量级的算法延迟。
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
    private int hopLen; // H
    private int searchLen; // S
    private float[] window = [];
    private double ratio = 1.0;
    private double inputHop = 1.0; // 每个 WSOLA 帧推进的输入帧数 = H / ratio
    private int primeFrames; // 启动预卷：攒够这些输入帧后才开始出声（稳态延迟余量）

    // 环形输入（交错样本，绝对帧取模寻址）
    private float[] inRing = [];
    private int inRingFrames;
    private long inputTotal;

    // WSOLA 伸缩后的中间环形缓冲
    private float[] stRing = [];
    private int stRingFrames;
    private long stProducedUntil; // 已累加到该伸缩帧（不含）
    private long stOutNext; // 下一帧的伸缩时间轴放置位置（按 H 推进）
    private double stConsumePos; // 重采样读取位置（伸缩时间轴）
    private bool hasGrain;
    private long prevGrainStart;
    private long stClearPos; // 伸缩缓冲里已消费可清零到的位置 // 上一 WSOLA 帧在输入时间轴上的起点

    // 复用缓冲（避免音频回调内分配）
    private float[] wetScratch = [];
    private float[] dryScratch = [];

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

        // 音高为 0：直通
        if (Math.Abs(semi) < 0.001f)
        {
            ResetState();
            return;
        }

        int total = frames * channels;
        if (wetScratch.Length < total)
        {
            wetScratch = new float[total];
            if (mix < 1f)
                dryScratch = new float[total];
        }
        if (mix < 1f && dryScratch.Length < total)
            dryScratch = new float[total];

        float w = mix;
        if (w < 1f)
            samples.Slice(0, total).CopyTo(dryScratch);

        // 1) 输入写入环形缓冲
        for (int f = 0; f < frames; f++)
        {
            long pos = inputTotal + f;
            int slot = (int)(pos % inRingFrames) * channels;
            int src = f * channels;
            for (int c = 0; c < channels; c++)
                inRing[slot + c] = samples[src + c];
        }
        inputTotal += frames;

        // 2) 生成输出帧：对每一帧先从伸缩缓冲按 ratio 读取，不够时先补 WSOLA 帧
        int produced = 0;
        for (int f = 0; f < frames; f++)
        {
            // 启动预卷：攒够输入才开始出声（这段输出静音，不推进读取位置）
            if (inputTotal < primeFrames)
                continue;
            long i0 = (long)Math.Floor(stConsumePos);
            // 下一帧 WSOLA 粒度的输出起点是「上一帧起点 + H」，必须提前到消费点之前
            // 生成（否则它的前半段会落在已消费已清零的区域里）。
            if (stProducedUntil <= i0 + 1 + hopLen)
            {
                EnsureStretchUntil(i0 + 1 + hopLen, channels);
                if (stProducedUntil <= i0 + 1)
                {
                    // 启动预卷阶段：这一帧还没有可读数据，输出静音但不推进读取位置
                    // （避免丢失数据；延迟恒定在约一个分析帧）。
                    continue;
                }
            }
            float frac = (float)(stConsumePos - i0);
            int dst = produced * channels;
            int s0 = (int)(i0 % stRingFrames) * channels;
            int s1 = (int)((i0 + 1) % stRingFrames) * channels;
            for (int c = 0; c < channels; c++)
            {
                float a = stRing[s0 + c];
                float b = stRing[s1 + c];
                wetScratch[dst + c] = a + (b - a) * frac;
            }
            stConsumePos += ratio;
            produced++;

            // 消费过的伸缩帧清零，供后续粒度复用（保留当前插值读取所需的两帧）
            long clearTo = (long)Math.Floor(stConsumePos);
            while (stClearPos < clearTo)
            {
                int cs = (int)(stClearPos % stRingFrames) * channels;
                for (int c = 0; c < channels; c++)
                    stRing[cs + c] = 0f;
                stClearPos++;
            }
        }

        // 3) 写回
        if (w >= 1f)
        {
            wetScratch.AsSpan(0, produced * channels).CopyTo(samples);
            samples.Slice(produced * channels, total - produced * channels).Clear();
        }
        else
        {
            for (int i = 0; i < produced * channels; i++)
                samples[i] = dryScratch[i] * (1f - w) + wetScratch[i] * w;
            for (int i = produced * channels; i < total; i++)
                samples[i] = dryScratch[i] * (1f - w);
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

        cachedChannels = channels;
        cachedSampleRate = sampleRate;
        cachedSemitones = semi;
        ratio = Math.Pow(2.0, semi / 12.0);

        int l = Math.Max(64, (int)Math.Round(sampleRate * 0.03));
        l += l & 1;
        frameLen = l;
        hopLen = l / 2;
        // 搜索范围保持固定小窗口（±5ms）：只用于相位微调。不能大到覆盖
        // |H - H/ratio|，否则周期信号会直接对齐到「上一帧的自然延续」，
        // 使实际输入跳距退化成 H（丢失时间伸缩，再被重采样加速成削波/断续）。
        inputHop = hopLen / ratio;
        searchLen = Math.Max(16, (int)Math.Round(sampleRate * 0.005));

        window = new float[frameLen];
        for (int i = 0; i < frameLen; i++)
            window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / frameLen));

        // 预卷输入帧数：覆盖 WSOLA 分析窗口 + 搜索范围 + 预取余量（考虑降调时
        // 每个 WSOLA 帧推进 1/ratio 倍输入）。攒够后才开始消费，避免块粒度上的周期性欠载。
        primeFrames =
            frameLen
            + searchLen * 2
            + (int)Math.Ceiling(hopLen / Math.Min(ratio, 1.0)) * 2
            + 2048;

        // 输入环形缓冲：至少容纳 2 倍（分析帧 + 搜索范围）
        int maxInputSpan = frameLen + searchLen * 2 + (int)Math.Ceiling(inputHop) + 4096;
        inRingFrames = NextPow2(maxInputSpan * 2);
        inRing = new float[inRingFrames * channels];

        // 伸缩缓冲：重采样读取速度最大为 ratio（max 4），需要容纳 2 倍读取窗口
        int maxStretchSpan = frameLen + (int)Math.Ceiling(hopLen * Math.Max(ratio, 1.0)) * 2 + 256;
        stRingFrames = NextPow2(maxStretchSpan * 2);
        stRing = new float[stRingFrames * channels];

        // 缓冲重建后绝对时间轴必须一起重置（否则旧 inputTotal 会让新缓冲里的
        // 所有帧位置都落在窗口之外，表现是改半音后永久静音）。
        ResetState();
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
        Array.Clear(stRing);
        inputTotal = 0;
        stProducedUntil = 0;
        stOutNext = 0;
        stConsumePos = 0;
        hasGrain = false;
        prevGrainStart = 0;
        stClearPos = 0;
    }

    private float ReadInput(long frame, int channel, int channels)
    {
        if (frame < 0 || frame >= inputTotal)
            return 0f;
        int slot = (int)(frame % inRingFrames) * channels + channel;
        return inRing[slot];
    }

    /// <summary>读取位置是否仍在输入环形缓冲的有效窗口内（没被写指针覆盖）。</summary>
    private bool IsInputAvailable(long frame)
    {
        return frame >= 0 && frame + 2 < inputTotal && inputTotal - frame < inRingFrames - 4;
    }

    /// <summary>
    /// 按需生成 WSOLA 帧直到伸缩缓冲覆盖 <paramref name="neededFrame"/>。
    /// 只在消费点附近生成（不做无界预取），这样输入环形缓冲只需容纳
    /// 一个分析窗口 + 搜索范围 + 一个输入 hop 的积压。
    /// </summary>
    private void EnsureStretchUntil(long neededFrame, int channels)
    {
        int safety = 0;
        while (stProducedUntil <= neededFrame && safety++ < 8)
        {
            // 名义目标位置由伸缩输出时间轴直接换算（stOutNext / ratio），
            // 不用上一帧对齐后的起点累加 —— 否则每帧 ±search 的对齐偏移会累计成
            // 时间轴漂移（有效伸缩比偏掉、最终周期性欠载/音高错误）。
            long target = (long)Math.Round(stOutNext / ratio);

            // 候选搜索范围里至少 target 本身要完整可读
            if (!IsInputAvailable(target + frameLen + searchLen + 2))
                return;

            long start = target;
            if (hasGrain)
            {
                // 上一帧的「自然延续」：上一帧输出偏移 H 处对应的输入位置（1:1 读取）
                long refPos = prevGrainStart + hopLen;
                start = FindBestAlignment(target, refPos, channels);
                if (!IsInputAvailable(start + frameLen + 2))
                    return;
            }
            else if (!IsInputAvailable(start + frameLen + 2))
                return;

            GenerateGrain(start, channels);
            prevGrainStart = start;
            hasGrain = true;
        }
    }

    private long FindBestAlignment(long target, long refPos, int channels)
    {
        int compareLen = Math.Min(hopLen, 256);
        double bestScore = double.NegativeInfinity;
        long best = target;
        for (int d = -searchLen; d <= searchLen; d += 2)
        {
            long cand = target + d;
            if (cand < 0 || !IsInputAvailable(cand + compareLen + 2))
                continue;
            if (!IsInputAvailable(refPos + compareLen + 2))
                continue;

            double dot = 0,
                energy = 0;
            for (int i = 0; i < compareLen; i += 2)
            {
                double r = ReadInput(refPos + i, 0, channels);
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
        long outStart = stOutNext;
        stOutNext += hopLen;
        if (outStart + frameLen > stProducedUntil)
            stProducedUntil = outStart + frameLen;

        for (int i = 0; i < frameLen; i++)
        {
            float wi = window[i];
            int srcSlot = (int)((start + i) % inRingFrames) * channels;
            int dstSlot = (int)((outStart + i) % stRingFrames) * channels;
            for (int c = 0; c < channels; c++)
                stRing[dstSlot + c] += inRing[srcSlot + c] * wi;
        }
    }

    protected override void OnDispose()
    {
        lock (_lock)
        {
            inRing = [];
            stRing = [];
            window = [];
            wetScratch = [];
            dryScratch = [];
            inRingFrames = stRingFrames = 0;
            cachedChannels = -1;
            cachedSampleRate = -1;
        }
    }
}
