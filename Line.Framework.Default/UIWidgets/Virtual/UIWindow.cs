using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework;
using Line.Framework.Default.IO;
using Line.Framework.Default.IO.Input;
using Line.Framework.Graphics;
using Line.Framework.Virtual.Graphics;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using Line.Framework.Types;
using Line.Framework.UI;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Default.UIWidgets.Virtual;

/// <summary>
/// UI 内部的窗口：一个 <see cref="UIWidget"/>，同时是 <see cref="IWindow"/> 与
/// <see cref="IGraphicsDevice"/>，用来实现“窗口套窗口”。
/// <para>
/// <b>三层身份</b>：
/// <list type="bullet">
/// <item><b>Widget</b>：它是父 UI 树里的一个叶子控件，负责把交换链发布出来的
///       材质画成一个 quad。布局、裁剪、旋转、透明度全部沿用 UI 体系。</item>
/// <item><b>Window</b>：向嵌套 Root 暴露 <see cref="IWindow"/>（尺寸、焦点、事件、
///       resize/close）。<see cref="Source"/> 返回空来源 —— 它不连接任何原生窗口。</item>
/// <item><b>Device</b>：构造时从父设备派生一个 <see cref="VirtualGPUDevice"/>，
///       嵌套渲染器通过本对象创建的所有 GPU 资源都归本窗口所有，窗口释放时一并回收。</item>
/// </list>
/// </para>
/// <para>
/// <b>命名冲突</b>：<see cref="UIWidget"/> 的 <c>Size</c> / <c>Position</c> /
/// <c>Visible</c> 是 <c>DynamicValue</c> 参数，而 <see cref="IWindow"/> 要求
/// 同名的 <c>Vector2</c> / <c>bool</c>。因此这三个成员用<b>显式接口实现</b>：
/// UI 布局仍用控件自己的 <c>Size</c> / <c>Position</c>，窗口语义通过
/// <see cref="IWindow"/> 访问（例如 <c>SwapchainCreateInfo.Window = uiWindow</c>）。
/// </para>
/// <para>
/// <b>嵌套应用</b>：<see cref="Root"/> 由本窗口自己驱动合成与呈现，不进入父 UI 树；
/// 输入事件由父级路由转发并按需换算坐标；<see cref="RunNested"/> 让嵌套应用
/// 拥有独立的 <see cref="EntryHandle"/>，窗口释放时自动取消。
/// </para>
/// </summary>
public sealed class UIWindow : UIWidget, IWindow, IGraphicsDevice, IHost
{
    /// <summary>事件队列上限。超过后丢弃最旧的一条。</summary>
    public const int MaxQueuedEvents = 65536;

    /// <summary>因超过上限而被丢弃的事件数（诊断用）。</summary>
    public long DroppedEventCount { get; private set; }

    private const int VertexSizeInBytes = 32;

    private const string NestedVertexCode =
        @"
#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 2) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0, 1);
    fsin_Color = Color;
    fsin_UV = UV;
}";

    private const string NestedFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;

layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

