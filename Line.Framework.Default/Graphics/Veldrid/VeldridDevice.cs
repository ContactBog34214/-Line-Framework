using Line.Framework.Graphics;
using Veldrid;

namespace Line.Framework.Default.Graphics.Veldrid;

/// <summary>
/// Veldrid 设备。
/// <para>
/// <b>为何创建设备时要同时给出交换链</b>：Veldrid 的 Vulkan 后端在创建
/// <c>VkInstance</c>/<c>VkDevice</c> 时需要 surface 才能判断哪些 queue family
/// 支持 present。若不提供，之后创建的交换链能构造成功却无法呈现
/// （窗口存在但内容永不更新）。
/// </para>
/// <para>
/// 因此推荐使用带 <see cref="SwapchainCreateInfo"/> 的构造器，
/// 设备与第一个交换链一起创建，交换链通过 <c>out</c> 返回。
/// 框架不区分「主」交换链 —— 返回的就是一个普通交换链，
/// 调用方负责它的生命周期；之后仍可用
/// <c>ResourceFactory.CreateSwapchain(...)</c> 创建更多交换链。
/// </para>
/// </summary>
public sealed class VeldridDevice : IGraphicsDevice, IGraphicsDeviceLifetime, IGraphicsDeviceFences
{
    private readonly GraphicsDevice graphicsDevice;
    private bool disposed;

    public string Name => graphicsDevice.DeviceName;

    /// <inheritdoc/>
    /// <remarks>
    /// 在 <see cref="Dispose"/> 的最开始触发 —— 必须早于
    /// <c>graphicsDevice.Dispose()</c>，否则订阅者会对着已销毁的设备释放资源。
    /// </remarks>
    public event Action<IGraphicsDevice> Disposing;

    /// <summary>
    /// 创建设备，并同时创建第一个交换链。
    /// </summary>
    /// <param name="backend">图形后端。</param>
    /// <param name="swapchainCreateInfo">交换链参数（窗口句柄、尺寸等）。</param>
    /// <param name="swapchain">
    /// 创建好的交换链。由调用方负责 Dispose —— 设备不持有它的所有权。
    /// </param>
    public VeldridDevice(
        GraphicBackend backend,
        SwapchainCreateInfo swapchainCreateInfo,
        out ISwapchain swapchain
    )
    {
        var description = VeldridConverter.ConvertSwapchainDescription(swapchainCreateInfo);
        graphicsDevice = CreateDevice(backend, description);
        ResourceFactory = new VeldridResourceFactory(graphicsDevice);
        Capabilities = new VeldridCapabilities(graphicsDevice);

        WarnMipmapUnsupported();

        swapchain = new VeldridSwapchain(graphicsDevice.MainSwapchain, graphicsDevice);
    }

    /// <summary>
    /// 只创建设备，不创建交换链。
    /// <para>
    /// <b>Vulkan 下不推荐</b>：没有 surface 时无法确定 present queue family，
    /// 后续创建的交换链无法呈现。仅在无窗口场景（离屏渲染、测试）使用。
    /// </para>
    /// </summary>
    public VeldridDevice(GraphicBackend backend)
    {
        graphicsDevice = CreateDevice(backend, null);
        ResourceFactory = new VeldridResourceFactory(graphicsDevice);
        Capabilities = new VeldridCapabilities(graphicsDevice);

        WarnMipmapUnsupported();
    }

    /// <summary>
    /// 一次性提示本后端不支持 mipmap 采样。
    /// <para>
    /// 这不是错误：纹理、视图、上传都正常，只是采样器路径始终返回 mip0。
    /// 资源加载器会据此跳过 mip 链生成（见
    /// <see cref="IGraphicsCapabilities.SupportsMipmap"/>），
    /// 所以既不会报错，也不会白耗 CPU 与显存。
    /// </para>
    /// <para>
    /// 用 Debug 级：这是已知限制而非异常情况，正常使用不需要看到它。
    /// </para>
    /// </summary>
    private static void WarnMipmapUnsupported()
    {
        Log.Debug(
            "[Veldrid] mipmap sampling is not supported: downscaled textures will keep "
                + "aliasing. Mip levels and views are created correctly; this is a "
                + "sampler-path limitation and does not affect other features. "
                + "Use the SDL3 backend when mipmaps are required."
        );
    }

    public IResourceFactory ResourceFactory { get; }

    /// <summary>
    /// 能力查询。像素格式 / 采样数走
    /// <see cref="GraphicsDevice.GetPixelFormatSupport"/> 与
    /// <see cref="PixelFormatProperties.IsSampleCountSupported"/> 的真实探测；
    /// 颜色附件数上限按 Vulkan 保证的最小值 8 写死（见 VeldridCapabilities）。
    /// </summary>
    public IGraphicsCapabilities Capabilities { get; }

