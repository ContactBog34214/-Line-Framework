using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 着色器容器：子树照常产生顶点，但先按自定义顶点 / 片元着色器
/// 渲染到一张离屏材质，再把材质当成一个 quad 合成回父容器。
/// <para>
/// <b>为什么不是普通控件</b>：它需要“先把子树画完、再拿结果参与父级批处理”，
/// 这正好是 <see cref="UIContainer"/> 的能力（<c>ComposeContent</c>）。所以它是
/// 容器而不是叶子控件，子项的布局、命中测试与普通容器完全一致。
/// </para>
/// <para>
/// <b>脏才重渲</b>：每次 <c>Compose</c> 先比较尺寸 / 缩放 / 子树内容版本 /
/// 自身脏标记；没变化就直接复用上一张材质，只写合成 quad。效果类着色器的
/// 开销因此只发生在内容真正变化的帧。
/// </para>
/// <para>
/// <b>材质尺寸</b>：默认按 UI 空间（窗口）大小分配，内容画在纹理左上角，
/// 采样时只取对应子区域。这样缩放动画不会每帧换一张纹理 ——
/// 按容器当前大小分配时，旧纹理在 Veldrid 上要等设备空闲才真正释放，
/// 连续缩放的高帧率下会迅速耗尽显存（现象是放大到一定程度后容器消失）。
/// 容器比窗口大时按目标尺寸等比降采样。
/// </para>
/// <para>
/// <b>线程</b>：资源全部在渲染线程上惰性创建（首次 <c>Compose</c>），
/// 与 <c>UIRendererModule</c> 的合成线程一致。构造时传入的设备必须就是那条
/// 线程所属的设备 —— 通常是一个 <c>VirtualGPUDevice</c>，由它负责资源回收。
/// </para>
/// <para>
/// <b>当前限制</b>：
/// <list type="bullet">
/// <item>材质 pass 与主 pass 提交在同一条队列上，所以同帧采样是安全的；
///       暂未提供“多材质交换链 / 异步渲染”。</item>
/// <item>材质参数只有一个 std140 UBO：片元着色器用
///       <c>layout(set = 1, binding = 0, std140)</c> 声明，通过
///       <see cref="SetUniforms"/> 整块更新，暂时不做按字段增量更新。</item>
/// <item>祖级的裁剪矩形不会作用到这个 quad（<c>Compose</c> 没有收到裁剪信息），
///       子树内部的裁剪仍然正常。</item>
/// <item>着色器固定接收框架的 32 字节顶点布局（位置 / 颜色 / UV），
///       顶点位置在 CPU 端已转成 NDC。</item>
/// </list>
/// </para>
/// </summary>
public sealed class ShaderContainer : UIContainer
{
    private const int VertexSizeInBytes = 32;

    [StructLayout(LayoutKind.Explicit, Size = VertexSizeInBytes)]
    private struct GpuVertex
    {
        [FieldOffset(0)]
        public Vector2 Position;

        [FieldOffset(8)]
        public RgbaFloat Color;

        [FieldOffset(24)]
        public Vector2 UV;
    }

    private readonly IGraphicsDevice device;
    private readonly IResourceLayout quadLayout;
    private readonly IResourceSet whiteResourceSet;
    private readonly string vertexShaderSource;
    private readonly string fragmentShaderSource;
    private readonly Func<Vector2> uiSizeProvider;
    private readonly int materialUniformBytes;

    // ---- 材质参数（帧间共享，UI 线程写入 / 渲染线程消费） ----
    private readonly object uniformLock = new();
    private byte[] uniformData;
    private bool uniformDirty;
    private IResourceLayout materialLayout;
    private IResourceSet materialUniformSet;
    private IDeviceBuffer materialBuffer;

    /// <summary>仅用于 SDL3 创建着色器时统计资源数量的合并布局。</summary>
    private IResourceLayout shaderHintLayout;

