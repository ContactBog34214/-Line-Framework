namespace Line.Framework.Audio;

/// <summary>
/// 音频通用换算。
/// </summary>
public static class AudioMath
{
    /// <summary>默认的 dB 下限（静音）。</summary>
    public const float DefaultMinDb = -120f;

    /// <summary>
    /// 线性幅值转 dB（上限 0，下限 <paramref name="minDb"/>）。
    /// <para>幅值为 0 或负数时直接返回 <paramref name="minDb"/>，不返回 -∞。</para>
    /// </summary>
    public static float LinearToDb(float amplitude, float minDb = DefaultMinDb)
    {
        if (amplitude <= 0f || float.IsNaN(amplitude))
            return minDb;

        float db = 20f * MathF.Log10(amplitude);
        return Math.Clamp(db, minDb, 0f);
    }
}
