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
public sealed class PitchPlugin : AudioPlugin, IAudioTailPlugin, IAudioResetPlugin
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
    private int alignRadius; // 对齐搜索半径（至少覆盖名义目标与自然延续的偏移）
    private float[] alignRef = []; // 对齐搜索的参考段缓存（整次搜索复用，避免每候选重复读取）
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

        // 音高为 0：直通，且放在 EnsureConfig 之前 —— 否则默认构造（0 半音）的插件第一次
        // Process 也会在音频回调线程分配数百 KB 环形缓冲并清零，长期白占内存。
        // 只有从非零切回 0（或上次还留有状态）时才清一次状态。
        if (Math.Abs(semi) < 0.001f)
        {
            if (inputTotal != 0 || hasGrain)
                ResetState();
            return;
        }

        EnsureConfig(channels, sampleRate, semi);

        // 单块超过环形缓冲容量时（离线/批处理大块）分块处理：否则先写输入会把
        // 尚未生成粒度用到的历史帧覆盖掉，导致整块乃至后续都没有输出。
        int maxChunkFrames = Math.Max(1, inRingFrames / 4);
        if (frames > maxChunkFrames)
        {
            for (int off = 0; off < frames; off += maxChunkFrames)
            {
                int chunk = Math.Min(maxChunkFrames, frames - off);
                ProcessCore(
                    samples.Slice(off * channels, chunk * channels),
                    channels,
                    sampleRate
                );
            }
            return;
        }

        int total = frames * channels;
        if (wetScratch.Length < total)
            wetScratch = new float[total];

        float w = mix;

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
            // 干声按与湿声相同的源时间位置取：伸缩缓冲在 p 处的内容来自输入
            // (p - hopLen) / ratio + hopLen（Hann 窗峰值在 i = hopLen），
            // 直接取 stConsumePos / ratio 会与湿声系统性相差 hopLen·(1 - 1/ratio)。
            double dryPos = (stConsumePos - hopLen) / ratio + hopLen;
            for (int c = 0; c < channels; c++)
            {
                float a = stRing[s0 + c];
                float b = stRing[s1 + c];
                float wet = a + (b - a) * frac;
                if (w < 1f)
                {
                    long di = (long)Math.Floor(dryPos);
                    float df = (float)(dryPos - di);
                    float da = ReadInput(di, c, channels);
                    float db = ReadInput(di + 1, c, channels);
                    float dry = da + (db - da) * df;
                    wet = dry * (1f - w) + wet * w;
                }
                wetScratch[dst + c] = wet;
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

        // 3) 写回（未产出的启动/欠载帧输出静音）
        wetScratch.AsSpan(0, produced * channels).CopyTo(samples);
        samples.Slice(produced * channels, total - produced * channels).Clear();
    }

    private void EnsureConfig(int channels, int sampleRate, float semi)
    {
        if (
            cachedChannels == channels
            && cachedSampleRate == sampleRate
            && cachedSemitones.Equals(semi)
        )
            return;

        bool sameStream = cachedChannels == channels && cachedSampleRate == sampleRate;
        cachedChannels = channels;
        cachedSampleRate = sampleRate;
        cachedSemitones = semi;
        double oldRatio = ratio;
        ratio = Math.Pow(2.0, semi / 12.0);

        int l = Math.Max(64, (int)Math.Round(sampleRate * 0.03));
        l += l & 1;
        frameLen = l;
        hopLen = l / 2;
        inputHop = hopLen / ratio;
        searchLen = Math.Max(16, (int)Math.Round(sampleRate * 0.005));
        // 名义目标位置 stOutNext/ratio 与「上一粒度的自然延续」prevGrainStart + hopLen
        // 相差 hopLen·(1 - 1/ratio)：搜索半径要覆盖这个偏移 + 常规搜索范围，
        // 否则大跨度变调（如 ±24 半音）时对齐区间根本够不到相似相位。
        int mismatch = (int)Math.Ceiling(Math.Abs(hopLen - hopLen / ratio));
        // 偏移上界固定为 3*hopLen（ratio=4 时 |H - H/ratio| = 3H/4；ratio=0.25 时为 3H），
        // 不设绝对上限，高采样率（96k/192k）下也能覆盖；搜索计算量用步长/比较长度控制。
        alignRadius = searchLen + mismatch;

        // window 只依赖 frameLen（仅由采样率决定）：同流上只改半音时不必重建，避免音频线程分配
        if (window.Length != frameLen)
        {
            window = new float[frameLen];
            for (int i = 0; i < frameLen; i++)
                window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / frameLen));
        }

        // 预卷延迟：能凑出首批 WSOLA 粒度输入即可（分析帧 + 对齐搜索半径），留少许安全边际；
        // 过大会让每次定位/停止后静音过久才出声。
        primeFrames = frameLen + alignRadius + 256;

        if (!sameStream)
        {
            int maxInputSpan = frameLen + alignRadius * 2 + (int)Math.Ceiling(hopLen * 4.0) + 4096;
            inRingFrames = NextPow2(maxInputSpan * 2);
            inRing = new float[inRingFrames * channels];

            alignRef = new float[Math.Min(hopLen, 256) * channels];

            int maxStretchSpan =
                frameLen + (int)Math.Ceiling(hopLen * Math.Max(ratio, 1.0)) * 4 + 256;
            stRingFrames = NextPow2(maxStretchSpan * 2);
            stRing = new float[stRingFrames * channels];
            ResetState();
            return;
        }

        // 同一流上只改半音：保留输入环形缓冲与 inputTotal（不重新预卷，避免连续
        // automation 时每次改动都静音 100ms+）；把 WSOLA/重采样时间轴按「当前消费
        // 位置」重新锚定到新 ratio（不倒退读取位置，避免重复播放一截内容）。
        Array.Clear(stRing);
        // 与干声同一映射：伸缩缓冲在 p 处的内容来自输入 (p - hopLen) / ratio + hopLen
        double currentInputPos = oldRatio > 0.0
            ? (stConsumePos - hopLen) / oldRatio + hopLen
            : inputTotal;
        currentInputPos = Math.Clamp(currentInputPos, 0.0, inputTotal);
        // 同一映射的逆变换：输入位置 → 新的伸缩位置（同样含窗峰偏移 hopLen）
        double stretchPos = (currentInputPos - hopLen) * ratio + hopLen;
        if (stretchPos < 0.0)
            stretchPos = 0.0;
        stConsumePos = stretchPos;
        long resumeOut = (long)Math.Floor(stretchPos);
        // 让改调后的第一颗粒度提前 hopLen 放置，使其 Hann 窗峰值正好落在 stConsumePos
        // 处（否则从窗索引 0（增益 0）开始，会短暂淡入）；输入余量不够时退回原位。
        long earlyInput = (long)Math.Floor((resumeOut - hopLen) / ratio);
        if (earlyInput >= 0 && earlyInput + frameLen + alignRadius + 2 <= inputTotal)
            resumeOut -= hopLen;
        if (resumeOut < 0)
            resumeOut = 0;
        stOutNext = resumeOut;
        stProducedUntil = resumeOut;
        stClearPos = resumeOut;
        hasGrain = false;
        prevGrainStart = (long)Math.Round(currentInputPos);
    }

    private static int NextPow2(int v)
    {
        int p = 1;
        while (p < v)
            p <<= 1;
        return p;
    }

    /// <inheritdoc />
    public int TailFrames(int sampleRate) =>
        // 预卷延迟里还压着未输出的末尾内容：排空这些帧让结尾不被截断。
        // 内部缓冲按素材采样率（cachedSampleRate）计帧，调用方按输出采样率递减输出帧，需换算。
        Math.Abs(semitones) < 0.001f || primeFrames <= 0 || sampleRate <= 0
            ? 0
            : (int)Math.Round(primeFrames * 2.0 * sampleRate / Math.Max(1, cachedSampleRate));

    /// <summary>清空内部环形缓冲与 WSOLA 状态（不改参数）。</summary>
    public void ResetState()
    {
        // 公开方法可能被控制线程直接调用，必须与音频线程的 Process 互斥（Lock 可重入）
        lock (_lock)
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
            if (!IsInputAvailable(target + frameLen + alignRadius + 2))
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
        int radius = Math.Max(searchLen, alignRadius);
        int compareLen = Math.Min(hopLen, radius > 480 ? 128 : 256);
        int coarseLen = Math.Min(compareLen, 64);
        int need = compareLen * channels;
        if (alignRef.Length < need)
            alignRef = new float[need];
        if (!IsInputAvailable(refPos + compareLen + 2))
            return target;

        // 参考段（上一粒度的自然延续）在整次搜索中是常量：只读一次缓存起来，
        // 避免每个候选偏移都重复读取。
        for (int i = 0; i < compareLen; i++)
        {
            int srcSlot = (int)((refPos + i) % inRingFrames) * channels;
            int b = i * channels;
            for (int c = 0; c < channels; c++)
                alignRef[b + c] = inRing[srcSlot + c];
        }

        int ringLen = inRingFrames * channels;

        double Score(long cand, int len)
        {
            if (cand < 0 || !IsInputAvailable(cand + len + 2))
                return double.NegativeInfinity;
            int slot = (int)(cand % inRingFrames) * channels;
            double dot = 0,
                energy = 0;
            for (int i = 0; i < len; i++)
            {
                int b = i * channels;
                for (int c = 0; c < channels; c++)
                {
                    double v = inRing[slot + c];
                    dot += alignRef[b + c] * v;
                    energy += v * v;
                }
                slot += channels;
                if (slot >= ringLen)
                    slot -= ringLen;
            }
            return dot / Math.Sqrt(energy + 1e-9);
        }

        // 只在「名义目标 target」到「自然延续 refPos」的有意义区间内搜索：
        // 候选范围 = [min(target, refPos) - searchLen, max(target, refPos) + searchLen]，
        // 而不是以 target 为中心对称展开（另一侧多出来的候选离两个关键点都更远，没有意义）。
        long lo = Math.Max(0, Math.Min(target, refPos) - searchLen);
        long hi = Math.Max(target, refPos) + searchLen;

        // 粗搜（步长自适应，最多约 64 个候选、短比较长度），再在粗搜最优点附近细搜，
        // 把计算量压到手工对称搜索的几十分之一，避免音频回调线程上的 CPU 压力。
        long span = hi - lo;
        int coarseStep = (int)Math.Max(2, (span + 63) / 64);
        long coarseBest = target;
        double coarseScore = double.NegativeInfinity;
        for (long cand = lo; cand <= hi; cand += coarseStep)
        {
            double sc = Score(cand, coarseLen);
            if (sc > coarseScore)
            {
                coarseScore = sc;
                coarseBest = cand;
            }
        }

        long best = coarseBest;
        double bestScore = double.NegativeInfinity;
        long rlo = Math.Max(lo, coarseBest - coarseStep),
            rhi = Math.Min(hi, coarseBest + coarseStep);
        for (long cand = rlo; cand <= rhi; cand++)
        {
            double sc = Score(cand, compareLen);
            if (sc > bestScore)
            {
                bestScore = sc;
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
            inRingFrames = stRingFrames = 0;
            cachedChannels = -1;
            cachedSampleRate = -1;
        }
    }
}
