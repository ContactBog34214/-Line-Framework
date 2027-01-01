using System.Collections.Concurrent;
using System.Numerics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.IO.Input;
using Line.Framework.Default.UIWidgets.Virtual;
using Line.Framework.IO;
using Line.Framework.Resource;
using Line.Framework.UI;

namespace Line.Framework.Default.App.Modules.UI
{
    /// <summary>
    /// UI 模块：缩放 + UI 根容器 + 逐帧渲染节拍。
    /// <para>
    /// <b>它只负责「这一帧画什么」</b>：<see cref="Root"/>、<see cref="Scale"/>、
    /// 焦点请求的中转，以及每帧一次的 <see cref="RaiseRender"/>。
    /// 它<b>不再</b>持有输入管理器（归 <see cref="InputModule"/>），
    /// 也<b>不再</b>养更新线程（逻辑更新由使用方自己起 <see cref="AppThread"/>）。
    /// </para>
    /// <para>
    /// 这样拆的理由：这三件事的时间线本来就不同 —— 输入跟硬件、
    /// 渲染跟交换链、逻辑跟玩法。原来合成一个模块，等于强行让它们共用一个节拍。
    /// </para>
    /// <para>
    /// 挂载顺序：<b>在 <see cref="WindowModule"/> 与 <see cref="InputModule"/> 之后</b>。
    /// </para>
    /// </summary>
    public sealed class UIModule : AppModule
    {
        public override Type Group => typeof(UIModule);

        private WindowModule windowModule;
        private InputModule inputModule;
        private InputManager connectedRootSource;

        // 焦点点击检测挂到「当前输入来源」的指针处理器上（随 Root.SourceIM 换源重挂）。
        private InputManager pointerSource;
        private MouseHandler pointerMouse;
        private TouchHandler pointerTouch;

        // 应用线程投递的 Context 写入（UIContext 是不加锁的渲染线程数据，必须在渲染线程落地）。
        private readonly ConcurrentQueue<Action> pendingContextOps = new();

        /// <summary>
        /// 输入门面 —— <b>由 <see cref="InputModule"/> 创建并持有</b>，这里只是转发，
        /// 让原有的 <c>ui.Input.…</c> 写法继续有效。
        /// <para>需要挂载处理器时使用 <see cref="InputModule.Input"/>。</para>
        /// </summary>
        public IInputRoot Input => inputModule?.Legacy;

        /// <summary>UI 控件树根节点（<see cref="UIRootContainer"/>：输入来源可指定、带焦点请求队列）。</summary>
        public UIRootContainer Root { get; private set; }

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

                // 输入换算要用同一个数：窗口坐标 × Scale = UI 坐标。
                // 两处各算一遍是「鼠标偏一点」这类 bug 的温床，所以只留一个字段。
                if (inputModule != null)
                    inputModule.Scale = value;

                SyncRootInput();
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

        // ⚠️ 这里刻意<b>没有</b> OnUpdate / UpdatePerSecond：
        //
        // 「逻辑更新多快」是使用方的策略，不是 UI 层的。框架曾经替它养一条
        // 1000Hz 的线程，结果反而把使用者自己的逻辑（动画、游戏状态）挤到了
        // 别人的节拍上 —— 而它想要的速率往往与 UI 无关。
        //
        // 现在：需要逐帧逻辑的地方自己 new 一个 AppThread（见 SimpleGame 的
        // GameUpdateThread），注册到 Application 上即可。渲染节拍仍然由
        // UIRendererModule 驱动（OnRender），因为「画一帧」天然有驱动者。
        //
        // 唯一跟着更新线程一起消失的框架职责是「输入框有焦点时开窗口文本输入」，
        // 它被挪进了 RaiseRender（见下），因为它本质上属于「UI 状态变化」。

