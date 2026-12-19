using Line.Framework.Graphics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 渲染器模块：创建顶点 / 片元着色器。
    /// <para>
    /// 图形设备与主交换链一律按 <see cref="GPUModule"/> 组取用，
    /// 因此本模块对具体后端（SDL3 / Veldrid）一无所知。
    /// </para>
    /// </summary>
    public abstract class RendererModule : AppModule
    {
        public sealed override Type Group => typeof(RendererModule);
        public IShader VertexShader { get; protected set; }

        public IShader FragmentShader { get; protected set; }

        public IResourceLayout ResourceLayout { get; protected set; }

        public IPipeline Pipeline { get; protected set; }

        /// <summary>
        /// 1×1 白纹理。
        /// <para>
        /// 没绑资源集的纯色顶点用它占位：采样结果是纯白，乘上顶点色就是顶点色本身。
        /// 没有它就不能绑数量为 0 的贴图槽 —— SDL3 会直接拒绝，
        /// Veldrid 可能渲染成全黑且不报错。
        /// </para>
        /// </summary>
        public ITexture WhiteTexture { get; protected set; }

        /// <summary>
        /// 默认资源集：用 <see cref="ResourceLayout"/> 包住 <see cref="WhiteTexture"/>。
        /// <para>
        /// 供 <see cref="Vertex.ResourceSet"/> 为 null 的顶点使用。
        /// <b>必须在 <see cref="ResourceLayout"/> 建好之后创建</b>，因为布局是它的依赖。
        /// </para>
        /// </summary>
        public IResourceSet DefaultResourceSet { get; protected set; }

        /// <summary>
        /// 呈现目标；为 null 时从 <see cref="GPUModule.MainSwapchain"/> 取。
        /// </summary>
        public virtual ISwapchain Swapchain { get; set; }

        /// <summary>
        /// 呈现耗时超过这个值才算「慢」并告警。
        /// <para>
        /// 参考值：一帧 60Hz = 16.7ms。呈现本身应当接近 0（提交即呈现），
        /// 只有在等交换链图像时才会变长。因此把阈值放在一帧附近 ——
        /// 1~2ms 属于正常的驱动开销，报出来只会刷屏。
        /// </para>
        /// <para>
        /// 窗口不可见时 acquire 会等到超时（实测近 1 秒），那种情况由
        /// <c>AutoRendererModule</c> 直接跳过渲染，不该走到这里。
        /// </para>
        /// </summary>
        public long SlowPresentThresholdMs { get; set; } = 16;

        protected IGraphicsDevice gpu;

        /// <summary>
        /// 提供 <see cref="gpu"/> 的模块，用于在渲染前落地待处理的窗口尺寸变化。
        /// <para>
        /// 保存模块本身（而不只是设备）是因为 resize 属于交换链的生命周期管理，
        /// 语义上归 <see cref="GPUModule"/>，渲染器只是「恰好在正确的线程上」。
        /// </para>
        /// </summary>
        protected GPUModule gpuModule;

        protected override void Init()
        {
            // 注意这里是 ||：找不到模块、或找到了但没 Init 成功，两种都要抛。
            // 写成 && 会在「找到了」时短路（永远不抛），在「没找到」时对 null 取属性（NRE）。
            if (!TargetApplication.TryGetModule<GPUModule>(out var m) || !m.Inited)
                throw new InvalidOperationException(
                    "RendererModule requires a GPUModule (any backend)."
                );

            gpuModule = m;
            gpu = m.Device;
            Swapchain ??= m.MainSwapchain;

            // 管线、着色器、资源布局、白纹理全都是 GPU 资源，
            // 必须在设备所属的渲染线程上创建。
            m.OnGpuThread(
                () =>
                {
                    try
                    {
                        InitResourceLayout();
                        InitShader();
                        InitFallbackResources();
                        InitPipeline();
                    }
                    catch
                    {
                        // 逆序释放：pipeline 引用着 shader 与资源布局，
                        // 先放 shader 再放 pipeline 在 Vulkan 上是「释放仍被引用的对象」。
                        Pipeline?.Dispose();
                        DefaultResourceSet?.Dispose();
                        WhiteTexture?.Dispose();
                        VertexShader?.Dispose();
                        FragmentShader?.Dispose();
                        ResourceLayout?.Dispose();
                        VertexShader = FragmentShader = null;
                        Pipeline = null;
                        DefaultResourceSet = null;
                        WhiteTexture = null;
                        ResourceLayout = null;
                        throw;
                    }
                },
                $"{GetType().Name} init"
            );
        }

        /// <summary>
        /// 子类只提供两份着色器描述，不再自己拼创建流程。
        /// <para>
        /// <b>片段着色器的 <c>ResourceLayout</c> 由基类补齐</b>：SDL3 后端的
        /// <c>ShaderCreateInfo.ResourceLayout</c> 是必需项，漏了会在绑采样器槽时失败；
        /// 而 Veldrid 可以省 —— 也就是说漏了只在 SDL3 上炸，Veldrid 测不出来。
        /// </para>
        /// </summary>
        protected abstract ShaderCreateInfo VertexShaderDesc { get; }

        /// <inheritdoc cref="VertexShaderDesc"/>
        protected abstract ShaderCreateInfo FragmentShaderDesc { get; }

        /// <summary>
        /// 创建着色器。顺序是固定的：先有 <see cref="ResourceLayout"/>，才能填
        /// <c>ResourceLayout</c> 后再建 shader。
        /// </summary>
        protected virtual void InitShader()
        {
            var vs = VertexShaderDesc;
            VertexShader = gpu.ResourceFactory.CreateShader(vs);

            var fs = FragmentShaderDesc;
            fs.ResourceLayout = ResourceLayout;
            FragmentShader = gpu.ResourceFactory.CreateShader(fs);
        }

        protected virtual void InitResourceLayout()
        {
            ResourceLayout = gpu.ResourceFactory.CreateResourceLayout(
                new()
                {
                    Elements =
                    [
                        new()
                        {
                            Name = "Texture",
                            Stages = ShaderStage.Fragment,
                            Kind = ResourceKind.TextureSampler,
                        },
                    ],
                }
            );
        }

        protected virtual void InitFallbackResources()
        {
            WhiteTexture = gpu.ResourceFactory.CreateTexture(
                new()
                {
                    Width = 1,
                    Height = 1,
                    ArrayLayers = 1,
                    MipLevels = 1,
                    Format = PixelFormat.R8G8B8A8UNorm,
                    Usage = TextureUsage.Sampled,
                }
            );

            // 与 UI 纹理统一格式（R8G8B8A8UNorm），否则采样器格式与 shader 声明不一致。
            WhiteTexture.Update([255, 255, 255, 255], 0, 0, 0, 1, 1, 1, 0, 0);

            DefaultResourceSet = gpu.ResourceFactory.CreateResourceSet(
                new() { Layout = ResourceLayout, Texture = WhiteTexture }
            );
        }

        protected abstract void InitPipeline();

        protected override void OnDispose()
        {
            // 释放同样要在渲染线程上：这些都是那条线程的资源。
            gpuModule?.OnGpuThread(
                () =>
                {
                    gpu?.WaitForIdle();

                    // 与创建顺序相反。
                    Pipeline?.Dispose();
                    DefaultResourceSet?.Dispose();
                    WhiteTexture?.Dispose();
                    VertexShader?.Dispose();
                    FragmentShader?.Dispose();
                    ResourceLayout?.Dispose();
                },
                $"{GetType().Name} dispose"
            );

            VertexShader = FragmentShader = null;
            Pipeline = null;
            DefaultResourceSet = null;
            WhiteTexture = null;
            ResourceLayout = null;
            gpu = null;
            gpuModule = null;
        }

        /// <summary>
        /// 把 <paramref name="target"/> 解析成实际呈现目标，并告知「这一帧是否需要交换」。
        /// <para>
        /// 传入非 null → 用调用方的目标（离屏、别的交换链），<b>不交换</b>。
        /// 传入 null → 用本模块 <see cref="Swapchain"/> 的目标，<b>渲染完要交换</b>。
        /// </para>
        /// <para>
        /// 用「传 null 借用本模块交换链」这种写法是有意的：
        /// 常见路径（往自己的窗口画）不必每次写 <c>module.Render(v, module.Swapchain.RenderTarget)</c>，
        /// 而离屏渲染只要显式传目标就不会误触发交换。
        /// </para>
        /// </summary>
        /// <returns>解析后的目标为 null（无窗口 / 无交换链）时返回 false。</returns>
        protected bool ResolveTarget(ref IRenderTarget target)
        {
            if (target != null)
                return false;

            target = Swapchain?.RenderTarget;
            return target != null;
        }

        /// <summary>
        /// 绘制一帧到本模块自己的交换链，并交换呈现。
        /// <para>
        /// 等价于 <c>Render(ReadOnlySpan&lt;Vertex&gt;.Empty, null)</c> ——
        /// 顶点由子类自己决定（<see cref="AutoRendererModule.BuildFrame"/>）。
        /// </para>
        /// </summary>
        public void Render() => Render(ReadOnlySpan<Vertex>.Empty, null);

        /// <summary>
        /// 绘制一帧。
        /// <para>
        /// 这个方法<b>固定在基类</b>：解析目标 + 决定是否交换是每个渲染器都一样的流程，
        /// 子类只需要实现 <see cref="RenderCore"/>。
        /// 把它做成 abstract 会让每个子类都重复一遍 ResolveTarget/Swap，且互相容易漂移。
        /// </para>
        /// </summary>
        /// <param name="vertices">顶点清单，像素坐标（左上原点）。</param>
        /// <param name="target">
        /// 呈现目标。传 <c>null</c> 时用本模块的 <see cref="Swapchain"/>，
        /// 并在绘制完成后自动 <c>Swap()</c>；传具体目标则完全由调用方负责呈现。
        /// </param>
        public virtual void Render(ReadOnlySpan<Vertex> vertices, IRenderTarget target = null)
        {
            var renderClock = System.Diagnostics.Stopwatch.StartNew();

            // 窗口尺寸变化必须在采集 target 尺寸之前落地：这一帧的顶点
            // 是按新尺寸算的，若交换链还停在旧尺寸，内容和目标就对不上。
            // 由渲染线程（当前线程）执行，避免与录制中的命令列表并发。
            gpuModule?.ApplyPendingResize();
            gpuModule?.PumpPendingVSync();

            // 传 null = 用自己的交换链，画完要交换；传具体目标 = 调用方负责呈现。
            bool present = ResolveTarget(ref target);

            if (target == null || Pipeline == null)
                return;

            RenderCore(vertices, target);

            long afterCore = renderClock.ElapsedMilliseconds;

            if (present)
                Swapchain?.Swap();

            // <b>慢帧诊断</b>：只关心「呈现」这一段。
            //
            // 呈现慢 = 被合成器/驱动挡住（交换链图像没人消费），这才是需要
            // 追的异常。draw+submit 慢属于我们自己的 CPU 工作 —— 它由各模块
            // 自己的计时负责（例如 UIRendererModule 的合成耗时），
            // 在这里重复报一遍只是噪音。
            long total = renderClock.ElapsedMilliseconds;
            long presentMs = total - afterCore;

            if (presentMs >= SlowPresentThresholdMs)
            {
                Log.Warning(
                    $"[{GetType().Name}] slow present {presentMs}ms "
                        + $"(whole frame {total}ms) target={target.Width}x{target.Height}",
                    foldKey: $"{GetType().Name}.slow-present"
                );
            }
        }

        /// <summary>
        /// 实际把顶点画到 <paramref name="target"/> 上（不含交换）。
        /// </summary>
        protected abstract void RenderCore(ReadOnlySpan<Vertex> vertices, IRenderTarget target);
    }
}
