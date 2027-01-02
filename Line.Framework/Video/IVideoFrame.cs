using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Video;

/// <summary>
/// 一帧解码结果。
/// <para>
/// <b>不可变视图</b>：像素、格式、时间码都是只读的（<c>[Const]</c> 契约）。
/// </para>
/// <para>
/// <b>生命周期</b>：像素缓冲来自缓冲池。它是<b>资源</b>（<see cref="IDisposable"/>），
/// 归还语义是「释放一次引用」：
/// <list type="bullet">
/// <item><see cref="IVideo.GetFrame"/> 返回<b>自有</b>（<c>[Owned]</c>）帧 —— 用完要
///       <c>Dispose()</c>（或 <c>using</c>）；不 Dispose 不会坏，只是那块缓冲要等 GC。</item>
/// <item><see cref="IVideo.Current"/> 返回<b>借用</b>（<c>[Borrow]</c>）帧 —— <b>不要</b>
///       Dispose 它，只在当前帧还留在实例的预取窗口里时有效。</item>
/// </list>
/// </para>
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public interface IVideoFrame : IDisposable
{
    /// <summary>像素数据（紧密排列，长度 = <see cref="FrameBytes"/>）。</summary>
    ReadOnlyMemory<byte> Pixels { get; }

    /// <summary>帧格式（宽 / 高 / 像素格式 / 帧率）。</summary>
    VideoFormat Format { get; }

    /// <summary>帧宽（像素）。</summary>
    int Width { get; }

    /// <summary>帧高（像素）。</summary>
    int Height { get; }

    /// <summary>像素格式。</summary>
    VideoPixelFormat PixelFormat { get; }

    /// <summary>帧率（帧/秒）。</summary>
    double FrameRate { get; }

    /// <summary>源码率（bps，未知识 0）；与 <see cref="VideoInfo.Bitrate"/> 同源。</summary>
    long Bitrate { get; }

    /// <summary>这一帧未压缩的字节数（= Width * Height * BytesPerPixel）。</summary>
    int FrameBytes { get; }

    /// <summary>该帧在源时间轴上的呈现时间。</summary>
    TimeSpan Position { get; }

    /// <summary>帧序号（从 0 起）。</summary>
    long Index { get; }
}
