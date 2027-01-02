using Line.Framework.Default.IO;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using TedToolkit.Annotations.Const;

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

        protected virtual WindowCreateInfo WindowCreateInfo { [return: Const] get; init; }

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
        /// 是否允许在独立线程上泵事件。
        /// <para>
        /// <b>null（默认）= 按平台 + 驱动自动选</b>：
        /// </para>
        /// <list type="bullet">
        /// <item><b>Linux + X11</b>：<c>true</c>。X11 协议允许任意线程收发，
        ///       泵事件不占应用循环，输入延迟不再等于帧时长。</item>
        /// <item><b>Linux + Wayland</b>：<c>false</c>。见下方说明，
        ///       这里跨线程泵会直接卡死。</item>
        /// <item><b>其他平台</b>：<c>false</c>。SDL 没有承诺
        ///       <c>SDL_PumpEvents</c> 可跨线程，Windows 上明确要求主线程。</item>
        /// </list>
        /// <para>
        /// 注意这只影响「能不能用自己的线程」：<c>false</c> 时事件泵仍在跑，
        /// 只是留在应用循环上（见 <c>InputEventThread.RequiresAppThread</c>）。
        /// </para>
        /// <para>
        /// <b>Wayland 为什么必须单线程泵</b>：<c>wl_display</c> 的事件队列
        /// 与线程绑定。窗口在应用线程创建，那么 <c>configure</c> 事件必须由
        /// 应用线程 dispatch 才能推进窗口状态；而
        /// <c>SDL_ClaimWindowForGPUDevice</c>（在渲染线程调用）要等窗口
        /// 至少收到一次 configure。两个线程各持 SDL 内部锁互相等待 ——
        /// 表现为 claim 永久阻塞、启动卡死。
        /// </para>
        /// <para>
        /// 显式赋值可覆盖自动选择。
        /// </para>
        /// </summary>
        public bool? MultiThreadPumpEvents { get; set; }

        /// <summary>
        /// 实际生效的取值：显式设置优先，否则按平台 / 驱动决定。
        /// <para>
        /// 注意「驱动」要等窗口建好才知道，所以本属性<b>只在 Init 里、
        /// 窗口创建之后</b>有意义（<see cref="Init"/> 正是这么用的）。
        /// </para>
        /// </summary>
        public bool UseDedicatedEventThread =>
            MultiThreadPumpEvents ?? DefaultUseDedicatedEventThread();

        /// <summary>
        /// 自动判断。Wayland 下返回 <c>false</c>，其余 Linux 会话（X11）返回 <c>true</c>。
        /// </summary>
        private bool DefaultUseDedicatedEventThread()
        {
            if (!OperatingSystem.IsLinux())
                return false;

            // 以 SDL 实际选中的驱动为准，而不是只看环境变量：
            // 会话里同时有 WAYLAND_DISPLAY 和 DISPLAY 时，最终可能仍跑在 x11 上。
            var driver = SDL3.SDL.GetCurrentVideoDriver();
            return !string.Equals(driver, "wayland", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 事件泵的轮询间隔（仅当它能拥有自己的线程时有效，见 <see cref="MultiThreadPumpEvents"/>）。
        /// <para>
        /// SDL 没有可等待的事件句柄，只能轮询。默认 1ms 是「尽量及时」的值：
        /// 调大直接增加输入延迟；调小<b>不会更快</b> —— 内核定时器粒度就在
        /// 1ms 量级，再小会让 <see cref="AppThread.HibernateUntil"/> 转为自旋，
        /// 白烧一个核。
        /// </para>
        /// <para>
        /// <b>节拍模式下无效</b>：那时事件泵由 <see cref="Application.OnProcess"/>
        /// 派发，节奏受 <see cref="Application.DefaultInterval"/> 限制。
        /// </para>
        /// </summary>
        public virtual TimeSpan EventPumpInterval
        {
            get => eventPumpInterval;
            set
            {
                // 负值按 0 处理（0 = 连续泵，不设人为下限）。
                //
                // 这里曾经把下限钳在 1ms，于是 `EventPumpInterval = 0.8ms`
                // 静默变成 1ms —— 调用方以为自己调了，实际没生效，
                // 排查输入延迟时会一直对不上账。下限归调度层
                //（Application.MinSleep，默认 0）决定，本模块不擅自加阀。
                if (value < TimeSpan.Zero)
                    value = TimeSpan.Zero;

                if (value == eventPumpInterval)
                    return;

                eventPumpInterval = value;

                // 泵线程现在归 <c>InputModule</c>：这里只发通知，由它改自己的节拍。
                PumpIntervalChanged?.Invoke(value);
            }
        }

        /// <summary>
        /// 泵间隔变化（<see cref="EventPumpInterval"/> 被改时触发）。
        /// <para>
        /// 用回调而不是让调用方持有线程引用：线程归 InputModule 所有，
        /// 而「间隔该多小」这个策略归窗口（只有它知道平台与驱动）。
        /// </para>
        /// </summary>
        internal Action<TimeSpan> PumpIntervalChanged;

        private TimeSpan eventPumpInterval = TimeSpan.FromMilliseconds(1);

        /// <summary>把窗口操作队列排空到应用线程的线程（仅独立事件泵时需要）。</summary>
        private WindowActionThread windowActionThread;

        protected WindowModule([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo createInfo)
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

            // 事件泵不在这里：泵线程归 InputModule（见其 InputEventThread）。
            // 本模块只负责「怎么泵一次」（PumpAndDispatch）与「该多快泵」（EventPumpInterval）。
            // 这样拆的理由：窗口后端只知道自己有什么限制（Wayland 不能跨线程泵），
            // 而输入层才知道「多久泵一次才够及时」。

            // 事件泵能跑在独立线程上时（X11），PumpEvents 不再经过应用线程，
            // 窗口操作队列如果跟着它排空，SDL 调用就落在了错误的线程上。
            // 另起一条必须留在应用线程的线程，专门把队列排空。
            if (Window is SDL3Window sdl3Window && UseDedicatedEventThread)
            {
                windowActionThread = new WindowActionThread(sdl3Window) { Priority = 300 };
                TargetApplication?.RegisterThreads([windowActionThread]);
            }
        }

        protected internal override void OnShutdown()
        {
            StopWindowActionThread();
            base.OnShutdown();
        }

        private void StopWindowActionThread()
        {
            if (windowActionThread == null)
                return;

            TargetApplication?.UnRegisterThread(windowActionThread);
            windowActionThread = null;
        }

        /// <summary>
        /// 在应用线程上排空 <see cref="SDL3Window"/> 的窗口操作队列。
        /// <para>
        /// 只在事件泵拥有独立线程时需要 —— 那时 <c>PumpEvents</c> 不是创建窗口的
        /// 那条线程，队列不能跟着它在输入线程上执行。
        /// </para>
        /// </summary>
        private sealed class WindowActionThread(SDL3Window window) : AppThread
        {
            public override bool RequiresAppThread => true;

            public override bool CompensateExtraTime => false;

            public override required int Priority { get; set; }

            public override TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(2);

            protected internal override void OnStart() { }

            protected internal override Task Do(CancellationToken token)
            {
                window.DrainWindowThreadActions();
                return Task.CompletedTask;
            }

            protected override void OnDispose() { }
        }

        /// <summary>
        /// 泵一次事件并分发出去。由 <c>InputModule</c> 的泵线程每轮调用 ——
        /// 本模块不再持有线程，「什么时候泵」归输入层。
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

        protected abstract IWindow CreateWindow([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo createInfo);

        protected override void OnDispose()
        {
            // 幂等：正常路径上 OnShutdown 已经停过了。
            StopWindowActionThread();

            Window?.Dispose();
            Window = null;
        }
    }

    /// <summary>SDL3 窗口。</summary>
    public sealed class SDL3WindowModule([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo createInfo) : WindowModule(createInfo)
    {
        protected override IWindow CreateWindow([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo info) => new SDL3Window(info);
    }

    /// <summary>
    /// SDL2 窗口。
    /// <para>
    /// ⚠️ 限制不变：给不了 <c>SDL_Window*</c>，因此只能配 <see cref="Graphics.VeldridGPUModule"/>；
    /// <c>PixelSize</c> 退化为逻辑尺寸；与 SDL3 同进程会抢键盘/鼠标。
    /// </para>
    /// </summary>
    public sealed class SDL2WindowModule([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo createInfo) : WindowModule(createInfo)
    {
        protected override IWindow CreateWindow([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo info) => new SDL2Window(info);
    }
}