    // ---- 材质资源（首次 Compose 时创建） ----
    private IShader vertexShader;
    private IShader fragmentShader;
    private IPipeline pipeline;
    private ICommandList commandList;
    private IDeviceBuffer vertexBuffer;
    private IRenderTarget materialTarget;
    private IResourceSet materialSet;

    /// <summary>材质纹理的实际尺寸（目标像素 / UI 单位）。</summary>
    private Vector2 materialTargetSize;

    /// <summary>本帧内容在材质纹理里占用的区域（左上角对齐，可能小于目标尺寸）。</summary>
    private Vector2 materialRenderSize;

    // ---- 每次重渲复用的工作缓冲 ----
    private readonly List<Vertex> scratchVertices = [];
    private readonly ArenaWriter scratchArena;
    private readonly List<GpuVertex> gpuVertices = [];
    private readonly List<IResourceSet> batches = [];
    private readonly List<int> batchStarts = [];

    // ---- 脏判定 ----
    private bool hasMaterial;
    private Vector2 lastSize = new(float.NaN, float.NaN);
    private float lastScale = float.NaN;
    private long lastContentStamp = -1;
    private bool uiSizeProviderFailed;

    /// <param name="device">渲染线程所属设备（写顶点、建纹理都要在它上面）。</param>
    /// <param name="quadLayout">主渲染器采样纹理用的资源布局（必须与主管线兼容）。</param>
    /// <param name="whiteResourceSet">主渲染器的白纹理资源集，给没有纹理的子顶点兜底。</param>
    /// <param name="vertexShaderSource">GLSL 顶点着色器源码。</param>
    /// <param name="fragmentShaderSource">GLSL 片元着色器源码。</param>
    /// <param name="uiSizeProvider">
    /// 当前 UI 空间（窗口）尺寸的提供者，材质纹理默认按它分配并随窗口变化。
    /// <para>
    /// <b>必须提供</b>才能避免“缩放动画每帧重建纹理”：目标尺寸跟着容器走时，
    /// 缩放变化会不断换纹理，而旧纹理在 Veldrid 上要等设备空闲才真正释放 ——
    /// 连续缩放几秒就能把显存吃光（表现为放大到一定程度后整个容器消失）。
    /// 传 <c>null</c> 时会退化成“按容器尺寸向上取整到 256 的倍数、只增不减”。
    /// </para>
    /// </param>
    /// <param name="materialUniformBytes">
    /// 材质参数 UBO 的大小（std140 对齐后的字节数，0 = 不要 UBO）。
    /// 非 0 时管线多一个片元阶段资源布局：着色器用
    /// <c>layout(set = 1, binding = 0, std140) uniform Material {...}</c> 声明，
    /// 通过 <see cref="SetUniforms"/> 整块写入。
    /// </param>
    public ShaderContainer(
        IGraphicsDevice device,
        IResourceLayout quadLayout,
        IResourceSet whiteResourceSet,
        string vertexShaderSource,
        string fragmentShaderSource,
        Func<Vector2> uiSizeProvider = null,
        int materialUniformBytes = 0
    )
    {
        if (materialUniformBytes < 0)
            throw new ArgumentOutOfRangeException(
                nameof(materialUniformBytes),
                "Material uniform size cannot be negative."
            );

        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.quadLayout = quadLayout ?? throw new ArgumentNullException(nameof(quadLayout));
        this.whiteResourceSet =
            whiteResourceSet ?? throw new ArgumentNullException(nameof(whiteResourceSet));
        this.uiSizeProvider = uiSizeProvider;
        this.materialUniformBytes = materialUniformBytes;

        if (materialUniformBytes > 0)
            uniformData = new byte[materialUniformBytes];

        if (string.IsNullOrWhiteSpace(vertexShaderSource))
            throw new ArgumentException("Vertex shader source is empty.", nameof(vertexShaderSource));
        if (string.IsNullOrWhiteSpace(fragmentShaderSource))
            throw new ArgumentException(
                "Fragment shader source is empty.",
                nameof(fragmentShaderSource)
            );

        this.vertexShaderSource = vertexShaderSource;
        this.fragmentShaderSource = fragmentShaderSource;

        scratchArena = new ArenaWriter(scratchVertices);
    }