    /// <summary>
    /// 创建设备。<paramref name="description"/> 非空时一并创建 surface，
    /// 并选择同时支持 graphics 与 present 的 queue family。
    /// </summary>
    private static GraphicsDevice CreateDevice(
        GraphicBackend backend,
        SwapchainDescription? description
    )
    {
        var options = new GraphicsDeviceOptions
        {
            PreferStandardClipSpaceYDirection = true,
            // 设备级 vsync 只是「创建交换链时的默认值」，
            // 运行期切换请改 ISwapchain.SyncToVerticalBlank（每张链独立）。
            SyncToVerticalBlank = description?.SyncToVerticalBlank ?? false,
            ResourceBindingModel = ResourceBindingModel.Default,
        };

        switch (backend)
        {
            case GraphicBackend.Vulkan:
                // 实例必须预先请求 surface 扩展，否则 vkCreateXlibSurfaceKHR
                // 等调用会因实例未启用对应扩展而失败。
                var vkOptions = new VulkanDeviceOptions(
                    GetVulkanInstanceExtensions(),
                    []
                );
                return description is { } vkDesc
                    ? GraphicsDevice.CreateVulkan(options, vkDesc, vkOptions)
                    : GraphicsDevice.CreateVulkan(options, vkOptions);

            case GraphicBackend.Metal:
                return description is { } mtlDesc
                    ? GraphicsDevice.CreateMetal(options, mtlDesc)
                    : GraphicsDevice.CreateMetal(options);

            case GraphicBackend.Direct3D:
                return description is { } d3dDesc
                    ? GraphicsDevice.CreateD3D11(options, d3dDesc)
                    : GraphicsDevice.CreateD3D11(options);

            case GraphicBackend.OpenGL:
                throw new NotSupportedException("OpenGL backend is not supported.");

            default:
                throw new NotSupportedException($"Unsupported backend {backend}.");
        }
    }

    /// <summary>
    /// 按平台列出 Vulkan 实例需要的 surface 扩展。
    /// 未安装的扩展由 loader 忽略，不影响其他后端。
    /// </summary>
    private static string[] GetVulkanInstanceExtensions()
    {
        if (OperatingSystem.IsWindows())
            return ["VK_KHR_surface", "VK_KHR_win32_surface"];

        if (OperatingSystem.IsMacOS())
            return ["VK_KHR_surface", "VK_EXT_metal_surface"];

        // Linux：X11 与 Wayland 都请求，实际生效哪个由窗口系统决定
        return ["VK_KHR_surface", "VK_KHR_xlib_surface", "VK_KHR_wayland_surface"];
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        // 设备还活着，但即将销毁：先让虚拟设备回收自己的资源。
        // 必须早于 graphicsDevice.Dispose()，否则资源释放会打到已销毁的设备上。
        Disposing?.Invoke(this);
        Disposing = null;

        // 先释放工厂持有的常驻资源（默认采样器等），再释放设备。
        // 交换链由调用方持有，此处不释放。
        (ResourceFactory as VeldridResourceFactory)?.DisposeOwned();
        graphicsDevice?.Dispose();
    }

    public void WaitForIdle()
    {
        graphicsDevice?.WaitForIdle();
    }

    public void SubmitCommands(ICommandList commandList)
    {
        if (commandList is not VeldridCommandList)
            throw new InvalidDataException();
        graphicsDevice?.SubmitCommands((commandList as VeldridCommandList).cl);
    }

    /// <summary>
    /// 提交并创建一个与该次提交关联的 fence。
    /// <para>
    /// Veldrid 的 <c>SubmitCommands(CommandList, Fence)</c> 会在这次提交
    /// 完成时自动 signal，因此等待它不会阻塞更晚的提交。
    /// </para>
    /// </summary>
    public IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList)
    {
        if (commandList is not VeldridCommandList vcl)
            throw new ArgumentException(
                $"Command list {commandList?.GetType().Name ?? "null"} is not a VeldridCommandList.",
                nameof(commandList)
            );

        var fence = graphicsDevice.ResourceFactory.CreateFence(false);
        try
        {
            graphicsDevice.SubmitCommands(vcl.cl, fence);
            return new VeldridFence(graphicsDevice, fence);
        }
        catch
        {
            fence.Dispose();
            throw;
        }
    }

    /// <summary>Veldrid fence 的抽象层包装；Dispose 只释放 fence 本身。</summary>
    private sealed class VeldridFence(GraphicsDevice device, Fence fence) : IGraphicsFence
    {
        private Fence inner = fence;

        public bool IsSignaled => inner?.Signaled ?? true;

        public void Wait()
        {
            var f = inner;
            if (f == null)
                return;

            try
            {
                device.WaitForFence(f);
            }
            catch (Exception ex)
            {
                // 设备正在销毁等边缘情况：退回整设备等待，至少保证语义是「已完成」。
                Log.Warning(
                    $"[Veldrid] WaitForFence failed ({ex.Message}); falling back to WaitForIdle."
                );
                device.WaitForIdle();
            }
        }

        public void Dispose()
        {
            var f = inner;
            inner = null;
            f?.Dispose();
        }
    }

    /// <summary>
    /// 转入 Veldrid 的延迟释放队列，设备空闲时才真正回收。
    /// <para>
    /// 内部就是 <c>GraphicsDevice.DisposeWhenIdle</c> —— Veldrid 专门为
    /// 「资源可能还在 GPU 上」这个场景提供的机制。
    /// </para>
    /// </summary>
    public void DisposeWhenIdle(IDisposable resource)
    {
        if (resource is null)
            return;

        try
        {
            graphicsDevice.DisposeWhenIdle(resource);
        }
        catch (Exception ex)
        {
            // 设备已经销毁时不能再入队 —— 此时直接释放是安全的
            //（设备没了，自然没有在途命令）。
            Log.Warning($"[Veldrid] DisposeWhenIdle fell back to immediate dispose: {ex.Message}");
            resource.Dispose();
        }
    }
}
