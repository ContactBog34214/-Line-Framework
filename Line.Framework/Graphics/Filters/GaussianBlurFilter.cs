using System.Runtime.InteropServices;
using System.Text;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Graphics.Filters;

/// <summary>
/// GPU 端的高斯模糊（可分离：先横向一遍、再纵向一遍，两次全屏绘制）。
/// <para>
/// <b>强度</b> = <see cref="Radius"/>：把采样偏移按半径缩放（单位像素）。
/// 半径越大越糊；改半径会把 <see cref="Version"/> +1，管线只从这一级开始重算。
/// </para>
/// <para>
/// 资源（着色器 / 管线 / 离屏目标 / 命令列表）在第一次 <see cref="Apply"/> 时惰性创建，
/// 之后按输入尺寸复用；必须在渲染线程上调用。
/// </para>
/// </summary>
public sealed class GaussianBlurFilter : ITextureFilter
{
    public string Name => "GaussianBlur";

    private volatile bool enabled = true;

    public bool Enabled
    {
        get => enabled;
        set => enabled = value;
    }

    private float radius = 1f;

    /// <summary>模糊半径（像素，0 = 不模糊）。改它会 Version +1（从这一级重算）。</summary>
    public float Radius
    {
        get => radius;
        set
        {
            float v = Math.Clamp(value, 0f, 256f);
            if (Math.Abs(v - radius) < 1e-6f)
                return;
            radius = v;
            Version++;
        }
    }

    public long Version { get; private set; }

    public GaussianBlurFilter(float radius = 1f)
    {
        this.radius = Math.Clamp(radius, 0f, 256f);
    }

    // ------------------------------------------------------------------ GPU 资源（惰性创建）

    private const int VertexStride = 8; // vec2 Position

    /// <summary>上次用过的设备（Dispose 时用它做延迟释放；GPU 可能还在跑上一帧的模糊）。</summary>
    private IGraphicsDevice device;

    private IResourceLayout textureLayout; // set 0：被采样的纹理
    private IResourceLayout uniformLayout; // set 1：模糊参数 UBO
    private IResourceLayout shaderHintLayout; // 合并：给 SDL3 创建着色器时统计资源用
    private IShader vertexShader;
    private IShader fragmentShader;
    private IPipeline pipeline;
    private ICommandList commandList;
    private IDeviceBuffer vertexBuffer;
    private IDeviceBuffer horizontalUbo;
    private IDeviceBuffer verticalUbo;
    private IResourceSet horizontalSet;
    private IResourceSet verticalSet;

    // 两级离屏目标：rtA 收横向结果，rtB 是最终输出（返回给调用方采样）
    private IRenderTarget rtA;
    private IRenderTarget rtB;
    private IResourceSet rtASampleSet;
    private IGraphicsFence lastFence;

    // 输入纹理 → 采样集（按纹理引用缓存，避免每次都建）
    private ITexture cachedInput;
    private IResourceSet cachedInputSet;

    private uint width;
    private uint height;
    private PixelFormat format;

    public ITexture Apply(IGraphicsDevice device, ITexture input)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(input);

        this.device = device;
        EnsurePipeline(device);

        if (rtA == null || width != input.Width || height != input.Height || format != input.Format)
            CreateTargets(device, input.Width, input.Height, input.Format);

        // 上一帧的模糊可能还在 GPU 上跑（它正采样 rtA / 写 rtB）：
        // 复用之前等它完成，避免读写竞争。
        if (lastFence != null)
        {
            if (!lastFence.IsSignaled)
                lastFence.Wait();
            lastFence.Dispose();
            lastFence = null;
        }

        if (!ReferenceEquals(cachedInput, input))
        {
            if (cachedInputSet != null)
                device.DisposeWhenIdle(cachedInputSet);
            cachedInputSet = device.ResourceFactory.CreateResourceSet(
                new ResourceSetCreateInfo { Layout = textureLayout, Texture = input }
            );
            cachedInput = input;
        }

