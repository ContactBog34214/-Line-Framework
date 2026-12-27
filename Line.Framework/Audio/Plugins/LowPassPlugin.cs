namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 一阶低通滤波（每声道一个 RC 状态）：高于 <see cref="CutoffHz"/> 的成分被衰减。
/// <para>简单、无过冲，适合做「闷一点」的听感或简单音效。</para>
/// </summary>
public sealed class LowPassPlugin : AudioPlugin, IPcmAudioPlugin
{
    private volatile float cutoffHz = 1000f;
    private float[] state = [];
    private float cachedAlpha = -1f;
    private float cachedCutoff = -1f;
    private int cachedSampleRate = -1;

    public LowPassPlugin(float cutoffHz = 1000f)
    {
        CutoffHz = cutoffHz;
    }

    /// <summary>截止频率（Hz）。</summary>
    public float CutoffHz
    {
        get => cutoffHz;
        set => cutoffHz = float.IsNaN(value) ? 1000f : Math.Clamp(value, 1f, 22050f);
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
        if (state.Length != channels)
            state = new float[channels];

        float cutoff = cutoffHz;
        if (cachedCutoff != cutoff || cachedSampleRate != sampleRate)
        {
            cachedCutoff = cutoff;
            cachedSampleRate = sampleRate;
            cachedAlpha = 1f - MathF.Exp(-2f * MathF.PI * cutoff / sampleRate);
        }
        float alpha = cachedAlpha;

        int index = 0;
        int frames = samples.Length / channels;
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                float x = samples[index];
                float y = state[c] + alpha * (x - state[c]);
                state[c] = y;
                samples[index] = y;
                index++;
            }
        }
    }

    protected override void OnDispose()
    {
        lock (_lock)
            state = [];
    }
}
