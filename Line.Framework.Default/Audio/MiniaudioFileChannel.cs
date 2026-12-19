using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// 文件 Channel：独立的文件/字节音频类型。
/// <para>
/// 与只管「指定格式 PCM 流」的普通 Channel 不同，它持有 miniaudio 解码器，
/// 随着播放（读取）逐渐把解码出的 float32 PCM 写进内存流，而不是创建时整段解码。
/// 支持定位与循环；长度取解码器报告的总帧数（不支持查询时为 -1s，流读完后再补上）。
/// </para>
/// </summary>
public sealed class MiniaudioFileChannel : VirtualAudioChannel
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

    /// <summary>底层渐进解码流（当前已解码进内存的字节数可用于观察解码进展）。</summary>
    public new MiniaudioDecodeStream Stream => (MiniaudioDecodeStream)base.Stream;
}