        float r = radius;
        float texelX = r > 0f ? r / MathF.Max(1f, input.Width) : 0f;
        float texelY = r > 0f ? r / MathF.Max(1f, input.Height) : 0f;
        WriteStep(horizontalUbo, texelX, 0f);
        WriteStep(verticalUbo, 0f, texelY);

        commandList ??= device.ResourceFactory.CreateCommandList("GaussianBlur");

        using (commandList.Record())
        {
            // pass 1：横向 input → rtA
            commandList.SetRenderTarget(rtA);
            commandList.ClearColorTarget(0, new Types.RgbaFloat(0f, 0f, 0f, 0f));
            commandList.SetPipeline(pipeline);
            commandList.SetViewport(0f, 0f, width, height);
            commandList.SetGraphicsResourceSet(0, cachedInputSet);
            commandList.SetGraphicsResourceSet(1, horizontalSet);
            commandList.SetVertexBuffer(0, vertexBuffer);
            commandList.Draw(6, 1, 0, 0);

            // pass 2：纵向 rtA → rtB（最终输出）
            commandList.SetRenderTarget(rtB);
            commandList.ClearColorTarget(0, new Types.RgbaFloat(0f, 0f, 0f, 0f));
            commandList.SetPipeline(pipeline);
            commandList.SetViewport(0f, 0f, width, height);
            commandList.SetGraphicsResourceSet(0, rtASampleSet);
            commandList.SetGraphicsResourceSet(1, verticalSet);
            commandList.SetVertexBuffer(0, vertexBuffer);
            commandList.Draw(6, 1, 0, 0);
        }

        if (device is IGraphicsDeviceFences fences)
            lastFence = fences.SubmitCommandsAndAcquireFence(commandList);
        else
            device.SubmitCommands(commandList);

