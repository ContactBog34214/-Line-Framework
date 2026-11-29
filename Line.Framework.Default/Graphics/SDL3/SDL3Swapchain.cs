using Line.Framework.Graphics;
using SDL3;
using static SDL3.SDL;
// SDL3.SDL 里也有一个 PixelFormat（纹理格式的旧枚举），
// 与抽象层的同名类型冲突，必须显式指向抽象层那个。
using PixelFormat = Line.Framework.Graphics.PixelFormat;

namespace Line.Framework.Default.Graphics.SDL3;

/// <summary>
/// SDL3 交换链的包装。
/// <para>
/// SDL3 没有独立的交换链对象：交换链目标每帧通过
/// <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 从窗口上取得。
/// 因此本类只是「窗口 + 已取到的纹理」的持有者。
/// </para>
/// <para>
/// <see cref="Swap"/> 是空操作 —— 呈现发生在
/// <c>IGraphicsDevice.SubmitCommands</c> 之中（提交即呈现）。
/// </para>
/// </summary>
public sealed class SDL3Swapchain : ISwapchain
{
    private readonly SDL3Device device;
    private readonly IntPtr window;
    private readonly SDL3SwapchainTarget renderTarget;
    private readonly bool ownsClaim;

    /// <summary>请求的深度格式；null = 不带深度附件。</summary>
    private readonly PixelFormat? depthFormat;

    /// <summary>
    /// 交换链的深度纹理。
    /// <para>
    /// SDL 只提供颜色纹理，深度必须自己建。它的尺寸必须与
    /// acquire 到的交换链纹理<b>完全一致</b>，因此真实尺寸要等到
    /// <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 之后才知道 ——
    /// 见 <see cref="EnsureDepthTexture"/>。
    /// </para>
    /// </summary>
    private ITexture depthTexture;

    private uint depthWidth;
    private uint depthHeight;

    /// <summary>期望的垂直同步状态。</summary>
    private bool vsync;

    /// <summary>
    /// 期望的 present mode 与「已应用」的可能不同步：SDL 要求
    /// <c>SDL_SetGPUSwapchainParameters</c> 早于取交换链纹理，因此只能标脏，
    /// 由下一次 <see cref="ApplyPendingPresentMode"/> 落地。
    /// </summary>
    private bool presentModeDirty;

    public string Name { get; }

