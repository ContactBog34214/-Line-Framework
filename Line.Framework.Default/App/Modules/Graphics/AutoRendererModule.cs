using System.Runtime.InteropServices;
using Line.Framework.Graphics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 能自己产出顶点、并且自带渲染节拍的渲染器模块。
    /// <para>
    /// 继承自 <see cref="SpriteRendererModule"/>（它已实现「顶点怎么上传、怎么分批」），
    /// 本类只加两件事：<see cref="BuildFrame"/> 决定这一帧画什么，
    /// 以及 <see cref="Init"/> 时把「每轮渲染一帧」挂到 GPUModule 的渲染线程上。
    /// </para>
    /// <para>
    /// <b>不自己起线程</b>：GPU 设备属于渲染线程，渲染就必须在同一个线程上。
    /// 线程由 <see cref="GPUModule"/> 创建并注册，本类只往它的 tick 里塞活。
    /// </para>
    /// <para>
    /// <b>没有交换链时不挂 tick</b>：离屏 / 测试场景下没人需要它自己驱动，
    /// 调用方直接 <c>Render(vertices, target)</c> 即可。
    /// </para>
    /// </summary>
    public abstract class AutoRendererModule : SpriteRendererModule
    {
        /// <summary>
        /// 渲染节拍（Hz）。<b>大于 0 才限速</b>；小于等于 0 表示不限速，
        /// 即由交换链本身（vsync）或 GPU 的自然节奏决定。
        /// </summary>
        public double FramePerSecond { get; init; }

        /// <summary>
        /// 交换是否与下一帧重叠。
        /// <para>
        /// <c>false</c>（默认）：渲染完直接 <c>Swap()</c>，交换期间不干事 ——
        /// 画面最稳，行为最好预测。
        /// </para>
        /// <para>
        /// <c>true</c>：把 <c>Swap()</c> 丢给一个 Task 后立刻返回，下一帧的构建与绘制
        /// 与上一次交换并行；下一次交换前会先等上一次完成。
        /// <b>注意</b>：<c>Swap</c> 在后台线程执行，某些后端（SDL3 GPU / D3D11）
        /// 对调用线程有要求，开启前请确认后端支持。
        /// </para>
        /// </summary>
        public bool ContinueWhenSwap { get; init; }

        /// <summary>
        /// 渲染线程（归 <see cref="GPUModule"/> 所有）。
        /// <para>
        /// 保留这个属性是为了让调用方能检查「渲染是否真的在跑」；
        /// 线程的创建与停止都属于 GPUModule，本模块只往它的 tick 里挂活。
        /// </para>
        /// </summary>
        public RenderWorkerThread RenderThread => gpuModule?.Thread;

        private readonly List<Vertex> frameCache = [];

        protected override void Init()
        {
            base.Init();

            if (Swapchain == null)
                return;

            // <b>渲染跑在 GPUModule 的渲染线程上</b>，不另起线程。
            //
            // 设备属于那条线程，所有 GPU 调用也必须在它上面；再起一条
            // 独立线程只会让「渲染」和「设备」分属两条线程，等于自找 134。
            //
            // 做法是把「每轮渲染一帧」注入那个线程的 tick，
            // 线程本身由 GPUModule 创建 / 注册 / 停止。
            var gpuThread = gpuModule?.Thread;
            if (gpuThread == null)
            {
                Log.Warning(
                    $"[{GetType().Name}] GPUModule has no render thread; "
                        + "rendering will not start."
                );
                return;
            }

            // 帧率来自模块，线程间隔跟着它走。
            gpuThread.Interval = ResolveInterval(FramePerSecond);

            // 每次 Init 都重新挂一遍，避免拿到上一个渲染器残留的 tick。
            gpuThread.SetTick(RenderTick);

            Log.Debug(
                $"[{GetType().Name}] render tick attached: "
                    + $"Interval={gpuThread.Interval.TotalMilliseconds:0.##}ms, "
                    + $"thread={gpuThread.ThreadId}, "
                    + $"swapchain={(Swapchain != null ? "ok" : "null")}"
            );
        }

        /// <summary>
        /// 渲染线程的每轮工作：画一帧。
        /// </summary>
        private Task RenderTick(CancellationToken token)
        {
            // 窗口不可见（最小化 / 切走）时不要渲染：
            // 此时合成器不消费我们的帧，AcquireGPUSwapchainTexture 会一直
            // 等到超时（实测接近 1 秒），既占着 GPU 又刷日志。
            var window = gpuModule?.BoundWindow;
            if (window != null && !window.Visible)
                return Task.CompletedTask;

            Render();
            return Task.CompletedTask;
        }

        /// <summary>
        /// 构建这一帧要画的顶点，写进 <paramref name="into"/>（已清空）。
        /// <para>
        /// 位置用屏幕像素坐标（左上原点、Y 向下），透明度自己乘进
        /// <see cref="Vertex.Color"/> 的 alpha —— 与 <see cref="RendererModule"/> 的契约一致。
        /// </para>
        /// </summary>
        /// <para>
        /// <c>protected</c> 即可：渲染线程只调公开的
        /// <see cref="RendererModule.Render"/>，由模块内部触发本方法，
        /// 不直接访问它。
        /// </para>
        /// </summary>
        protected abstract void BuildFrame(List<Vertex> into);

        /// <summary>
        /// 已实现：顶点为空时自己构建一帧。
        /// <para>
        /// 外部可以直接 <c>module.Render()</c> 出一帧（截图 / 一次性验证），
        /// 不必自己组装顶点。渲染线程的 tick 也走这条路 ——
        /// 它拿到的总是空 span，因此每一帧都由 <see cref="BuildFrame"/> 产生，
        /// 只有一份缓冲、不存在两条路径互相覆盖的问题。
        /// </para>
        /// </summary>
        protected override void RenderCore(ReadOnlySpan<Vertex> vertices, IRenderTarget target)
        {
            if (vertices.IsEmpty)
            {
                frameCache.Clear();
                BuildFrame(frameCache);
                base.RenderCore(CollectionsMarshal.AsSpan(frameCache), target);
                return;
            }

            base.RenderCore(vertices, target);
        }

        /// <summary>
        /// <b>拆除第一步：先把渲染停下来</b>，不释放任何东西。
        /// <para>
        /// 顺序很关键。资源模块比渲染器先被释放（逆序拆除），
        /// 如果此时 tick 还在跑，它会在 <c>BuildFrame</c> 里读到
        /// 已被释放的纹理 —— 画面缺块，随后一次野指针访问就是 139。
        /// </para>
        /// </summary>
        protected internal override void OnShutdown()
        {
            gpuModule?.Thread?.SetTick(null);
            base.OnShutdown();
        }

        /// <summary>
        /// 释放时再确保 tick 已摘掉（幂等）。
        /// </summary>
        protected override void OnDispose()
        {
            gpuModule?.Thread?.SetTick(null);
            base.OnDispose();
        }

        /// <summary>
        /// 节拍间隔。&lt;= 0 时返回 1ms：框架的调度本身只有毫秒级粒度，
        /// 更小的值没有意义，反而让线程空转。
        /// </summary>
        internal static TimeSpan ResolveInterval(double framePerSecond)
        {
            if (framePerSecond <= 0)
                return TimeSpan.FromMilliseconds(1);

            return TimeSpan.FromMilliseconds(Math.Max(1000.0 / framePerSecond, 1.0));
        }
    }
}
