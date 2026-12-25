using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 资源工厂：把后端创建出来的每个资源包进一个壳并登记到资源表。
/// <para>
/// 所有创建入口都返回 <c>VGpu*</c> 壳；创建描述里引用到的别的资源
/// （布局、着色器、纹理、资源集成员……）会先拆壳还原成后端对象再交给后端。
/// </para>
/// <para>
/// <b>迁移</b>：每个资源都带一份重建入口（<c>rebuild</c>）—— 给定目标设备，
/// 按当初的创建描述在新设备上重建一份，并把内容（纹理/缓冲）通过读回拷过去。
/// 重建时描述里引用的壳会重新解析成它们在目标设备上的对象（依赖先于本资源迁移）。
/// </para>
/// </summary>
internal sealed class VGpuResourceFactory : IResourceFactory
{
    private IGraphicsDevice device;
    private readonly VGpuResourceTable table;

    internal VGpuResourceFactory(IGraphicsDevice device, VGpuResourceTable table)
    {
        this.device = device;
        this.table = table;
    }

    /// <summary>切换完成后把「当前设备」换到目标（之后新建的资源落在目标上）。</summary>
    internal void SetDevice(IGraphicsDevice target) => device = target;

    private IResourceFactory Inner => device.ResourceFactory;

    // ---------------------------------------------------------------- 拆壳（描述）

    private static ShaderCreateInfo Unwrap(ShaderCreateInfo createInfo)
    {
        var ci = createInfo;
        ci.ResourceLayout = VGpuUnwrap.Res(ci.ResourceLayout);
        return ci;
    }

    private static RenderTargetCreateInfo Unwrap(RenderTargetCreateInfo createInfo)
    {
        var ci = createInfo;
        if (ci.ColorTextures is { Length: > 0 })
            ci.ColorTextures = [.. ci.ColorTextures.Select(VGpuUnwrap.Res)];
        ci.DepthTexture = VGpuUnwrap.Res(ci.DepthTexture);
        return ci;
    }

    internal static PipelineCreateInfo Unwrap(PipelineCreateInfo createInfo)
    {
        var ci = createInfo;
        if (ci.ResourceLayouts is { Length: > 0 })
            ci.ResourceLayouts = [.. ci.ResourceLayouts.Select(VGpuUnwrap.Res)];

        // 着色器在类型化 Mode（图形管线 = GraphicsDescription）里——
        // Mode 是装箱的 struct，改完要重新装箱赋回去。
        if (ci.Mode is GraphicsDescription gd && gd.ShaderSet.Shaders is { Length: > 0 } shaders)
        {
            var set = gd.ShaderSet;
            set.Shaders = [.. shaders.Select(VGpuUnwrap.Res)];
            gd.ShaderSet = set;
            ci.Mode = gd;
        }

        return ci;
    }

    private static TextureViewCreateInfo Unwrap(TextureViewCreateInfo createInfo)
    {
        var ci = createInfo;
        ci.TargetTexture = VGpuUnwrap.Res(ci.TargetTexture);
        return ci;
    }

    private static ResourceSetCreateInfo Unwrap(ResourceSetCreateInfo createInfo)
    {
        var ci = createInfo;
        ci.Layout = VGpuUnwrap.Res(ci.Layout);
        if (ci.Bindings is { Length: > 0 })
            ci.Bindings = [.. ci.Bindings.Select(VGpuUnwrap.Binding)];
        ci.Texture = VGpuUnwrap.Res(ci.Texture);
        ci.Sampler = VGpuUnwrap.Res(ci.Sampler);
        return ci;
    }

    // ---------------------------------------------------------------- 重建（迁移时用）