    internal SDL3Swapchain(
        SDL3Device device,
        IntPtr window,
        string name,
        bool ownsClaim,
        PixelFormat? depthFormat,
        bool syncToVerticalBlank
    )
    {
        this.device = device;
        this.window = window;
        this.ownsClaim = ownsClaim;
        this.depthFormat = depthFormat;
        this.vsync = syncToVerticalBlank;
        Name = name ?? "SDL3Swapchain";

        // SDL_GPU 不接受带 SDL_WINDOW_TRANSPARENT 的窗口。
        // 这里先自己检查一次，好处是能报出「实际 flags 值」和「哪个 enum 位对上了」，
        // 而 SDL 的错误文案只说「不支持透明窗口」，看不出是标志位问题还是绑定错位。
        var flags = SDL.GetWindowFlags(window);
        const ulong TransparentBit = 0x40000000UL; // SDL_WINDOW_TRANSPARENT

        if (((ulong)flags & TransparentBit) != 0)
            throw new ArgumentException(
                $"Window has SDL_WINDOW_TRANSPARENT set (actual flags = 0x{(ulong)flags:X}).\n"
                    + "The SDL GPU API does not support transparent windows; do not pass "
                    + "WindowFlags.Transparent / Vulkan / Metal to CreateWindow.\n"
                    + $"Enum check: Vulkan = 0x{(ulong)WindowFlags.Vulkan:X}, "
                    + $"Metal = 0x{(ulong)WindowFlags.Metal:X}, "
                    + $"Transparent = 0x{(ulong)WindowFlags.Transparent:X} "
                    + "(native SDL3 values are 0x10000000 / 0x20000000 / 0x40000000)",
                nameof(window)
            );

        // 显示到窗口前必须先认领
        //
        // <b>Wayland 下这条调用会等窗口完成 configure</b>：SDL 需要知道
        // surface 的真实像素尺寸才能协商交换链格式。configure 事件只能由
        // <c>SDL_PumpEvents</c> 取到，所以这里先自己泵几次 —— 否则如果
        // 事件泵恰好落在别的线程、或还没轮到它，claim 会永久等下去
        //（实测表现为启动卡死 30 秒后超时）。
        //
        // 泵完仍拿不到尺寸时不硬等：直接交给 claim，让 SDL 自己报错，
        // 比在这里无限阻塞好查。
        var driver = SDL.GetCurrentVideoDriver() ?? string.Empty;
        if (string.Equals(driver, "wayland", StringComparison.OrdinalIgnoreCase))
            PumpUntilWindowSized(window, TimeSpan.FromSeconds(2));

        Log.Debug(
            $"[SDL3] ClaimWindowForGPUDevice on thread {Environment.CurrentManagedThreadId}"
                + $" (device created on thread {device.ThreadId}, driver={driver})"
        );

        var claimClock = System.Diagnostics.Stopwatch.StartNew();
        if (!SDL.ClaimWindowForGPUDevice(device.dev, window))
            throw new InvalidOperationException(
                $"SDL_ClaimWindowForGPUDevice failed: {SDL.GetError()} "
                    + $"(window flags = 0x{(ulong)SDL.GetWindowFlags(window):X})"
            );

        if (claimClock.ElapsedMilliseconds > 100)
            Log.Debug($"[SDL3] claim took {claimClock.ElapsedMilliseconds}ms");

        // present mode 按偏好挑（此前固定 Immediate → Mailbox → VSync，
        // 忽略了 SwapchainCreateInfo.SyncToVerticalBlank —— 那是个死字段）。
        ApplyPresentMode(device.dev, window);

        // 交换链格式由窗口决定，创建立即可以查询 —— 这就是管线的 Outputs 该用的格式。
        var swapFormat = SDL.GetGPUSwapchainTextureFormat(device.dev, window);
        var outputFormat = new OutputFormatDescription
        {
            ColorAttachments =
            [
                new OutputAttachmentDescription
                {
                    Format = SDL3Converter.ConvertPixelFormat(swapFormat),
                },
            ],
            // 深度格式在这里就确定下来，而不是等纹理建好才填：
            // 管线创建只读这个值（DepthStencilFormat 由它决定），
            // 而管线通常在 acquire 之前就建好了。
            DepthAttachment = depthFormat.HasValue
                ? new OutputAttachmentDescription { Format = depthFormat.Value }
                : null,
            SampleCount = SampleCount.Count1,
        };

        renderTarget = new SDL3SwapchainTarget(this, window, name) { OutputFormat = outputFormat };

        // 与「[SDL3] 管线已创建」那条对照：两边的 color0 必须一致，
        // 不一致时 Vulkan 会静默丢弃全部绘制。
        Log.Debug(
            $"[SDL3] swapchain created: sdlFormat={swapFormat}, "
                + $"absFormat={outputFormat.ColorAttachments[0].Format}, "
                + $"depth={outputFormat.DepthAttachment?.Format.ToString() ?? "<none>"}"
        );
    }

    /// <summary>当前深度纹理；由 <see cref="EnsureDepthTexture"/> 维护。</summary>
    internal ITexture CurrentDepthTexture => depthTexture;

    public IRenderTarget RenderTarget => renderTarget;

    /// <summary>
    /// 垂直同步。SDL3 是窗口级开关，通过 present mode 实现。
    /// <para>
    /// 设值只标脏 —— SDL 要求 <c>SDL_SetGPUSwapchainParameters</c> 早于
    /// acquire 交换链纹理，真正的切换发生在下一次取纹理之前
    /// （见 <see cref="ApplyPendingPresentMode"/>）。
    /// </para>
    /// </summary>
    public bool SyncToVerticalBlank
    {
        get => vsync;
        set
        {
            if (vsync == value)
                return;

            vsync = value;
            presentModeDirty = true;
        }
    }

