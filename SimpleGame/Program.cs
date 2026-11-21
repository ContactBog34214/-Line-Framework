using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework;
using Line.Framework.Default.Graphics;
using Line.Framework.Default.IO;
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
    static WindowType Host;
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

        var names = assembly.GetManifestResourceNames();
        foreach (var name in names)
            Log.Debug($"Asset:{name}");

        foreach (var item in args)
        {
            var splited = item.Split("=");
            if (splited[0] == "--AndroidActity") { }
        }
        // 窗口实现切换：true = SDL2，false = SDL3。
        //
        // 用于验证 IWindow 抽象 —— 两条路径共用同一套渲染/输入/UI 代码，
        // 差异只在窗口的创建与事件来源。
        //
        // 注意 SDL2 的限制：
        //   * 只能配 Veldrid 渲染（它给不了 SDL_Window*）；
        //   * PixelSize 退化为 Size，HiDPI 下交换链尺寸会不准；
        //   * SDL2 与 SDL3 同进程，抢键盘/鼠标，不适合长期使用。
        Window.UseSdl2Window = true;

        Host = new Window(Backend: GraphicBackend.Vulkan)
        {
            Title = "-Line-Framework example",
            UpdatePerSecond = 1000,
        };
        // 图标流必须是 LTX v1 格式（与 RResourceSet 同款）：
        // 解码在调用方完成，窗口只负责把像素交给系统。
        // 这样接口在 SDL3（有内置解码）和 SDL2（没有）上语义一致。
        Host.SetIcon(
            ConvertImageStream(assembly.GetManifestResourceStream("SimpleGame.assets.-L-F.png"))
        );
        if (args.Contains("--OutputEvent"))
            Host.EnableEventOutput = true;

        await Host.Resource.Create(
            "Font",
            "Mono",
            assembly.GetManifestResourceStream("SimpleGame.assets.CascadiaMono.ttf")
        );
        Font = await Host.Resource.GetResource<Font>("Mono");
        await Host.Resource.Create(
            "Font",
            "GenJyuuGothic",
            assembly.GetManifestResourceStream("SimpleGame.assets.GenJyuuGothic-Normal-2.ttf")
        );
        Font = await Host.Resource.GetResource<Font>("GenJyuuGothic");
        await Host.Resource.Create(
            "Font",
            "Noto",
            assembly.GetManifestResourceStream("SimpleGame.assets.NotoSansSC.ttf")
        );
        Font = await Host.Resource.GetResource<Font>("Noto");

        Log.Debug("Loaded Font");

        Host.Resource?.Create(
            "Image",
            "Icon",
            ConvertImageStream(assembly.GetManifestResourceStream("SimpleGame.assets.-L-F.png"))
        );
        Host.Resource?.Create(
            "Image",
            "Cursor",
            ConvertImageStream(assembly.GetManifestResourceStream("SimpleGame.assets.cursor.png"))
        );
        Log.Debug("Loaded Font");

        sbSession = new UISandbox
        {
            Name = "Background",
            Size = new Coord2(new(), new(1, 1)),
            Parent = Host.Root,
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
            Parent = Host.Root,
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
        var Image = new UIImage(Host.Resource)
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

        var cs = new UIImage(Host.Resource)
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

        var title = new UIText(Host.Resource)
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

        Host.OnUpdate += (b) =>
        {
            cs.Position = new Coord2(Host.Input.Mouse.Position, new());
        };
        Host.OnRender += (b) =>
        {
            float r = (float)sw.ElapsedSeconds % SpinnerBoxSpeed * 360f / SpinnerBoxSpeed;
            spinnerBox.Rotation = r;
            Image.Rotation = r;
        };
        Host.FramePerSecond = 960;
        // 用 RequestVSync 而不是直接赋 VSync：
        // 切换 vsync 在 Vulkan 上要 vkDeviceWaitIdle + 重建整条交换链，
        // alt-tab 来回抖动会连发几十次，足以让整机调度抖动到
        // PipeWire 音频线程掉音（xrun / 爆音）。
        //
        // 延迟不对称是有意的：回到前台要尽快恢复低延迟，
        // 离开前台不着急（省电是长期的），所以后者等更久。
        Host.FocusGained += () =>
        {
            Host.RequestVSync(false, 200);
        };
        Host.FocusLost += () =>
        {
            Host.RequestVSync(true, 500);
        };

        Host.UpdatePerSecond = Host.FramePerSecond;

        await FPSPrinter();
        Performance();
        //((Compositor)Host.Compositor).EnableClip = false;

        //PerTest(100, Host.Root);

        Host.EnableMouseRelative = true;
        Host.MouseSpeedScale = 1;
        cs.Visible = Host.EnableMouseRelative;

        var input = new UIInput(Host.Resource)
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
        Host.Scale = 1.5f;

        Host.RequestQuit = async () =>
        {
            await Host.DisposeAsync();
        };

        bool enableMipmap = true;

        // 这里不再需要 async：切换 mipmap 走的是同步的资源重载路径
        // （EnableMipmap 的 setter 内部自己 Release + Load）。
        Host.Input.KeyDown += async k =>
        {
            if (k == KeyCode.M)
            {
                enableMipmap = !enableMipmap;
                // 必须用 GetResourceObject 取资源对象本身。
                // GetResource<RResourceSet> 取的是「使用句柄」（ResourceSetArg），
                // 强转成 RResourceSet 会抛 InvalidCastException ——
                // 遍历时一定会碰到 Font 这类句柄类型不同的资源。
                foreach (var i in Host.Resource.GetAllResourceId())
                {
                    if (Host.Resource.GetResourceObject(i) is not RResourceSet t)
                        continue;
                    await t.Release();
                    t.EnableMipmap = enableMipmap;
                }
                Log.Debug($"{(enableMipmap ? "Enabled" : "Disabled")} Mipmap");
            }
        };

        while (Host.Exists)
        {
            await Task.Delay(5);
        }
        /*
        FileManager fm = new("/home/smellyfish/Documents/Projects/FMTest");
        fm.CompressFile = true;
        fm.CreateFile("test.file");
        var dt = GenerateTestData(4096);
        fm.WriteAllText("test.file", dt);
        fm.ForceClearCache();
        Log.Info(fm.ReadAllText("test.file") == dt);

        Stopwatch sw1 = new();
        fm.AllowCache=true;
        fm.ForceClearCache();
        sw1.Start();
        for (int i = 0; i < 32; i++)
        {
            string text = fm.ReadAllText("test.file");
            if (text != dt)
            {
                Log.Error($"值不匹配:{i}");
            }
        }
        sw1.Stop();
        Log.Info(sw1.ElapsedMilliseconds/1000f);
        */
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

    static async Task FPSPrinter()
    {
        var perText = new UIText(Host.Resource)
        {
            Name = "PerfText",
            Position = new Coord2(new(), new(1)),
            Anchor = new Vector2(1),
            Parent = Host.Root,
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
        Host.OnRender += (b) =>
        {
            Rf = 1000f / (float)b;
        };
        Host.OnUpdate += (b) =>
        {
            UpdateMs += ((float)b - UpdateMs) / 200f;
            Renderfps += (Rf - Renderfps) / 200f;
            perText.Text =
                $"{(int)Renderfps}/{Host.FramePerSecond}FPS\n{(int)(UpdateMs * 100f) / 100f}/{(int)(1000f / Host.UpdatePerSecond * 100f) / 100f}Ms";
            perText.Size = new Coord2(perText.GetTextSize(perText.Text), new());
        };
    }

    static void PerTest(uint num, UIWidget root)
    {
        for (int i = 0; i < num; i++)
        {
            _ = new UIInput(Host.Resource)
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
        PerformanceChart renderChart = new(Host.Resource)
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
        Host.OnRender += renderChart.Update;
        PerformanceChart updateChart = new(Host.Resource)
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
        Host.OnUpdate += updateChart.Update;
    }

    static void VisualTouch()
    {
        var TouchC = new UIBox()
        {
            Name = "TouchC",
            Size = new Coord2(new(), new(1)),
            Parent = Host.Root,
            Index = 1000,
            color = new(0, 0, 0, 0),
            TouchMode = TouchModes.None,
        };

        Host.Input.FingerDown += (a) =>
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
        Host.Input.FingerMove += (a) =>
        {
            var tg = TouchC.FindChildren($"{a.Id}");
            if (tg.Count > 0 && tg[0] is UICircle b)
            {
                b.Position = new Coord2(a.Finger.Position, new());
            }
        };
        Host.Input.FingerUp += (a) =>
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
