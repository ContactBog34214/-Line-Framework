using Line.Framework.Default.App.Modules.Audio;
using Line.Framework.Default.App.Modules.Video;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;

namespace Line.Framework.Default.App.Modules.Resource
{
    /// <summary>
    /// 资产管理模块：提供 <see cref="ResourceManager"/> 并注册默认的资源构建器。
    /// <para>
    /// <b>为什么需要 <see cref="RendererModule"/></b>：纹理与字体都要用渲染器的
    /// <see cref="RendererModule.ResourceLayout"/> 建资源集 —— 那是「采样器槽位怎么排」
    /// 的唯一真相源，各建一份就会漂移。
    /// </para>
    /// <para>
    /// 挂载顺序：<b>在 <see cref="RendererModule"/> 之后</b>。
    /// </para>
    /// <para>
    /// <b>同步语义</b>（照旧，别改回 await）：SDL3 的 GPU API 不是线程安全的，
    /// 资源加载里任何一次 await 导致的续体线程漂移，都可能让
    /// <c>SDL_CreateGPUTexture</c> 直接段错误。加载必须在调用方给出的线程上跑完。
    /// </para>
    /// </summary>
    public sealed class ResourceModule : AppModule
    {
        public override Type Group => typeof(ResourceModule);

        public ResourceManager Resource { get; private set; }

        /// <summary>
        /// 是否自动注册内置构建器（Image / Font）。
        /// <para>
        /// 音频（"Audio"）由 <c>AudioModule</c> 注册，不在这里：音频系统是独立模块，
        /// 不强依赖 GPU。
        /// </para>
        /// </summary>
        public bool RegisterDefaultTypes { get; init; } = true;

        /// <summary>
        /// 是否让资源管理器自动释放闲置资源。
        /// <para>
        /// <b>默认关闭</b>，这是刻意的：字体/纹理的重载代价是「重新解析 +
        /// 重建全部已用字形纹理」（CJK 字体几十秒级），而自动释放的收益只是
        /// 省一点显存。默认开着就等于默认给自己埋一个「随机卡几十秒」的雷 ——
        /// 之前那个 <c>Time &gt; NumGet * 300</c> 的恒真条件就是这么炸的。
        /// </para>
        /// <para>
        /// 需要时打开它，并配合 <see cref="IdleThreshold"/> 设一个够长的空闲期。
        /// 打开后释放动作一定会封送到 GPU 线程（见 <c>Init</c> 里的 Dispatcher 赋值）。
        /// </para>
        /// </summary>
        public bool AutoReleaseResources { get; init; }

        /// <summary>空闲多久后才允许被自动释放。仅在 <see cref="AutoReleaseResources"/> 为真时生效。</summary>
        public TimeSpan IdleThreshold { get; init; } = TimeSpan.FromSeconds(60);

        protected override void Init()
        {
            if (!TargetApplication.TryGetModule<GPUModule>(out var gpu) || !gpu.Inited)
                throw new InvalidOperationException("ResourceModule requires a GPUModule.");

            if (!TargetApplication.TryGetModule<RendererModule>(out var renderer) || !renderer.Inited)
                throw new InvalidOperationException(
                    "ResourceModule requires a RendererModule (for the resource layout)."
                );

            Resource = new ResourceManager
            {
                AutoReleaseResources = AutoReleaseResources,
                IdleThreshold = IdleThreshold,
            };

            // 定时器跑在线程池上；GPU 资源的释放必须回到 GPU 线程。
            //
            // <b>资源的创建与释放都必须在 GPU 线程上</b>：纹理、字体图集
            // 全是 SDL GPU 资源，放错线程会静默写坏堆（139 段错误 /
            // 关闭时丢纹理后崩溃）。
            //
            // 不能用 Application.Invoke —— 那是应用线程，不是设备线程。
            var gpuThread = gpu.Thread;
            if (gpuThread != null)
                Resource.Dispatcher = work => gpuThread.Post(work);

            // 音频类型归 AudioModule：它可能先于本模块 Init（那时它找不到 ResourceModule）。
            // 这里反过来补注册一次，使两模块的添加顺序不再影响 "Audio" 类型是否存在。
            if (TargetApplication.TryGetModule<AudioModule>(out var audio) && audio.Inited)
                audio.TryRegisterResourceType();

            // 视频类型同理归 VideoModule（不依赖 GPU/渲染器，可能先于本模块 Init）。
            if (TargetApplication.TryGetModule<VideoModule>(out var video) && video.Inited)
                video.TryRegisterResourceType();

            // 把资源管理器作为 Context 能力挂到 UI 根容器（控件从 Context 取，不再构造注入）。
            // ⚠️ 这里必须直接传 Resource：本模块此时还没被 AddModuleCore 注册进模块表，
            // 走 UIModule.BindContextServices() 反查会查不到（常见顺序：UI 先于本模块）。
            // 反过来（本模块先 Init）时 UIModule.Init 自己会挂。
            if (TargetApplication.TryGetModule<UIModule>(out var ui) && ui.Inited)
                ui.BindResourceProvider(Resource);

            if (!RegisterDefaultTypes)
                return;

            Resource.AddType("Image", new TResourceSet(gpu.Device, renderer.ResourceLayout));
            Resource.AddType("Font", new TFont(gpu.Device, renderer.ResourceLayout));
        }

        /// <summary>
        /// 释放全部资产。<b>必须在 GPU 线程上执行</b> ——
        /// 每个资产的 <c>Release</c> 都会 <c>SDL_ReleaseGPUTexture</c>，
        /// 放错线程就是 139。
        /// </summary>
        protected override void OnDispose()
        {
            // 把之前挂到 UI 根 Context 的能力摘掉，避免 Context 里留下已释放的 ResourceManager。
            // （此时本模块已从应用的模块表里摸除，但 UIModule 还在，查得到。）
            // 摘除同样排到渲染线程执行（见 UIModule.UnbindResourceProvider）。
            if (
                TargetApplication != null
                && TargetApplication.TryGetModule<UIModule>(out var ui)
                && ui.Inited
            )
                ui.UnbindResourceProvider(Resource);

            // 先摘掉封送通道：否则定时器可能在拆除期间又投一批释放进来，
            // 而那时我们正在整体释放。
            if (Resource != null)
                Resource.Dispatcher = null;

            var gpu = TargetApplication?.TryGetModule<GPUModule>(out var g) == true ? g : null;

            if (gpu?.Thread != null)
            {
                try
                {
                    gpu.OnGpuThread(
                        () =>
                        {
                            Resource?.Dispose();
                        },
                        "dispose resources"
                    );
                }
                catch (Exception ex)
                {
                    // 拆除路径上不抛：抛出去后面的模块就得不到释放。
                    Log.Error($"[{GetType().Name}] dispose on GPU thread failed: {ex}");
                }
            }
            else
            {
                // GPU 线程已不在（Init 早期失败）：就地尽力释放。
                Resource?.Dispose();
            }

            Resource = null;
        }
    }
}
