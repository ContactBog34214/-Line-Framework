using Line.Framework.Graphics;
using SDL3;
using static SDL3.SDL;

namespace Line.Framework.Default.Graphics.SDL3;

/// <summary>
/// SDL3 GPU 后端设备。
/// <para>
/// <b>与 Veldrid 的关键差异</b>：SDL3 的「命令缓冲」同时承担三件事 ——
/// 录制、提交、呈现。没有独立的 swapchain 对象，交换链目标由
/// <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 每帧从窗口上取。
/// </para>
/// </summary>
public sealed class SDL3Device : IGraphicsDevice, IGraphicsDeviceLifetime, IGraphicsDeviceFences
{
    /// <inheritdoc/>
    /// <remarks>
    /// 在 <see cref="Dispose"/> 的最开始触发 —— 必须早于
    /// <c>SDL_DestroyGPUDevice</c>，否则订阅者会对着已销毁的设备释放资源。
    /// </remarks>
    public event Action<IGraphicsDevice> Disposing;

    internal IntPtr dev;
    private readonly SDL3ResourceFactory factory;
    private readonly bool ownsVideoSubsystem;
    private bool disposed;

    public string Name { get; }

    /// <summary>
    /// 创建本设备的那条线程。所有 GPU 调用都必须发生在它上面。
    /// </summary>
    public int ThreadId { get; }

    /// <summary>
    /// <see cref="ApplyDefaultVideoDriverHint"/> 是否已经设过。
    /// <para>
    /// 设备可能在窗口之前构造（离屏场景），那时窗口还没机会设 hint ——
    /// 由这里兜住。用静态标志避免反复覆盖用户显式设置的 hint。
    /// </para>
    /// </summary>
    private static bool defaultVideoDriverHintApplied;

    /// <summary>
    /// Linux 上默认优先 Wayland。
    /// <para>
    /// <b>为什么</b>：X11 / XWayland 下输入法（fcitx5 走
    /// <c>zwp_text_input</c> 协议）不可用，相对鼠标模式也常抓不住光标。
    /// </para>
    /// <para>
    /// 只在<b>确实跑在 Wayland 会话里</b>时设置（<c>WAYLAND_DISPLAY</c> 有值），
    /// 否则指定不可用的驱动会让 <c>SDL_Init</c> 直接失败。
    /// 顺序写 <c>"wayland,x11"</c>，Wayland 不可用时自动回退。
    /// </para>
    /// </summary>
    private static void ApplyDefaultVideoDriverHint()
    {
        if (defaultVideoDriverHintApplied || !OperatingSystem.IsLinux())
            return;

        defaultVideoDriverHintApplied = true;

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            return;

        SDL.SetHint(SDL.Hints.VideoDriver, "wayland,x11");
    }

    /// <summary>
    /// SDL3 的 GPU 驱动标识符，与 <see cref="GraphicBackend"/> 一一对应。
    /// <para>
    /// 这些名字是 SDL3 内部的低 ASCII 标识符（见 SDL_GetGPUDriver），
    /// 注意 Direct3D 对应的字符串是 <c>direct3d12</c>，不是 d3d12。
    /// </para>
    /// </summary>
    private static string ToDriverName(GraphicBackend backend) =>
        backend switch
        {
            GraphicBackend.Vulkan => "vulkan",
            GraphicBackend.Metal => "metal",
            GraphicBackend.Direct3D => "direct3d12",
            _ => null,
        };

    /// <summary>
    /// 每个驱动实际能接受的着色器格式。
    /// <para>
    /// 必须与 <see cref="ToDriverName"/> 的结果匹配：
    /// 强制 direct3d12 却只声明 SPIRV，SDL_CreateGPUDevice 会返回 NULL。
    /// </para>
    /// </summary>
    private static GPUShaderFormat ToShaderFormats(GraphicBackend backend) =>
        backend switch
        {
            GraphicBackend.Vulkan => GPUShaderFormat.SPIRV,
            GraphicBackend.Metal => GPUShaderFormat.MSL | GPUShaderFormat.MetalLib,
            GraphicBackend.Direct3D => GPUShaderFormat.DXBC | GPUShaderFormat.DXIL,
            _ => GPUShaderFormat.SPIRV,
        };

