using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// 文件 Channel：独立的文件/字节音频类型（继承 <see cref="MiniaudioChannel"/>）。
/// <para>
/// 持有 miniaudio 增量解码器（<see cref="MiniaudioDecodeStream"/>），随着播放（读取）
/// 逐渐把解码出的 float32 PCM 写进内存流，而不是创建时整段解码。
/// 支持定位与循环；长度取解码器报告的总帧数（不支持查询时为 -1s，流读完后再补上）。
/// </para>
/// </summary>
public sealed class MiniaudioFileChannel : MiniaudioChannel
{
    internal MiniaudioFileChannel(
        VirtualAudioSystem system,
        MiniaudioDecodeStream stream,
        int channels,
        int sampleRate,
        long totalFrames
    )
        : base(
            system,
            stream,
            AudioFormat.Float32,
            channels,
            sampleRate,
            ownsStream: true,
            knownLengthFrames: totalFrames,
            allowSeek: true
        ) { }

    /// <summary>底层渐进解码流（<see cref="MiniaudioDecodeStream.DecodedBytes"/> 可观察解码进展）。</summary>
    public new MiniaudioDecodeStream Stream => (MiniaudioDecodeStream)base.Stream;

    /// <summary>
    /// 源文件编码格式（WAV / FLAC / MP3）；null = 自动识别。
    /// <para>解码器在创建 Channel 时就按它打开，因此通过 <c>CreateChannel</c> 的
    /// format 参数指定；这里只读。</para>
    /// </summary>
    public AudioFileFormat? FileFormat => Stream.FileFormat;
}
