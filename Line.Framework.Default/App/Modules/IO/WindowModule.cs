using Line.Framework.Default.IO;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.App.Modules.IO
{
    /// <summary>
    /// 窗口模块（抽象契约）：向应用提供一个 <see cref="IWindow"/>，
    /// 并负责把它的输入事件流分发给订阅者。
    /// <para>
    /// 具体用 SDL3 还是 SDL2 由派生模块决定，消费方按 <see cref="WindowModule"/> 取用。
    /// 原先那个 <c>bool usingSDL2</c> 开关已经消除 —— 一个类里按后端 if/else
    /// 正是「官方偏袒某个后端」的形态，加第三个后端时还会再插一个分支。
    /// </para>
    /// <para>
    /// <b>本模块承担了旧 <c>WindowType</c> 里「泵事件 + 分发」那一半职责</b>，
    /// 但不含 UI 根、资源、渲染循环 —— 那些各自有模块。
    /// <c>WindowType</c> 之所以必须整个被替换，就是因为它把这四件事揉在了一个类里。
    /// </para>
    /// </summary>
    public abstract class WindowModule : AppModule
    {
        /// <summary>所有窗口实现注册在同一个组下。</summary>
        public override Type Group => typeof(WindowModule);

        public virtual IWindow Window { get; protected set; }

        protected virtual WindowCreateInfo WindowCreateInfo { get; init; }

        /// <summary>
        /// 输入事件流（序列语义：不可丢、必须保序）。
        /// <para>
        /// 处理器按订阅顺序<b>串行 await</b>：并发分发会让
        /// 「先 KeyDown 再 KeyUp」的顺序在不同的续体里失效。
        /// 单个处理器抛异常不会打断整条链 —— 否则一个订阅者写错，
        /// 后面所有人都再也收不到事件。
        /// </para>
        /// </summary>
        public event Func<IWindowEvent, Task> OnEvent;

        /// <summary>逐事件打日志（排查用，会很吵）。</summary>
        public virtual bool EnableEventOutput { get; set; }

        /// <summary>
        /// 是否用独占线程泵事件。
        /// <para>
        /// <b>null（默认）= 按平台自动选</b>：
        /// </para>
        /// <list type="bullet">
        /// <item><b>Linux</b>：<c>true</c>。SDL 的事件队列是进程级的、与 GPU
        ///       调用无关，单独开线程泵掉不会与渲染抢占，输入延迟不再等于帧时长。</item>
        /// <item><b>其他平台</b>：<c>false</c>。SDL 没有承诺
        ///       <c>SDL_PumpEvents</c> 可跨线程，Windows 上明确要求主线程。
        ///       宁可让输入等一帧，也不能冒「偶发事件丢失 / 崩溃」的险。</item>
        /// </list>
        /// <para>
        /// 显式赋值可覆盖自动选择 —— 例如在某些合成器下发现在线程里泵反而不稳，
        /// 可以直接置 <c>false</c> 退回节拍型（跑在 Application 的循环线程上）。
        /// </para>
        /// </summary>
        public bool? MultiThreadPumpEvents { get; set; }

        /// <summary>
        /// 实际生效的取值：显式设置优先，否则按平台决定。
        /// </summary>
        public bool UseDedicatedEventThread => MultiThreadPumpEvents ?? OperatingSystem.IsLinux();

        /// <summary>泵事件并分发的线程；无窗口时为 null。</summary>
        public WindowEventThread EventThread { get; protected set; }

        protected WindowModule(WindowCreateInfo createInfo)
        {
            WindowCreateInfo = createInfo;
        }

        protected override void Init()
        {
            Window = CreateWindow(WindowCreateInfo);

            // 派生实现里失败必须抛，不能留一个 null 窗口给下游 ——
            // 否则问题会在 GPU 模块取 PixelSize 时才以 NRE 的形式暴露。
            if (Window == null)
                throw new InvalidOperationException($"{GetType().Name} failed to create a window.");

            // 窗口真被后端接受了吗？Wayland 下「窗口对象存在」不等于「窗口已上屏」，
            // 这几行能在出问题时直接排除「窗口根本没建」的分支。
            Log.Debug(
                $"[{GetType().Name}] window created: "
                    + $"exists={Window.Exists}, "
                    + $"visible={Window.Visible}, "
                    + $"size={Window.Size}, "
                    + $"pixel={Window.PixelSize}, "
                    + $"driver={SDL3.SDL.GetCurrentVideoDriver()}"
            );

            // 事件泵 + 分发。
            //
            // 必须是独立节拍而不是「谁想起来谁泵」：SDL 的事件队列是进程级的，
            // 而 Wayland 下窗口要收到 configure 才会被映射 —— 那些事件只能靠
            // PumpEvents 取，晚一步就是「窗口不出现」。
            //
            // 至于是「独占线程」还是「Application 循环上的节拍」，
            // 由 <see cref="UseDedicatedEventThread"/> 决定（见属性说明）。
            var dedicated = UseDedicatedEventThread;
            EventThread = new WindowEventThread(this)
            {
                Priority = 200,
                Interval = TimeSpan.FromMilliseconds(1),
                ForceDedicated = dedicated,
            };
            TargetApplication.RegisterThreads([EventThread]);

            Log.Debug(
                $"[{GetType().Name}] event pump: "
                    + $"mode={(dedicated ? "dedicated-thread" : "app-loop-tick")}, "
                    + $"source={(MultiThreadPumpEvents is null ? "auto" : "explicit")}"
            );
        }

        /// <summary>
        /// 泵一次事件并分发出去。由 <see cref="WindowEventThread"/> 每轮调用。
        /// </summary>
        internal async Task PumpAndDispatch()
        {
            var window = Window;
            if (window == null)
                return;

            window.PumpEvents();

            while (window.PollEvent(out var evt))
            {
                if (EnableEventOutput)
                    Log.Debug($"Event:{evt.GetType().Name}");

                await DispatchEvent(evt);
            }
        }

        /// <summary>
        /// 串行分发给所有订阅者。
        /// </summary>
        internal async Task DispatchEvent(IWindowEvent evt)
        {
            var handlers = OnEvent;
            if (handlers is null)
                return;

            foreach (var d in handlers.GetInvocationList())
            {
                if (d is not Func<IWindowEvent, Task> h)
                    continue;

                try
                {
                    await h(evt);
                }
                catch (Exception ex)
                {
                    Log.Error($"[{GetType().Name}] event handler threw (isolated): {ex}");
                }
            }
        }

        protected abstract IWindow CreateWindow(WindowCreateInfo createInfo);

        /// <summary>
        /// <b>拆除第一步：停掉事件泵。</b>
        /// <para>
        /// 事件分发会回调到 UI / 输入模块，而在资源被释放之后再分发事件
        /// 就是「对已死的字体 / 纹理动手」。所以必须在任何资源释放之前停掉。
        /// </para>
        /// </summary>
        protected internal override void OnShutdown()
        {
            StopEventThread();
            base.OnShutdown();
        }

        private void StopEventThread()
        {
            if (EventThread == null)
                return;

            TargetApplication?.UnRegisterThread(EventThread);
            EventThread = null;
        }

        protected override void OnDispose()
        {
            // 幂等：正常路径上 OnShutdown 已经停过了。
            StopEventThread();

            Window?.Dispose();
            Window = null;
        }
    }

    /// <summary>
    /// 窗口事件线程：泵事件 → 逐条分发。
    /// <para>
    /// <b>两种运行模式</b>，由 <see cref="WindowModule.MultiThreadPumpEvents"/> 决定：
    /// </para>
    /// <list type="bullet">
    /// <item><b>独占线程</b>（<c>IsDedicated = true</c>）：自己写循环，
    ///       每轮泵一次、休眠 <see cref="AppThread.Interval"/>。
    ///       渲染一帧要几十毫秒（等交换链图像），分开之后两者互不阻塞。</item>
    /// <item><b>节拍型</b>（<c>IsDedicated = false</c>）：<see cref="Do"/> 只跑一轮，
    ///       由 <see cref="Application.OnProcess"/> 派发，跑在 Application 的循环线程上。
    ///       用于 SDL 没有承诺可以跨线程泵事件的平台（Windows 要求主线程）。</item>
    /// </list>
    /// </summary>
    public sealed class WindowEventThread : AppThread
    {
        private readonly WindowModule module;

        /// <summary>
        /// 强制指定的模式；<c>null</c> 表示按平台默认（这里恒为独占，
        /// 由 <see cref="WindowModule"/> 显式传值覆盖）。见 <see cref="IsDedicated"/>。
        /// </summary>
        public bool? ForceDedicated { get; set; }

        public override bool IsDedicated => ForceDedicated ?? true;

        public WindowEventThread(WindowModule module)
        {
            this.module = module ?? throw new ArgumentNullException(nameof(module));
            Interval = TimeSpan.FromMilliseconds(1);
        }

        protected internal override void OnStart() { }

        protected internal override Task Do(CancellationToken token)
        {
            // 节拍型：只跑一轮，交给 Application 定时重复调用。
            if (!IsDedicated)
                return module.PumpAndDispatch();

            // 独占型：自己跑满整个生命周期。
            return RunDedicatedLoop(token);
        }

        private async Task RunDedicatedLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // 邮箱优先：窗口操作（raise / 图标 / 属性）必须在这条线程上。
                ProcessMessages();

                try
                {
                    // 分发链在 Module 里是串行 await 的，所以这里 await 它 ——
                    // 不 fire-and-forget，否则「上一批事件还没处理完就开始下一批」。
                    await module.PumpAndDispatch();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Error($"[{Name}] event pump threw: {ex}");
                }

                // 1ms 轮询：SDL 没有可等待的事件句柄，只能轮询。
                try
                {
                    await Task.Delay(Interval, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        protected override void OnDispose() { }
    }

    /// <summary>SDL3 窗口。</summary>
    public sealed class SDL3WindowModule(WindowCreateInfo createInfo) : WindowModule(createInfo)
    {
        protected override IWindow CreateWindow(WindowCreateInfo info) => new SDL3Window(info);
    }

    /// <summary>
    /// SDL2 窗口。
    /// <para>
    /// ⚠️ 限制不变：给不了 <c>SDL_Window*</c>，因此只能配 <see cref="Graphics.VeldridGPUModule"/>；
    /// <c>PixelSize</c> 退化为逻辑尺寸；与 SDL3 同进程会抢键盘/鼠标。
    /// </para>
    /// </summary>
    public sealed class SDL2WindowModule(WindowCreateInfo createInfo) : WindowModule(createInfo)
    {
        protected override IWindow CreateWindow(WindowCreateInfo info) => new SDL2Window(info);
    }
}
