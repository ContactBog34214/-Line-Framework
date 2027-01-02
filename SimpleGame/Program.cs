using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Audio;
using Line.Framework.Audio.Plugins;
using Line.Framework.Default.App.Modules.Audio;
using Line.Framework.Default.App.Modules.Video;
using Line.Framework.Default.Audio;
using Line.Framework.Resource.Video;
using Line.Framework.Video;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.Types;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Default.UIWidgets.Virtual;
using Line.Framework.Graphics;
using Line.Framework.Graphics.Filters;
using Line.Framework.IO;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;
using SDL3;
using SkiaSharp;
using StbImageSharp;
using Stopwatch = Line.Framework.Types.Stopwatch;

namespace SimpleGame;

/// <summary>
/// 默认示例（<c>SimpleGame.Desktop</c> 不带参数）。
/// <para>
/// 已整体迁移到 UIContainer 体系：没有 <c>UIScreen</c>、没有 <c>Parent</c>、
/// 没有 <c>Index</c>、没有 <c>Anchor</c> 定位 —— 层次靠容器嵌套，
/// 顺序靠 <c>Children</c> 列表，居中靠 <c>Position(百分比) + Origin</c>。
/// </para>
/// </summary>
public static class SimpleGameMain
{
    /// <summary>
    /// 排障用例：一个「每次执行都很慢」的线程（<c>Do</c> 里睡 16ms）。
    /// <para>
    /// 用来验证两件事：多线程模式下它只拖自己，不堵应用循环；
    /// 单线程模式下它会直接压住整条应用循环 —— 因为那时它就是在应用循环里跑的。
    /// </para>
    /// <para>
    /// 注意 <c>Do</c> 里<b>只有</b>「一次执行」的代码：周期由 <see cref="AppThread.Interval"/>
    /// 和调度方管，这里不该写循环、也不该自己算时间。
    /// </para>
    /// <para>
    /// 修饰符必须是 <c>private</c>/<c>internal</c>：外层类是 static，
    /// 而 static 类等价于 sealed，里面不允许声明 <c>protected</c> 成员（CS0628）。
    /// </para>
    /// </summary>
    private sealed class SleepThread : AppThread
    {
        /// <summary>示例线程，不追节拍。</summary>
        public override bool CompensateExtraTime => false;

        protected override Task Do(CancellationToken token)
        {
            Thread.Sleep(16);
            return Task.CompletedTask;
        }

        protected override void OnDispose() { }

        protected override void OnStart() { }
    }

    static Application app;
    static SDL3WindowModule windowModule;
    static GPUModule gpuModule;
    static InputModule inputModule;
    static UIModule ui;
    static UIRendererModule rendererModule;
    static ResourceModule resourceModule;
    static AudioModule audioModule;
    static VideoModule videoModule;
    static string videoPathArg;
    static GameUpdateThread updateThread;

    static readonly Stopwatch sw = new();
    static readonly float SpinnerBoxSpeed = 3.5f;
    static readonly float SpinnerBoxSize = 400;

    /// <summary>
    /// 自托管逻辑更新的频率（Hz）。<b>框架不再提供这个旋钮</b> ——
    /// 它只是本示例自己起的那条线程的目标速率。
    /// </summary>
    static readonly float UpdatePerSecond = 1000f;
    static readonly float FramePerSecond = 960f;

    static readonly List<string> Fonts = [];

    /// <summary>是否用 <c>ShaderContainer</c> 包住旋转组合（<c>--shaderContainer</c>）。</summary>
    static bool useShaderContainer;

    /// <summary>ShaderContainer 材质交换链槽位数（<c>--shaderBuffers=N</c>，默认 2）。</summary>
    static int shaderBufferCount = 2;

    /// <summary>ShaderContainer 即时模式（<c>--shaderImmediate</c>）。</summary>
    static bool shaderImmediate;

    /// <summary>把 ShaderContainer 放进带 UIClipItem 的容器（<c>--shaderClip</c>）。</summary>
    static bool shaderClip;

    /// <summary>是否叠一个 UIWindow 套娃演示（<c>--uiWindow</c>）。</summary>
    static bool useUIWindow;

    /// <summary>演示 UIWindow 的垂直同步节流（<c>--vsync</c>）。</summary>
    static bool useVSync;

    /// <summary>套娃演示创建的窗口与它内部的色块（供 RunNested 驱动）。</summary>
    static UIWindow nestedWindowInfo;
    static UIWidget nestedBlockInfo;

    /// <summary>测试/录屏用：关闭相对鼠标，让系统指针位置直接等于 UI 指针（<c>--noRelativeMouse</c>）。</summary>
    static bool noRelativeMouse;

    /// <summary>测试用：向 SDL 事件队列注入合成鼠标/触摸事件（<c>--syntheticInput</c>）。</summary>
    static bool syntheticInputTest;

    static UIInput mainInputInfo;
    static UIInput nestedInputInfo;

    /// <summary>ShaderContainer 演示：顶点着色器原样透传，额外把屏幕坐标传给片元。</summary>
    private const string ShaderContainerVertexCode =
        @"
#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 2) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec2 fsin_UV;
layout(location = 2) out vec2 fsin_Screen;

void main()
{
    gl_Position = vec4(Position, 0, 1);
    fsin_Color = Color;
    fsin_UV = UV;
    fsin_Screen = Position * 0.5 + 0.5;
}";

    /// <summary>ShaderContainer 演示：扫描线 + 暖色偏移，用来确认材质确实走了自定义片元。</summary>
    private const string ShaderContainerFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;
layout(location = 2) in vec2 fsin_Screen;

layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

// 材质参数 UBO：set 1 对应管线的第二个资源布局。
// std140 对齐：vec4(16) + float(4) + 12 字节补齐 = 32。
layout(set = 1, binding = 0, std140) uniform Material
{
    vec4 Tint;
    float Time;
} material;

void main()
{
    vec4 c = texture(_texture, fsin_UV) * fsin_Color;

    // 斜向扫描线：0.75..1.0 的亮度调制，相位由 UBO 的 Time 推动，
    // 用来确认参数确实在每帧送进离屏 pass。
    float band = 0.75 + 0.25 * sin((fsin_Screen.y + fsin_Screen.x * 0.5) * 90.0 + material.Time * 6.0);
    c.rgb *= band;

    // 暖色偏移也来自 UBO
    c.rgb *= material.Tint.rgb;

    fsout_Color = c;
}";

    /// <summary>
    /// ShaderContainer 模糊演示：3×3 高斯近似，半径随材质参数缓慢呼吸，
    /// 用来观察“随容器旋转的自身裁剪框”。
    /// </summary>
    private const string ShaderContainerBlurFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;
layout(location = 2) in vec2 fsin_Screen;

layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

layout(set = 1, binding = 0, std140) uniform Material
{
    vec4 Tint;
    float Time;
} material;

void main()
{
    vec2 texel = 1.0 / vec2(textureSize(_texture, 0));
    float radius = 2.0 + (0.5 + 0.5 * sin(material.Time * 2.0));

    // 3×3 高斯近似：中心 0.25，十字 0.125，对角 0.0625（和为 1）。
    vec4 sum = texture(_texture, fsin_UV) * 0.25;
    sum += texture(_texture, fsin_UV + vec2( texel.x, 0.0) * radius) * 0.125;
    sum += texture(_texture, fsin_UV - vec2( texel.x, 0.0) * radius) * 0.125;
    sum += texture(_texture, fsin_UV + vec2(0.0,  texel.y) * radius) * 0.125;
    sum += texture(_texture, fsin_UV - vec2(0.0,  texel.y) * radius) * 0.125;
    sum += texture(_texture, fsin_UV + vec2( texel.x,  texel.y) * radius) * 0.0625;
    sum += texture(_texture, fsin_UV + vec2(-texel.x,  texel.y) * radius) * 0.0625;
    sum += texture(_texture, fsin_UV + vec2( texel.x, -texel.y) * radius) * 0.0625;
    sum += texture(_texture, fsin_UV + vec2(-texel.x, -texel.y) * radius) * 0.0625;

    fsout_Color = vec4(sum.rgb * material.Tint.rgb, sum.a) * fsin_Color;
}";

