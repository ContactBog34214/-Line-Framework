using System.Numerics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.IO;
using Line.Framework.UI;

namespace Line.Framework.Default.App.Modules.UI
{
    /// <summary>
    /// UI 宿主模块：输入 + 缩放 + UI 根 + 逐帧节拍。
    /// <para>
    /// <b>它接管的正是旧 <c>WindowType</c> 里与渲染无关的那一半</b>：
    /// 输入管理器、<c>Scale</c>、<c>Root</c>、<c>OnUpdate</c> / <c>OnRender</c>。
    /// 之所以合成一个模块而不是拆成 InputModule + RootModule：这四样东西
    /// 在语义上是同一件事 ——「用户看到并操作的那块画布」。
    /// 拆开之后每个消费方都要同时取两个模块才能用，反而更难装配。
    /// </para>
    /// <para>
    /// 它实现 <see cref="IHost"/>，因此 <c>UIScreen</c> 与 <c>InputManager</c>
    /// 完全不知道窗口是 SDL3 还是 SDL2、也不知道 App 存不存在。
    /// </para>
    /// <para>
    /// 挂载顺序：<b>必须在 <see cref="WindowModule"/> 之后</b>（要拿它的窗口与事件流）。
    /// </para>
    /// </summary>
    public sealed class UIModule : AppModule, IHost
    {
        public override Type Group => typeof(UIModule);

        private WindowModule windowModule;
        private UIUpdateThread updateThread;

        /// <summary>输入管理器。由本模块创建并持有。</summary>
        public InputManager Input { get; private set; }

        /// <summary>UI 控件树根节点。</summary>
        public UIScreen Root { get; private set; }

        /// <summary>
        /// 内容缩放。改动会立刻重算 <see cref="Root"/> 的尺寸。
        /// <para>
        /// <b>非正值被忽略</b>（旧 <c>WindowType</c> 就是这行为）：
        /// 0 会让所有除以 Scale 的换算变成 NaN。
        /// </para>
        /// </summary>
        public float Scale
        {
            get => scale;
            set
            {
                if (value == scale || value <= 0)
                    return;

                scale = value;
                SyncScreenSize();
            }
        }

        private float scale = 1f;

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
        /// 事件流：<b>直接转发给 <see cref="WindowModule.OnEvent"/></b>，不做二级缓冲。
        /// <para>
        /// 加一层自己的 event 只会制造「两个事件源」，而顺序保证要靠转发时的
        /// 串行性 —— 那本来就是 WindowModule 的职责，这里再抄一遍是重复实现。
        /// </para>
        /// </summary>
        public event Func<IWindowEvent, Task> OnEvent
        {
            add
            {
                if (windowModule == null)
                    throw new InvalidOperationException(
                        "UIModule is not initialized yet; cannot subscribe to events."
                    );
                windowModule.OnEvent += value;
            }
            remove
            {
                if (windowModule != null)
                    windowModule.OnEvent -= value;
            }
        }

        /// <summary>每呈现一帧一次，参数为该帧周期（毫秒）。由渲染器模块触发。</summary>
        public event Action<double> OnRender;

        /// <summary>每更新一次，参数为该轮周期（毫秒）。由本模块的节拍线程触发。</summary>
        public event Action<double> OnUpdate;

        /// <summary>
        /// 更新频率。<b>读的是当前节拍线程的间隔</b>，写会重排线程所在的桶。
        /// </summary>
        public float UpdatePerSecond
        {
            get => updatePerSecond;
            set
            {
                if (value <= 0 || value == updatePerSecond)
                    return;

                updatePerSecond = value;
                if (updateThread != null)
                    updateThread.Interval = TimeSpan.FromMilliseconds(1000.0 / value);
            }
        }

        private float updatePerSecond = 1000f;

        protected override void Init()
        {
            if (!TargetApplication.TryGetModule<WindowModule>(out var w) || !w.Inited)
                throw new InvalidOperationException(
                    "UIModule requires a WindowModule (any backend)."
                );

            windowModule = w;

            // InputManager 以本模块为宿主 —— 它只会读 Scale / Size /
            // EnableMouseRelative / OnEvent，都是本类提供的。
            Input = new InputManager(this);

            Root = new UIScreen(this, (int)Size.X, (int)Size.Y);

            // 窗口尺寸变化要反映到 UI 坐标系里。
            // 注意这里只改 UIScreen 尺寸；交换链的 resize 由 GPUModule 负责，
            // 两者是不同的事（一个改坐标系，一个改呈现缓冲）。
            w.Window.Resized += SyncScreenSize;

            updateThread = new UIUpdateThread(this)
            {
                Priority = 150,
                Interval = TimeSpan.FromMilliseconds(1000.0 / updatePerSecond),
            };
            TargetApplication.RegisterThreads([updateThread]);

            Log.Debug(
                $"[UIModule] ready: scale={scale}, "
                    + $"screen={Root.ScreenWidth}x{Root.ScreenHeight}, "
                    + $"update={updatePerSecond}Hz"
            );
        }

