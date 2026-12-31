namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 压缩器插件：超过 <see cref="ThresholdDb"/> 的部分按 <see cref="Ratio"/> 压缩，
/// 带 <see cref="AttackMs"/> / <see cref="ReleaseMs"/> 包络跟随、软拐点 <see cref="KneeDb"/>
/// 与补偿增益 <see cref="MakeupDb"/>；可选输出限幅（<see cref="LimitOutput"/>）。
/// <para>
/// 每声道独立检波；<see cref="GainReductionDb"/> 给出最近一次处理的最大增益约简量
/// （非正值，0 = 未触发），供 UI 表显示。
/// </para>
/// </summary>
public sealed class CompressorPlugin : AudioPlugin, IAudioResetPlugin
{
    private volatile float thresholdDb = -18f;
    private volatile float ratio = 4f;
    private volatile float attackMs = 10f;
    private volatile float releaseMs = 100f;
    private volatile float kneeDb = 6f;
    private volatile float makeupDb = 0f;
    private volatile bool limitOutput;

    // 音频线程写入、UI 线程读取：用 volatile 保证可见性
    private volatile float gainReductionDb;
    private float[] envelopes = [];
    private float[] gainState = [];
    private int cachedChannels;
    private int cachedSampleRate = -1;
    private float cachedAttack = -1f;
    private float cachedRelease = -1f;
    private float attackCoef;
    private float releaseCoef;
    private readonly Lock _lock = new();

    public CompressorPlugin(
        float thresholdDb = -18f,
        float ratio = 4f,
        float attackMs = 10f,
        float releaseMs = 100f,
        float kneeDb = 6f,
        float makeupDb = 0f
    )
    {
        ThresholdDb = thresholdDb;
        Ratio = ratio;
        AttackMs = attackMs;
        ReleaseMs = releaseMs;
        KneeDb = kneeDb;
        MakeupDb = makeupDb;
    }

    /// <summary>阈值（dB，-60~0）。</summary>
    public float ThresholdDb
    {
        get => thresholdDb;
        set => thresholdDb = float.IsNaN(value) ? -18f : Math.Clamp(value, -60f, 0f);
    }

    /// <summary>压缩比（1~20；1 = 不压缩）。</summary>
    public float Ratio
    {
        get => ratio;
        set => ratio = float.IsNaN(value) ? 4f : Math.Clamp(value, 1f, 20f);
    }

    /// <summary>启动时间（毫秒，0.1~500）。</summary>
    public float AttackMs
    {
        get => attackMs;
        set => attackMs = float.IsNaN(value) ? 10f : Math.Clamp(value, 0.1f, 500f);
    }

    /// <summary>释放时间（毫秒，1~2000）。</summary>
    public float ReleaseMs
    {
        get => releaseMs;
        set => releaseMs = float.IsNaN(value) ? 100f : Math.Clamp(value, 1f, 2000f);
    }

    /// <summary>软拐点宽度（dB，0~24；0 = 硬拐点）。</summary>
    public float KneeDb
    {
        get => kneeDb;
        set => kneeDb = float.IsNaN(value) ? 6f : Math.Clamp(value, 0f, 24f);
    }

    /// <summary>补偿增益（dB，-24~24）。</summary>
    public float MakeupDb
    {
        get => makeupDb;
        set => makeupDb = float.IsNaN(value) ? 0f : Math.Clamp(value, -24f, 24f);
    }

    /// <summary>输出是否硬限幅到 [-1, 1]（默认关；做母线保护时打开）。</summary>
    public bool LimitOutput
    {
        get => limitOutput;
        set => limitOutput = value;
    }

    /// <summary>最近一次处理的最大增益约简（dB，≤ 0；0 = 未压缩）。</summary>
    public float GainReductionDb => gainReductionDb;

    /// <inheritdoc />
    public void ResetState()
    {
        lock (_lock)
        {
            // 清空包络并把增益状态填回单位增益：避免定位/重播后按旧包络衰减或漏压
            Array.Clear(envelopes);
            if (gainState.Length > 0)
                Array.Fill(gainState, 1f);
            // 读数一并清零：停止/定位后不再 Process，否则 UI 表会停在旧值
            gainReductionDb = 0f;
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

        float threshold = thresholdDb;
        float ratioValue = ratio;
        float knee = kneeDb;
        float makeup = makeupDb;
        bool limit = limitOutput;
        float attack = attackMs;
        float release = releaseMs;

        if (cachedChannels != channels || envelopes.Length != channels)
        {
            cachedChannels = channels;
            envelopes = new float[channels];
            gainState = new float[channels];
            // 增益状态从 1（单位增益）开始：低于阈值的输入不应被「从 0 渐入」衰减。
            Array.Fill(gainState, 1f);
        }
        if (cachedSampleRate != sampleRate || cachedAttack != attack || cachedRelease != release)
        {
            cachedSampleRate = sampleRate;
            cachedAttack = attack;
            cachedRelease = release;
            attackCoef = MathF.Exp(-1f / (MathF.Max(0.1f, attack) * 0.001f * sampleRate));
            releaseCoef = MathF.Exp(-1f / (MathF.Max(1f, release) * 0.001f * sampleRate));
        }

        float makeupGain = MathF.Pow(10f, makeup / 20f);
        // 当前块内取最大值（平滑变化在音频线程上是常态）
        float maxReduction = 0f;
        int frames = samples.Length / channels;
        int index = 0;
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                float x = samples[index];
                float peak = MathF.Abs(x);

                // 峰值包络（线性域）
                float env = envelopes[c];
                env = peak > env ? peak + (env - peak) * attackCoef : env * releaseCoef;
                if (peak < 1e-9f && env < 1e-9f)
                    env = 0f;
                envelopes[c] = env;

                float gain;
                // 检波电平不做 0dB 上限截断：PCM 峰值超过 1.0 时仍要按真实电平压缩
                // （否则 Threshold=0、Knee=0 时超 0dB 的峰值会完全绕过压缩）。
                float envDb = env <= 1e-9f ? -120f : 20f * MathF.Log10(env);
                float over = envDb - threshold;
                if (over <= -knee * 0.5f)
                {
                    gain = 1f;
                }
                else
                {
                    float compressedDb;
                    if (over >= knee * 0.5f || knee <= 0f)
                    {
                        compressedDb = threshold + over / ratioValue;
                    }
                    else
                    {
                        // 软拐点：二次插值
                        float t = over + knee * 0.5f; // 0..knee
                        compressedDb = envDb + (1f / ratioValue - 1f) * (t * t) / (2f * knee);
                    }
                    float reductionDb = compressedDb - envDb; // ≤ 0
                    if (reductionDb < maxReduction)
                        maxReduction = reductionDb;
                    gain = MathF.Pow(10f, reductionDb / 20f);
                }

                // 增益平滑（避免增益突变造成的"抽吸"声）
                float gs = gainState[c];
                float target = gain;
                gs = target < gs ? target + (gs - target) * attackCoef : target + (gs - target) * releaseCoef;
                gainState[c] = gs;

                float y = x * gs * makeupGain;
                if (limit)
                    y = Math.Clamp(y, -1f, 1f);
                samples[index] = y;
                index++;
            }
        }

        gainReductionDb = maxReduction;
    }

    protected override void OnDispose()
    {
        lock (_lock)
        {
            envelopes = [];
            gainState = [];
            cachedChannels = 0;
            cachedSampleRate = -1;
        }
    }
}
