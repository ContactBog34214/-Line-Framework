using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Graphics;
using Line.Framework.IO;
using Line.Framework.Resource.Graphic;
using Line.Framework.Sandbox;
using Line.Framework.Types;
using Line.Framework.UI;
using StbImageSharp;
using Stopwatch = Line.Framework.Types.Stopwatch;
#pragma warning disable CS8618

namespace SimpleGame;

public static class SimpleGameMain
{
    // ---- 装配体 ----
    //
    // 全部是模块，不再有 WindowType 那种「窗口 + 循环 + 资源 + UI 根」综合体。
    // 每个模块只做一件事，挂载顺序即依赖顺序：
    //   Window（窗口 + 事件泵）→ GPU（设备 + 交换链）→ UI（输入 + 坐标 + 根）
    //   → Renderer（合成 + 绘制）→ Resource（资产）
    static Application app;
    static SDL3WindowModule windowModule;
    static SDL3GPUModule gpuModule;
    static UIModule ui;
    static UIRendererModule rendererModule;
    static ResourceModule resourceModule;

    static Localization Localization;
    static readonly Stopwatch sw = new();
    static readonly float SpinnerBoxSpeed = 3.5f;
    static readonly float SpinnerBoxSize = 400;
    private static Font font;
    static readonly List<string> Fonts = ["GenJyuuGothic", "Noto"];
    static UIWidget Background;
    private static UISandbox sbSession;

    public static Font Font
    {
        get => font;
        set => font = value;
    }

    public static async Task Main(string[] args)
    {
        sw.Start();
        Log.SetMinLevel(LogLevel.Debug);
        Log.EnableConsole(true);
        Log.SetLogFile(null);
        Log.Info("Welcome to -Line-Framework");
        Log.Debug($"Args: {string.Join(";", args)}");

        var assembly = Assembly.GetExecutingAssembly();
        Localization = new();
        Localization.SetLanguage("en_us", "{\"SimpleGame.Title\":\"-Line-Framwork {0}\"}");

        foreach (var name in assembly.GetManifestResourceNames())
            Log.Debug($"Asset:{name}");

        // autoRun: true —— 由 Application 自己的专用循环线程驱动全部节拍。
        app = new(autoRun: true) { Name = "SimpleGame", AppModules = [] };

        // 线程等待档位：决定「离目标还有多久就停止睡眠、开始自旋」。
        //   Immediate  = 7ms 内自旋（最准，最费 CPU）
        //   Standard   = 2ms 内自旋（默认）
        //   PowerSaving= 从不自旋（最省电，精度受内核定时器粒度限制）
        // 这个示例是动画驱动 + 高帧率，用 Immediate 能看出差别。
        app.ThreadWaitMode = args.Contains("--powerSaving")
            ? ThreadWaitMode.PowerSaving
            : ThreadWaitMode.Immediate;

        // ---- 1. 窗口 ----
        // MultiThreadPumpEvents 留 null = 自动选：X11 用独占线程，
        // Wayland / 其他平台走 Application 循环线程。
        // 用 --multiThreadPump 强制开、--singleThreadPump 强制关。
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
            MultiThreadPumpEvents = args.Contains("--multiThreadPump")
                ? true
                : args.Contains("--singleThreadPump")
                    ? false
                    : null,
            // 事件泵轮询间隔（仅独占模式下有效）。1ms 是默认值；
            // 调大会直接增加输入延迟，调小不会更快（内核定时器粒度所限）。
            EventPumpInterval = TimeSpan.FromMilliseconds(1),
        };

        // ---- 2. 图形设备 + 主交换链 ----
        gpuModule = new SDL3GPUModule { Backend = GraphicBackend.Vulkan };

        // ---- 3. UI 宿主：输入 / 缩放 / UI 根 / 逐帧节拍 ----
        ui = new UIModule();

        // ---- 4. 合成 + 绘制 ----
        // UI 是动画驱动的，帧率越高越顺，
        // 但不限速会让 GPU 空转（这个示例没有 vsync 依赖）。
        rendererModule = new UIRendererModule { FramePerSecond = 1000 };

        // ---- 5. 资产 ----
        resourceModule = new ResourceModule();

        // 顺序即依赖：后挂的可以取前面的。
        app.AddModule(windowModule);
        app.AddModule(gpuModule);
        app.AddModule(ui);
        app.AddModule(rendererModule);
        app.AddModule(resourceModule);

