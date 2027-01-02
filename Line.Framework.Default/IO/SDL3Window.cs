using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Graphics;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using SDL3;
using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Default.IO;

/// <summary>
/// SDL3 的 <see cref="IWindow"/> 实现。
/// <para>
/// <b>本类不轮询事件、不跑循环</b>。事件由 <see cref="Sdl3EventPump"/> 泵出后按
/// <see cref="IWindow.Id"/> 投递到 <see cref="Enqueue"/>：窗口状态事件直接
/// 触发本类的 event，输入事件转换后进队列等 <see cref="PollEvent"/> 取。
/// </para>
/// <para>
/// <b>线程模型</b>：SDL 的窗口操作应发生在创建窗口的线程上，而渲染线程会
/// 每帧读取 <see cref="Size"/> / <see cref="PixelSize"/>。因此窗口状态用缓存
/// 暴露给外部（读缓存不碰 SDL），写操作立即更新缓存、再把 SDL 调用排到
/// 窗口线程；缓存由 Resized / Moved / Shown / Hidden / Fullscreen 等事件刷新。
/// </para>
/// </summary>
public sealed class SDL3Window : ISdl3Window
{
    private readonly int windowThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<Action> pendingWindowThreadActions = new();
    private bool ownsWindow;
    private nint window;
    private SwapchainSource source;
    private bool disposed;

    /// <summary>
    /// 已设置的图标 surface。
    /// <para>
    /// SDL 的窗口图标是「引用一个 surface」，我们必须自己持有并在下次设置
    /// 或销毁窗口时释放 —— 否则每换一次图标泄漏一张 surface。
    /// </para>
    /// </summary>
    private nint iconSurface;

    /// <summary>
    /// 窗口状态缓存。
    /// <para>
    /// SDL 的窗口读写应发生在创建窗口的那条线程上，而 <see cref="Size"/> /
    /// <see cref="PixelSize"/> 会被渲染线程每帧读取。这里把「读」变成读缓存，
    /// 「写」变成“立即更新缓存 + 把 SDL 调用排到窗口线程”，从而既不在渲染
    /// 线程碰 SDL，也不会出现“设完马上读还是旧值”。
    /// </para>
    /// <para>缓存由窗口事件（Resized / Moved / Shown / Hidden / Fullscreen）刷新。</para>
    /// </summary>
    private readonly object stateGate = new();

    private Vector2 cachedSize;
    private Vector2 cachedPixelSize;
    private Vector2 cachedPosition;
    private string cachedTitle = string.Empty;
    private bool cachedVisible;
    private bool cachedFullScreen;
    private bool cachedKeyboardFocus;
    private bool cachedMouseFocus;

    /// <summary>
    /// 新到的事件。由事件泵在主线程写入，由使用方（Update 循环）在另一线程读取。
    /// <para>
    /// <b>存的是已转换的抽象层事件</b>，不是原生 <c>SDL.Event</c>：
    /// 原生事件里可能有指向 SDL 内部缓冲区的指针，下一次 <c>SDL_PumpEvents</c>
    /// 就被覆写。所以必须在入队时（事件还活着）完成转换。
    /// </para>
    /// </summary>
    private readonly ConcurrentQueue<IWindowEvent> eventsQueue = new();

    /// <summary>
    /// 已被 filter 拒绝过的事件。
    /// <para>
    /// 「按需筛选」要求不匹配的事件不能丢 —— 下一次用别的 filter 还要能取到。
    /// 这里按到达顺序保存，满了覆盖最旧的（长时间无人认领的事件本来也没有价值）。
    /// </para>
    /// </summary>
    private readonly CircularBuffer<IWindowEvent> eventsBuffer;

    /// <summary>
    /// 事件容量，队列与暂存缓冲共用同一个值。
    /// <para>
    /// <b>必须在构造前定好</b>：<see cref="CircularBuffer{T}.Size"/> 的 setter 会
    /// 清空缓冲，运行期改等于丢掉全部未处理事件。
    /// </para>
    /// </summary>
    public int EventCapacity { get; }

    /// <summary>默认容量。</summary>
    public const int DefaultEventCapacity = 48;

    public string Name => Title;

    /// <summary><c>SDL_Window*</c>。这是逃生口，不在 <see cref="IWindow"/> 契约里。</summary>
    public nint NativeHandle => window;

    /// <summary>同 <see cref="NativeHandle"/>，见 <see cref="ISdlWindowSource"/>。</summary>
    public nint SdlWindow => window;

    /// <summary>
    /// 平台窗口 ID。
    /// <para>
    /// <c>private set</c> 而不是 get-only：两个公开构造器都转发到
    /// <c>Initialize</c>，而 get-only 自动属性只能在构造器体内赋值。
    /// </para>
    /// </summary>
    public uint Id { get; private set; }

    public WindowAttributes Attributes { get; } = new();

    public SwapchainSource Source => source;

    public event Action Resized;
    public event Action Moved;
    public event Action FocusGained;
    public event Action FocusLost;
    public event Action CloseRequested;

    /// <summary>
    /// 新建一个 SDL 窗口。
    /// <para>
    /// <b>不要传</b> <c>WindowFlags.Transparent</c>：SDL GPU 会拒绝透明窗口。
    /// 抽象层的 <see cref="WindowFlags"/> 也没有 OpenGL / Vulkan / Metal ——
    /// 那三个对 Veldrid 只是干扰项，对 SDL GPU 则是建链失败的根源。
    /// </para>
    /// </summary>
    public SDL3Window([Const(ConstDepth.DEPTH1_OR_GREATER)] WindowCreateInfo info, int eventCapacity = DefaultEventCapacity)
    {
        info = info.WithSanitizedSize();
        EventCapacity = eventCapacity > 0 ? eventCapacity : DefaultEventCapacity;
        eventsBuffer = new(EventCapacity);
        Initialize(info.Title, info.Width, info.Height, info.Flags);
    }

