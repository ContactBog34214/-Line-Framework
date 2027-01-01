using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// 默认视频后端：用 <c>ffmpeg</c> / <c>ffprobe</c> 子进程解码（不 P/Invoke libav*，
/// 跨平台、不增加原生依赖；代价是依赖用户机器上装了 FFmpeg）。
/// <para>
/// 「解码后的原始帧流 + 格式」这条路径不需要 ffmpeg，直接由核心/托管代码读帧
/// （<see cref="RawVideoChannel"/>）。
/// </para>
/// </summary>
public sealed class FfmpegVideoBackend : IVideoBackend
{
    public string Name => "FFmpeg";

    public IVideoChannel CreateChannel(Stream rawFrames, VideoFormat format)
    {
        ArgumentNullException.ThrowIfNull(rawFrames);
        ArgumentNullException.ThrowIfNull(format);
        return new RawVideoChannel(rawFrames, format);
    }

    public IVideoChannel FromEncodedStream(Stream encoded) => FfmpegVideoChannel.FromEncodedStream(encoded);

    public IVideoChannel FromEncodedData(byte[] data) => FfmpegVideoChannel.FromEncodedData(data);

    public IVideoChannel FromFile(string path) => FfmpegVideoChannel.FromFile(path);

    public void Dispose()
    {
        // 后端本身不持有资源（每个通道/实例各管自己的子进程与临时文件）
    }
}
