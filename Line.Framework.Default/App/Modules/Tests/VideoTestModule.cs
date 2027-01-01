using Line.Framework.Default.App.Modules.Audio;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.Video;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Resource;
using Line.Framework.Resource.Video;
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

        protected override void Init()
        {
            // 资源管理器里登记测试视频（EmbeddedResource 流 → TVideo.Create → byte[]）
            if (TargetApplication.TryGetModule<ResourceModule>(out var res) && res.Resource != null)
            {
                using var stream = typeof(VideoTestModule).Assembly.GetManifestResourceStream(
                    "SimpleGame.assets.test-video.mp4"
                ) ?? throw new InvalidOperationException("内置测试视频缺失（SimpleGame.assets.test-video.mp4）。");
                _ = res.Resource.Create("Video", "test-video", stream);
            }

            if (TargetApplication.TryGetModule<UIModule>(out var ui) && ui.Root != null)
            {
                player = new VideoPlayer
                {
                    Name = "VideoTest",
                    VideoId = "test-video",
                    TouchMode = TouchMode.None,
                };
                ui.Root.AddChild(player);
            }

            // 稍后自动播放（等资源装载完成）
            player?.Play();
        }

        protected override void OnDispose()
        {
            player = null;
        }
    }
}