    /// <summary>新建一个 SDL 窗口（逐参数形式）。</summary>
    public SDL3Window(
        string title = "Title",
        int width = 640,
        int height = 480,
        WindowFlags flags =
            WindowFlags.Resizable | WindowFlags.InputFocus | WindowFlags.MouseFocus,
        int eventCapacity = DefaultEventCapacity
    )
    {
        EventCapacity = eventCapacity > 0 ? eventCapacity : DefaultEventCapacity;
        eventsBuffer = new(EventCapacity);
        Initialize(title, width, height, flags);
    }

    /// <summary>
    /// <b>关闭 SDL 的「合成输入」。</b>
    /// <para>
    /// SDL 默认会把一类输入伪造成另一类：触摸生成鼠标、鼠标生成触摸、
    /// 笔生成鼠标 / 触摸。这会让应用分不清「用户真的按了鼠标」还是
    /// 「用户摸了屏幕」—— 典型后果是触屏笔记本上滑动一次屏幕，
    /// 同时收到 TouchEvent 和 MouseMotionEvent，处理两边就动了两遍。
    /// </para>
    /// <para>
    /// 本框架的选择：<b>只转发真实事件，不做任何转换</b>。
    /// 需要「触摸当鼠标用」的场景由上层按需实现 —— 那时它明确知道自己
    /// 要这么做，而不是被 SDL 悄悄替你决定。
    /// </para>
    /// <para>
    /// 四个 hint 的默认值都是 <c>"1"</c>（会合成），所以必须显式设 <c>"0"</c>。
    /// </para>
    /// </summary>
    private static void ApplySyntheticInputHints()
    {
        SDL.SetHint(SDL.Hints.TouchMouseEvents, "0"); // 触摸 → 鼠标
        SDL.SetHint(SDL.Hints.MouseTouchEvents, "0"); // 鼠标 → 触摸
        SDL.SetHint(SDL.Hints.PenMouseEvents, "0"); // 笔 → 鼠标
        SDL.SetHint(SDL.Hints.PenTouchEvents, "0"); // 笔 → 触摸
    }

    /// <summary>
    /// 选择视频驱动。
    /// <para>
    /// <b>必须在 <c>SDL_Init</c> 之前调用</b> —— hint 在子系统初始化时被读取，
    /// 之后再设不会生效。
    /// </para>
    /// <para>
    /// Linux 上优先 Wayland：X11 / XWayland 下输入法（fcitx5 等通过
    /// <c>zwp_text_input</c> 协议）不可用，且相对鼠标模式抓不住光标
    /// （<c>SDL_SetWindowRelativeMouseMode</c> 在 XWayland 下常被忽略）。
    /// 只有确实跑在 Wayland 会话里（<c>WAYLAND_DISPLAY</c> 有值）才这么设，
    /// 否则指定一个不可用的驱动会让 <c>SDL_Init</c> 直接失败。
    /// </para>
    /// <para>
    /// 驱动顺序写成 <c>"wayland,x11"</c> 而不是只写 <c>"wayland"</c>：
    /// 前者在 Wayland 不可用时自动回退到 X11，后者会硬失败。
    /// </para>
    /// </summary>
    private static void ApplyVideoDriverHint()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (string.IsNullOrEmpty(wayland))
        {
            // 纯 X11 会话：保持 SDL 默认选择，不强行指定。
            return;
        }

