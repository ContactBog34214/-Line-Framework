using Line.Framework;
using Line.Framework.Graphics;
using Line.Framework.Types;
using SDL3;
using static SDL3.SDL;

namespace Line.Framework.Default.Graphics.SDL3;

/// <summary>
/// SDL3 命令缓冲的包装。
/// <para>
/// <b>生命周期与其他后端不同</b>：
/// <list type="bullet">
/// <item><c>Working = true</c> → <c>SDL_AcquireGPUCommandBuffer</c></item>
/// <item><c>Working = false</c> → 结束渲染通道（若有），但<b>不提交</b></item>
/// <item><c>IGraphicsDevice.SubmitCommands</c> → <c>SDL_SubmitGPUCommandBuffer</c>，
///       同时完成「提交 + 呈现」，因此 <c>ISwapchain.Swap()</c> 是空操作</item>
/// </list>
/// </para>
/// </summary>
public sealed class SDL3CommandList : ICommandList
{
    private readonly SDL3Device device;

    private IntPtr cmd;
    private IntPtr renderPass;

    /// <summary>
    /// 本帧的渲染目标纹理。
    /// <para>
    /// 交换链目标每帧从窗口取得一个纹理；离屏目标直接用它持有的纹理。
    /// 两者都归一到这两个句柄上，<see cref="EnsurePass"/> 不需要知道来源。
    /// </para>
    /// </summary>
    /// <summary>本帧全部颜色附件句柄（顺序 = 附件 index；交换链目标只有 1 个）。</summary>
    private IntPtr[] targetColors = [];

    private IntPtr targetDepth;

    /// <summary>
    /// 本命令缓冲内已经 acquire 过的交换链目标。
    /// <para>
    /// <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 对同一个命令缓冲重复调用
    /// 是无效的（会拿到 0 或重复索取），所以同一次录制里重复
    /// <c>SetRenderTarget(同一个交换链目标)</c> 必须复用第一次的结果。
    /// </para>
    /// </summary>
    /// <summary>当前绑定的渲染目标（用于判断「是否真的换了目标」）。</summary>
    private IRenderTarget activeTarget;

    private SDL3SwapchainTarget acquiredSwapTarget;

    private IntPtr acquiredSwapTexture;

    /// <summary>
    /// 与 <see cref="acquiredSwapTexture"/> 配对的深度纹理句柄。
    /// <para>
    /// 深度纹理可能在尺寸变化时被重建，但同一次录制里必须始终引用
    /// 同一个对象，所以和颜色纹理一起缓存。
    /// </para>
    /// </summary>
    private IntPtr acquiredSwapDepth;

    /// <summary>尚未被渲染通道消费的清屏颜色。</summary>
    private RgbaFloat?[] pendingClears = [];

    /// <summary>
    /// 尚未被渲染通道消费的深度清屏值。
    /// <para>
    /// <b>默认是 1.0 而不是 null</b>：深度纹理是持久对象，若沿用上一帧内容，
    /// 新帧会被旧深度挡住（表现为某些面永远不出现且随视角换面）。
    /// 这里记成 null 表示「调用方没指定」，实际建通道时按 1.0 处理。
    /// </para>
    /// </summary>
    private float? pendingDepthClear;

    private bool recording;

    /// <summary>连续拿到空交换链纹理的帧数。</summary>
    private static int emptyAcquireCount;

    /// <summary>
    /// 是否已进入“持续拿不到交换链纹理”的降级态。
    /// <para>
    /// 用状态机而不是“每次连击的第一帧就报”：高帧率下 Wayland 合成器来不及消费，
    /// 会形成「空 1~5 帧 → 成功 1 帧 → 再空」的锯齿，若每个锯齿都报一条，
    /// 日志会被 Warning/Debug 交替项塞满 —— 而<b>折叠只合并连续相同的条目</b>，
    /// 交替出现的两条永远不会被折叠。
    /// </para>
    /// </summary>
    private static bool swapchainDegraded;

    /// <summary>连续空多少帧才算进入降级态（1kHz 下约 30ms，60Hz 下约 0.5s）。</summary>
    private static readonly int EmptyAcquireDegradeThreshold = 30;    /// <summary>
    /// acquire 超过这个耗时才算「异常」并告警。
    /// <para>
    /// 参考值：交换链有多张图像，渲染快于合成器时 acquire 会阻塞到下一张可用，
    /// 一帧 16~50ms 属正常背压。定 10ms 会把每次正常呈现都报成故障 ——
    /// 这正是之前刷屏的来源。
    /// </para>
    /// </summary>
    private static readonly long AcquireWarnThresholdMs = 50;