    /// <summary>
    /// 创建设备，并<b>自动初始化 SDL 视频子系统</b>。
    /// </summary>
    /// <param name="backend">
    /// 指定真正使用的图形 API：通过 <c>SDL_CreateGPUDevice</c> 的
    /// <c>name</c> 参数强制驱动，而不是让 SDL 自行挑选。
    /// </param>
    /// <param name="videoDriver">
    /// 强制使用的视频驱动（如 <c>"x11"</c> / <c>"wayland"</c>）。
    /// 必须在 SDL 初始化前设置，因此由本构造器负责；
    /// 传 <c>null</c> 则让 SDL 自行选择。
    /// </param>
    public SDL3Device(GraphicBackend backend, string videoDriver = null)
        : this(backend, videoDriver, debug: false) { }

    /// <summary>
    /// 创建设备，并<b>同时创建第一个交换链</b>。
    /// <para>
    /// SDL3 并不要求这么做（可以先建设备、再建交换链），但为了与
    /// <c>VeldridDevice(GraphicBackend, SwapchainCreateInfo, out ISwapchain)</c>
    /// 形状一致 —— App 侧的初始化代码才能不按后端分支。
    /// </para>
    /// <para>
    /// <see cref="SwapchainCreateInfo.Target"/> 必须能提供 <c>SDL_Window*</c>
    /// （即窗口实现 <see cref="ISdlWindowSource"/>），否则
    /// <see cref="ISwapchain"/> 创建时抛 <see cref="NotSupportedException"/>，
    /// 且本构造器会先把已建好的设备释放掉再抛 ——
    /// 构造器里失败必须「要么完整可用，要么抛」，半初始化的设备比直接失败更难查。
    /// </para>
    /// </summary>
    public SDL3Device(
        GraphicBackend backend,
        SwapchainCreateInfo swapchainCreateInfo,
        out ISwapchain swapchain
    )
        : this(backend, videoDriver: null, debug: false)
    {
        swapchain = null;

        try
        {
            swapchain = ResourceFactory.CreateSwapchain(swapchainCreateInfo);
        }
        catch
        {
            // 构造器里失败必须「要么完整可用，要么抛」：半初始化的设备更难查。
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// 实际建设备的构造器。
    /// </summary>
    public SDL3Device(GraphicBackend backend, string videoDriver, bool debug)
    {
        if (
            backend
            is not (GraphicBackend.Vulkan or GraphicBackend.Direct3D or GraphicBackend.Metal)
        )
            throw new NotSupportedException(
                $"The SDL3 GPU backend does not support {backend}. "
                    + "Use Vulkan / Direct3D / Metal."
            );

        // 视频驱动 hint 必须在 SDL_Init 之前设置，否则无效。
        if (!string.IsNullOrEmpty(videoDriver))
            SDL.SetHint(SDL.Hints.VideoDriver, videoDriver);
        else
            ApplyDefaultVideoDriverHint();

        // SDL_Init 是引用计数的：只有确实未初始化时才由本对象负责 Quit。
        // 注意 SDL_WasInit 返回的是「已初始化子系统的掩码」，不是 bool。
        ownsVideoSubsystem = (SDL.WasInit(SDL.InitFlags.Video) & SDL.InitFlags.Video) == 0;
        if (ownsVideoSubsystem && !SDL.Init(SDL.InitFlags.Video))
            throw new InvalidOperationException($"SDL_Init(Video) failed: {SDL.GetError()}");

        string driverName = ToDriverName(backend);
        GPUShaderFormat formats = ToShaderFormats(backend);

        // 先探测，否则失败时只能拿到一句含糊的 "No supported shader formats"。
        // 注意：name 为 null 时 SDL 会按默认顺序挑一个能工作的后端。
        if (driverName != null && !SDL.GPUSupportsShaderFormats(formats, driverName))
        {
            // 已经 SDL_Init 过了，抛之前归还引用，否则下次 WasInit 永远为真。
            if (ownsVideoSubsystem)
            {
                SDL.Quit();
                ownsVideoSubsystem = false;
            }

            throw new InvalidOperationException(
                $"GPU driver '{driverName}' cannot accept shader formats {formats}. "
                    + $"Available drivers: {DescribeDrivers()}"
            );
        }

        dev = SDL.CreateGPUDevice(formats, debug, driverName);
        if (dev == IntPtr.Zero)
        {
            if (ownsVideoSubsystem)
            {
                SDL.Quit();
                ownsVideoSubsystem = false;
            }

            throw new InvalidOperationException(
                $"SDL_CreateGPUDevice(formats={formats}, driver={driverName ?? "<auto>"}) "
                    + $"failed: {SDL.GetError()}"
            );
        }

        Name = SDL.GetGPUDeviceDriver(dev) ?? "SDL3 GPU";

        // 记下设备所属线程：之后所有 GPU 调用都必须在它上面。
        // 换线程时 SDL 不会报错，而是静默写坏堆（退出码 134）。
        ThreadId = Environment.CurrentManagedThreadId;

        // 指定了驱动却没拿到它，说明回退了——必须让调用方知道。
        // 注意：抛出前要回收已创建的设备，否则泄漏一个 GPU 设备 + 一次 SDL_Init 引用。
        if (
            driverName != null
            && !string.Equals(Name, driverName, StringComparison.OrdinalIgnoreCase)
        )
        {
            SDL.DestroyGPUDevice(dev);
            dev = IntPtr.Zero;
            if (ownsVideoSubsystem)
            {
                SDL.Quit();
                ownsVideoSubsystem = false;
            }

            throw new InvalidOperationException(
                $"Requested GPU driver '{driverName}' but SDL fell back to '{Name}'. "
                    + $"Available drivers: {DescribeDrivers()}"
            );
        }

        factory = new SDL3ResourceFactory(this);
        Capabilities = new SDL3Capabilities(this);

        if (driverName != null)
            Log.Info($"SDL3 GPU device created: requested={driverName}, actual={Name}");
    }

    /// <summary>
    /// 包装一个已存在的 SDL GPU 设备。
    /// <b>不接管设备所有权</b>，也不负责 SDL 子系统的初始化/关闭。
    /// </summary>
    internal SDL3Device(IntPtr existing)
    {
        if (existing == IntPtr.Zero)
            throw new ArgumentNullException(nameof(existing));

        dev = existing;
        ownsVideoSubsystem = false;
        Name = SDL.GetGPUDeviceDriver(dev) ?? "SDL3 GPU";

        // 包装外部设备：假定调用方在正确的线程上构造本对象。
        ThreadId = Environment.CurrentManagedThreadId;

        factory = new SDL3ResourceFactory(this);
        Capabilities = new SDL3Capabilities(this);
    }

    public IResourceFactory ResourceFactory => factory;

    /// <summary>
    /// 能力查询。像素格式 / 采样数走 SDL 的真实探测函数；
    /// 颜色附件数上限是写死的 1（见 <see cref="SDL3Capabilities"/>）。
    /// </summary>
    public IGraphicsCapabilities Capabilities { get; }

    /// <summary>
    /// 列出当前构建里 SDL 认识的所有 GPU 驱动，按默认尝试顺序。
    /// 只用于把失败信息说清楚，不参与后端选择。
    /// </summary>
    private static string DescribeDrivers()
    {
        int count = SDL.GetNumGPUDrivers();
        if (count <= 0)
            return "<none>";

        var names = new string[count];
        for (int i = 0; i < count; i++)
            names[i] = SDL.GetGPUDriver(i) ?? "?";

        return string.Join(", ", names);
    }

    /// <summary>
    /// 阻塞直到 GPU 完成所有已提交的工作。
    /// <para>
    /// 直接用 <c>SDL_WaitForGPUIdle</c>（SDL 3.2.0 起提供）—— 它的语义就是
    /// 「等 GPU 完全空闲」，正是这里需要的，不需要自己拿命令缓冲去模拟。
    /// </para>
    /// <para>
    /// <b>不要用裸的 <c>SDL_SubmitGPUCommandBuffer</c> 充当等待</b>：
    /// 「提交」只保证命令<b>开始</b>执行，它在 GPU 真正跑完之前就返回。
    /// 那样 WaitForIdle 名不副实 —— 所有「先 WaitForIdle 再释放纹理 /
    /// 改交换链」的路径都没有完成保证（SDL 不做自动同步，
    /// 释放仍被引用的资源是未定义行为）。
    /// </para>
    /// </summary>
    public void WaitForIdle()
    {
        if (dev == IntPtr.Zero)
            return;

        if (!SDL.WaitForGPUIdle(dev))
            Log.Warning($"[SDL3] WaitForIdle: SDL_WaitForGPUIdle failed: {SDL.GetError()}");
    }

    public void SubmitCommands(ICommandList commandList)
    {
        if (commandList is not SDL3CommandList cl)
            throw new ArgumentException(
                $"Command list {commandList?.GetType().Name ?? "null"} is not a SDL3CommandList.",
                nameof(commandList)
            );

        cl.Submit();
    }

    /// <summary>
    /// 提交并取得 fence。
    /// <para>
    /// SDL 只能「提交时顺便取得 fence」，因此这里不是“先建 fence 再提交”。
    /// 提交失败时返回 <c>null</c> —— 但命令缓冲已经交给 SDL，不能重试。
    /// </para>
    /// </summary>
    public IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList)
    {
        if (commandList is not SDL3CommandList cl)
            throw new ArgumentException(
                $"Command list {commandList?.GetType().Name ?? "null"} is not a SDL3CommandList.",
                nameof(commandList)
            );

        IntPtr handle = cl.SubmitWithFence();
        return handle == IntPtr.Zero ? null : new SDL3Fence(this, handle);
    }

    /// <summary>SDL GPU fence 的抽象层包装。</summary>
    private sealed class SDL3Fence(SDL3Device device, IntPtr handle) : IGraphicsFence
    {
        private IntPtr inner = handle;

        public bool IsSignaled =>
            inner == IntPtr.Zero || SDL.QueryGPUFence(device.dev, inner);

        public void Wait()
        {
            var fence = inner;
            if (fence == IntPtr.Zero)
                return;

            if (!SDL.WaitForGPUFences(device.dev, true, [fence], 1))
                Log.Warning($"[SDL3] WaitForGPUFences failed: {SDL.GetError()}");
        }

        public void Dispose()
        {
            var fence = inner;
            inner = IntPtr.Zero;
            if (fence != IntPtr.Zero)
                SDL.ReleaseGPUFence(device.dev, fence);
        }
    }

    /// <summary>
    /// 立即释放即可。
    /// <para>
    /// SDL 的 <c>SDL_ReleaseGPUTexture</c> / <c>SDL_ReleaseGPUBuffer</c> /
    /// <c>SDL_ReleaseGPU*</c> 本身就是<b>延迟回收</b>的：资源仍在 GPU 上使用时，
    /// SDL 会等到安全时机再真正销毁。所以这里不需要自己维护延迟队列 ——
    /// 与 Veldrid 的实现方式不同，但对外语义一致。
    /// </para>
    /// </summary>
    public void DisposeWhenIdle(IDisposable resource) => resource?.Dispose();

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        // 设备还活着，但即将销毁：给虚拟设备（等）一次回收自己资源的机会。
        // 必须在 factory.DisposeOwned / DestroyGPUDevice 之前。
        Disposing?.Invoke(this);
        Disposing = null;

        factory?.DisposeOwned();

        if (dev != IntPtr.Zero)
        {
            SDL.DestroyGPUDevice(dev);
            dev = IntPtr.Zero;
        }

        // 只关闭自己打开的那一次（SDL_Init 是引用计数的）
        if (ownsVideoSubsystem)
            SDL.Quit();
    }
}