        protected override void Init()
        {
            if (!TargetApplication.TryGetModule<WindowModule>(out var w) || !w.Inited)
                throw new InvalidOperationException(
                    "UIModule requires a WindowModule (any backend)."
                );

            if (!TargetApplication.TryGetModule<InputModule>(out var im) || !im.Inited)
                throw new InvalidOperationException(
                    "UIModule requires an InputModule (add it before UIModule)."
                );

            windowModule = w;
            inputModule = im;

            // 缩放是「UI 怎么排版」，但输入的坐标换算也用同一个数 —— 由本模块写进去。
            inputModule.Scale = scale;

            // 根容器：自身不画内容，尺寸每帧由渲染模块传入。
            // 用 UIRootContainer：SourceIM 可指定输入来源（null 时默认来自 InputModule）；
            // 焦点请求队列也在它身上（渲染线程按根消费）。
            Root = new UIRootContainer { Name = "root" };
            Root.PropagateRootInput(Input);

            // UI 自己的输入树：根节点接到输入来源（InputModule.Input 或 Root.SourceIM），
            // 之后事件沿父/子 UIInputManager 逐级下沉。
            SyncRootInput();

            propagatedCoordinateScale = RootCoordinateScale;

            // Root.Scale 变化要重新下发坐标换算倍数，否则「看得见但点不着」。
            //
            // 注意这条只覆盖「同一个 DynamicValue 的值被改」（Scale.SetValue）。
            // `Root.Scale = 0.8f` 是<b>整体换成另一个 DynamicValue</b>，
            // 旧对象的回调从此再也收不到 —— 所以真正的兜底在 RaiseRender 里按帧比对。
            Root.Scale.OnChange += _ => Root.PropagateRootInput(Input);

            // 点击时转移输入焦点。
            //
            // 这里是**事件线程**（InputModule 的泵线程），
            // 而命中测试要读渲染线程拥有的布局快照 —— 所以只记下坐标，
            // 由渲染线程在下一帧开头真正执行（见 TryConsumeFocusRequest）。
            //
            // 坐标直接用屏幕值：容器的 Rect 已经把缩放折进去（ResetRect），
            // 命中测试吃的是屏幕坐标。
            //
            // <b>在抬起时判定，而不是按下时</b>：拖动（例如滚动文本视图）
            // 不应该顺手抢走焦点。只有“按下到抬起位移很小”的点击才转移焦点，
            // 判定用的坐标取按下点，避免抬起时已经滑出目标控件。
            HookPointerSource(inputModule.Input);

            // 环境服务挂到根容器 Context：控件从 Context 取（而不是构造参数）。
            // 模块挂载顺序不定：ResourceModule.Init 之后也会反过来补挂一次（见 ResourceModule.Init）。
            BindContextServices();

            Log.Debug($"[UIModule] ready: scale={scale}, uiSize={RootSize.X}x{RootSize.Y}");
        }

        /// <summary>
        /// 把已就绪的环境服务挂到 <see cref="Root"/> 的 <see cref="UIContainer.Context"/>。
        /// <para>
        /// 目前挂的是 <see cref="IResourceProvider"/>（由 <c>ResourceModule</c> 提供）。
        /// 控件侧通过 <c>UIWidget.TryGetContextCapability</c> 取用；
        /// 找不到时只警告一次并由控件决定不渲染。
        /// </para>
        /// <para>
        /// <b>幂等，可在模块顺序确定后重复调用</b>：<c>ResourceModule.Init</c> 在
        /// UI 模块之后挂载时也会反过来调它（模块先后不定）。
        /// </para>
        /// <para>
        /// 注意：<c>ResourceModule.Init</c> 是在它自己注册进模块表<b>之前</b>跑的，
        /// 那里不能靠本方法反查（会查不到），应直接调 <see cref="BindResourceProvider"/>。
        /// </para>
        /// </summary>
        public void BindContextServices()
        {
            if (Root == null || TargetApplication == null)
                return;

            if (
                TargetApplication.TryGetModule<ResourceModule>(out var rm)
                && rm.Inited
                && rm.Resource != null
            )
                BindResourceProvider(rm.Resource);

            // 音频播放上下文（IAudioPlaybackContext）：视频控件默认从 Context 取它来放视频里的音轨。
            if (
                TargetApplication.TryGetModule<
                    Line.Framework.Default.App.Modules.Audio.AudioModule
                >(out var am)
                && am.Inited
                && am.Playback != null
            )
                BindContextValue<Line.Framework.Audio.IAudioPlaybackContext>(am.Playback);
        }