    /// <summary>
    /// 是否已报过「首次取得交换链纹理」。
    /// <para>
    /// 这条日志是「渲染链路真的通了」的唯一直接证据：没有它，
    /// 「渲染 200fps + 日志全正常 + 屏幕上没有窗口」和「渲染没跑」长得一模一样。
    /// </para>
    /// </summary>
    private static bool firstAcquireReported;

    /// <summary>Draw 因通道未建立而被跳过的次数（只报第一次）。</summary>
    private static int drawSkippedCount;

    /// <summary>提交 / present 失败是否已告警（避免每帧刷屏）。</summary>
    private static bool reportedSubmitFailure;

    /// <summary>
    /// <c>SDL_AcquireGPUSwapchainTexture</c> 返回 false（真错误）是否已告警。
    /// <para>
    /// 与 <see cref="reportedSubmitFailure"/> 分开：两者是不同阶段的失败，
    /// 混在一起会漏掉其中一种。
    /// </para>
    /// </summary>
    private static bool reportedAcquireFailure;

    /// <summary>
    /// 清空「本帧已取得的交换链纹理」相关状态。
    /// <para>
    /// acquire 失败、纹理为空、提交之后都要走它 —— 三处逻辑一致，
    /// 复制三份很容易漏掉某个字段（漏了 <c>acquiredSwapTarget</c>
    /// 会让下一帧错误地复用上一次的纹理句柄）。
    /// </para>
    /// </summary>
    private void ResetSwapTarget()
    {
        targetColors = [];
        targetDepth = IntPtr.Zero;
        acquiredSwapTarget = null;
        acquiredSwapTexture = IntPtr.Zero;
        acquiredSwapDepth = IntPtr.Zero;
    }

    /// <summary>
    /// 最近一次 SetGraphicsResourceSet 登记的资源集。
    /// <para>
    /// 采样器绑定必须在渲染通道内进行，而调用方可能在通道开启前就绑定资源集，
    /// 因此把它缓存下来，等通道真正开启后再应用（见 ApplyPendingSamplers）。
    /// </para>
    /// </summary>
    private SDL3ResourceSet pendingSet;

    private uint pendingSlot;

    private static string LogicalSizeText(IntPtr window) =>
        SDL.GetWindowSize(window, out var w, out var h) ? $"{w}x{h}" : $"?({SDL.GetError()})";

    private static string PixelSizeText(IntPtr window) =>
        SDL.GetWindowSizeInPixels(window, out var w, out var h) ? $"{w}x{h}" : $"?({SDL.GetError()})";

    public string Name { get; internal set; } = "SDL3CommandList";

    internal SDL3CommandList(SDL3Device dev, string name)
    {
        device = dev;
        if (!string.IsNullOrEmpty(name))
            Name = name;
    }

    // ---------------------------------------------------------------- 录制状态

    public bool Working
    {
        get => recording;
        set
        {
            if (value == recording)
            {
                if (value)
                    throw new InvalidOperationException("Already recording.");
                return;
            }

            if (value)
                BeginRecording();
            else
                EndRecording();
        }
    }

    public IDisposable Record()
    {
        if (recording)
            throw new InvalidOperationException(
                "Already recording; nested Record is not supported."
            );
        Working = true;
        return new RecordScope(this);
    }

