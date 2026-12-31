namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 混响插件（Schroeder 经典结构）：每声道 4 个带阻尼的并联梳状滤波器 +
/// 2 个串联全通滤波器，用反馈延迟线模拟房间尾音。
/// <para>
/// 参数：<see cref="RoomSize"/>（反馈系数，越大尾音越长）、<see cref="Damping"/>
/// （高频衰减，越大越闷）、<see cref="Mix"/>（干湿比，0 = 全干、1 = 全湿）。
/// 延迟线长度按 44.1k 基准设计，按实际 <c>sampleRate</c> 等比缩放。
/// </para>
/// </summary>
public sealed class ReverbPlugin : AudioPlugin, IAudioTailPlugin, IAudioResetPlugin
{
    private volatile float roomSize = 0.7f;
    private volatile float damping = 0.4f;
    private volatile float mix = 0.3f;

    private readonly Lock _lock = new();

    // 4 个梳状 + 2 个全通的延迟线（每声道独立）
    private static readonly float[] CombDelayMs = [29.7f, 37.1f, 41.1f, 43.7f];
    private static readonly float[] AllPassDelayMs = [5.0f, 1.7f];

    private float[][] combLines = [];
    private int[] combPos = [];
    private int[] combLength = [];
    private float[] combFilter = [];
    private float[][] allPassLines = [];
    private int[] allPassPos = [];
    private int[] allPassLength = [];
    private int cachedSampleRate = -1;
    private float lastFeedback = -1f;

    public ReverbPlugin(float roomSize = 0.7f, float damping = 0.4f, float mix = 0.3f)
    {
        RoomSize = roomSize;
        Damping = damping;
        Mix = mix;
    }

    /// <summary>房间大小/反馈量（0~0.98；0 = 无尾音，0.98 ≈ 最长）。</summary>
    public float RoomSize
    {
        get => roomSize;
        set => roomSize = float.IsNaN(value) ? 0.7f : Math.Clamp(value, 0f, 0.98f);
    }

    /// <summary>阻尼（0~1；反馈路径上一阶低通的保留量，越大越闷）。</summary>
    public float Damping
    {
        get => damping;
        set => damping = float.IsNaN(value) ? 0.4f : Math.Clamp(value, 0f, 1f);
    }

    /// <summary>湿声比例（0 = 全干，1 = 全湿）。</summary>
    public float Mix
    {
        get => mix;
        set => mix = float.IsNaN(value) ? 0.3f : Math.Clamp(value, 0f, 1f);
    }

