namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 增益插件：把样本乘以 <see cref="Gain"/>（可做音量缩放 / 淡入淡出目标值）。
/// </summary>
public sealed class GainPlugin : AudioPlugin, IPcmAudioPlugin
{
    private volatile float gain;

    public GainPlugin(float gain = 1f)
    {
        Gain = gain;
    }

    /// <summary>线性增益（0 = 静音，1 = 不变）。</summary>
    public float Gain
    {
        get => gain;
        set => gain = Clamp(value);
    }

    private static float Clamp(float v) => float.IsNaN(v) ? 1f : Math.Clamp(v, 0f, 16f);

    /// <inheritdoc />
    public void Process(Span<float> samples, int channels, int sampleRate)
    {
        float g = gain;
        if (g == 1f)
            return;
        for (int i = 0; i < samples.Length; i++)
            samples[i] *= g;
    }
}
