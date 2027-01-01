using Line.Framework.Default.Video;
using Line.Framework.Resource.Video;
using Line.Framework.Video;

namespace Line.Framework.Default.App.Modules.Video;

/// <summary>
/// 视频模块：把默认后端的 FFmpeg 解码器工厂注册进核心的 <see cref="VideoDecoders"/>，
/// 并在存在 <see cref="Line.Framework.Default.App.Modules.Resource.ResourceModule"/> 时
/// 向资源管理器注册 "Video" 资源类型。
/// <para>
/// 视频解码只依赖外部 <c>ffmpeg</c> 命令行工具，不依赖 GPU / 渲染器，
/// 因此可以在任意模块之前挂载；不挂本模块时也可以手动
/// <c>VideoDecoders.Register(new FfmpegVideoDecoderFactory())</c>。
/// </para>
/// <para>
/// 资源类型的注册语义与 <see cref="Line.Framework.Default.App.Modules.Audio.AudioModule"/> 一致：
/// 两个模块谁先 Init 都可能，双方互相补注册一次（见 <see cref="TryRegisterResourceType"/>）。
/// </para>
/// </summary>
public sealed class VideoModule : AppModule
{
    public override Type Group => typeof(VideoModule);

    /// <summary>本模块注册的工厂实例。</summary>
    public IVideoDecoderFactory Factory { get; private set; }

    /// <summary>本模块注册的视频资源类型（持有工厂，供 "Video" 类型打开解码器）。</summary>
    public TVideo VideoType { get; private set; }

    protected override void Init()
    {
        var factory = new FfmpegVideoDecoderFactory();
        Factory = factory;
        VideoDecoders.Register(factory);

        // 视频资源类型：「格式 + 数据」走 factory.Open(format, data)；
        // 「文件路径」走 factory.Open(path)（可选，直接从路径读，不复制数据）。
        VideoType = new TVideo(
            (format, data) => factory.Open(format, data),
            path => factory.Open(path)
        );
        TryRegisterResourceType();
    }

    /// <summary>
    /// 把 "Video" 资源类型注册到 <see cref="Line.Framework.Default.App.Modules.Resource.ResourceModule"/>
    /// （幂等；ResourceModule 晚 Init 时它会反过来调本方法）。
    /// </summary>
    internal void TryRegisterResourceType()
    {
        if (VideoType == null || TargetApplication == null)
            return;

        if (
            TargetApplication.TryGetModule<Line.Framework.Default.App.Modules.Resource.ResourceModule>(
                out var res
            )
            && res.Resource != null
        )
        {
            res.Resource.AddType("Video", VideoType);
        }
    }

    protected override void OnDispose()
    {
        if (TargetApplication != null && TargetApplication.TryGetModule<Line.Framework.Default.App.Modules.Resource.ResourceModule>(out var res) && res.Resource != null)
        {
            res.Resource.DisposeType("Video");
        }

        if (Factory != null)
            VideoDecoders.Unregister(Factory);
        Factory = null;
        VideoType = null;
    }
}