    /// <inheritdoc />
    public int TailFrames(int sampleRate)
    {
        float fb = Math.Clamp(roomSize, 0f, 0.98f);
        // Mix=0（全干）没有湿声尾音，不需要排空
        if (fb <= 0f || sampleRate <= 0 || mix <= 0f)
            return 0;
        // 按最长梳状延迟（43.7ms）衰减到 -60dB（fb^n = 0.001）的次数估算尾音时长，封顶 8 秒
        double passes = Math.Log(0.001) / Math.Log(fb);
        double seconds = Math.Min(8.0, passes * 0.0437 + 0.1);
        return (int)Math.Round(sampleRate * seconds);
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

        float feedback = roomSize;
        if (feedback <= 0f)
        {
            // RoomSize=0 表示没有尾音：旁路湿声路径（干声按 (1-Mix) 保留），
            // 不能只把反馈设 0 —— 那样梳状/全通延迟线仍会产出一份延迟回声。
            if (lastFeedback > 0f)
                Reset();
            lastFeedback = 0f;
            float dryScale = 1f - mix;
            if (dryScale != 1f)
            {
                for (int i = 0; i < samples.Length; i++)
                    samples[i] *= dryScale;
            }
            return;
        }
        lastFeedback = feedback;

        EnsureBuffers(channels, sampleRate);
        // Damping 越大，反馈里的高频保留越少；一阶低通：y = f[n]*(1-d) + y[n-1]*d
        float damp = damping * 0.6f;
        float wet = mix;
        float dry = 1f - wet;

        int frames = samples.Length / channels;
        int index = 0;
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                float x = samples[index];

                // 并联梳状求和
                float sum = 0f;
                for (int k = 0; k < CombDelayMs.Length; k++)
                {
                    float[] line = combLines[c * CombDelayMs.Length + k];
                    int pos = combPos[c * CombDelayMs.Length + k];
                    float delayed = line[pos];
                    int fi = c * CombDelayMs.Length + k;
                    float filterState = delayed * (1f - damp) + combFilter[fi] * damp;
                    combFilter[fi] = filterState;
                    line[pos] = x + filterState * feedback;
                    sum += delayed;
                    pos++;
                    if (pos >= line.Length)
                        pos = 0;
                    combPos[c * CombDelayMs.Length + k] = pos;
                }
                // 按反馈量归一化直流/谐振增益（否则 RoomSize 越大湿声越会被放大到削波）
                sum *= 0.25f * (1f - feedback);

                // 串联全通
                for (int k = 0; k < AllPassDelayMs.Length; k++)
                {
                    float[] line = allPassLines[c * AllPassDelayMs.Length + k];
                    int pos = allPassPos[c * AllPassDelayMs.Length + k];
                    float delayed = line[pos];
                    // 标准 Schroeder 全通：v = x + g*d；y = d - g*v（先写入延迟线再减新值 v）
                    float v = sum + delayed * 0.5f;
                    line[pos] = v;
                    sum = delayed - v * 0.5f;
                    pos++;
                    if (pos >= line.Length)
                        pos = 0;
                    allPassPos[c * AllPassDelayMs.Length + k] = pos;
                }

                samples[index] = x * dry + sum * wet;
                index++;
            }
        }
    }

    private void EnsureBuffers(int channels, int sampleRate)
    {
        if (cachedSampleRate == sampleRate && combLines.Length == channels * CombDelayMs.Length)
            return;

        cachedSampleRate = sampleRate;
        int combCount = channels * CombDelayMs.Length;
        int apCount = channels * AllPassDelayMs.Length;
        combLines = new float[combCount][];
        combPos = new int[combCount];
        combLength = new int[combCount];
        combFilter = new float[combCount];
        for (int c = 0; c < channels; c++)
        {
            for (int k = 0; k < CombDelayMs.Length; k++)
            {
                int idx = c * CombDelayMs.Length + k;
                int len = Math.Max(1, (int)MathF.Round(sampleRate * CombDelayMs[k] / 1000f));
                combLines[idx] = new float[len];
                combLength[idx] = len;
            }
        }

        allPassLines = new float[apCount][];
        allPassPos = new int[apCount];
        allPassLength = new int[apCount];
        for (int c = 0; c < channels; c++)
        {
            for (int k = 0; k < AllPassDelayMs.Length; k++)
            {
                int idx = c * AllPassDelayMs.Length + k;
                int len = Math.Max(1, (int)MathF.Round(sampleRate * AllPassDelayMs[k] / 1000f));
                allPassLines[idx] = new float[len];
                allPassLength[idx] = len;
            }
        }
    }

    /// <inheritdoc />
    public void ResetState() => Reset();

    /// <summary>清空延迟线与滤波器状态（切歌/重新开始时可调用）。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            foreach (var line in combLines)
                Array.Clear(line);
            foreach (var line in allPassLines)
                Array.Clear(line);
            Array.Clear(combFilter);
            Array.Clear(combPos);
            Array.Clear(allPassPos);
        }
    }

    protected override void OnDispose()
    {
        lock (_lock)
        {
            combLines = [];
            combPos = [];
            combLength = [];
            combFilter = [];
            allPassLines = [];
            allPassPos = [];
            allPassLength = [];
            cachedSampleRate = -1;
        }
    }
}
