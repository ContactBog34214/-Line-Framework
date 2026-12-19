namespace Line.Framework.Audio.Plugins;

/// <summary>
/// 声像插件（立体声）：<see cref="Pan"/> 为 -1（全左）~ 0（居中）~ 1（全右）。
/// <para>单声道与多声道（非 2 声道）输入不处理。</para>
/// </summary>
public sealed class PanPlugin : AudioPlugin, IPcmAudioPlugin
{
    private volatile float pan;

    public PanPlugin(float pan = 0f)
    {
        Pan = pan;
    }

    /// <summary>声像位置，-1 左 ~ 0 中 ~ 1 右。</summary>
    public float Pan
    {
        get => pan;
        set => pan = float.IsNaN(value) ? 0f : Math.Clamp(value, -1f, 1f);
    }

    /// <inheritdoc />
    public void Process(Span<float> samples, int channels, int sampleRate)
    {
        if (channels != 2)
            return;

        float p = pan;
        if (p == 0f)
            return;

        // 等功率声像：p=0 时左右都为 cos(π/4)=0.707；p=±1 时一侧为 1、另一侧为 0。
        float angle = (p + 1f) * 0.25f * MathF.PI;
        float left = MathF.Cos(angle) * 1.41421356f; // 居中归一化为 1
        float right = MathF.Sin(angle) * 1.41421356f;

        for (int i = 0; i + 1 < samples.Length; i += 2)
        {
            samples[i] *= left;
            samples[i + 1] *= right;
        }
    }
}
