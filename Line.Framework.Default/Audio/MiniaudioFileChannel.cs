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
        SoftwareAudioSystem system,
        MiniaudioDecodeStream stream,
        int channels,
        int sampleRate,
        long totalFrames
    )
        : base(
            system,
            stream,
            stream.ResolvedFormat,
            channels,
            sampleRate,
            ownsStream: true,
            knownLengthFrames: totalFrames,
            allowSeek: true
        ) { }

    /// <summary>底层渐进解码流（<see cref="MiniaudioDecodeStream.DecodedBytes"/> 可观察解码进展）。</summary>
    public new MiniaudioDecodeStream Stream => (MiniaudioDecodeStream)base.Stream;

    /// <summary>
    /// 解码输出的音频数据样本格式（f32 / s16 / s24 / s32 / u8 / f64）。
    /// <para>
    /// null = 使用默认 <see cref="AudioFormat.Float32"/>。只能在开始播放（解码）之前设置；
    /// 设置后会重新打开解码器并按新格式输出，<see cref="IAudioChannel.Format"/> 同步更新。
    /// </para>
    /// </summary>
    public AudioFormat? DecodeFormat
    {
        get => Stream.Format;
        set
        {
            if (Stream.Format == value)
                return;
            if (!CanChangeFormat)
                throw new InvalidOperationException("已经开始解码，不能再更换样本格式。");
            Stream.SetFormat(value);
            ChangeFormat(value ?? AudioFormat.Float32);
        }
    }
}
