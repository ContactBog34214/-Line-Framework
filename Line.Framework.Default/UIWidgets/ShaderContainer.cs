using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;
using TedToolkit.Annotations.Maintenance;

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
/// <b>交换链</b>：默认两个槽位。重渲写入下一个槽位并提交，当前帧继续呈现
/// 上一个槽位；新槽位要等它那次提交的 <see cref="IGraphicsFence"/> 完成
/// 之后才被提升为呈现目标（后端不支持 fence 时退回“下一帧”假设）。
/// <c>MaterialBufferCount = 1</c> 或 <c>ImmediateMode</c> 时本帧同步等待
/// 材质完成后再呈现。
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
/// <item>材质 pass 与主 pass 提交在同一条队列上：交换链与 fence 解决的是
///       “何时呈现已完成的结果”，不是 GPU 层面的并行执行。真正的并发渲染
///       需要多个队列与跨队列同步，当前抽象层和两个后端都不提供；现阶段
///       能省掉的是“必须在本帧内完成”的 CPU 侧耦合与未完成帧的等待。</item>
/// <item>材质参数只有一个 std140 UBO：片元着色器用
///       <c>layout(set = 1, binding = 0, std140)</c> 声明，通过
///       <see cref="SetUniforms"/> 整块更新，暂时不做按字段增量更新。</item>
/// <item>裁剪分两层：材质 pass 只用<b>容器自己的裁剪</b>（局部空间，稳定，
///       随容器一起旋转）；<b>祖级裁剪</b>由合成 quad 在屏幕空间完成。
///       祖先窗口在旋转容器的局部空间里会反向旋转，若拿它重裁材质，
///       旋转动画会每帧触发一次整张材质重绘 —— 视觉上也不会更准确，
///       因为 quad 那一步已经裁到祖先边界了。</item>
/// <item>着色器固定接收框架的 32 字节顶点布局（位置 / 颜色 / UV），
///       顶点位置在 CPU 端已转成 NDC。</item>
/// </list>
/// </para>
/// </summary>
public class ShaderContainer : UIContainer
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
    private readonly int materialBufferCount;

    /// <summary>即时模式：不延迟呈现，本帧渲染完立即使用。</summary>
    private readonly bool immediateMode;

    // ---- 材质参数（帧间共享，UI 线程写入 / 渲染线程消费） ----
    private readonly object uniformLock = new();
    private byte[] uniformData;

    /// <summary>材质参数版本号，每次 <see cref="SetUniforms"/> 自增。</summary>
    private long uniformVersion;

    /// <summary>最近一次材质渲染实际写进槽位 UBO 的版本（在 <see cref="uniformLock"/> 下访问）。</summary>
    private long lastRenderedUniformVersion;
    private IResourceLayout materialLayout;

    /// <summary>仅用于 SDL3 创建着色器时统计资源数量的合并布局。</summary>
    private IResourceLayout shaderHintLayout;

    // ---- 材质资源（首次 Compose 时创建） ----
    private IShader vertexShader;
    private IShader fragmentShader;
    private IPipeline pipeline;
    private ICommandList commandList;
    private IDeviceBuffer vertexBuffer;

    /// <summary>
    /// 材质交换链。每个槽位有自己的颜色目标与参数 UBO，
    /// 这样“正在呈现的材质”不会被本帧的新渲染覆盖 / 改参数。
    /// </summary>
    private sealed class MaterialSlot
    {
        public IRenderTarget Target;
        public IResourceSet TextureSet;
        public IDeviceBuffer UniformBuffer;
        public IResourceSet UniformSet;

        /// <summary>该槽位 UBO 里实际是哪个参数版本（<c>-1</c> = 还没写过）。</summary>
        public long UniformVersion = -1;

        /// <summary>该槽位最近一次材质 pass 的完成信号（后端支持时为非空）。</summary>
        public IGraphicsFence Fence;
    }

    private MaterialSlot[] slots = [];

    /// <summary>下一次材质渲染写入的槽位。</summary>
    private int writeIndex;

    /// <summary>最近一次已提交、等待下一帧呈现的槽位（-1 = 无）。</summary>
    private int pendingIndex = -1;

    /// <summary>当前合成 quad 采样的槽位（-1 = 还没有可用材质）。</summary>
    private int presentedIndex = -1;

    private MaterialSlot presentedSlot;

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

    /// <summary>合成 quad 的几何裁剪。</summary>
    private readonly VertexClipper quadClipper = new();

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
    /// <param name="materialBufferCount">
    /// 材质交换链槽位数（最低 1，默认 2）。
    /// <para>
    /// 1 = 本帧渲染、本帧呈现；大于 1 时先呈现上一帧已经渲染好的材质，
    /// 新材质在后台排进队列，因此内容会晚一帧生效（但不会阻塞合成）。
    /// </para>
    /// </param>
    /// <param name="immediateMode">
    /// 即时模式：忽略 <see cref="MaterialBufferCount"/> 的延迟呈现，
    /// 每次重渲都在本帧直接使用新材质。
    /// </param>
    public ShaderContainer(
        IGraphicsDevice device,
        IResourceLayout quadLayout,
        IResourceSet whiteResourceSet,
        string vertexShaderSource,
        string fragmentShaderSource,
        Func<Vector2> uiSizeProvider = null,
        int materialUniformBytes = 0,
        int materialBufferCount = 2,
        bool immediateMode = false
    )
    {
        if (materialUniformBytes < 0)
            throw new ArgumentOutOfRangeException(
                nameof(materialUniformBytes),
                "Material uniform size cannot be negative."
            );
        if (materialBufferCount < 1)
            throw new ArgumentOutOfRangeException(
                nameof(materialBufferCount),
                "Material buffer count must be at least 1."
            );

        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.quadLayout = quadLayout ?? throw new ArgumentNullException(nameof(quadLayout));
        this.whiteResourceSet =
            whiteResourceSet ?? throw new ArgumentNullException(nameof(whiteResourceSet));
        this.uiSizeProvider = uiSizeProvider;
        this.materialUniformBytes = materialUniformBytes;
        this.materialBufferCount = materialBufferCount;
        this.immediateMode = immediateMode;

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

    /// <summary>材质交换链槽位数（1..N）。</summary>
    public int MaterialBufferCount => materialBufferCount;

    /// <summary>
    /// 即时模式：开启后不延迟呈现，重渲结果当帧生效。
    /// 构造后不可变 —— 切换会重建整条交换链，跨线程改不安全。
    /// </summary>
    public bool ImmediateMode => immediateMode;

    /// <summary>本帧实际生效的槽位数：即时模式不需要延迟，只留一张。</summary>
    private int EffectiveSlotCount => immediateMode ? 1 : materialBufferCount;

    /// <summary>
    /// 更新材质参数（std140 布局的原始字节）。
    /// <para>
    /// 可以在 UI 线程每帧调用：数据拷进内部缓冲并标脏，真正的
    /// GPU 写入发生在下一次材质渲染的渲染线程上。长度必须与
    /// <see cref="MaterialUniformSizeInBytes"/> 完全一致 ——
    /// 允许短写会让未覆盖的尾部保留上一帧的旧值，这类 bug 很难察觉。
    /// </para>
    /// </summary>
    [TechnicalDebt(
        TechnicalDebtKind.PERFORMANCE,
        "材质参数只有单个 std140 UBO，SetUniforms 整块更新，不做按字段增量更新。",
        RemoveWhen = "材质参数字段频繁变化、整块上传成为性能瓶颈时。"
    )]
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
            uniformVersion++;
        }
    }

    /// <inheritdoc/>
    public override (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f,
        UIClipRegion inheritedClip = default
    )
    {
        lock (FrameworkSync.Gate)
            return ComposeCore(arena, transform, size, opacity, frame, inheritedScale, inheritedClip);
    }

    private (int start, int count) ComposeCore(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale,
        UIClipRegion inheritedClip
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

            // 先让上一帧的成品上屏，再决定本帧要不要渲新的。
            PromotePresentation();

            // 材质 pass 只使用容器自己的裁剪（在局部空间里由 ComposeContent
            // 的 UIClipItem 完成，稳定、不随自身旋转变化）。祖级裁剪交给
            // 合成 quad：否则祖先窗口在旋转容器局部空间里会反向旋转，
            // 每帧都要重裁材质。
            if (inheritedClip.IsEmpty)
            {
                // 完全在祖级裁剪区外：本帧没有可见内容，保持已有材质不动。
                LastFrameRendered = false;
            }
            else if (NeedsMaterialRefresh(size, scale))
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

            WriteQuad(arena, transform, pixelSize, groupOpacity, inheritedClip);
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
        // 先给子树里「内容来自异步源」的控件一个标脏的机会（视频换帧、音频状态变化…），
        // 否则「内容没变 → 不 Compose → 子项发现不了新帧 → 内容永远不变」。
        PollSubtreeContentDirty();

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
                if (uniformVersion != lastRenderedUniformVersion)
                    return true;
            }
        }

        // 子控件可能因为资源未就绪（字体没到、纹理还没上传）而拒绝缓存并
        // 留下 Refresh=true。这个状态不体现在 ContentVersion 上，如果只比较
        // 版本戳，材质会永远保留那一帧的空白结果。发现未完成就一直重试。
        if (HasPendingContent(this))
            return true;

        long stamp = ComputeSubtreeStamp(this);
        if (stamp != lastContentStamp)
            return true;

        return false;
    }

    /// <summary>子树里是否有控件请求重建内容（含资源未就绪的自动重试）。</summary>
    private static bool HasPendingContent(UIContainer container)
    {
        foreach (var child in container.Children)
        {
            if (child.Refresh)
                return true;

            if (child is UIContainer childContainer && HasPendingContent(childContainer))
                return true;
        }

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
        // 容器**自身**的内容（_selfView）同样参与材质，必须纳入戳：
        // 派生容器（例如 PerformanceChart）就是靠覆盖 BuildContent 画图的，
        // 只比较子树会让「自身内容变了、材质却不重渲」。
        long hash = 17;
        hash = unchecked(hash * 31 + container.ContentVersion);
        hash = unchecked(hash * 31 + (container.Refresh ? 1 : 0));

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
        // 容器自己的 UIClipItem 会在这个 ComposeContent 里以局部坐标生效。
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

        // 材质参数：单独的片元阶段资源布局，在管线里排在 slot 1。
        // 与纹理布局分开是为了两个后端都能按「一个 set = 一个布局」绑定：
        // Veldrid 用 ResourceLayouts 下标当 set 号，SDL3 按资源种类重映射。
        // 交换链槽位的 UBO 都按这个布局创建，所以必须先于槽位。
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
        }

        int slotCount = EffectiveSlotCount;
        bool sizeChanged =
            materialTargetSize.X != width || materialTargetSize.Y != height;

        if (slots.Length != slotCount || sizeChanged)
        {
            ReleaseSlots();

            slots = new MaterialSlot[slotCount];
            for (int i = 0; i < slotCount; i++)
                slots[i] = CreateSlot(width, height);

            writeIndex = 0;
            pendingIndex = -1;
            presentedIndex = -1;
            presentedSlot = null;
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
            Outputs = slots[0].Target.OutputFormat,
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
        if (slots.Length > 0)
        {
            width = Math.Max(width, (uint)materialTargetSize.X);
            height = Math.Max(height, (uint)materialTargetSize.Y);
        }

        return (width, height);
    }

    /// <summary>创建一个交换链槽位：颜色目标 + 采样集 +（可选）参数 UBO。</summary>
    private MaterialSlot CreateSlot(uint width, uint height)
    {
        var target = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = width,
                Height = height,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );

        var slot = new MaterialSlot
        {
            Target = target,
            TextureSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = quadLayout,
                    Texture = target.ColorTextures[0],
                }
            ),
        };

        if (materialLayout != null)
        {
            slot.UniformBuffer = device.ResourceFactory.CreateBuffer(
                new BufferCreateInfo
                {
                    SizeInBytes = (uint)materialUniformBytes,
                    Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
                }
            );
            slot.UniformSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = materialLayout,
                    Bindings = [ResourceBinding.FromBuffer(slot.UniformBuffer)],
                }
            );
        }

        return slot;
    }

    /// <summary>
    /// 丢弃整条交换链。槽位可能仍被在途的主 pass 采样，
    /// 所以统一走设备的延迟释放。
    /// </summary>
    private void ReleaseSlots()
    {
        foreach (var slot in slots)
        {
            if (slot.Fence != null)
            {
                try
                {
                    slot.Fence.Wait();
                    slot.Fence.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        $"[UI] ShaderContainer '{Name ?? GetType().Name}' fence release failed: {ex.Message}"
                    );
                }

                slot.Fence = null;
            }

            Release(slot.UniformSet);
            Release(slot.UniformBuffer);
            Release(slot.TextureSet);
            Release(slot.Target);
        }

        slots = [];
        writeIndex = 0;
        pendingIndex = -1;
        presentedIndex = -1;
        presentedSlot = null;
    }

    private void RenderScratch(Vector2 pixelSize)
    {
        // 顶点坐标是“容器局部 UI 像素”，映射到 NDC 时用容器内容尺寸；
        // 视口再把它缩放到材质里实际占用的 renderSize（可能为了适配窗口而缩小）。
        BuildGpuVertices(CollectionsMarshal.AsSpan(scratchVertices), pixelSize);

        var slot = slots[writeIndex];

        // 复用槽位前确认上一次使用它的材质 pass 已经完成 —— 环形轮转下通常
        // 早已 signaled，这里只是防止极慢帧 / 大量积压时覆盖在途目标。
        if (slot.Fence != null)
        {
            if (!slot.Fence.IsSignaled)
                slot.Fence.Wait();

            slot.Fence.Dispose();
            slot.Fence = null;
        }

        // 参数在 UI 线程写入、渲染线程消费，这里一次性转成该槽位的 GPU 缓冲。
        // 每个槽位有自己的 UBO，正在呈现的材质不会被本帧的参数覆盖。
        //
        // <b>必须按槽位记录版本</b>：轮转到另一个槽位时，它的 UBO 可能还是
        // 上一次渲染时的旧数据。只在本帧“有新参数”时才写会让复用槽位
        // 拿到过期的参数。
        if (slot.UniformBuffer != null)
        {
            lock (uniformLock)
            {
                if (slot.UniformVersion != uniformVersion)
                {
                    slot.UniformBuffer.Update(0, uniformData);
                    slot.UniformVersion = uniformVersion;
                }

                // 记录“已渲染到哪个版本”。必须在锁内、取当前值：
                // 若 SetUniforms 在这之后发生，版本号会再次不同，
                // 下一帧会重渲（而不是丢更新）。
                lastRenderedUniformVersion = uniformVersion;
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
            commandList.SetRenderTarget(slot.Target);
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

                if (slot.UniformSet != null)
                    commandList.SetGraphicsResourceSet(1, slot.UniformSet);

                commandList.SetVertexBuffer(0, vertexBuffer);
                DrawBatches();
            }
        }

        // 提交并取得完成信号（后端不支持时退回普通提交）。
        IGraphicsFence fence = null;
        if (device is IGraphicsDeviceFences fences)
            fence = fences.SubmitCommandsAndAcquireFence(commandList);
        else
            device.SubmitCommands(commandList);

        slot.Fence = fence;

        // ---- 交换链推进 ----
        // N>1 时本帧不采样刚提交的结果：把它留到 fence 完成后的下一次
        // Compose 才呈现（见 PromotePresentation）。
        pendingIndex = writeIndex;

        bool presentNow = immediateMode || slots.Length == 1 || presentedIndex < 0;
        if (presentNow)
        {
            // 立即模式 / 单缓冲的语义是“渲染完毕才呈现”，有 fence 就实等；
            // 没有 fence 时只能依赖同队列的提交顺序。
            if (fence != null)
                fence.Wait();

            presentedIndex = writeIndex;
            presentedSlot = slots[presentedIndex];
        }

        writeIndex = (writeIndex + 1) % slots.Length;
    }

    /// <summary>
    /// 把上一帧已提交的材质提升为当前呈现目标。
    /// <para>
    /// 必须在每次 <c>Compose</c> 都调用，而不是只在重渲时调用：
    /// 内容停止变化后不会再触发重渲，但“新材质晚一帧生效”这件事
    /// 仍需要下一帧来完成，否则画面会永远停在旧材质上。
    /// </para>
    /// </summary>
    private void PromotePresentation()
    {
        if (immediateMode || slots.Length <= 1 || pendingIndex < 0)
            return;
        if (pendingIndex == presentedIndex)
            return;

        // 有 fence 时以「上一次材质 pass 真的完成」为准，而不是假设
        // “提交过一帧就肯定好了”。没完成就继续呈现旧材质。
        var fence = slots[pendingIndex].Fence;
        if (fence != null && !fence.IsSignaled)
            return;

        presentedIndex = pendingIndex;
        presentedSlot = slots[presentedIndex];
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
        float opacity,
        in UIClipRegion inheritedClip
    )
    {
        var textureSet = presentedSlot?.TextureSet;
        if (textureSet == null || opacity <= 0f || pixelSize.X <= 0f || pixelSize.Y <= 0f)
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
            textureSet
        );
        var topRight = new Vertex(
            Vector2.Transform(new Vector2(pixelSize.X, 0f), transform),
            color,
            new Vector2(uvMax.X, 0f),
            textureSet
        );
        var bottomLeft = new Vertex(
            Vector2.Transform(new Vector2(0f, pixelSize.Y), transform),
            color,
            new Vector2(0f, uvMax.Y),
            textureSet
        );
        var bottomRight = new Vertex(
            Vector2.Transform(pixelSize, transform),
            color,
            new Vector2(uvMax.X, uvMax.Y),
            textureSet
        );

        // 祖级裁剪：quad 是离屏容器的唯一绘制输出，必须在这里做几何裁剪，
        // 否则整块材质会盖出父容器的裁剪边界。裁剪区已经由父容器换算到
        // 屏幕空间（多层裁剪已求交成凸多边形），quad 顶点也在这个空间。
        if (!inheritedClip.HasClip)
        {
            arena.Quad(topLeft, topRight, bottomLeft, bottomRight);
            return;
        }

        if (inheritedClip.IsEmpty)
            return;

        var clipPolygon = inheritedClip.Points;
        quadClipper.ClipAndEmit(clipPolygon, topLeft, topRight, bottomLeft, arena);
        quadClipper.ClipAndEmit(clipPolygon, topRight, bottomLeft, bottomRight, arena);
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
        ReleaseSlots();
        Release(materialLayout);
        Release(shaderHintLayout);
        Release(commandList);
        Release(vertexBuffer);
        Release(pipeline);
        Release(fragmentShader);
        Release(vertexShader);

        materialLayout = null;
        shaderHintLayout = null;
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
