using Line.Framework.Types;

namespace Line.Framework.Audio;

/// <summary>
/// 音频通用换算。
/// </summary>
public static class AudioMath
{
    /// <summary>默认的 dB 下限（静音）。</summary>
    public const float DefaultMinDb = -120f;

    /// <summary>长度未知时 <see cref="IAudioChannel.Length"/> 的约定返回值（-1 秒）。</summary>
    public static readonly TimeSpan UnknownLength = TimeSpan.FromSeconds(-1);

    /// <summary>把音量值钳到 0..1（NaN 视作 1）。</summary>
    public static double ClampVolume(double value) =>
        double.IsNaN(value) ? 1.0 : Math.Clamp(value, 0.0, 1.0);

    /// <summary>读取一个音量 DynamicValue 并钳到 0..1（null 视作 1）。</summary>
    public static double ReadVolume(DynamicValue<double> volume) =>
        volume == null ? 1.0 : ClampVolume(volume.Value);

    /// <summary>时长是否可知（非负）。</summary>
    public static bool IsLengthKnown(TimeSpan length) => length >= TimeSpan.Zero;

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