    public static async Task Main(string[] args)
    {
        sw.Start();
        Log.SetMinLevel(LogLevel.Debug);
        Log.EnableConsole(true);
        Log.SetLogFile(null);
        Log.Info("Welcome to -Line-Framework");

        // 启动期性能测试（--perfTest[=秒数]）：预热 + 采样 + 输出报告后自动关窗。
        PerfTest.Configure(args);

        var assembly = Assembly.GetExecutingAssembly();

        app = new(autoRun: true) { Name = "SimpleGame", AppModules = [] };
        app.ThreadWaitMode = args.Contains("--powerSaving")
            ? ThreadWaitMode.PowerSaving
            : ThreadWaitMode.Immediate;

        // 排障开关：--singleThread 让<b>所有能串的活</b>都回到应用循环线程上跑。
        //
        // 生效范围：更新线程、渲染线程、事件泵（非 Wayland 时）—— 一切
        // 不要求应用线程的线程。渲染之所以也能串，是因为 GPU 设备会在
        // 应用循环线程上创建（见 RenderWorkerThread.Start），
        // 「GPU 调用必须同线程」依然成立。
        // 唯一的例外是 Wayland 下的事件泵：wl_display 与创建窗口的线程绑定，
        // 跨线程 dispatch 会卡死，所以它永远留在应用循环上。
        if (args.Contains("--singleThread"))
            app.MultiThread = false;

        useShaderContainer = args.Contains("--shaderContainer");
        useUIWindow = args.Contains("--uiWindow");
        useVSync = args.Contains("--vsync");
        noRelativeMouse = args.Contains("--noRelativeMouse");
        syntheticInputTest = args.Contains("--syntheticInput");
        shaderImmediate = args.Contains("--shaderImmediate");
        shaderClip = args.Contains("--shaderClip");

        string? buffersArg = args.FirstOrDefault(a => a.StartsWith("--shaderBuffers="));
        if (
            buffersArg != null
            && int.TryParse(buffersArg[(buffersArg.IndexOf('=') + 1)..], out int parsedBuffers)
        )
            shaderBufferCount = Math.Max(1, parsedBuffers);

        // 慢 tick 用例：多线程模式下它只拖自己；单线程模式下会压住应用循环。
        SleepThread wt = new() { Interval = TimeSpan.FromMilliseconds(1), Priority = 1 };
        //app.RegisterThreads([wt]);

        // ---- 1. 窗口 ----
        windowModule = new SDL3WindowModule(
            new WindowCreateInfo
            {
                Title = "-Line-Framework example",
                Width = 1280,
                Height = 720,
                Flags = WindowFlags.Resizable | WindowFlags.MouseFocus | WindowFlags.InputFocus,
            }
        )
        {
            MultiThreadPumpEvents =
                args.Contains("--multiThreadPump") ? true
                : args.Contains("--singleThreadPump") ? false
                : null,
            EventPumpInterval = TimeSpan.FromMilliseconds(0.8),
        };

        // ---- 2. 图形设备 + 主交换链 ----
        //
        // --virtualGpu：在真实 Veldrid 设备外再套一层 VirtualGPUDevice，
        // 用来验证「设备共享 + 资源归虚拟层所有 + 父设备释放时自动回收」。
        // --sdl3gpu：改用 SDL3 自带的 GPU 后端，验证同一份 UI / 着色器
        // 在两条后端上都成立（两者对 descriptor set 的编号方式不同）。
        // --vgpu：用 VGraphicsDevice 包住后端设备，默认 SDL3 启动；
        // 界面右上角有两个按钮（SDL3 / Veldrid），点了切换后端（运行中迁移资源）。
        gpuModule = args.Contains("--vgpu")
            ? new VGraphicsGPUModule { Backend = GraphicBackend.Vulkan }
            : args.Contains("--sdl3gpu")
                ? args.Contains("--virtualGpu")
                    ? new VirtualSDL3GPUModule { Backend = GraphicBackend.Vulkan }
                    : new SDL3GPUModule { Backend = GraphicBackend.Vulkan }
                : args.Contains("--virtualGpu")
                    ? new VirtualVeldridGPUModule { Backend = GraphicBackend.Vulkan }
                    : new VeldridGPUModule { Backend = GraphicBackend.Vulkan };

        // ---- 3. 输入：InputManager + 事件泵线程（消费 window 模块的事件） ----
        // 新输入层默认不挂任何处理器；示例选择自动挂上默认的三件套。
        // 需要自定义/裁剪能力时改成 false，并在 Init 之后自行 RegisterHandler。
        inputModule = new InputModule { AutoMountDefaultHandlers = true };

        // ---- 4. UI 宿主：缩放 / 根容器 ----
        // 它依赖 InputModule（输入管理器在那里），所以必须排在它后面。
        ui = new UIModule();

        // ---- 5. 合成 + 绘制 ----
        rendererModule = new UIRendererModule
        {
            FramePerSecond = FramePerSecond,
            EnableDiagnostics = args.Contains("--uiDiagnostics"),
        };

        // ---- 6. 资产 ----
        resourceModule = new ResourceModule();

        // ---- 7. 音频 ----
        // --audio-alsa：强制 miniaudio 走 ALSA 后端（默认 PulseAudio -> ALSA -> JACK）
        audioModule = new AudioModule
        {
            CreateSystem = args.Contains("--audio-alsa")
                ? () => new MiniaudioAudioSystem([MiniaudioBackend.Alsa])
                : null,
        };

        app.AddModule(windowModule);
        app.AddModule(gpuModule);
        app.AddModule(inputModule);
        app.AddModule(ui);
        app.AddModule(rendererModule);
        app.AddModule(resourceModule);
        app.AddModule(audioModule);
        // --no-video：跳过视频模块（不需要 ffmpeg 的环境）
        if (!args.Contains("--no-video"))
        {
            videoModule = new VideoModule();
            app.AddModule(videoModule);
            videoPathArg = args.FirstOrDefault(a => a.StartsWith("--video="))?["--video=".Length..];
        }

        app.Invoke(
            () =>
            {
                windowModule.Window.SetIcon(
                    ConvertImageStream(
                        assembly.GetManifestResourceStream("SimpleGame.assets.-L-F.png")
                    )
                );

                if (args.Contains("--OutputEvent"))
                    windowModule.EnableEventOutput = true;
            },
            "set window icon"
        );

        var res = resourceModule.Resource;
        app.Invoke(() => AutoLoadAssets(res, assembly), "load assets");

        Log.Debug("Loaded Font / Image / Audio");

        // ⚠️ UI 树的所有权属于**渲染线程**：Compose（布局 + 取顶点）跑在那里，
        // 应用线程上改 _children 会让渲染线程的 foreach 直接炸
        // 「Collection was modified; enumeration operation may not execute」。
        //
        // 所以既不 app.Invoke 也不裸调，而是投递到渲染线程上建整棵树。
        // 顺带的好处：UIText / UIImage 里的字形纹理上传与资源句柄读取也在设备线程上，
        // 符合 SDL3「GPU 调用必须与设备同线程」的硬要求。
        gpuModule.OnGpuThread(() => BuildUI(), "build UI");

        // 套娃应用的独立生命周期：RunNested 创建子 EntryHandle，
        // 窗口 Dispose 时取消。必须在 Entry 上下文里调用 —— 这里是外层应用
        // 的主任务；BuildUI 跑在渲染线程上，那里没有 Current。
        if (useUIWindow && nestedWindowInfo != null)
        {
            _ = nestedWindowInfo.RunNested(
                async (handle, _) =>
                {
                    Entry.AddFunc(
                        _ =>
                        {
                            if (nestedBlockInfo != null)
                                nestedBlockInfo.Rotation.SetValue(
                                    (float)sw.ElapsedSeconds * 60f % 360f
                                );
                        },
                        30
                    );

                    await Task.Delay(Timeout.Infinite, handle.Token);
                }
            );
            Log.Info("[SimpleGame] Nested EntryHandle started for NestedDemo.");
        }

        if (syntheticInputTest)
            _ = RunSyntheticInputTest(
                windowModule,
                ui,
                nestedWindowInfo,
                mainInputInfo,
                nestedInputInfo
            );

        // 焦点变化时切 vsync（延迟合并，避免 alt-tab 抖动连着重建交换链）。
        windowModule.Window.FocusGained += () => gpuModule.RequestVSync(false, 200);
        windowModule.Window.FocusLost += () => gpuModule.RequestVSync(true, 500);

        inputModule.Legacy.KeyDown += keyCode =>
        {
            // 有输入框聚焦时，按键属于文本输入，不触发应用热键。
            if (UIInput.FocusedInput != null)
                return;

            switch (keyCode)
            {
                // 线程模式热切换：MultiThread 由 OnProcess 每轮实时判断，
                // 所以切完下一轮就能看到效果（日志前缀会整体变化）。
                //
                // 切到单线程后，每条「有自己线程」的线程都由应用循环点名：
                // 跑完一轮才轮到下一条，顺序确实是串行的。
                case KeyCode.T:
                    app.MultiThread = !app.MultiThread;
                    break;
            }
        };

        bool quit = false;
        windowModule.Window.CloseRequested += () => quit = true;

        // 测试钩子：--vgpuSwitchAfter=<毫秒> 到点自动切一次后端（SDL3 → Veldrid）；
        // --vgpuToggleMs=<毫秒> 每隔这么久来回切一次（自动化测试用）。
        // 退出时用 hookStop 取消：否则定时器可能在 app.Dispose() 之后还发切换请求
        //（对着已销毁的设备建设备 / 交换链 → 原生层崩）。
        var hookStop = new CancellationTokenSource();

        if (gpuModule is VGraphicsGPUModule vgpuAuto)
        {
            var switchArg = args.FirstOrDefault(a => a.StartsWith("--vgpuSwitchAfter="));
            if (
                switchArg != null
                && int.TryParse(switchArg["--vgpuSwitchAfter=".Length..], out int switchMs)
            )
            {
                Log.Info($"[VGpu test] auto-switch to Veldrid in {switchMs}ms (test hook).");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(switchMs, hookStop.Token);
                        vgpuAuto.RequestSwitchTo(false);
                    }
                    catch (OperationCanceledException) { }
                });
            }

            var toggleArg = args.FirstOrDefault(a => a.StartsWith("--vgpuToggleMs="));
            if (
                toggleArg != null
                && int.TryParse(toggleArg["--vgpuToggleMs=".Length..], out int toggleMs)
                && toggleMs > 0
            )
            {
                Log.Info($"[VGpu test] auto-toggling backend every {toggleMs}ms (test hook).");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (!hookStop.IsCancellationRequested)
                        {
                            await Task.Delay(toggleMs, hookStop.Token);
                            vgpuAuto.RequestToggle();
                        }
                    }
                    catch (OperationCanceledException) { }
                });
            }
        }

        // 测试钩子：--exitAfter=<毫秒> 到点自动关窗，
        // 让进程走完整的 app.Dispose() 路径（而不是被信号直接杀掉），
        // 这样才能观察虚拟设备的资源回收。
        if (TryParseExitAfter(args, out int exitAfterMs))
        {
            Log.Info($"[SimpleGame] auto-close in {exitAfterMs}ms (test hook).");
            _ = Task.Run(async () =>
            {
                await Task.Delay(exitAfterMs);
                windowModule.Window?.RequestClose();
            });
        }

        // 启动期性能测试：挂上采样钩子（未启用时 Attach 内部直接返回）。
        PerfTest.Attach(
            rendererModule?.RenderThread,
            updateThread,
            ui,
            FramePerSecond,
            () => windowModule.Window?.RequestClose()
        );

        while (!quit && (windowModule.Window?.Exists ?? false))
            await Task.Delay(10);

        // 停掉测试钩子的定时器，再开始拆除（避免拆除期间又发切换请求）。
        hookStop.Cancel();
        hookStop.Dispose();

        app.Dispose();
    }

    /// <summary>
    /// 解析视频面板里的「跳转时间」输入。
    /// <para>支持：<c>12</c> / <c>12.5</c>（秒）、<c>1:30</c>（分:秒）、<c>1:02:03</c>（时:分:秒）。</para>
    /// </summary>
    private static bool TryParseVideoTime(string text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = text.Trim().Replace('：', ':'); // 顺手容忍全角冒号
        if (s.IndexOf(':') < 0)
        {
            if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double seconds) || seconds < 0)
                return false;
            time = TimeSpan.FromSeconds(seconds);
            return true;
        }

        var parts = s.Split(':');
        if (parts.Length is < 2 or > 3)
            return false;
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) || v < 0)
                return false;
            total = total * 60 + v;
        }
        time = TimeSpan.FromSeconds(total);
        return true;
    }

    /// <summary>解析测试钩子 <c>--exitAfter=&lt;毫秒&gt;</c>。</summary>
    private static bool TryParseExitAfter(string[] args, out int milliseconds)
    {
        const string prefix = "--exitAfter=";
        milliseconds = 0;

        foreach (var arg in args)
        {
            if (!arg.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            return int.TryParse(arg[prefix.Length..], out milliseconds) && milliseconds > 0;
        }

        return false;
    }

    /// <summary>构建 UI 场景。整体跑在应用线程上（构造控件可能触发字形纹理上传）。</summary>
    /// <summary>
    /// 测试钩子（<c>--syntheticInput</c>）：向 SDL 队列注入合成的鼠标 / 触摸事件。
    /// <para>
    /// 走的是与真实设备完全相同的事件泵 → InputManager → UIWindow 转发路径，
    /// 但不动系统指针，因此可以在共享桌面上稳定重复，也不会干扰其他窗口。
    /// 需要配合 <c>--noRelativeMouse</c>：相对模式的光标位置由增量累加维护，
    /// 绝对坐标的合成事件对不上。
    /// </para>
    /// </summary>
    static async Task RunSyntheticInputTest(
        WindowModule windowModule,
        UIModule ui,
        UIWindow nestedWindow,
        UIInput mainInput,
        UIInput nestedInput
    )
    {
        await Task.Delay(1500);

        var window = windowModule.Window;
        if (window == null || !window.Exists)
            return;

        uint id = window.Id;
        float uiScale = MathF.Max(ui.Scale, 1e-4f);
        Vector2 windowSize = window.Size;

        Vector2 basis = windowSize * uiScale;

        void Touch(SDL.EventType type, Vector2 uiPoint, Vector2 uiDelta = default) =>
            PushFinger(id, type, uiPoint / basis, uiDelta / basis);

        if (mainInput != null && windowSize.X > 1f)
        {
            // 让内容真正溢出（横竖都要），才能验证“拖动视图”和行剔除边界。
            // 只影响测试模式的内容。
            mainInput.Text =
                mainInput.Text
                + "\n"
                + string.Join('\n', Enumerable.Repeat("拖动视图的长文本内容。", 8));

            // A0. 未聚焦时拖动 → 平移视图，且不应该抢走焦点。
            Vector2 freePanStart = WidgetLocalToUi(mainInput, new Vector2(520, 28));
            Vector2 freePanEnd = WidgetLocalToUi(mainInput, new Vector2(300, 28));

            Touch(SDL.EventType.FingerDown, freePanStart);
            await Task.Delay(60);

            Vector2 last = freePanStart;
            for (int i = 1; i <= 5; i++)
            {
                Vector2 point = Vector2.Lerp(freePanStart, freePanEnd, i / 5f);
                Touch(SDL.EventType.FingerMotion, point, point - last);
                last = point;
                await Task.Delay(30);
            }

            Touch(SDL.EventType.FingerUp, freePanEnd);
            await Task.Delay(500);

            Log.Info(
                $"[SyntheticInput] free drag: focused={UIInput.FocusedInput == mainInput}, "
                    + $"offset={mainInput.Offset}"
            );

            // 复位滚动，后续固定坐标的选区验证才有一致含义。
            mainInput.Offset = Vector2.Zero;

            // A. 未聚焦时触摸轻点 → 聚焦并落光标（不拖动）。
            Vector2 tap = WidgetLocalToUi(mainInput, new Vector2(60, 28));
            Touch(SDL.EventType.FingerDown, tap);
            await Task.Delay(80);
            Touch(SDL.EventType.FingerUp, tap);
            await Task.Delay(500);

            Log.Info(
                $"[SyntheticInput] tap: focused={UIInput.FocusedInput == mainInput}, "
                    + $"caret={mainInput.InputPosition}, offset={mainInput.Offset}"
            );

            // B. 已聚焦、鼠标拖动 → 直接拖选。
            Vector2 mouseStart = WidgetLocalToUi(mainInput, new Vector2(40, 28));
            Vector2 mouseEnd = WidgetLocalToUi(mainInput, new Vector2(420, 28));

            PushMouseMotion(id, mouseStart / uiScale, Vector2.Zero);
            await Task.Delay(80);
            PushMouseButton(id, mouseStart / uiScale, true);
            await Task.Delay(60);

            last = mouseStart;
            for (int i = 1; i <= 6; i++)
            {
                Vector2 point = Vector2.Lerp(mouseStart, mouseEnd, i / 6f);
                PushMouseMotion(id, point / uiScale, (point - last) / uiScale);
                last = point;
                await Task.Delay(30);
            }

            PushMouseButton(id, mouseEnd / uiScale, false);
            await Task.Delay(400);

            Log.Info($"[SyntheticInput] mouse select: {mainInput.InputPosition}");

            // D. 触摸长按后拖动 → 拖选（长按判定要等到下一次移动才生效）。
            Vector2 pressStart = WidgetLocalToUi(mainInput, new Vector2(80, 28));
            Vector2 pressEnd = WidgetLocalToUi(mainInput, new Vector2(320, 28));

            Touch(SDL.EventType.FingerDown, pressStart);
            await Task.Delay(650);

            last = pressStart;
            for (int i = 1; i <= 6; i++)
            {
                Vector2 point = Vector2.Lerp(pressStart, pressEnd, i / 6f);
                Touch(SDL.EventType.FingerMotion, point, point - last);
                last = point;
                await Task.Delay(30);
            }

            Touch(SDL.EventType.FingerUp, pressEnd);
            await Task.Delay(400);

            Log.Info($"[SyntheticInput] long-press select: {mainInput.InputPosition}");

            // D. 半行边界：只滚出第一行的一部分时，第一行不应被整行剔除。
            mainInput.Offset = new Vector2(0f, 45f);
            await Task.Delay(1200);
            Log.Info($"[SyntheticInput] half-line offset={mainInput.Offset}");

            // W. 滚轮惯性：一次滚轮后位移应随时间平滑增加并收敛。
            Vector2 wheelPoint = WidgetLocalToUi(mainInput, new Vector2(300, 60));
            PushMouseMotion(id, wheelPoint / uiScale, Vector2.Zero);
            await Task.Delay(100);

            double y0 = mainInput.Offset.Y;
            PushWheel(id, new Vector2(0f, -2f), wheelPoint / uiScale);

            await Task.Delay(80);
            double y1 = mainInput.Offset.Y;
            await Task.Delay(300);
            double y2 = mainInput.Offset.Y;
            await Task.Delay(800);
            double y3 = mainInput.Offset.Y;

            Log.Info(
                $"[SyntheticInput] wheel inertia: start={y0:0.0}, "
                    + $"+80ms={y1:0.0}, +380ms={y2:0.0}, +1180ms={y3:0.0}"
            );

            // C. 已聚焦、快速触摸拖动 → 拖动视图，不产生选区。
            Vector2 panStart = WidgetLocalToUi(mainInput, new Vector2(520, 28));
            Vector2 panEnd = WidgetLocalToUi(mainInput, new Vector2(180, 28));

            Touch(SDL.EventType.FingerDown, panStart);
            await Task.Delay(60);

            last = panStart;
            for (int i = 1; i <= 6; i++)
            {
                Vector2 point = Vector2.Lerp(panStart, panEnd, i / 6f);
                Touch(SDL.EventType.FingerMotion, point, point - last);
                last = point;
                await Task.Delay(30);
            }

            Touch(SDL.EventType.FingerUp, panEnd);
            await Task.Delay(700);

            Log.Info(
                $"[SyntheticInput] pan: scrollX={mainInput.CanScroll(true)}, "
                    + $"scrollY={mainInput.CanScroll(false)}, offset={mainInput.Offset}, "
                    + $"selection={mainInput.InputPosition}"
            );
        }

        // E. 嵌套窗口内鼠标拖拽（验证转发与坐标换算）。
        if (nestedWindow != null && nestedInput != null)
        {
            Vector2 start = NestedToUi(nestedWindow, new Vector2(20, 178));
            Vector2 end = NestedToUi(nestedWindow, new Vector2(210, 178));

            // 先单击聚焦嵌套输入框：未聚焦时的拖动按新语义是拖视图，不会选字。
            PushMouseMotion(id, start / uiScale, Vector2.Zero);
            await Task.Delay(100);
            PushMouseButton(id, start / uiScale, true);
            await Task.Delay(60);
            PushMouseButton(id, start / uiScale, false);
            await Task.Delay(500);

            PushMouseButton(id, start / uiScale, true);
            await Task.Delay(120);

            Vector2 last = start;
            for (int i = 1; i <= 8; i++)
            {
                Vector2 point = Vector2.Lerp(start, end, i / 8f);
                PushMouseMotion(id, point / uiScale, (point - last) / uiScale);
                last = point;
                await Task.Delay(40);
            }

            PushMouseButton(id, end / uiScale, false);
            await Task.Delay(300);

            Log.Info(
                $"[SyntheticInput] nested select: focus={nestedWindow.IsFocus}, "
                    + $"pos={nestedInput.InputPosition}"
            );

            // F. 嵌套窗口的触摸路径：轻点聚焦后触摸拖动选区。
            Vector2 touchFocus = NestedToUi(nestedWindow, new Vector2(30, 178));
            Vector2 touchEnd = NestedToUi(nestedWindow, new Vector2(200, 178));

            Touch(SDL.EventType.FingerDown, touchFocus);
            await Task.Delay(60);
            Touch(SDL.EventType.FingerUp, touchFocus);
            await Task.Delay(500);

            // 快速触摸拖动：不应产生拖选（嵌套窗口同样保留触摸语义）。
            Touch(SDL.EventType.FingerDown, touchFocus);
            await Task.Delay(60);

            last = touchFocus;
            for (int i = 1; i <= 6; i++)
            {
                Vector2 point = Vector2.Lerp(touchFocus, touchEnd, i / 6f);
                Touch(SDL.EventType.FingerMotion, point, point - last);
                last = point;
                await Task.Delay(30);
            }

            Touch(SDL.EventType.FingerUp, touchEnd);
            await Task.Delay(400);

            Log.Info($"[SyntheticInput] nested touch quick: {nestedInput.InputPosition}");

            // 触摸拖选需要先长按。
            Touch(SDL.EventType.FingerDown, touchFocus);
            await Task.Delay(650);

            last = touchFocus;
            for (int i = 1; i <= 6; i++)
            {
                Vector2 point = Vector2.Lerp(touchFocus, touchEnd, i / 6f);
                Touch(SDL.EventType.FingerMotion, point, point - last);
                last = point;
                await Task.Delay(30);
            }

            Touch(SDL.EventType.FingerUp, touchEnd);
            await Task.Delay(400);

            Log.Info(
                $"[SyntheticInput] nested touch: focus={nestedWindow.IsFocus}, "
                    + $"pos={nestedInput.InputPosition}"
            );
        }

        // Z. 平滑缩放：在背景上滚一格，root.Scale 应平滑趋近目标而不是瞬间跳变。
        {
            Vector2 bgPoint = new(200f, 200f);
            PushMouseMotion(id, bgPoint / uiScale, Vector2.Zero);
            await Task.Delay(120);

            double s0 = ui.Root.Scale.Value;
            PushWheel(id, new Vector2(0f, 1f), bgPoint / uiScale);

            await Task.Delay(60);
            double s1 = ui.Root.Scale.Value;
            await Task.Delay(300);
            double s2 = ui.Root.Scale.Value;
            await Task.Delay(900);
            double s3 = ui.Root.Scale.Value;

            Log.Info(
                $"[SyntheticInput] smooth zoom: start={s0:0.000}, "
                    + $"+60ms={s1:0.000}, +360ms={s2:0.000}, +1260ms={s3:0.000}"
            );
        }
    }

    /// <summary>控件局部坐标（布局空间）→ 父 UI 屏幕坐标。</summary>
    static Vector2 WidgetLocalToUi(UIWidget widget, Vector2 local)
    {
        var view = widget.ParentContainer?.FindView(widget);
        if (view == null)
            return local;

        Vector2 layout = view.LayoutSize;
        float sx = view.Rect.Size.X / MathF.Max(layout.X, 1e-4f);
        float sy = view.Rect.Size.Y / MathF.Max(layout.Y, 1e-4f);
        return view.Rect.Position + new Vector2(local.X * sx, local.Y * sy);
    }

    /// <summary>嵌套窗口逻辑坐标 → 父 UI 屏幕坐标。</summary>
    static Vector2 NestedToUi(UIWindow window, Vector2 local) => WidgetLocalToUi(window, local);

    /// <summary>注入鼠标移动（坐标已经是 SDL 窗口逻辑坐标）。</summary>
    static void PushMouseMotion(uint windowId, Vector2 position, Vector2 delta)
    {
        var evt = default(SDL.Event);
        evt.Motion = new SDL.MouseMotionEvent
        {
            Type = SDL.EventType.MouseMotion,
            Timestamp = (ulong)Environment.TickCount64,
            WindowID = windowId,
            Which = 1,
            X = position.X,
            Y = position.Y,
            XRel = delta.X,
            YRel = delta.Y,
        };
        evt.Type = (uint)SDL.EventType.MouseMotion;

        if (!SDL.PushEvent(ref evt))
            Log.Warning($"[SyntheticInput] PushEvent(motion) failed: {SDL.GetError()}");
    }

    /// <summary>注入鼠标按键。</summary>
    static void PushMouseButton(uint windowId, Vector2 position, bool down)
    {
        var evt = default(SDL.Event);
        evt.Button = new SDL.MouseButtonEvent
        {
            Type = down ? SDL.EventType.MouseButtonDown : SDL.EventType.MouseButtonUp,
            Timestamp = (ulong)Environment.TickCount64,
            WindowID = windowId,
            Which = 1,
            Button = 1,
            Down = down,
            Clicks = 1,
            X = position.X,
            Y = position.Y,
        };
        evt.Type = (uint)evt.Button.Type;

        if (!SDL.PushEvent(ref evt))
            Log.Warning($"[SyntheticInput] PushEvent(button) failed: {SDL.GetError()}");
    }

    /// <summary>注入滚轮事件（坐标是 SDL 窗口逻辑坐标）。</summary>
    static void PushWheel(uint windowId, Vector2 wheel, Vector2 pointer)
    {
        var evt = default(SDL.Event);
        evt.Wheel = new SDL.MouseWheelEvent
        {
            Type = SDL.EventType.MouseWheel,
            Timestamp = (ulong)Environment.TickCount64,
            WindowID = windowId,
            Which = 1,
            X = wheel.X,
            Y = wheel.Y,
            MouseX = pointer.X,
            MouseY = pointer.Y,
        };
        evt.Type = (uint)SDL.EventType.MouseWheel;

        if (!SDL.PushEvent(ref evt))
            Log.Warning($"[SyntheticInput] PushEvent(wheel) failed: {SDL.GetError()}");
    }

    /// <summary>注入触摸事件；位置与增量为 0..1 归一化坐标。</summary>
    static void PushFinger(uint windowId, SDL.EventType type, Vector2 position, Vector2 delta)
    {
        var evt = default(SDL.Event);
        evt.TFinger = new SDL.TouchFingerEvent
        {
            Type = type,
            Timestamp = (ulong)Environment.TickCount64,
            TouchID = 1,
            FingerID = 1,
            X = position.X,
            Y = position.Y,
            DX = delta.X,
            DY = delta.Y,
            Pressure = 1f,
            WindowID = windowId,
        };
        evt.Type = (uint)type;

        if (!SDL.PushEvent(ref evt))
            Log.Warning($"[SyntheticInput] PushEvent(finger) failed: {SDL.GetError()}");
    }

    static void BuildUI()
    {
        var root = ui.Root;
        ui.Root.Scale = 1.5f;

        // ---- 背景 ----
        var background = new UIBox
        {
            Name = "bg",
            color = new RgbaFloat(0.09f, 0.09f, 0.12f, 1f),
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(Vector2.Zero, Vector2.One),
            TouchMode = TouchMode.None,
        };
        root.AddChild(background);

        // ---- 旋转组合：容器旋转会把子项一起带走 ----
        // 这是新体系相对旧版最直观的能力：父级变换自动叠加到子级。
        //
        // 子项直接在初始化器里给（Children 的顺序就是绘制顺序）。
        // 判据很窄：「这个容器在创建的那一刻就完整拥有这几个子项」才这么写 ——
        // 底盘与图标是同时诞生、一起旋转的一对，所以放在一起读得最清楚。
        // 其它地方（叶子控件、根容器、后来才建的东西）仍然用 AddChild。
        UIWidget[] spinnerChildren =
        [
            new UIBox
            {
                Name = "SpinnerPlate",
                color = new RgbaFloat(153f / 255f, 153f / 255f, 1f, 1f),
                Position = new Coord2(Vector2.Zero, Vector2.Zero),
                Size = new Coord2(Vector2.Zero, Vector2.One),
                TouchMode = TouchMode.None,
            },
            new UIImage()
            {
                Name = "SpinnerImage",
                TextureId = "-L-F",
                Position = new Coord2(new Vector2(20), Vector2.Zero),
                Size = new Coord2(new Vector2(SpinnerBoxSize - 40), Vector2.Zero),
                TouchMode = TouchMode.None,
            },
        ];

        // --shaderContainer：把旋转组合包进 ShaderContainer，
        // 子项顶点先经自定义 VS/FS 渲染成离屏材质，再合成回 UI。
        UIContainer spinnerGroup = useShaderContainer
            ? new ShaderContainer(
                gpuModule.Device,
                rendererModule.ResourceLayout,
                rendererModule.DefaultResourceSet,
                ShaderContainerVertexCode,
                shaderClip ? ShaderContainerBlurFragmentCode : ShaderContainerFragmentCode,
                // 材质按 UI（窗口）尺寸分配，随窗口变化；不随缩放动画逐帧重建。
                () => ui.RootSize,
                // vec4 Tint + float Time，std140 补齐到 32 字节。
                materialUniformBytes: 32,
                materialBufferCount: shaderBufferCount,
                immediateMode: shaderImmediate
            )
            {
                Name = "SpinnerBox (ShaderContainer)",
                Position = new Coord2(Vector2.Zero, new Vector2(0.5f, 0.5f)),
                Size = new Coord2(new Vector2(SpinnerBoxSize), Vector2.Zero),
                Origin = new Vector2(0.5f, 0.5f),
                Anchor = new Vector2(0.5f, 0.5f),
                TouchMode = TouchMode.None,
                Children = spinnerChildren,
            }
            : new UIContainer
            {
                Name = "SpinnerBox",
                Position = new Coord2(Vector2.Zero, new Vector2(0.5f, 0.5f)),
                Size = new Coord2(new Vector2(SpinnerBoxSize), Vector2.Zero),
                Origin = new Vector2(0.5f, 0.5f),
                Anchor = new Vector2(0.5f, 0.5f),
                TouchMode = TouchMode.None,
                Children = spinnerChildren,
            };

        if (useShaderContainer)
            Log.Info(
                "[SimpleGame] ShaderContainer demo enabled for SpinnerBox "
                    + $"(buffers={shaderBufferCount}, immediate={shaderImmediate})."
            );

        // --shaderClip：只使用容器自己的裁剪（局部空间，随容器一起旋转），
        // 配合模糊片元着色器观察“旋转的裁剪框”效果。
        if (useShaderContainer && shaderClip)
        {
            new UIClipItem(spinnerGroup)
            {
                Position = new DynamicValue<Coord2>(
                    new Coord2(new Vector2(110, 110), Vector2.Zero)
                ),
                Size = new DynamicValue<Coord2>(new Coord2(new Vector2(180), Vector2.Zero)),
            };
        }

        root.AddChild(spinnerGroup);

        // ---- 标题 ----
        var title = new UIText()
        {
            Name = "Title",
            FontId = Fonts,
            FontSize = 90,
            color = new RgbaFloat(105f / 255f, 110f / 255f, 1f, 1f),
            XAlignment = Alignment.Center,
            YAlignment = Alignment.Left,
            Text = "-Line-Framework Example",
            Position = new Coord2(new Vector2(0, 100), new Vector2(0.5f, 0f)),
            Origin = new Vector2(0.5f, 0f),
            Size = new Coord2(new Vector2(800, 120), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        root.AddChild(title);

        // ---- --vgpu 测试：显卡切换按钮（SDL3 / Veldrid）----
        if (gpuModule is VGraphicsGPUModule vgpuTest)
        {
            var gpuPanel = new UIContainer
            {
                Name = "GpuSwitchPanel",
                Position = new Coord2(new Vector2(-20, 20), new Vector2(1f, 0f)),
                Origin = new Vector2(1f, 0f),
                Size = new Coord2(new Vector2(236, 40), Vector2.Zero),
            };

            UIButton MakeGpuButton(string label, float x, Action onClick)
            {
                var button = new UIButton
                {
                    Name = "GpuBtn_" + label,
                    color = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f),
                    Position = new Coord2(new Vector2(x, 0), Vector2.Zero),
                    Size = new Coord2(new Vector2(104, 40), Vector2.Zero),
                };
                button.WhenClick += (_, _) => onClick();
                gpuPanel.AddChild(button);
                gpuPanel.AddChild(
                    new UIText()
                    {
                        Name = "GpuBtnText_" + label,
                        FontId = Fonts,
                        FontSize = 20,
                        color = new RgbaFloat(0.95f, 0.95f, 1f, 1f),
                        XAlignment = Alignment.Center,
                        YAlignment = Alignment.Center,
                        Text = label,
                        Position = new Coord2(new Vector2(x, 0), Vector2.Zero),
                        Size = new Coord2(new Vector2(104, 40), Vector2.Zero),
                        TouchMode = TouchMode.None,
                    }
                );
                return button;
            }

            // 点击回调发生在输入线程：RequestSwitchTo 内部会投递到 GPU 线程执行。
            MakeGpuButton("SDL3", 0, () => vgpuTest.RequestSwitchTo(true));
            MakeGpuButton("Veldrid", 112, () => vgpuTest.RequestSwitchTo(false));
            root.AddChild(gpuPanel);
        }

        // ---- 音频演示：播放控制 + 后端切换（自动 / PulseAudio / ALSA）----
        byte[] audioBytes;
        using (var audioStream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("SimpleGame.assets.Example.mp3"))
        using (var audioBuffer = new MemoryStream())
        {
            audioStream.CopyTo(audioBuffer);
            audioBytes = audioBuffer.ToArray();
        }

        // 音频环境从 UIContext 来（AudioModule 挂的 IAudioPlaybackContext）。
        // 设备是在后台线程上开的：会话也同样在后台建，建好再放进来（不卡 UI 初始化/第一帧）。
        var audioSlot = new SessionSlot();
        var initialAudioCtx = GetAudioContext(ui);
        Task.Run(() =>
        {
            try
            {
                initialAudioCtx.EnsureStartedAsync().GetAwaiter().GetResult();
                audioSlot.Current = CreateAudioSession(audioBytes, initialAudioCtx, false, false, TimeSpan.Zero);
            }
            catch (Exception ex)
            {
                Log.Error($"[SimpleGame] 音频会话创建失败：{ex.Message}");
            }
        });

        // 左下角展开按钮 + 可折叠的音频测试面板（带背景）
        var audioPanel = new UIContainer
        {
            Name = "AudioPanel",
            Position = new Coord2(new Vector2(20, -220), new Vector2(0f, 1f)),
            Origin = new Vector2(0f, 1f),
            Size = new Coord2(new Vector2(440, 470), Vector2.Zero),
            Visible = new DynamicValue<bool>(false),
        };
        audioPanel.AddChild(
            new UIBox
            {
                Name = "AudioPanelBg",
                color = new RgbaFloat(0.12f, 0.13f, 0.18f, 0.96f),
                Position = new Coord2(new Vector2(-12, -12), Vector2.Zero),
                Size = new Coord2(new Vector2(440, 470), Vector2.Zero),
            }
        );

        UIButton MakeAudioButton(string label, float x, float y, Action onClick)
        {
            x += 10;
            y += 10;
            var button = new UIButton
            {
                Name = "AudioBtn_" + label,
                color = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f),
                Position = new Coord2(new Vector2(x, y), Vector2.Zero),
                Size = new Coord2(new Vector2(104, 40), Vector2.Zero),
            };
            button.WhenClick += (_, _) => onClick();
            audioPanel.AddChild(button);
            audioPanel.AddChild(
                new UIText()
                {
                    Name = "AudioBtnText_" + label,
                    FontId = Fonts,
                    FontSize = 20,
                    color = new RgbaFloat(0.95f, 0.95f, 1f, 1f),
                    XAlignment = Alignment.Center,
                    YAlignment = Alignment.Center,
                    Text = label,
                    Position = new Coord2(new Vector2(x, y), Vector2.Zero),
                    Size = new Coord2(new Vector2(104, 40), Vector2.Zero),
                    TouchMode = TouchMode.None,
                }
            );
            return button;
        }

        MakeAudioButton(
            "播放/暂停",
            0,
            0,
            () =>
            {
                if (audioSlot.Audio?.State == PlayState.Playing)
                    audioSlot.Audio?.Pause();
                else
                    audioSlot.Audio?.Play();
            }
        );
        MakeAudioButton("停止", 112, 0, () => audioSlot.Audio?.Stop());
        MakeAudioButton(
            "循环",
            224,
            0,
            () =>
            {
                audioSlot.Audio?.Loop.SetValue(!(audioSlot.Audio?.Loop.Value ?? false));
            }
        );

        // ---- 后端切换器：自动（PulseAudio->ALSA）/ PulseAudio / ALSA ----
        var activeBackendColor = new RgbaFloat(0.25f, 0.55f, 0.4f, 1f);
        var idleBackendColor = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f);
        var backendButtons = new List<(MiniaudioBackend? Key, UIButton Button)>();

        // ---- 采集 / 回环 状态（切换后端/设备时统一停掉再由用户重新打开）----
        IAudioInput captureInput = null;
        IAudio loopbackAudio = null;
        IAudioChannel loopbackChannel = null;
        bool loopbackWanted = false;

        // 输入侧的插件实例（与输出侧同类型效果器；有状态插件不能跨节点共用，单独创建）
        LowPassPlugin inputLowPass = null;
        DelayPlugin inputDelay = null;

        // 监听实例录制（OutputWriter → WavWriterStream → 文件）
        WavWriterStream recordStream = null;
        string recordPath = null;

        // 停止录制并完成 WAV 头（须在 loopbackAudio 释放前调用）
        void stopRecording()
        {
            if (recordStream == null)
                return;
            try
            {
                if (loopbackAudio != null)
                    loopbackAudio.OutputWriter = null;
                long bytes = recordStream.DataBytes;
                double seconds = recordStream.Duration.TotalSeconds;
                string path = recordPath;
                recordStream.Dispose();
                Log.Info($"[SimpleGame] 录制结束：{path}（{bytes / 1024.0:F1} KB, {seconds:F2}s）");
            }
            catch (Exception ex)
            {
                Log.Error($"[SimpleGame] 停止录制异常：{ex}");
            }
            recordStream = null;
            recordPath = null;
        }

        void StopLoopbackAudio()
        {
            stopRecording();
            if (loopbackAudio != null)
            {
                loopbackAudio.Stop();
                loopbackAudio.Dispose();
                loopbackAudio = null;
            }
            if (loopbackChannel != null)
            {
                loopbackChannel.Dispose();
                loopbackChannel = null;
            }
            loopbackWanted = false;
        }

        void StopCaptureState()
        {
            StopLoopbackAudio();
            if (captureInput != null)
            {
                captureInput.Stop();
                captureInput.Dispose();
                captureInput = null;
            }
        }

        IAudioInput EnsureCapture()
        {
            if (captureInput == null)
            {
                // 音频会话是在后台线程建的：还没好（或建失败）时 System 是 null，别硬往下走
                var capSys = audioSlot.System;
                if (capSys == null)
                    return null;
                captureInput = capSys.CreateInput();
                // 输入也能挂输出侧那套效果器（IPcmAudioPlugin）：当前已开启的直接挂上
                if (inputLowPass != null)
                    captureInput.AddPlugin(inputLowPass);
                if (inputDelay != null)
                    captureInput.AddPlugin(inputDelay);
                captureInput.Start();
                Log.Info(
                    $"[SimpleGame] 开始采集：{captureInput.Info.Id} "
                        + $"{captureInput.ChannelCount}ch/{captureInput.SampleRate}Hz"
                );
            }
            return captureInput;
        }

        void StartLoopback()
        {
            var input = EnsureCapture();
            if (input == null)
                return;
            // 先丢弃开采集以来积压在环缓冲里的旧数据，回环从「现在」开始（降低延迟）
            var drain = new float[input.ChannelCount * 48000];
            while (input.FramesAvailable > 0 && input.Read(drain) > 0) { }
            var sys = audioSlot.System;
            if (sys == null)
                return;
            var ch = sys.CreateChannel(
                input.OpenStream(),
                AudioFormat.Float32,
                input.ChannelCount,
                input.SampleRate
            );
            var a = ch.CreateAudio(audioSlot.Output, audioSlot.Group);
            a.Volume = 0.6d;
            a.Play();
            loopbackChannel = ch;
            loopbackAudio = a;
            loopbackWanted = true;
            Log.Info("[SimpleGame] 回环开启：输入 → OpenStream → Channel → Audio");
        }

        // 插件实例（切换后端时由 SwitchBackend 重新挂到新会话的 Audio 上）
        LowPassPlugin lowPass = null;
        DelayPlugin delayPlugin = null;
        MiniaudioBackend? currentBackend = null;

        /// <summary>
        /// 切音频环境（后端 / 设备）的公共流程：<b>全在后台线程干</b>
        /// （建系统、开设备、建通道都可能阻塞几十~几百毫秒，绝不能放在更新/渲染线程上），
        /// 建好之后把新会话换进 <see cref="audioSlot"/>，旧的收掉。
        /// </summary>
        void SwitchAudioEnvironment(
            Func<IAudioPlaybackContext> rebuild,
            Action onSwitched,
            Action<string> onFailed
        )
        {
            // 先把要保留的状态读出来（在调用线程上读，后台线程只负责建）
            var old = audioSlot.Current;
            bool wasPlaying = old?.Audio?.State == PlayState.Playing;
            bool loop = old?.Audio?.Loop.Value ?? false;
            TimeSpan position = old?.Audio?.Position ?? TimeSpan.Zero;

            StopCaptureState();

            Task.Run(() =>
            {
                try
                {
                    var ctx = rebuild();
                    ctx.EnsureStartedAsync().GetAwaiter().GetResult();
                    var next = CreateAudioSession(audioBytes, ctx, wasPlaying, loop, position);
                    // 插件实例跟着会话走：旧 Audio Dispose 时已自动摘除，这里挂到新实例上。
                    if (lowPass != null)
                        next.Audio.AddPlugin(lowPass);
                    if (delayPlugin != null)
                        next.Audio.AddPlugin(delayPlugin);

                    var prev = audioSlot.Current;
                    audioSlot.Current = next;
                    prev?.Dispose();

                    if (onSwitched != null)
                        app?.Invoke(onSwitched);
                }
                catch (Exception ex)
                {
                    Log.Error($"[SimpleGame] 切换音频环境失败：{ex.Message}");
                    if (onFailed != null)
                        app?.Invoke(() => onFailed(ex.Message));
                }
            });
        }

        void SwitchBackend(MiniaudioBackend? backend)
        {
            // 换后端 = 让 AudioModule 重建音频环境（换系统并重新挂进 UIContext）
            SwitchAudioEnvironment(
                () =>
                    audioModule.RebuildPlayback(
                        backend.HasValue ? () => new MiniaudioAudioSystem([backend.Value]) : null
                    ),
                () =>
                {
                    currentBackend = backend;
                    foreach (var (key, btn) in backendButtons)
                        btn.color = key == backend ? activeBackendColor : idleBackendColor;
                },
                null
            );
        }

        UIButton MakeBackendButton(string label, MiniaudioBackend? backend, float x)
        {
            var btn = MakeAudioButton(label, x, 48, () => { });
            btn.WhenClick += (_, _) => SwitchBackend(backend);
            backendButtons.Add((backend, btn));
            return btn;
        }

        MakeBackendButton("自动", null, 0).color = activeBackendColor;
        MakeBackendButton("PulseAudio", MiniaudioBackend.PulseAudio, 112);
        MakeBackendButton("ALSA", MiniaudioBackend.Alsa, 224);

        // ---- 插件开关：低通 / 延迟（同时挂到播放实例与采集输入；切换后端时输出侧跟着新会话重挂）----
        var lowPassButton = MakeAudioButton("低通插件", 0, 96, () => { });
        lowPassButton.color = idleBackendColor;
        lowPassButton.WhenClick += (_, _) =>
        {
            if (lowPass == null)
            {
                lowPass = new LowPassPlugin(600f);
                audioSlot.Audio?.AddPlugin(lowPass);
                inputLowPass = new LowPassPlugin(600f);
                captureInput?.AddPlugin(inputLowPass);
                lowPassButton.color = activeBackendColor;
            }
            else
            {
                audioSlot.Audio?.RemovePlugin(lowPass);
                lowPass.Dispose();
                lowPass = null;
                captureInput?.RemovePlugin(inputLowPass);
                inputLowPass?.Dispose();
                inputLowPass = null;
                lowPassButton.color = idleBackendColor;
            }
        };

        var delayButton = MakeAudioButton("延迟插件", 112, 96, () => { });
        delayButton.color = idleBackendColor;
        delayButton.WhenClick += (_, _) =>
        {
            if (delayPlugin == null)
            {
                delayPlugin = new DelayPlugin(220f, 0.35f, 0.35f);
                audioSlot.Audio?.AddPlugin(delayPlugin);
                inputDelay = new DelayPlugin(220f, 0.35f, 0.35f);
                captureInput?.AddPlugin(inputDelay);
                delayButton.color = activeBackendColor;
            }
            else
            {
                audioSlot.Audio?.RemovePlugin(delayPlugin);
                delayPlugin.Dispose();
                delayPlugin = null;
                captureInput?.RemovePlugin(inputDelay);
                inputDelay?.Dispose();
                inputDelay = null;
                delayButton.color = idleBackendColor;
            }
        };

        // ---- 设备列表（Log.Info 输出）与按设备 ID 切换 ----
        Log.Info($"[SimpleGame] 音频设备列表（后端：{(audioSlot.System as MiniaudioAudioSystem)?.BackendName ?? "?"}）：");
        foreach (var info in audioModule.System.GetDevices())
            Log.Info($"[SimpleGame]   设备 ID = {info.Id}    名称 = {info.Name}    默认 = {info.IsDefault}");

        Log.Info($"[SimpleGame] 音频输入设备列表（后端：{(audioSlot.System as MiniaudioAudioSystem)?.BackendName ?? "?"}）：");
        foreach (var info in audioSlot.System?.GetInputDevices() ?? [])
            Log.Info($"[SimpleGame]   输入 ID = {info.Id}    名称 = {info.Name}    默认 = {info.IsDefault}");

        var deviceErrorText = new UIText()
        {
            Name = "AudioDeviceError",
            FontId = Fonts,
            FontSize = 14,
            color = new RgbaFloat(1f, 0.55f, 0.5f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Position = new Coord2(new Vector2(10, 192), Vector2.Zero),
            Size = new Coord2(new Vector2(420, 24), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        audioPanel.AddChild(deviceErrorText);

        var deviceInput = new UIInput()
        {
            Name = "AudioDeviceInput",
            FontId = Fonts,
            FontSize = 16,
            Text = audioSlot.DeviceKey,
            Hint = "设备 ID，多个用逗号分隔，如 PulseAudio:Default",
            CursorColor = new RgbaFloat(1f, 1f, 1f, 0.6f),
            Position = new Coord2(new Vector2(10, 154), Vector2.Zero),
            Size = new Coord2(new Vector2(300, 32), Vector2.Zero),
        };
        audioPanel.AddChild(deviceInput);

        // 按设备 ID 重建会话（保留循环 / 是否在播 / 播放位置与已挂插件）；全程后台，不卡更新/渲染
        void SwitchDevice(string deviceId)
        {
            SwitchAudioEnvironment(
                () =>
                    audioModule.RebuildPlayback(
                        currentBackend.HasValue
                            ? () => new MiniaudioAudioSystem([currentBackend.Value])
                            : null,
                        deviceId
                    ),
                () =>
                {
                    deviceErrorText.Text = string.Empty;
                    deviceInput.Text = audioSlot.DeviceKey;
                },
                message => deviceErrorText.Text = $"设备切换失败：{message}"
            );
        }

        var deviceSwitchButton = MakeAudioButton("切换设备", 306, 140, () => SwitchDevice(deviceInput.Text?.Trim() ?? string.Empty));
        deviceSwitchButton.Size = new Coord2(new Vector2(100, 40), Vector2.Zero);

        var audioText = new UIText()
        {
            Name = "AudioText",
            FontId = Fonts,
            FontSize = 16,
            color = new RgbaFloat(0.75f, 0.9f, 0.8f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Position = new Coord2(new Vector2(10, 218), Vector2.Zero),
            Size = new Coord2(new Vector2(420, 140), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        audioPanel.AddChild(audioText);

        // ---- 采集电平表 + 回环开关 ----
        var captureButton = MakeAudioButton(
            "采集开关",
            0,
            364,
            () =>
            {
                if (captureInput != null)
                    StopCaptureState();
                else
                    EnsureCapture();
            }
        );
        captureButton.color = idleBackendColor;

        var loopbackButton = MakeAudioButton(
            "回环开关",
            112,
            364,
            () =>
            {
                if (loopbackWanted)
                    StopLoopbackAudio();
                else
                    StartLoopback();
            }
        );
        loopbackButton.color = idleBackendColor;

        var recordButton = MakeAudioButton(
            "录制开关",
            224,
            364,
            () =>
            {
                if (recordStream != null)
                {
                    stopRecording();
                    return;
                }
                if (loopbackAudio == null)
                {
                    Log.Warning("[SimpleGame] 录制需要先开启回环（监听实例）");
                    return;
                }
                try
                {
                    string path = Path.Combine(
                        Path.GetTempPath(),
                        $"lf_audio_record_{DateTime.Now:yyyyMMdd_HHmmss}.wav"
                    );
                    var file = new FileStream(
                        path,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.Read,
                        64 * 1024
                    );
                    var wav = new WavWriterStream(
                        file,
                        loopbackAudio.ChannelCount,
                        captureInput.SampleRate
                    );
                    loopbackAudio.OutputWriter = wav;
                    recordStream = wav;
                    recordPath = path;
                    Log.Info(
                        $"[SimpleGame] 开始录制监听实例输出：{path} "
                            + $"({loopbackAudio.ChannelCount}ch/{captureInput.SampleRate}Hz, float32 WAV)"
                    );
                }
                catch (Exception ex)
                {
                    Log.Error($"[SimpleGame] 开始录制失败：{ex.Message}");
                }
            }
        );
        recordButton.color = idleBackendColor;

        // 采集电平表（文本条）：输入未开启时显示 "未采集"
        var captureText = new UIText()
        {
            Name = "AudioCaptureText",
            FontId = Fonts,
            FontSize = 15,
            color = new RgbaFloat(0.85f, 0.85f, 0.65f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Position = new Coord2(new Vector2(10, 414), Vector2.Zero),
            Size = new Coord2(new Vector2(420, 46), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        audioPanel.AddChild(captureText);

        // 关闭按钮放在面板右上角
        var closePanelButton = new UIButton
        {
            Name = "AudioPanelClose",
            color = new RgbaFloat(0.5f, 0.22f, 0.22f, 1f),
            Position = new Coord2(new Vector2(380, 10), Vector2.Zero),
            Size = new Coord2(new Vector2(40, 32), Vector2.Zero),
        };
        closePanelButton.WhenClick += (_, _) =>
        {
            audioPanel.Visible = false;
        };
        audioPanel.AddChild(closePanelButton);
        audioPanel.AddChild(
            new UIText()
            {
                Name = "AudioPanelCloseText",
                FontId = Fonts,
                FontSize = 18,
                color = new RgbaFloat(1f, 1f, 1f, 1f),
                XAlignment = Alignment.Center,
                YAlignment = Alignment.Center,
                Text = "×",
                Position = new Coord2(new Vector2(380, 10), Vector2.Zero),
                Size = new Coord2(new Vector2(40, 32), Vector2.Zero),
                TouchMode = TouchMode.None,
            }
        );

        root.AddChild(audioPanel);

        // 左下角展开按钮
        var audioToggleButton = new UIButton
        {
            Name = "AudioToggle",
            color = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f),
            Position = new Coord2(new Vector2(20, -20), new Vector2(0f, 1f)),
            Origin = new Vector2(0f, 1f),
            Size = new Coord2(new Vector2(120, 40), Vector2.Zero),
        };
        audioToggleButton.WhenClick += (_, _) =>
        {
            audioPanel.Visible = !audioPanel.Visible.Value;
        };
        root.AddChild(audioToggleButton);
        root.AddChild(
            new UIText()
            {
                Name = "AudioToggleText",
                FontId = Fonts,
                FontSize = 20,
                color = new RgbaFloat(0.95f, 0.95f, 1f, 1f),
                XAlignment = Alignment.Center,
                YAlignment = Alignment.Center,
                Text = "音频测试",
                Position = new Coord2(new Vector2(20, -20), new Vector2(0f, 1f)),
                Origin = new Vector2(0f, 1f),
                Size = new Coord2(new Vector2(120, 40), Vector2.Zero),
                TouchMode = TouchMode.None,
            }
        );

        // ---- 视频演示：VideoPlayer 控件 + 播放控制（需要 --no-video 之外都挂载）----
        if (videoModule != null)
        {
            // --video=<路径>：直接用文件路径打开（不复制数据，适合大文件）；
            // 否则用内置测试视频走「格式 + 数据」路径（EmbeddedResource 流 → TVideo.Create）。
            string videoArg = videoPathArg;
            if (!string.IsNullOrEmpty(videoArg) && File.Exists(videoArg))
            {
                Log.Debug($"[SimpleGame] video test uses file: {videoArg} ({new FileInfo(videoArg).Length / 1024 / 1024}MB)");
                resourceModule.Resource.AddResource(
                    "test-video",
                    videoModule.VideoType.CreateFromPath(videoArg)
                );
            }
            else
            {
                using (var vs = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(
                    "SimpleGame.assets.test-video.mp4"))
                {
                    if (vs != null)
                        _ = resourceModule.Resource.Create("Video", "test-video", vs);
                    else
                        Log.Warning("[SimpleGame] 内置测试视频缺失（SimpleGame.assets.test-video.mp4）");
                }
            }

            var videoPanel = new UIContainer
            {
                Name = "VideoPanel",
                // Y 抬到输入框（底部 600x180）上面：命中测试尊重遮挡后，被输入框盖住的按钮就点不到了
                Position = new Coord2(new Vector2(-20, -215), new Vector2(1f, 1f)),
                Origin = new Vector2(1f, 1f),
                Size = new Coord2(new Vector2(420, 466), Vector2.Zero),
                // 注意：不要写 new DynamicValue<bool>(x)——T=bool 时会命中
                // DynamicValue(bool readOnly) 那个重载，值被丢弃、变成只读的 default(false)。
                // 用隐式转换才是「给值」。
                Visible = !string.IsNullOrEmpty(videoArg),
            };
            videoPanel.AddChild(
                new UIBox
                {
                    Name = "VideoPanelBg",
                    color = new RgbaFloat(0.12f, 0.12f, 0.16f, 0.95f),
                    Position = new Coord2(Vector2.Zero, Vector2.Zero),
                    Size = new Coord2(Vector2.Zero, Vector2.One),
                    TouchMode = TouchMode.None,
                }
            );

            VideoPlayer.GraphicsDevice = gpuModule.Device;
            VideoPlayer.GraphicsLayout = rendererModule.ResourceLayout;
            var videoPlayer = new VideoPlayer
            {
                Name = "VideoPlayer",
                VideoId = "test-video",
                AutoPlay = !string.IsNullOrEmpty(videoArg),
                BackgroundColor = new DynamicValue<RgbaFloat>(new RgbaFloat(0f, 0f, 0f, 1f)),
                Position = new Coord2(Vector2.Zero, Vector2.Zero),
                Size = new Coord2(Vector2.Zero, Vector2.One),
                TouchMode = TouchMode.None,
            };

            // 给视频框套一层 FilterContainer（内容变了才重画成材质，再走滤镜管线），
            // 先上一个强度 3 的高斯模糊测试。
            var videoBlur = new GaussianBlurFilter(3);
            var videoFilters = new FilterContainer(
                gpuModule.Device,
                rendererModule.ResourceLayout,
                rendererModule.DefaultResourceSet
            )
            {
                Name = "VideoFilters",
                Position = new Coord2(new Vector2(10, 10), Vector2.Zero),
                Size = new Coord2(new Vector2(400, 225), Vector2.Zero),
                TouchMode = TouchMode.None,
                Children = [videoPlayer],
            };
            videoFilters.Filters.Add(videoBlur);
            videoPanel.AddChild(videoFilters);

            var videoStateText = new UIText()
            {
                Name = "VideoState",
                FontId = Fonts,
                FontSize = 14,
                color = new RgbaFloat(0.75f, 0.9f, 0.8f, 1f),
                XAlignment = Alignment.Left,
                YAlignment = Alignment.Left,
                Position = new Coord2(new Vector2(10, 240), Vector2.Zero),
                Size = new Coord2(new Vector2(400, 24), Vector2.Zero),
                TouchMode = TouchMode.None,
            };
            videoPanel.AddChild(videoStateText);

            UIButton MakeVideoButton(string label, float x, Action onClick, float y = 272)
            {
                var button = new UIButton
                {
                    Name = "VideoBtn_" + label,
                    color = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f),
                    Position = new Coord2(new Vector2(x, y), Vector2.Zero),
                    Size = new Coord2(new Vector2(84, 36), Vector2.Zero),
                    TouchMode = TouchMode.None,
                };
                button.WhenClick += (_, _) => onClick();
                videoPanel.AddChild(button);
                videoPanel.AddChild(
                    new UIText()
                    {
                        Name = "VideoBtnText_" + label,
                        FontId = Fonts,
                        FontSize = 15,
                        color = new RgbaFloat(1f, 1f, 1f, 1f),
                        XAlignment = Alignment.Center,
                        YAlignment = Alignment.Center,
                        Text = label,
                        Position = new Coord2(new Vector2(x, y), Vector2.Zero),
                        Size = new Coord2(new Vector2(84, 36), Vector2.Zero),
                        TouchMode = TouchMode.None,
                    }
                );
                return button;
            }

            var videoPlayButton = MakeVideoButton(
                "播放",
                10,
                () =>
                {
                    var v = videoPlayer.Video;
                    if (v == null)
                        return;
                    if (v.State == VideoPlayerState.Playing)
                        v.State = VideoPlayerState.Paused; // 状态可以直接赋值
                    else
                    {
                        if (v.State == VideoPlayerState.Ended)
                            videoPlayer.Seek(TimeSpan.Zero); // 播完后要先定位回开头
                        v.State = VideoPlayerState.Playing;
                    }
                }
            );
            MakeVideoButton(
                "停止",
                102,
                () =>
                {
                    // 首帧解出前 / 加载失败时 Video 是 null
                    var v = videoPlayer.Video;
                    if (v != null)
                        v.State = VideoPlayerState.Stopped;
                    videoPlayer.Seek(TimeSpan.Zero);
                }
            );
            // 定位走控件的 Seek：它会同时挪时钟（并让音频按目标时间重开一条），画面跟着时钟对齐
            MakeVideoButton("回开头", 194, () => videoPlayer.Seek(TimeSpan.Zero));
            MakeVideoButton("跳到 1.5s", 286, () => videoPlayer.Seek(TimeSpan.FromSeconds(1.5)));

            // ---- 输入时长跳转：填秒数（也支持 mm:ss / hh:mm:ss），回车或点「跳转」 ----
            var videoSeekInput = new UIInput
            {
                Name = "VideoSeekInput",
                FontId = Fonts,
                FontSize = 16,
                LineBreaks = false, // 单行：回车触发 WhenSubmit 而不是换行
                Text = "",
                Hint = "秒 / mm:ss",
                BackgroundColor = new RgbaFloat(0.2f, 0.22f, 0.3f, 1f),
                Position = new Coord2(new Vector2(10, 318), Vector2.Zero),
                Size = new Coord2(new Vector2(220, 36), Vector2.Zero),
            };

            void JumpToTypedTime()
            {
                if (videoPlayer.Video == null)
                    return;
                if (!TryParseVideoTime(videoSeekInput.Text, out var target))
                    return; // 格式不认就当没按（不打断输入）
                videoPlayer.Seek(target);
            }

            videoSeekInput.WhenSubmit += (_, _) => JumpToTypedTime();
            videoPanel.AddChild(videoSeekInput);

            MakeVideoButton("跳转", 240, JumpToTypedTime, y: 318);

            // 多音轨：点一下切到下一条音轨（只有一条音轨时无效果）
            MakeVideoButton(
                "音轨",
                330,
                () =>
                {
                    var v = videoPlayer.Video;
                    if (v == null)
                        return;
                    int count = v.Channel.AudioTrackCount;
                    if (count <= 1)
                        return;
                    videoPlayer.AudioTrack = (videoPlayer.AudioTrack + 1) % count;
                },
                y: 318
            );

            MakeVideoButton(
                "模糊",
                330,
                () =>
                {
                    // 开关滤镜：Enabled = false 时管线直通（不跑 GPU、不占输出纹理）
                    videoBlur.Enabled = !videoBlur.Enabled;
                },
                y: 358
            );

            // 每帧刷新状态文本（渲染线程 OnComposing 通道；只写字符串，安全）
            var videoTicker = new VideoStateTicker(videoStateText, videoPlayer);
            videoPanel.AddChild(videoTicker);

            var videoClose = new UIButton
            {
                Name = "VideoPanelClose",
                color = new RgbaFloat(0.5f, 0.22f, 0.22f, 1f),
                Position = new Coord2(new Vector2(376, 10), Vector2.Zero),
                Size = new Coord2(new Vector2(34, 28), Vector2.Zero),
            };
            videoClose.WhenClick += (_, _) => videoPanel.Visible = false;
            videoPanel.AddChild(videoClose);
            videoPanel.AddChild(
                new UIText()
                {
                    Name = "VideoPanelCloseText",
                    FontId = Fonts,
                    FontSize = 16,
                    color = new RgbaFloat(1f, 1f, 1f, 1f),
                    XAlignment = Alignment.Center,
                    YAlignment = Alignment.Center,
                    Text = "×",
                    Position = new Coord2(new Vector2(376, 10), Vector2.Zero),
                    Size = new Coord2(new Vector2(34, 28), Vector2.Zero),
                    TouchMode = TouchMode.None,
                }
            );

            root.AddChild(videoPanel);

            var videoToggle = new UIButton
            {
                Name = "VideoToggle",
                color = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f),
                Position = new Coord2(new Vector2(20, -70), new Vector2(0f, 1f)),
                Origin = new Vector2(0f, 1f),
                Size = new Coord2(new Vector2(120, 40), Vector2.Zero),
            };
            videoToggle.WhenClick += (_, _) => videoPanel.Visible = !videoPanel.Visible.Value;
            root.AddChild(videoToggle);
            root.AddChild(
                new UIText()
                {
                    Name = "VideoToggleText",
                    FontId = Fonts,
                    FontSize = 20,
                    color = new RgbaFloat(0.95f, 0.95f, 1f, 1f),
                    XAlignment = Alignment.Center,
                    YAlignment = Alignment.Center,
                    Text = "视频测试",
                    Position = new Coord2(new Vector2(20, -70), new Vector2(0f, 1f)),
                    Origin = new Vector2(0f, 1f),
                    Size = new Coord2(new Vector2(120, 40), Vector2.Zero),
                    TouchMode = TouchMode.None,
                }
            );
        }

        // ---- 输入框：底部、略偏左，给右侧图表让出位置 ----
        var input = new UIInput()
        {
            Name = "Input",
            FontId = Fonts,
            FontSize = 40,
            Text = "点击这里输入，支持 Ctrl+V / 选区拖拽\n第二行",
            Hint = "Type something...",
            CursorColor = new RgbaFloat(1f, 1f, 1f, 0.6f),
            Position = new Coord2(new Vector2(0, -30), new Vector2(0.5f, 1f)),
            Origin = new Vector2(0.5f, 1f),
            Size = new Coord2(new Vector2(600, 180), Vector2.Zero),
        };
        mainInputInfo = input;
        root.AddChild(input);

        // ---- FPS / 帧耗时：左上角 ----
        var perfText = new UIText()
        {
            Name = "PerfText",
            FontId = Fonts,
            FontSize = 34,
            color = new RgbaFloat(0.4f, 0.6f, 1f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Position = new Coord2(new Vector2(20, 20), Vector2.Zero),
            Origin = new Vector2(0f, 0f),
            Size = new Coord2(new Vector2(420, 110), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        root.AddChild(perfText);

        // ---- 调试：鼠标位置可视化 ----
        var mouseText = new UIText()
        {
            Name = "MouseText",
            FontId = Fonts,
            FontSize = 22,
            color = new RgbaFloat(0.7f, 0.9f, 0.7f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Position = new Coord2(new Vector2(20, 135), Vector2.Zero),
            Origin = new Vector2(0f, 0f),
            Size = new Coord2(new Vector2(560, 36), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        root.AddChild(mouseText);

        // ---- 性能计数：osu 式的「测量 + 显示」两层平滑 ----
        //
        // 测量层：
        //   - 渲染线程只做一次原子计数 + 记一帧原始耗时，不做任何格式化；
        //   - FPS = 250ms 窗口内的「帧数差 / 时间差」；
        //   - 更新耗时 = 更新线程自己的单拍周期。
        //
        // 显示层：两者都再经过一次「半衰期 100ms」的指数阻尼，每个更新 tick
        // 逼近目标。目标虽然 4Hz 才跳一次，显示值却是连续滑过去的 ——
        // 不会出现每 250ms 整块跳一级的台阶。
        //
        // 外加两条「平滑但不撒谎」的规则：
        //   - 尖峰直通：单帧超过 20ms 时跳过阻尼，直接显示真实值；
        //   - 文本限频：最多 10ms 改一次 Text，且字符串没变就不写
        //     （Text 的 setter 会整段重排版 + 重建字形）。
        long renderFrames = 0;
        double lastRenderFrameMs = 0;
        ui.OnRender += period =>
        {
            Volatile.Write(ref lastRenderFrameMs, period);
            Interlocked.Increment(ref renderFrames);
        };

        const long StatsWindowMs = 250;
        const double DampHalfLifeMs = 100;
        const double SpikeThresholdMs = 20;
        const long MinTextUpdateMs = 10;

        // 用 Environment.TickCount64（单调、毫秒级、无锁）而不是共享的 sw：
        // sw 是「可暂停/可变速」的计时器，每次读都要抢一把锁，而渲染线程
        // 每帧也在读它（转盘动画）—— 统计没必要时时读它。
        long statsWindowStartMs = Environment.TickCount64;
        long statsWindowFrames = Interlocked.Read(ref renderFrames);

        double aimFps = 0; // 250ms 窗口平均，阻尼的目标
        double displayedFps = 0;
        double displayedUpdateMs = 0;
        long lastTextUpdateMs = 0;

        // 目标值为 0 = 不限速，显示成 ∞（与 AutoRendererModule.ResolveInterval 同语义）。
        // 不能直接写 `1000f / UpdatePerSecond`：0 会得到 Infinity，格式化出来是
        // "∞" 甚至平台相关的 "Infinity"，读数就没法看了。
        string fpsTargetText =
            rendererModule.FramePerSecond > 0 ? $"{rendererModule.FramePerSecond:0}" : "∞";
        string updateTargetText = UpdatePerSecond > 0 ? $"{1000f / UpdatePerSecond:0.00}" : "∞";

        // 与 osu.Framework 的 Interpolation.DampContinuously 同一个公式：
        // 每 dt 毫秒补掉「到目标距离」的 1 - 0.5^(dt/halfLife)。
        // 用时间而不是固定系数，所以刷新率变化时观感不变。
        static double Damp(double current, double target, double halfLifeMs, double dtMs) =>
            dtMs <= 0
                ? target
                : current + (target - current) * (1 - Math.Pow(0.5, dtMs / halfLifeMs));

        // ---- 性能曲线：右上 / 右下，互不重叠 ----
        // Position.scale 是指“父尺寸的百分比”，(1,0) 是右上角、(1,1) 是右下角；
        // Origin 决定 Position 指向自身的哪个点 —— (1,0) 右对齐、(1,1) 右下角。
        // 早先两张都写成 Origin(1,1)+右下半区，结果完全重叠、上面那张被盖住。
        var mono = new List<string> { "Cascadia Mono" };

        var renderChart = new PerformanceChart(
            null,
            gpuModule.Device,
            rendererModule.ResourceLayout,
            rendererModule.DefaultResourceSet
        )
        {
            Name = "renderChart",
            Num = 1024,
            // 只显示最近 100 根柱，缓冲留 4096 已足够（960fps 下约 4 秒余量）。
            // 原来给到 1M：LongArray 一页 1M 个 double，单张图就要占 8MB，
            // 而图表根本看不到那么久的历史。
            BufferSize = 4096,
            MarkFontId = mono,
            MarkPrefix = d => $"{d}ms",
            Multiple = 5,
            Position = new Coord2(Vector2.Zero, new Vector2(1f, 0f)),
            Origin = new Vector2(1f, 0f),
            Size = new Coord2(Vector2.Zero, new Vector2(0.34f, 0.5f)),
            TouchMode = TouchMode.None,
        };
        root.AddChild(renderChart);

        var updateChart = new PerformanceChart(
            null,
            gpuModule.Device,
            rendererModule.ResourceLayout,
            rendererModule.DefaultResourceSet
        )
        {
            Name = "updateChart",
            Num = 1024,
            BufferSize = 4096,
            MarkFontId = mono,
            MarkPrefix = d => $"{d}ms",
            Multiple = 5,
            Position = new Coord2(Vector2.Zero, new Vector2(1f, 1f)),
            Origin = new Vector2(1f, 1f),
            Size = new Coord2(Vector2.Zero, new Vector2(0.34f, 0.5f)),
            TouchMode = TouchMode.None,
        };
        root.AddChild(updateChart);

        ui.OnRender += renderChart.Update;

        // ---- 自托管逻辑更新线程 ----
        // 框架不再提供更新节拍：UIModule 既没有 OnUpdate 也没有 UpdatePerSecond。
        // 「逻辑跑多快」是程序自己的策略，所以这里自己起一条线程，
        // 用 AppThread 的现成实现（累加目标时刻 + 粗睡/自旋 + 异常隔离）。
        //
        // 刻意让 updateChart 挂更新线程、renderChart 挂渲染线程：
        // 两条曲线各自反映一条时间线的健康度，混在一起就看不出是谁在拖。
        //
        // 但 updateChart 不再「每 tick 喂一个样本」：更新线程可能跑到 1kHz，
        // 而图表一帧只重建一次 —— 逐 tick 入缓冲会让绝大多数样本永远上不了屏，
        // 还把缓冲区撑得很大。这里按渲染帧取样，取「上一帧到这一帧之间的最大
        // 单拍耗时」：既保留尖峰，又让每根柱恰好对应一帧。
        long lastSampledFrame = -1;
        double sampledPeriodMax = 0;
        updateThread = new GameUpdateThread(
            period =>
            {
                // ---- ① 更新耗时：阻尼「单帧原始值」，而不是窗口平均 ----
                // 对原始值做平滑，短促的卡顿才不会被摊薄；尖峰直通保证它
                // 又不会被平滑吃掉。
                bool updateSpike =
                    period > SpikeThresholdMs && displayedUpdateMs < SpikeThresholdMs;
                displayedUpdateMs = updateSpike
                    ? period
                    : Damp(displayedUpdateMs, period, DampHalfLifeMs, period);

                // ---- ② FPS：先按窗口结算目标，再把显示值阻尼过去 ----
                long nowMs = Environment.TickCount64;

                if (nowMs - statsWindowStartMs >= StatsWindowMs)
                {
                    long frames = Interlocked.Read(ref renderFrames);
                    aimFps = (frames - statsWindowFrames) * 1000.0 / (nowMs - statsWindowStartMs);
                    statsWindowStartMs = nowMs;
                    statsWindowFrames = frames;
                }

                // 帧时钟的窗口平均会把单帧尖峰摊掉，所以判定尖峰要用原始值。
                double renderMs = Volatile.Read(ref lastRenderFrameMs);
                bool drawSpike =
                    displayedFps > 1000.0 / SpikeThresholdMs && renderMs > SpikeThresholdMs;

                displayedFps = drawSpike
                    ? 1000.0 / renderMs
                    : Damp(displayedFps, aimFps, DampHalfLifeMs, period);

                // ---- ③ 文本：限频 + 只有字符串真的变了才写 ----
                if (nowMs - lastTextUpdateMs >= MinTextUpdateMs)
                {
                    lastTextUpdateMs = nowMs;

                    string text =
                        $"{displayedFps:0}/{fpsTargetText}FPS\n"
                        + $"{displayedUpdateMs:0.000}/{updateTargetText}Ms";
                    if (!string.Equals(perfText.Text.Value, text, StringComparison.Ordinal))
                        perfText.Text = text;

                    // 音频会话在后台线程建：还没好（或无音频设备）时 Audio/Channel 可能是 null
                    var curAudio = audioSlot.Audio;
                    var curChannel = audioSlot.Channel;
                    string audioInfo;
                    if (curAudio == null || curChannel == null)
                    {
                        audioInfo = "（音频会话加载中…）";
                    }
                    else
                    {
                        string fmt(Func<int, float> getter) =>
                            string.Join("/", Enumerable.Range(0, curChannel.ChannelCount).Select(c => $"{getter(c):0.0}"));
                        string pluginState =
                            (lowPass != null ? "低通 " : "") + (delayPlugin != null ? "延迟" : "");
                        if (pluginState.Length == 0)
                            pluginState = "无";
                        audioInfo =
                            $"设备: {audioSlot.DeviceKey}\n"
                            + $"{curAudio.State}  {curAudio.Position.TotalSeconds:0.00}/{curAudio.Length.TotalSeconds:0.00}s  "
                            + $"循环:{(curAudio.Loop.Value ? "开" : "关")}  插件:{pluginState}\n"
                            + $"Audio dB: {fmt(c => curAudio.LevelsDb[c])}\n"
                            + $"Out  dB: {fmt(c => audioSlot.Output?.LevelsDb[c] ?? 0f)}";
                    }
                    if (!string.Equals(audioText.Text.Value, audioInfo, StringComparison.Ordinal))
                        audioText.Text = audioInfo;

                    // 采集电平表（文本条）与开关按钮颜色
                    captureButton.color = captureInput != null ? activeBackendColor : idleBackendColor;
                    loopbackButton.color = loopbackWanted ? activeBackendColor : idleBackendColor;
                    recordButton.color = recordStream != null ? activeBackendColor : idleBackendColor;
                    string captureInfo;
                    if (captureInput == null)
                    {
                        captureInfo = "采集：未开启";
                    }
                    else
                    {
                        static string MeterBar(float db)
                        {
                            int filled = (int)Math.Round(Math.Clamp((db + 60f) / 60f, 0f, 1f) * 12f);
                            return new string('█', filled) + new string('░', 12 - filled);
                        }

                        var lv = captureInput.LevelsDb;
                        string lines = string.Join(
                            "\n",
                            Enumerable.Range(0, lv.Count).Select(c => $"CH{c} {MeterBar(lv[c])} {lv[c]:0.0}dB")
                        );
                        string inPlugins =
                            (inputLowPass != null ? " 低通" : "") + (inputDelay != null ? " 延迟" : "");
                        if (inPlugins.Length == 0)
                            inPlugins = " 无";
                        captureInfo =
                            $"{captureInput.State}{(loopbackWanted ? "  回环:开" : "  回环:关")}"
                            + $"{(recordStream != null ? "  录制:开" : "")}  输入插件:{inPlugins}\n{lines}";
                    }
                    if (!string.Equals(captureText.Text.Value, captureInfo, StringComparison.Ordinal))
                        captureText.Text = captureInfo;
                }

                // 一帧一个样本：渲染帧号变了才把上一帧期间的最大单拍耗时推入。
                long sampledFrame = Interlocked.Read(ref renderFrames);
                if (sampledFrame != lastSampledFrame)
                {
                    // 第一次只记录基准，避免推入一个无意义的 0。
                    if (lastSampledFrame >= 0)
                        updateChart.Update(sampledPeriodMax);
                    lastSampledFrame = sampledFrame;
                    sampledPeriodMax = period;
                }
                else if (period > sampledPeriodMax)
                {
                    sampledPeriodMax = period;
                }
            },
            UpdatePerSecond
        )
        {
            // Interval 由 GameUpdateThread 构造器按 UpdatePerSecond 算好
            //（0 = 不限速 → Interval.Zero），这里不要再覆盖一遍。
            Priority = 150,
        };

        app.RegisterThreads([updateThread]);

        // ---- UIWindow 套娃演示 ----
        // 窗口本身只是父 UI 里的一个叶子控件；它的 Root 是独立的 UI 树，
        // 先渲染到交换链材质，再作为一张纹理合成回父级。
        if (useUIWindow)
        {
            var nestedWindow = new UIWindow(
                gpuModule.Device,
                rendererModule.ResourceLayout,
                "NestedDemo"
            )
            {
                Position = new Coord2(Vector2.Zero, new Vector2(0.72f, 0.5f)),
                Origin = new Vector2(0.5f, 0.5f),
                // 必须可命中：父 UI 的点击焦点系统只有命中窗口才会把键盘焦点交给它。
            };

            nestedWindowInfo = nestedWindow;
            nestedWindow.SyncToVerticalBlank = useVSync;
            ((IWindow)nestedWindow).Size = new Vector2(300f, 220f);

            nestedWindow.Root.AddChild(
                new UIBox
                {
                    Name = "nestedBg",
                    color = new RgbaFloat(0.10f, 0.12f, 0.20f, 1f),
                    Size = new Coord2(Vector2.Zero, Vector2.One),
                    TouchMode = TouchMode.None,
                }
            );
            nestedWindow.Root.AddChild(
                new UIText()
                {
                    Name = "nestedTitle",
                    FontId = Fonts,
                    FontSize = 24,
                    color = new RgbaFloat(0.6f, 0.9f, 1f, 1f),
                    Text = "Nested UIWindow",
                    Position = new Coord2(new Vector2(14, 10), Vector2.Zero),
                    Size = new Coord2(new Vector2(272, 40), Vector2.Zero),
                    TouchMode = TouchMode.None,
                }
            );
            var nestedBlock = new UIBox
            {
                Name = "nestedBlock",
                color = new RgbaFloat(0.25f, 0.75f, 1f, 1f),
                Position = new Coord2(new Vector2(14, 60), Vector2.Zero),
                Size = new Coord2(new Vector2(80, 80), Vector2.Zero),
                Anchor = new Vector2(0.5f, 0.5f),
                TouchMode = TouchMode.None,
            };
            nestedBlockInfo = nestedBlock;
            nestedWindow.Root.AddChild(nestedBlock);
            nestedWindow.Root.AddChild(
                new UIText()
                {
                    Name = "nestedHint",
                    FontId = Fonts,
                    FontSize = 18,
                    Text = "独立 Root\n输入/焦点已接通",
                    Position = new Coord2(new Vector2(110, 64), Vector2.Zero),
                    Size = new Coord2(new Vector2(170, 70), Vector2.Zero),
                    TouchMode = TouchMode.None,
                }
            );
            var nestedInput = new UIInput()
            {
                Name = "nestedInput",
                FontId = Fonts,
                FontSize = 18,
                Text = "点击这里输入",
                Hint = "nested input...",
                CursorWidth = 1.2f,
                Position = new Coord2(new Vector2(14, 150), Vector2.Zero),
                Size = new Coord2(new Vector2(272, 56), Vector2.Zero),
            };
            nestedInputInfo = nestedInput;
            nestedWindow.Root.AddChild(nestedInput);

            root.AddChild(nestedWindow);
            Log.Info("[SimpleGame] UIWindow demo enabled for NestedDemo.");
        }

        // 鼠标位置：父 UI 坐标；指针在嵌套窗口里时再附上窗口逻辑坐标。
        double mouseInfoAccum = 0;
        ui.OnRender += dt =>
        {
            mouseInfoAccum += dt;
            if (mouseInfoAccum < 100)
                return;
            mouseInfoAccum = 0;

            Vector2 p = ui.Input.CursorPosition;
            var nested = nestedWindowInfo?.PointerLocal;
            mouseText.Text = nested is { } n
                ? $"Mouse {p.X:0},{p.Y:0} | nested {n.X:0},{n.Y:0}"
                : $"Mouse {p.X:0},{p.Y:0}";
        };

        if (useUIWindow && useVSync)
        {
            double vsyncLogAccum = 0;
            long lastRendered = 0;
            ui.OnRender += dt =>
            {
                vsyncLogAccum += dt;
                if (vsyncLogAccum < 1000)
                    return;
                vsyncLogAccum = 0;

                long total = nestedWindowInfo?.RenderedFrameCount ?? 0;
                Log.Info($"[UIWindow] vsync render rate = {total - lastRendered}/s");
                lastRendered = total;
            };
        }

        // ---- 触摸点可视化：动态增删子控件 ----
        var touchLayer = new UIContainer
        {
            Name = "TouchLayer",
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(Vector2.Zero, Vector2.One),
            TouchMode = TouchMode.None,
        };
        root.AddChild(touchLayer);

        // ---- 自绘光标 ----
        // 相对鼠标模式下，窗口光标被后端固定，真实位置只能靠增量累加得到
        // （InputManager 已经做了这件事，Mouse.Position 就是累加后的 UI 空间坐标）。
        // 所以必须自己画一个跟随光标的东西，否则“指针在哪”完全不可见。
        var cursor = new UIImage()
        {
            Name = "Cursor",
            TextureId = "cursor",
            Size = new Coord2(new Vector2(28), Vector2.Zero),
            Origin = new Vector2(0.5f, 0.5f),
            TouchMode = TouchMode.None,
        };
        root.AddChild(cursor);

        var touchDots = new Dictionary<ulong, UICircle>();

        // ⚠️ 触摸回调跑在事件线程，而容器树归渲染线程所有 ——
        // 直接 AddChild / Dispose 会炸「Collection was modified」。
        // 所以这里只记录“待处理变更”，由 OnRender（渲染线程）消费。
        var pendingTouches = new List<(bool Down, ulong Id, Vector2 Position)>();

        ui.Input.FingerDown += f =>
        {
            lock (pendingTouches)
                pendingTouches.Add((true, f.Id, f.Finger.Position));
        };

        ui.Input.FingerMove += f =>
        {
            lock (pendingTouches)
                pendingTouches.Add((true, f.Id, f.Finger.Position));
        };

        ui.Input.FingerUp += f =>
        {
            lock (pendingTouches)
                pendingTouches.Add((false, f.Id, default));
        };

        void ApplyTouches()
        {
            List<(bool Down, ulong Id, Vector2 Position)> batch;
            lock (pendingTouches)
            {
                if (pendingTouches.Count == 0)
                    return;
                batch = [.. pendingTouches];
                pendingTouches.Clear();
            }

            foreach (var (down, id, position) in batch)
            {
                if (!down)
                {
                    if (touchDots.Remove(id, out var dead))
                        dead.Dispose();
                    continue;
                }

                // 与光标同理：触摸点是 UI 空间坐标，写进 Position 前要换算到布局空间。
                Vector2 dotPos = touchLayer.ToLayout(position);

                if (touchDots.TryGetValue(id, out var dot))
                {
                    dot.Position = new Coord2(dotPos, Vector2.Zero);
                    continue;
                }

                dot = new UICircle
                {
                    Name = $"finger{id}",
                    color = new RgbaFloat(1f, 1f, 1f, 0.5f),
                    Size = new Coord2(new Vector2(48), Vector2.Zero),
                    Origin = new Vector2(0.5f, 0.5f),
                    Position = new Coord2(dotPos, Vector2.Zero),
                    TouchMode = TouchMode.None,
                };

                touchDots[id] = dot;
                touchLayer.AddChild(dot);
            }
        }

        // ---- 滚轮缩放：输入线程只累计，改 Scale 必须在渲染线程（UI 树归渲染线程） ----
        const float MinScale = 0.05f;
        const float ZoomStep = 1.1f;
        object zoomLock = new();
        float pendingZoom = 0f;
        bool zoomReset = false;

        // 平滑缩放：把“目标速度”设成 (目标 - 当前) × 摩擦，
        // 指数减速正好让 Scale 平滑趋近目标，而不是每个滚轮刻度瞬间跳变。
        // 连续滚轮只更新目标，动画会自然接上。
        var zoomScale = new InertialValue { Friction = 14.0, MinimumVelocity = 0.002 };
        zoomScale.Value = root.Scale.Value;
        float zoomTarget = (float)zoomScale.Value;

        void AimZoom(float target)
        {
            zoomTarget = MathF.Max(target, MinScale);

            double current = zoomScale.Value;
            zoomScale.Velocity = (zoomTarget - current) * zoomScale.Friction;
        }

        ui.Input.MouseWheel += mouse =>
        {
            float delta = mouse.WheelDelta.Y;
            if (delta == 0f)
                return;

            lock (zoomLock)
                pendingZoom += delta;
        };

        ui.Input.KeyDown += keyCode =>
        {
            // 输入框聚焦时 S 是普通字符，不要重置缩放。
            if (UIInput.FocusedInput != null || keyCode != KeyCode.S)
                return;

            lock (zoomLock)
            {
                pendingZoom = 0f;
                zoomReset = true;
            }
        };

        // ---- 每帧（渲染线程）：消费触摸变更 + 光标跟随 + 旋转 ----
        ui.OnRender += _ =>
        {
            ApplyTouches();

            // ---- 滚轮缩放 ----
            float zoom;
            bool reset;
            lock (zoomLock)
            {
                zoom = pendingZoom;
                pendingZoom = 0f;
                reset = zoomReset;
                zoomReset = false;
            }

            if (reset)
            {
                AimZoom(1f);
            }
            else if (zoom != 0f && root.GetWidgetAt(ui.Input.Mouse.Position) == null)
            {
                // 命中 null = 指针落在背景/装饰层上（背景、图表、文字都是
                // TouchMode.None，不参与命中）；落在输入框等可交互控件上时不缩放。
                // 指数步进：一格滚轮 ×1.1，触控板的细碎增量也能平滑生效。
                AimZoom(zoomTarget * MathF.Pow(ZoomStep, zoom));
            }

            // 把平滑值落到根容器；没有变化时不写，避免无谓的重新布局。
            float smoothScale = (float)zoomScale.Value;
            if (MathF.Abs(root.Scale.Value - smoothScale) > 1e-6f)
                root.Scale.SetValue(smoothScale);

            if (cursor.Visible.Value != ui.EnableMouseRelative)
                cursor.Visible = ui.EnableMouseRelative;

            if (ui.EnableMouseRelative)
            {
                // 指针是 UI 空间坐标（窗口坐标 × UIModule.Scale），而 Position.offset
                // 是「未缩放布局空间」—— 子项的 rect 会在布局最后乘上容器的 Scale。
                // 所以必须先反解一次，否则 Scale<1 时光标只会走到右下角 80% 的位置。
                cursor.Position = new Coord2(root.ToLayout(ui.Input.Mouse.Position), Vector2.Zero);
            }

            float r = (float)sw.ElapsedSeconds % SpinnerBoxSpeed * 360f / SpinnerBoxSpeed;
            spinnerGroup.Rotation.SetValue(r);

            // 材质参数演示：Tint 固定、Time 每帧推进。
            // SetUniforms 只标脏，真正的 GPU 上传发生在渲染线程下一次重渲。
            if (spinnerGroup is ShaderContainer shaderBox)
            {
                Span<byte> uniforms = stackalloc byte[shaderBox.MaterialUniformSizeInBytes];
                uniforms.Clear();
                Span<float> floats = MemoryMarshal.Cast<byte, float>(uniforms);
                floats[0] = 1.08f;
                floats[1] = 0.98f;
                floats[2] = 0.85f;
                floats[3] = 1f;
                floats[4] = (float)sw.ElapsedSeconds;
                shaderBox.SetUniforms(uniforms);
            }
        };

        // 相对鼠标模式：交给 InputManager 做增量累加与钳制，
        // 光标用上面那个 UIImage 自绘。
        ui.EnableMouseRelative = !noRelativeMouse;
        ui.MouseSpeedScale = 1f;

        ui.Scale = 1f;
    }

    /// <summary>
    /// 扫描程序集里的 <c>assets/*</c> 资产：
    /// png → Image，ttf/otf → Font（登记「family name → 资源 id」别名），
    /// mp3/wav/ogg/flac → Audio。
    /// </summary>
    /// <summary>
    /// 音频演示会话的「槽」：切后端/切设备是在<b>后台线程</b>上建好新会话再换上去的，
    /// 所以引用要用 volatile 字段读写（其它线程可能同时在读）。
    /// </summary>
    private sealed class SessionSlot
    {
        private volatile AudioDemoSession current;

        public AudioDemoSession Current
        {
            get => current;
            set => current = value;
        }

        // 便捷转发（会话还没建好时为 null，调用方照常判空）
        public IAudioSystem System => current?.System;
        public IAudioOutput Output => current?.Output;
        public IAudioGroup Group => current?.Group;
        public IAudioChannel Channel => current?.Channel;
        public IAudio Audio => current?.Audio;
        public string DeviceKey => current?.DeviceKey ?? string.Empty;
    }

    /// <summary>
    /// 音频演示会话：<b>音频环境从 UIContext 来</b>（<see cref="IAudioPlaybackContext"/>，
    /// 由 AudioModule 挂上：系统 + 输出 + 组都归它），这里只额外持有本次演示用的
    /// 通道与播放实例。
    /// </summary>
    private sealed class AudioDemoSession : IDisposable
    {
        public IAudioPlaybackContext Context;
        public IAudioSystem System => Context.System;
        public IAudioOutput Output => Context.Output;
        public IAudioGroup Group => Context.Group;
        public IAudioChannel Channel;
        public IAudio Audio;

        /// <summary>会话使用的设备 ID 串（多个以逗号分隔）。</summary>
        public string DeviceKey => (Context as AudioPlaybackContext)?.DeviceKey ?? string.Empty;

        public void Dispose()
        {
            Audio?.Dispose();
            Channel?.Dispose();
            // Context（系统 / 设备 / 输出 / 组）归 AudioModule 所有，不在这里释放
        }
    }

    /// <summary>
    /// 用 UIContext 里的音频环境（<see cref="IAudioPlaybackContext"/>）建一套演示会话：
    /// 环境（系统 / 设备 / 输出 / 组）由 AudioModule 提供，这里只用它建通道与播放实例。
    /// </summary>
    private static AudioDemoSession CreateAudioSession(
        byte[] audioBytes,
        IAudioPlaybackContext context,
        bool wasPlaying,
        bool loop,
        TimeSpan position
    )
    {
        var session = new AudioDemoSession { Context = context };
        try
        {
            if (!context.Available)
            {
                var reason = (context as AudioPlaybackContext)?.UnavailableReason;
                throw new InvalidOperationException(
                    "音频环境不可用" + (string.IsNullOrEmpty(reason) ? "。" : "：" + reason)
                );
            }

            var system = context.System;
            var channel = system.CreateChannel(new MemoryStream(audioBytes));
            var audio = channel.CreateAudio(context.Output, context.Group);
            audio.Loop.SetValue(loop);
            // 位置无条件恢复（暂停态切换会话时也要停在原位置），仅播放状态不同。
            audio.Position = position;
            if (wasPlaying)
                audio.Play();

            Log.Info(
                $"[SimpleGame] 音频会话（UIContext）：后端={(system as MiniaudioAudioSystem)?.BackendName ?? "?"} "
                    + $"设备={session.DeviceKey} 时长={channel.Length.TotalSeconds:0.00}s"
            );

            session.Channel = channel;
            session.Audio = audio;
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>从 UI 根的 Context 取音频环境（取不到时退回 AudioModule 持有的那一份）。</summary>
    private static IAudioPlaybackContext GetAudioContext(UIModule ui)
    {
        if (ui?.Root != null && ui.Root.Context.TryGet<IAudioPlaybackContext>(out var ctx) && ctx != null)
            return ctx;
        return audioModule.Playback;
    }

    private static void AutoLoadAssets(ResourceManager res, Assembly assembly)
    {
        var assets = assembly
            .GetManifestResourceNames()
            .Where(n => n.StartsWith("SimpleGame.assets.", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal);

        var families = new List<string>();
        var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var asset in assets)
        {
            const string prefix = "SimpleGame.assets.";
            string file = asset[prefix.Length..];
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not ".png" and not ".ttf" and not ".otf" and not ".mp3" and not ".wav" and not ".ogg" and not ".flac")
                continue;

            string id = Path.GetFileNameWithoutExtension(file);

            using var raw = assembly.GetManifestResourceStream(asset);
            if (raw == null)
                continue;

            if (ext is ".mp3" or ".wav" or ".ogg" or ".flac")
            {
                res.Create("Audio", id, raw).GetAwaiter().GetResult();
                res.GetResource<IAudioChannel>(id).GetAwaiter().GetResult();
                Log.Debug($"[Assets] audio '{id}' <- {asset}");
                continue;
            }

            if (ext == ".png")
            {
                res.Create("Image", id, ConvertImageStream(raw)).GetAwaiter().GetResult();
                res.GetResource<ResourceSetArg>(id).GetAwaiter().GetResult();
                Log.Debug($"[Assets] image '{id}' <- {asset}");
                continue;
            }

            using var buffer = new MemoryStream();
            raw.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();

            string family;
            using (var data = SKData.CreateCopy(bytes))
            using (var typeface = SKTypeface.FromData(data))
                family = typeface?.FamilyName ?? string.Empty;

            if (string.IsNullOrWhiteSpace(family) || !seenFamilies.Add(family))
            {
                Log.Warning($"[Assets] skip font '{asset}' (family='{family}' already loaded)");
                continue;
            }

            res.Create("Font", id, new MemoryStream(bytes)).GetAwaiter().GetResult();
            res.GetResource<Font>(id).GetAwaiter().GetResult();
            res.AddAlias(family, id);

            families.Add(family);
            Log.Debug($"[Assets] font '{family}' <- {asset} (resource id '{id}')");
        }

        // 常用字体排前面；其余（含 emoji）随后补上。
        string[] preferred = ["Gen Jyuu Gothic", "Noto Sans SC", "Cascadia Mono", "SN Pro"];
        Fonts.Clear();

        foreach (var family in preferred)
        {
            if (families.Contains(family, StringComparer.OrdinalIgnoreCase))
                Fonts.Add(family);
        }

        foreach (var family in families)
        {
            if (!Fonts.Contains(family, StringComparer.OrdinalIgnoreCase))
                Fonts.Add(family);
        }

        Log.Info($"[Assets] fonts: {string.Join(", ", Fonts.Select(f => $"'{f}'"))}");
    }

    public static Stream ConvertImageStream(Stream img)
    {
        var imgR = ImageResult.FromStream(img, ColorComponents.RedGreenBlueAlpha);
        TextureResourceStreamInfo info = new()
        {
            Format = (ushort)PixelFormat.R8G8B8A8UNorm,
            Width = (uint)imgR.Width,
            Height = (uint)imgR.Height,
            ArrayLayers = 1,
        };
        MemoryStream stream = new();
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(
            buf,
            (ushort)Unsafe.SizeOf<TextureResourceStreamInfo>()
        );
        stream.Write(buf);

        buf = stackalloc byte[Unsafe.SizeOf<TextureResourceStreamInfo>()];
        MemoryMarshal.Write(buf, in info);
        stream.Write(buf);
        stream.Write(imgR.Data);

        // 必须归位：MemoryStream 写完停在末尾，直接交出去会让读取方读到 0 字节。
        stream.Position = 0;
        return stream;
    }
}

/// <summary>
/// 视频状态条：每帧从 <see cref="IVideo"/> 读状态并刷新文本（渲染线程 OnComposing）。
/// </summary>
internal sealed class VideoStateTicker : UIContainer
{
    private readonly UIText text;
    private readonly VideoPlayer player;

    public VideoStateTicker(UIText text, VideoPlayer player)
    {
        this.text = text;
        this.player = player;
        Name = "VideoStateTicker";
        Position = new Coord2(Vector2.Zero, Vector2.Zero);
        Size = new Coord2(Vector2.Zero, Vector2.Zero);
        TouchMode = TouchMode.None;
    }

    protected override void OnComposing(Vector2 size, float scale)
    {
        var video = player.Video;
        var info = video?.Info;
        if (video == null || info == null)
        {
            text.Text = "（视频资源加载中…）";
            return;
        }
        string tracks =
            info.AudioTrackCount > 1 ? $"  音轨 {player.AudioTrack + 1}/{info.AudioTrackCount}" : "";
        text.Text =
            $"状态 {video.State}  位置 {video.Position.Value.TotalSeconds:0.00}s / "
            + $"{(info.HasKnownDuration ? $"{player.Duration.TotalSeconds:0.00}s" : "?")}  "
            + $"帧率 {info.FrameRate:0.#}  尺寸 {info.Width}x{info.Height}  码率 {info.Bitrate / 1000}k"
            + tracks;
    }
}