    /// <summary>上一次是否真的执行了材质渲染（诊断用）。</summary>
    public bool LastFrameRendered { get; private set; }

    /// <summary>材质参数 UBO 的大小（0 表示未启用）。</summary>
    public int MaterialUniformSizeInBytes => materialUniformBytes;

    /// <summary>
    /// 更新材质参数（std140 布局的原始字节）。
    /// <para>
    /// 可以在 UI 线程每帧调用：数据拷进内部缓冲并标脏，真正的
    /// GPU 写入发生在下一次材质渲染的渲染线程上。长度必须与
    /// <see cref="MaterialUniformSizeInBytes"/> 完全一致 ——
    /// 允许短写会让未覆盖的尾部保留上一帧的旧值，这类 bug 很难察觉。
    /// </para>
    /// </summary>
    public void SetUniforms(ReadOnlySpan<byte> data)
    {
        if (materialUniformBytes <= 0)
            throw new InvalidOperationException(
                "This ShaderContainer was created without a material uniform buffer."
            );
        if (data.Length != materialUniformBytes)
            throw new ArgumentException(
                $"Expected {materialUniformBytes} bytes of material uniforms, got {data.Length}.",
                nameof(data)
            );

        lock (uniformLock)
        {
            data.CopyTo(uniformData);
            uniformDirty = true;
        }
    }

    /// <inheritdoc/>
    public override (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f
    )
    {
        ArgumentNullException.ThrowIfNull(arena);

        int start = arena.Mark();
        try
        {
            if (!Visible.Value)
            {
                arena.Rewind(start);
                return (start, 0);
            }

            // 本层内容在屏幕上的实际大小 = 布局尺寸 × 累积缩放。
            float scale = inheritedScale * EffectiveScale;
            Vector2 pixelSize = size * scale;

            if (NeedsMaterialRefresh(size, scale))
            {
                LastFrameRendered = true;
                RefreshMaterial(size, pixelSize, frame, inheritedScale);
            }
            else
            {
                LastFrameRendered = false;
            }

            // 组透明度只在合成时乘一次：材质内部按不透明渲染，
            // 这样淡入淡出不需要重渲材质。
            float groupOpacity = Math.Clamp(
                opacity * Math.Clamp(Opacity.Value, 0f, 1f),
                0f,
                1f
            );

            WriteQuad(arena, transform, pixelSize, groupOpacity);
        }
        catch (Exception ex)
        {
            arena.Rewind(start);
            Log.Error($"[UI] ShaderContainer '{Name ?? GetType().Name}' compose failed: {ex}");
        }

        return (start, arena.Count - start);
    }

    private bool NeedsMaterialRefresh(Vector2 size, float scale)
    {
        if (!hasMaterial)
            return true;

        if (LayoutDirty || size != lastSize || !scale.Equals(lastScale))
            return true;

        // 材质参数变化只影响离屏 pass，不改变合成 quad，所以必须在这里
        // 参与重渲判定，否则 SetUniforms 要等别的东西脏了才生效。
        if (materialUniformBytes > 0)
        {
            lock (uniformLock)
            {
                if (uniformDirty)
                    return true;
            }
        }

        long stamp = ComputeSubtreeStamp(this);
        if (stamp != lastContentStamp)
            return true;

        return false;
    }