    /// <summary>
    /// 反复泵事件直到窗口报告出有效像素尺寸，或超时。
    /// <para>
    /// <b>只用于 Wayland</b>：X11 创建窗口后尺寸立刻可用，不需要这一套。
    /// Wayland 的 surface 在收到 <c>configure</c> 之前没有尺寸 ——
    /// 而 configure 只能通过泵事件拿到。
    /// </para>
    /// <para>
    /// 泵事件在这里是安全的：SDL 的事件队列是进程级且内部有锁，
    /// 与事件泵线程并发调用只会串行化，不会破坏状态。
    /// </para>
    /// </summary>
    private static void PumpUntilWindowSized(IntPtr window, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.Elapsed < timeout)
        {
            SDL.PumpEvents();

            // 尺寸拿到就可以停了。
            if (SDL.GetWindowSizeInPixels(window, out int w, out int h) && w > 0 && h > 0)
                return;

            Thread.Sleep(1);
        }

        Log.Warning(
            "[SDL3] window has no pixel size after pumping events for "
                + $"{timeout.TotalMilliseconds:0}ms; claiming anyway "
                + "(SDL will report the real error if it cannot)."
        );
    }

    /// <summary>
    /// 按 vsync 偏好挑一个当前窗口<b>真实支持</b>的 present mode。
    /// <para>
    /// 部分合成器不支持 Mailbox / Immediate，此时
    /// <c>SDL_WindowSupportsGPUPresentMode</c> 会明确返回 false，
    /// 所以这里逐个降级而不是硬设。
    /// </para>
    /// </summary>
    private static GPUPresentMode ChoosePresentMode(
        SDL3Device device,
        IntPtr window,
        bool useVSync
    )
    {
        ReadOnlySpan<GPUPresentMode> preference = useVSync
            ? [GPUPresentMode.VSync, GPUPresentMode.Mailbox, GPUPresentMode.Immediate]
            : [GPUPresentMode.Immediate, GPUPresentMode.Mailbox, GPUPresentMode.VSync];

        foreach (var mode in preference)
            if (WindowSupportsGPUPresentMode(device.dev, window, mode))
                return mode;

        Log.Warning("[SDL3] no supported GPU present mode detected; falling back to VSync.");
        return GPUPresentMode.VSync;
    }

    private void ApplyPresentMode(IntPtr deviceHandle, IntPtr windowHandle)
    {
        var mode = ChoosePresentMode(device, windowHandle, vsync);

        if (
            !SetGPUSwapchainParameters(
                deviceHandle,
                windowHandle,
                GPUSwapchainComposition.SDR,
                mode
            )
        )
            // 不抛：合成器不支持某个 mode 是环境限制，保留旧 mode 继续跑。
            Log.Warning(
                $"[SDL3] SDL_SetGPUSwapchainParameters({mode}) failed: {SDL.GetError()}. "
                    + "Keeping the previous present mode."
            );

        presentModeDirty = false;
    }

    /// <summary>
    /// 落地待应用的 present mode。
    /// <para>
    /// <b>必须在 acquire 交换链纹理之前调用</b> —— 否则 SDL 会拒绝本次设置，
    /// 表现为「设了 vsync 但毫无变化」。
    /// </para>
    /// </summary>
    internal void ApplyPendingPresentMode()
    {
        if (!presentModeDirty)
            return;

        ApplyPresentMode(device.dev, window);
    }

    /// <summary>
    /// 确保深度纹理存在且尺寸与本次 acquire 到的交换链纹理一致，返回其句柄。
    /// <para>
    /// <b>必须在每次 acquire 之后调用</b>：交换链纹理的真实尺寸只有 acquire
    /// 才知道（窗口缩放与 present 时序可能错开），而渲染通道要求深度附件
    /// 与颜色附件尺寸完全相同，否则 Vulkan 会截断或报验证错误。
    /// </para>
    /// <para>
    /// 没有请求深度时返回 <see cref="IntPtr.Zero"/>。
    /// </para>
    /// </summary>
    internal IntPtr EnsureDepthTexture(uint width, uint height)
    {
        if (depthFormat is not { } format)
            return IntPtr.Zero;

        if (width == 0 || height == 0)
            return IntPtr.Zero;

        if (depthTexture is not null && depthWidth == width && depthHeight == height)
            return ((SDL3Texture)depthTexture).handle;

        // 尺寸变了（首次创建 / 窗口缩放）→ 重建。
        // SDL_ReleaseGPUTexture 是延迟释放的：GPU 仍在引用时 SDL 会在
        // 合适时机真正回收，因此这里不需要先 WaitForIdle。
        depthTexture?.Dispose();
        depthTexture = null;

        depthTexture = device.ResourceFactory.CreateTexture(
            new TextureCreateInfo
            {
                Width = width,
                Height = height,
                Format = format,
                Usage = TextureUsage.DepthStencilTarget,
                MipLevels = 1,
                ArrayLayers = 1,
                SampleCount = SampleCount.Count1,
            }
        );

        depthWidth = width;
        depthHeight = height;
        return ((SDL3Texture)depthTexture).handle;
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(width),
                $"Swapchain size must be positive, got {width}x{height}."
            );

        // SDL3 的交换链尺寸随窗口自动变化，
        // 这里只需让缓存的尺寸失效，下一次 SetRenderTarget 会重新取值。
        renderTarget.Invalidate();
    }

    /// <summary>
    /// 空操作：SDL3 在提交命令缓冲时自动呈现。
    /// </summary>
    public void Swap()
    {
        // 有意为空。
    }

    public void Dispose()
    {
        // 深度纹理是我们自己建的，必须释放 —— 否则反复开关窗口会持续泄漏。
        // 交换链的颜色纹理由 SDL 管理，不能碰。
        depthTexture?.Dispose();
        depthTexture = null;
        depthWidth = 0;
        depthHeight = 0;

        // <b>必须显式归还认领</b>。
        //
        // SDL 要求：设备不再向某个窗口呈现之后，先
        // <c>SDL_ReleaseWindowFromGPUDevice</c>，之后才能 <c>SDL_DestroyWindow</c>。
        // 漏掉这一步的后果是窗口销毁时设备仍持有它的内部引用 ——
        // 要么立刻崩（139），要么在之后再触发一次 GPU 调用时崩。
        //
        // 以前这里留了一句「交给 SDL 清理」，那是不成立的：
        // SDL 只会在 <c>SDL_DestroyGPUDevice</c> 时清理设备侧的引用，
        // 而窗口通常先于设备被销毁。
        if (ownsClaim && window != IntPtr.Zero && device?.dev != IntPtr.Zero)
        {
            try
            {
                SDL.ReleaseWindowFromGPUDevice(device.dev, window);
            }
            catch (Exception ex)
            {
                // 拆除路径：记一笔即可，不能让后续释放停下来。
                Log.Error($"[SDL3] SDL_ReleaseWindowFromGPUDevice failed: {ex.Message}");
            }
        }
    }
}

