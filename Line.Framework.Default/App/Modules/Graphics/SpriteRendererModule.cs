using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Types;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 2D 顶点渲染器：一个纹理 + 顶点色，三角形列表，alpha 混合。
    /// <para>
    /// 这是 <see cref="RendererModule"/> 的第一个具体实现，负责把
    /// <see cref="Vertex"/>（像素坐标）变成窗口上的像素。
    /// </para>
    /// <para>
    /// <b>不能 sealed</b>：<see cref="AutoRendererModule"/> 在它之上加「自己决定画什么 +
    /// 自己排帧」，绘制能力从本类继承 —— 那部分（GpuVertex 转换 / 分批 / 提交）
    /// 没有任何需要变化的理由，不该被复制一遍。
    /// </para>
    /// </summary>
    public class SpriteRendererModule : RendererModule
    {
        private const string VertexCode =
            @"
#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 2) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0, 1);
    fsin_Color = Color;
    fsin_UV = UV;
}";

        private const string FragmentCode =
            @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;

layout(location = 0) out vec4 fsout_Color;

// set = 0 是抽象层的统一约定（与 Veldrid 的 ResourceBindingModel.Default 一致）。
// SDL3 后端会在编译 GLSL 时自动改写成它自己的编号，因此这里不要手写非零 set。
layout(set = 0, binding = 0) uniform sampler2D _texture;

