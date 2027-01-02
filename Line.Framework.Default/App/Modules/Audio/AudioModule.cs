using Line.Framework.Audio;
using Line.Framework.Default.Audio;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Resource.Audio;

namespace Line.Framework.Default.App.Modules.Audio
{
    /// <summary>
    /// 音频模块：持有 <see cref="IAudioSystem"/>，并在存在 <see cref="ResourceModule"/> 时
    /// 向资源管理器注册 "Audio" 资源类型。
    /// <para>
    /// 默认使用 <see cref="MiniaudioAudioSystem"/>；可通过 <see cref="CreateSystem"/>
    /// 换成自定义后端（如 VirtualAudioKit 或第三方实现）。
    /// </para>
    /// </summary>
    public sealed class AudioModule : AppModule
    {
        public override Type Group => typeof(AudioModule);

        private IAudioSystem system;
        private IAudioPlaybackContext playback;

        /// <summary>本模块的音频系统。</summary>
        public IAudioSystem System => system;

        /// <summary>
        /// 本模块挂进 UI 上下文的「默认音频播放环境」（懒创建默认设备 → Output → Group）。
        /// 控件（例如 VideoPlayer）通过 <see cref="Line.Framework.Audio.IAudioPlaybackContext"/>
        /// 从 UIContext 取它。
        /// </summary>
        public IAudioPlaybackContext Playback => playback;

        /// <summary>自定义音频系统工厂；为 null 时用内置的 miniaudio 后端。</summary>
        public Func<IAudioSystem> CreateSystem { get; init; }

        /// <summary>重建播放环境的串行锁：快速连点「换后端/换设备」时不能两个重建同时改字段。</summary>
        private readonly object playbackGate = new();

        protected override void Init()
        {
            system = CreateSystem?.Invoke() ?? new MiniaudioAudioSystem();
            playback = new AudioPlaybackContext(system);
            // 开设备是阻塞操作（几十~几百毫秒）：丢到后台，别卡应用初始化 / 第一帧
            _ = playback.EnsureStartedAsync();
            TryRegisterResourceType();
            TryBindToUi();
        }

        /// <summary>
        /// 用新的系统/设备<b>重建</b>默认播放环境（换后端、换设备时用）：旧环境从
        /// <see cref="UIContext"/> 摘掉并释放，新环境挂回去，并返回给调用方直接用。
        /// <para>
        /// 新环境是<b>懒创建</b>设备/输出的（第一次读 <see cref="IAudioPlaybackContext.Available"/>
        /// 才真去开设备），所以这里不会因为环境没有音频设备而抛异常。
        /// </para>
        /// </summary>
        /// <param name="createSystem">新的音频系统工厂；null = 用 <see cref="CreateSystem"/> 或默认后端。</param>
        /// <param name="deviceId">设备 ID（逗号分隔多输出）；null = 默认设备。</param>
        public IAudioPlaybackContext RebuildPlayback(Func<IAudioSystem> createSystem = null, string deviceId = null)
        {
            // 串行化：两个并发重建会读到同一个旧环境并重复释放，或后一个覆盖前一个刚建的新环境
            // （新环境连同它的设备/输出就泄漏了，UIContext 的绑定顺序也乱）。
            lock (playbackGate)
            {
                var ui = UiModule();
                if (ui != null && playback != null)
                    ui.UnbindContextValue<IAudioPlaybackContext>(playback);

                // 老环境 / 老系统（关设备可能阻塞）都在后台收掉，别堵调用方（可能是渲染线程）。
                // 顺序要紧：先等「老环境的设备/输出/组」清理完，再销毁老系统
                // （反了就是拿已经没了的系统去释放设备 → use-after-free）。
                var oldPlayback = playback;
                var oldSystem = system;
                var cleanup = (oldPlayback as AudioPlaybackContext)?.DisposeAsync();
                if (oldPlayback != null && cleanup == null)
                    oldPlayback.Dispose();
                if (oldSystem != null)
                    Task.Run(async () =>
                    {
                        if (cleanup != null)
                        {
                            try
                            {
                                await cleanup.ConfigureAwait(false);
                            }
                            catch
                            {
                                // 清理失败也继续销毁系统
                            }
                        }
                        try
                        {
                            oldSystem.Dispose();
                        }
                        catch
                        {
                            // 释放失败不影响新环境
                        }
                    });

                system = (createSystem ?? CreateSystem)?.Invoke() ?? new MiniaudioAudioSystem();
                playback = new AudioPlaybackContext(system, deviceId);

                // 新环境的设备同样在后台开（调用方按帧轮询 Available）
                _ = playback.EnsureStartedAsync();

                TryRegisterResourceType();

                if (ui != null)
                    ui.BindContextValue<IAudioPlaybackContext>(playback);

                return playback;
            }
        }