    private sealed class RecordScope(SDL3CommandList owner) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            if (owner.recording)
                owner.Working = false;
        }
    }

    private void BeginRecording()
    {
        cmd = SDL.AcquireGPUCommandBuffer(device.dev);
        if (cmd == IntPtr.Zero)
            throw new InvalidOperationException(
                $"SDL_AcquireGPUCommandBuffer failed: {SDL.GetError()}"
            );

        renderPass = IntPtr.Zero;
        pendingClears = [];
        pendingDepthClear = null;
        targetColors = [];
        targetDepth = IntPtr.Zero;
        activeTarget = null;
        acquiredSwapTarget = null;
        acquiredSwapTexture = IntPtr.Zero;
        acquiredSwapDepth = IntPtr.Zero;
        pendingSet = null;
        pendingSlot = 0;
        recording = true;
    }

    private void EndRecording()
    {
        EndPass();
        recording = false;
        // 不提交 —— 由 SubmitCommands 负责
    }

    private void EndPass()
    {
        if (renderPass != IntPtr.Zero)
        {
            SDL.EndGPURenderPass(renderPass);
            renderPass = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 惰性开启渲染通道。
    /// <para>
    /// SDL3 的清屏是 <c>BeginGPURenderPass</c> 的参数，不能在通道中途设置，
    /// 因此 <see cref="ClearColorTarget"/> 只是记录待应用的颜色，
    /// 由本方法在首次需要渲染时一并提交。
    /// </para>
    /// </summary>
    private void EnsurePass()
    {
        if (renderPass != IntPtr.Zero)
            return;

        // 没有有效目标（未调用 SetRenderTarget，或交换链纹理本帧不可用）：
        // 不建通道，后续所有绑定/绘制由各自的 renderPass 判空跳过。
        if (targetColors.Length == 0)
            return;

        var targets = new GPUColorTargetInfo[targetColors.Length];
        for (int i = 0; i < targetColors.Length; i++)
        {
            RgbaFloat? clear = i < pendingClears.Length ? pendingClears[i] : null;
            targets[i] = new GPUColorTargetInfo
            {
                Texture = targetColors[i],
                MipLevel = 0,
                LayerOrDepthPlane = 0,
                ClearColor = clear.HasValue ? SDL3Converter.ConvertColor(clear.Value) : default,
                LoadOp = clear.HasValue ? GPULoadOp.Clear : GPULoadOp.Load,
                StoreOp = GPUStoreOp.Store,
                ResolveTexture = IntPtr.Zero,
                ResolveMipLevel = 0,
                ResolveLayer = 0,
            };
        }

        if (targetDepth != IntPtr.Zero)
        {
            // LoadOp 必须是 Clear，且默认清 1.0（最远）：
            //   - 深度纹理是持久对象，用 Load 会沿用上一帧的深度值，
            //     新帧被旧深度挡住，表现为「某些面永远不出现且随视角换面」；
            //   - DontCare 等于把结果交给驱动，是随机的。
            // 调用方没调 ClearDepthTarget 时也按 1.0 清，这是抽象层的约定。
            var depthInfo = new GPUDepthStencilTargetInfo
            {
                Texture = targetDepth,
                MipLevel = 0,
                Layer = 0,
                ClearDepth = pendingDepthClear ?? 1f,
                LoadOp = GPULoadOp.Clear,
                StoreOp = GPUStoreOp.Store,
                ClearStencil = 0,
                // 目前只用带模板的深度格式，但模板测试一律关闭，
                // 因此 StencilLoadOp 用 DontCare 足够（不会有人读它）。
                StencilLoadOp = GPULoadOp.DontCare,
                StencilStoreOp = GPUStoreOp.DontCare,
                // SDL3-CS 把原生 bool 生成为 byte（与 GPUMultisampleState.EnableMask
                // 同一情况），0 = false。cycle 表示「纹理被绑定时是否孤儿化」，
                // 深度纹理是持久复用的，不需要。
                Cycle = 0,
            };

            renderPass = SDL.BeginGPURenderPass(cmd, targets, (uint)targets.Length, depthInfo);
        }
        else
        {
            renderPass = SDL.BeginGPURenderPass(cmd, targets, (uint)targets.Length, IntPtr.Zero);
        }

        pendingClears = [];
        pendingDepthClear = null;

        if (renderPass == IntPtr.Zero)
            return;

        // 不在这里设 viewport / scissor。
        //
        // SDL3 的渲染通道默认视口 = 整个 color target，默认 scissor = 全域，
        // 因此全屏绘制（UI 合成器的情形）无需手动设置。
        //
        // 需要局部视口 / 裁剪时调用 SetViewport / SetScissorRect —— 它们都
        // 要求通道已开启，所以内部各自先调 EnsurePass。
        //
        // 注意：通道重建（换目标）后 SDL 会把视口重置回默认值，
        // 调用方换目标后必须重新调用 SetViewport。
        //
        // 另外 SDL_SetGPUViewport / SDL_SetGPUScissor 内部会断言
        // "Render pass not in progress!"，一旦通道状态与 SDL 内部不一致，
        // 断言直接 abort（退出码 134），比不设更危险 —— 因此这些调用
        // 必须发生在 renderPass 确实非零之后。

        // 通道刚开启：把之前登记但还没能应用的采样器绑定补上。
        // 调用方在 SetRenderTarget 之前绑定资源集时，走的就是这条路径。
        ApplyPendingSamplers();
    }

    // ---------------------------------------------------------------- 状态绑定

    public void SetRenderTarget(IRenderTarget renderTarget)
    {
        if (!recording || cmd == IntPtr.Zero)
            throw new InvalidOperationException(
                "SetRenderTarget must be called after Working = true."
            );

        // 换目标必须先结束当前通道
        EndPass();

        switch (renderTarget)
        {
            case SDL3SwapchainTarget sc:
                SetSwapchainTarget(sc);
                break;

            case SDL3RenderTarget rt:
                rt.ThrowIfDisposed();
                targetColors = rt.ColorHandles;
                targetDepth = rt.DepthHandle;
                break;

            default:
                throw new ArgumentException(
                    $"Render target {renderTarget?.GetType().Name ?? "null"} "
                        + "is not an SDL3 render target.",
                    nameof(renderTarget)
                );
        }

        // 换目标（而不是重复设置同一个）时才丢弃已登记的清屏值：
        // 让 SetRenderTarget → ClearColorTarget → SetRenderTarget(同一目标)
        // 这种写法不至于把清屏值弄丢。
        if (!ReferenceEquals(activeTarget, renderTarget))
        {
            pendingClears = new RgbaFloat?[targetColors.Length];
            pendingDepthClear = null;
        }

        activeTarget = renderTarget;
    }

    /// <summary>
    /// 从交换链取得本帧的纹理句柄。
    /// <para>
    /// 同一个命令缓冲只能 acquire 一次，因此重复设置同一个交换链目标时
    /// 复用第一次的结果。否则第二次调用会拿到 0 或索取一个尚不可用的纹理。
    /// </para>
    /// </summary>
    private void SetSwapchainTarget(SDL3SwapchainTarget sc)
    {
        if (ReferenceEquals(acquiredSwapTarget, sc))
        {
            targetColors = [acquiredSwapTexture];
            targetDepth = acquiredSwapDepth;
            return;
        }

        // 落地待应用的 present mode。SDL 要求 SDL_SetGPUSwapchainParameters
        // 早于取交换链纹理，晚一步设就会被拒绝（表现是「设了 vsync 但没变化」）。
        sc.ApplyPendingPresentMode();

        // SDL3 的交换链纹理是在命令缓冲上「取」出来的，
        // 且只能由取它的那个命令缓冲引用。
        //
        // ⚠️ 用非阻塞的 Acquire 而不是 WaitAndAcquire：
        // Wait 版本会阻塞到有图可用，而 Wayland 下「有图」要等合成器 configure，
        // 那个事件只能靠同一线程的 SDL_PumpEvents 拿到 —— 如果渲染跑在主线程，
        // 阻塞等图 = 泵不了事件 = 永远等不到图，主线程死锁，窗口连映射都不会发生。
        //
        // <b>返回值的语义按 SDL 文档分两种，不能混为一谈</b>：
        //   - <c>false</c>：<b>出错</b>（用 SDL_GetError 取原因）；
        //   - <c>true</c> + 纹理为 0：<b>暂时没有可用图像</b>，丢本帧即可。
        // 早期实现把 false 也当成「这帧没图」，于是真正的错误（例如
        // 设备或窗口被释放）被静默吞掉，表现为「窗口开着但画面永久空白」。
        var acquireClock = System.Diagnostics.Stopwatch.StartNew();
        bool acquired = SDL.AcquireGPUSwapchainTexture(
            cmd,
            sc.Window,
            out var texture,
            out var width,
            out var height
        );
        // <b>阈值必须高于「正常背压」</b>：交换链有多张图像，渲染快于合成器时
        // acquire 天然会阻塞到下一张可用（一帧 30~50ms 都算正常）。
        // 原来定 10ms，等于把每一次正常呈现都报成故障。
        //
        // 真要看节奏请看 RendererModule 的慢帧告警（它测的是整帧）。
        // 这里只报「明显异常」的停顿，并用固定 foldKey 让连续刷屏能折叠。
        if (acquireClock.ElapsedMilliseconds >= AcquireWarnThresholdMs)
            LogPerfWarn(
                "sdl3.acquire.slow",
                () =>
                    $"[SDL3] AcquireGPUSwapchainTexture took {acquireClock.ElapsedMilliseconds}ms "
                    + $"(ok={acquired})"
            );

        if (!acquired)
        {
            // 真错误。和「暂时没图」不同，这里必须说出来 ——
            // 否则一旦持续失败就是「窗口开着、画面永远不动、日志一片安静」。
            ResetSwapTarget();

            if (!reportedAcquireFailure)
            {
                reportedAcquireFailure = true;
                Log.Error(
                    $"[SDL3] AcquireGPUSwapchainTexture failed: {SDL.GetError()}. "
                        + "Frames will stop being presented."
                );
            }
            return;
        }

        // 成功但纹理为 0：窗口最小化、尚未真正呈现、或合成器来不及消费等情况下正常发生。
        // 必须放弃本帧 —— 拿 0 去 BeginGPURenderPass 会在原生层直接段错误。
        if (texture == IntPtr.Zero)
        {
            ResetSwapTarget();
            emptyAcquireCount++;

            // 短促的空档是正常背压（渲染快于合成器），不报。
            // 只有持续拿不到才说明真出问题，且只在**进入**降级态时报一次 ——
            // 退出时再报一次，中间完全静默。
            if (!swapchainDegraded && emptyAcquireCount >= EmptyAcquireDegradeThreshold)
            {
                swapchainDegraded = true;
                LogPerfWarn(
                    "sdl3.acquire.empty",
                    () =>
                        $"[SDL3] no swapchain texture for {emptyAcquireCount} consecutive frames; "
                        + "presentation is stalled (compositor not consuming frames?). "
                        + $"driver={SDL.GetCurrentVideoDriver()} "
                        + $"windowFlags=0x{(ulong)SDL.GetWindowFlags(sc.Window):X} "
                        + $"logical={LogicalSizeText(sc.Window)} "
                        + $"pixel={PixelSizeText(sc.Window)}"
                );
            }
            return;
        }

        if (swapchainDegraded)
        {
            swapchainDegraded = false;
            Log.Debug(
                $"[SDL3] presentation recovered (was stalled for {emptyAcquireCount} frames).",
                foldKey: "sdl3.acquire.recovered"
            );
        }
        emptyAcquireCount = 0;

        acquiredSwapTarget = sc;
        acquiredSwapTexture = texture;
        sc.ApplyAcquiredSize(width, height);

        if (!firstAcquireReported)
        {
            firstAcquireReported = true;
            Log.Debug(
                $"[SDL3] first swapchain texture acquired: {width}x{height}"
                    + $" driver={SDL.GetCurrentVideoDriver()}"
            );
        }

        targetColors = [texture];
        // 深度纹理的尺寸必须与本次 acquire 到的颜色纹理完全一致，
        // 所以只有拿到真实尺寸之后才能确认 / 重建它。
        acquiredSwapDepth = sc.EnsureDepthTexture(width, height);
        targetDepth = acquiredSwapDepth;
    }

    public void ClearColorTarget(uint index, RgbaFloat color)
    {
        if (renderPass != IntPtr.Zero)
            // 通道已开启后 SDL3 无法再清屏。按正确顺序调用（先 Clear 再 SetPipeline）
            // 不会走到这里，因此静默忽略即可。
            return;

        if (index >= pendingClears.Length)
        {
            // 目标还没设（或附件数不够）：按需扩到目标附件数
            var resized = new RgbaFloat?[targetColors.Length];
            Array.Copy(pendingClears, resized, Math.Min(pendingClears.Length, resized.Length));
            pendingClears = resized;
        }
        if (index < pendingClears.Length)
            pendingClears[index] = color;
    }

    public void ClearDepthTarget(float depth = 1f)
    {
        if (renderPass != IntPtr.Zero)
            // 同 ClearColorTarget：SDL3 的清屏是通道启动参数。
            return;

        pendingDepthClear = depth;
    }

    public void SetPipeline(IPipeline pipeline)
    {
        if (pipeline is not SDL3Pipeline pl)
            throw new ArgumentException(
                $"Pipeline {pipeline?.GetType().Name ?? "null"} is not a SDL3Pipeline.",
                nameof(pipeline)
            );

        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        SDL.BindGPUGraphicsPipeline(renderPass, pl.HandleOrThrow());

        // viewport / scissor 保持 SDL3 默认值（= 整个 color target）。
        //
        // y 轴翻转已在顶点着色器编译期完成（见 SDL3ResourceFactory.InjectFlipY），
        // 不在这里处理。两种备选方案都实测不可行：
        //   - 负高度 viewport：SDL3 后端会规范化掉，负值不生效；
        //   - FRAMEWORK_FLIP_Y 宏：Veldrid.SPIRV 的宏注入未生效。
        //
        // 另注：SDL_SetGPUViewport / SetGPUScissor 的第一个参数是
        // **SDL_GPURenderPass***，不是 SDL_GPUCommandBuffer*，传错会 abort。
    }

    public void SetVertexBuffer(uint slot, IDeviceBuffer buffer)
    {
        if (buffer is not SDL3Buffer bf)
            throw new ArgumentException(
                $"Buffer {buffer?.GetType().Name ?? "null"} is not a SDL3Buffer.",
                nameof(buffer)
            );

        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        GPUBufferBinding[] bindings = [new GPUBufferBinding { Buffer = bf.HandleOrThrow(), Offset = 0 }];
        SDL.BindGPUVertexBuffers(renderPass, slot, bindings, 1);
    }

    public void SetIndexBuffer(IDeviceBuffer buffer, IndexFormat format, int offset = 0)
    {
        if (buffer is not SDL3Buffer bf)
            throw new ArgumentException(
                $"Index buffer {buffer?.GetType().Name ?? "null"} is not a SDL3Buffer.",
                nameof(buffer)
            );

        // SDL3 对漏声明 BufferUsage.Index 的缓冲不报错，
        // 表现为索引全读成 0 / 绘制结果空白。这类静默失败在这里先拦住。
        if ((bf.Usage & BufferUsage.Index) == 0)
            throw new ArgumentException(
                $"Buffer was created without BufferUsage.Index (actual: {bf.Usage}). "
                    + "Index buffers must declare it at creation time.",
                nameof(buffer)
            );

        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        // 注意与顶点缓冲的差异：
        //   SDL_BindGPUVertexBuffers 收 (pass, slot, 数组, 数量)
        //   SDL_BindGPUIndexBuffer   收 (pass, 单个绑定, 元素宽度)
        // 第二个参数在 C 侧是 const SDL_GPUBufferBinding*，绑定层生成为 in 参数
        // （同 SDL_SetGPUScissor 的 rect），因此直接传变量即可，无需 ref/in 关键字。
        var binding = new GPUBufferBinding { Buffer = bf.HandleOrThrow(), Offset = (uint)offset };
        SDL.BindGPUIndexBuffer(
            renderPass,
            binding,
            format == IndexFormat.UInt16
                ? GPUIndexElementSize.IndexElementSize16Bit
                : GPUIndexElementSize.IndexElementSize32Bit
        );
    }

    public void SetGraphicsResourceSet(uint slot, IResourceSet resourceSet)
    {
        if (resourceSet is not SDL3ResourceSet rs)
            throw new ArgumentException(
                $"Resource set {resourceSet?.GetType().Name ?? "null"} is not a SDL3ResourceSet.",
                nameof(resourceSet)
            );

        rs.ThrowIfDisposed();

        if (!recording || cmd == IntPtr.Zero)
            throw new InvalidOperationException(
                "SetGraphicsResourceSet must be called after Working = true."
            );

        // uniform 在 SDL3 里没有「绑定」这回事：
        // SDL_PushGPU{Vertex,Fragment}UniformData 在记录期就把数据拷贝进
        // 命令缓冲内部，之后所有绘制读的都是这份快照。
        //   → 改了 SDL3UniformBuffer 的内容而不重新 SetGraphicsResourceSet，
        //     本帧后续绘制仍然用旧数据。
        //
        // 它只需要命令缓冲有效，**不需要**渲染通道，也**不需要**交换链纹理。
        // 因此这里在一切之前先推：调用方把 SetGraphicsResourceSet 放在
        // SetRenderTarget / SetPipeline 之前或之后都能工作。
        // uniform 的推送位置 = 布局里的「组内编号」，与 shader 中声明的
        // binding 一一对应；不是 ResourceLayout 的 slot。
        //
        // 两个后端因此可以用同一份 shader：Veldrid 按 ResourceLayouts 下标分 set、
        // 每个 set 内 binding 从 0 起；SDL3 把同阶段的所有 uniform 放进一个 set，
        // 这里按组内编号推送。前提是同一阶段最多只有一个 set 带 uniform
        //（SDL3 的 uniform 没有 set 维度，多个 set 的 0 号会撞车）。
        for (int i = 0; i < rs.VertexUniforms.Length; i++)
            SDL.PushGPUVertexUniformData(
                cmd,
                (uint)rs.VertexUniformBindings[i],
                rs.VertexUniforms[i].Bytes,
                (uint)rs.VertexUniforms[i].SizeInBytes
            );

        for (int i = 0; i < rs.FragmentUniforms.Length; i++)
            SDL.PushGPUFragmentUniformData(
                cmd,
                (uint)rs.FragmentUniformBindings[i],
                rs.FragmentUniforms[i].Bytes,
                (uint)rs.FragmentUniforms[i].SizeInBytes
            );

        // 采样器绑定必须发生在渲染通道内（SDL_BindGPU*Samplers 的第一个参数是
        // render pass）。而调用方可能在通道开启之前就绑定资源集，
        // 所以这里只登记，等通道真正开启时再应用 —— 见 ApplyPendingSamplers。
        pendingSet = rs;
        pendingSlot = slot;

        // 若通道已经开着（调用方在 SetPipeline 之后绑定），立刻补上采样器；
        // 否则留到 EnsurePass 成功时由它调用 ApplyPendingSamplers。
        ApplyPendingSamplers();
    }

    /// <summary>
    /// 把最近一次 <see cref="SetGraphicsResourceSet"/> 登记的采样器绑定应用到
    /// 当前渲染通道。通道尚未开启时是空操作，等 <see cref="EnsurePass"/> 之后重试。
    /// </summary>
    private void ApplyPendingSamplers()
    {
        if (pendingSet is null || renderPass == IntPtr.Zero)
            return;

        var rs = pendingSet;
        var slot = pendingSlot;

        if (rs.VertexSamplers.Length > 0)
        {
            // 句柄现取：被绑定的纹理/采样器若已释放，这里抛托管异常而不是把旧句柄交给 SDL。
            var bindings = new GPUTextureSamplerBinding[rs.VertexSamplers.Length];
            for (int i = 0; i < bindings.Length; i++)
            {
                var (texture, sampler) = rs.VertexSamplers[i];
                bindings[i] = new GPUTextureSamplerBinding
                {
                    Texture = texture.HandleOrThrow(),
                    Sampler = sampler.HandleOrThrow(),
                };
            }
            SDL.BindGPUVertexSamplers(renderPass, slot, bindings, (uint)bindings.Length);
        }
        if (rs.FragmentSamplers.Length > 0)
        {
            var bindings = new GPUTextureSamplerBinding[rs.FragmentSamplers.Length];
            for (int i = 0; i < bindings.Length; i++)
            {
                var (texture, sampler) = rs.FragmentSamplers[i];
                bindings[i] = new GPUTextureSamplerBinding
                {
                    Texture = texture.HandleOrThrow(),
                    Sampler = sampler.HandleOrThrow(),
                };
            }
            SDL.BindGPUFragmentSamplers(renderPass, slot, bindings, (uint)bindings.Length);
        }
    }

    public void SetViewport(
        float x,
        float y,
        float width,
        float height,
        float minDepth = 0f,
        float maxDepth = 1f
    )
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(width),
                $"Viewport size must be positive, got {width}x{height}."
            );

        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        var viewport = new GPUViewport
        {
            X = x,
            Y = y,
            W = width,
            H = height,
            MinDepth = minDepth,
            MaxDepth = maxDepth,
        };

        // 第一个参数是 render pass，不是 command buffer ——
        // 传错会让 SDL 断言 "Render pass not in progress!" 并直接 abort
        // （SIGSEGV / 退出码 134），比不设更危险。同 SetGPUScissor。
        SDL.SetGPUViewport(renderPass, viewport);
    }

    public void SetScissorRect(uint index, uint x, uint y, uint width, uint height)
    {
        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        var rect = new Rect
        {
            X = (int)x,
            Y = (int)y,
            W = (int)width,
            H = (int)height,
        };
        // 第一个参数是 render pass，不是 command buffer —— 同 SetGPUViewport。
        SDL.SetGPUScissor(renderPass, rect);
    }

    public void Draw(uint vertexCount, uint instanceCount, uint vertexStart, uint instanceStart)
    {
        EnsurePass();
        if (renderPass == IntPtr.Zero)
        {
            if (drawSkippedCount++ == 0)
                Log.Warning(
                    "[SDL3] Draw skipped: render pass was not established."
                        + $"(targetColors={targetColors.Length}, "
                        + $"cmd={cmd.ToString("X")}, recording={recording})"
                );
            return;
        }

        SDL.DrawGPUPrimitives(renderPass, vertexCount, instanceCount, vertexStart, instanceStart);
    }

    public void DrawIndexed(
        uint indexCount,
        uint instanceCount,
        uint indexStart,
        int vertexOffset,
        uint instanceStart
    )
    {
        EnsurePass();
        if (renderPass == IntPtr.Zero)
            return;

        // 原生签名：SDL_DrawGPUIndexedPrimitives(pass, num_indices, num_instances,
        //                                      first_index, vertex_offset, first_instance)
        // 与抽象层参数顺序逐位相同，注意第 5 个是 Int32（可为负），不要转成 uint。
        SDL.DrawGPUIndexedPrimitives(
            renderPass,
            indexCount,
            instanceCount,
            indexStart,
            vertexOffset,
            instanceStart
        );
    }

    /// <summary>
    /// 同一类「性能类」告警的最小间隔。
    /// <para>
    /// 这类告警（acquire 慢 / submit 慢）在高帧率下会连着刷屏，而
    /// <see cref="Log"/> 的折叠只合并<b>连续相同</b>的条目 —— 一旦两种告警交替出现，
    /// 折叠就完全失效。所以在这里再做一层时间限流：同一 key 每 5 秒最多一条，
    /// 并附带这 5 秒内被压下去的次数。
    /// </para>
    /// </summary>
    public static TimeSpan PerfWarnInterval { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, (long LastMs, int Suppressed)> PerfWarnState = [];

    /// <summary>
    /// 按 <see cref="PerfWarnInterval"/> 限流地打一条性能告警。
    /// <para>被压下去的会在下一条里以 <c>(suppressed N)</c> 报出来，不丢信息。</para>
    /// </summary>
    /// <returns>本次是否真的输出了。</returns>
    private static bool LogPerfWarn(string key, Func<string> message)
    {
        long now = Environment.TickCount64;
        long interval = (long)PerfWarnInterval.TotalMilliseconds;

        if (!PerfWarnState.TryGetValue(key, out var state))
        {
            // 首次出现：立即输出，让问题能被马上看到。
            PerfWarnState[key] = (now, 0);
            Log.Warning(message(), foldKey: key);
            return true;
        }

        if (now - state.LastMs < interval)
        {
            // 间隔内：只累加，不输出。
            PerfWarnState[key] = (state.LastMs, state.Suppressed + 1);
            return false;
        }

        // 到点了：输出，并带上这期间被压下去的条数 —— 不丢信息。
        PerfWarnState[key] = (now, 0);
        Log.Warning(
            state.Suppressed > 0
                ? $"{message()} (suppressed {state.Suppressed} in {PerfWarnInterval.TotalSeconds:0}s)"
                : message(),
            foldKey: key
        );
        return true;
    }

    // ---------------------------------------------------------------- 提交

    internal void Submit() => SubmitCore(acquireFence: false);

    /// <summary>
    /// 提交并取得 fence。返回 <see cref="IntPtr.Zero"/> 表示提交失败或
    /// 无法取得 fence；命令缓冲无论如何都已交给 SDL，不能再次提交。
    /// </summary>
    internal IntPtr SubmitWithFence() => SubmitCore(acquireFence: true);

    private IntPtr SubmitCore(bool acquireFence)
    {
        IntPtr fence = IntPtr.Zero;

        // 注意：不能因为 recording == false 就提前返回。
        // using (cl.Record()) 结束时 Dispose 已把 recording 置回 false，
        // 而真正的提交发生在那之后 —— 用 recording 判空会把正常路径也吞掉。
        //
        // 唯一的判据是 cmd 是否有效：BeginRecording 赋值、Submit 之后置零。
        EndPass();
        recording = false;

        if (cmd != IntPtr.Zero)
        {
            // SDL_SubmitGPUCommandBuffer 同时完成「提交 + 呈现」。
            // 返回值必须检查：它失败时画面会原样停住（不再呈现新帧），
            // 而没有异常、没有断言，是最容易误判成「渲染没生效」的一种失败。
            var submitClock = System.Diagnostics.Stopwatch.StartNew();

            bool ok;
            if (acquireFence)
            {
                // SDL 的 fence 只能在提交时取得，没有独立的 CreateFence。
                fence = SDL.SubmitGPUCommandBufferAndAcquireFence(cmd);
                ok = fence != IntPtr.Zero;
            }
            else
            {
                ok = SDL.SubmitGPUCommandBuffer(cmd);
            }

            // 提交里包含呈现，慢下来通常说明交换链图像被耗尽、在等回收。
            // 阈值同样要高于正常背压，并给固定 foldKey 让连续刷屏能折叠。
            if (submitClock.ElapsedMilliseconds >= AcquireWarnThresholdMs)
                LogPerfWarn(
                    "sdl3.submit.slow",
                    () =>
                        $"[SDL3] {(acquireFence ? "SubmitGPUCommandBufferAndAcquireFence" : "SubmitGPUCommandBuffer")} "
                        + $"took {submitClock.ElapsedMilliseconds}ms (ok={ok})"
                );

            if (!ok && !reportedSubmitFailure)
            {
                reportedSubmitFailure = true;
                Log.Error(
                    $"[SDL3] {(acquireFence ? "SDL_SubmitGPUCommandBufferAndAcquireFence" : "SDL_SubmitGPUCommandBuffer")} failed: {SDL.GetError()}. "
                        + "Frames will stop being presented."
                );
            }
            cmd = IntPtr.Zero;
        }

        ResetSwapTarget();
        activeTarget = null;
        pendingClears = [];
        pendingSet = null;

        return fence;
    }

    public void Dispose()
    {
        // 命令缓冲在提交时已被 SDL 回收；这里只清状态。
        cmd = IntPtr.Zero;
        renderPass = IntPtr.Zero;
        recording = false;
        targetColors = [];
        targetDepth = IntPtr.Zero;
        activeTarget = null;
        acquiredSwapTarget = null;
        acquiredSwapTexture = IntPtr.Zero;
        acquiredSwapDepth = IntPtr.Zero;
        pendingClears = [];
    }
}
