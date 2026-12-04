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
        public UIContainer Root { get; private set; }

        /// <summary>
        /// UI 空间尺寸 = 窗口逻辑尺寸 × <see cref="Scale"/>。
        /// <para>
        /// 根容器的尺寸<b>不存在它在 <c>Size</c> 属性里</b>：它每帧由渲染模块通过
        /// <c>Compose(size)</c> 传进去，所以这里只提供一个“当前应该多大”的读取口。
        /// </para>
        /// </summary>
        public Vector2 RootSize => Size * scale;

        /// <summary>
        /// 内容缩放。
        /// <para>
        /// <b>非正值被忽略</b>（旧 <c>WindowType</c> 就是这行为）：
        /// 0 会让所有除以 Scale 的换算变成 NaN。
        /// </para>
        /// <para>
        /// 不需要通知任何人重算尺寸：根容器每帧从 <see cref="RootSize"/> 拿到新尺寸，
        /// 尺寸变化会被容器自己识别成“布局脏”。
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

            // 根容器：自身不画内容，尺寸每帧由渲染模块传入。
            // TouchMode 设成 Children —— 根不是可点区域，否则“点在空白处”
            // 会命中根节点并让焦点永远不为空。
            Root = new UIContainer { Name = "root", TouchMode = TouchMode.Children };
            Root.PropagateRootInput(Input);
            propagatedCoordinateScale = RootCoordinateScale;

            // Root.Scale 变化要重新下发坐标换算倍数，否则「看得见但点不着」。
            //
            // 注意这条只覆盖「同一个 DynamicValue 的值被改」（Scale.SetValue）。
            // `Root.Scale = 0.8f` 是<b>整体换成另一个 DynamicValue</b>，
            // 旧对象的回调从此再也收不到 —— 所以真正的兜底在 RaiseRender 里按帧比对。
            Root.Scale.OnChange += _ => Root.PropagateRootInput(Input);

            // 点击时转移输入焦点。
            //
            // 这里是**事件线程**（Wayland 下是 Application 循环线程），
            // 而命中测试要读渲染线程拥有的布局快照 —— 所以只记下坐标，
            // 由渲染线程在下一帧开头真正执行（见 TryConsumeFocusRequest）。
            //
            // 坐标直接用屏幕值：容器的 Rect 已经把缩放折进去（ResetRect），
            // 命中测试吃的是屏幕坐标。
            Input.CursorDown += cursor => RequestFocus(cursor.Position);

            updateThread = new UIUpdateThread(this)
            {
                Priority = 150,
                Interval = TimeSpan.FromMilliseconds(1000.0 / updatePerSecond),
            };
            TargetApplication.RegisterThreads([updateThread]);

            Log.Debug(
                $"[UIModule] ready: scale={scale}, "
                    + $"uiSize={RootSize.X}x{RootSize.Y}, "
                    + $"update={updatePerSecond}Hz"
            );
        }

        /// <summary>
        /// 触发一轮更新。由 <see cref="UIUpdateThread"/> 调用。
        /// </summary>
        internal void RaiseUpdate(double milliseconds)
        {
            // 文本输入开关跟着“当前是否有输入框获得焦点”走。
            // 放在这里而不是输入框自己设置：只有 UIModule 知道宿主（IHost）是谁。
            bool needTextInput =
                Line.Framework.Default.UIWidgets.UIInput.FocusedInput != null;
            if (needTextInput != lastTextInputDemand)
            {
                lastTextInputDemand = needTextInput;
                TextInput = needTextInput;
            }

            OnUpdate?.Invoke(milliseconds);
        }

        private bool lastTextInputDemand;

        /// <summary>
        /// 根容器的坐标折算倍数（屏幕像素 → UI 逻辑坐标）。
        /// <para>
        /// 与 <see cref="UIWidgetInput.CoordinateScale"/> 同一个值 ——
        /// 两处必须一致，否则焦点与控件自己算的命中位置会差一个倍数。
        /// </para>
        /// </summary>
        public float RootCoordinateScale
        {
            get
            {
                float s = Root?.Scale?.Value ?? 1f;
                return s > 0f && !float.IsNaN(s) ? s : 1f;
            }
        }

        // ---- 焦点请求：事件线程写入，渲染线程消费 ----
        // 用「序号 + 拆分坐标」而不是直接共享一个 Vector2：
        // Vector2 是 8 字节结构，跨线程写入不保证原子（可能读到半个新值），
        // 而 float 字段的写入是原子的。
        private volatile int focusRequestSeq;
        private int focusConsumedSeq;
        private volatile float focusRequestX;
        private volatile float focusRequestY;

        /// <summary>
        /// 请求把输入焦点交给该屏幕坐标处的控件。
        /// <para>任何线程可调用；真正的命中测试发生在渲染线程的下一帧开头。</para>
        /// </summary>
        public void RequestFocus(Vector2 point)
        {
            focusRequestX = point.X;
            focusRequestY = point.Y;

            // 最后写序号：保证读到新序号的消费者一定也读到新坐标。
            focusRequestSeq = focusRequestSeq + 1;
        }

        /// <summary>
        /// 取出待处理的焦点请求（只取最新的一个）。
        /// <para>由渲染线程在每帧开头调用；没有新请求时返回 <c>false</c>。</para>
        /// </summary>
        public bool TryConsumeFocusRequest(out Vector2 point)
        {
            int seq = focusRequestSeq;
            if (seq == focusConsumedSeq)
            {
                point = default;
                return false;
            }

            focusConsumedSeq = seq;
            point = new Vector2(focusRequestX, focusRequestY);
            return true;
        }

        /// <summary>
        /// 触发一帧渲染回调。由渲染器模块在构建这一帧之前调用 ——
        /// 顺序很重要：UI 的逐帧逻辑（动画、滚动）必须先跑完，
        /// 合成器接下来采到的才是这一帧该有的状态。
        /// </summary>
        public void RaiseRender(double milliseconds)
        {
            // 坐标倍数按帧校验：`Root.Scale` 可以被赋值成<b>另一个</b>
            // DynamicValue 实例（`ui.Root.Scale = 0.8f` 走的就是隐式转换），
            // 那种情况下 Init 里挂的 OnChange 再也收不到通知，
            // CoordinateScale 会永远停在旧值 —— 表现是「命中框跟着旧倍数走」。
            //
            // 比对一次 float 的代价可以忽略，而 PropagateRootInput 只在真的变了才跑
            // （它会重新订阅每个控件的输入事件，不能每帧来）。
            float current = RootCoordinateScale;
            if (current != propagatedCoordinateScale)
            {
                propagatedCoordinateScale = current;
                Root.PropagateRootInput(Input);
            }

            OnRender?.Invoke(milliseconds);
        }

        private float propagatedCoordinateScale = float.NaN;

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
