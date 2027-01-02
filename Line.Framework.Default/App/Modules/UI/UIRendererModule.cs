using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.UIWidgets.Virtual;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.App.Modules.UI
{
    /// <summary>
    /// 把 UI 根容器画到窗口上的渲染器模块。
    /// <para>
    /// 分层：<see cref="UIModule"/>（输入 / 缩放 / 根）→ 本模块（驱动合成器）
    /// → <see cref="SpriteRendererModule"/>（内容坐标 → NDC、分批、提交）。
    /// </para>
    /// <para>
    /// <b>渲染任意根容器 / 目标</b>：
    /// <list type="bullet">
    /// <item>默认：渲染线程每帧把 <see cref="UIModule.Root"/> 自动渲染到
    ///       <see cref="RendererModule.Swapchain"/>（MainSwapchain）。</item>
    /// <item><see cref="Render(UIRootContainer, ISwapchain)"/>：把指定根容器渲染到指定交换链
    ///       （走下面的离屏材质呈现管线）。</item>
    /// <item><see cref="Render(UIRootContainer, IRenderTarget)"/>：把指定根容器直接画到离屏/自定义目标，
    ///       不交换（由调用方自己呈现）。</item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>交换链呈现管线</b>（类似三缓冲）：
    /// 1) 先把这一帧画面渲染到一张<b>离屏材质</b>（3 个槽位轮转写）；
    /// 2) 再把「最近画完的那张材质」blit 到交换链当前后缓冲，然后 <see cref="ISwapchain.Swap"/>；
    /// 3) 交换<b>不等待</b>——每个槽位记最近一次使用它的提交 fence，只有要写回的槽位
    ///    仍未完成时才跳过本帧；被呈现的材质在呈现期间不会被下一帧改写（写的是别的槽位）。
    /// </para>
    /// <para>
    /// <b>arena 就是基类的 frameCache</b>：<c>BuildFrame</c> 拿到的 <c>List&lt;Vertex&gt;</c>
    /// 每次调用前已被清空，合成器直接往里写。
    /// </para>
    /// </summary>
    public sealed class UIRendererModule : AutoRendererModule
    {
        private UIModule ui;
        private bool dumpedTree;
        private PixelFormat? pipelineFormat;

        /// <summary>
        /// 清屏色。UI 全屏铺满时它并不可见，但窗口缩放的那一帧、
        /// 或者 UI 根有透明区域时会露出来 —— 用不透明深色，
        /// 免得 Wayland 把「全透明」理解成「这张 buffer 什么都不用画」。
        /// </summary>
        public RgbaFloat Background { get; set; } = new(0f, 0f, 0f, 1f);

        /// <summary>
        /// 合成器（可替换：调试线框、只画某棵子树、统计顶点数）。
        /// <para><b>实现不得持有跨 root 的状态</b>，否则两棵根会互相串。</para>
        /// </summary>
        public IUIContainerCompositor Compositor { get; set; } = new DefaultUIContainerCompositor();

        /// <summary>上一帧写入的顶点数（诊断用）。</summary>
        public int LastVertexCount { get; private set; }

        /// <summary>
        /// 是否输出逐帧诊断日志（帧统计与一次性树导出）。
        /// <para>默认关闭：高频运行时它们会刷屏，需要排查时再打开。</para>
        /// </summary>
        public bool EnableDiagnostics { get; set; }

        /// <summary>
        /// 根容器 Scale 的生效值（非法值按 1）。
        /// <para>
        /// 指针坐标要按它换算：Scale 把内容压进逻辑空间的左上一块，
        /// 屏幕坐标却是全屏，两者相差就是这个倍数。
        /// </para>
        /// </summary>
        public float RootPointerScale => RootScaleOf(ui?.Root);

        protected override void Init()
        {
            // 先解析依赖，再 base.Init()：base 会在末尾注册渲染节拍线程，
            // 而 autoRun 为真时 Application 的循环可能马上就来取一帧。
            if (!TargetApplication.TryGetModule<UIModule>(out var u) || !u.Inited)
                throw new InvalidOperationException("UIRendererModule requires a UIModule.");

            ui = u;
            base.Init();

            // 管线是按初始 Swapchain 的输出格式建的：记录该格式，供自定义目标/交换链校验。
            var of = Swapchain?.RenderTarget?.OutputFormat;
            pipelineFormat =
                of?.ColorAttachments != null && of.Value.ColorAttachments.Length > 0
                    ? of.Value.ColorAttachments[0].Format
                    : null;
        }

        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();

        // ===================== 每个根容器的合成状态 =====================

        private sealed class RootState
        {
            public int Frame;
            public double LastRenderMs;
            public readonly List<Vertex> Vertices = [];
        }

        private readonly Dictionary<UIRootContainer, RootState> rootStates = [];

        private RootState GetRootState(UIRootContainer root)
        {
            if (!rootStates.TryGetValue(root, out var state))
            {
                state = new RootState();
                rootStates[root] = state;
            }
            return state;
        }

        // ===================== 交换链呈现（3 槽离屏材质轮转 + fence 护栏，类似三缓冲） =====================

        /// <summary>离屏材质槽：渲染目标、采样集、blit 资源与该槽位最近一次使用的 fence。</summary>
        private sealed class PresentSlot
        {
            public IRenderTarget Target;
            public IResourceSet SampleSet;
            public IDeviceBuffer QuadBuffer;
            public ICommandList BlitCommandList;
            public IGraphicsFence Fence;
        }

        private sealed class SwapPresentState
        {
            /// <summary>离屏材质槽数量。3 个槽位让「写本帧」与「呈现上一帧 / 上上帧」互不冲突。</summary>
            public const int SlotCount = 3;

            // 弱引用：调用方释放交换链后，状态能被回收（否则每个曾用过的交换链都会
            // 永久泄漏离屏材质）。主动退役请调 ReleaseSwapchain。
            public WeakReference<ISwapchain> SwapchainRef;

            public uint Width;
            public uint Height;
            public readonly PresentSlot[] Slots = new PresentSlot[SlotCount];

            /// <summary>本帧要渲染到的槽位（0/1/2 轮转）。</summary>
            public int WriteIndex;

            /// <summary>最近画完、等待呈现的槽位；-1 = 还没画过。</summary>
            public int PresentIndex = -1;

            // 被替换下来但暂时还没 signal 的旧 fence：等 signal 后再 Dispose。
            public readonly List<IGraphicsFence> RetiredFences = [];

            public ISwapchain Swapchain => SwapchainRef.TryGetTarget(out var sc) ? sc : null;
        }

        private readonly List<SwapPresentState> presentStates = [];

        [StructLayout(LayoutKind.Explicit, Size = SizeInBytes)]
        private struct QuadVertex
        {
            public const int SizeInBytes = 32;

            [FieldOffset(0)]
            public Vector2 Position;

            [FieldOffset(8)]
            public RgbaFloat Color;

            [FieldOffset(24)]
            public Vector2 UV;
        }

        private Vector2 currentContentSize;
        private bool hasCurrentContentSize;

        private SwapPresentState GetOrCreatePresentState(ISwapchain swapchain)
        {
            // 顺手清理已经死掉（被 GC/释放）的交换链状态，避免泄漏离屏材质。
            for (int i = presentStates.Count - 1; i >= 0; i--)
            {
                var st = presentStates[i];
                if (st.SwapchainRef.TryGetTarget(out var target))
                {
                    if (ReferenceEquals(target, swapchain))
                        return st;
                    continue;
                }
                ReleasePresentState(st);
                presentStates.RemoveAt(i);
            }

            var state = new SwapPresentState
            {
                SwapchainRef = new WeakReference<ISwapchain>(swapchain),
            };
            presentStates.Add(state);
            return state;
        }

        /// <summary>
        /// 释放某个交换链对应的呈现状态（两张离屏材质、采样集、blit 资源、fence）。
        /// 调用方退役/释放交换链后应调用（也可以在交换链被 GC 后由下一次 Render 自动清理）。
        /// </summary>
        public void ReleaseSwapchain(ISwapchain swapchain)
        {
            if (swapchain == null)
                return;

            SwapPresentState found = null;
            foreach (var st in presentStates)
            {
                if (ReferenceEquals(st.Swapchain, swapchain))
                {
                    found = st;
                    break;
                }
            }
            if (found == null)
                return;

            presentStates.Remove(found);
            gpuModule?.OnGpuThread(() => ReleasePresentState(found), "UIRendererModule release swapchain");
        }

        /// <summary>释放一个呈现状态的全部 GPU 资源（必须在渲染线程调用）。</summary>
        private void ReleasePresentState(SwapPresentState state)
        {
            // 有在途提交先等它完成，再释放它可能还在读写的资源。
            foreach (var slot in state.Slots)
            {
                if (slot?.Fence == null)
                    continue;
                try
                {
                    if (!slot.Fence.IsSignaled)
                        slot.Fence.Wait();
                }
                catch (Exception ex)
                {
                    Log.Error($"[UIRenderer] wait present fence failed: {ex}");
                }
            }
            foreach (var fence in state.RetiredFences)
            {
                try
                {
                    if (!fence.IsSignaled)
                        fence.Wait();
                }
                catch { /* 已释放/失败：忽略 */ }
            }

            ReleasePresentTargets(state);

            foreach (var slot in state.Slots)
            {
                if (slot == null)
                    continue;
                slot.Fence?.Dispose();
                slot.Fence = null;
                slot.BlitCommandList?.Dispose();
                slot.BlitCommandList = null;
                slot.QuadBuffer?.Dispose();
                slot.QuadBuffer = null;
            }

            foreach (var fence in state.RetiredFences)
                fence.Dispose();
            state.RetiredFences.Clear();
        }

        /// <summary>校验目标格式与管线输出格式一致（不一致的管线绑定会失败或画错）。</summary>
        private void EnsureCompatibleOutputFormat(IRenderTarget target, string what)
        {
            if (!pipelineFormat.HasValue || target == null)
                return;

            var formats = target.OutputFormat.ColorAttachments;
            if (formats == null || formats.Length == 0)
                return;

            var fmt = formats[0].Format;
            if (fmt != pipelineFormat.Value)
            {
                throw new ArgumentException(
                    $"{what} 的输出格式 {fmt} 与渲染器管线格式 {pipelineFormat.Value} 不一致；"
                        + "UI 渲染器只支持与初始化时 Swapchain 相同格式的目标。"
                );
            }
        }

        private static float RootScaleOf(UIContainer root)
        {
            float s = root?.Scale?.Value ?? 1f;
            return s > 0f && !float.IsNaN(s) ? s : 1f;
        }

        /// <summary>
        /// arena 里是 UI 空间坐标，所以 NDC 换算要用 UI 空间尺寸而不是像素尺寸。
        /// </summary>
        protected override Vector2 ResolveContentSize(uint targetWidth, uint targetHeight) =>
            hasCurrentContentSize
                ? currentContentSize
                : (ui?.RootSize ?? new Vector2(targetWidth, targetHeight));

        // ===================== 渲染入口 =====================

        /// <summary>
        /// 默认路径（渲染线程 tick 走这里）：无顶点 + 目标为 null 时，
        /// 把 <see cref="UIModule.Root"/> 渲染到本模块的 <see cref="RendererModule.Swapchain"/>，
        /// 走「离屏材质 + blit + 不等待交换」的呈现管线。
        /// </summary>
        public override void Render(ReadOnlySpan<Vertex> vertices, IRenderTarget target = null)
        {
            if (vertices.IsEmpty && target == null && Swapchain != null && ui?.Root != null)
            {
                Render(ui.Root, Swapchain);
                return;
            }

            base.Render(vertices, target);
        }

        /// <summary>
        /// 把指定根容器渲染到指定交换链并呈现（离屏材质轮流写 + blit 最近画完的材质 +
        /// 不等待交换；上一次交换未完成时跳过本帧）。
        /// </summary>
        public void Render(UIRootContainer root, ISwapchain swapchain)
        {
            if (root == null || swapchain == null || Pipeline == null)
                return;

            gpuModule?.ApplyPendingResize();
            gpuModule?.PumpPendingVSync();

            var target = swapchain.RenderTarget;
            if (target == null)
                return;

            EnsureCompatibleOutputFormat(target, $"交换链 {swapchain.Name}");

            var state = GetOrCreatePresentState(swapchain);

            // 清掉已 signal 的退役 fence（释放旧句柄）。
            SweepRetiredFences(state);

            uint w = target.Width;
            uint h = target.Height;
            if (w == 0 || h == 0)
                return;

            EnsurePresentTargets(state, target);
            if (state.Slots[0]?.Target == null || state.Slots[1]?.Target == null || state.Slots[2]?.Target == null)
                return;

            int write = state.WriteIndex;
            var writeSlot = state.Slots[write];

            // 只检查「本帧要写入的槽位」上一次使用（渲染或 blit 读取）是否完成：
            // 3 个槽位轮转下通常早已 signal，不会像单 fence 整帧跳过那样把帧率砍半。
            if (writeSlot.Fence != null && !writeSlot.Fence.IsSignaled)
                return;

            Vector2 screen = ReferenceEquals(root, ui?.Root) ? ui.RootSize : new Vector2(w, h);
            if (screen.X <= 0 || screen.Y <= 0)
                return;

            var st = GetRootState(root);
            st.Vertices.Clear();
            ComposeRoot(root, st.Vertices, screen, w, h);

            int present = state.PresentIndex >= 0 ? state.PresentIndex : write;
            var presentSlot = state.Slots[present];

            // 1) 本帧画面先渲染到离屏材质 write。
            RenderVerticesToTarget(st.Vertices, writeSlot.Target, screen);

            // 2) 把「最近画完的材质」（present）blit 到交换链当前后缓冲
            //    （blit 用 writeSlot 的 quad/命令列表 —— 它们上次使用同样由 writeSlot.Fence 保护）。
            var fence = BlitToSwapchainTarget(writeSlot, presentSlot.SampleSet, swapchain);

            // 3) 推进轮转游标：本帧画完的 write 变成下一帧要呈现的材质。
            state.PresentIndex = write;
            state.WriteIndex = (write + 1) % SwapPresentState.SlotCount;

            // 4) 本提交同时使用 write（写目标）与 present（blit 读取）两个槽位：两者都记这次 fence，
            //    保证它们下次被覆盖前等这次提交完成。
            AssignFence(state, write, present, fence);

            // 5) 交换，不等待。
            swapchain.Swap();
        }

        /// <summary>
        /// 把指定根容器直接渲染到离屏/自定义渲染目标（不交换，呈现由调用方负责）。
        /// </summary>
        public void Render(UIRootContainer root, IRenderTarget target)
        {
            if (root == null || target == null || Pipeline == null)
                return;

            uint w = target.Width;
            uint h = target.Height;
            if (w == 0 || h == 0)
                return;

            EnsureCompatibleOutputFormat(target, $"渲染目标 {target.Name}");

            Vector2 screen = ReferenceEquals(root, ui?.Root) ? ui.RootSize : new Vector2(w, h);
            if (screen.X <= 0 || screen.Y <= 0)
                return;

            var st = GetRootState(root);
            st.Vertices.Clear();
            ComposeRoot(root, st.Vertices, screen, w, h);
            RenderVerticesToTarget(st.Vertices, target, screen);
        }

        /// <summary>
        /// 兼容旧路径：基类 <c>RenderCore</c> 需要 BuildFrame 时才调用（例如显式传了交换链目标的
        /// 旧式渲染）。默认渲染线程已走 <see cref="Render(ReadOnlySpan{Vertex}, IRenderTarget)"/> 的新路径。
        /// </summary>
        protected override void BuildFrame(List<Vertex> into)
        {
            var target = Swapchain?.RenderTarget;
            if (target == null || ui?.Root == null)
                return;

            var screen = ui.RootSize;
            if (screen.X <= 0 || screen.Y <= 0 || target.Width == 0 || target.Height == 0)
                return;

            into.Clear();
            ComposeRoot(ui.Root, into, screen, target.Width, target.Height);
            currentContentSize = screen;
            hasCurrentContentSize = true;
        }

        // ===================== 合成 =====================

        private void ComposeRoot(
            UIRootContainer root,
            List<Vertex> into,
            Vector2 screen,
            uint targetWidth,
            uint targetHeight
        )
        {
            var st = GetRootState(root);

            double now = clock.ElapsedSeconds * 1000.0;
            double dt = now - st.LastRenderMs;
            st.LastRenderMs = now;

            // 主 UI 的逐帧逻辑（OnRender、输入换算、文本输入开关）必须先跑完，
            // 合成器采到的才是这一帧该有的状态。
            bool isMainRoot = ui != null && ReferenceEquals(root, ui.Root);
            if (isMainRoot)
                ui.RaiseRender(dt);

            // 根容器的「布局尺寸」= 屏幕尺寸 / 根 Scale。
            // 子项的 Rect 全部乘了 Scale（见 UIView.ResetRect），所以：
            //   布局尺寸 × Scale = 屏幕尺寸  →  正好铺满，不会沿某个方向溢出。
            float rootScale = RootScaleOf(root);
            var layoutSize = screen / MathF.Max(rootScale, 1e-6f);

            // 焦点：点击时转移（输入线程投递请求，这里在渲染线程做命中测试）。
            if (root.TryConsumeFocusRequest(out var clickPoint))
                root.FocusAt(clickPoint);

            st.Frame++;

            try
            {
                var arena = new ArenaWriter(into);
                var (_, count) = Compositor.Composite(root, arena, layoutSize, st.Frame);
                LastVertexCount = count;

                // 不可见的 UIWindow 没有父级 Compose 调用，由这里按 1fps 补驱动。
                if (isMainRoot)
                    UIWindow.TickHiddenWindows();

                if (EnableDiagnostics && (st.Frame == 2 || st.Frame % 600 == 0))
                    Log.Debug(
                        $"[UIRenderer] frame={st.Frame} arena={into.Count} "
                            + $"screen={screen.X}x{screen.Y} layout={layoutSize.X}x{layoutSize.Y} s={rootScale} "
                            + $"focus=[{string.Join(",", root.Focus.Select(w => w.Name))}]"
                    );

                if (EnableDiagnostics && isMainRoot && !dumpedTree && count > 0)
                {
                    dumpedTree = true;
                    Log.Debug("[UIRenderer] tree dump:\n" + root.Describe());
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[UIRenderer] compose failed: {ex}");
            }
        }

        /// <summary>用本模块的清屏色覆盖基类那个固定值。</summary>
        protected override RgbaFloat ClearColor => Background;

        // ===================== GPU 绘制 =====================

        private void RenderVerticesToTarget(List<Vertex> vertices, IRenderTarget target, Vector2 contentSize)
        {
            if (target == null)
                return;

            currentContentSize = contentSize;
            hasCurrentContentSize = true;
            try
            {
                DrawVerticesCore(CollectionsMarshal.AsSpan(vertices), target);
            }
            finally
            {
                hasCurrentContentSize = false;
            }
        }

        private void EnsurePresentTargets(SwapPresentState state, IRenderTarget swapTarget)
        {
            uint w = swapTarget.Width;
            uint h = swapTarget.Height;

            if (
                state.Width == w
                && state.Height == h
                && state.Slots[0]?.Target != null
                && state.Slots[1]?.Target != null
                && state.Slots[2]?.Target != null
            )
                return;

            ReleasePresentTargets(state);

            // 离屏材质用与交换链一致的格式：同一套管线既能画离屏也能 blit 到交换链。
            var formats = swapTarget.OutputFormat.ColorAttachments;
            PixelFormat format =
                formats != null && formats.Length > 0
                    ? formats[0].Format
                    : PixelFormat.R8G8B8A8UNorm;

            for (int i = 0; i < SwapPresentState.SlotCount; i++)
            {
                var rt = gpu.ResourceFactory.CreateRenderTarget(
                    new RenderTargetCreateInfo
                    {
                        Width = w,
                        Height = h,
                        ColorFormats = [format],
                    }
                );
                var set = gpu.ResourceFactory.CreateResourceSet(
                    new ResourceSetCreateInfo
                    {
                        Layout = ResourceLayout,
                        Texture = rt.ColorTextures[0],
                    }
                );
                state.Slots[i] = new PresentSlot { Target = rt, SampleSet = set };
            }

            state.Width = w;
            state.Height = h;
            state.WriteIndex = 0;
            state.PresentIndex = -1;

            Log.Debug($"[UIRenderer] present materials {w}x{h} ({format}) x{SwapPresentState.SlotCount}");
        }

        private void ReleasePresentTargets(SwapPresentState state)
        {
            for (int i = 0; i < state.Slots.Length; i++)
            {
                var slot = state.Slots[i];
                if (slot == null)
                    continue;
                if (slot.SampleSet != null)
                    gpu?.DisposeWhenIdle(slot.SampleSet);
                if (slot.Target != null)
                    gpu?.DisposeWhenIdle(slot.Target);
                if (slot.QuadBuffer != null)
                    gpu?.DisposeWhenIdle(slot.QuadBuffer);
                slot.SampleSet = null;
                slot.Target = null;
                slot.QuadBuffer = null;
            }
            state.PresentIndex = -1;
        }

        private static void FillFullscreenQuad(Span<QuadVertex> quad)
        {
            // 全屏 quad，直接写 NDC（-1..1）；UV 顶部 = v=0（离屏目标里 UI 顶部对应 v=0）。
            var white = new RgbaFloat(1f, 1f, 1f, 1f);
            quad[0] = new() { Position = new(-1f, 1f), Color = white, UV = new(0f, 0f) };
            quad[1] = new() { Position = new(1f, 1f), Color = white, UV = new(1f, 0f) };
            quad[2] = new() { Position = new(-1f, -1f), Color = white, UV = new(0f, 1f) };
            quad[3] = new() { Position = new(1f, 1f), Color = white, UV = new(1f, 0f) };
            quad[4] = new() { Position = new(1f, -1f), Color = white, UV = new(1f, 1f) };
            quad[5] = new() { Position = new(-1f, -1f), Color = white, UV = new(0f, 1f) };
        }

        private static void EnsureQuadBuffer(PresentSlot slot, IGraphicsDevice gpu)
        {
            if (slot.QuadBuffer != null)
                return;
            slot.QuadBuffer = gpu.ResourceFactory.CreateBuffer(
                new()
                {
                    SizeInBytes = QuadVertex.SizeInBytes * 6,
                    Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
                }
            );

            // 全屏 quad 每帧内容相同：创建缓冲时上传一次即可，不必每帧 Update（省 ~0.15ms/帧）。
            Span<QuadVertex> quad = stackalloc QuadVertex[6];
            FillFullscreenQuad(quad);
            slot.QuadBuffer.Update(0, MemoryMarshal.AsBytes(quad));
        }

        /// <summary>
        /// 把本次提交的 fence 记到 write/present 两个槽位上；被替换的旧 fence 若已 signal 就释放，
        /// 否则放进退役表等下次 SweepRetiredFences。
        /// </summary>
        private static void AssignFence(SwapPresentState state, int a, int b, IGraphicsFence fence)
        {
            var oldA = state.Slots[a].Fence;
            var oldB = state.Slots[b].Fence;

            state.Slots[a].Fence = fence;
            state.Slots[b].Fence = fence;

            RetireFence(state, oldA, fence);
            RetireFence(state, oldB, fence);
        }

        private static void RetireFence(SwapPresentState state, IGraphicsFence old, IGraphicsFence current)
        {
            if (old == null || ReferenceEquals(old, current))
                return;

            // 还有别的槽位引用它 → 不能释放
            foreach (var slot in state.Slots)
                if (slot != null && ReferenceEquals(slot.Fence, old))
                    return;

            if (old.IsSignaled)
                old.Dispose();
            else
                state.RetiredFences.Add(old);
        }

        private static void SweepRetiredFences(SwapPresentState state)
        {
            for (int i = state.RetiredFences.Count - 1; i >= 0; i--)
            {
                var fence = state.RetiredFences[i];
                if (!fence.IsSignaled)
                    continue;
                fence.Dispose();
                state.RetiredFences.RemoveAt(i);
            }
        }

        private IGraphicsFence BlitToSwapchainTarget(
            PresentSlot slot,
            IResourceSet sampleSet,
            ISwapchain swapchain
        )
        {
            var target = swapchain.RenderTarget;
            if (target == null || sampleSet == null)
                return null;

            EnsureQuadBuffer(slot, gpu);

            slot.BlitCommandList ??= gpu.ResourceFactory.CreateCommandList("UIRenderer.Blit");

            using (slot.BlitCommandList.Record())
            {
                slot.BlitCommandList.SetRenderTarget(target);
                slot.BlitCommandList.ClearColorTarget(0, Background);
                slot.BlitCommandList.SetPipeline(Pipeline);
                slot.BlitCommandList.SetVertexBuffer(0, slot.QuadBuffer);
                slot.BlitCommandList.SetGraphicsResourceSet(0, sampleSet);
                slot.BlitCommandList.Draw(6, 1, 0, 0);
            }

            if (gpu is IGraphicsDeviceFences fences)
                return fences.SubmitCommandsAndAcquireFence(slot.BlitCommandList);

            // 没有 fence 能力的后端：提交后立即同步，避免下一帧改写正在被读取的材质。
            gpu.SubmitCommands(slot.BlitCommandList);
            gpu.WaitForIdle();
            return null;
        }

        protected override void OnDispose()
        {
            // 先放本模块的离屏材质 / blit 资源（都是 GPU 资源，必须在渲染线程上）。
            gpuModule?.OnGpuThread(
                () =>
                {
                    foreach (var state in presentStates)
                        ReleasePresentState(state);
                    presentStates.Clear();
                },
                "UIRendererModule dispose present"
            );

            ui = null;
            rootStates.Clear();
            base.OnDispose();
        }
    }
}