void main()
{
    fsout_Color = texture(_texture, fsin_UV) * fsin_Color;
}";

    /// <summary>
    /// 嵌套 pass 的混合：颜色仍按 straight alpha 混合，但 alpha 通道用
    /// <c>One / InverseSourceAlpha</c>。
    /// <para>
    /// <b>为什么</b>：通用 <c>AlphaBlend</c> 的 alpha 方程是
    /// <c>srcAlpha² + dstAlpha(1-srcAlpha)</c>，在抗锯齿边缘会把目标 alpha
    /// 压到 1 以下；这张材质随后还要被主 pass 再混合一次，于是每个字缘都被
    /// 额外衰减一次，整段文字看起来发透。用 <c>One</c> 让 alpha 累加，
    /// 不透明背景上的目标 alpha 始终保持 1，二次混合就是恒等。
    /// </para>
    /// </summary>
    private static readonly BlendStateDescription NestedBlend = new()
    {
        AttachmentStates =
        [
            new BlendAttachmentDescription
            {
                BlendEnabled = true,
                SourceColorFactor = BlendFactor.SourceAlpha,
                DestinationColorFactor = BlendFactor.InverseSourceAlpha,
                ColorFunction = BlendOperation.Add,
                SourceAlphaFactor = BlendFactor.One,
                DestinationAlphaFactor = BlendFactor.InverseSourceAlpha,
                AlphaFunction = BlendOperation.Add,
            },
        ],
    };

    [StructLayout(LayoutKind.Explicit, Size = VertexSizeInBytes)]
    private struct GpuVertex
    {
        [FieldOffset(0)]
        public Vector2 Position;

        [FieldOffset(8)]
        public RgbaFloat Color;

        [FieldOffset(24)]
        public Vector2 UV;
    }

    private static int nextId;
    private static readonly object LiveGate = new();
    private static readonly List<WeakReference<UIWindow>> LiveWindows = [];

    private static readonly System.Diagnostics.Stopwatch clock =
        System.Diagnostics.Stopwatch.StartNew();

    private readonly uint id = (uint)Interlocked.Increment(ref nextId);
    private readonly VirtualGPUDevice device;
    private readonly IResourceLayout sampleLayout;
    private readonly WindowAttributes attributes = new();
    private readonly object eventGate = new();
    private readonly Queue<IWindowEvent> events = new();
    private readonly InputManager nestedInput;
    private readonly LegacyInputManager nestedLegacy;
    private readonly WindowInputBridge inputBridge;
    private readonly UIInputManager rootUiInput;
    private Func<IWindowEvent, Task> onEvent;

    // 嵌套应用的句柄：由 RunNested 创建，窗口释放时取消。
    private readonly object nestedHandleGate = new();
    private EntryHandle nestedHandle;

    private IInputRoot parentInput;
    private bool pointerDownInside;

    // 相对鼠标模式下原始事件的 Position 没有意义，必须用上级累积后的光标位置；
    // 这里记录上一次转发出去的 UI 坐标，用来求增量。
    private Vector2 lastParentMouseScreen;
    private bool hasParentMouse;

    /// <summary>
    /// 已转发给嵌套输入、但还没收到松开的按键。
    /// <para>
    /// 窗口在按住期间失去焦点时，父级不会再把 KeyUp 转发进来；不清掉这些键，
    /// 嵌套侧会一直认为它们处于按下状态。
    /// </para>
    /// </summary>
    private readonly HashSet<KeyCode> nestedHeldKeys = [];
    private readonly object nestedHeldKeysGate = new();

    /// <summary>已向嵌套输入转发过按下、尚未抬起的触摸点（输入线程独占）。</summary>
    private readonly HashSet<ulong> touchDownInside = [];
    private float displayScaleX = 1f;
    private float displayScaleY = 1f;
    private Vector2 lastPixelSize = new(float.NaN, float.NaN);
    private readonly object pointerGate = new();
    private Vector2? lastPointerLocal;

    // 嵌套 Root 的焦点请求：输入线程写、渲染线程消费（与 UIModule 同一套模式）。
    private volatile int nestedFocusSeq;
    private int nestedFocusConsumedSeq;
    private volatile float nestedFocusX;
    private volatile float nestedFocusY;

    // ---- 嵌套渲染 ----
    private readonly List<Vertex> nestedVertices = [];
    private readonly ArenaWriter nestedArena;
    private readonly List<GpuVertex> nestedGpuVertices = [];
    private readonly List<IResourceSet> nestedBatches = [];
    private readonly List<int> nestedBatchStarts = [];
    private IShader nestedVertexShader;
    private IShader nestedFragmentShader;
    private IPipeline nestedPipeline;
    private ICommandList nestedCommandList;
    private IDeviceBuffer nestedVertexBuffer;
    private ITexture nestedWhiteTexture;
    private IResourceSet nestedWhiteSet;
    private int nestedFrame;

    private UISwapchain swapchain;
    private int bufferCount = 2;
    private float resolutionScale;
    private float materialScale = 1f;
    private Vector2 materialRenderSize = new(1f, 1f);
    private Vector2 logicalSize;
    private Vector2 windowPosition;
    private string title = "";
    private bool fullScreen;
    private bool isFocus;
    private bool isMouseFocus;
    private double lastRenderMs = double.NaN;

    /// <param name="parentDevice">
    /// 父 GPU 设备（通常是 <c>GPUModule.Device</c>）。本窗口会立刻在它上面派生
    /// 一个 <see cref="VirtualGPUDevice"/>，构造因此<b>必须发生在设备线程</b>上。
    /// </param>
    /// <param name="sampleLayout">
    /// 主渲染器采样纹理用的资源布局。窗口的合成 quad 绑定的是主渲染器的管线，
    /// 必须复用同一个布局对象。
    /// </param>
    /// <param name="name">诊断用名字。</param>
    public UIWindow(IGraphicsDevice parentDevice, IResourceLayout sampleLayout, string name = null)
    {
        ArgumentNullException.ThrowIfNull(parentDevice);
        ArgumentNullException.ThrowIfNull(sampleLayout);

        this.sampleLayout = sampleLayout;

        Name = string.IsNullOrWhiteSpace(name) ? "UIWindow" : name;
        device = new VirtualGPUDevice(parentDevice, $"UIWindow/{Name}");

        logicalSize = new Vector2(320f, 240f);
        Size.SetValue(new Coord2(logicalSize, Vector2.Zero));

        lock (LiveGate)
            LiveWindows.Add(new WeakReference<UIWindow>(this));

        Root = new UIRootContainer { Name = $"{Name}.Root" };
        nestedArena = new ArenaWriter(nestedVertices);

        // 嵌套应用直接使用这个 InputManager 即可；事件由父 UI 的原始事件流
        // 经 WindowInputBridge 换算后转发进来。
        nestedInput = new InputManager(this);

        // 嵌套窗口是“自己的小应用”：默认处理器由它自己显式挂载。
        nestedInput.RegisterHandler(new MouseHandler());
        nestedInput.RegisterHandler(new KeyboardHandler());
        nestedInput.RegisterHandler(new TouchHandler());

        inputBridge = new WindowInputBridge(this);
        nestedInput.RegisterHandler(inputBridge);

        nestedLegacy = new LegacyInputManager(nestedInput);
        Root.PropagateRootInput(nestedLegacy);

        // 嵌套树的 UI 输入管理器接到本窗口的输入管理器；事件由 WindowInputBridge
        // 换算成本窗口逻辑坐标后送入 nestedInput，再从这里下沉到各级控件。
        // 嵌套处理器最终用的是“本窗口 UI 空间”（logical × materialScale），
        // 所以入口要按 materialScale 换算；该值在 EnsureSwapchain 里更新。
        // 嵌套 Root 的输入来源是本窗口的 InputManager（WindowInputBridge 换算后送入）。
        Root.SourceIM = nestedInput;
        Root.ConnectInput(nestedInput, materialScale);
        rootUiInput = Root.Input.UIManager;

        // 窗口背景也是一个可以点中的区域（点它才可能获得焦点）。
        TouchMode = TouchMode.All;
    }

    /// <summary>
    /// 嵌套应用的根容器。<b>不属于父 UI 树</b>，由本窗口按自己的逻辑尺寸排版，
    /// 渲染进交换链后缓冲，再作为一张纹理合成回父级。
    /// </summary>
    public UIRootContainer Root { get; }

    /// <summary>
    /// 在本窗口的生命周期内运行一个嵌套应用。
    /// <para>
    /// 句柄由 <see cref="Entry.Run(Func{EntryHandle, string[], Task}, string[])"/> 创建：
    /// 在已有应用上下文里调用时是子句柄，取消它不会波及外层应用。
    /// 窗口 <see cref="Dispose"/> 时会取消该句柄 —— 套娃应用因此可以放心
    /// 用 <see cref="Entry.AddFunc"/> / <c>DoOnMainThread</c> 挂自己的更新循环，
    /// 关窗即整体停止。
    /// </para>
    /// <para>
    /// <b>必须在已有应用的上下文里调用</b>（<see cref="EntryHandle.Current"/> 非空），
    /// 否则会创建新的根句柄并同步驱动主线程泵 —— 从渲染线程调用等于阻塞整条渲染线程。
    /// 典型调用点是外层应用的 <c>Entry.Run</c> 主任务，不是 UI 构建回调。
    /// </para>
    /// <para>
    /// 释放之后再调用会抛 <see cref="ObjectDisposedException"/>：句柄已经
    /// 没有取消的归属，继续跑只会泄漏。
    /// </para>
    /// </summary>
    public Task RunNested(Func<EntryHandle, string[], Task> main, string[] args = null)
    {
        ArgumentNullException.ThrowIfNull(main);

        if (device.IsDisposed)
            throw new ObjectDisposedException(nameof(UIWindow));

        if (EntryHandle.Current == null)
            throw new InvalidOperationException(
                "UIWindow.RunNested must be called inside an active Entry application "
                    + "(EntryHandle.Current is null)."
            );

        return Entry.Run(
            async (handle, a) =>
            {
                lock (nestedHandleGate)
                    nestedHandle = handle;

                try
                {
                    await main(handle, a).ConfigureAwait(false);
                }
                finally
                {
                    lock (nestedHandleGate)
                        if (ReferenceEquals(nestedHandle, handle))
                            nestedHandle = null;
                }
            },
            args ?? []
        );
    }

    /// <summary>
    /// 嵌套渲染的清屏色。默认透明：嵌套 Root 里的背景控件说了算，
    /// 不然每套一层就会多出一块不透明底色。
    /// </summary>
    public RgbaFloat Background { get; set; } = new(0f, 0f, 0f, 0f);

    /// <summary>
    /// 是否垂直同步：开启后材质按 <see cref="RefreshRate"/> 节流，
    /// 不再每个父帧都重渲一次。
    /// </summary>
    public bool SyncToVerticalBlank { get; set; }

    /// <summary>垂直同步的模拟刷新率（Hz），默认 60。</summary>
    public double RefreshRate { get; set; } = 60;

    /// <summary>累计真正执行过材质渲染的帧数（诊断用）。</summary>
    public long RenderedFrameCount { get; private set; }

    /// <summary>本窗口及其全部祖先是否可见。</summary>
    public bool IsEffectivelyVisible
    {
        get
        {
            if (!Visible.Value)
                return false;

            for (var p = ParentContainer; p != null; p = p.ParentContainer)
                if (!p.Visible.Value)
                    return false;

            return true;
        }
    }

    /// <summary>本窗口独占的虚拟设备（嵌套渲染器的资源都归它）。</summary>
    public VirtualGPUDevice VirtualDevice => device;

    /// <summary>
    /// 交换链后缓冲数量，默认 2。请在窗口首次渲染（首次 Swap）之前设置；
    /// 之后修改会丢弃当前交换链并在下一次合成时重建。
    /// </summary>
    public int BufferCount
    {
        get => bufferCount;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    Boxer.Box(value),
                    "BufferCount must be >= 1."
                );
            if (bufferCount == value)
                return;

            bufferCount = value;

            // 旧交换链立即作废；重建推迟到渲染线程上的 BuildContent。
            var old = swapchain;
            swapchain = null;
            if (old != null)
            {
                old.Published -= HandleSwapchainPublished;
                old.Dispose();
            }

            InvalidateContent();
        }
    }

    /// <summary>
    /// 嵌套材质的渲染倍率（相对窗口逻辑尺寸）。
    /// <para>
    /// 默认 <c>0</c> = 自动：首次建立交换链时取控件当前的内容缩放
    ///（父 UI 的 Scale）。例如父级 Scale=1.5 时按 450×330 渲染，
    /// 合成 quad 也是 450×330，纹理 1:1 采样，文字不会因拉伸而发糊。
    /// </para>
    /// <para>
    /// 显式设置后会重建交换链；不设置时不会随父级 Scale 变化反复重建。
    /// </para>
    /// </summary>
    public float ResolutionScale
    {
        get => resolutionScale;
        set
        {
            if (value < 0f)
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    Boxer.Box(value),
                    "ResolutionScale must be >= 0."
                );
            if (resolutionScale == value)
                return;

            resolutionScale = value;

            var old = swapchain;
            swapchain = null;
            if (old != null)
            {
                old.Published -= HandleSwapchainPublished;
                old.Dispose();
            }

            InvalidateContent();
        }
    }

    /// <summary>
    /// 已发布的交换链纹理；还没渲染过时为 <c>null</c>。
    /// </summary>
    public IResourceSet PublishedTexture => swapchain?.PublishedTexture;

    #region IWindow

    /// <summary>
    /// UI 窗口没有原生来源。返回空的 <see cref="SwapchainSource"/>，
    /// 万一被误传给后端，两个后端都会以“空句柄 / 不支持”明确失败，
    /// 而不是拿一个假的指针去读内存。
    /// </summary>
    public SwapchainSource Source => default;

    /// <summary>进程内唯一的窗口 ID。</summary>
    public uint Id => id;

    /// <summary>窗口逻辑尺寸（由嵌套应用设置，同时驱动控件的固定尺寸）。</summary>
    Vector2 IWindow.Size
    {
        get => logicalSize;
        set
        {
            if (value == logicalSize)
                return;

            logicalSize = value;

            // 控件的布局尺寸跟随窗口逻辑尺寸（固定偏移；窗口不支持百分比尺寸）。
            base.Size.SetValue(new Coord2(value, Vector2.Zero));
        }
    }

    /// <summary>交换链分辨率；尚未建立交换链时等于逻辑尺寸。</summary>
    public Vector2 PixelSize =>
        swapchain != null ? new Vector2(swapchain.Width, swapchain.Height) : logicalSize;

    /// <summary>
    /// 窗口位置。对 UI 窗口来说它只是记录值 —— 实际位置由父容器布局决定，
    /// 所以这里不会去改控件的 Position。
    /// </summary>
    Vector2 IWindow.Position
    {
        get => windowPosition;
        set
        {
            if (value == windowPosition)
                return;
            windowPosition = value;
            Moved?.Invoke();
        }
    }

    /// <summary>标题（诊断用，不参与渲染）。</summary>
    public string Title
    {
        get => title;
        set => title = value ?? "";
    }

    /// <summary>窗口是否还存在（虚拟设备被释放后为 false）。</summary>
    public bool Exists => !device.IsDisposed;

    /// <summary>是否持有键盘焦点。</summary>
    public bool IsFocus => isFocus;

    /// <summary>鼠标是否落在窗口上。</summary>
    public bool IsMouseFocus => isMouseFocus;

    /// <summary>可见性映射到控件自身的 Visible。</summary>
    bool IWindow.Visible
    {
        get => Visible.Value;
        set => Visible.SetValue(value);
    }

    /// <summary>UI 窗口不能全屏；保留字段以满足接口。</summary>
    public bool FullScreen
    {
        get => fullScreen;
        set => fullScreen = value;
    }

    /// <summary>窗口属性表（光标、文本输入、透明度等由嵌套层解释）。</summary>
    public WindowAttributes Attributes => attributes;

    /// <summary>只发通知，不释放任何东西。</summary>
    public void RequestClose()
    {
        EnqueueEvent(new WindowCloseEvent(this, Now));
        CloseRequested?.Invoke();
    }

    /// <summary>
    /// UI 窗口没有自己的 OS 事件队列需要泵；事件由父级 UI 输入路由注入。
    /// </summary>
    public void PumpEvents() { }

    /// <summary>
    /// 取走第一个匹配的事件；不匹配的事件保留在原位。
    /// </summary>
    public bool PollEvent(out IWindowEvent evt, Func<IWindowEvent, bool> filter = null)
    {
        evt = null;

        lock (eventGate)
        {
            // 队列只能从头取；带 filter 时把它轮转一圈：
            // 命中的取出，未命中的按原顺序放回队尾。
            int count = events.Count;
            for (int i = 0; i < count; i++)
            {
                var candidate = events.Dequeue();

                if (evt == null && (filter == null || filter(candidate)))
                {
                    evt = candidate;
                    continue;
                }

                events.Enqueue(candidate);
            }
        }

        return evt != null;
    }

    /// <summary>UI 窗口没有前置概念。</summary>
    public void Raise() { }

    /// <summary>UI 窗口没有系统图标；流按约定关闭。</summary>
    public void SetIcon(Stream iconStream, bool closeStream = false)
    {
        if (closeStream)
            iconStream?.Dispose();
    }

    /// <summary>UI 窗口没有真实的鼠标抓取；由父级输入层处理。</summary>
    public void ApplyMouseCapture(bool capture) { }

    /// <summary>逻辑尺寸变化。</summary>
    public event Action Resized;

    /// <summary>位置记录变化。</summary>
    public event Action Moved;

    /// <summary>获得键盘焦点。</summary>
    public event Action FocusGained;

    /// <summary>失去键盘焦点。</summary>
    public event Action FocusLost;

    /// <summary>有人请求关闭窗口。</summary>
    public event Action CloseRequested;

    #endregion

    #region IGraphicsDevice（全部转发给本窗口的虚拟设备）

    /// <inheritdoc/>
    public IResourceFactory ResourceFactory => device.ResourceFactory;

    /// <inheritdoc/>
    public IGraphicsCapabilities Capabilities => device.Capabilities;

    /// <inheritdoc/>
    public void SubmitCommands(ICommandList commandList) => device.SubmitCommands(commandList);

    /// <summary>
    /// 等待整个父设备空闲（虚拟设备没有“只等自己”的能力）。
    /// </summary>
    public void WaitForIdle() => device.WaitForIdle();

    /// <inheritdoc/>
    public void DisposeWhenIdle(IDisposable resource) => device.DisposeWhenIdle(resource);

    #endregion

    #region 内部事件入口（供后续输入路由使用）

    /// <summary>把事件追加到本窗口的队列；超过上限时丢弃最旧的一条。</summary>
    internal void EnqueueEvent(IWindowEvent windowEvent)
    {
        if (windowEvent is null)
            return;

        lock (eventGate)
        {
            if (events.Count >= MaxQueuedEvents)
            {
                events.Dequeue();
                DroppedEventCount++;
            }

            events.Enqueue(windowEvent);
        }

        var handler = onEvent;
        if (handler == null)
            return;

        try
        {
            _ = handler(windowEvent);
        }
        catch (Exception ex)
        {
            Log.Error($"[UIWindow] '{Name}' event handler failed: {ex}");
        }
    }

    /// <summary>更新键盘焦点并触发对应事件。</summary>
    internal void SetFocus(bool value)
    {
        if (isFocus == value)
            return;

        isFocus = value;
        Log.Debug($"[UIWindow] '{Name}' focus={value}");
        if (value)
            FocusGained?.Invoke();
        else
            FocusLost?.Invoke();
    }

    /// <summary>更新鼠标悬停状态。</summary>
    internal void SetMouseFocus(bool value) => isMouseFocus = value;

    #endregion

    /// <summary>
    /// 单张纹理 quad；是否支持按缩放重画由绘制路径决定，这里只是采样，
    /// 因此沿用“拉伸”语义也足够（纹理本身由交换链决定分辨率）。
    /// </summary>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        // 父设备先于本窗口释放时，虚拟设备已自动回收全部资源；
        // 此时继续采样旧资源集就是访问已释放对象。
        if (device.IsDisposed || size.X <= 0f || size.Y <= 0f)
            return;

        EnsureSwapchain();
        if (swapchain == null)
            return;

        // 事件换算用：显示尺寸 / 逻辑尺寸 = 本窗口的累积缩放。
        if (logicalSize.X > 0f && logicalSize.Y > 0f)
        {
            displayScaleX = size.X / logicalSize.X;
            displayScaleY = size.Y / logicalSize.Y;
        }

        // 先把嵌套 Root 渲进当前后缓冲并发布，再采样刚发布的纹理。
        // 同一 GPU 队列上“写材质”先于“主 pass 采样”，不需要 CPU 等待。
        RenderNested();

        var texture = swapchain.PublishedTexture;
        if (texture == null)
            return;

        // 纹理是带余量的画布，内容只占左上角的 renderSize 区域。
        Vector2 uvMax = new(
            MathF.Min(1f, materialRenderSize.X / MathF.Max(swapchain.Width, 1f)),
            MathF.Min(1f, materialRenderSize.Y / MathF.Max(swapchain.Height, 1f))
        );

        var color = new RgbaFloat(1f, 1f, 1f, 1f);

        // 离屏目标里 UI 顶部对应纹理 v=0（NDC y=+1），采样时不需要 V 翻转。
        writer.Quad(
            new Vertex(Vector2.Zero, color, new Vector2(0f, 0f), texture),
            new Vertex(new Vector2(size.X, 0f), color, new Vector2(uvMax.X, 0f), texture),
            new Vertex(new Vector2(0f, size.Y), color, new Vector2(0f, uvMax.Y), texture),
            new Vertex(size, color, uvMax, texture)
        );

        // 即使本帧因为 vsync 门控没有重渲，也让下一帧继续进来检查时间。
        InvalidateContent();
    }

    /// <summary>
    /// 让所有存活嵌套窗口的内部 <see cref="Root"/> 子树内容缓存失效。
    /// <para>
    /// 嵌套窗口的 Root 不在父 UI 树里（<c>ParentContainer</c> 为 null），
    /// 父级的整树失效（<see cref="UIContainer.InvalidateContentSubtree"/>）走不到它。
    /// 环境上下文变化（例如资源提供者被替换）时由 <c>UIModule</c> 调用于此。
    /// </para>
    /// </summary>
    public static void InvalidateAllContentSubtrees()
    {
        UIWindow[] snapshot;

        lock (LiveGate)
        {
            for (int i = LiveWindows.Count - 1; i >= 0; i--)
                if (!LiveWindows[i].TryGetTarget(out _))
                    LiveWindows.RemoveAt(i);

            snapshot = new UIWindow[LiveWindows.Count];
            for (int i = 0; i < snapshot.Length; i++)
                LiveWindows[i].TryGetTarget(out snapshot[i]);
        }

        foreach (var window in snapshot)
            window?.Root?.InvalidateContentSubtree();
    }

    /// <summary>
    /// 由渲染器每帧调用：只驱动<b>不可见</b>的窗口（可见窗口在父级合成时
    /// 已经走过 BuildContent）。不可见的窗口没有父级 Compose 调用，
    /// 但嵌套应用仍需要按 1fps 更新 —— 这里补上这条驱动。
    /// </summary>
    internal static void TickHiddenWindows()
    {
        UIWindow[] snapshot;

        lock (LiveGate)
        {
            for (int i = LiveWindows.Count - 1; i >= 0; i--)
                if (!LiveWindows[i].TryGetTarget(out _))
                    LiveWindows.RemoveAt(i);

            snapshot = new UIWindow[LiveWindows.Count];
            for (int i = 0; i < snapshot.Length; i++)
                LiveWindows[i].TryGetTarget(out snapshot[i]);
        }

        foreach (var window in snapshot)
        {
            if (window == null || window.device.IsDisposed)
                continue;

            if (!window.IsEffectivelyVisible)
                window.RenderNested();
        }
    }

    private void EnsureSwapchain()
    {
        // 内容的像素尺寸每帧跟随父级 Scale 精确变化；纹理只作为「画布」，
        // 按 256 的倍数、只增不减地扩容。于是：
        //   - 分辨率随控件像素大小实时变化（viewport / UV 每帧更新）；
        //   - 缩放动画不会每帧重建纹理（只有跨过 256 边界才扩容）。
        // 这正是 ShaderContainer 用过的「固定画布 + 子区域采样」策略。
        float scale = resolutionScale > 0f ? resolutionScale : MathF.Max(RenderScale, 1e-3f);

        Vector2 renderSize = logicalSize * scale;
        materialScale = scale;
        Root.IngressScale = scale;
        materialRenderSize = new Vector2(MathF.Max(1f, renderSize.X), MathF.Max(1f, renderSize.Y));

        uint needWidth = (uint)MathF.Ceiling(materialRenderSize.X);
        uint needHeight = (uint)MathF.Ceiling(materialRenderSize.Y);

        Vector2 pixelSize = new(needWidth, needHeight);
        if (!float.IsNaN(lastPixelSize.X) && pixelSize != lastPixelSize)
            Resized?.Invoke();
        lastPixelSize = pixelSize;

        bool needAlloc =
            swapchain == null
            || needWidth > swapchain.Width
            || needHeight > swapchain.Height
            || swapchain.BufferCount != bufferCount;

        if (!needAlloc)
            return;

        uint canvasWidth = QuantizeCanvas(Math.Max(needWidth, swapchain?.Width ?? 0));
        uint canvasHeight = QuantizeCanvas(Math.Max(needHeight, swapchain?.Height ?? 0));

        var old = swapchain;
        swapchain = null;
        if (old != null)
        {
            old.Published -= HandleSwapchainPublished;
            old.Dispose();
        }

        swapchain = new UISwapchain(
            device,
            sampleLayout,
            canvasWidth,
            canvasHeight,
            bufferCount,
            $"UIWindow/{Name}"
        );
        swapchain.Published += HandleSwapchainPublished;

        Log.Debug(
            $"[UIWindow] '{Name}' canvas {canvasWidth}x{canvasHeight}, "
                + $"render {materialRenderSize.X:0.#}x{materialRenderSize.Y:0.#}"
        );
    }

    /// <summary>画布尺寸按 256 向上取整，减少缩放期间的重建次数。</summary>
    private static uint QuantizeCanvas(uint value)
    {
        const uint Step = 256;
        value = Math.Max(value, Step);
        return (value + Step - 1) / Step * Step;
    }

    private void HandleSwapchainPublished() => InvalidateContent();

    #region 嵌套渲染

    /// <summary>
    /// 把 <see cref="Root"/> 合成到交换链当前后缓冲，然后 <see cref="UISwapchain.Swap"/>。
    /// <para>
    /// 整个过程发生在主 UI 的合成阶段（渲染线程），提交顺序在主 pass 之前。
    /// 发布事件会让本控件的 quad 缓存失效，于是下一帧继续驱动嵌套应用。
    /// 渲染频率由上面的 vsync / 隐藏 1fps 门控决定。
    /// </para>
    /// </summary>
    private void RenderNested()
    {
        if (swapchain == null || materialRenderSize.X <= 0f || materialRenderSize.Y <= 0f)
            return;

        // 不可见时 1fps；开启 vsync 时按模拟刷新率节流；否则每个父帧都渲染。
        double intervalMs =
            !IsEffectivelyVisible ? 1000.0
            : SyncToVerticalBlank ? 1000.0 / Math.Max(1.0, RefreshRate)
            : 0.0;

        double nowMs = clock.Elapsed.TotalMilliseconds;
        if (intervalMs > 0 && !double.IsNaN(lastRenderMs) && nowMs - lastRenderMs < intervalMs)
            return;

        lastRenderMs = nowMs;

        EnsureNestedPipeline();

        int focusSeq = nestedFocusSeq;
        if (focusSeq != nestedFocusConsumedSeq)
        {
            nestedFocusConsumedSeq = focusSeq;
            Root.FocusAt(new Vector2(nestedFocusX, nestedFocusY));
        }

        nestedVertices.Clear();
        // 布局仍按逻辑尺寸，几何与文字按材质倍率放大 —— 与主 UI 的
        // Root.Scale 处理方式一致，文字因此会按目标分辨率重新光栅化。
        Root.Compose(
            nestedArena,
            Matrix3x2.Identity,
            logicalSize,
            1f,
            ++nestedFrame,
            materialScale
        );

        BuildNestedGpuVertices(materialRenderSize);

        bool hasGeometry = nestedGpuVertices.Count > 0;

        if (hasGeometry)
        {
            EnsureNestedVertexBuffer();
            var span = CollectionsMarshal.AsSpan(nestedGpuVertices);
            nestedVertexBuffer.Update(0, MemoryMarshal.AsBytes(span));
        }

        nestedCommandList ??= device.ResourceFactory.CreateCommandList("UIWindow.Nested");

        using (nestedCommandList.Record())
        {
            nestedCommandList.SetRenderTarget(swapchain.RenderTarget);
            nestedCommandList.ClearColorTarget(0, Background);

            if (hasGeometry)
            {
                nestedCommandList.SetPipeline(nestedPipeline);
                nestedCommandList.SetViewport(0f, 0f, materialRenderSize.X, materialRenderSize.Y);
                nestedCommandList.SetVertexBuffer(0, nestedVertexBuffer);
                DrawNestedBatches();
            }
        }

        device.SubmitCommands(nestedCommandList);
        swapchain.Swap();
        RenderedFrameCount++;
    }

    private void EnsureNestedPipeline()
    {
        if (nestedPipeline != null)
            return;

        EnsureWhiteSet();

        nestedVertexShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(NestedVertexCode),
                EntryPoint = "main",
                ResourceLayout = sampleLayout,
            }
        );

        nestedFragmentShader = device.ResourceFactory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(NestedFragmentCode),
                EntryPoint = "main",
                ResourceLayout = sampleLayout,
            }
        );

        var vertexLayout = new VertexLayoutDescription
        {
            Attributes =
            [
                new() { Format = VertexFormat.Float2, Offset = 0 },
                new() { Format = VertexFormat.Float4, Offset = 8 },
                new() { Format = VertexFormat.Float2, Offset = 24 },
            ],
            Stride = VertexSizeInBytes,
        };

        var description = new GraphicsDescription
        {
            RasterizerState = new()
            {
                CullMode = FaceCullMode.None,
                FillMode = PolygonFillMode.Solid,
                FrontFace = FrontFace.Clockwise,
                DepthClipEnabled = false,
                ScissorTestEnabled = true,
            },
            PrimitiveTopology = PrimitiveTopology.TriangleList,
            ShaderSet = new()
            {
                VertexLayouts = [vertexLayout],
                Shaders = [nestedVertexShader, nestedFragmentShader],
            },
            Outputs = swapchain.RenderTarget.OutputFormat,
            BlendState = NestedBlend,
        };

        nestedPipeline = device.ResourceFactory.CreatePipeline(
            new() { Mode = Boxer.Box<PipelineCreateInfo.IExtraCreateInfo, GraphicsDescription>(description), ResourceLayouts = [sampleLayout] }
        );
    }

    private void EnsureWhiteSet()
    {
        if (nestedWhiteSet != null)
            return;

        nestedWhiteTexture = device.ResourceFactory.CreateTexture(
            new TextureCreateInfo
            {
                Width = 1,
                Height = 1,
                ArrayLayers = 1,
                MipLevels = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
            }
        );
        nestedWhiteTexture.Update([255, 255, 255, 255], 0, 0, 0, 1, 1, 1, 0, 0);

        nestedWhiteSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo { Layout = sampleLayout, Texture = nestedWhiteTexture }
        );
    }

    private void BuildNestedGpuVertices(Vector2 contentSize)
    {
        nestedGpuVertices.Clear();
        nestedBatches.Clear();
        nestedBatchStarts.Clear();

        float scaleX = 2f / contentSize.X;
        float scaleY = 2f / contentSize.Y;

        IResourceSet current = null;
        bool started = false;

        foreach (var v in nestedVertices)
        {
            var rs = v.ResourceSet ?? nestedWhiteSet;

            if (!started || !ReferenceEquals(rs, current))
            {
                nestedBatches.Add(rs);
                nestedBatchStarts.Add(nestedGpuVertices.Count);
                current = rs;
                started = true;
            }

            nestedGpuVertices.Add(
                new GpuVertex
                {
                    Position = new Vector2(v.Position.X * scaleX - 1f, 1f - v.Position.Y * scaleY),
                    Color = v.Color,
                    UV = v.UV,
                }
            );
        }
    }

    private void DrawNestedBatches()
    {
        int count = nestedGpuVertices.Count;

        for (int b = 0; b < nestedBatches.Count; b++)
        {
            int begin = nestedBatchStarts[b];
            int end = b + 1 < nestedBatchStarts.Count ? nestedBatchStarts[b + 1] : count;
            int num = end - begin;
            num -= num % 3;
            if (num <= 0)
                continue;

            nestedCommandList.SetGraphicsResourceSet(0, nestedBatches[b]);
            nestedCommandList.Draw((uint)num, 1, (uint)begin, 0);
        }
    }

    private void EnsureNestedVertexBuffer()
    {
        uint required = (uint)(nestedGpuVertices.Count * VertexSizeInBytes);

        if (nestedVertexBuffer != null && nestedVertexBuffer.SizeInBytes >= required)
            return;

        Release(nestedVertexBuffer);
        nestedVertexBuffer = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = required,
                Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
            }
        );
    }

    private void Release(IDisposable resource)
    {
        if (resource is null)
            return;

        try
        {
            device.DisposeWhenIdle(resource);
        }
        catch (Exception ex)
        {
            Log.Warning(
                $"[UI] UIWindow '{Name}' deferred dispose failed, "
                    + $"falling back to immediate: {ex.Message}"
            );
            resource.Dispose();
        }
    }

    #endregion

    #region 事件与输入

    /// <summary>嵌套应用可直接使用的输入管理器（宿主就是本窗口）。</summary>
    public InputManager NestedInput => nestedInput;

    /// <summary>嵌套 UI 控件读取输入时使用的旧门面。</summary>
    public IInputRoot NestedLegacy => nestedLegacy;

    /// <summary>
    /// 最近一次转发进窗口的指针位置（窗口逻辑坐标）；指针不在窗口内时为 <c>null</c>。
    /// <para>供调试可视化使用。</para>
    /// </summary>
    public Vector2? PointerLocal
    {
        get
        {
            lock (pointerGate)
                return lastPointerLocal;
        }
    }

    private void SetPointerLocal(Vector2? value)
    {
        lock (pointerGate)
            lastPointerLocal = value;
    }

    /// <summary>
    /// 父 UI 把输入根注入 / 清空时调用：让桥接处理器改订阅新的上级原始事件流。
    /// </summary>
    protected override void OnInputRootChanged(IInputRoot root)
    {
        if (ReferenceEquals(parentInput, root))
            return;

        parentInput = root;
        inputBridge.Attach(root);
    }

    /// <summary>
    /// 挂到父容器后：把本窗口的 Context 设为内部 <see cref="Root"/> 的回退上下文。
    /// <para>
    /// <c>Root</c> 不在父 UI 树里（<c>ParentContainer</c> 为 null），
    /// 不设回退的话窗口里的控件从 Context 取不到资源管理器等环境能力。
    /// </para>
    /// </summary>
    protected override void OnAttached()
    {
        base.OnAttached();

        var fallback = ParentContainer?.Context;
        if (ReferenceEquals(Root.Context.Fallback, fallback))
            return;

        // 回退换了一个环境（首次挂载 / 换父）：内部 Root 的缓存可能来自旧环境（旧提供者），
        // 必须失效重建。
        Root.Context.Fallback = fallback;
        Root.InvalidateContentSubtree();
    }

    /// <inheritdoc/>
    protected override void OnDetached()
    {
        // 回退链里存的是父容器的 Context：摘下来后必须断掉，否则旧环境泄漏。
        // 窗口脱离父树后仍可能被渲染（不可见的窗口也会跑嵌套渲染），
        // 所以同样要让内部 Root 的缓存失效，不能继续用旧环境建的顶点。
        if (Root.Context.Fallback != null)
        {
            Root.Context.Fallback = null;
            Root.InvalidateContentSubtree();
        }

        base.OnDetached();
    }

    private static TimeSpan Now => clock.Elapsed;

    /// <summary>父 UI 的焦点系统把焦点交给本控件（常焦点）。</summary>
    public override void WhenFocus() => SetFocus(true);

    /// <summary>父 UI 的焦点系统把焦点交给本控件（位置焦点，带点击坐标）。</summary>
    public override void WhenFocus(Vector2[] positions) => SetFocus(true);

    /// <summary>父 UI 的焦点系统收回焦点。</summary>
    public override void WhenFocusLost()
    {
        base.WhenFocusLost();
        SetFocus(false);

        // 关键：清掉嵌套树的位置焦点。
        // 否则再次点击同一个输入框时，Root.FocusAt 的目标没有变化，
        // 不会重新派发 WhenFocus，UIInput 的静态 FocusedInput 还指向外层输入框，
        // 表现为“窗口里的输入框再也拿不回焦点”。
        Root.ClearFocusPosition();

        pointerDownInside = false;
        hasParentMouse = false;

        // 失去焦点后父级不会再转发这些键的 KeyUp，必须在这里补发。
        ReleaseHeldKeys();
    }

    /// <summary>失去焦点时把手上按住的键全部补发松开，避免嵌套侧卡键。</summary>
    private void ReleaseHeldKeys()
    {
        KeyCode[] released;
        lock (nestedHeldKeysGate)
        {
            if (nestedHeldKeys.Count == 0)
                return;

            released = [.. nestedHeldKeys];
            nestedHeldKeys.Clear();
        }

        foreach (var key in released)
            EnqueueEvent(new KeyboardEvent(this, Now, key, false, false, KeyModifiers.None));
    }

    /// <summary>
    /// 上级原始事件 → 嵌套输入事件。
    /// <para>
    /// 只有真正属于本窗口的事件才返回；坐标在这里换算成本窗口逻辑坐标，
    /// 随后由桥接处理器重新送入本窗口的 InputManager。
    /// </para>
    /// </summary>
    private IWindowEvent? TranslateParentEvent(IWindowEvent evt)
    {
        switch (evt)
        {
            case KeyboardEvent key:
                return TranslateKey(key);

            case TextInputEvent text:
                return isFocus && !string.IsNullOrEmpty(text.Text)
                    ? new TextInputEvent(this, text.Time, text.Text)
                    : null;

            case MouseButtonEvent button:
                return TranslateMouseButton(button);

            case MouseMotionEvent motion:
                return TranslateMouseMotion(motion);

            case MouseWheelEvent wheel:
                return TranslateMouseWheel(wheel);

            case TouchEvent touch:
                return TranslateTouch(touch);

            default:
                return null;
        }
    }

    /// <summary>上级原始坐标 → 父 UI 空间坐标。</summary>
    private float ParentScale => parentInput?.Scale ?? 1f;

    private IWindowEvent? TranslateKey(KeyboardEvent e)
    {
        // 无论是否还有焦点都要维护“按住集合”，否则焦点丢失时
        // 补发的松开事件会漏掉这一颗键。
        if (e.IsDown)
        {
            lock (nestedHeldKeysGate)
                nestedHeldKeys.Add(e.Key);
        }
        else
        {
            lock (nestedHeldKeysGate)
                nestedHeldKeys.Remove(e.Key);
        }

        if (!isFocus)
            return null;

        return new KeyboardEvent(this, e.Time, e.Key, e.IsDown, e.IsRepeat, e.Modifiers);
    }

    private IWindowEvent? TranslateMouseButton(MouseButtonEvent e)
    {
        Vector2 screen = ParentPointer(e.Position);

        if (e.IsDown)
        {
            if (!TryToWindow(screen, out var downLocal))
                return null;

            // 这一下即使还没聚焦也转发：父 UI 会在同一帧稍后把焦点交给窗口。
            pointerDownInside = true;
            SetPointerLocal(downLocal);
            RequestNestedFocus(downLocal);
            return new MouseButtonEvent(
                this,
                e.Time,
                e.Button,
                true,
                downLocal,
                e.ClickCount,
                e.IsTouch
            );
        }

        if (!isFocus && !pointerDownInside)
            return null;

        bool inside = TryToWindow(screen, out var local);
        if (!inside)
            local = ToWindow(screen);
        else
            SetPointerLocal(local);

        pointerDownInside = false;
        return new MouseButtonEvent(this, e.Time, e.Button, false, local, e.ClickCount, e.IsTouch);
    }

    private IWindowEvent? TranslateMouseMotion(MouseMotionEvent e)
    {
        if (!isFocus)
        {
            hasParentMouse = false;
            return null;
        }

        // 位置取上级累积后的光标：相对模式下原始 Position 不可用；
        // 增量用两次累积位置的差，旋转/缩放跟着 view 一起变换。
        Vector2 screen = ParentPointer(e.Position);
        Vector2 deltaScreen = hasParentMouse ? screen - lastParentMouseScreen : default;
        hasParentMouse = true;
        lastParentMouseScreen = screen;

        Vector2 local = ToWindow(screen);
        if (TryToWindow(screen, out var insideLocal))
            SetPointerLocal(insideLocal);

        Vector2 delta = local - ToWindow(screen - deltaScreen);

        return new MouseMotionEvent(this, e.Time, local, delta, e.Buttons, e.IsTouch);
    }

    /// <summary>上级光标位置（UI 空间）；没有可用的上级指针状态时退回原始坐标。</summary>
    private Vector2 ParentPointer(Vector2 rawPosition)
    {
        if (parentInput == null)
            return rawPosition * ParentScale;

        try
        {
            return parentInput.CursorPosition;
        }
        catch (NotSupportedException)
        {
            // 上级没有挂指针处理器：仍然允许子 UI 用原始坐标工作。
            return rawPosition * ParentScale;
        }
    }

    private IWindowEvent? TranslateMouseWheel(MouseWheelEvent e)
    {
        Vector2 screen = ParentPointer(e.MousePosition);
        bool inside = TryToWindow(screen, out _);
        if (!isFocus && !inside)
            return null;

        Vector2 local = ToWindow(screen);
        if (inside)
            SetPointerLocal(local);

        return new MouseWheelEvent(this, e.Time, new Vector2(0f, e.Delta.Y), e.IsFlipped, local);
    }

    private IWindowEvent? TranslateTouch(TouchEvent e)
    {
        ulong id = (ulong)e.FingerId;
        Vector2 screen = e.Position * ParentScale;

        switch (e.Phase)
        {
            case TouchPhase.Began:
            {
                if (!TryToWindow(screen, out var local))
                    return null;

                touchDownInside.Add(id);
                SetPointerLocal(local);
                RequestNestedFocus(local);
                return CreateTouch(e, local, e.Delta * ParentScale);
            }

            case TouchPhase.Moved:
            {
                if (!TryToWindow(screen, out var local))
                    return null;

                SetPointerLocal(local);
                Vector2 delta = local - ToWindow((e.Position - e.Delta) * ParentScale);
                return CreateTouch(e, local, delta);
            }

            case TouchPhase.Ended:
            case TouchPhase.Canceled:
            {
                // 是否是我们接管过的那根手指：按下在窗口内、抬起在窗口外时，
                // 也必须把松开事件送到嵌套输入，否则它会一直认为手指还按着。
                bool tracked = touchDownInside.Remove(id);
                if (!tracked && !isFocus)
                    return null;

                Vector2 local = TryToWindow(screen, out var insideLocal)
                    ? insideLocal
                    : ToWindow(screen);

                if (TryToWindow(screen, out _))
                    SetPointerLocal(local);

                return CreateTouch(e, local, e.Delta * ParentScale);
            }

            default:
                return null;
        }
    }

    private TouchEvent CreateTouch(TouchEvent source, Vector2 local, Vector2 delta) =>
        new(
            this,
            source.Time,
            source.FingerId,
            source.Phase,
            local,
            delta,
            source.Pressure,
            source.IsPrimary
        );

    private bool TryToWindow(Vector2 screenPoint, out Vector2 local)
    {
        local = ToWindow(screenPoint);
        return local.X >= 0f && local.Y >= 0f && local.X < logicalSize.X && local.Y < logicalSize.Y;
    }

    /// <summary>
    /// 请求把嵌套 Root 的焦点交给逻辑坐标 <paramref name="local"/> 处的控件。
    /// <para>输入线程只写序号与坐标，真正的命中测试在渲染线程的 RenderNested 里做。</para>
    /// </summary>
    private void RequestNestedFocus(Vector2 local)
    {
        nestedFocusX = local.X * materialScale;
        nestedFocusY = local.Y * materialScale;
        nestedFocusSeq = nestedFocusSeq + 1;
    }

    /// <summary>屏幕坐标 → 本窗口逻辑坐标（含父级旋转/缩放）。</summary>
    private Vector2 ToWindow(Vector2 screenPoint)
    {
        var view = ParentContainer?.FindView(this);
        if (view == null)
            return screenPoint;

        Vector2 displayLocal = view.ToLocal(screenPoint);
        return new Vector2(
            displayLocal.X / MathF.Max(displayScaleX, 1e-4f),
            displayLocal.Y / MathF.Max(displayScaleY, 1e-4f)
        );
    }

    /// <summary>
    /// 把上级原始事件换算后送入本窗口的输入管理器。
    /// <para>
    /// 走 <see cref="EnqueueEvent"/>：既进本窗口事件队列（嵌套应用可 Poll），
    /// 也立刻分发给 <see cref="nestedInput"/>。
    /// </para>
    /// </summary>
    private sealed class WindowInputBridge : ChildUIInputHandler
    {
        private readonly UIWindow owner;

        public WindowInputBridge(UIWindow owner) => this.owner = owner;

        protected override IEnumerable<IWindowEvent> Translate(IWindowEvent evt)
        {
            var translated = owner.TranslateParentEvent(evt);
            if (translated != null)
                yield return translated;
        }

        protected override void DispatchToChild(IWindowEvent evt) => owner.EnqueueEvent(evt);
    }

    #endregion

    #region IHost（嵌套应用的输入宿主）

    IInputRoot IHost.Input => nestedLegacy;

    float IHost.Scale => materialScale;

    Vector2 IHost.Size => logicalSize;

    bool IHost.TextInput
    {
        get => attributes.Get<bool>(WindowAttribute.TextInput);
        set => attributes.Set(WindowAttribute.TextInput, Boxer.Box(value));
    }

    bool IHost.EnableMouseRelative
    {
        get => attributes.Get<bool>(WindowAttribute.RelativeMouse);
        set => attributes.Set(WindowAttribute.RelativeMouse, Boxer.Box(value));
    }

    event Func<IWindowEvent, Task> IHost.OnEvent
    {
        add => onEvent += value;
        remove => onEvent -= value;
    }

    // 嵌套窗口与父窗口共用系统剪贴板：转发给父输入管理器。
    // parentInput 为 null 时说明窗口还没挂到父树，按“不支持”处理。
    string IHost.GetClipboardText() => parentInput?.GetClipBoardText();

    bool IHost.SetClipboardText(string text) => parentInput?.SetClipBoardText(text) ?? false;

    #endregion

    /// <inheritdoc/>
    public override void Dispose()
    {
        // 先停嵌套应用：它的更新回调可能还在读 Root / 设备资源。
        EntryHandle handle;
        lock (nestedHandleGate)
        {
            handle = nestedHandle;
            nestedHandle = null;
        }
        handle?.Cancel();

        var chain = swapchain;
        swapchain = null;
        if (chain != null)
        {
            chain.Published -= HandleSwapchainPublished;
            chain.Dispose();
        }

        // 先拆嵌套 UI 树，再放 GPU 资源。
        Root?.Dispose();

        Release(nestedWhiteSet);
        Release(nestedWhiteTexture);
        Release(nestedCommandList);
        Release(nestedVertexBuffer);
        Release(nestedPipeline);
        Release(nestedFragmentShader);
        Release(nestedVertexShader);

        nestedWhiteSet = null;
        nestedWhiteTexture = null;
        nestedCommandList = null;
        nestedVertexBuffer = null;
        nestedPipeline = null;
        nestedFragmentShader = null;
        nestedVertexShader = null;

        nestedVertices.Clear();
        nestedGpuVertices.Clear();
        nestedBatches.Clear();
        nestedBatchStarts.Clear();

        // 虚拟设备回收本窗口创建的全部 GPU 资源。父设备若已先释放，
        // 这里是幂等空操作。
        device.Dispose();

        if (parentInput != null)
        {
            inputBridge.Detach();
            parentInput = null;
        }

        onEvent = null;

        lock (eventGate)
            events.Clear();

        Resized = null;
        Moved = null;
        FocusGained = null;
        FocusLost = null;
        CloseRequested = null;

        base.Dispose();
    }
}