/// <summary>
/// SDL3 的交换链渲染目标。
/// <para>
/// 与 <see cref="SDL3RenderTarget"/> 的区别：这里的纹理不是本对象创建的，
/// 而是每帧通过 <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 从窗口取得，
/// 只能由取得它的那个命令缓冲引用，且只在本帧有效。
/// </para>
/// <para>
/// 因此 <see cref="ColorTextures"/> 返回空列表：交换链纹理不可采样
/// （Vulkan 的 present layout 不支持，SDL3 也只是每帧一个临时句柄）。
/// </para>
/// </summary>
public sealed class SDL3SwapchainTarget : IRenderTarget
{
    /// <summary>
    /// 持有它的交换链。
    /// <para>
    /// 深度纹理由交换链创建与管理（它的生命周期跨越「交换链重建尺寸」），
    /// 目标只是借用。循环引用是安全的：两者同生共死。
    /// </para>
    /// </summary>
    private readonly SDL3Swapchain owner;

    internal IntPtr Window { get; }

    /// <summary>
    /// 目标尺寸（像素）。
    /// <para>
    /// <b>初值来自窗口本身，不是 0</b>。这件事是硬要求：渲染器在 acquire
    /// 之前就要读 <see cref="Width"/>/<see cref="Height"/>（NDC 换算、尺寸门禁），
    /// 而真实尺寸只有 acquire 之后才知道 —— 如果这里从 0 起步，尺寸门禁会先一步
    /// return，<c>SetRenderTarget</c> 永远不被调用，acquire 也就永远不发生，
    /// 于是一帧都提交不出去：Wayland 下窗口拿不到 buffer 不会上屏，
    /// 表现为「窗口根本不存在」。
    /// </para>
    /// <para>
    /// acquire 成功后由 <see cref="ApplyAcquiredSize"/> 用权威值覆盖，
    /// 因此这个初值只影响「首帧 / 缩放后的一帧」，不会让尺寸长期偏差。
    /// </para>
    /// </summary>
    private uint width;
    private uint height;