        // ---- 以下全部在应用线程上执行 ----
        //
        // 窗口图标、纹理上传、UI 控件构建里都可能触碰 SDL GPU / 视频子系统，
        // 而它们要求「所有调用同一条线程」（否则静默写坏堆 → 134）。
        // Application.Invoke 会把这段整体搬到应用线程上同步跑完。
        app.Invoke(
            () =>
            {
                // 图标必须在窗口创建之后设置。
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

        // 每个资源单独投递一次，这样心跳日志能指出「停在哪一个资源上」。
        // 合成一次投递也行，但装配期动辄十几秒，出问题时就查不出是哪一步。
        var res = resourceModule.Resource;
        var steps = new (string Type, string Id, string Asset)[]
        {
            ("Font", "Mono", "SimpleGame.assets.CascadiaMono.ttf"),
            ("Font", "GenJyuuGothic", "SimpleGame.assets.GenJyuuGothic-Normal-2.ttf"),
            ("Font", "Noto", "SimpleGame.assets.NotoSansSC.ttf"),
            ("Image", "Icon", "SimpleGame.assets.-L-F.png"),
            ("Image", "Cursor", "SimpleGame.assets.cursor.png"),
        };

        foreach (var (type, id, asset) in steps)
        {
            app.Invoke(
                () =>
                {
                    // 图片要先转成 LTX v1 流，字体直接给原始流。
                    Stream? stream = asset.EndsWith(".png")
                        ? ConvertImageStream(assembly.GetManifestResourceStream(asset))
                        : assembly.GetManifestResourceStream(asset);

                    res.Create(type, id, stream).GetAwaiter().GetResult();
                },
                $"load resource {type}/{id}"
            );

            if (type == "Font")
                app.Invoke(
                    () => Font = res.GetResource<Font>(id).GetAwaiter().GetResult(),
                    $"fetch font {id}"
                );
        }

        Log.Debug("Loaded Font / Image");

        BuildUI();

        // 焦点变化时切 vsync。必须走 RequestVSync（延迟合并）而不是直接赋值：
        // Vulkan 每次切换都要 vkDeviceWaitIdle + 重建整条交换链，
        // alt-tab 抖动会连发几十次，足以让 PipeWire 音频线程 xrun。
        // 延迟不对称是有意的：回前台要尽快恢复低延迟，离开前台不着急。
        windowModule.Window.FocusGained += () => gpuModule.RequestVSync(false, 200);
        windowModule.Window.FocusLost += () => gpuModule.RequestVSync(true, 500);

        // 关窗请求只置标志 —— 真正的 Dispose 留给主循环之后做，
        // 否则会在事件线程上拆掉正在被渲染线程使用的交换链。
        bool quit = false;
        windowModule.Window.CloseRequested += () => quit = true;

        while (!quit && (windowModule.Window?.Exists ?? false))
        {
            await Task.Delay(10);
        }

        app.Dispose();
    }

    /// <summary>
    /// 构建 UI 场景。
    /// <para>
    /// <b>整体跑在应用线程上</b>（<see cref="Application.Invoke"/>）：
    /// <c>UIText</c> / <c>UIInput</c> 构造时会按需上传字形纹理，
    /// 那是 SDL GPU 调用，必须与渲染同线程。
    /// </para>
    /// </summary>
    static void BuildUI()
    {
        var res = resourceModule.Resource;

        app.Invoke(
            () =>
            {
                sbSession = new UISandbox
                {
                    Name = "Background",
                    Size = new Coord2(new(), new(1, 1)),
                    Parent = ui.Root,
                    Position = new Coord2(new(), new(0)),
                    Anchor = new Vector2(0),
                    Compositor = new Compositor(),
                };

                Background = new UIBox()
                {
                    Name = "bg",
                    Size = new Coord2(new(), new(1)),
                    Position = new Coord2(new(), new(0.5f)),
                    Anchor = new Vector2(0.5f),
                    Parent = ui.Root,
                };

                var spinnerBox = new UIBox
                {
                    Name = "SpinnerBox",
                    Position = new Coord2(new(), new(0.5f)),
                    Size = new Coord2(new(SpinnerBoxSize), new()),
                    Anchor = new Vector2(0.5f),
                    color = new(153f / 255f, 153f / 255f, 1, 1),
                    Parent = Background,
                    TouchMode = TouchModes.All,
                    Index = 0,
                    Opacity = 1f,
                };
                var image = new UIImage(res)
                {
                    Name = "SpinnerImage",
                    Position = new Coord2(new(), new(0.5f)),
                    Size = new Coord2(new(), new(1)),
                    Anchor = new Vector2(0.5f),
                    Parent = spinnerBox,
                    TextureId = "Icon",
                    TouchMode = TouchModes.None,
                    Index = 10,
                    Opacity = 1f,
                };

                var cs = new UIImage(res)
                {
                    Name = "Cursor",
                    Position = new Coord2(new(), new()),
                    Size = new Coord2(new(32), new()),
                    Anchor = new Vector2(0.5f),
                    Parent = Background,
                    TextureId = "Cursor",
                    Index = 32767,
                    TouchMode = TouchModes.None,
                };

                var title = new UIText(res)
                {
                    Name = "Title",
                    Position = new Coord2(new(0, 100), new(0.5f, 0)),
                    Anchor = new Vector2(0.5f),
                    Parent = Background,
                    color = new RgbaFloat(105f / 255f, 110f / 255f, 1f, 1f),
                    FontId = Fonts,
                    XAlignment = Alignment.Center,
                    YAlignment = Alignment.Right,
                    Text = Localization.Get("SimpleGame.Title", ["Example"]),
                    Index = 1,
                    FontSize = 100,
                    AutoBreakLine = false,
                };
                title.Size = new Coord2(title.GetTextSize(title.Text) / new Vector2(1, 1), new());

                FPSPrinter();
                Performance();

                var input = new UIInput(res)
                {
                    Name = "Input",
                    Position = new Coord2(new(0, -120), new(0.5f, 1)),
                    Size = new Coord2(new(600, 200), new()),
                    Anchor = new Vector2(0.5f),
                    Parent = Background,
                    Index = 100,
                    FontId = Fonts,
                    CursorColor = new(1f, 1f, 1f, 0.5f),
                    FontSize = 100,
                    Text = "使用字体列表为 Mono,Font\n测试字体回退功能\n1\n2",
                    Offset = new(0),
                };

                VisualTouch();

                // 自绘光标跟随鼠标。位置来自事件流驱动的位置（相对模式下是累加值），
                // 不是每帧轮询 —— 轮询用的是 SDL3 专用 API，换窗口实现后恒 0。
                ui.OnUpdate += (_) =>
                {
                    cs.Position = new Coord2(ui.Input.Mouse.Position, new());
                };

                ui.OnRender += (_) =>
                {
                    float r = (float)sw.ElapsedSeconds % SpinnerBoxSpeed * 360f / SpinnerBoxSpeed;
                    spinnerBox.Rotation = r;
                    image.Rotation = r;
                };

                ui.EnableMouseRelative = true;
                ui.MouseSpeedScale = 1;
                cs.Visible = ui.EnableMouseRelative;

                ui.Scale = 1.5f;
                ui.UpdatePerSecond = 960;

                bool enableMipmap = true;
                ui.Input.KeyDown += async k =>
                {
                    if (k == KeyCode.M)
                    {
                        enableMipmap = !enableMipmap;
                        // 必须用 GetResourceObject 取资源对象本身：
                        // GetResource<RResourceSet> 取的是「使用句柄」（ResourceSetArg），
                        // 强转成 RResourceSet 会抛 InvalidCastException。
                        foreach (var i in res.GetAllResourceId())
                        {
                            if (res.GetResourceObject(i) is not RResourceSet t)
                                continue;
                            await t.Release();
                            t.EnableMipmap = enableMipmap;
                        }
                        Log.Debug($"{(enableMipmap ? "Enabled" : "Disabled")} Mipmap");
                    }
                };
            },
            "build UI"
        );
    }

    static string GenerateTestData(int repeatCount)
    {
        var lines = new[]
        {
            "Hello, this is a test string for compression algorithms.",
            "It contains repeated sentences to achieve high compression ratio.",
            "You can modify the content or repeat count to suit your test.",
            "Brotli, GZip, and LZMA all perform well on such data.",
            "The quick brown fox jumps over the lazy dog.",
        };
        var sb = new StringBuilder();
        for (int i = 0; i < repeatCount; i++)
        {
            foreach (var line in lines)
                sb.AppendLine(line);
        }
        return sb.ToString();
    }

    static void FPSPrinter()
    {
        var perText = new UIText(resourceModule.Resource)
        {
            Name = "PerfText",
            Position = new Coord2(new(), new(1)),
            Anchor = new Vector2(1),
            Parent = ui.Root,
            XAlignment = Alignment.Right,
            YAlignment = Alignment.Right,
            color = new RgbaFloat(0f, 0f, 1f, 1f),
            FontId = Fonts,
            Index = 0,
            FontSize = 40,
        };

        float Renderfps = 0;
        float UpdateMs = 0;
        float Rf = 0;
        ui.OnRender += (b) =>
        {
            Rf = 1000f / (float)b;
        };
        ui.OnUpdate += (b) =>
        {
            UpdateMs += ((float)b - UpdateMs) / 200f;
            Renderfps += (Rf - Renderfps) / 200f;
            perText.Text =
                $"{(int)Renderfps}/{(int)rendererModule.FramePerSecond}FPS\n"
                + $"{(int)(UpdateMs * 100f) / 100f}/{(int)(1000f / ui.UpdatePerSecond * 100f) / 100f}Ms";
            perText.Size = new Coord2(perText.GetTextSize(perText.Text), new());
        };
    }

    static void PerTest(uint num, UIWidget root)
    {
        for (int i = 0; i < num; i++)
        {
            _ = new UIInput(resourceModule.Resource)
            {
                Name = "Input",
                Position = new Coord2(new(0, -120), new(0.5f, 1)),
                Size = new Coord2(new(600, 200), new()),
                Anchor = new Vector2(0.5f),
                Parent = Background,
                Index = 100,
                FontId = Fonts,
                CursorColor = new(1f, 1f, 1f, 0.5f),
                FontSize = 100,
                Text = "使用字体列表为 Mono,Font\n测试字体回退功能\n1\n2",
                Offset = new(0),
            };
        }
    }

    static void Performance()
    {
        List<string> mono = ["Mono"];
        PerformanceChart renderChart = new(resourceModule.Resource)
        {
            Name = "renderChart",
            Size = new Coord2(new(), new(0.35f, 1f)),
            Position = new Coord2(new(), new(1, 1)),
            Anchor = new Vector2(1),
            Index = 256,
            Parent = Background,
            Num = 100,
            BufferSize = 65536 * 16L,
            MarkFontId = mono,
            MarkPrefix = (d) => $"{d}ms",
            Multiple = 5,
            TouchMode = TouchModes.None,
        };
        ui.OnRender += renderChart.Update;
        PerformanceChart updateChart = new(resourceModule.Resource)
        {
            Name = "updateChart",
            Size = new Coord2(new(), new(0.35f, 1f)),
            Position = new Coord2(new(), new(0, 1)),
            Anchor = new Vector2(0, 1),
            Index = 256,
            Parent = Background,
            Num = 100,
            BufferSize = 65536 * 16L,
            MarkFontId = mono,
            MarkPrefix = (d) => $"{d}ms",
            TouchMode = TouchModes.None,
            Multiple = 5,
        };
        ui.OnUpdate += updateChart.Update;
    }

    static void VisualTouch()
    {
        var TouchC = new UIBox()
        {
            Name = "TouchC",
            Size = new Coord2(new(), new(1)),
            Parent = ui.Root,
            Index = 1000,
            color = new(0, 0, 0, 0),
            TouchMode = TouchModes.None,
        };

        ui.Input.FingerDown += (a) =>
        {
            _ = new UICircle()
            {
                Name = $"{a.Id}",
                Position = new Coord2(a.Finger.Position, new()),
                Size = new Coord2(new(25, 25), new()),
                Anchor = new Vector2(0.5f),
                Parent = TouchC,
                Index = a.Id,
                color = new(1f, 1f, 1f, 0.5f),
            };
        };
        ui.Input.FingerMove += (a) =>
        {
            var tg = TouchC.FindChildren($"{a.Id}");
            if (tg.Count > 0 && tg[0] is UICircle b)
            {
                b.Position = new Coord2(a.Finger.Position, new());
            }
        };
        ui.Input.FingerUp += (a) =>
        {
            var tg = TouchC.FindChildren($"{a.Id}");
            if (tg.Count > 0 && tg[0] is UICircle b)
            {
                b.Dispose();
            }
        };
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

        // 必须归位：MemoryStream 写完停在末尾，直接交出去会让读取方
        // 读到 0 字节（表现为「icon stream too short」/ 资源加载失败）。
        stream.Position = 0;
        return stream;
    }
}
