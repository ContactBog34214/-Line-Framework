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
        /// <c>false</c>（默认）：渲染完直接 <c>Swap()</c>，tick 覆盖整个呈现过程 ——
        /// 画面最稳，行为最好预测。
        /// </para>
        /// <para>
        /// <c>true</c>：以显式目标渲染（不交换），再把 <c>Swap()</c> 丢给一个 Task
        /// 立刻返回；下一次渲染前先等上一次交换完成。好处是 tick 不含呈现耗时，
        /// 节拍更稳；代价是 <c>Swap</c> 跑在别的线程上。
        /// </para>
        /// <para>
        /// <b>后端注意</b>：SDL3 的 <c>Swap</c> 是空操作（提交即呈现），
        /// 开启本选项没有任何风险也没有收益；Veldrid 的 <c>SwapBuffers</c>
        /// 没有线程安全性承诺，开启前请自行确认。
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

        /// <summary>上一帧还在进行的交换。串行模式下始终为 null。</summary>
        private Task pendingSwap;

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

            if (!ContinueWhenSwap)
            {
                // 串行：画完由 Render 自己 Swap，tick 覆盖整个呈现过程。
                Render();
                return Task.CompletedTask;
            }

            // ---- 重叠模式 ----
            //
            // 目标：**构建与绘制下一帧** 与 **上一帧的呈现** 并行。
            // 这样 tick 本身不含呈现耗时，节拍更稳（呈现慢不会把 tick 拖长）。
            //
            // 交换链只有一张「正在呈现」的图，所以必须先等上一帧的交换完成，
            // 否则就是未定义行为。
            if (pendingSwap != null)
            {
                try
                {
                    pendingSwap.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Error($"[{GetType().Name}] pending swap failed: {ex}");
                }
                pendingSwap = null;
            }

            var swapchain = Swapchain;
            if (swapchain == null)
                return Task.CompletedTask;

            // 显式传目标：不让 Render 自己交换，交换交给这里统一管理。
            Render(ReadOnlySpan<Vertex>.Empty, swapchain.RenderTarget);

            // <b>注意</b>：Swap 在另一条线程上执行，而后端未必线程安全。
            // SDL3 的 Swap 是空操作（提交即呈现），所以这条路径对 SDL3 无害；
            // Veldrid 的 SwapBuffers 没有线程保证 —— 这也是本选项文档里
            // 写着「开启前请确认后端支持」的原因。
            pendingSwap = Task.Run(swapchain.Swap, token);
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
            StopRenderTick();
            base.OnShutdown();
        }

        /// <summary>
        /// 释放时再确保 tick 已摘掉（幂等）。
        /// </summary>
        protected override void OnDispose()
        {
            StopRenderTick();
            base.OnDispose();
        }

        /// <summary>
        /// 摘掉 tick，并等重叠模式遗留的那次交换结束。
        /// <para>
        /// 不等的话，交换链可能在呈现途中被拆掉 —— 那是最难查的一类崩溃
        ///（栈在驱动里，和应用代码无关）。
        /// </para>
        /// </summary>
        private void StopRenderTick()
        {
            gpuModule?.Thread?.SetTick(null);

            var pending = pendingSwap;
            pendingSwap = null;
            if (pending == null)
                return;

            try
            {
                if (!pending.Wait(TimeSpan.FromSeconds(3)))
                    Log.Warning($"[{GetType().Name}] final swap did not finish within 3s.");
            }
            catch (Exception ex)
            {
                Log.Error($"[{GetType().Name}] final swap threw: {ex}");
            }
        }

        /// <summary>
        /// 节拍间隔。<c>&lt;= 0</c> 表示<b>不限速</b>（间隔为零，醒着就跑）。
        /// <para>
        /// 这里曾经把下限钳在 1ms，于是「FramePerSecond = 0（不限速）」
        /// 实际等于 1000fps —— 日志里那个 `992/0FPS` 就是这么来的：
        /// 目标写着 0，实测卡在 992，因为真正的上限是那行 1ms 的地板。
        /// </para>
        /// <para>
        /// 下限交给 <see cref="Application.MinSleep"/>（默认 0）与调度器决定，
        /// 渲染模块不再自己拍一个数字。设成 0 之后由交换链获取本身限速
        /// （阻塞等下一张图），CPU 不会无限狂转。
        /// </para>
        /// </summary>
        internal static TimeSpan ResolveInterval(double framePerSecond)
        {
            if (framePerSecond <= 0)
                return TimeSpan.Zero;

            return TimeSpan.FromMilliseconds(1000.0 / framePerSecond);
        }
    }
}
