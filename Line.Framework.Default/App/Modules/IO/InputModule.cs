using System.Numerics;
using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Default.IO;
using Line.Framework.Default.IO.Input;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.App.Modules.IO
{
    /// <summary>
    /// 输入模块：持有 <see cref="InputManager"/>，并用一条自己的线程把
    /// <see cref="WindowModule"/> 的事件流泵进来。
    /// <para>
    /// <b>为什么单独成模块</b>：窗口模块的职责边界是「有没有一个能用的窗口」，
    /// 它不该决定「事件多久泵一次」—— 那是输入延迟问题，属于输入层。
    /// 拆开之后的三条时间线互相独立：
    /// </para>
    /// <list type="bullet">
    /// <item><b>窗口/输入</b>：本模块（<see cref="InputEventThread"/>）。</item>
    /// <item><b>渲染</b>：<c>GPUModule</c> 的渲染线程（<c>AutoRendererModule</c> 挂载）。</item>
    /// <item><b>逻辑更新</b>：<b>不属于框架</b>，由使用方自己起线程（见 <see cref="AppThread"/>）。</item>
    /// </list>
    /// <para>
    /// 它实现 <see cref="IHost"/>：<see cref="InputManager"/> 只需要
    /// 「缩放多少、窗口多大、事件从哪来」，这些都在这里。
    /// <b>尺寸/缩放只是转发</b> —— <see cref="Scale"/> 由 <c>UIModule</c> 写入，
    /// 因为「UI 这一帧按几倍排版」是 UI 层的事，但输入换算必须用同一个数。
    /// </para>
    /// <para>
    /// 挂载顺序：<b>必须在 <see cref="WindowModule"/> 之后</b>
    /// （要读它的平台判定与泵间隔），且在 <c>UIModule</c> 之前。
    /// </para>
    /// </summary>
    public sealed class InputModule : AppModule, IHost
    {
        public override Type Group => typeof(InputModule);

        private WindowModule windowModule;
        private InputEventThread eventThread;

        /// <summary>
        /// 模块化输入管理器：只做事件分发，默认<b>不挂任何处理器</b>。
        /// 需要哪些能力由使用方自己 <see cref="InputManager.RegisterHandler"/>。
        /// </summary>
        public InputManager Input { get; private set; }

        /// <summary>旧输入 API 的门面；未挂载的处理器被调用时抛
        /// <see cref="NotSupportedException"/>。</summary>
        public LegacyInputManager Legacy { get; private set; }

        /// <summary>UI 等旧接口读取输入时走的门面（显式实现，避免与
        /// <see cref="Input"/> 同名冲突）。</summary>
        IInputRoot IHost.Input => Legacy;

        /// <summary>
        /// 初始化时自动挂载默认的鼠标 / 键盘 / 触摸处理器。
        /// <para>
        /// 默认 <c>false</c>：输入层刻意不替使用方决定能力集合。
        /// <b>必须在把模块加入应用之前设置</b>（<c>AddModule</c> 会立即 Init）。
        /// 需要更大的自由度时保持 <c>false</c>，在 Init 之后自行注册。
        /// </para>
        /// </summary>
        public bool AutoMountDefaultHandlers { get; set; }

        /// <summary>
        /// 一次性挂载默认的鼠标 / 键盘 / 触摸处理器。
        /// <para>
        /// 默认不挂 —— 这是显式选择；也可以只挂其中一两个，
        /// 或换成自定义实现。
        /// </para>
        /// </summary>
        public void MountDefaultHandlers()
        {
            if (!Input.TryGetHandler<MouseHandler>(out _))
                Input.RegisterHandler(new MouseHandler());

            if (!Input.TryGetHandler<KeyboardHandler>(out _))
                Input.RegisterHandler(new KeyboardHandler());

            if (!Input.TryGetHandler<TouchHandler>(out _))
                Input.RegisterHandler(new TouchHandler());

            if (!Input.TryGetHandler<GamepadHandler>(out _))
                Input.RegisterHandler(new GamepadHandler());

            if (!Input.TryGetHandler<JoystickHandler>(out _))
                Input.RegisterHandler(new JoystickHandler());

            if (!Input.TryGetHandler<MidiHandler>(out _))
                Input.RegisterHandler(new MidiHandler());
        }

        /// <summary>事件泵线程（诊断/绑核用；正常情况下不需要碰它）。</summary>
        public InputEventThread EventThread => eventThread;

        /// <summary>
        /// 内容缩放（UI 坐标 = 窗口逻辑坐标 × 本值）。
        /// <para>
        /// <b>由 UI 层写入</b>：这个数同时被两处读取 ——
        /// UI 用它做布局，输入用它把窗口坐标换算到 UI 空间。
        /// 两处必须是同一个值，所以只留一个字段，谁都不能自己算一遍。
        /// </para>
        /// </summary>
        public float Scale { get; set; } = 1f;

        /// <summary>窗口逻辑尺寸（未乘 <see cref="Scale"/>）。</summary>
        public Vector2 Size => windowModule?.Window?.Size ?? default;

        /// <summary>像素尺寸（已含 HiDPI）。</summary>
        public Vector2 PixelSize => windowModule?.Window?.PixelSize ?? default;

        public bool TextInput
        {
            get => windowModule?.Window?.Attributes.TextInput ?? false;
            set
            {
                if (windowModule?.Window is { } w)
                    w.Attributes.TextInput = value;
            }
        }

        public bool EnableMouseRelative
        {
            get => windowModule?.Window?.Attributes.RelativeMouse ?? false;
            set
            {
                if (windowModule?.Window is { } w)
                    w.Attributes.RelativeMouse = value;
            }
        }

        public float MouseSpeedScale
        {
            get => windowModule?.Window?.Attributes.MouseSpeedScale ?? 1f;
            set
            {
                if (windowModule?.Window is { } w && value > 0)
                    w.Attributes.MouseSpeedScale = value;
            }
        }

        /// <summary>
        /// <see cref="IHost.SetCursorPosition"/>：转发给窗口（窗口逻辑坐标）。
        /// 窗口模块未就绪或窗口不支持时什么也不做。
        /// </summary>
        public void SetCursorPosition(Vector2 position)
        {
            windowModule?.Window?.SetCursorPosition(position);
        }

        // 剪贴板是宿主平台的事 —— Core 的 InputManager 只做转发。
        // 默认后端用 SDL3 的系统剪贴板。
        public string GetClipboardText() => SDL3.SDL.GetClipboardText() ?? string.Empty;

        public bool SetClipboardText(string text) => SDL3.SDL.SetClipboardText(text ?? "");

        /// <summary>
        /// 输入事件流：直接转发给 <see cref="WindowModule.OnEvent"/>。
        /// <para>
        /// 不做二级缓冲。加一层自己的 event 只会制造「两个事件源」，
        /// 而顺序保证靠的就是泵线程上的串行 await —— 那本来就是窗口模块的实现细节。
        /// </para>
        /// </summary>
        public event Func<IWindowEvent, Task> OnEvent
        {
            add
            {
                if (windowModule == null)
                    throw new InvalidOperationException(
                        "InputModule is not initialized yet; cannot subscribe to events."
                    );
                windowModule.OnEvent += value;
            }
            remove
            {
                if (windowModule != null)
                    windowModule.OnEvent -= value;
            }
        }

        protected override void Init()
        {
            if (!TargetApplication.TryGetModule<WindowModule>(out var w) || !w.Inited)
                throw new InvalidOperationException(
                    "InputModule requires a WindowModule (any backend)."
                );

            windowModule = w;

            // 外设子系统：手柄/摇杆事件需要 SDL 的 Gamepad/Joystick 子系统已初始化
            // （引用计数，本模块退出时只回收自己拿的那一次）。MIDI 不依赖 SDL。
            var wantFlags = SDL3.SDL.InitFlags.Gamepad | SDL3.SDL.InitFlags.Joystick;
            // 无论子系统此前是否已被其他模块初始化，都自己 InitSubSystem 拿一份引用
            // （SDL 引用计数语义）：否则先初始化的一方退出时会销毁子系统，而本模块仍在依赖它。
            // 失败时不算拥有，OnDispose 就不会去减别人持有的引用计数。
            ownsPeripheralSubsystem = SDL3.SDL.InitSubSystem(wantFlags);
            if (!ownsPeripheralSubsystem)
                Log.Warning($"[InputModule] SDL_InitSubSystem(Gamepad|Joystick) failed: {SDL3.SDL.GetError()}");
            SDL3.SDL.SetGamepadEventsEnabled(true);
            SDL3.SDL.SetJoystickEventsEnabled(true);
            // 模块启动时允许跟踪器打开句柄（上次 CloseAll 会关闭接受开关）
            // 枚举当前已连接设备并补发 Connected（子系统已被其他模块初始化过时 SDL 不会重发 Added）
            var alreadyConnected = SDL3DeviceTracker.Enable();
            MidiInputDevice.SyncTimeBaseToSdl();

            // 以本模块为宿主 —— InputManager 只会读 Scale / Size /
            // EnableMouseRelative / TextInput / OnEvent，都是本类提供的。
            Input = new InputManager(this);
            Legacy = new LegacyInputManager(Input);

            if (AutoMountDefaultHandlers)
                MountDefaultHandlers();

            // 枚举出的已连接设备补发 Connected，让 Handlers 建立状态（时间基准与 SDL 事件一致）
            try
            {
                var connectTime = TimeSpan.FromMilliseconds((long)SDL3.SDL.GetTicks());
                foreach (var (isGamepad, id) in alreadyConnected)
                {
                    if (isGamepad)
                    {
                        string name = SDL3.SDL.GetGamepadNameForID(id);
                        Input?.TryDispatch(GamepadEvent.Connected(w.Window, connectTime, (int)id, name));
                    }
                    else
                    {
                        string name = SDL3.SDL.GetJoystickNameForID(id);
                        Input?.TryDispatch(JoystickEvent.Connected(w.Window, connectTime, (int)id, name));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[InputModule] failed to report already-connected devices: {ex.Message}");
            }

            // 「能不能跨线程泵」由窗口模块判定（它知道平台与驱动）——
            // 那是唯一需要「必须留在应用线程」的地方，见 RequiresAppThread。
            // 「泵多快」也先沿用它的默认值；此后运行期改 EventPumpInterval
            // 会通过 PumpIntervalChanged 通知到这条线程。
            bool canOwnThread = w.UseDedicatedEventThread;

            eventThread = new InputEventThread(this)
            {
                Priority = 200,
                Interval = w.EventPumpInterval,
                CanUseOwnThread = canOwnThread,
            };
            TargetApplication.RegisterThreads([eventThread]);

            w.PumpIntervalChanged = interval =>
            {
                if (eventThread != null)
                    eventThread.Interval = interval;
            };

            Log.Debug(
                $"[InputModule] event pump: "
                    + $"mode={(canOwnThread ? "own-thread" : "app-loop")}, "
                    + $"interval={w.EventPumpInterval.TotalMilliseconds:0.##}ms, "
                    + $"source={(w.MultiThreadPumpEvents is null ? "auto" : "explicit")}, "
                    + $"driver={SDL3.SDL.GetCurrentVideoDriver()}"
            );
        }

        /// <summary>泵一轮事件并分发。由 <see cref="InputEventThread"/> 调用。</summary>
        internal Task PumpOnce() => windowModule?.PumpAndDispatch() ?? Task.CompletedTask;

        /// <summary>
        /// <b>拆除第一步：停掉泵线程。</b>
        /// <para>
        /// 事件分发会回调到 UI（输入框、焦点），而在资源被释放之后再分发事件
        /// 就是「对已死的字体 / 纹理动手」。所以必须早于任何资源释放。
        /// </para>
        /// </summary>
        protected internal override void OnShutdown()
        {
            StopEventThread();
            base.OnShutdown();
        }

        private void StopEventThread()
        {
            if (eventThread == null)
                return;

            TargetApplication?.UnRegisterThread(eventThread);
            eventThread = null;
        }

        private bool ownsPeripheralSubsystem;

        protected override void OnDispose()
        {
            // 幂等：正常路径上 OnShutdown 已经停过了。
            StopEventThread();
            // 无论子系统是不是本模块初始化的，都要关掉连接事件里打开的句柄并归还自己拿的引用。
            SDL3DeviceTracker.CloseAll();
            if (ownsPeripheralSubsystem)
            {
                SDL3.SDL.QuitSubSystem(SDL3.SDL.InitFlags.Gamepad | SDL3.SDL.InitFlags.Joystick);
                ownsPeripheralSubsystem = false;
            }

            if (windowModule != null)
                windowModule.PumpIntervalChanged = null;

            Input = null;
            Legacy = null;
            windowModule = null;
        }
    }

    /// <summary>
    /// 输入泵线程：每轮调用 <see cref="InputModule.PumpOnce"/>，事件在那里
    /// 串行分发给 <see cref="InputManager"/> 与任何订阅者。
    /// <para>
    /// 它和别的线程没有形态区别 —— <see cref="Do"/> 就是「泵一次」。
    /// 唯一特别的是<b>能不能拥有自己的线程</b>，由
    /// <see cref="WindowModule.UseDedicatedEventThread"/> 决定：
    /// </para>
    /// <list type="bullet">
    /// <item><b>能</b>（X11 等）：拥有自己的线程，泵不会被渲染阻塞。</item>
    /// <item><b>不能</b>（Wayland / Windows）：<see cref="RequiresAppThread"/> 为真，
    ///       永远留在应用循环线程上 —— 跨线程泵会死锁或行为未定义。</item>
    /// </list>
    /// </summary>
    public sealed class InputEventThread : AppThread
    {
        private readonly InputModule module;

        /// <summary>
        /// 能否在独立线程上泵。<c>false</c> 时强制留在应用循环
        /// （见 <see cref="RequiresAppThread"/>）。
        /// </summary>
        public bool CanUseOwnThread { get; set; } = true;

        /// <summary>
        /// <b>不能跨线程泵时</b>必须留在应用循环线程。
        /// <para>
        /// 理由是平台约束，不是偏好：Windows 要求主线程，Wayland 下
        /// <c>wl_display</c> 与创建窗口的线程绑定，换线程 dispatch 会直接卡死。
        /// 所以这时不能让它被 <see cref="Application.MultiThread"/> 甩到别的线程上。
        /// </para>
        /// </summary>
        public override bool RequiresAppThread => !CanUseOwnThread;

        /// <summary>
        /// 事件泵是尽力而为的轮询：积压时一口气泵完即可，不适合为了追回相位
        /// 把两次泵压在一起（那只会让一次积压滚成连续满负荷）。
        /// </summary>
        public override bool CompensateExtraTime => false;

        public InputEventThread(InputModule module)
        {
            this.module = module ?? throw new ArgumentNullException(nameof(module));
            Interval = TimeSpan.FromMilliseconds(1);

            // 类名是 InputEventThread，日志里写 InputThread 更短也更好读。
            // 用赋值而不是重写属性：基类要靠 Name 去登记日志名（见 AppThread.Name）。
            Name = "InputThread";
        }

        protected internal override void OnStart() { }

        /// <summary>
        /// <b>一轮 = 泵一次</b>。定拍与异常隔离都在外面
        /// （<see cref="Application.OnProcess"/> 或线程侧 <c>RunWorker</c>）。
        /// <para>
        /// 这里<b>必须同步</b>（<c>GetAwaiter().GetResult()</c>，不能 await）：
        /// 没有 SynchronizationContext 时 awaits 的续体会甩到线程池，于是后续的
        /// <c>PumpEvents</c> 就不在 <see cref="AppThread.ThreadId"/> 宣称的线程上了。
        /// 后果有两层：Wayland / Windows 要求事件泵固定在特定线程（行为未定义）；
        /// 处理器里若调 <c>Invoke</c>，<c>OnThread</c> 会判成 false → 入队后等，
        /// 而只有本线程会取邮箱 → 自我死锁。
        /// </para>
        /// </summary>
        protected internal override Task Do(CancellationToken token)
        {
            module.PumpOnce().GetAwaiter().GetResult();
            return Task.CompletedTask;
        }

        protected override void OnDispose() { }
    }
}
