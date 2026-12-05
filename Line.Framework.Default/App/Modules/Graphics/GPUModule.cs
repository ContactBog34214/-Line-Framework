using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Graphics;
using Line.Framework.IO;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 图形设备模块（抽象契约）。
    /// <para>
    /// 只描述「应用要一个设备 + 一条主交换链」，具体是 SDL3 GPU 还是 Veldrid
    /// 由派生模块决定。消费方一律按 <see cref="GPUModule"/> 取用，
    /// 不需要知道也不该知道背后是哪个后端 —— 这样就不存在「官方偏袒某个后端」的问题，
    /// 第三方后端只要派生本类并覆盖 <see cref="Group"/> 与 <see cref="CreateDevice"/> 即可接入。
    /// </para>
    /// </summary>
    public abstract class GPUModule : AppModule
    {
        /// <summary>所有后端实现注册在同一个组下。</summary>
        public override Type Group => typeof(GPUModule);

        public virtual IGraphicsDevice Device { get; protected set; }

        public virtual ISwapchain MainSwapchain { get; protected set; }

        public required GraphicBackend Backend { get; init; }

        /// <summary>
        /// 主交换链参数。为 null 且 <see cref="AutoBindWindow"/> 为真时，从
        /// <see cref="WindowModule"/> 自动推导（尺寸取 <c>PixelSize</c>）。
        /// </summary>
        public virtual SwapchainCreateInfo? MainSwapchainCreateInfo { get; set; }

        public virtual bool AutoBindWindow { get; set; } = true;

        public virtual bool SyncToVerticalBlank { get; init; }

        /// <summary>
        /// 订阅了 <see cref="IWindow.Resized"/> 的窗口模块，用于退订。
        /// </summary>
        private WindowModule boundWindowModule;

        /// <summary>
        /// 主交换链绑定的窗口；未自动绑定时为 <c>null</c>。
        /// <para>
        /// 渲染侧需要它做「窗口不可见就不渲染」的判断 —— 最小化 / 切走时
        /// 合成器不消费我们的帧，acquire 会一直等到超时（实测接近 1 秒）。
        /// </para>
        /// </summary>
        public IWindow BoundWindow => boundWindowModule?.Window;

        /// <summary>
        /// 窗口尺寸变化但还没落到交换链上的待处理尺寸（像素）。
        /// <para>
        /// <b>不能</b>在 <see cref="IWindow.Resized"/> 的回调里直接
        /// <c>Swapchain.Resize</c>：那个回调来自事件泵（主线程），而渲染在
        /// <see cref="AppThread"/> 的任务里跑，两者并发。Veldrid 的
        /// <c>Swapchain.Resize</c> 会重建交换链并 <c>WaitForIdle</c>，
        /// 与正在录制的命令列表撞上就是「引用已释放资源」。
        /// </para>
        /// <para>
        /// 所以回调只记录意图，真正的落地由 <see cref="ApplyPendingResize"/>
        /// 在渲染线程上执行（<see cref="RendererModule.Render"/> 每帧调用）。
        /// </para>
        /// </summary>
        private (int Width, int Height)? pendingResize;

        private readonly Lock resizeLock = new();

        /// <summary>最近一次请求的 vsync 值（权威记录，不读后端）。</summary>
        private bool vsyncRequested;

        /// <summary>待定 vsync 请求的到期时刻（毫秒时间轴）；小于 0 表示没有待定请求。</summary>
        private double vsyncPendingUntil = -1;

        /// <summary>待定请求要应用到的值。</summary>
        private bool vsyncPendingValue;

        private readonly System.Diagnostics.Stopwatch vsyncClock =
            System.Diagnostics.Stopwatch.StartNew();

        /// <summary>
        /// 创建设备的那条线程。
        /// <para>
        /// SDL3 的 GPU API 要求「所有调用发生在同一条线程」——
        /// 违反时不会抛托管异常，而是**写坏堆**：
        /// <c>corrupted size vs. prev_size</c> / SIGABRT（退出码 134），
        /// 或者交换链里出现未初始化的颜色块。从栈上完全看不出根因，
        /// 所以这里记下线程并主动校验。
        /// </para>
        /// </summary>
        public int DeviceThreadId { get; private set; }

        private bool deviceThreadMismatchReported;

        /// <summary>
        /// 校验「当前是否设备线程」。不匹配时只告警一次 ——
        /// 每帧刷屏会让真正有用的日志沉掉。
        /// </summary>
        public void AssertDeviceThread(string where)
        {
            if (deviceThreadMismatchReported)
                return;

            // 线程已停（拆除中）或从未启动：没有「设备线程」可比，直接跳过。
            // 否则拆除路径上任何一次调用都会误报一次。
            if (DeviceThreadId == 0)
                return;

            int current = Environment.CurrentManagedThreadId;
            if (current == DeviceThreadId)
                return;

            deviceThreadMismatchReported = true;
            Log.Error(
                $"[{GetType().Name}] GPU call ran off the device thread ({where}): "
                    + $"device={DeviceThreadId}, current={current}. "
                    + "SDL3 requires a single thread; otherwise the heap is silently "
                    + "corrupted (exit 134 / garbage pixels)."
            );
        }

        /// <summary>
        /// 垂直同步。
        /// <para>
        /// <b>立即生效，不做防抖。</b>用它响应「焦点变化」这类可能连发的事件时
        /// 请改用 <see cref="RequestVSync"/>：Vulkan 每次切换都要
        /// <c>vkDeviceWaitIdle</c> 并重建整条交换链，一秒内几十次足以让
        /// 整机实时调度抖动到别的进程（PipeWire 音频线程 xrun / 爆音）。
        /// </para>
        /// </summary>
        public bool VSync
        {
            get => MainSwapchain?.SyncToVerticalBlank ?? vsyncRequested;
            set
            {
                // 显式赋值优先于任何待定请求，否则待定的那个之后会反过来覆盖它。
                vsyncPendingUntil = -1;
                vsyncRequested = value;
                if (MainSwapchain != null)
                    MainSwapchain.SyncToVerticalBlank = value;
            }
        }

        /// <summary>
        /// 延迟合并地设置垂直同步。
        /// <para>
        /// <b>语义是「延迟合并」而不是「节流」</b>：每次调用都刷新到期时刻，
        /// 只有安静 <paramref name="delayMs"/> 毫秒后没再调用才真正应用 ——
        /// 所以最后一次请求一定生效，不会被吞掉。
        /// </para>
        /// <para>
        /// 由 <see cref="ApplyPendingResize"/> 所在的那一轮渲染驱动落地，
        /// 不额外起线程。
        /// </para>
        /// </summary>
        public void RequestVSync(bool value, int delayMs = 250)
        {
            vsyncPendingValue = value;
            vsyncPendingUntil = vsyncClock.Elapsed.TotalMilliseconds + Math.Max(0, delayMs);
        }

        /// <summary>到期则应用待定的 vsync 请求。每帧渲染前调用一次。</summary>
        public void PumpPendingVSync()
        {
            if (vsyncPendingUntil < 0)
                return;

            if (vsyncClock.Elapsed.TotalMilliseconds < vsyncPendingUntil)
                return;

            vsyncPendingUntil = -1;

            // 用我们自己的记录比较，不读后端的值：
            // Veldrid/Vulkan 的 getter 返回的是「待生效值」，拿它比较会判错。
            if (vsyncRequested != vsyncPendingValue)
                VSync = vsyncPendingValue;
        }

        protected override void Init()
        {
            // 注意：这里**不能**先记下当前线程 —— 多线程模式下设备会在
            // 渲染线程上创建。DeviceThreadId 在 Thread.Start 之后赋值（见下方）；
            // 单线程模式下 Start 会认领当前线程，那时当前线程才是设备线程。

            // 创建期的 vsync 偏好作为「最近一次请求」的初值，
            // 否则第一次 RequestVSync 会误判为「值没变」而不生效。
            vsyncRequested = SyncToVerticalBlank;

            var info = MainSwapchainCreateInfo;

            if (
                TargetApplication.TryGetModule<WindowModule>(out var window)
                && window.Inited
            )
            {
                // 尺寸来源与交换链来源是两件事：即使调用方自己给了
                // MainSwapchainCreateInfo（含别的窗口），主交换链仍可能需要
                // 跟随窗口尺寸 —— 但那个窗口不归我们管，所以只在
                // AutoBindWindow 时接管。
                if (info == null && AutoBindWindow)
                {
                    info = new SwapchainCreateInfo
                    {
                        SyncToVerticalBlank = SyncToVerticalBlank,
                        // 用真实像素尺寸：HiDPI 下用逻辑尺寸建交换链会被后端静默拒绝呈现。
                        Width = (uint)window.Window.PixelSize.X,
                        Height = (uint)window.Window.PixelSize.Y,
                        Window = window.Window,
                    };
                }

                if (AutoBindWindow)
                {
                    // 交换链尺寸不会自己跟随窗口：
                    //   - Veldrid 的底层的 <c>Swapchain</c> 尺寸固定在创建时，
                    //     窗口被 WM 调整后 framebuffer 仍是旧尺寸，present 时
                    //     内容被拉伸 —— 表现为「两个后端画面位置/比例不一样」；
                    //   - SDL3 每次 acquire 都拿真实尺寸，所以它总是对的。
                    // 必须由这里接线，否则两个后端的呈现结果必然分叉。
                    boundWindowModule = window;
                    window.Window.Resized += OnWindowResized;
                }
            }

            MainSwapchainCreateInfo = info;

            // ---- 起渲染线程，并在它上面创建设备 ----
            //
            // <b>顺序是硬性的</b>：设备建在哪条线程，之后所有 GPU 调用
            //（管线、纹理、命令缓冲、交换链）就只能在同一条线程。
            // 因此线程必须先就绪，Device 才能在它上面创建。
            //
            // 渲染线程声明了 RequiresOwnThread，所以两种模式下 Start 都会把
            // 它那条线程真正起起来（等 ThreadId 就绪），设备因此总在它上面创建。
            Thread = new RenderWorkerThread();
            Thread.Start(TargetApplication);
            ThreadId = Thread.ThreadId;

            // 设备线程 = 渲染线程。必须在 Start 之后取 —— Start 之前 ThreadId 还是 0。
            DeviceThreadId = Thread.ThreadId;

            try
            {
                Thread.Invoke(
                    () =>
                    {
                        Device = CreateDevice(info, out var chain);
                        MainSwapchain = chain;
                    },
                    "create device",
                    TimeSpan.FromSeconds(30)
                );
            }
            catch
            {
                // 建设备失败：线程已经起来了，必须收掉，否则它会一直空转，
                // 而且 Application 的桶里会留下一个指向半初始化模块的线程。
                TargetApplication.UnRegisterThread(Thread);
                Thread = null;
                ThreadId = 0;
                throw;
            }

            if (Device == null)
                throw new InvalidOperationException($"{GetType().Name} failed to create a device.");
        }

        /// <summary>
        /// 渲染线程。所有 GPU 资源操作都必须经由它。
        /// <para>
        /// 为 <c>null</c> 说明还没 Init —— 调用方应先检查 <see cref="Inited"/>。
        /// </para>
        /// </summary>
        public RenderWorkerThread Thread { get; private set; }

        /// <summary>
        /// 渲染线程的 ID。<see cref="DeviceThreadId"/> 与它相同 ——
        /// 保留后者是因为语义不同（一个描述设备归属，一个描述线程本身）。
        /// </summary>
        public int ThreadId { get; private set; }

        /// <summary>
        /// 在渲染线程上执行 GPU 操作并等待完成。
        /// <para>
        /// <b>所有</b>创建/释放 GPU 资源的代码都应走这里，包括
        /// 其它模块的 <c>Init</c>（管线、资源布局、纹理）。
        /// 已经在渲染线程上时直接执行。
        /// </para>
        /// </summary>
        public void OnGpuThread(Action work, string name = null)
        {
            if (Thread == null)
            {
                // 还没 Init：无法保证线程正确，直接执行并留下线索。
                Log.Warning($"[{GetType().Name}] OnGpuThread(\"{name}\") before Init; running inline.");
                work();
                return;
            }

            Thread.Invoke(work, name);
        }

        /// <summary>在渲染线程上执行并取回结果。</summary>
        public T OnGpuThread<T>(Func<T> work, string name = null)
        {
            T result = default;
            OnGpuThread(() => result = work(), name);
            return result;
        }

        /// <summary>
        /// 窗口尺寸变化的回调：只记下新尺寸，不在事件线程上碰交换链。
        /// </summary>
        private void OnWindowResized()
        {
            var target = boundWindowModule?.Window;
            if (target == null)
                return;

            var pixel = target.PixelSize;

            lock (resizeLock)
                pendingResize = ((int)pixel.X, (int)pixel.Y);
        }

        /// <summary>
        /// 把待处理的窗口尺寸变化落到主交换链上。每帧渲染前调用一次。
        /// <para>
        /// 没有待处理项时是纯读操作，可以无条件调用。
        /// </para>
        /// <para>
        /// 只处理主交换链：其它交换链（离屏 / 额外窗口）的尺寸由创建者负责，
        /// 本模块不替它们做决定。
        /// </para>
        /// </summary>
        public void ApplyPendingResize()
        {
            // 每帧都会走到这里，用它当「当前是不是设备线程」的哨兵。
            AssertDeviceThread(nameof(ApplyPendingResize));

            int width;
            int height;

            lock (resizeLock)
            {
                if (pendingResize is not { } size)
                    return;

                pendingResize = null;
                (width, height) = size;
            }

            // 最小化时窗口像素尺寸会是 0（某些平台），此时不能 resize ——
            // Vulkan 不接受 0 尺寸的交换链，SDL3 侧也不该把缓存刷成 0。
            if (width <= 0 || height <= 0)
                return;

            try
            {
                MainSwapchain?.Resize(width, height);
                Log.Debug($"[{GetType().Name}] swapchain resized with window: {width}x{height}");
            }
            catch (Exception ex)
            {
                // 不抛：一次 resize 失败（例如交换链正在重建）不该打断渲染循环，
                // 下一个 Resized 事件会再次尝试。
                Log.Error($"[{GetType().Name}] swapchain resize({width}x{height}) failed: {ex}");
            }
        }

        protected override void OnDispose()
        {
            if (boundWindowModule?.Window is { } window)
                window.Resized -= OnWindowResized;
            boundWindowModule = null;

            lock (resizeLock)
                pendingResize = null;

            // 释放也必须在渲染线程上：交换链与设备都属于那条线程。
            if (Thread != null)
            {
                try
                {
                    Thread.Invoke(
                        () =>
                        {
                            // 交换链先交给设备延迟释放，再排空设备 —— 顺序反了会在
                            // Veldrid 上「引用已释放资源」抛异常。
                            if (MainSwapchain != null)
                                Device?.DisposeWhenIdle(MainSwapchain);
                            Device?.WaitForIdle();
                            Device?.Dispose();
                        },
                        "dispose device",
                        TimeSpan.FromSeconds(10)
                    );
                }
                catch (Exception ex)
                {
                    // 不抛：这里已在拆除路径上，抛出去会让后面的模块得不到释放。
                    Log.Error($"[{GetType().Name}] dispose on render thread failed: {ex}");
                }

                // 停线程本身。停在释放之后：否则释放动作没人执行。
                TargetApplication?.UnRegisterThread(Thread);
                Thread = null;
            }
            else
            {
                // 没起过线程（Init 失败）：就地尽力释放。
                if (MainSwapchain != null)
                    Device?.DisposeWhenIdle(MainSwapchain);
                Device?.WaitForIdle();
                Device?.Dispose();
            }

            MainSwapchain = null;
            Device = null;
            ThreadId = 0;
            DeviceThreadId = 0;

            // 允许对象被重置后重新 Init（AppModule.Reset 的语义），
            // 否则新的 mismatch 判定会被上一轮的结果吞掉。
            deviceThreadMismatchReported = false;
        }

        /// <summary>
        /// 建设备（并尽力同时建主交换链）。
        /// <para>
        /// <b>为什么交给实现决定顺序</b>：Veldrid 的 Vulkan 后端必须在建设备时就带上
        /// surface，否则 present queue family 定不下来 —— 交换链能建成功但呈现不出去
        /// （窗口存在、内容永不更新）。SDL3 没这个要求，可以先设备后交换链。
        /// 两者都必须通过这一个出口返回，调用方才不用按后端分支。
        /// </para>
        /// </summary>
        /// <param name="info">交换链参数；null 表示无窗口场景（离屏 / 测试）。</param>
        /// <param name="swapchain">主交换链；无窗口时为 null。</param>
        protected abstract IGraphicsDevice CreateDevice(
            SwapchainCreateInfo? info,
            out ISwapchain swapchain
        );
    }
}