    /// <summary>
    /// 子树内容版本戳：ContentVersion 覆盖“文字改了 / 颜色变了”，
    /// 子容器的 LayoutDirty 覆盖“孙项位置尺寸变了”。
    /// <para>
    /// 只做比较、不做布局，所以它比整次 Compose 便宜得多；代价是子树很大时
    /// 每帧仍有一次 O(n) 遍历。需要更高频率（例如每帧动画）的效果应当用
    /// <see cref="UIContainer.Refresh"/> 或直接走自定义控件，而不是依赖这个戳。
    /// </para>
    /// </summary>
    private static long ComputeSubtreeStamp(UIContainer container)
    {
        long hash = 17;

        foreach (var child in container.Children)
        {
            hash = unchecked(hash * 31 + child.ContentVersion);

            if (child is UIContainer childContainer)
            {
                hash = unchecked(hash * 31 + (childContainer.LayoutDirty ? 1 : 0));
                hash = unchecked(hash * 31 + ComputeSubtreeStamp(childContainer));
            }
        }

        return hash;
    }

    private void RefreshMaterial(Vector2 size, Vector2 pixelSize, int frame, float inheritedScale)
    {
        if (pixelSize.X <= 0f || pixelSize.Y <= 0f)
            return;

        EnsureMaterialResources(pixelSize);

        // 子项在“容器左上角为原点”的局部空间里合成；单位变换让顶点
        // 直接落在 0..pixelSize 的范围，正好对应整张材质纹理。
        scratchVertices.Clear();
        ComposeContent(
            scratchArena,
            Matrix3x2.Identity,
            size,
            1f,
            frame,
            inheritedScale,
            forcedOpacity: 1f
        );

        RenderScratch(pixelSize);

        hasMaterial = true;
        lastSize = size;
        lastScale = inheritedScale * EffectiveScale;
        lastContentStamp = ComputeSubtreeStamp(this);
    }

