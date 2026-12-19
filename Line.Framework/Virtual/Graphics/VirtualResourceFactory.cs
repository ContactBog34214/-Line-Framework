using Line.Framework.Graphics;
namespace Line.Framework.Virtual.Graphics;

/// <summary>
/// 虚拟设备的资源工厂：所有创建都转发给父设备，并登记到当前虚拟设备的资源表。
/// <para>
/// <b>隔离的单位是「创建来源」而不是「底层对象」</b>：同一张纹理即使被多个虚拟设备
/// 的代码使用，也只有创建它的那个虚拟设备拥有释放责任。这样
/// 「虚拟设备 Dispose 带走自己产生的资源」才有明确且不会重复释放的语义。
/// </para>
/// <para>
/// <b>交换链也登记</b>：通过虚拟设备创建的交换链同样归它所有。
/// 如果交换链需要比虚拟设备活得更久，应改用父设备的工厂创建 ——
/// 所有权边界由创建入口决定，不按类型推断。
/// </para>
/// </summary>
public sealed class VirtualResourceFactory : IResourceFactory
{
    private readonly IResourceFactory parent;
    private readonly VirtualGPUDevice owner;

    internal VirtualResourceFactory(IResourceFactory parent, VirtualGPUDevice owner)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    /// <inheritdoc/>
    public IDeviceBuffer CreateBuffer(BufferCreateInfo createInfo) =>
        Track(parent.CreateBuffer(createInfo));

    /// <inheritdoc/>
    public ITexture CreateTexture(TextureCreateInfo createInfo) =>
        Track(parent.CreateTexture(createInfo));

    /// <inheritdoc/>
    public ISampler CreateSampler(SamplerCreateInfo createInfo) =>
        Track(parent.CreateSampler(createInfo));

    /// <inheritdoc/>
    public IShader CreateShader(ShaderCreateInfo createInfo) =>
        Track(parent.CreateShader(createInfo));

    /// <inheritdoc/>
    public IRenderTarget CreateRenderTarget(RenderTargetCreateInfo createInfo) =>
        Track(parent.CreateRenderTarget(createInfo));

    /// <inheritdoc/>
    public IPipeline CreatePipeline(PipelineCreateInfo createInfo) =>
        Track(parent.CreatePipeline(createInfo));

    /// <inheritdoc/>
    public ITextureView CreateTextureView(TextureViewCreateInfo createInfo) =>
        Track(parent.CreateTextureView(createInfo));

    /// <inheritdoc/>
    public IResourceLayout CreateResourceLayout(ResourceLayoutCreateInfo createInfo) =>
        Track(parent.CreateResourceLayout(createInfo));

    /// <inheritdoc/>
    public IResourceSet CreateResourceSet(ResourceSetCreateInfo createInfo) =>
        Track(parent.CreateResourceSet(createInfo));

    /// <inheritdoc/>
    public ICommandList CreateCommandList(string Name = null) =>
        Track(parent.CreateCommandList(Name));

    /// <inheritdoc/>
    public ISwapchain CreateSwapchain(SwapchainCreateInfo createInfo) =>
        Track(parent.CreateSwapchain(createInfo));

    /// <summary>
    /// 登记资源；虚拟设备已释放时立刻回收新资源并抛异常。
    /// <para>
    /// 这里的「立刻 Dispose」是必要的：创建已经发生，若只是抛异常，
    /// 调用方拿不到对象，资源就永久泄漏了。此时父设备通常仍存活
    /// （虚拟设备可以独立于父设备释放），直接回收是安全的。
    /// </para>
    /// </summary>
    private T Track<T>(T resource)
        where T : class, IDisposable
    {
        if (resource is null)
            return null;

        if (owner.Track(resource))
            return resource;

        try
        {
            resource.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(
                $"[VirtualGPU] resource '{resource.GetType().Name}' leaked: "
                    + $"created after the virtual device was disposed and cleanup failed: {ex}"
            );
        }

        throw new ObjectDisposedException(
            nameof(VirtualGPUDevice),
            "The virtual device is already disposed; resources created through it cannot be tracked."
        );
    }
}
