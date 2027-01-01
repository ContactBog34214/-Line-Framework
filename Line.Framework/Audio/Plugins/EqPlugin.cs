namespace Line.Framework.Audio.Plugins;

/// <summary>EQ 频段类型。</summary>
public enum EqBandType
{
    /// <summary>低架（整体抬降低频）。</summary>
    LowShelf,

    /// <summary>峰值（中间频段的提升/衰减）。</summary>
    Peaking,

    /// <summary>高架（整体抬降高频）。</summary>
    HighShelf,

    /// <summary>低通（切掉高频）。</summary>
    LowPass,

    /// <summary>高通（切掉低频）。</summary>
    HighPass,
}

/// <summary>EQ 的一个频段配置（纯数据；修改后由 <see cref="EqPlugin"/> 重新计算系数）。</summary>
public sealed class EqBand
{
    public EqBand(EqBandType type, float frequencyHz, float gainDb = 0f, float q = 0.707f)
    {
        Type = type;
        FrequencyHz = frequencyHz;
        GainDb = gainDb;
        Q = q;
    }

    public EqBandType Type { get; set; }

    /// <summary>中心/截止频率（Hz，20~20000）。</summary>
    public float FrequencyHz { get; set; }

    /// <summary>增益（dB，-24~24；仅 Shelf/Peaking 有效）。</summary>
    public float GainDb { get; set; }

    /// <summary>品质因数（0.1~10；越大带宽越窄）。</summary>
    public float Q { get; set; } = 0.707f;
}

/// <summary>
/// 多段参数均衡器（每段一个双二阶滤波器，Direct Form II Transposed）。
/// <para>
/// 默认三段：低架 <see cref="LowGainDb"/> / <see cref="LowFreqHz"/>、峰值
/// <see cref="MidGainDb"/> / <see cref="MidFreqHz"/> / <see cref="MidQ"/>、
/// 高架 <see cref="HighGainDb"/> / <see cref="HighFreqHz"/>。
/// 也可通过 <see cref="AddBand"/> 追加任意段（低通/高通等），<see cref="ClearBands"/>
/// 后只保留显式添加的段。
/// </para>
/// </summary>
public sealed class EqPlugin : AudioPlugin, IAudioResetPlugin
{
    private readonly Lock _lock = new();

    private readonly List<EqBand> bands = [];

    // 默认三段（带独立配置字段，便捷控制）
    private float lowGainDb;
    private float lowFreqHz = 200f;
    private float midGainDb;
    private float midFreqHz = 1000f;
    private float midQ = 0.707f;
    private float highGainDb;
    private float highFreqHz = 5000f;

    private bool useDefaultBands = true;
    private long cachedSignature = -1;
    private int cachedSampleRate = -1;
    private int cachedChannels = -1;

    // 每声道每段的 DF2T 状态：x1,x2,y1,y2
    private float[] states = [];
    private int bandCount;

    // 每段的系数（归一化后）
    private float[] cB0 = [];
    private float[] cB1 = [];
    private float[] cB2 = [];
    private float[] cA1 = [];
    private float[] cA2 = [];

    /// <summary>低频增益（dB，-24~24；低架）。</summary>
    public float LowGainDb
    {
        get { lock (_lock) return lowGainDb; }
        set { lock (_lock) { lowGainDb = ClampGain(value);  } }
    }

    /// <summary>低架频率（Hz，20~2000）。</summary>
    public float LowFreqHz
    {
        get { lock (_lock) return lowFreqHz; }
        set { lock (_lock) { lowFreqHz = ClampFreq(value, 20f, 2000f, 200f);  } }
    }

    /// <summary>中频增益（dB，-24~24）。</summary>
    public float MidGainDb
    {
        get { lock (_lock) return midGainDb; }
        set { lock (_lock) { midGainDb = ClampGain(value);  } }
    }

    /// <summary>中频中心频率（Hz，200~12000）。</summary>
    public float MidFreqHz
    {
        get { lock (_lock) return midFreqHz; }
        set { lock (_lock) { midFreqHz = ClampFreq(value, 200f, 12000f, 1000f);  } }
    }

    /// <summary>中频 Q（0.1~10）。</summary>
    public float MidQ
    {
        get { lock (_lock) return midQ; }
        set { lock (_lock) { midQ = float.IsNaN(value) ? 0.707f : Math.Clamp(value, 0.1f, 10f);  } }
    }

    /// <summary>高频增益（dB，-24~24；高架）。</summary>
    public float HighGainDb
    {
        get { lock (_lock) return highGainDb; }
        set { lock (_lock) { highGainDb = ClampGain(value);  } }
    }

    /// <summary>高架频率（Hz，1000~20000）。</summary>
    public float HighFreqHz
    {
        get { lock (_lock) return highFreqHz; }
        set { lock (_lock) { highFreqHz = ClampFreq(value, 1000f, 20000f, 5000f);  } }
    }

