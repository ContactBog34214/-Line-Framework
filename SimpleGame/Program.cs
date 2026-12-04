using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
using Line.Framework.Types;
using Line.Framework.UI;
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
    static Application app;
    static SDL3WindowModule windowModule;
    static SDL3GPUModule gpuModule;
    static UIModule ui;
    static UIRendererModule rendererModule;
    static ResourceModule resourceModule;

    static readonly Stopwatch sw = new();
    static readonly float SpinnerBoxSpeed = 3.5f;
    static readonly float SpinnerBoxSize = 400;

    static readonly List<string> Fonts = ["GenJyuuGothic", "Noto"];

    public static async Task Main(string[] args)
    {
        sw.Start();
        Log.SetMinLevel(LogLevel.Debug);
        Log.EnableConsole(true);
        Log.SetLogFile(null);
        Log.Info("Welcome to -Line-Framework");

        var assembly = Assembly.GetExecutingAssembly();

        app = new(autoRun: true) { Name = "SimpleGame", AppModules = [] };
        app.ThreadWaitMode = args.Contains("--powerSaving")
            ? ThreadWaitMode.PowerSaving
            : ThreadWaitMode.Immediate;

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
            EventPumpInterval = TimeSpan.FromMilliseconds(1),
        };

        // ---- 2. 图形设备 + 主交换链 ----
        gpuModule = new SDL3GPUModule { Backend = GraphicBackend.Vulkan };

        // ---- 3. UI 宿主：输入 / 缩放 / 根容器 / 逐帧节拍 ----
        ui = new UIModule();

        // ---- 4. 合成 + 绘制 ----
        rendererModule = new UIRendererModule { FramePerSecond = 1000 };

        // ---- 5. 资产 ----
        resourceModule = new ResourceModule();

        app.AddModule(windowModule);
        app.AddModule(gpuModule);
        app.AddModule(ui);
        app.AddModule(rendererModule);
        app.AddModule(resourceModule);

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
                    Stream? stream = asset.EndsWith(".png")
                        ? ConvertImageStream(assembly.GetManifestResourceStream(asset))
                        : assembly.GetManifestResourceStream(asset);

                    res.Create(type, id, stream).GetAwaiter().GetResult();

                    // Create 只登记流；真正的解析/上传由 GetResource 触发。
                    // 必须在这里“摸一次”，否则第一次被 UI 取用时才懒加载 ——
                    // 那会发生在渲染线程上，把装载耗时摊进帧时间。
                    if (type == "Font")
                        res.GetResource<Font>(id).GetAwaiter().GetResult();
                    else
                        res.GetResource<ResourceSetArg>(id).GetAwaiter().GetResult();
                },
                $"load resource {type}/{id}"
            );
        }

        Log.Debug("Loaded Font / Image");

        // ⚠️ UI 树的所有权属于**渲染线程**：Compose（布局 + 取顶点）跑在那里，
        // 应用线程上改 _children 会让渲染线程的 foreach 直接炸
        // 「Collection was modified; enumeration operation may not execute」。
        //
        // 所以既不 app.Invoke 也不裸调，而是投递到渲染线程上建整棵树。
        // 顺带的好处：UIText / UIImage 里的字形纹理上传与资源句柄读取也在设备线程上，
        // 符合 SDL3「GPU 调用必须与设备同线程」的硬要求。
        gpuModule.OnGpuThread(() => BuildUI(res), "build UI");

        // 焦点变化时切 vsync（延迟合并，避免 alt-tab 抖动连着重建交换链）。
        windowModule.Window.FocusGained += () => gpuModule.RequestVSync(false, 200);
        windowModule.Window.FocusLost += () => gpuModule.RequestVSync(true, 500);

        bool quit = false;
        windowModule.Window.CloseRequested += () => quit = true;

        while (!quit && (windowModule.Window?.Exists ?? false))
            await Task.Delay(10);

        app.Dispose();
    }

    /// <summary>构建 UI 场景。整体跑在应用线程上（构造控件可能触发字形纹理上传）。</summary>
    static void BuildUI(Line.Framework.Resource.ResourceManager res)
    {
        var root = ui.Root;
        ui.Root.Scale = 0.6f;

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
        var spinnerGroup = new UIContainer
        {
            Name = "SpinnerBox",
            Position = new Coord2(Vector2.Zero, new Vector2(0.5f, 0.5f)),
            Size = new Coord2(new Vector2(SpinnerBoxSize), Vector2.Zero),
            Origin = new Vector2(0.5f, 0.5f),
            Anchor = new Vector2(0.5f, 0.5f),
            TouchMode = TouchMode.None,
            Children =
            [
                new UIBox
                {
                    Name = "SpinnerPlate",
                    color = new RgbaFloat(153f / 255f, 153f / 255f, 1f, 1f),
                    Position = new Coord2(Vector2.Zero, Vector2.Zero),
                    Size = new Coord2(Vector2.Zero, Vector2.One),
                    TouchMode = TouchMode.None,
                },
                new UIImage(res)
                {
                    Name = "SpinnerImage",
                    TextureId = "Icon",
                    Position = new Coord2(new Vector2(20), Vector2.Zero),
                    Size = new Coord2(new Vector2(SpinnerBoxSize - 40), Vector2.Zero),
                    TouchMode = TouchMode.None,
                },
            ],
        };
        root.AddChild(spinnerGroup);

        // ---- 标题 ----
        var title = new UIText(res)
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

        // ---- 输入框：底部、略偏左，给右侧图表让出位置 ----
        var input = new UIInput(res)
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
        root.AddChild(input);

        // ---- FPS / 帧耗时：左上角 ----
        var perfText = new UIText(res)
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

        float renderFps = 0;
        float updateMs = 0;
        float lastRenderPeriod = 16f;

        ui.OnRender += period =>
        {
            lastRenderPeriod = (float)period;
            renderFps += (1000f / lastRenderPeriod - renderFps) / 200f;
        };

        ui.OnUpdate += period =>
        {
            updateMs += ((float)period - updateMs) / 200f;
            perfText.Text =
                $"{(int)renderFps}/{rendererModule.FramePerSecond:0}FPS\n"
                + $"{updateMs:0.0}/{1000f / Math.Max(ui.UpdatePerSecond, 1f):0.0}Ms";
        };

        // ---- 性能曲线：右上 / 右下，互不重叠 ----
        // Position.scale 是指“父尺寸的百分比”，(1,0) 是右上角、(1,1) 是右下角；
        // Origin 决定 Position 指向自身的哪个点 —— (1,0) 右对齐、(1,1) 右下角。
        // 早先两张都写成 Origin(1,1)+右下半区，结果完全重叠、上面那张被盖住。
        var mono = new List<string> { "Mono" };

        var renderChart = new PerformanceChart(res)
        {
            Name = "renderChart",
            Num = 100,
            BufferSize = 65536 * 16L,
            MarkFontId = mono,
            MarkPrefix = d => $"{d}ms",
            Multiple = 5,
            Position = new Coord2(Vector2.Zero, new Vector2(1f, 0f)),
            Origin = new Vector2(1f, 0f),
            Size = new Coord2(Vector2.Zero, new Vector2(0.34f, 0.5f)),
            TouchMode = TouchMode.None,
        };
        root.AddChild(renderChart);

        var updateChart = new PerformanceChart(res)
        {
            Name = "updateChart",
            Num = 100,
            BufferSize = 65536 * 16L,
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
        ui.OnUpdate += updateChart.Update;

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
        var cursor = new UIImage(res)
        {
            Name = "Cursor",
            TextureId = "Cursor",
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

        // ---- 每帧（渲染线程）：消费触摸变更 + 光标跟随 + 旋转 ----
        ui.OnRender += _ =>
        {
            ApplyTouches();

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
        };

        // 相对鼠标模式：交给 InputManager 做增量累加与钳制，
        // 光标用上面那个 UIImage 自绘。
        ui.EnableMouseRelative = true;
        ui.MouseSpeedScale = 1f;

        ui.Scale = 1f;
        ui.UpdatePerSecond = 960;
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