    private void EnsureMaterialResources(Vector2 pixelSize)
    {
        // 默认按“UI 空间（窗口）尺寸”分配，而不是按容器当前大小。
        //
        // 按容器大小分配时，任何缩放动画都会每帧改变尺寸 → 每帧新建一张整尺寸
        // 纹理；而旧纹理经 DisposeWhenIdle 排队后要等设备空闲才真正释放，
        // 高帧率下几秒就会耗尽 Vulkan 显存（现象：放大到一定程度后容器整个消失）。
        // 固定成窗口大小后，只有窗口 resize 才会重建。
        (uint width, uint height) = ResolveMaterialSize(pixelSize);

        if (materialTarget == null
            || materialTarget.Width != width
            || materialTarget.Height != height)
        {
            Release(materialSet);
            Release(materialTarget);
            materialSet = null;
            materialTarget = null;

            materialTarget = device.ResourceFactory.CreateRenderTarget(
                new RenderTargetCreateInfo
                {
                    Width = width,
                    Height = height,
                    ColorFormats = [PixelFormat.R8G8B8A8UNorm],
                }
            );

            materialSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = quadLayout,
                    Texture = materialTarget.ColorTextures[0],
                }
            );
        }

        materialTargetSize = new Vector2(width, height);

        // 容器可能比窗口还大（放大到超出屏幕）。此时按目标尺寸等比降采样，
        // 保证内容仍能完整画进纹理，而不是被裁掉或超出附件尺寸。
        float fit = MathF.Min(
            1f,
            MathF.Min(width / MathF.Max(pixelSize.X, 1e-4f), height / MathF.Max(pixelSize.Y, 1e-4f))
        );
        materialRenderSize = new Vector2(
            MathF.Max(1f, pixelSize.X * fit),
            MathF.Max(1f, pixelSize.Y * fit)
        );

        if (pipeline != null)
            return;

        // 材质参数：单独的片元阶段资源布局，在管线里排在 slot 1。
        // 与纹理布局分开是为了两个后端都能按「一个 set = 一个布局」绑定：
        // Veldrid 用 ResourceLayouts 下标当 set 号，SDL3 按资源种类重映射。
        if (materialUniformBytes > 0 && materialLayout == null)
        {
            materialLayout = device.ResourceFactory.CreateResourceLayout(
                new ResourceLayoutCreateInfo
                {
                    Elements =
                    [
                        new()
                        {
                            Name = "Material",
                            Kind = ResourceKind.UniformBuffer,
                            Stages = ShaderStage.Fragment,
                            SizeInBytes = (uint)materialUniformBytes,
                        },
                    ],
                }
            );

            materialBuffer = device.ResourceFactory.CreateBuffer(
                new BufferCreateInfo
                {
                    SizeInBytes = (uint)materialUniformBytes,
                    Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
                }
            );

            materialUniformSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = materialLayout,
                    Bindings = [ResourceBinding.FromBuffer(materialBuffer)],
                }
            );
        }

        // SDL3 只在创建着色器时统计「这个阶段用了几个资源」，布局内容
        // 不参与绑定判定。有材质参数时给一份合并提示，让它的 sampler /
        // UBO 计数与 shader 实际声明一致。
        IResourceLayout shaderHint = quadLayout;
        if (materialLayout != null)
        {
            shaderHintLayout = device.ResourceFactory.CreateResourceLayout(
                new ResourceLayoutCreateInfo
                {
                    Elements =
                    [
                        new()
                        {
                            Name = "Texture",
                            Kind = ResourceKind.TextureSampler,
                            Stages = ShaderStage.Fragment,
                        },
                        new()
                        {
                            Name = "Material",
                            Kind = ResourceKind.UniformBuffer,
                            Stages = ShaderStage.Fragment,
                            SizeInBytes = (uint)materialUniformBytes,
                        },
                    ],
                }
            );
            shaderHint = shaderHintLayout;
        }

        // 子项的顶点色 / 纹理资源集本来就是用主渲染器的布局创建的，
        // 材质管线必须复用同一个布局对象：Vulkan 对描述符集布局的兼容性
        // 判定依赖“定义完全一致”，复用同一个能彻底避免两个后端上的歧义。
        vertexShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(vertexShaderSource),
                EntryPoint = "main",
                ResourceLayout = shaderHint,
            }
        );

        fragmentShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(fragmentShaderSource),
                EntryPoint = "main",
                ResourceLayout = shaderHint,
            }
        );

        var vertexLayout = new VertexLayoutDescription
        {
            Attributes =
            [
                new() { Format = VertexFormat.Float2, Offset = 0 },
                new() { Format = VertexFormat.Float4, Offset = 8 },
                new() { Format = VertexFormat.Float2, Offset = 24 },
            ],
            Stride = VertexSizeInBytes,
        };

        var description = new GraphicsDescription
        {
            RasterizerState = new()
            {
                CullMode = FaceCullMode.None,
                FillMode = PolygonFillMode.Solid,
                FrontFace = FrontFace.Clockwise,
                DepthClipEnabled = false,
                ScissorTestEnabled = true,
            },
            PrimitiveTopology = PrimitiveTopology.TriangleList,
            ShaderSet = new()
            {
                VertexLayouts = [vertexLayout],
                Shaders = [vertexShader, fragmentShader],
            },
            Outputs = materialTarget.OutputFormat,
            BlendState = BlendStateDescription.SingleAlphaBlend,
        };

        pipeline = device.ResourceFactory.CreatePipeline(
            new()
            {
                Mode = description,
                ResourceLayouts = materialLayout != null
                    ? [quadLayout, materialLayout]
                    : [quadLayout],
            }
        );
    }

    /// <summary>
    /// 决定材质纹理尺寸。
    /// <para>
    /// 有 UI 尺寸提供者时直接用窗口尺寸（只随窗口变化）；没有时退化为
    /// “按容器尺寸向上取整到 256 的倍数、只增不减”—— 仍然可能重建几次，
    /// 但不会随缩放动画逐帧重建。
    /// </para>
    /// </summary>
    private (uint Width, uint Height) ResolveMaterialSize(Vector2 pixelSize)
    {
        if (uiSizeProvider != null)
        {
            try
            {
                Vector2 uiSize = uiSizeProvider();
                if (uiSize.X >= 1f && uiSize.Y >= 1f)
                    return (
                        (uint)MathF.Ceiling(uiSize.X),
                        (uint)MathF.Ceiling(uiSize.Y)
                    );
            }
            catch (Exception ex)
            {
                if (!uiSizeProviderFailed)
                {
                    uiSizeProviderFailed = true;
                    Log.Error(
                        $"[UI] ShaderContainer '{Name ?? GetType().Name}' uiSizeProvider failed; "
                            + $"falling back to container-sized material: {ex}"
                    );
                }
            }
        }

        static uint Quantize(float value) =>
            (uint)(MathF.Max(1f, MathF.Ceiling(value / 256f)) * 256f);

        uint width = Quantize(pixelSize.X);
        uint height = Quantize(pixelSize.Y);

        // 只增不减：缩放来回变化时复用同一张纹理，只有突破历史最大值才重建。
        if (materialTarget != null)
        {
            width = Math.Max(width, materialTarget.Width);
            height = Math.Max(height, materialTarget.Height);
        }

        return (width, height);
    }

    private void RenderScratch(Vector2 pixelSize)
    {
        // 顶点坐标是“容器局部 UI 像素”，映射到 NDC 时用容器内容尺寸；
        // 视口再把它缩放到材质里实际占用的 renderSize（可能为了适配窗口而缩小）。
        BuildGpuVertices(CollectionsMarshal.AsSpan(scratchVertices), pixelSize);

        // 参数在 UI 线程写入、渲染线程消费，这里一次性转成 GPU 缓冲。
        // 放在录命令之前：Update 与录制用不同的同步路径，别交错在一起。
        if (materialBuffer != null)
        {
            lock (uniformLock)
            {
                if (uniformDirty)
                {
                    materialBuffer.Update(0, uniformData);
                    uniformDirty = false;
                }
            }
        }

        bool hasGeometry = gpuVertices.Count > 0;

        if (hasGeometry)
        {
            EnsureVertexBuffer();
            var span = CollectionsMarshal.AsSpan(gpuVertices);
            vertexBuffer.Update(0, MemoryMarshal.AsBytes(span));
        }

        commandList ??= device.ResourceFactory.CreateCommandList("ShaderContainer");

        using (commandList.Record())
        {
            commandList.SetRenderTarget(materialTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));

            if (hasGeometry)
            {
                commandList.SetPipeline(pipeline);

                // 视口必须设在 SetRenderTarget / SetPipeline 之后（换目标会重建渲染通道）。
                // 材质是全窗口大小，但内容只占用左上角的 renderSize 区域。
                commandList.SetViewport(
                    0f,
                    0f,
                    materialRenderSize.X,
                    materialRenderSize.Y
                );

                if (materialUniformSet != null)
                    commandList.SetGraphicsResourceSet(1, materialUniformSet);

                commandList.SetVertexBuffer(0, vertexBuffer);
                DrawBatches();
            }
        }

        device.SubmitCommands(commandList);

        // 主 pass 在这之后提交到同一条队列，GPU 保证“先写材质、后采样”。
    }

    private void BuildGpuVertices(ReadOnlySpan<Vertex> vertices, Vector2 contentSize)
    {
        gpuVertices.Clear();
        batches.Clear();
        batchStarts.Clear();

        float scaleX = 2f / contentSize.X;
        float scaleY = 2f / contentSize.Y;

        IResourceSet current = null;
        bool started = false;

        foreach (var v in vertices)
        {
            var rs = v.ResourceSet ?? whiteResourceSet;

            if (!started || !ReferenceEquals(rs, current))
            {
                batches.Add(rs);
                batchStarts.Add(gpuVertices.Count);
                current = rs;
                started = true;
            }

            gpuVertices.Add(
                new GpuVertex
                {
                    Position = new Vector2(
                        v.Position.X * scaleX - 1f,
                        1f - v.Position.Y * scaleY
                    ),
                    Color = v.Color,
                    UV = v.UV,
                }
            );
        }
    }

    private void DrawBatches()
    {
        int count = gpuVertices.Count;

        for (int b = 0; b < batches.Count; b++)
        {
            int begin = batchStarts[b];
            int end = b + 1 < batchStarts.Count ? batchStarts[b + 1] : count;
            int num = end - begin;
            num -= num % 3;
            if (num <= 0)
                continue;

            commandList.SetGraphicsResourceSet(0, batches[b]);
            commandList.Draw((uint)num, 1, (uint)begin, 0);
        }
    }

    private void EnsureVertexBuffer()
    {
        uint required = (uint)(gpuVertices.Count * VertexSizeInBytes);

        if (vertexBuffer != null && vertexBuffer.SizeInBytes >= required)
            return;

        Release(vertexBuffer);
        vertexBuffer = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = required,
                Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
            }
        );
    }

    private void WriteQuad(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 pixelSize,
        float opacity
    )
    {
        if (materialSet == null || opacity <= 0f || pixelSize.X <= 0f || pixelSize.Y <= 0f)
            return;

        var color = new RgbaFloat(1f, 1f, 1f, opacity);

        // 纹理是窗口大小，内容只画在左上角的 renderSize 区域里，
        // 所以 UV 上限不是 1，而是两者之比。
        Vector2 uvMax = new(
            materialRenderSize.X / MathF.Max(materialTargetSize.X, 1f),
            materialRenderSize.Y / MathF.Max(materialTargetSize.Y, 1f)
        );

        // 离屏目标里 UI 顶部对应纹理 v=0（NDC y=+1），采样时不需要 V 翻转。
        var topLeft = new Vertex(
            Vector2.Transform(Vector2.Zero, transform),
            color,
            new Vector2(0f, 0f),
            materialSet
        );
        var topRight = new Vertex(
            Vector2.Transform(new Vector2(pixelSize.X, 0f), transform),
            color,
            new Vector2(uvMax.X, 0f),
            materialSet
        );
        var bottomLeft = new Vertex(
            Vector2.Transform(new Vector2(0f, pixelSize.Y), transform),
            color,
            new Vector2(0f, uvMax.Y),
            materialSet
        );
        var bottomRight = new Vertex(
            Vector2.Transform(pixelSize, transform),
            color,
            new Vector2(uvMax.X, uvMax.Y),
            materialSet
        );

        arena.Quad(topLeft, topRight, bottomLeft, bottomRight);
    }

    /// <summary>
    /// 释放 GPU 资源。优先交给设备的延迟释放：容器可能在主 pass 还在采样
    /// 材质的帧里被销毁，直接 Dispose 是未定义行为。
    /// </summary>
    private void Release(IDisposable resource)
    {
        if (resource is null)
            return;

        try
        {
            device.DisposeWhenIdle(resource);
        }
        catch (Exception ex)
        {
            Log.Warning(
                $"[UI] ShaderContainer '{Name ?? GetType().Name}' deferred dispose failed, "
                    + $"falling back to immediate: {ex.Message}"
            );
            resource.Dispose();
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        Release(materialSet);
        Release(materialUniformSet);
        Release(materialBuffer);
        Release(materialLayout);
        Release(shaderHintLayout);
        Release(materialTarget);
        Release(commandList);
        Release(vertexBuffer);
        Release(pipeline);
        Release(fragmentShader);
        Release(vertexShader);

        materialSet = null;
        materialUniformSet = null;
        materialBuffer = null;
        materialLayout = null;
        shaderHintLayout = null;
        materialTarget = null;
        commandList = null;
        vertexBuffer = null;
        pipeline = null;
        fragmentShader = null;
        vertexShader = null;

        scratchVertices.Clear();
        gpuVertices.Clear();
        batches.Clear();
        batchStarts.Clear();

        base.Dispose();
    }
}
