namespace Line.Framework.Audio;

/// <summary>
/// PCM 音频流的样本编码格式。管线内统一按交错（interleaved）存储。
/// </summary>
public enum AudioFormat
{
    /// <summary>
    /// 交错 float32，样本范围 [-1, 1]，内存序小端。
    /// <para>这是框架的标准管线格式：解码、混音、插件、设备回调都使用它。</para>
    /// </summary>
    Float32,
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
            AudioFormat.Float32 => sizeof(float),
            _ => throw new NotSupportedException($"不支持的音频格式：{format}"),
        };
}