        return rtB.ColorTextures[0];
    }

    private static void WriteStep(IDeviceBuffer buffer, float x, float y)
    {
        // std140: vec4 TexelStep (16 字节)
        Span<float> data = stackalloc float[4];
        data[0] = x;
        data[1] = y;
        data[2] = 0f;
        data[3] = 0f;
        buffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    private void EnsurePipeline(IGraphicsDevice device)
    {
        if (pipeline != null)
            return;

        textureLayout = device.ResourceFactory.CreateResourceLayout(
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
                ],
            }
        );
        uniformLayout = device.ResourceFactory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Step",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = 16,
                    },
                ],
            }
        );
        // SDL3 创建着色器时要统计这个阶段的资源数量：给一份合并提示（sampler + UBO）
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
                        Name = "Step",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = 16,
                    },
                ],
            }
        );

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
                ResourceLayout = shaderHintLayout,
            }
        );

        vertexBuffer = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = (uint)(6 * VertexStride),
                Usage = BufferUsage.Vertex,
            }
        );
        // 全屏两个三角形（NDC 坐标）
        float[] verts =
        [
            -1f, +1f, // 左上
            +1f, +1f, // 右上
            -1f, -1f, // 左下
            +1f, +1f, // 右上
            +1f, -1f, // 右下
            -1f, -1f, // 左下
        ];
        vertexBuffer.Update(0, MemoryMarshal.AsBytes(verts.AsSpan()));

        horizontalUbo = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo { SizeInBytes = 16, Usage = BufferUsage.Uniform | BufferUsage.Dynamic }
        );
        verticalUbo = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo { SizeInBytes = 16, Usage = BufferUsage.Uniform | BufferUsage.Dynamic }
        );
        horizontalSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = uniformLayout,
                Bindings = [ResourceBinding.FromBuffer(horizontalUbo)],
            }
        );
        verticalSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = uniformLayout,
                Bindings = [ResourceBinding.FromBuffer(verticalUbo)],
            }
        );
    }

    private void CreateTargets(IGraphicsDevice device, uint w, uint h, PixelFormat fmt)
    {
        ReleaseTargets(device);

        // 离屏目标要能被采样（后面当输入用）→ 格式沿用输入的格式（不认识就退回 RGBA8）
        PixelFormat use = fmt is PixelFormat.R8G8B8A8UNorm or PixelFormat.B8G8R8A8UNorm
            ? fmt
            : PixelFormat.R8G8B8A8UNorm;

        rtA = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [use],
            }
        );
        rtB = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [use],
            }
        );
        rtASampleSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo { Layout = textureLayout, Texture = rtA.ColorTextures[0] }
        );

        width = w;
        height = h;
        format = use;

        // 管线按输出格式创建（两个目标格式相同）
        if (pipeline != null)
        {
            device.DisposeWhenIdle(pipeline);
            pipeline = null;
        }

        var vertexLayout = new VertexLayoutDescription
        {
            Attributes = [new() { Format = VertexFormat.Float2, Offset = 0 }],
            Stride = VertexStride,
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
                    },
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new() { VertexLayouts = [vertexLayout], Shaders = [vertexShader, fragmentShader] },
                    Outputs = rtA.OutputFormat,
                    BlendState = BlendStateDescription.SingleOverrideBlend,
                }),
                ResourceLayouts = [textureLayout, uniformLayout],
            }
        );
    }

    private void ReleaseTargets(IGraphicsDevice device)
    {
        if (device == null)
            return;
        if (rtASampleSet != null)
            device.DisposeWhenIdle(rtASampleSet);
        if (rtA != null)
            device.DisposeWhenIdle(rtA);
        if (rtB != null)
            device.DisposeWhenIdle(rtB);
        rtASampleSet = null;
        rtA = null;
        rtB = null;
    }

    public void Dispose()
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

        // 走设备的延迟释放：调用方（FilterContainer）释放时，上一帧的模糊可能还在 GPU 上跑。
        Release(rtA);
        Release(rtB);
        Release(rtASampleSet);
        Release(cachedInputSet);
        Release(horizontalSet);
        Release(verticalSet);
        Release(horizontalUbo);
        Release(verticalUbo);
        Release(vertexBuffer);
        Release(commandList);
        Release(pipeline);
        Release(fragmentShader);
        Release(vertexShader);
        Release(textureLayout);
        Release(uniformLayout);
        Release(shaderHintLayout);

        rtA = null;
        rtB = null;
        rtASampleSet = null;
        cachedInputSet = null;
        cachedInput = null;
        horizontalSet = null;
        verticalSet = null;
        horizontalUbo = null;
        verticalUbo = null;
        vertexBuffer = null;
        commandList = null;
        pipeline = null;
        fragmentShader = null;
        vertexShader = null;
        textureLayout = null;
        uniformLayout = null;
        shaderHintLayout = null;
        device = null;
    }

    private void Release(IDisposable resource)
    {
        if (resource == null)
            return;
        var dev = device;
        if (dev != null)
        {
            try
            {
                dev.DisposeWhenIdle(resource);
                return;
            }
            catch
            {
                // 落回直接释放
            }
        }
        try
        {
            resource.Dispose();
        }
        catch
        {
            // 忽略
        }
    }

    // ------------------------------------------------------------------ 着色器

    private const string VertexCode = @"#version 450
layout(location = 0) in vec2 Position;
layout(location = 0) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0.0, 1.0);
    // NDC 左上 (-1,+1) → uv (0,0)；右下 (+1,-1) → uv (1,1)
    fsin_UV = vec2(Position.x * 0.5 + 0.5, 0.5 - Position.y * 0.5);
}";

    private const string FragmentCode = @"#version 450
layout(location = 0) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;
layout(set = 1, binding = 0, std140) uniform Blur
{
    vec4 TexelStep; // xy = 单步偏移（已乘半径），zw 备用
} blur;

void main()
{
    vec2 stepUV = blur.TexelStep.xy;
    // 9-tap 高斯压成 5 次采样（线性插值权重）
    vec4 sum = texture(_texture, fsin_UV) * 0.2270270270;
    sum += (texture(_texture, fsin_UV + stepUV * 1.3846153846)
          + texture(_texture, fsin_UV - stepUV * 1.3846153846)) * 0.3162162162;
    sum += (texture(_texture, fsin_UV + stepUV * 3.2307692308)
          + texture(_texture, fsin_UV - stepUV * 3.2307692308)) * 0.0702702703;
    fsout_Color = sum;
}";
}