        /// <summary>
        /// 把一个上下文能力值挂到 <see cref="Root"/> 的 <see cref="UIContainer.Context"/>
        /// （键就是 <typeparamref name="T"/>）。
        /// <para>
        /// <b>写入会排到渲染线程</b>（下一个 <see cref="RaiseRender"/> 开头执行）：
        /// <see cref="UIContext"/> 是不加锁的渲染线程数据，而本方法常在模块 Init/Dispose 时
        /// 被应用线程调用 —— 在那边直接写会与控件在渲染线程上的查找竞争。
        /// </para>
        /// </summary>
        public void BindContextValue<T>(T value)
            where T : class
        {
            if (Root == null || value == null)
                return;

            var root = Root;
            pendingContextOps.Enqueue(() =>
            {
                if (root.Context.TryGet<T>(out var current) && ReferenceEquals(current, value))
                    return;

                root.Context.Set<T>(value);
                InvalidateContextDependentContent(root);
            });
        }

        /// <summary>摘掉之前用 <see cref="BindContextValue{T}"/> 挂的值（只在 Context 里仍指向它时）。</summary>
        public void UnbindContextValue<T>(T expected)
            where T : class
        {
            if (Root == null || expected == null)
                return;

            var root = Root;
            pendingContextOps.Enqueue(() =>
            {
                if (!root.Context.TryGet<T>(out var bound) || !ReferenceEquals(bound, expected))
                    return;

                root.Context.Remove<T>();
                InvalidateContextDependentContent(root);
            });
        }

        /// <summary>
        /// 把资源提供者挂到 <see cref="Root"/> 的 Context（以 <see cref="IResourceProvider"/> 为键）。
        /// <para>
        /// <b>写入会排到渲染线程</b>（下一个 <see cref="RaiseRender"/> 开头执行）：
        /// <see cref="UIContext"/> 是不加锁的渲染线程数据，而本方法在模块 Init/Dispose 时
        /// 可能被应用线程调用 —— 在那边直接写会与控件在渲染线程上的查找竞争。
        /// 因为 <see cref="RaiseRender"/> 在每帧合成前跑，所以控件本帧就能看到新值。
        /// </para>
        /// </summary>
        public void BindResourceProvider(IResourceProvider provider) =>
            BindContextValue<IResourceProvider>(provider);

        /// <summary>
        /// 摘掉之前用 <see cref="BindResourceProvider"/> 挂的提供者（只在 Context 里仍指向它时）。
        /// 同样排到渲染线程执行。
        /// </summary>
        public void UnbindResourceProvider(IResourceProvider provider) =>
            UnbindContextValue<IResourceProvider>(provider);

        /// <summary>
        /// 环境能力变了 → 控件缓存的内容可能还引用旧提供者的资源（纹理 / 字体），
        /// 必须整树重建；嵌套窗口的内部 Root 不在本棵树上，单独失效。
        /// <para>必须在渲染线程调用（由 <see cref="RaiseRender"/> 开头的排队执行）。</para>
        /// </summary>
        private static void InvalidateContextDependentContent(UIRootContainer root)
        {
            root.InvalidateContentSubtree();
            UIWindow.InvalidateAllContentSubtrees();
        }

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

        /// <summary>
        /// 点击判定阈值（UI 空间像素）：按下到抬起的直线距离不超过它才算点击。
        /// 与 <c>UIInput.ClickSlop</c> 取同一个量级，避免“控件认为拖动了、
        /// 焦点系统却认为是点击”的分裂判定。
        /// </summary>
        private const float FocusClickSlop = 6f;

        private bool pointerDown;
        private Vector2 pointerDownPosition;

        /// <summary>
        /// 把根容器的输入接到 Root.SourceIM ?? inputModule.Input（换源自动重连）。
        /// <para>
        /// <see cref="UIRootContainer.SourceIM"/> 为 null 时来源是 <see cref="InputModule.Input"/>
        /// （默认路径）；非 null 时改用指定来源（指针位置提供者此时不注入——由事件自带坐标）。
        /// </para>
        /// </summary>
        private void SyncRootInput()
        {
            if (Root == null || inputModule == null)
                return;

            var source = Root.SourceIM ?? inputModule.Input;
            if (!ReferenceEquals(source, connectedRootSource))
            {
                connectedRootSource = source;
                Func<Vector2?> pointer =
                    ReferenceEquals(source, inputModule.Input)
                        ? () => inputModule.Legacy.CursorPosition
                        : null;
                Root.ConnectInput(source, scale, pointer);
            }
            else if (Root.IngressScale != scale)
            {
                Root.IngressScale = scale;
            }

            // 焦点点击检测也要跟着输入来源走：换源后把指针处理器重挂到新来源。
            HookPointerSource(source);
        }

