using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 资源工厂：把后端创建出来的每个资源包进一个壳并登记到资源表。
/// <para>
/// 所有创建入口都返回 <c>VGpu*</c> 壳；创建描述里引用到的别的资源
/// （布局、着色器、纹理、资源集成员……）会先拆壳还原成后端对象再交给后端。
/// </para>
/// </summary>
internal sealed class VGpuResourceFactory : IResourceFactory
{
    private readonly IGraphicsDevice device;
    private readonly VGpuResourceTable table;

    internal VGpuResourceFactory(IGraphicsDevice device, VGpuResourceTable table)
    {
        this.device = device;
        this.table = table;
    }

    private IResourceFactory Inner => device.ResourceFactory;

    public IDeviceBuffer CreateBuffer(BufferCreateInfo createInfo) =>
        new VGpuBuffer(Inner.CreateBuffer(createInfo), table);

    public ITexture CreateTexture(TextureCreateInfo createInfo) =>
        new VGpuTexture(Inner.CreateTexture(createInfo), table);

    public ISampler CreateSampler(SamplerCreateInfo createInfo) =>
        new VGpuSampler(Inner.CreateSampler(createInfo), table);

    public IShader CreateShader(ShaderCreateInfo createInfo)
    {
        var ci = createInfo;
        ci.ResourceLayout = VGpuUnwrap.Res(ci.ResourceLayout);
        return new VGpuShader(Inner.CreateShader(ci), table);
    }

    public IRenderTarget CreateRenderTarget(RenderTargetCreateInfo createInfo)
    {
        // 记住调用方给的壳：壳的 ColorTextures / DepthTexture 要把它们原样还回去。
        var colorShells = createInfo.ColorTextures;
        var depthShell = createInfo.DepthTexture;

        var ci = createInfo;
        if (ci.ColorTextures is { Length: > 0 })
            ci.ColorTextures = [.. ci.ColorTextures.Select(VGpuUnwrap.Res)];
        ci.DepthTexture = VGpuUnwrap.Res(ci.DepthTexture);

        return new VGpuRenderTarget(
            Inner.CreateRenderTarget(ci),
            colorShells,
            depthShell,
            table
        );
    }

    public IPipeline CreatePipeline(PipelineCreateInfo createInfo)
    {
        var layoutShells = createInfo.ResourceLayouts;

        var ci = createInfo;
        if (ci.ResourceLayouts is { Length: > 0 })
            ci.ResourceLayouts = [.. ci.ResourceLayouts.Select(VGpuUnwrap.Res)];

        // 着色器在类型化 Mode（图形管线 = GraphicsDescription）里——
        // Mode 是装箱的 struct，改完要重新装箱赋回去。
        if (ci.Mode is GraphicsDescription gd && gd.ShaderSet.Shaders is { Length: > 0 } shaderShells)
        {
            var set = gd.ShaderSet;
            set.Shaders = [.. shaderShells.Select(VGpuUnwrap.Res)];
            gd.ShaderSet = set;
            ci.Mode = gd;
        }

        return new VGpuPipeline(Inner.CreatePipeline(ci), layoutShells, table);
    }

    public ITextureView CreateTextureView(TextureViewCreateInfo createInfo)
    {
        var targetShell = createInfo.TargetTexture;

        var ci = createInfo;
        ci.TargetTexture = VGpuUnwrap.Res(ci.TargetTexture);
        return new VGpuTextureView(Inner.CreateTextureView(ci), targetShell, table);
    }

    public IResourceLayout CreateResourceLayout(ResourceLayoutCreateInfo createInfo) =>
        new VGpuResourceLayout(Inner.CreateResourceLayout(createInfo), table);

    public IResourceSet CreateResourceSet(ResourceSetCreateInfo createInfo)
    {
        var layoutShell = createInfo.Layout;

        var ci = createInfo;
        ci.Layout = VGpuUnwrap.Res(ci.Layout);
        if (ci.Bindings is { Length: > 0 })
            ci.Bindings = [.. ci.Bindings.Select(VGpuUnwrap.Binding)];
        ci.Texture = VGpuUnwrap.Res(ci.Texture);
        ci.Sampler = VGpuUnwrap.Res(ci.Sampler);

        return new VGpuResourceSet(Inner.CreateResourceSet(ci), layoutShell, table);
    }

    public ICommandList CreateCommandList(string Name = null) =>
        new VGpuCommandList(Inner.CreateCommandList(Name), table);

    public ISwapchain CreateSwapchain(SwapchainCreateInfo createInfo) =>
        new VGpuSwapchain(Inner.CreateSwapchain(createInfo), table);
}