        /// <summary>
        /// 按当前窗口尺寸与 <see cref="Scale"/> 重算 UI 坐标系。
        /// </summary>
        private void SyncScreenSize()
        {
            var size = Size;
            if (size.X <= 0 || size.Y <= 0)
                return;

            Root?.UpdateScreenSize((int)size.X, (int)size.Y);
        }

        /// <summary>
        /// 触发一轮更新。由 <see cref="UIUpdateThread"/> 调用。
        /// </summary>
        internal void RaiseUpdate(double milliseconds) => OnUpdate?.Invoke(milliseconds);

        /// <summary>
        /// 触发一帧渲染回调。由渲染器模块在构建这一帧之前调用 ——
        /// 顺序很重要：UI 的逐帧逻辑（动画、滚动）必须先跑完，
        /// 合成器接下来采到的才是这一帧该有的状态。
        /// </summary>
        public void RaiseRender(double milliseconds) => OnRender?.Invoke(milliseconds);

        /// <summary>
        /// <b>拆除第一步：停掉更新线程。</b>
        /// <para>
        /// 必须早于资源释放。逆序拆除是 Resource → Renderer → UI，
        /// 资源先被释放；如果此时更新线程还在跑 <c>OnUpdate</c>，
        /// 回调里一旦碰到字体 / 纹理（例如 <c>UIText.GetTextSize</c>），
        /// 就会拿到已 Dispose 的 <c>FontBackend</c> —— ObjectDisposedException，
        /// 严重时是野指针访问。
        /// </para>
        /// </summary>
        protected internal override void OnShutdown()
        {
            StopUpdateThread();
            base.OnShutdown();
        }

        private void StopUpdateThread()
        {
            if (updateThread == null)
                return;

            TargetApplication?.UnRegisterThread(updateThread);
            updateThread = null;
        }

        protected override void OnDispose()
        {
            if (windowModule?.Window is { } w)
                w.Resized -= SyncScreenSize;

            // 幂等：正常路径上 OnShutdown 已经停过了，
            // 这里兜住「Init 失败后直接 Dispose」等情况。
            StopUpdateThread();

            Root?.Dispose();
            Root = null;
            Input = null;
            windowModule = null;
        }
    }

    /// <summary>
    /// UI 更新节拍：独占一条线程。
    /// <para>
    /// <b>为什么独占</b>：UI 逻辑（动画、布局、输入响应）每轮只有不到 1ms，
    /// 但它是「用户能感知到延迟」的那部分。挂在 Application 循环上时，
    /// 一轮里任何慢活都会推后它；独立出去后节拍稳定。
    /// </para>
    /// <para>
    /// 注意线程边界：这里只跑纯逻辑（<c>OnUpdate</c> 回调）。
    /// 任何 GPU 操作（上传纹理、改交换链）都必须投递到渲染线程。
    /// </para>
    /// </summary>
    public sealed class UIUpdateThread : AppThread
    {
        private readonly UIModule module;
        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();
        private double last;

        public override bool IsDedicated => true;

        public UIUpdateThread(UIModule module)
        {
            this.module = module ?? throw new ArgumentNullException(nameof(module));
        }

        protected internal override void OnStart() { }

        /// <summary>
        /// 更新循环。<b>同步</b>，不用 <c>Task.Delay</c> ——
        /// 后者受系统定时器粒度限制，会让节拍在 1ms / 2ms 之间跳，
        /// 表现出来就是 update 图表上的锯齿。
        /// </summary>
        protected internal override Task Do(CancellationToken token)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 目标时刻是**累加**的（每轮 +Interval），不是「现在 +Interval」：
            // 后者会把每轮的误差累积下去，频率越跑越偏。
            var target = Interval;

            while (!token.IsCancellationRequested)
            {
                ProcessMessages();

                double now = clock.ElapsedSeconds * 1000.0;
                double dt = now - last;
                last = now;

                try
                {
                    module.RaiseUpdate(dt);
                }
                catch (Exception ex)
                {
                    // 单个回调出错不该让整条线程退出 —— 否则界面会「冻结」。
                    Log.Error($"[{Name}] update callback threw: {ex}");
                }

                // 精确等到目标时刻（粗睡 + 自旋）。
                if (!HibernateUntil(sw, target, token))
                    break;

                // 下一轮目标。落后太多就重新对齐，避免「补课」式狂奔：
                // 一次补上十几帧既没意义，又会让 dt 变成一串 0。
                target += Interval;
                if (target < sw.Elapsed)
                    target = sw.Elapsed + Interval;
            }

            return Task.CompletedTask;
        }

        protected override void OnDispose() { }
    }
}