        /// <summary>
        /// 把焦点点击检测挂到 <paramref name="source"/> 的鼠标/触摸处理器上（换源自动重挂）。
        /// <para>来源没有挂指针处理器时跳过（无法产生点击，焦点可由调用方直接 RequestFocus）。</para>
        /// </summary>
        private void HookPointerSource(InputManager source)
        {
            if (ReferenceEquals(pointerSource, source))
                return;

            UnhookPointerSource();
            pointerSource = source;
            if (source == null)
                return;

            if (source.TryGetHandler<MouseHandler>(out var mouse))
            {
                pointerMouse = mouse;
                mouse.CursorDown += HandlePointerDown;
                mouse.CursorUp += HandlePointerUp;
            }

            if (source.TryGetHandler<TouchHandler>(out var touch))
            {
                pointerTouch = touch;
                touch.CursorDown += HandlePointerDown;
                touch.CursorUp += HandlePointerUp;
            }
        }

        private void UnhookPointerSource()
        {
            if (pointerMouse != null)
            {
                pointerMouse.CursorDown -= HandlePointerDown;
                pointerMouse.CursorUp -= HandlePointerUp;
                pointerMouse = null;
            }
            if (pointerTouch != null)
            {
                pointerTouch.CursorDown -= HandlePointerDown;
                pointerTouch.CursorUp -= HandlePointerUp;
                pointerTouch = null;
            }
            pointerSource = null;
        }

        private void HandlePointerDown(ICursor cursor)
        {
            pointerDown = true;
            pointerDownPosition = cursor.Position;
        }

        private void HandlePointerUp(ICursor cursor)
        {
            if (!pointerDown)
                return;

            pointerDown = false;

            if (Vector2.Distance(cursor.Position, pointerDownPosition) <= FocusClickSlop)
                RequestFocus(pointerDownPosition);
        }

        /// <summary>
        /// 请求把输入焦点交给该屏幕坐标处的控件（转发给 <see cref="Root"/> 的队列）。
        /// <para>任何线程可调用；真正的命中测试发生在渲染线程的下一帧开头。</para>
        /// </summary>
        public void RequestFocus(Vector2 point) => Root?.RequestFocus(point);

        /// <summary>
        /// 取出待处理的焦点请求（只取最新的一个）。
        /// <para>由渲染线程在每帧开头调用；没有新请求时返回 <c>false</c>。</para>
        /// </summary>
        public bool TryConsumeFocusRequest(out Vector2 point)
        {
            if (Root != null)
                return Root.TryConsumeFocusRequest(out point);
            point = default;
            return false;
        }

        /// <summary>
        /// 触发一帧渲染回调。由渲染器模块在构建这一帧之前调用 ——
        /// 顺序很重要：UI 的逐帧逻辑（动画、滚动）必须先跑完，
        /// 合成器接下来采到的才是这一帧该有的状态。
        /// </summary>
        public void RaiseRender(double milliseconds)
        {
            // 应用线程投递的 Context 写入（BindResourceProvider / UnbindResourceProvider）：
            // UIContext 是不加锁的渲染线程数据，写入必须在这里落地。
            while (pendingContextOps.TryDequeue(out var contextOp))
                contextOp();

            // 输入来源可能被换过（Root.SourceIM）：每帧比对一次引用，换源即重连。
            SyncRootInput();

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

            // 文本输入开关跟着「当前是否有输入框获得焦点」走。
            //
            // 这件事原本在更新线程里做。挪到这里是因为它本质上是
            // 「UI 状态变化 → 通知窗口」，而渲染是唯一每帧都会跑的节拍。
            // 更动的频率极低（点进/点出输入框各一次），但比对不能省 ——
            // 每帧写一次窗口属性会走后端调用。
            bool needTextInput = Line.Framework.Default.UIWidgets.UIInput.FocusedInput != null;
            if (needTextInput != lastTextInputDemand)
            {
                lastTextInputDemand = needTextInput;
                TextInput = needTextInput;
            }

            OnRender?.Invoke(milliseconds);
        }