void main()
{
    fsout_Color = texture(_texture, fsin_UV) * fsin_Color;
}";

        /// <summary>
        /// 上传到 GPU 的顶点。**纯数值**，不含任何托管引用。
        /// <para>
        /// <see cref="Vertex"/> 里有 <see cref="IResourceSet"/>，
        /// 直接按字节拷进显存会把托管指针写进去 —— 所以必须过这一层转换，
        /// 资源集另存到平行数组里用于分批。
        /// </para>
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = SizeInBytes)]
        private struct GpuVertex
        {
            /// <summary>顶点字节数。必须是 <c>const int</c>：<see cref="StructLayoutAttribute.Size"/> 只收 int。</summary>
            public const int SizeInBytes = 32;

            [FieldOffset(0)]
            public Vector2 Position;

            [FieldOffset(8)]
            public RgbaFloat Color;

            [FieldOffset(24)]
            public Vector2 UV;
        }

        private readonly List<GpuVertex> gpuVertices = [];

        /// <summary>与 <see cref="gpuVertices"/> 下标一一对应的资源集（用于分批）。</summary>
        private readonly List<IResourceSet> batches = [];

        /// <summary>每批的起始顶点下标；最后一批的结束下标 = 顶点总数。</summary>
        private readonly List<int> batchStarts = [];

        /// <summary>
        /// 顶点缓冲环的槽位数。
        /// <para>
        /// <b>为什么不能只有一个缓冲</b>：动态缓冲可能是 host-visible 内存，
        /// CPU 写入不一定与 GPU 正在执行的上一帧同步。低端设备（集显 / 慢速
        /// 独显）上 GPU 落后 CPU 一帧以上时，覆盖正在被读取的顶点会表现为
        /// <b>整屏 UI 频闪</b>；而 <see cref="UIWidgets.ShaderContainer"/> 的
        /// 内容大部分帧不变，同样的问题肉眼看不出来，于是只有它的材质 quad 稳定。
        /// </para>
        /// <para>
        /// 3 个槽位配合每次提交的 fence：复用某个槽位前只等它自己的 fence，
        /// 正常设备上 fence 早已 signaled，不引入额外停顿。
        /// </para>
        /// </summary>
        private const int VertexBufferSlotCount = 3;

        private sealed class VertexBufferSlot
        {
            public IDeviceBuffer Buffer;
            public IGraphicsFence Fence;
        }

        private readonly VertexBufferSlot[] vertexSlots =
            new VertexBufferSlot[VertexBufferSlotCount];

        private int vertexSlotIndex = VertexBufferSlotCount - 1;

        private ICommandList commandList;

        public SpriteRendererModule() { }

        protected override ShaderCreateInfo VertexShaderDesc =>
            new()
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(VertexCode),
                EntryPoint = "main",
            };

        protected override ShaderCreateInfo FragmentShaderDesc =>
            new()
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(FragmentCode),
                EntryPoint = "main",
            };

        protected override void InitPipeline()
        {
            if (Swapchain == null)
                throw new InvalidOperationException(
                    "SpriteRendererModule needs a swapchain to read OutputFormat "
                        + "(GPUModule provided none)."
                );

            // 管线格式必须与实际呈现目标一致，否则创建成功但画面全黑/花屏。
            var vertexLayout = new VertexLayoutDescription
            {
                Attributes =
                [
                    new() { Format = VertexFormat.Float2, Offset = 0 },
                    new() { Format = VertexFormat.Float4, Offset = 8 },
                    new() { Format = VertexFormat.Float2, Offset = 24 },
                ],
                Stride = (uint)GpuVertex.SizeInBytes,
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
                    Shaders = [VertexShader, FragmentShader],
                },
                Outputs = Swapchain.RenderTarget.OutputFormat,
                BlendState = BlendStateDescription.SingleAlphaBlend,
            };

            Pipeline = gpu.ResourceFactory.CreatePipeline(
                new() { Mode = Boxer.Box<PipelineCreateInfo.IExtraCreateInfo, GraphicsDescription>(description), ResourceLayouts = [ResourceLayout] }
            );
        }

        /// <summary>
        /// 清屏色：<b>不透明</b>的深灰。
        /// <para>
        /// 原来的 (0,0,0,0) 在 Wayland 下会让整个窗口内容全透明，
        /// 合成器于是什么都不画 —— 现象是「窗口 visible=True、渲染 200fps、
        /// 无任何报错，但屏幕上完全看不到窗口」。这不等于渲染没工作。
        /// 用一个明显的深灰，能立刻区分「present 不正常」和「画的东西不对」。
        /// </para>
        /// <para>
        /// 可覆盖：UI 这类「铺满全屏」的绘制方通常想自己决定背景色。
        /// </para>
        /// </summary>
        protected virtual RgbaFloat ClearColor => new(0.05f, 0.05f, 0.08f, 1f);

        protected override void RenderCore(ReadOnlySpan<Vertex> vertices, IRenderTarget target)
        {
            DrawVerticesCore(vertices, target);
        }

        /// <summary>
        /// 把顶点清单画到 <paramref name="target"/>（清屏 + 分批提交，不含交换）。
        /// <para>
        /// 供子类在自定义路径里复用（例如 UI 渲染器先画到离屏材质再呈现到交换链）。
        /// </para>
        /// </summary>
        protected void DrawVerticesCore(ReadOnlySpan<Vertex> vertices, IRenderTarget target)
        {
            // 目标是基类解析好的（非 null），交换由基类负责。
            uint width = target.Width;
            uint height = target.Height;
            if (width == 0 || height == 0)
                return;

            // 顶点为空也照常往下走：清屏 + 提交本身就是这一帧的画面。
            // 提前 return 等于把「没有东西要画」当成「这一帧不呈现」——
            // 在 Wayland 下 surface 拿不到第一个 buffer 就不会被映射，
            // 表现是窗口根本不存在，而不是空窗口。
            BuildVertexData(vertices, ResolveContentSize(width, height));

            bool hasGeometry = gpuVertices.Count > 0;

            VertexBufferSlot slot = null;

            if (hasGeometry)
            {
                slot = AcquireVertexSlot();
                EnsureVertexBuffer(slot);

                // 上传必须在 Record() 之外：SDL3 的 Update 会自己
                // acquire/submit 一个命令缓冲，处于渲染通道内时非法。
                var data = CollectionsMarshal.AsSpan(gpuVertices);
                slot.Buffer.Update(0, MemoryMarshal.AsBytes(data));
            }

            commandList ??= gpu.ResourceFactory.CreateCommandList();

            using (commandList.Record())
            {
                commandList.SetRenderTarget(target);
                commandList.ClearColorTarget(0, ClearColor);

                if (hasGeometry)
                {
                    commandList.SetPipeline(Pipeline);
                    commandList.SetVertexBuffer(0, slot.Buffer);
                    DrawBatches();
                }
            }

            // 有 fence 能力的后端把「本次提交完成」记到槽位上，下次复用前等它；
            // 没有 fence 的后端只能退回整设备同步（现有两个后端都支持 fence）。
            if (slot != null && gpu is IGraphicsDeviceFences fences)
            {
                slot.Fence?.Dispose();
                slot.Fence = fences.SubmitCommandsAndAcquireFence(commandList);
            }
            else
            {
                gpu.SubmitCommands(commandList);
            }
        }

        /// <summary>
        /// 顶点坐标所表示的“内容空间”尺寸，用于像素 → NDC 换算。
        /// <para>
        /// 默认是目标像素尺寸（顶点即像素）。UI 这类自己定义坐标系的绘制方
        /// 可以覆盖成「UI 空间尺寸」—— 于是顶点从 arena 到 NDC 只需要一次乘法，
        /// 中间不再有“先把坐标换算成像素”的全量拷贝。
        /// </para>
        /// </summary>
        protected virtual Vector2 ResolveContentSize(uint targetWidth, uint targetHeight) =>
            new(targetWidth, targetHeight);

        /// <summary>
        /// 内容坐标 → NDC，并回填空资源集。
        /// <para>
        /// <b>Y 轴要翻转</b>：<see cref="Vertex.Position"/> 是左上原点到下的屏幕坐标，
        /// NDC 的原点在中间且 Y 向上。
        /// </para>
        /// <para>
        /// 尺寸用内容空间（<paramref name="contentSize"/>），不是像素 ——
        /// HiDPI 下两者不同，见 <see cref="ResolveContentSize"/>。
        /// </para>
        /// </summary>
        private void BuildVertexData(ReadOnlySpan<Vertex> vertices, Vector2 contentSize)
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
                var rs = v.ResourceSet ?? DefaultResourceSet;

                // 资源集变化就切一批。用 ReferenceEquals 而不是 Equals：
                // 资源集没有值语义，Equals 可能被实现成任意含义。
                if (!started || !ReferenceEquals(rs, current))
                {
                    batches.Add(rs);
                    batchStarts.Add(gpuVertices.Count);
                    current = rs;
                    started = true;
                }

                gpuVertices.Add(
                    new()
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

        /// <summary>
        /// 按批次绘制。<see cref="batchStarts"/> 记录每批起点，最后一批到顶点总数为止。
        /// </summary>
        private void DrawBatches()
        {
            int count = gpuVertices.Count;

            for (int b = 0; b < batches.Count; b++)
            {
                int start = batchStarts[b];
                int end = b + 1 < batchStarts.Count ? batchStarts[b + 1] : count;
                int num = end - start;

                // 不足一个三角形的尾巴直接丢 —— 绘制它只会让整批错位。
                num -= num % 3;
                if (num <= 0)
                    continue;

                commandList.SetGraphicsResourceSet(0, batches[b]);
                commandList.Draw((uint)num, 1, (uint)start, 0);
            }
        }

        /// <summary>轮转到下一个顶点缓冲槽；复用它之前确保 GPU 已经读完上一次的数据。</summary>
        private VertexBufferSlot AcquireVertexSlot()
        {
            vertexSlotIndex = (vertexSlotIndex + 1) % VertexBufferSlotCount;
            var slot = vertexSlots[vertexSlotIndex] ??= new VertexBufferSlot();

            if (slot.Fence != null)
            {
                // fence 属于「上一次使用这个槽位的提交」。等它即可，
                // 不需要等最近一帧 —— 环里其他槽位的在途数据不受影响。
                if (!slot.Fence.IsSignaled)
                    slot.Fence.Wait();

                slot.Fence.Dispose();
                slot.Fence = null;
            }
            else if (slot.Buffer != null && gpu is not IGraphicsDeviceFences)
            {
                // 没有 fence 能力的后端无法判断是否仍在读取，
                // 只能整设备同步后才能安全覆盖。
                gpu.WaitForIdle();
            }

            return slot;
        }

        private void EnsureVertexBuffer(VertexBufferSlot slot)
        {
            uint required = (uint)(gpuVertices.Count * GpuVertex.SizeInBytes);

            if (slot.Buffer != null && slot.Buffer.SizeInBytes >= required)
                return;

            // 该槽位的 fence 已在 Acquire 里等过，旧缓冲此刻可以安全释放。
            slot.Buffer?.Dispose();
            slot.Buffer = gpu.ResourceFactory.CreateBuffer(
                new()
                {
                    SizeInBytes = required,
                    Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
                }
            );
        }

        protected override void OnDispose()
        {
            // 命令列表与顶点缓冲都是 GPU 资源，必须在渲染线程上释放。
            // 放在应用线程上释放会静默写坏堆（139），而且往往要到
            // 关窗那一刻才炸出来。
            gpuModule?.OnGpuThread(
                () =>
                {
                    commandList?.Dispose();
                    commandList = null;

                    foreach (var slot in vertexSlots)
                    {
                        if (slot == null)
                            continue;

                        slot.Fence?.Dispose();
                        slot.Fence = null;
                        slot.Buffer?.Dispose();
                        slot.Buffer = null;
                    }
                },
                $"{GetType().Name} dispose buffers"
            );

            commandList = null;

            gpuVertices.Clear();
            batches.Clear();
            batchStarts.Clear();

            base.OnDispose();
        }
    }
}