    /// <summary>显式追加的频段（<see cref="AddBand"/> 添加的那些；默认三段不含在内）。</summary>
    public IReadOnlyList<EqBand> ExtraBands
    {
        get { lock (_lock) return bands.ToArray(); }
    }

    /// <summary>是否使用默认三段（false 时只处理 <see cref="AddBand"/> 添加的段）。</summary>
    public bool UseDefaultBands
    {
        get { lock (_lock) return useDefaultBands; }
        set { lock (_lock) { useDefaultBands = value;  } }
    }

    /// <summary>追加一个频段（已释放后抛异常）。</summary>
    public void AddBand(EqBand band)
    {
        ArgumentNullException.ThrowIfNull(band);
        lock (_lock)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(EqPlugin));
            bands.Add(band);
        }
    }

    /// <summary>移除一个频段。</summary>
    public bool RemoveBand(EqBand band)
    {
        lock (_lock)
        {
            return bands.Remove(band);
        }
    }

    /// <summary>清空显式添加的频段（默认三段不受影响）。</summary>
    public void ClearBands()
    {
        lock (_lock)
        {
            if (bands.Count == 0)
                return;
            bands.Clear();
            
        }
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

        // 每块都算一次配置签名：EqBand 是可变的（AddBand 后调用方仍可能改它），
        // 不能只靠增删时的 configVersion 才重建系数。
        long signature = ComputeSignature();
        if (cachedSampleRate != sampleRate || cachedChannels != channels || cachedSignature != signature)
        {
            Rebuild(channels, sampleRate);
            cachedSampleRate = sampleRate;
            cachedChannels = channels;
            cachedSignature = signature;
        }
        if (bandCount == 0)
            return;

        int frames = samples.Length / channels;
        int index = 0;
        // 状态布局：[channel * bandCount + band] * 4
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                float x = samples[index];
                for (int b = 0; b < bandCount; b++)
                {
                    int s = (c * bandCount + b) * 4;
                    float x1 = states[s], x2 = states[s + 1], y1 = states[s + 2], y2 = states[s + 3];
                    float y = cB0[b] * x + cB1[b] * x1 + cB2[b] * x2 - cA1[b] * y1 - cA2[b] * y2;
                    states[s + 1] = x1; // x2 <- x1
                    states[s] = x;
                    states[s + 3] = y1; // y2 <- y1
                    states[s + 2] = y;
                    x = y;
                }
                samples[index] = x;
                index++;
            }
        }
    }

    private long ComputeSignature()
    {
        long h = 17;
        void Mix(float v) => h = h * 31 + BitConverter.SingleToInt32Bits(v);
        Mix(useDefaultBands ? 1f : 0f);
        if (useDefaultBands)
        {
            Mix(lowGainDb);
            Mix(lowFreqHz);
            Mix(midGainDb);
            Mix(midFreqHz);
            Mix(midQ);
            Mix(highGainDb);
            Mix(highFreqHz);
        }
        for (int i = 0; i < bands.Count; i++)
        {
            var b = bands[i];
            Mix((float)b.Type);
            Mix(b.FrequencyHz);
            Mix(b.GainDb);
            Mix(b.Q);
        }
        return h;
    }

    private void Rebuild(int channels, int sampleRate)
    {
        // 不分配临时 List/EqBand：直接按索引取段配置（默认三段 + 显式追加段）。
        int count = (useDefaultBands ? 3 : 0) + bands.Count;
        bandCount = count;

        // 频段数量/声道数未变时保留滤波器状态（不重置 IIR 状态）：
        // 拖动参数滑块时只更新系数，避免块边界咔哒/拉链声。
        int stateLen = channels * count * 4;
        if (states.Length != stateLen)
            states = new float[stateLen];

        if (cB0.Length != count)
        {
            cB0 = new float[count];
            cB1 = new float[count];
            cB2 = new float[count];
            cA1 = new float[count];
            cA2 = new float[count];
        }

        for (int i = 0; i < count; i++)
        {
            GetBand(i, out var type, out float freq, out float gainDb, out float q);
            ComputeCoefficients(type, freq, gainDb, q, sampleRate, out float b0, out float b1, out float b2, out float a1, out float a2);
            cB0[i] = b0;
            cB1[i] = b1;
            cB2[i] = b2;
            cA1[i] = a1;
            cA2[i] = a2;
        }
    }

    /// <summary>按索引取频段配置：先默认三段，再显式追加段（避免每块重建时分配 EqBand）。</summary>
    private void GetBand(int index, out EqBandType type, out float frequencyHz, out float gainDb, out float q)
    {
        if (useDefaultBands)
        {
            switch (index)
            {
                case 0:
                    type = EqBandType.LowShelf;
                    frequencyHz = lowFreqHz;
                    gainDb = lowGainDb;
                    q = 0.707f;
                    return;
                case 1:
                    type = EqBandType.Peaking;
                    frequencyHz = midFreqHz;
                    gainDb = midGainDb;
                    q = midQ;
                    return;
                case 2:
                    type = EqBandType.HighShelf;
                    frequencyHz = highFreqHz;
                    gainDb = highGainDb;
                    q = 0.707f;
                    return;
                default:
                    index -= 3;
                    break;
            }
        }
        var band = bands[index];
        type = band.Type;
        frequencyHz = band.FrequencyHz;
        gainDb = band.GainDb;
        q = band.Q;
    }

    private static void ComputeCoefficients(
        EqBandType bandType, float rawFreq, float rawGain, float rawQ, int sampleRate, out float b0, out float b1, out float b2, out float a1, out float a2
    )
    {
        // 极低采样率（1~2Hz）下 sampleRate*0.49 < 1 会让 Math.Clamp 抛异常：上下界兜底。
        float maxFreq = Math.Max(1f, sampleRate * 0.49f);
        float freq = float.IsNaN(rawFreq) || float.IsInfinity(rawFreq)
            ? Math.Min(1000f, maxFreq)
            : Math.Clamp(rawFreq, 1f, maxFreq);
        float gainDb = float.IsNaN(rawGain) || float.IsInfinity(rawGain)
            ? 0f
            : Math.Clamp(rawGain, -24f, 24f);
        float q = float.IsNaN(rawQ) || float.IsInfinity(rawQ) ? 0.707f : Math.Clamp(rawQ, 0.1f, 10f);

        double w0 = 2.0 * Math.PI * freq / sampleRate;
        double cos = Math.Cos(w0);
        double sin = Math.Sin(w0);
        double alpha = sin / (2.0 * q);
        double A = Math.Pow(10.0, gainDb / 40.0);

        double d0, d1, d2, n0, n1, n2;
        switch (bandType)
        {
            case EqBandType.LowShelf:
            {
                double sqrtA = Math.Sqrt(A);
                n0 = A * ((A + 1) - (A - 1) * cos + 2 * sqrtA * alpha);
                n1 = 2 * A * ((A - 1) - (A + 1) * cos);
                n2 = A * ((A + 1) - (A - 1) * cos - 2 * sqrtA * alpha);
                d0 = (A + 1) + (A - 1) * cos + 2 * sqrtA * alpha;
                d1 = -2 * ((A - 1) + (A + 1) * cos);
                d2 = (A + 1) + (A - 1) * cos - 2 * sqrtA * alpha;
                break;
            }
            case EqBandType.HighShelf:
            {
                double sqrtA = Math.Sqrt(A);
                n0 = A * ((A + 1) + (A - 1) * cos + 2 * sqrtA * alpha);
                n1 = -2 * A * ((A - 1) + (A + 1) * cos);
                n2 = A * ((A + 1) + (A - 1) * cos - 2 * sqrtA * alpha);
                d0 = (A + 1) - (A - 1) * cos + 2 * sqrtA * alpha;
                d1 = 2 * ((A - 1) - (A + 1) * cos);
                d2 = (A + 1) - (A - 1) * cos - 2 * sqrtA * alpha;
                break;
            }
            case EqBandType.Peaking:
            {
                n0 = 1 + alpha * A;
                n1 = -2 * cos;
                n2 = 1 - alpha * A;
                d0 = 1 + alpha / A;
                d1 = -2 * cos;
                d2 = 1 - alpha / A;
                break;
            }
            case EqBandType.LowPass:
            {
                n0 = (1 - cos) * 0.5;
                n1 = 1 - cos;
                n2 = (1 - cos) * 0.5;
                d0 = 1 + alpha;
                d1 = -2 * cos;
                d2 = 1 - alpha;
                break;
            }
            case EqBandType.HighPass:
            default:
            {
                n0 = (1 + cos) * 0.5;
                n1 = -(1 + cos);
                n2 = (1 + cos) * 0.5;
                d0 = 1 + alpha;
                d1 = -2 * cos;
                d2 = 1 - alpha;
                break;
            }
        }

        b0 = (float)(n0 / d0);
        b1 = (float)(n1 / d0);
        b2 = (float)(n2 / d0);
        a1 = (float)(d1 / d0);
        a2 = (float)(d2 / d0);
    }

    private static float ClampGain(float v) => float.IsNaN(v) ? 0f : Math.Clamp(v, -24f, 24f);

    private static float ClampFreq(float v, float min, float max, float fallback) =>
        float.IsNaN(v) ? fallback : Math.Clamp(v, min, max);

    /// <inheritdoc />
    public void ResetState() => Reset();

    /// <summary>清空各段滤波器状态（不改参数）。</summary>
    public void Reset()
    {
        lock (_lock)
            Array.Clear(states);
    }

    protected override void OnDispose()
    {
        lock (_lock)
        {
            bands.Clear();
            states = [];
            cB0 = cB1 = cB2 = cA1 = cA2 = [];
            bandCount = 0;
            cachedSampleRate = -1;
            cachedChannels = -1;
        }
    }
}
