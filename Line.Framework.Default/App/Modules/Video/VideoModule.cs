using Line.Framework.Default.Video;
using Line.Framework.Resource.Video;
using Line.Framework.Video;

namespace Line.Framework.Default.App.Modules.Video;

/// <summary>
/// 视频模块：创建默认的视频后端（<see cref="FfmpegVideoBackend"/>）并暴露为
/// <see cref="Backend"/>，并在存在
/// <see cref="Line.Framework.Default.App.Modules.Resource.ResourceModule"/> 时
/// 向资源管理器注册 "Video" 资源类型。
/// <para>
/// 视频解码只依赖外部 <c>ffmpeg</c> 命令行工具，不依赖 GPU / 渲染器，
/// 因此可以在任意模块之前挂载；不挂本模块时也可以直接
/// <c>new FfmpegVideoBackend()</c> 用后端 API。
/// </para>
/// <para>
/// 资源类型的注册语义与 <see cref="Line.Framework.Default.App.Modules.Audio.AudioModule"/> 一致：
/// 两个模块谁先 Init 都可能，双方互相补注册一次（见 <see cref="TryRegisterResourceType"/>）。
/// </para>
/// </summary>
public sealed class VideoModule : AppModule
{
    public override Type Group => typeof(VideoModule);

    /// <summary>本模块的视频后端（默认 FFmpeg 实现）。</summary>
    public IVideoBackend Backend { get; private set; }

    /// <summary>本模块注册的视频资源类型（持有后端，供 "Video" 类型打开通道）。</summary>
    public TVideo VideoType { get; private set; }

    protected override void Init()
    {
        Backend = new FfmpegVideoBackend();
        VideoType = new TVideo(Backend);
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

        Backend?.Dispose();
        Backend = null;
        VideoType = null;
    }
}