        private Line.Framework.Default.App.Modules.UI.UIModule UiModule() =>
            TargetApplication != null
                && TargetApplication.TryGetModule<Line.Framework.Default.App.Modules.UI.UIModule>(out var ui)
                && ui.Inited
                ? ui
                : null;

        /// <summary>
        /// 把 <see cref="Playback"/> 挂到 <see cref="UIModule.Root"/> 的 Context（幂等）。
        /// <para>两个模块谁先 Init 都可能：UIModule 晚 Init 时它的 BindContextServices 会反过来取。</para>
        /// </summary>
        internal void TryBindToUi()
        {
            if (playback == null || TargetApplication == null)
                return;

            UiModule()?.BindContextValue<IAudioPlaybackContext>(playback);
        }

        /// <summary>
        /// 把 "Audio" 资源类型注册到 <see cref="ResourceModule"/>（幂等）。
        /// <para>
        /// 两个模块谁先 Init 都可能：<see cref="Init"/> 里调一次，
        /// <see cref="ResourceModule"/> 晚 Init 时也会反过来调本方法（见它的 Init）。
        /// </para>
        /// </summary>
        internal void TryRegisterResourceType()
        {
            if (system == null || TargetApplication == null)
                return;

            if (
                TargetApplication.TryGetModule<ResourceModule>(out var res)
                && res.Resource != null
            )
            {
                res.Resource.AddType("Audio", new TAudio(system));
            }
        }

        protected override void OnDispose()
        {
            if (
                TargetApplication != null
                && TargetApplication.TryGetModule<ResourceModule>(out var res)
                && res.Resource != null
            )
            {
                res.Resource.DisposeType("Audio");
            }

            // 和 RebuildPlayback 串行：拆除期间不能有重建在改字段。
            // 顺序同重建：先等环境（设备/输出/组）清理完，再销毁系统。
            lock (playbackGate)
            {
                UiModule()?.UnbindContextValue<IAudioPlaybackContext>(playback);

                var oldPlayback = playback;
                var oldSystem = system;
                playback = null;
                system = null;

                var cleanup = (oldPlayback as AudioPlaybackContext)?.DisposeAsync();
                if (oldPlayback != null && cleanup == null)
                    oldPlayback.Dispose();
                if (cleanup != null && !cleanup.IsCompleted)
                {
                    // 清理还没完（设备可能卡在慢启动里）：先等一会儿，超时就把「销毁系统」
                    // 挂到清理任务之后 —— 绝不能在后台还在用这个系统的时候把它销毁。
                    bool done;
                    try
                    {
                        done = cleanup.Wait(2000);
                    }
                    catch
                    {
                        done = true;
                    }
                    if (!done)
                    {
                        var sys = oldSystem;
                        oldSystem = null;
                        Task.Run(async () =>
                        {
                            try
                            {
                                await cleanup.ConfigureAwait(false);
                            }
                            catch
                            {
                                // 忽略
                            }
                            try
                            {
                                sys?.Dispose();
                            }
                            catch
                            {
                                // 退出路径：忽略
                            }
                        });
                    }
                }
                try
                {
                    oldSystem?.Dispose();
                }
                catch
                {
                    // 退出路径：释放异常忽略
                }
            }
        }
    }
}
