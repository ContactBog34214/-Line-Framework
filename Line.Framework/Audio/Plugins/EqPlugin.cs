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
public sealed class EqPlugin : AudioPlugin, IPcmAudioPlugin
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
    private long configVersion;
    private long cachedVersion = -1;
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
        set { lock (_lock) { lowGainDb = ClampGain(value); configVersion++; } }
    }

    /// <summary>低架频率（Hz，20~2000）。</summary>
    public float LowFreqHz
    {
        get { lock (_lock) return lowFreqHz; }
        set { lock (_lock) { lowFreqHz = ClampFreq(value, 20f, 2000f, 200f); configVersion++; } }
    }

    /// <summary>中频增益（dB，-24~24）。</summary>
    public float MidGainDb
    {
        get { lock (_lock) return midGainDb; }
        set { lock (_lock) { midGainDb = ClampGain(value); configVersion++; } }
    }

    /// <summary>中频中心频率（Hz，200~12000）。</summary>
    public float MidFreqHz
    {
        get { lock (_lock) return midFreqHz; }
        set { lock (_lock) { midFreqHz = ClampFreq(value, 200f, 12000f, 1000f); configVersion++; } }
    }

    /// <summary>中频 Q（0.1~10）。</summary>
    public float MidQ
    {
        get { lock (_lock) return midQ; }
        set { lock (_lock) { midQ = float.IsNaN(value) ? 0.707f : Math.Clamp(value, 0.1f, 10f); configVersion++; } }
    }

    /// <summary>高频增益（dB，-24~24；高架）。</summary>
    public float HighGainDb
    {
        get { lock (_lock) return highGainDb; }
        set { lock (_lock) { highGainDb = ClampGain(value); configVersion++; } }
    }

    /// <summary>高架频率（Hz，1000~20000）。</summary>
    public float HighFreqHz
    {
        get { lock (_lock) return highFreqHz; }
        set { lock (_lock) { highFreqHz = ClampFreq(value, 1000f, 20000f, 5000f); configVersion++; } }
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
        set { lock (_lock) { useDefaultBands = value; configVersion++; } }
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
            configVersion++;
        }
    }

    /// <summary>移除一个频段。</summary>
    public bool RemoveBand(EqBand band)
    {
        lock (_lock)
        {
            bool removed = bands.Remove(band);
            if (removed)
                configVersion++;
            return removed;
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
            configVersion++;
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

        if (cachedSampleRate != sampleRate || cachedChannels != channels || cachedVersion != configVersion)
        {
            Rebuild(channels, sampleRate);
            cachedSampleRate = sampleRate;
            cachedChannels = channels;
            cachedVersion = configVersion;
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

    private void Rebuild(int channels, int sampleRate)
    {
        List<EqBand> all = [];
        if (useDefaultBands)
        {
            all.Add(new EqBand(EqBandType.LowShelf, lowFreqHz, lowGainDb));
            all.Add(new EqBand(EqBandType.Peaking, midFreqHz, midGainDb, midQ));
            all.Add(new EqBand(EqBandType.HighShelf, highFreqHz, highGainDb));
        }
        all.AddRange(bands);

        bandCount = all.Count;
        states = new float[channels * bandCount * 4];
        cB0 = new float[bandCount];
        cB1 = new float[bandCount];
        cB2 = new float[bandCount];
        cA1 = new float[bandCount];
        cA2 = new float[bandCount];

        for (int i = 0; i < bandCount; i++)
        {
            var band = all[i];
            ComputeCoefficients(band, sampleRate, out float b0, out float b1, out float b2, out float a1, out float a2);
            cB0[i] = b0;
            cB1[i] = b1;
            cB2[i] = b2;
            cA1[i] = a1;
            cA2[i] = a2;
        }
    }

    private static void ComputeCoefficients(
        EqBand band, int sampleRate, out float b0, out float b1, out float b2, out float a1, out float a2
    )
    {
        float freq = Math.Clamp(band.FrequencyHz, 1f, sampleRate * 0.49f);
        float q = float.IsNaN(band.Q) ? 0.707f : Math.Clamp(band.Q, 0.1f, 10f);
        double w0 = 2.0 * Math.PI * freq / sampleRate;
        double cos = Math.Cos(w0);
        double sin = Math.Sin(w0);
        double alpha = sin / (2.0 * q);
        double A = Math.Pow(10.0, Math.Clamp(band.GainDb, -24f, 24f) / 40.0);

        double d0, d1, d2;
        switch (band.Type)
        {
            case EqBandType.LowShelf:
            {
                double sqrtA = Math.Sqrt(A);
                d0 = A * ((A + 1) - (A - 1) * cos + 2 * sqrtA * alpha);
                d1 = 2 * A * ((A - 1) - (A + 1) * cos);
                d2 = A * ((A + 1) - (A - 1) * cos - 2 * sqrtA * alpha);
                double n0 = A * ((A + 1) + (A - 1) * cos + 2 * sqrtA * alpha);
                double n1 = -2 * A * ((A - 1) + (A + 1) * cos);
                double n2 = A * ((A + 1) + (A - 1) * cos - 2 * sqrtA * alpha);
                b0 = (float)(n0 / d0);
                b1 = (float)(n1 / d0);
                b2 = (float)(n2 / d0);
                a1 = (float)(d1 / d0);
                a2 = (float)(d2 / d0);
                return;
            }
            case EqBandType.HighShelf:
            {
                double sqrtA = Math.Sqrt(A);
                d0 = A * ((A + 1) + (A - 1) * cos + 2 * sqrtA * alpha);
                d1 = -2 * A * ((A - 1) + (A + 1) * cos);
                d2 = A * ((A + 1) + (A - 1) * cos - 2 * sqrtA * alpha);
                double n0 = A * ((A + 1) - (A - 1) * cos + 2 * sqrtA * alpha);
                double n1 = 2 * A * ((A - 1) - (A + 1) * cos);
                double n2 = A * ((A + 1) - (A - 1) * cos - 2 * sqrtA * alpha);
                b0 = (float)(n0 / d0);
                b1 = (float)(n1 / d0);
                b2 = (float)(n2 / d0);
                a1 = (float)(d1 / d0);
                a2 = (float)(d2 / d0);
                return;
            }
            case EqBandType.Peaking:
            {
                double n0 = 1 + alpha * A;
                double n1 = -2 * cos;
                double n2 = 1 - alpha * A;
                d0 = 1 + alpha / A;
                d1 = -2 * cos;
                d2 = 1 - alpha / A;
                b0 = (float)(n0 / d0);
                b1 = (float)(n1 / d0);
                b2 = (float)(n2 / d0);
                a1 = (float)(d1 / d0);
                a2 = (float)(d2 / d0);
                return;
            }
            case EqBandType.LowPass:
            {
                double n0 = (1 - cos) * 0.5;
                double n1 = 1 - cos;
                double n2 = (1 - cos) * 0.5;
                d0 = 1 + alpha;
                d1 = -2 * cos;
                d2 = 1 - alpha;
                b0 = (float)(n0 / d0);
                b1 = (float)(n1 / d0);
                b2 = (float)(n2 / d0);
                a1 = (float)(d1 / d0);
                a2 = (float)(d2 / d0);
                return;
            }
            case EqBandType.HighPass:
            default:
            {
                double n0 = (1 + cos) * 0.5;
                double n1 = -(1 + cos);
                double n2 = (1 + cos) * 0.5;
                d0 = 1 + alpha;
                d1 = -2 * cos;
                d2 = 1 - alpha;
                b0 = (float)(n0 / d0);
                b1 = (float)(n1 / d0);
                b2 = (float)(n2 / d0);
                a1 = (float)(d1 / d0);
                a2 = (float)(d2 / d0);
                return;
            }
        }
    }

    private static float ClampGain(float v) => float.IsNaN(v) ? 0f : Math.Clamp(v, -24f, 24f);

    private static float ClampFreq(float v, float min, float max, float fallback) =>
        float.IsNaN(v) ? fallback : Math.Clamp(v, min, max);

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
            cachedVersion = -1;
            cachedSampleRate = -1;
            cachedChannels = -1;
        }
    }
}
