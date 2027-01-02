using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Graphics.Filters;
using Line.Framework.Types;
using Line.Framework.UI;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 滤镜容器：把子树（例如一个 <see cref="VideoPlayer"/>）画到一张离屏材质上，
/// 再把这张材质喂给 <see cref="Filters"/>（纹理滤镜管线）处理，最后把结果作为一个 quad
/// 合成回父容器。
/// <para>
/// <b>何时重画</b>：与 <see cref="ShaderContainer"/> 同一套脏判定 —— 只有内容真的变了
/// （子树 <c>ContentVersion</c> / <c>LayoutDirty</c> / 自身尺寸 / 缩放 / <c>Refresh</c>）
/// 才重画子树；只改滤镜参数或增删滤镜时子树不重画，只从被改的那一级开始重跑滤镜
/// （见 <see cref="TextureFilterPipeline"/> 的按级缓存）。
/// </para>
/// <para>
/// <b>CanScale</b>：<c>true</c>（继承自 <see cref="UIContainer"/>）。缩放时按「布局尺寸 × 累积缩放」
/// 重新画出离屏材质（不是把旧纹理拉伸）。
/// </para>
/// <para>
/// <b>线程</b>：GPU 资源全部在渲染线程上惰性创建（首次 <c>Compose</c>）。
/// </para>
/// </summary>
public class FilterContainer : UIContainer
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
    private readonly VertexClipper quadClipper = new();

    private readonly List<Vertex> scratchVertices = [];
    private readonly ArenaWriter scratchArena;
    private readonly List<GpuVertex> gpuVertices = [];
    private readonly List<IResourceSet> batches = [];
    private readonly List<int> batchStarts = [];

    /// <summary>纹理滤镜管线：往里加滤镜（例如 <see cref="GaussianBlurFilter"/>）。</summary>
    public TextureFilterPipeline Filters { get; } = new();

    /// <summary>缩放时按新尺寸重画离屏材质。</summary>
    public override bool CanScale => true;

    /// <summary>上一次 Compose 是否重画了子树内容（诊断用）。</summary>
    public bool LastFrameRendered { get; private set; }

    public FilterContainer(IGraphicsDevice device, IResourceLayout quadLayout, IResourceSet whiteResourceSet)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.quadLayout = quadLayout ?? throw new ArgumentNullException(nameof(quadLayout));
        this.whiteResourceSet = whiteResourceSet ?? throw new ArgumentNullException(nameof(whiteResourceSet));
        scratchArena = new ArenaWriter(scratchVertices);
    }

    // ---- 离屏内容目标与管线 ----
    private IShader vertexShader;
    private IShader fragmentShader;
    private IPipeline pipeline;
    private ICommandList commandList;
    private IDeviceBuffer vertexBuffer;
    private IRenderTarget contentTarget;
    private IGraphicsFence lastFence;
    private uint targetWidth;
    private uint targetHeight;
    private Vector2 contentSize;

    // 采样最终纹理用的 resource set（按纹理引用缓存）
    private ITexture sampledTexture;
    private IResourceSet sampledSet;

    // 内容缓存状态
    private bool hasContent;
    private Vector2 lastSize;
    private float lastScale;
    private long lastContentStamp;

    /// <summary>内容版本：子树重画一次就 +1（喂给滤镜管线判断「输入是不是新的」）。</summary>
    private long contentVersion;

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
                LastFrameRendered = false;
                arena.Rewind(start);
                return (start, 0);
            }

            float scale = inheritedScale * EffectiveScale;
            Vector2 pixelSize = size * scale;

            if (inheritedClip.IsEmpty)
            {
                // 完全在祖级裁剪区外：本帧没有可见内容，保持已有材质不动
                LastFrameRendered = false;
            }
            else if (NeedsContentRefresh(size, scale))
            {
                LastFrameRendered = true;
                RefreshContent(size, pixelSize, frame, inheritedScale);
            }
            else
            {
                LastFrameRendered = false;
            }

            // 样式：组透明度只在合成时乘一次，所以淡入淡出不用重画内容
            float groupOpacity = Math.Clamp(
                opacity * Math.Clamp(Opacity.Value, 0f, 1f),
                0f,
                1f
            );

            // 滤镜管线：内容没变也能每帧调（缓存命中时只是比较引用/版本）；
            // 改了滤镜或参数就从被改的那一级开始重跑。
            ITexture finalTexture = null;
            if (hasContent)
            {
                finalTexture = Filters.Count > 0
                    ? Filters.Apply(device, contentTarget.ColorTextures[0], contentVersion)
                    : contentTarget.ColorTextures[0];

            }

            WriteQuad(arena, transform, pixelSize, groupOpacity, inheritedClip, finalTexture);
        }
        catch (Exception ex)
        {
            arena.Rewind(start);
            Log.Error($"[UI] FilterContainer '{Name ?? GetType().Name}' compose failed: {ex}");
        }

        return (start, arena.Count - start);
    }

    private bool NeedsContentRefresh(Vector2 size, float scale)
    {
        // 先给子树里「内容来自异步源」的控件一个标脏的机会（视频换帧、音频状态变化…），
        // 否则「内容没变 → 不 Compose → 子项发现不了新帧 → 内容永远不变」。
        PollSubtreeContentDirty();

        if (!hasContent)
            return true;
        if (LayoutDirty || size != lastSize || !scale.Equals(lastScale))
            return true;
        if (HasPendingContent(this))
            return true;
        return ComputeSubtreeStamp(this) != lastContentStamp;
    }

    /// <summary>子树里是否有控件在等资源就绪（每帧重试）。</summary>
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

    /// <summary>子树内容版本戳（自身内容 + 每个子项的 ContentVersion / 子容器 LayoutDirty）。</summary>
    private static long ComputeSubtreeStamp(UIContainer container)
    {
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

    // ------------------------------------------------------------------ 内容重画

    private void RefreshContent(Vector2 size, Vector2 pixelSize, int frame, float inheritedScale)
    {
        if (pixelSize.X <= 0f || pixelSize.Y <= 0f)
            return;

        EnsureResources(pixelSize);

        // 子项在「容器左上角为原点」的局部空间里合成；单位变换让顶点落在 0..pixelSize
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

        RenderContent(pixelSize);

        hasContent = true;
        lastSize = size;
        lastScale = inheritedScale * EffectiveScale;
        lastContentStamp = ComputeSubtreeStamp(this);
        contentVersion++;
    }

    private void EnsureResources(Vector2 pixelSize)
    {
        uint w = (uint)MathF.Max(1f, MathF.Ceiling(pixelSize.X));
        uint h = (uint)MathF.Max(1f, MathF.Ceiling(pixelSize.Y));

        if (contentTarget == null || targetWidth != w || targetHeight != h)
        {
            Release(contentTarget);
            contentTarget = device.ResourceFactory.CreateRenderTarget(
                new RenderTargetCreateInfo
                {
                    Width = w,
                    Height = h,
                    ColorFormats = [PixelFormat.R8G8B8A8UNorm],
                }
            );
            targetWidth = w;
            targetHeight = h;

            // 尺寸变了：采样旧纹理的 resource set 也要作废
            if (sampledSet != null)
                Release(sampledSet);
            sampledSet = null;
            sampledTexture = null;
        }

        contentSize = pixelSize;

        if (pipeline != null)
            return;

        vertexShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(VertexCode),
                EntryPoint = "main",
                ResourceLayout = null,
            }
        );
        fragmentShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(FragmentCode),
                EntryPoint = "main",
                ResourceLayout = quadLayout,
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

        pipeline = device.ResourceFactory.CreatePipeline(
            new()
            {
                Mode = Boxer.Box<PipelineCreateInfo.IExtraCreateInfo, GraphicsDescription>(new GraphicsDescription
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
                    ShaderSet = new() { VertexLayouts = [vertexLayout], Shaders = [vertexShader, fragmentShader] },
                    Outputs = contentTarget.OutputFormat,
                    BlendState = BlendStateDescription.SingleAlphaBlend,
                }),
                ResourceLayouts = [quadLayout],
            }
        );
    }

    private void RenderContent(Vector2 pixelSize)
    {
        BuildGpuVertices(CollectionsMarshal.AsSpan(scratchVertices), pixelSize);
        bool hasGeometry = gpuVertices.Count > 0;

        // 上一次的离屏 pass 可能还没跑完（它在采样自己那张纹理？不采样，但会写 contentTarget）：
        // 复用前先等它结束，避免和本帧的写入打架。
        if (lastFence != null)
        {
            if (!lastFence.IsSignaled)
                lastFence.Wait();
            lastFence.Dispose();
            lastFence = null;
        }

        if (hasGeometry)
        {
            EnsureVertexBuffer();
            var span = CollectionsMarshal.AsSpan(gpuVertices);
            vertexBuffer.Update(0, MemoryMarshal.AsBytes(span));
        }

        commandList ??= device.ResourceFactory.CreateCommandList("FilterContainer");

        using (commandList.Record())
        {
            commandList.SetRenderTarget(contentTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));

            if (hasGeometry)
            {
                commandList.SetPipeline(pipeline);
                commandList.SetViewport(0f, 0f, targetWidth, targetHeight);
                commandList.SetVertexBuffer(0, vertexBuffer);
                DrawBatches();
            }
        }

        if (device is IGraphicsDeviceFences fences)
            lastFence = fences.SubmitCommandsAndAcquireFence(commandList);
        else
            device.SubmitCommands(commandList);

    }

    private void BuildGpuVertices(ReadOnlySpan<Vertex> vertices, Vector2 size)
    {
        gpuVertices.Clear();
        batches.Clear();
        batchStarts.Clear();

        float scaleX = 2f / MathF.Max(size.X, 1e-4f);
        float scaleY = 2f / MathF.Max(size.Y, 1e-4f);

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
                    Position = new Vector2(v.Position.X * scaleX - 1f, 1f - v.Position.Y * scaleY),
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

    // ------------------------------------------------------------------ 合成 quad

    private void WriteQuad(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 pixelSize,
        float opacity,
        in UIClipRegion inheritedClip,
        ITexture texture
    )
    {
        if (texture == null || opacity <= 0f || pixelSize.X <= 0f || pixelSize.Y <= 0f)
            return;

        // 采样最终纹理的 resource set（纹理换了就重建；按引用缓存）
        if (!ReferenceEquals(sampledTexture, texture))
        {
            if (sampledSet != null)
                Release(sampledSet);
            sampledSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo { Layout = quadLayout, Texture = texture }
            );
            sampledTexture = texture;
        }

        var color = new RgbaFloat(1f, 1f, 1f, opacity);
        var topLeft = new Vertex(Vector2.Transform(Vector2.Zero, transform), color, new Vector2(0f, 0f), sampledSet);
        var topRight = new Vertex(
            Vector2.Transform(new Vector2(pixelSize.X, 0f), transform),
            color,
            new Vector2(1f, 0f),
            sampledSet
        );
        var bottomLeft = new Vertex(
            Vector2.Transform(new Vector2(0f, pixelSize.Y), transform),
            color,
            new Vector2(0f, 1f),
            sampledSet
        );
        var bottomRight = new Vertex(
            Vector2.Transform(pixelSize, transform),
            color,
            new Vector2(1f, 1f),
            sampledSet
        );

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
                $"[UI] FilterContainer '{Name ?? GetType().Name}' deferred dispose failed, "
                    + $"falling back to immediate: {ex.Message}"
            );
            resource.Dispose();
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        if (lastFence != null)
        {
            try
            {
                lastFence.Wait();
            }
            catch
            {
                // 忽略
            }
            lastFence.Dispose();
            lastFence = null;
        }

        Filters.Dispose();
        Release(sampledSet);
        Release(contentTarget);
        Release(commandList);
        Release(vertexBuffer);
        Release(pipeline);
        Release(fragmentShader);
        Release(vertexShader);

        sampledSet = null;
        sampledTexture = null;
        contentTarget = null;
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

    // ------------------------------------------------------------------ 着色器（子树 → 材质）

    /// <summary>直通：顶点位置已经是 NDC，颜色/UV 原样交给片元。</summary>
    private const string VertexCode = @"#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 2) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0.0, 1.0);
    fsin_Color = Color;
    fsin_UV = UV;
}";

    /// <summary>直通：直接采样子树纹理（白纹理 × 顶点色）。</summary>
    private const string FragmentCode = @"#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

void main()
{
    fsout_Color = texture(_texture, fsin_UV) * fsin_Color;
}";
}
