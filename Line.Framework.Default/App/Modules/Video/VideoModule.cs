using Line.Framework.Default.Video;
using Line.Framework.Video;

namespace Line.Framework.Default.App.Modules.Video;

/// <summary>
/// 视频模块：把默认后端的 FFmpeg 解码器工厂注册进核心的 <see cref="VideoDecoders"/>。
/// <para>
/// 视频解码只依赖外部 <c>ffmpeg</c> 命令行工具，不依赖 GPU / 渲染器，
/// 因此可以在任意模块之前挂载；不挂本模块时也可以手动
/// <c>VideoDecoders.Register(new FfmpegVideoDecoderFactory())</c>。
/// </para>
/// </summary>
public sealed class VideoModule : AppModule
{
    public override Type Group => typeof(VideoModule);

    /// <summary>本模块注册的工厂实例。</summary>
    public IVideoDecoderFactory Factory { get; private set; }

    protected override void Init()
    {
        Factory = new FfmpegVideoDecoderFactory();
        VideoDecoders.Register(Factory);
    }

    protected override void OnDispose()
    {
        if (Factory != null)
            VideoDecoders.Unregister(Factory);
        Factory = null;
    }
}
