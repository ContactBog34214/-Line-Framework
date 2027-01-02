using Line.Framework.Graphics;
using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Default.Graphics.Veldrid;
using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Boxing;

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
    private readonly VGraphicsDevice owner;
    private readonly VGpuResourceTable table;

    internal VGpuResourceFactory(VGraphicsDevice owner, VGpuResourceTable table)
    {
        this.owner = owner;
        this.table = table;
    }

    private IResourceFactory Inner
    {
        get
        {
            // 设备 Dispose 开始后不能再创建：Dispose 只做一次 SnapshotEntries 扫描，
            // 之后新建的条目会漏释放。这里直接拒绝。
            if (owner.IsDisposed)
                throw new ObjectDisposedException(owner.Name);

            return owner.Current.ResourceFactory;
        }
    }

    /// <summary>新壳登记到所属设备（切换窗口内会被排进迁移队列）。</summary>
    private T Register<T>(T shell)
        where T : class
    {
        // 后端对象已创建但设备在此期间开始 Dispose：释放掉刚建的对象并拒绝。
        if (owner.IsDisposed)
        {
            (shell as IDisposable)?.Dispose();
            throw new ObjectDisposedException(owner.Name);
        }

        owner.OnResourceCreated(((IVGpuResource)shell).Entry);
        return shell;
    }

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
            ci.Mode = Boxer.Box<PipelineCreateInfo.IExtraCreateInfo, GraphicsDescription>(gd);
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
        [Const(ConstDepth.DEPTH1_OR_GREATER)] BufferCreateInfo desc,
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

    /// <summary>
    /// 纹理内容拷贝：按 mip / 数组层从 <paramref name="from"/> 读回并上传到 <paramref name="to"/>。
    /// 多重采样纹理不支持读回，跳过。
    /// <para>
    /// <b>深度/模板纹理也跳过</b>：深度附件的内容是逐帧瞬态的（每一帧都会清掉重写），
    /// 没有迁移价值；而 SDL3 对深度格式的下载/回读不可用 —— 轻则读到垃圾，
    /// 重则整个设备丢失（实测 <c>vkWaitForFences VK_ERROR_DEVICE_LOST</c>）。
    /// </para>
    /// </summary>
    internal static void CopyTextureContent(ITexture from, ITexture to)
    {
        if (from.SampleCount != SampleCount.Count1)
            return;

        if ((from.Usage & TextureUsage.DepthStencilTarget) != 0)
            return;

        for (uint layer = 0; layer < from.ArrayLayers; layer++)
        {
            for (uint mip = 0; mip < from.MipLevels; mip++)
            {
                uint w = MipmapGenerator.GetMipDimension(from.Width, mip);
                uint h = MipmapGenerator.GetMipDimension(from.Height, mip);
                uint d = MipmapGenerator.GetMipDimension(from.Depth, mip);
                int size = (int)from.Format.GetByteSize(w, h, d);
                if (size == 0)
                    continue;

                var tmp = new byte[size];
                from.Read(tmp, 0, 0, 0, (int)w, (int)h, (int)d, mip, layer);
                to.Update(tmp, 0, 0, 0, (int)w, (int)h, (int)d, mip, layer);
            }
        }
    }

    private static ITexture RebuildTexture(
        IGraphicsDevice target,
        [Const(ConstDepth.DEPTH1_OR_GREATER)] TextureCreateInfo desc,
        ITexture old
    )
    {
        var texture = target.ResourceFactory.CreateTexture(desc);
        try
        {
            CopyTextureContent(old, texture);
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
        return Register(new VGpuBuffer(
            inner,
            table,
            (target, current) => RebuildBuffer(target, createInfo, (IDeviceBuffer)current)
        ));
    }

    public ITexture CreateTexture(TextureCreateInfo createInfo)
    {
        var inner = Inner.CreateTexture(createInfo);
        return Register(new VGpuTexture(
            inner,
            table,
            (target, current) => RebuildTexture(target, createInfo, (ITexture)current)
        ));
    }

    public ISampler CreateSampler(SamplerCreateInfo createInfo)
    {
        var inner = Inner.CreateSampler(createInfo);
        return Register(new VGpuSampler(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateSampler(createInfo)
        ));
    }

    public IShader CreateShader(ShaderCreateInfo createInfo)
    {
        var inner = Inner.CreateShader(Unwrap(createInfo));
        return Register(new VGpuShader(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateShader(Unwrap(createInfo)),
            CreateShaderPrewarm(createInfo)
        ));
    }

    /// <summary>
    /// 着色器迁移的后台预热：把 GLSL→SPIR-V 的编译（glslang，约 100ms/个）挪出迁移分片。
    /// 两种后端的编译产物不同（SDL3 会先重写 descriptor set 编号），都预先编好并进缓存。
    /// </summary>
    private static Action CreateShaderPrewarm(ShaderCreateInfo createInfo)
    {
        if (createInfo.Bytes is not { Length: > 0 })
            return null;
        if (ShaderFormatSniffer.Detect(createInfo.Bytes) != ShaderFormatSniffer.Kind.Glsl)
            return null;

        return () =>
        {
            try
            {
                VeldridResourceFactory.CompileGlslToSpirv(createInfo);
            }
            catch
            {
                // 预热失败不要紧：真正迁移时会再试并抛出原始错误。
            }

            try
            {
                SDL3ResourceFactory.CompileGlslToSpirv(createInfo, false);
            }
            catch { }
        };
    }

    public IRenderTarget CreateRenderTarget(RenderTargetCreateInfo createInfo)
    {
        var ci = createInfo;

        // 快照调用方的数组：之后重建（迁移）读的是快照，避免调用方事后改原数组
        // 导致「壳报告的颜色附件」与「后端实际用的」不一致。
        if (ci.ColorTextures is { Length: > 0 } providedColors)
            ci.ColorTextures = [.. providedColors];

        var ownedShells = new List<ITexture>();

        try
        {
            // 按格式创建时：后端本来会自己建纹理（归 RT 所有、且不是壳 —— 那它们就
            // 不在资源表里、也没法迁移，绑到资源集里换卡后会指着旧后端的对象）。
            // 这里先通过本工厂把纹理建成壳，再以「提交已有纹理」的方式交给后端：
            // 这样 ColorTextures / DepthTexture 依然是可登记、可迁移的壳，
            // 而所有权仍按约定跟着 RT —— RT 壳释放时一并释放它们。
            if (ci.ColorTextures is not { Length: > 0 } && ci.ColorFormats is { Length: > 0 } formats)
            {
                if (ci.Width == 0 || ci.Height == 0)
                    throw new ArgumentException(
                        "RenderTargetCreateInfo needs explicit Width/Height when creating "
                            + $"textures from formats, got {ci.Width}x{ci.Height}.",
                        nameof(createInfo)
                    );

                var colorTextures = new ITexture[formats.Length];
                for (int i = 0; i < formats.Length; i++)
                {
                    colorTextures[i] = CreateTexture(
                        new TextureCreateInfo
                        {
                            Width = ci.Width,
                            Height = ci.Height,
                            Format = formats[i],
                            Usage = TextureUsage.ColorTarget | TextureUsage.Sampled,
                            SampleCount = ci.SampleCount,
                            MipLevels = 1,
                            ArrayLayers = 1,
                        }
                    );
                    ownedShells.Add(colorTextures[i]);
                }

                ci.ColorTextures = colorTextures;
            }

            if (ci.DepthTexture is null && ci.DepthFormat is { } depthFormat)
            {
                var depthTexture = CreateTexture(
                    new TextureCreateInfo
                    {
                        Width = ci.Width,
                        Height = ci.Height,
                        Format = depthFormat,
                        Usage = TextureUsage.DepthStencilTarget,
                        SampleCount = ci.SampleCount,
                        MipLevels = 1,
                        ArrayLayers = 1,
                    }
                );
                ownedShells.Add(depthTexture);
                ci.DepthTexture = depthTexture;
            }

            // 记住调用方给的（或上面自建的）壳：ColorTextures / DepthTexture 原样还回去。
            var colorShells = ci.ColorTextures;
            var depthShell = ci.DepthTexture;

            var inner = Inner.CreateRenderTarget(Unwrap(ci));
            return Register(new VGpuRenderTarget(
                inner,
                colorShells,
                depthShell,
                ownedShells.Count > 0 ? [.. ownedShells] : null,
                table,
                (target, _) => target.ResourceFactory.CreateRenderTarget(Unwrap(ci))
            ));
        }
        catch
        {
            foreach (var t in ownedShells)
                t.Dispose();
            throw;
        }
    }

    public IPipeline CreatePipeline(PipelineCreateInfo createInfo)
    {
        // 快照：壳对外报告的 ResourceLayouts 与迁移重建都读这份快照，不随调用方改数组而变。
        var ci = createInfo;
        if (ci.ResourceLayouts is { Length: > 0 } providedLayouts)
            ci.ResourceLayouts = [.. providedLayouts];

        var layoutShells = ci.ResourceLayouts;

        var inner = Inner.CreatePipeline(Unwrap(ci));
        return Register(new VGpuPipeline(
            inner,
            layoutShells,
            table,
            (target, _) => target.ResourceFactory.CreatePipeline(Unwrap(ci))
        ));
    }

    public ITextureView CreateTextureView(TextureViewCreateInfo createInfo)
    {
        var targetShell = createInfo.TargetTexture;

        var inner = Inner.CreateTextureView(Unwrap(createInfo));
        return Register(new VGpuTextureView(
            inner,
            targetShell,
            table,
            (target, _) => target.ResourceFactory.CreateTextureView(Unwrap(createInfo))
        ));
    }

    public IResourceLayout CreateResourceLayout(ResourceLayoutCreateInfo createInfo)
    {
        var inner = Inner.CreateResourceLayout(createInfo);
        return Register(new VGpuResourceLayout(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateResourceLayout(createInfo)
        ));
    }

    public IResourceSet CreateResourceSet(ResourceSetCreateInfo createInfo)
    {
        // 快照绑定数组，避免调用方改原数组影响之后的迁移重建。
        var ci = createInfo;
        if (ci.Bindings is { Length: > 0 } providedBindings)
            ci.Bindings = [.. providedBindings];

        var layoutShell = ci.Layout;

        var inner = Inner.CreateResourceSet(Unwrap(ci));
        return Register(new VGpuResourceSet(
            inner,
            layoutShell,
            table,
            (target, _) => target.ResourceFactory.CreateResourceSet(Unwrap(ci))
        ));
    }

    public ICommandList CreateCommandList(string Name = null)
    {
        var inner = Inner.CreateCommandList(Name);
        return Register(new VGpuCommandList(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateCommandList(Name)
        ));
    }

    public ISwapchain CreateSwapchain(SwapchainCreateInfo createInfo)
    {
        var inner = Inner.CreateSwapchain(createInfo);
        return Register(new VGpuSwapchain(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateSwapchain(createInfo)
        ));
    }
}
