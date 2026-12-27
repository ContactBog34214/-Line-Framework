namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 延迟插件（每声道一条延迟线）：<see cref="DelayMs"/> 毫秒后把声音混合回来，
/// <see cref="Feedback"/> 决定回响次数，<see cref="Mix"/> 控制干湿比。
/// </summary>
public sealed class DelayPlugin : AudioPlugin, IPcmAudioPlugin
{
    private volatile float delayMs = 200f;
    private volatile float feedback = 0.3f;
    private volatile float mix = 0.3f;

    private float[][] lines = [];
    private int lineLength;
    private int writePos;
    private int cachedSampleRate = -1;

    public DelayPlugin(float delayMs = 200f, float feedback = 0.3f, float mix = 0.3f)
    {
        DelayMs = delayMs;
        Feedback = feedback;
        Mix = mix;
    }

    /// <summary>延迟时间（毫秒，1~2000）。</summary>
    public float DelayMs
    {
        get => delayMs;
        set => delayMs = float.IsNaN(value) ? 200f : Math.Clamp(value, 1f, 2000f);
    }

    /// <summary>反馈量（0~0.95）。</summary>
    public float Feedback
    {
        get => feedback;
        set => feedback = float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 0.95f);
    }

    /// <summary>湿声比例（0 = 全干，1 = 全湿）。</summary>
    public float Mix
    {
        get => mix;
        set => mix = float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 1f);
    }

    /// <inheritdoc />
    private readonly Lock _lock = new();

    public void Process(Span<float> samples, int channels, int sampleRate)
    {
        lock (_lock)
            ProcessCore(samples, channels, sampleRate);
    }

    private void ProcessCore(Span<float> samples, int channels, int sampleRate)
    {
        if (channels <= 0 || sampleRate <= 0)
            return;

        // 延迟长度变化（变大或变小）都要重建延迟线；否则调小 DelayMs 后旧长度一直生效。
        int wantLength = Math.Max(1, (int)(sampleRate * delayMs / 1000f));
        if (cachedSampleRate != sampleRate || lines.Length != channels || lineLength != wantLength)
        {
            cachedSampleRate = sampleRate;
            lineLength = wantLength;
            lines = new float[channels][];
            for (int c = 0; c < channels; c++)
                lines[c] = new float[lineLength];
            writePos = 0;
        }

        float fb = feedback;
        float wet = mix;
        int frames = samples.Length / channels;
        int index = 0;
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                float[] line = lines[c];
                float x = samples[index];
                float delayed = line[writePos];
                line[writePos] = x + delayed * fb;
                samples[index] = x * (1f - wet) + delayed * wet;
                index++;
            }
            writePos++;
            if (writePos >= lineLength)
                writePos = 0;
        }
    }

    protected override void OnDispose()
    {
        lock (_lock)
            OnDisposeCore();
    }

    private void OnDisposeCore()
    {
        lines = [];
        lineLength = 0;
    }
}