    private static IDeviceBuffer RebuildBuffer(
        IGraphicsDevice target,
        BufferCreateInfo desc,
        IDeviceBuffer old
    )
    {
        var buffer = target.ResourceFactory.CreateBuffer(desc);
        try
        {
            ulong size = old.SizeInBytes;
            if (size > 0)
            {
                var tmp = new byte[(int)size];
                old.Read(0, tmp);
                buffer.Update(0, tmp);
            }
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static ITexture RebuildTexture(
        IGraphicsDevice target,
        TextureCreateInfo desc,
        ITexture old
    )
    {
        var texture = target.ResourceFactory.CreateTexture(desc);
        try
        {
            // 多重采样纹理不支持读回/更新，只重建空壳。
            if (old.SampleCount == SampleCount.Count1)
            {
                for (uint layer = 0; layer < old.ArrayLayers; layer++)
                {
                    for (uint mip = 0; mip < old.MipLevels; mip++)
                    {
                        uint w = MipmapGenerator.GetMipDimension(old.Width, mip);
                        uint h = MipmapGenerator.GetMipDimension(old.Height, mip);
                        uint d = MipmapGenerator.GetMipDimension(old.Depth, mip);
                        int size = (int)old.Format.GetByteSize(w, h, d);
                        if (size == 0)
                            continue;

                        var tmp = new byte[size];
                        old.Read(tmp, 0, 0, 0, (int)w, (int)h, (int)d, mip, layer);
                        texture.Update(tmp, 0, 0, 0, (int)w, (int)h, (int)d, mip, layer);
                    }
                }
            }

            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- IResourceFactory

    public IDeviceBuffer CreateBuffer(BufferCreateInfo createInfo)
    {
        var inner = Inner.CreateBuffer(createInfo);
        return new VGpuBuffer(
            inner,
            table,
            target => RebuildBuffer(target, createInfo, inner)
        );
    }

    public ITexture CreateTexture(TextureCreateInfo createInfo)
    {
        var inner = Inner.CreateTexture(createInfo);
        return new VGpuTexture(
            inner,
            table,
            target => RebuildTexture(target, createInfo, inner)
        );
    }

    public ISampler CreateSampler(SamplerCreateInfo createInfo)
    {
        var inner = Inner.CreateSampler(createInfo);
        return new VGpuSampler(
            inner,
            table,
            target => target.ResourceFactory.CreateSampler(createInfo)
        );
    }

    public IShader CreateShader(ShaderCreateInfo createInfo)
    {
        var inner = Inner.CreateShader(Unwrap(createInfo));
        return new VGpuShader(
            inner,
            table,
            target => target.ResourceFactory.CreateShader(Unwrap(createInfo))
        );
    }

    public IRenderTarget CreateRenderTarget(RenderTargetCreateInfo createInfo)
    {
        // 记住调用方给的壳：壳的 ColorTextures / DepthTexture 要把它们原样还回去。
        var colorShells = createInfo.ColorTextures;
        var depthShell = createInfo.DepthTexture;

        var inner = Inner.CreateRenderTarget(Unwrap(createInfo));
        return new VGpuRenderTarget(
            inner,
            colorShells,
            depthShell,
            table,
            target => target.ResourceFactory.CreateRenderTarget(Unwrap(createInfo))
        );
    }

    public IPipeline CreatePipeline(PipelineCreateInfo createInfo)
    {
        var layoutShells = createInfo.ResourceLayouts;

        var inner = Inner.CreatePipeline(Unwrap(createInfo));
        return new VGpuPipeline(
            inner,
            layoutShells,
            table,
            target => target.ResourceFactory.CreatePipeline(Unwrap(createInfo))
        );
    }

    public ITextureView CreateTextureView(TextureViewCreateInfo createInfo)
    {
        var targetShell = createInfo.TargetTexture;

        var inner = Inner.CreateTextureView(Unwrap(createInfo));
        return new VGpuTextureView(
            inner,
            targetShell,
            table,
            target => target.ResourceFactory.CreateTextureView(Unwrap(createInfo))
        );
    }

    public IResourceLayout CreateResourceLayout(ResourceLayoutCreateInfo createInfo)
    {
        var inner = Inner.CreateResourceLayout(createInfo);
        return new VGpuResourceLayout(
            inner,
            table,
            target => target.ResourceFactory.CreateResourceLayout(createInfo)
        );
    }

    public IResourceSet CreateResourceSet(ResourceSetCreateInfo createInfo)
    {
        var layoutShell = createInfo.Layout;

        var inner = Inner.CreateResourceSet(Unwrap(createInfo));
        return new VGpuResourceSet(
            inner,
            layoutShell,
            table,
            target => target.ResourceFactory.CreateResourceSet(Unwrap(createInfo))
        );
    }

    public ICommandList CreateCommandList(string Name = null)
    {
        var inner = Inner.CreateCommandList(Name);
        return new VGpuCommandList(
            inner,
            table,
            target => target.ResourceFactory.CreateCommandList(Name)
        );
    }

    public ISwapchain CreateSwapchain(SwapchainCreateInfo createInfo)
    {
        var inner = Inner.CreateSwapchain(createInfo);
        return new VGpuSwapchain(
            inner,
            table,
            target => target.ResourceFactory.CreateSwapchain(createInfo)
        );
    }
}