        SDL.SetHint(SDL.Hints.VideoDriver, "wayland,x11");
    }

    private void Initialize(string title, int width, int height, WindowFlags flags)
    {
        if (width <= 0)
            width = 640;
        if (height <= 0)
            height = 480;

        if (string.IsNullOrEmpty(title))
            title = "Title";

        // 驱动 hint 必须在 SDL_Init 之前。
        ApplyVideoDriverHint();

        // 关掉 SDL 的合成输入（触摸↔鼠标、笔↔鼠标/触摸）。
        // 这条不依赖初始化时机（文档说 can be set anytime），
        // 但放在这里是为了和驱动 hint 一起，方便对照。
        ApplySyntheticInputHints();

        // 竖屏 / 横屏提示，与旧 Window 保持一致（移动端有意义）。
        // 注意 SDL3Window 不再自己 SDL_Init 之后的 hint 顺序依赖 ——
        // 这里只设创建窗口时会被读到的 hint。
        if (width < height)
            SDL.SetHint(SDL.Hints.Orientations, "Portrait");
        else if (width > height)
            SDL.SetHint(SDL.Hints.Orientations, "Landscape");

        // SDL_Init 是引用计数的：这里只确保视频子系统可用，
        // 不负责 Quit（销毁窗口不等于关子系统）。
        if (!SDL.Init(SDL.InitFlags.Video | SDL.InitFlags.Events))
            throw new InvalidOperationException($"SDL_Init(Video|Events) failed: {SDL.GetError()}");

        // 实际选中的驱动可能不是我们请求的（Wayland 不可用时会回退 X11）。
        // 这条日志是排查「输入法不工作 / 光标抓不住」的第一手信息 ——
        // 那些症状基本都是跑在 x11 上导致的。
        var driver = SDL.GetCurrentVideoDriver() ?? "<unknown>";
        if (!string.Equals(driver, "wayland", StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(
                $"[SDL3Window] video driver is '{driver}'. On Linux, X11/XWayland does not "
                    + "support IME (zwp_text_input) and often ignores relative mouse mode; "
                    + "wayland is preferred when available."
            );
        }

        var handle = SDL.CreateWindow(
            title,
            width,
            height,
            SDL3Converter.ConvertWindowFlags(flags)
        );
        if (handle == nint.Zero)
            throw new InvalidOperationException($"SDL_CreateWindow failed: {SDL.GetError()}");

        SDL.ShowWindow(handle);

        window = handle;
        ownsWindow = true;
        Id = SDL.GetWindowID(handle);
        source = BuildSource(handle);
        RefreshStateCache();

        Attributes.Changing += OnAttributeChanging;
        Sdl3EventPump.Register(this);
    }

    /// <summary>
    /// 包装一个已存在的 SDL 窗口。
    /// </summary>
    /// <param name="existingWindow"><c>SDL_Window*</c>。</param>
    /// <param name="ownsWindow">
    /// 是否由本对象负责 <c>SDL_DestroyWindow</c>。
    /// <para>
    /// 借用时传 <c>false</c> —— 与 <c>VeldridTexture(owns: false)</c> 是同一条防线：
    /// 包装「不拥有」的资源时，<see cref="Dispose"/> 绝不能碰它。
    /// </para>
    /// </param>
    public SDL3Window(nint existingWindow, bool ownsWindow = false)
    {
        if (existingWindow == nint.Zero)
            throw new ArgumentException("SDL_Window* is null.", nameof(existingWindow));

        EventCapacity = DefaultEventCapacity;
        window = existingWindow;
        this.ownsWindow = ownsWindow;
        Id = SDL.GetWindowID(existingWindow);
        source = BuildSource(existingWindow);
        eventsBuffer = new(EventCapacity);
        RefreshStateCache();

        Attributes.Changing += OnAttributeChanging;
        Sdl3EventPump.Register(this);
    }

    // ------------------------------------------------------------------ Source

    /// <summary>
    /// 按当前视频驱动把所有<b>已知</b>的原生句柄一次填满。
    /// <para>
    /// 「一次填满」而非「按后端回答」是本设计的核心：窗口不知道后端是谁，
    /// 后端来挑自己那份，挑不到就抛。这样就不存在「按后端分支填 source」
    /// 那种把 <c>wl_surface*</c> 填进 SDL 槽位的机会。
    /// </para>
    /// </summary>
    private static SwapchainSource BuildSource(nint handle)
    {
        var driver = SDL.GetCurrentVideoDriver();
        var props = SDL.GetWindowProperties(handle);
        var result = new SwapchainSource();

        switch (driver)
        {
            case "wayland":
                result.Surface = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowWaylandSurfacePointer,
                    nint.Zero
                );
                result.Connection = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowWaylandDisplayPointer,
                    nint.Zero
                );
                result.Kind = NativeWindowKind.Wayland;
                break;

            case "x11":
                result.Surface = (nint)
                    SDL.GetNumberProperty(props, SDL.Props.WindowX11WindowNumber, 0);
                result.Connection = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowX11DisplayPointer,
                    nint.Zero
                );
                result.Kind = NativeWindowKind.Xlib;
                break;

            case "windows":
                result.Surface = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowWin32HWNDPointer,
                    nint.Zero
                );
                result.Connection = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowWin32InstancePointer,
                    nint.Zero
                );
                result.Kind = NativeWindowKind.Win32;
                break;

            case "cocoa":
                result.Surface = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowCocoaWindowPointer,
                    nint.Zero
                );
                result.Kind = NativeWindowKind.Cocoa;
                break;

            case "Android":
                result.Surface = SDL.GetPointerProperty(
                    props,
                    SDL.Props.WindowAndroidSurfacePointer,
                    nint.Zero
                );
                result.Connection = SDL.GetAndroidJNIEnv();
                result.Kind = NativeWindowKind.AndroidSurface;
                break;

            default:
                Log.Warning(
                    $"SDL3Window: unknown video driver '{driver}'; SwapchainSource left empty. "
                        + "Only the SDL3 GPU backend can present to this window."
                );
                return result;
        }

        // 空句柄现在就喊出来，别留到后端去生成一句完全无关的报错。
        if (result.Surface == nint.Zero)
            Log.Warning(
                $"SDL3Window: native handle for driver '{driver}' is null; "
                    + "the Veldrid backend will not be able to present to this window."
            );

        return result;
    }

    // ------------------------------------------------------------------ 状态

    public Vector2 Size
    {
        get
        {
            lock (stateGate)
                return cachedSize;
        }
        set
        {
            var size = new Vector2(MathF.Max(value.X, 1f), MathF.Max(value.Y, 1f));
            lock (stateGate)
                cachedSize = size;

            RunOnWindowThread(() =>
            {
                if (window == nint.Zero)
                    return;

                SDL.SetWindowSize(window, (int)size.X, (int)size.Y);
                RefreshStateCache();
            });
        }
    }

    /// <summary>
    /// 像素尺寸。必须是像素而不是逻辑尺寸：HiDPI / 分数缩放下两者不同，
    /// 用错会让 surface 与 swapchain 尺寸不匹配、present 静默失败。
    /// </summary>
    public Vector2 PixelSize
    {
        get
        {
            lock (stateGate)
                return cachedPixelSize;
        }
    }

    /// <summary>像素尺寸退化只报一次，避免每帧刷屏。</summary>
    private bool pixelSizeDegradeReported;

    public Vector2 Position
    {
        get
        {
            lock (stateGate)
                return cachedPosition;
        }
        set
        {
            lock (stateGate)
                cachedPosition = value;

            RunOnWindowThread(() =>
            {
                if (window == nint.Zero)
                    return;

                SDL.SetWindowPosition(window, (int)value.X, (int)value.Y);
                RefreshStateCache();
            });
        }
    }

    public string Title
    {
        get
        {
            lock (stateGate)
                return cachedTitle;
        }
        set
        {
            var title = value ?? string.Empty;
            lock (stateGate)
                cachedTitle = title;

            RunOnWindowThread(() =>
            {
                if (window != nint.Zero)
                    SDL.SetWindowTitle(window, title);
            });
        }
    }

    public bool Exists => window != nint.Zero;

    public bool IsFocus
    {
        get
        {
            lock (stateGate)
                return cachedKeyboardFocus;
        }
    }

    /// <summary>鼠标是否落在本窗口上。</summary>
    public bool IsMouseFocus
    {
        get
        {
            lock (stateGate)
                return cachedMouseFocus;
        }
    }

    public bool Visible
    {
        get
        {
            lock (stateGate)
                return cachedVisible;
        }
        set
        {
            lock (stateGate)
                cachedVisible = value;

            RunOnWindowThread(() =>
            {
                if (window == nint.Zero)
                    return;

                if (value)
                    SDL.ShowWindow(window);
                else
                    SDL.HideWindow(window);

                RefreshStateCache();
            });
        }
    }

    public bool FullScreen
    {
        get
        {
            lock (stateGate)
                return cachedFullScreen;
        }
        set
        {
            lock (stateGate)
                cachedFullScreen = value;

            RunOnWindowThread(() =>
            {
                if (window == nint.Zero)
                    return;

                SDL.SetWindowFullscreen(window, value);

                // SDL_SetWindowFullscreen 会重新配置窗口（改变 grab、重新关联 surface），
                // 过程中会把 relative mouse mode 与光标可见性一并重置。
                // 我们的 Attributes 记的是「用户意图」，此刻已与实际状态分叉，
                // 必须重新落地一遍 —— 否则全屏后系统光标会突然冒出来。
                ReapplyInputState();
                RefreshStateCache();
            });
        }
    }

    /// <summary>
    /// 从 SDL 重新读取窗口状态写入缓存。<b>必须在窗口线程上调用。</b>
    /// </summary>
    private void RefreshStateCache()
    {
        if (window == nint.Zero)
            return;

        SDL.GetWindowSize(window, out int w, out int h);

        if (!SDL.GetWindowSizeInPixels(window, out int pw, out int ph) || pw <= 0 || ph <= 0)
        {
            if (!pixelSizeDegradeReported)
            {
                pixelSizeDegradeReported = true;
                Log.Warning(
                    $"[SDL3Window] GetWindowSizeInPixels failed ({SDL.GetError()}); "
                        + "PixelSize falls back to the logical size. The swapchain may "
                        + "be created with a wrong (logical) size on HiDPI displays."
                );
            }

            pw = w;
            ph = h;
        }

        SDL.GetWindowPosition(window, out int x, out int y);
        var flags = SDL.GetWindowFlags(window);
        string title = SDL.GetWindowTitle(window) ?? string.Empty;

        bool keyboardFocus = SDL.GetKeyboardFocus() == window;
        bool mouseFocus = SDL.GetMouseFocus() == window;

        lock (stateGate)
        {
            cachedSize = new Vector2(w, h);
            cachedPixelSize = new Vector2(pw, ph);
            cachedPosition = new Vector2(x, y);
            cachedTitle = title;
            cachedVisible = (flags & SDL.WindowFlags.Hidden) == 0;
            cachedFullScreen = (flags & SDL.WindowFlags.Fullscreen) != 0;
            cachedKeyboardFocus = keyboardFocus;
            cachedMouseFocus = mouseFocus;
        }
    }

    /// <summary>
    /// 把「用户意图」（相对模式 + 光标显隐）重新落地到 SDL。
    /// <para>
    /// 用于那些会**重置**窗口输入状态的平台操作之后：切换全屏、
    /// 窗口被重新配置、从最小化恢复等。SDL 在这些路径上不会保留
    /// 我们设置过的 grab / cursor 状态。
    /// </para>
    /// </summary>
    internal void ReapplyInputState()
    {
        if (window == nint.Zero)
            return;

        SDL.SetWindowRelativeMouseMode(window, Attributes.RelativeMouse);
        ApplyCursorState();
    }

    /// <summary>
    /// 只发通知，不释放任何东西 —— 由持有方决定善后
    /// （旧实现把「点 X」和「Dispose 自己」揉在一起，两者无法区分）。
    /// </summary>
    public void RequestClose() => CloseRequested?.Invoke();

    // ------------------------------------------------------------------ 事件

    /// <summary>
    /// 让本窗口的事件可读。
    /// <para>
    /// SDL3 的队列是进程级的，所以这里委托给全局泵：泵一次，
    /// 再按 WindowID 分发到各窗口。多个窗口先后调用时只有第一次真正泵，
    /// 其余因「本帧已泵过」而直接返回。
    /// </para>
    /// </summary>
    public void PumpEvents()
    {
        if (disposed)
            return;

        DrainWindowThreadActions();
        Sdl3EventPump.Pump(force: false);
    }

    /// <summary>
    /// 把会改动窗口状态的 SDL 调用挪到创建窗口的那条线程上执行。
    /// <para>
    /// SDL 的视频 / 输入窗口操作并不保证跨线程安全；Windows 上文本输入
    /// （IMM 上下文）更是硬性绑定窗口线程，直接在渲染线程调用会表现为
    /// 「窗口能点、键盘没反应」。属性表本身可以立即记录用户意图，
    /// 但真正的 SDL 调用统一留到窗口线程下一次 <see cref="PumpEvents"/>。
    /// </para>
    /// </summary>
    private void RunOnWindowThread(Action action)
    {
        if (action == null)
            return;

        if (Environment.CurrentManagedThreadId == windowThreadId)
        {
            action();
            return;
        }

        pendingWindowThreadActions.Enqueue(action);
    }

    private void ApplyTextInputOnWindowThread(bool enable) =>
        RunOnWindowThread(() => ApplyTextInput(enable));

    private void ApplyTextInput(bool enable)
    {
        if (disposed || window == nint.Zero)
            return;

        Log.Debug(
            $"[SDL3Window] ApplyTextInput({enable}) thread={Environment.CurrentManagedThreadId}"
        );

        // 刻意不调 SDL_RaiseWindow：开启文本输入不需要提前台，而 RaiseWindow
        // 在 X11 / XWayland 下可能同步等待窗口管理器，平铺合成器长期不应答时
        // 会阻塞调用线程。
        if (enable)
            SDL.StartTextInput(window);
        else
            SDL.StopTextInput(window);
    }

    /// <summary>
    /// 执行所有已排队的窗口操作。
    /// <para>
    /// 正常情况下由窗口线程的 <see cref="PumpEvents()"/> 顺带调用；
    /// 当事件泵跑在独立线程上时，窗口模块会另起一条
    /// <c>RequiresAppThread</c> 的线程调用本方法，确保 SDL 调用仍落在
    /// 创建窗口的那条线程上。
    /// </para>
    /// </summary>
    internal void DrainWindowThreadActions()
    {
        while (pendingWindowThreadActions.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error($"[SDL3Window] window-thread action failed: {ex}");
            }
        }
    }

    /// <summary>
    /// 强制泵一次，跳过「本帧已泵过」的判断。
    /// <para>
    /// 用于自建主循环、或刚创建窗口需要立刻拿到事件时。
    /// 调用方需要把 <see cref="IWindow"/> 转成 <see cref="SDL3Window"/> 才能用。
    /// </para>
    /// </summary>
    public void PumpEvents(bool force)
    {
        if (disposed)
            return;

        DrainWindowThreadActions();
        Sdl3EventPump.Pump(force);
    }

    /// <summary>
    /// 取走第一个匹配的事件。
    /// <para>
    /// <b>顺序</b>：先看暂存缓冲（更旧），再看新到队列 —— 否则新事件会插队，
    /// 同类型事件的先后顺序会被打乱。
    /// </para>
    /// <para>
    /// <b>不匹配的不丢</b>：缓冲里不匹配的留在原位；队列里不匹配的搬进缓冲，
    /// 等下次别的 filter 来取。缓冲满了覆盖最旧的。
    /// </para>
    /// </summary>
    public bool PollEvent(out IWindowEvent evt, Func<IWindowEvent, bool> filter = null)
    {
        // ① 先看缓冲：更早到达的事件必须先返回。
        var count = eventsBuffer.Count;
        for (long i = 0; i < count; i++)
        {
            var candidate = eventsBuffer[i];

            if (filter == null || filter(candidate))
            {
                eventsBuffer.RemoveAt(i);
                evt = candidate;
                return true;
            }
        }

        // ② 再看队列：命中即停，剩下的留在队列里等下次。
        while (eventsQueue.TryDequeue(out var candidate))
        {
            if (filter == null || filter(candidate))
            {
                evt = candidate;
                return true;
            }

            eventsBuffer.Add(candidate);
        }

        evt = null;
        return false;
    }

    /// <summary>
    /// 事件泵投递入口（主线程调用，原生事件此时仍然有效）。
    /// </summary>
    internal void Enqueue(SDL.Event evt)
    {
        // 窗口状态事件（尺寸 / 焦点 / 关闭 / 全屏…）是「最新值」语义：
        // 直接触发 IWindow 的 event，不进队列。队列只承载「序列」语义的输入。
        if (TryHandleWindowEvent(evt))
            return;

        // 转换必须在这里做：原生事件里的字符串指针在下一次泵事件时就失效了。
        Enqueue(SDL3EventConverter.Convert(this, evt));
    }

    /// <summary>
    /// 处理窗口状态事件。
    /// <para>
    /// 输入状态的重应用（抓取 / 光标）也在这里做 —— 只有窗口实现自己
    /// 知道它需要重设什么，<c>WindowType</c> 不该替它操心。
    /// </para>
    /// </summary>
    /// <returns>true 表示已被处理，不要再入队。</returns>
    private bool TryHandleWindowEvent(SDL.Event evt)
    {
        switch ((SDL.EventType)evt.Type)
        {
            case SDL.EventType.WindowResized:
                RefreshStateCache();
                Resized?.Invoke();
                return true;

            case SDL.EventType.WindowPixelSizeChanged:
                // DPI / 显示缩放变化：逻辑尺寸可能不变，但像素尺寸变了。
                RefreshStateCache();
                Resized?.Invoke();
                return true;

            case SDL.EventType.WindowMoved:
                RefreshStateCache();
                Moved?.Invoke();
                return true;

            case SDL.EventType.WindowShown:
            case SDL.EventType.WindowHidden:
                RefreshStateCache();
                return true;

            case SDL.EventType.WindowMaximized:
                RefreshStateCache();
                return true;

            case SDL.EventType.WindowFocusGained:
                // 这里曾经调 Raise() —— 但已经拿到焦点了，再请求「提到前台」
                // 是自我循环，且 RaiseWindow 在 X11/XWayland 下会同步等窗口
                // 管理器应答。事件分发跑在应用线程上，一次阻塞就是整帧停摆，
                // 所以这条路径上不能有阻塞调用。

                // 拿到焦点后无条件重试抓取：之前那次设置往往被窗口管理器
                // 忽略了（没有焦点就没有抓取的语义）。
                lock (stateGate)
                    cachedKeyboardFocus = true;

                ApplyMouseCapture(Attributes.RelativeMouse);
                FocusGained?.Invoke();
                return true;

            case SDL.EventType.WindowFocusLost:
                lock (stateGate)
                    cachedKeyboardFocus = false;

                SDL.SetWindowRelativeMouseMode(window, false);
                FocusLost?.Invoke();
                return true;

            case SDL.EventType.WindowMouseEnter:
                lock (stateGate)
                    cachedMouseFocus = true;

                ApplyMouseCapture(Attributes.RelativeMouse);
                return true;

            case SDL.EventType.WindowMouseLeave:
                lock (stateGate)
                    cachedMouseFocus = false;

                ApplyMouseCapture(false);
                return true;

            case SDL.EventType.WindowRestored:
                // 同理不 Raise：恢复时窗口本来就该回来，SDL 已经处理了映射，
                // 再请求 activate 只会多一次可能阻塞的往返。
                // 从最小化恢复会重置 grab / 光标状态。
                RefreshStateCache();
                ReapplyInputState();
                return true;

            case SDL.EventType.WindowCloseRequested:
                CloseRequested?.Invoke();

                // 同时进事件流：让「关闭」与输入保持相对时序
                //（例如按 ESC 的同一帧想关窗）。
                Enqueue(
                    new WindowCloseEvent(this, TimeSpan.FromMilliseconds(evt.Common.Timestamp))
                );
                return true;

            case SDL.EventType.WindowEnterFullscreen:
            case SDL.EventType.WindowLeaveFullscreen:
                // 全屏切换会重置 grab 与光标可见性（SDL 内部重配 surface）。
                RefreshStateCache();
                ReapplyInputState();
                return true;
        }

        return false;
    }

    /// <summary>
    /// 事件泵投递「无归属窗口的全局事件」。
    /// <para>
    /// 用 <see cref="UnknownEvent"/> 包一层并标 <c>isGlobal</c> —— 这类事件
    /// 本身没有来源窗口，是被路由到本窗口代管的。
    /// </para>
    /// </summary>
    internal void EnqueueGlobal(SDL.Event evt)
    {
        Enqueue(
            new UnknownEvent(
                this,
                TimeSpan.FromMilliseconds(evt.Common.Timestamp),
                Boxer.Box(evt),
                isGlobal: true
            )
        );
    }

    private void Enqueue(IWindowEvent item)
    {
        // 有界：满了丢最旧的。事件洪水的场景下，几秒前的鼠标移动毫无价值，
        // 而「丢弃」是 SDL 自己在内部队列满时也采用的做法。
        //
        // 这条同时是防泄漏的关键：PollEvent 可能长期优先从 eventsBuffer 里取，
        // 队列若没有上限，在「缓冲总有匹配项」时会无限增长。
        while (eventsQueue.Count >= EventCapacity && eventsQueue.TryDequeue(out _)) { }

        eventsQueue.Enqueue(item);
    }

    /// <summary>
    /// 取出原生事件（仅 <see cref="UnknownEvent"/> 有）。
    /// <para>
    /// 已映射成具体类型的事件不再保留原生事件 —— 它的字段可能已失效，
    /// 保留只会诱导调用方去读无效数据。
    /// </para>
    /// </summary>
    public SDL.Event ToSdlEvent(UnknownEvent evt) => (SDL.Event)evt.Native;

    /// <summary>
    /// 提升到前台并请求焦点。窗口管理器有权拒绝。
    /// <para>
    /// <b>这个调用可能阻塞</b>：X11 / XWayland 下 SDL 会同步等待窗口管理器
    /// 应答 activate 请求，而平铺型合成器（niri / sway）可能长期不应答 ——
    /// 在某些状态下甚至一直等下去。因此：
    /// </para>
    /// <list type="bullet">
    /// <item>不要放在每帧 / 事件分发路径上；</item>
    /// <item>已经在焦点上时直接返回（没必要往返一次）；</item>
    /// <item>需要「确保用户看到窗口」时优先用 <see cref="Visible"/>，它没有同步等待。</item>
    /// </list>
    /// </summary>
    public void Raise()
    {
        if (window == nint.Zero)
            return;

        // 已经是焦点：再请求一次只会多一次可能阻塞的往返。
        if (SDL.GetKeyboardFocus() == window)
            return;

        SDL.RaiseWindow(window);
        SDL.ShowWindow(window);
    }

    /// <summary>
    /// 从流设置窗口图标。
    /// <para>
    /// 流格式与 <c>RResourceSet</c> 同款（LTX v1）：<c>ushort</c> 小端元数据长度
    /// + <see cref="TextureResourceStreamInfo"/> + 紧凑像素数据。
    /// 解码在调用方完成，这里只把像素交给 SDL。
    /// </para>
    /// </summary>
    public void SetIcon(Stream iconStream, bool closeStream = false)
    {
        if (iconStream is null)
            return;

        try
        {
            if (window == nint.Zero)
                return;

            // LTX 流按「从头读」处理，与 RResourceSet.Load 保持一致。
            //
            // 调用方很可能把 MemoryStream 写到末尾就直接交出来
            //（SimpleGame.ConvertImageStream 就是这样），不归位会读到 0 字节，
            // 表现为「icon stream too short」。不可 seek 的流保持原样。
            if (iconStream.CanSeek)
                iconStream.Position = 0;

            if (!TryReadIconPixels(iconStream, out var meta, out var pixels, out var pitch))
                return;

            // 读流可以在任意线程完成；surface 创建与 SetWindowIcon 属于窗口状态，
            // 必须排到创建窗口的那条线程上。
            RunOnWindowThread(() =>
            {
                if (window == nint.Zero)
                    return;

                try
                {
                    // 先释放上一张，避免反复换图标时泄漏。
                    ReleaseIconSurface();

                    // SDL 会复制像素数据到自己的 surface，所以 pixels 在这里
                    // 用完即可释放 —— 不需要 pin 到 surface 生命周期结束。
                    var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                    try
                    {
                        iconSurface = SDL.CreateSurfaceFrom(
                            (int)meta.Width,
                            (int)meta.Height,
                            SDL3Converter.ConvertSurfacePixelFormat((PixelFormat)meta.Format),
                            handle.AddrOfPinnedObject(),
                            pitch
                        );
                    }
                    finally
                    {
                        handle.Free();
                    }

                    if (iconSurface == nint.Zero)
                    {
                        Log.Error($"SDL_CreateSurfaceFrom failed: {SDL.GetError()}");
                        return;
                    }

                    if (!SDL.SetWindowIcon(window, iconSurface))
                    {
                        // <b>不算错误</b>：Wayland 下设置窗口图标没有通用方式，
                        // SDL 走的是 <c>xdg-toplevel-icon-v1</c> 协议，而多数合成器
                        // （niri / sway / GNOME 等）还没实现它 —— 报错是
                        // "required xdg_toplevel_icon_v1 protocol not supported"。
                        //
                        // 这是环境限制而不是配置问题：窗口照常工作，只是任务栏
                        // 里用不到这个图标。Wayland 下的正确做法是在 .desktop
                        // 文件里写 Icon=，由合成器 / 任务栏自己去读。
                        Log.Warning(
                            $"Could not set window icon (unsupported on this platform?): {SDL.GetError()}"
                        );
                        ReleaseIconSurface();
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                    ReleaseIconSurface();
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            ReleaseIconSurface();
        }
        finally
        {
            if (closeStream)
            {
                try
                {
                    iconStream.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }
            }
        }
    }

    /// <summary>
    /// 从 LTX v1 流里读出像素。
    /// </summary>
    private static bool TryReadIconPixels(
        Stream stream,
        out TextureResourceStreamInfo meta,
        out byte[] pixels,
        out int pitch
    )
    {
        meta = default;
        pixels = null;
        pitch = 0;

        if (!stream.CanRead)
        {
            Log.Error("[SDL3Window] icon stream is not readable.");
            return false;
        }

        Span<byte> lenBytes = stackalloc byte[2];
        if (stream.Read(lenBytes) != 2)
        {
            Log.Error("[SDL3Window] icon stream too short (missing metadata length).");
            return false;
        }

        int metaLen = BinaryPrimitives.ReadUInt16LittleEndian(lenBytes);
        var metaBytes = new byte[metaLen];

        if (stream.Read(metaBytes, 0, metaLen) != metaLen)
        {
            Log.Error($"[SDL3Window] icon stream truncated (metadata {metaLen} bytes).");
            return false;
        }

        if (!MemoryMarshal.TryRead<TextureResourceStreamInfo>(metaBytes, out meta))
        {
            Log.Error($"[SDL3Window] icon metadata malformed ({metaLen} bytes).");
            return false;
        }

        if (meta.Width == 0 || meta.Height == 0)
        {
            Log.Error($"[SDL3Window] icon has zero size ({meta.Width}x{meta.Height}).");
            return false;
        }

        // 数组纹理不能当图标：SDL 的 surface 只有一层。
        if (meta.ArrayLayers > 1)
        {
            Log.Error($"[SDL3Window] icon must be a single layer, got {meta.ArrayLayers}.");
            return false;
        }

        var format = (PixelFormat)meta.Format;
        int bytesPerPixel;
        try
        {
            bytesPerPixel = format.GetBytesPerPixel();
        }
        catch (NotSupportedException ex)
        {
            Log.Error($"[SDL3Window] icon format {format} has no known byte size: {ex.Message}");
            return false;
        }

        long expected = (long)meta.Width * meta.Height * bytesPerPixel;
        var buffer = new byte[expected];

        int read = 0;
        while (read < expected)
        {
            int n = stream.Read(buffer, read, (int)(expected - read));
            if (n <= 0)
                break;
            read += n;
        }

        if (read != expected)
        {
            Log.Error($"[SDL3Window] icon pixel data short: {read}/{expected} bytes.");
            return false;
        }

        pixels = buffer;
        pitch = (int)meta.Width * bytesPerPixel;
        return true;
    }

    /// <summary>
    /// 立即抓取 / 释放鼠标。不改 <see cref="WindowAttributes.RelativeMouse"/> —
    /// 那是用户意图，这里只是临时状态（例如鼠标贴边时放开）。
    /// <para>
    /// <b>同时同步光标显隐</b>：旧实现的 <c>EnableMouseRelative</c> setter 里
    /// 除了设置相对模式还无条件调了 <c>SDL_HideCursor</c>，那才是光标真正被隐藏的
    /// 原因。只调 <c>SDL_SetWindowRelativeMouseMode</c> 在窗口尚未拿到焦点时
    /// 不保证隐藏光标。
    /// </para>
    /// </summary>
    public void ApplyMouseCapture(bool capture)
    {
        if (window == nint.Zero)
            return;

        RunOnWindowThread(() =>
        {
            SDL.SetWindowRelativeMouseMode(window, capture);
            ApplyCursorState(capture);
        });
    }

    /// <summary>
    /// 把系统光标移到窗口内的指定位置（窗口逻辑坐标）。
    /// <para>
    /// 走 <c>SDL_WarpMouseInWindow</c>：只在该窗口上生效，不会把光标挪到其他窗口；
    /// 相对模式下也会产生一次相对位移事件（SDL 的默认行为）。
    /// </para>
    /// </summary>
    public void SetCursorPosition(Vector2 position)
    {
        if (window == nint.Zero)
            return;

        RunOnWindowThread(() => SDL.WarpMouseInWindow(window, position.X, position.Y));
    }

    private void ReleaseIconSurface()    {
        if (iconSurface == nint.Zero)
            return;

        try
        {
            SDL.DestroySurface(iconSurface);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        iconSurface = nint.Zero;
    }


    // ------------------------------------------------------------------ 事件入口

    /// <summary>
    /// 按当前的「显示光标意图 + 相对鼠标状态」同步实际光标。
    /// <para>
    /// <b>不检查鼠标焦点</b>：<c>SDL_ShowCursor</c> / <c>SDL_HideCursor</c>
    /// 是<b>进程全局</b>状态，不是窗口级的。旧实现只在「鼠标在本窗口」时调它，
    /// 结果启动期（此刻通常还没拿到焦点）设置相对模式时光标根本没被隐藏，
    /// 表现为「鼠标被抓住但系统光标还在」。光标全局只有一个，就没有
    /// 「按窗口分别管理」这回事。
    /// </para>
    /// </summary>
    /// <param name="pendingRelativeMouse">
    /// 即将生效的相对鼠标状态。属性落地期间（Changing 内）必须显式传入 ——
    /// 那时 <see cref="WindowAttributes.RelativeMouse"/> 里还是旧值。
    /// 传 null 表示读当前值。
    /// </param>
    private void ApplyCursorState(bool? pendingRelativeMouse = null)
    {
        // 相对鼠标模式下光标必须保持隐藏 —— 否则抓取和显示会打架，
        // 表现为「鼠标被锁住但光标还在屏幕上乱飘」。
        var relative = pendingRelativeMouse ?? Attributes.RelativeMouse;

        if (Attributes.ShowCursor && !relative)
            SDL.ShowCursor();
        else
            SDL.HideCursor();
    }

    // ------------------------------------------------------------------ 属性落地

    /// <summary>
    /// 把属性表的值真正落到 SDL 上。
    /// <para>
    /// 失败就 <c>Cancel = true</c>：此时值<b>没有</b>写进表，读到的仍是旧值，
    /// 不会出现「表里说开了、实际没开」的假象。
    /// </para>
    /// </summary>
    private void OnAttributeChanging(WindowAttributeChangedEventArgs e)
    {
        switch (e.Attribute)
        {
            case WindowAttribute.ShowCursor:
            {
                // 相对模式下光标恒隐藏 —— 否则「抓取 + 显示」会打架，
                // 表现为光标锁不住、在屏幕上乱飘。
                // 光标是进程全局状态，但 SDL 的视频调用仍归窗口线程；
                // 真正执行时再读表，能拿到最新意图。
                RunOnWindowThread(() => ApplyCursorState());
                break;
            }

            case WindowAttribute.RelativeMouse:
            {
                bool relative = (bool)e.NewValue;

                // 传「即将生效」的值：Changing 在写表之前触发，
                // 直接读 Attributes.RelativeMouse 拿到的还是旧值。
                RunOnWindowThread(() =>
                {
                    SDL.SetWindowRelativeMouseMode(window, relative);
                    ApplyCursorState(relative);
                });
                break;
            }

            case WindowAttribute.MouseSpeedScale:
            {
                // SDL 只提供 hint 级别的灵敏度（全局、按相对模式生效）。
                string speed = ((float)e.NewValue).ToString(
                    System.Globalization.CultureInfo.InvariantCulture
                );
                RunOnWindowThread(() =>
                    SDL.SetHint(SDL.Hints.MouseRelativeSpeedScale, speed)
                );
                break;
            }

            case WindowAttribute.TextInput:
                // 文本输入（Windows 上是 IMM 上下文）绑定创建窗口的那条线程。
                // UI 的 TextInput 开关是从渲染线程设置的；直接在那里调
                // SDL_StartTextInput，主线程/窗口线程收不到 WM_CHAR，
                // 表现就是「窗口能点、键盘没反应、英文也打不进去」。
                // 所以这里只登记，等窗口线程下一次 PumpEvents 时再应用。
                ApplyTextInputOnWindowThread((bool)e.NewValue);
                break;


            case WindowAttribute.AlwaysOnTop:
            case WindowAttribute.Opacity:
                // 第一版明确拒绝，而不是假装成功。
                Log.Debug(
                    $"[SDL3Window] attribute {e.Attribute} is not implemented yet; change rejected."
                );
                e.Cancel = true;
                break;
        }
    }

    // ------------------------------------------------------------------ 释放

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        Attributes.Changing -= OnAttributeChanging;

        Sdl3EventPump.Unregister(Id);

        ReleaseIconSurface();

        // 光标是进程全局状态：相对模式下被我们隐藏了，
        // 退出时必须还原，否则整个桌面会没有鼠标指针。
        SDL.ShowCursor();

        if (ownsWindow && window != nint.Zero)
        {
            // SDL 要求销毁窗口在主线程。App 的循环在主线程跑，
            // 从主线程 Dispose 即为正确用法。
            SDL.DestroyWindow(window);
        }

        window = nint.Zero;
    }
}
