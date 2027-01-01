using System.Reflection;
using Line.Framework.Default.App.Modules.Audio;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.Video;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Resource;
using Line.Framework.Resource.Video;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.App.Modules.Tests
{
    /// <summary>
    /// 视频播放验证模块：把 FFmpeg 解码器工厂、视频资源类型挂进应用，
    /// 从资源管理器加载内置测试视频并挂一个 <see cref="VideoPlayer"/> 播放。
    /// <para>
    /// 验证点：资源类型注册（"Video"）、TVideo 的「格式 + 数据」路径、
    /// 解码器打开（ffmpeg 子进程）、解码线程按帧率推进、控件按 FrameVersion 换帧上载纹理。
    /// </para>
    /// <para>
    /// 依赖 <see cref="GPUModule"/>（资源管理器的纹理上传要在设备线程）与
    /// <see cref="ResourceModule"/>（挂载顺序需在其后）。
    /// </para>
    /// </summary>
    public sealed class VideoTestModule : AppModule
    {
        public override Type Group => typeof(VideoModule);

        private VideoPlayer player;

        /// <summary>演示视频在资源管理器里的 ID。</summary>
        public string ResourceId { get; set; } = "test-video";

        /// <summary>
        /// 演示视频的清单资源名。
        /// <para>
        /// <b>注意</b>：这个资源属于<b>宿主程序集</b>（如 SimpleGame 的
        /// <c>SimpleGame.assets.test-video.mp4</c>），不在 Line.Framework.Default 里，
        /// 所以必须从入口程序集（<see cref="Assembly.GetEntryAssembly"/>）里找，
        /// 用 <c>typeof(VideoTestModule).Assembly</c> 永远找不到。
        /// </para>
        /// </summary>
        public string EmbeddedResourceName { get; set; } = "SimpleGame.assets.test-video.mp4";

        protected override void Init()
        {
            // 资源管理器里登记测试视频（EmbeddedResource 流 → TVideo.Create → byte[]）
            if (TargetApplication.TryGetModule<ResourceModule>(out var res) && res.Resource != null)
            {
                var stream = OpenEmbeddedResource();
                if (stream == null)
                {
                    // 宿主没带这个资源时不抛异常：模块可以挂在别的应用里，
                    // 缺资源时只是没有演示画面，不应该让整个应用 Init 失败。
                    Log.Warning(
                        $"[VideoTestModule] 内置测试视频缺失（{EmbeddedResourceName}），已跳过演示视频加载。"
                    );
                }
                else
                {
                    using (stream)
                        _ = res.Resource.Create("Video", ResourceId, stream);
                }
            }

            if (TargetApplication.TryGetModule<UIModule>(out var ui) && ui.Root != null)
            {
                player = new VideoPlayer
                {
                    Name = "VideoTest",
                    VideoId = ResourceId,
                    TouchMode = TouchMode.None,
                    AutoPlay = true, // 句柄首次就绪时自动播放（Init 时 Play 是无效的，句柄尚未生成）
                };
                ui.Root.AddChild(player);
            }
        }

        /// <summary>从入口程序集（找不到时退而查当前调用程序集链）里打开清单资源流。</summary>
        private Stream OpenEmbeddedResource()
        {
            if (string.IsNullOrEmpty(EmbeddedResourceName))
                return null;

            var entry = Assembly.GetEntryAssembly();
            var stream = entry?.GetManifestResourceStream(EmbeddedResourceName);
            if (stream != null)
                return stream;

            // 兜底：入口程序集没找到时，沿着已加载程序集找一遍（例如被测试宿主加载时）。
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                stream = asm.GetManifestResourceStream(EmbeddedResourceName);
                if (stream != null)
                    return stream;
            }
            return null;
        }

        protected override void OnDispose()
        {
            player = null;
        }
    }
}
