namespace Line.Framework.Audio;

/// <summary>
/// PCM 音频流的样本编码格式（管线内默认使用 <see cref="Float32"/>，交错存储）。
/// <para>数值与 miniaudio 的 <c>ma_format</c> 对应。</para>
/// </summary>
public enum AudioFormat
{
    /// <summary>无符号 8 位（0 = 中值，128 = 偏移）。</summary>
    UInt8 = 1,

    /// <summary>有符号 16 位 PCM（小端）。</summary>
    Int16 = 2,

    /// <summary>有符号 24 位 PCM（3 字节，小端）。</summary>
    Int24 = 3,

    /// <summary>有符号 32 位 PCM（小端）。</summary>
    Int32 = 4,

    /// <summary>单精度浮点（[-1, 1]，小端）。管线默认格式。</summary>
    Float32 = 5,

    /// <summary>双精度浮点（[-1, 1]，小端）。</summary>
    Float64 = 6,
}

/// <summary>
/// <see cref="AudioFormat"/> 的换算辅助。
/// </summary>
public static class AudioFormatInfo
{
    /// <summary>单个样本的字节数。</summary>
    public static int BytesPerSample(this AudioFormat format) =>
        format switch
        {
            AudioFormat.UInt8 => 1,
            AudioFormat.Int16 => 2,
            AudioFormat.Int24 => 3,
            AudioFormat.Int32 => 4,
            AudioFormat.Float32 => 4,
            AudioFormat.Float64 => 8,
            _ => throw new NotSupportedException($"不支持的音频格式：{format}"),
        };
}
