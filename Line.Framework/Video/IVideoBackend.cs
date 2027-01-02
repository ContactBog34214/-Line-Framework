namespace Line.Framework.Video;

/// <summary>
/// 视频后端（相当于音频的 <see cref="Line.Framework.Audio.IAudioSystem"/>）：
/// 视频功能的根对象，负责把「编码数据 / 原始帧数据」变成 <see cref="IVideoChannel"/>。
/// <para>
/// 默认实现是 <c>FfmpegVideoBackend</c>（Line.Framework.Default，靠 ffmpeg 子进程解码）；
/// 第三方可以只依赖核心抽象自己写后端（比如基于 libav* 的 P/Invoke 或虚拟帧源）。
/// </para>
/// <para>多个后端实例可共存，核心不持有任何全局状态。</para>
/// </summary>
public interface IVideoBackend : IDisposable
{
    /// <summary>后端名（如 <c>FFmpeg</c>）。</summary>
    string Name { get; }

    /// <summary>
    /// 用「<b>解码后的原始帧数据</b> + 格式」建通道：
    /// <paramref name="rawFrames"/> 里每帧紧密排列 <see cref="VideoFormat.FrameBytes"/> 字节
    /// （长度决定帧数）。等价于音频的 <c>CreateChannel(pcm, format, channels, sampleRate)</c>。
    /// </summary>
    IVideoChannel CreateChannel(Stream rawFrames, VideoFormat format);

    /// <summary>用编码数据（mp4/mkv/webm…）建通道：后端自己识别封装并解码。</summary>
    IVideoChannel FromEncodedStream(Stream encoded);

    /// <summary>用编码字节建通道（便捷重载）。</summary>
    IVideoChannel FromEncodedData(byte[] data);

    /// <summary>
    /// 用文件路径建通道（大文件走这条：不把数据读进内存，解码器直接读文件）。
    /// </summary>
    IVideoChannel FromFile(string path);
}