    public string Name { get; }

    /// <summary>见字段说明：为 0 时现取窗口尺寸，而不是把帧丢掉。</summary>
    public uint Width
    {
        get
        {
            if (width == 0)
                ApplyWindowSize();
            return width;
        }
    }

    /// <inheritdoc cref="Width"/>
    public uint Height
    {
        get
        {
            if (height == 0)
                ApplyWindowSize();
            return height;
        }
    }

    public OutputFormatDescription OutputFormat { get; internal set; }

    public IReadOnlyList<ITexture> ColorTextures => [];

    /// <summary>
    /// 深度纹理；没有请求深度时为 null。
    /// <para>
    /// 由交换链拥有，<b>不要 Dispose</b>。尺寸在每次 acquire 后可能与
    /// <see cref="Width"/>/<see cref="Height"/> 同步变化。
    /// </para>
    /// </summary>
    public ITexture DepthTexture => owner.CurrentDepthTexture;

    internal SDL3SwapchainTarget(SDL3Swapchain owner, IntPtr window, string name)
    {
        this.owner = owner;
        Window = window;
        Name = name ?? "SDL3SwapchainTarget";

        // 首帧就有尺寸，acquire 之前也能画。
        ApplyWindowSize();
    }

    /// <summary>
    /// 尺寸缓存失效：换回窗口当前尺寸，而不是留在 0。
    /// <para>
    /// 留在 0 会让「窗口刚被缩放」变成「这一帧不画」，
    /// 而尺寸略偏最多只影响一帧的画面比例 —— 后者是可接受的最坏情况。
    /// </para>
    /// </summary>
    internal void Invalidate()
    {
        width = 0;
        height = 0;
        ApplyWindowSize();
    }

    /// <summary>
    /// 从窗口取当前尺寸作为后备值（像素优先，退化为逻辑尺寸）。
    /// <para>
    /// HiDPI 下两者不等：逻辑尺寸会让内容比例偏一帧，但像素尺寸完全取不到时
    /// 这是唯一可用的值。这种退化只在首帧 / 缩放后一帧生效，
    /// acquire 成功总会被权威尺寸覆盖。
    /// </para>
    /// </summary>
    private void ApplyWindowSize()
    {
        if (Window == IntPtr.Zero)
            return;

        if (SDL.GetWindowSizeInPixels(Window, out int pw, out int ph) && pw > 0 && ph > 0)
        {
            width = (uint)pw;
            height = (uint)ph;
            return;
        }

        if (SDL.GetWindowSize(Window, out int lw, out int lh) && lw > 0 && lh > 0)
        {
            width = (uint)lw;
            height = (uint)lh;
        }
    }

    internal void ApplyAcquiredSize(uint w, uint h)
    {
        width = w;
        height = h;
    }

    /// <summary>见 <see cref="SDL3Swapchain.EnsureDepthTexture"/>。</summary>
    internal IntPtr EnsureDepthTexture(uint w, uint h) => owner.EnsureDepthTexture(w, h);

    /// <summary>见 <see cref="SDL3Swapchain.ApplyPendingPresentMode"/>。</summary>
    internal void ApplyPendingPresentMode() => owner.ApplyPendingPresentMode();

    public void Dispose()
    {
        // 交换链纹理由 SDL 管理、深度纹理由交换链管理，这里都不能释放。
    }
}