        private float propagatedCoordinateScale = float.NaN;
        private bool lastTextInputDemand;

        protected override void OnDispose()
        {
            UnhookPointerSource();
            Root?.DisconnectInput();
            connectedRootSource = null;
            Root?.Dispose();
            Root = null;
            inputModule = null;
            windowModule = null;
        }
    }

    /// <summary>
    /// 逻辑更新节拍：<b>已从框架移出</b>，由使用方自己实现。
    /// <para>
    /// 保留一个现成的参考实现 —— 需要「每帧跑自己的游戏/动画逻辑」时，
    /// 直接 <c>new GameUpdateThread(tick, hz)</c> 注册到 Application 即可。
    /// </para>
    /// <para>
    /// <b><see cref="Do"/> 只做一次更新</b>：算 dt、回调、返回。周期由
    /// <see cref="AppThread.Interval"/> 与调度方决定 ——
    /// <c>Application.MultiThread</c> 为真时跑在自己的线程上，
    /// 为假时串到应用循环上（「单线程模式」名副其实）。
    /// </para>
    /// <para>
    /// <b>不要</b>在 tick 里做 GPU 操作：纹理上传、交换链改动必须投递到渲染线程。
    /// </para>
    /// </summary>
    public sealed class GameUpdateThread : AppThread
    {
        private readonly Action<double> tick;
        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();
        private double last;

        /// <param name="tick">每轮回调，参数为该轮周期（毫秒）。</param>
        /// <param name="perSecond">
        /// 目标频率；默认 1000。<b>小于等于 0 表示不限速</b>（<see cref="AppThread.Interval"/>
        /// 为 0，醒着就跑）—— 与 <c>AutoRendererModule</c> 的帧率语义保持一致。
        /// </param>
        public GameUpdateThread(Action<double> tick, float perSecond = 1000f)
        {
            this.tick = tick ?? throw new ArgumentNullException(nameof(tick));

            // 不能用 TimeSpan.FromMilliseconds(1000 / perSecond)：
            // perSecond == 0 时结果是 Infinity，TimeSpan 会抛 OverflowException。
            // 之前用 Math.Max(perSecond, 0.001) 兜底也不对 —— 那会得到 1000 秒，
            // 表现成「不限速的线程十几分钟才跑一轮」。
            Interval =
                perSecond > 0 ? TimeSpan.FromMilliseconds(1000.0 / perSecond) : TimeSpan.Zero;

            Name = "GameUpdate";
        }

        /// <summary>
        /// 更新线程的目标频率是刚性的：把多花的耗时从下一拍扣掉，
        /// 长期平均周期才会回到 <see cref="AppThread.Interval"/>。
        /// </summary>
        public override bool CompensateExtraTime => true;

        protected internal override void OnStart() { }

        /// <summary>
        /// <b>一轮</b>更新：算周期 → 回调 → 返回。
        /// <para>
        /// 这里绝不能写成 <c>while (...)</c>：「等待」是调度方的职责
        /// （见 <see cref="Application.OnProcess"/>），塞进 <c>Do</c> 就等于
        /// 把一轮变成一个死循环 —— 多线程模式下这条线程再也不接受新的请求，
        /// 单线程模式下会直接冻住应用循环（事件泵、Invoke 全部停摆）。
        /// </para>
        /// <para>
        /// 异常不在这里 catch：调度方（<see cref="Application.OnProcess"/> /
        /// 线程侧 <c>RunWorker</c>）已经统一隔离并记日志，这里再包一层只会重复。
        /// </para>
        /// </summary>
        protected internal override Task Do(CancellationToken token)
        {
            double now = clock.ElapsedSeconds * 1000.0;
            double dt = now - last;
            last = now;

            tick(dt);
            return Task.CompletedTask;
        }

        protected override void OnDispose() { }
    }
}
