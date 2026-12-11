using System.Numerics;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.IO;
using Line.Framework.Default.IO.Input;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Graphics;
using Line.Framework.IO;
using Line.Framework.Types;
using Line.Framework.UI;

namespace SimpleGame;

/// <summary>
/// 新 UIContainer 体系的端到端验证入口（<c>--NewUISystem</c>）。
/// <para>
/// 验证链：模块装配 → 容器树 → 布局管线 → view 变换 → 内容缓存 → arena → 渲染。
/// 这里刻意<b>不</b>使用 <c>UIModule</c> / <c>UIRendererModule</c>：
/// 它们还绑着旧的 <c>UIScreen</c>，接进来会让“新 UI 有问题”和“旧模块有问题”混在一起。
/// </para>
/// <para>
/// 根容器的尺寸直接用<b>像素尺寸</b>，于是 UI 空间 == 像素空间，不需要缩放换算。
/// 等 UIModule 换成新根之后，Scale 的处理会回到它那一层。
/// </para>
/// </summary>
public class UIContainerTest
{
    public Application app = null!;

    public async Task Main(string[] args)
    {
        Log.EnableFileLog(false);
        Log.EnableConsole(true);
        Log.SetMinLevel(LogLevel.Debug);
        Log.Info("UIContainer Test");

        // autoRun: true —— 由 Application 自建循环线程，所有模块操作都投递到那条线程。
        // 这与 AppTest 的理由相同：SDL3 要求 GPU 与视频子系统全部调用同一条线程。
        app = new(autoRun: true) { Name = "UIContainer Test", AppModules = [] };

        var window = new SDL3WindowModule(
            new()
            {
                Title = "UIContainer Test",
                Width = 1280,
                Height = 720,
                Flags = WindowFlags.Resizable | WindowFlags.MouseFocus | WindowFlags.InputFocus,
            }
        );

        var gpu = new SDL3GPUModule { Backend = GraphicBackend.Vulkan };

        var ui = new UIContainerTestRendererModule
        {
            FramePerSecond = 120,
            ContinueWhenSwap = false,
        };

        app.AddModule(window);
        app.AddModule(gpu);
        app.AddModule(ui);

        // ---- 输入：InputManager ← IHost ← WindowModule ----
        // 新 UI 不直接摸窗口：控件只通过 <c>UIWidget.Input</c> 读光标，
        // 坐标再由各自 view 的逆变换换算到局部空间。
        var host = new WindowHost(window);
        var input = new InputManager(host);
        input.RegisterHandler(new MouseHandler());
        input.RegisterHandler(new KeyboardHandler());
        input.RegisterHandler(new TouchHandler());
        var legacy = new LegacyInputManager(input);
        host.Input = legacy;
        ui.Input = legacy;
        ui.Root.PropagateRootInput(legacy);

        Log.Info(
            $"[NewUI] mounted: root children={ui.Root.Children.Count}, "
                + $"layout items={ui.Root.LayoutPipeline.Count}"
        );

        while (true)
        {
            await Task.Delay(10);

            if (!app.TryGetModule<WindowModule>(out var w) || !w.Inited)
                continue;

            if (!(w.Window?.Exists ?? false))
                break;
        }

        app.Dispose();
    }
}

/// <summary>
/// 把新 UI 树合成到 arena 的渲染模块。
/// <para>
/// 只做三件事：算出根尺寸、交给合成器、把结果留在 <paramref name="into"/> 里。
/// <c>into</c> 就是 <see cref="AutoRendererModule"/> 的 frameCache，
/// 因此 arena 与“上传给 GPU 的缓冲”是同一份 —— 中间没有任何一次全量复制。
/// </para>
/// </summary>
public sealed class UIContainerTestRendererModule : AutoRendererModule
{
    private readonly Line.Framework.Types.Stopwatch clock =
        Line.Framework.Types.Stopwatch.StartNew();

    // 注意 SimpleGame 开了 Nullable：这两个字段在第一次 BuildFrame 之前是空的，
    // 用 null! 明确表达“真正的初始化发生在 BuildFrame 里”。
    private ArenaWriter arena = null!;
    private List<Vertex> arenaOwner = null!;
    private int frame;

    private readonly IUIContainerCompositor compositor = new DefaultUIContainerCompositor();

    /// <summary>根容器。</summary>
    public UIContainer Root { get; }

    /// <summary>
    /// 全局输入管理器（由 <see cref="UIContainerTest"/> 装配后注入）。
    /// <para>
    /// 渲染线程每帧读一次 <c>CursorPosition</c> 来驱动位置焦点。
    /// 该字段由事件线程写入：这里只有一个 8 字节结构体，实际不会读到半新半旧的值，
    /// 但这是本测试的实现细节，<b>正式版应由 UIModule 在 UI 更新线程上读并发布快照</b>。
    /// </para>
    /// </summary>
    public IInputRoot? Input { get; set; }

    /// <summary>上一帧写入的顶点数（诊断用）。</summary>
    public int LastVertexCount { get; private set; }

    /// <summary>旋转块：每帧改它的旋转与透明度。</summary>
    private readonly UIWidget _spinner;

    public UIContainerTestRendererModule()
    {
        Root = BuildTree(out var spinner);
        _spinner = spinner;
    }

    private static UIContainer BuildTree(out UIWidget spinnerOut)
    {
        // ---- 背景：铺满，且不参与命中（否则它会吞掉所有焦点） ----
        var background = new UIBox
        {
            Name = "background",
            color = new RgbaFloat(0.07f, 0.07f, 0.09f, 1f),
            TouchMode = TouchMode.None,
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(Vector2.Zero, Vector2.One),
        };

        // ---- 面板的子项：高度递增加 44，宽度跟随面板（百分比 1 → 面板宽） ----
        List<UIWidget> items = [];
        for (int i = 0; i < 5; i++)
        {
            items.Add(
                new FocusHighlightBox
                {
                    Name = $"item{i}",
                    color = new RgbaFloat(0.18f, 0.35f, 0.62f, 1f),
                    Highlight = new RgbaFloat(0.95f, 0.75f, 0.2f, 1f),
                    Size = new Coord2(new Vector2(0, 30 + i * 4), new Vector2(1f, 0f)),
                }
            );
        }

        // ---- 面板：嵌套容器，自己带一条竖向堆叠管线 ----
        // 子控件直接用 <c>Children = [...]</c> 给：走的是同一条 AddChild 路径，
        // 回指、事件订阅、脏标记、Refresh 全部与运行期 AddChild 一致。
        var panel = new UIContainer
        {
            Name = "panel",
            TouchMode = TouchMode.Children,
            Position = new Coord2(new Vector2(80, 80), Vector2.Zero),
            Size = new Coord2(new Vector2(420, 320), Vector2.Zero),
            Children = [.. items],
        };
        panel.LayoutPipeline.Add(new VerticalStackItem { Padding = 12f, Spacing = 10f });

        // ---- 旋转块：验证“焦点改内容”与“旋转不进内容缓存” ----
        // 用 FocusHighlightBox 而不是 UIBox：它会在被命中时换色。
        // TouchMode 必须是 All（None 时命中测试直接跳过，永远不会收到焦点）。
        //
        // <b>居中写法</b>：Position.scale 乘的是<b>父容器尺寸</b>，(0.5,0.5) 即父中心；
        // Origin 乘的是<b>自身尺寸</b>，(0.5,0.5) 表示“Position 指向我的中心”。
        // 两者配合就是标准的居中，尺寸是不是百分比都不影响。
        //
        // Anchor 只做旋转支点（对应 WPF 的 RenderTransformOrigin），不参与定位；
        // 这里两者都设 0.5，于是“绕自身中心旋转”。
        var spinner = new FocusHighlightBox
        {
            Name = "spinner",
            color = new RgbaFloat(0.85f, 0.25f, 0.35f, 0.9f),
            Highlight = new RgbaFloat(0.25f, 0.55f, 1f, 1f),
            TouchMode = TouchMode.All,
            Position = new Coord2(new Vector2(0, 0), new Vector2(0.5f, 0.5f)),
            Size = new Coord2(new Vector2(180, 180), Vector2.Zero),
            Origin = new Vector2(0.5f, 0.5f),
            Anchor = new Vector2(0.5f, 0.5f),
        };

        // 根容器：三个子项的顺序就是绘制顺序（背景最先画、spinner 最后画）。
        spinnerOut = spinner;

        return new UIContainer { Name = "root", Children = [background, panel, spinner] };
    }

    protected override void BuildFrame(List<Vertex> into)
    {
        var target = Swapchain?.RenderTarget;
        if (target == null || target.Width == 0 || target.Height == 0)
            return;

        // into 就是 frameCache（每次调用前被 Clear 过），直接当 arena 用。
        if (!ReferenceEquals(arenaOwner, into))
        {
            arenaOwner = into;
            arena = new ArenaWriter(into);
        }

        frame++;

        // UI 空间 == 像素空间（见类注释）。
        var uiSize = new Vector2(target.Width, target.Height);

        // ---- 每帧变化的部分：旋转 / 淡入淡出 ----
        float t = (float)clock.ElapsedSeconds;

        _spinner.Rotation.SetValue(t * 40f);

        // 不透明度来回扫：验证“透明度不进内容缓存”，改动不应触发重建。
        _spinner.Opacity.SetValue(0.55f + 0.45f * (0.5f + 0.5f * MathF.Sin(t * 1.5f)));

        // ---- 焦点来自鼠标 ----
        // CursorPosition 已经是 UI 空间坐标（见 WindowHost.Scale）。
        // 指针不在窗口内时仍会保留最后一次位置，所以移出窗口后焦点会“卡”在最后那段上 ——
        // 正式版应当配合 WindowFocusLost / PointerLeave 清空，本测试不处理。
        Vector2 cursor = Input?.CursorPosition ?? default;
        Root.SetFocusPosition([cursor]);

        var (start, count) = compositor.Composite(Root, arena, uiSize, frame);
        LastVertexCount = count;

        if (frame % 120 == 0)
        {
            Log.Debug(
                $"[NewUI] frame={frame} arena={into.Count} thisRoot=({start},{count}) "
                    + $"cursor=({cursor.X:0},{cursor.Y:0}) "
                    + $"focus=[{string.Join(",", Root.Focus.Select(w => w.Name))}]"
            );
        }
    }

    protected override void OnDispose()
    {
        clock.Pause();
        Root.Dispose();
        base.OnDispose();
    }
}

/// <summary>
/// 把 <see cref="WindowModule"/> 包成 <see cref="IHost"/>：只是把输入管理器需要的那几项转发过去。
/// <para>
/// 这份实现是临时的 —— 正式版由 <c>UIModule</c> 承担（它同时持有根容器与 UI 更新线程）。
/// 这里单独写一个是为了让“新 UI + 旧模块”能独立跑通，出问题时能排除 UIModule 的影响。
/// </para>
/// <para>
/// <b>Scale 固定为 1</b>：本测试让 UI 空间等于像素空间，因此逻辑坐标即 UI 坐标。
/// </para>
/// </summary>
internal sealed class WindowHost : IHost
{
    private readonly WindowModule _module;

    public WindowHost(WindowModule module)
    {
        _module = module;

        // 事件流转发：InputManager 在构造时订阅 IHost.OnEvent。
        _module.OnEvent += evt => OnEvent?.Invoke(evt);
    }

    /// <summary>由外部回填（构造 InputManager 需要 IHost，而 IHost 又暴露 Input）。</summary>
    public IInputRoot Input { get; set; } = null!;

    public float Scale => 1f;

    public Vector2 Size => _module.Window?.Size ?? default;

    /// <summary>本测试不需要文本输入。</summary>
    public bool TextInput { get; set; }

    public bool EnableMouseRelative { get; set; }

    public event Func<IWindowEvent, Task> OnEvent;

    // 测试宿主没有系统剪贴板。
    public string GetClipboardText() => string.Empty;

    public bool SetClipboardText(string text) => false;

    // 逐帧节拍由渲染模块自己驱动，这里不给任何人挂东西。
    public event Action<double> OnRender
    {
        add { }
        remove { }
    }

    public event Action<double> OnUpdate
    {
        add { }
        remove { }
    }
}

/// <summary>
/// 命中时换色的方块：验证焦点派发确实改到了内容，并且下一帧就生效。
/// </summary>
public class FocusHighlightBox : UIBox
{
    private bool focused;

    /// <summary>被命中时的颜色。</summary>
    public RgbaFloat Highlight { get; set; } = new(1f, 0.9f, 0.2f, 1f);

    private RgbaFloat baseColor = new(0.2f, 0.3f, 0.5f, 1f);

    /// <inheritdoc/>
    public override void WhenFocus(Vector2[] positions)
    {
        if (focused)
            return;

        focused = true;
        baseColor = color;
        color = Highlight;
    }

    /// <inheritdoc/>
    public override void WhenFocusLost()
    {
        if (!focused)
            return;

        focused = false;
        color = baseColor;
    }
}

/// <summary>
/// 竖向堆叠的临时布局项（原型，最终会搬进框架）。
/// <para>
/// 只改 <c>Rect.Position.Y</c>，宽度由自身参数（百分比）决定 ——
/// 这正是“布局项只写槽位、不管几何”的最小示例。
/// </para>
/// <para>
/// 不可见的项<b>仍然占位</b>（继续推进游标），对应“筛掉但保留位置”；
/// 要彻底移除请在管线的更早阶段把它从 <c>ctx.Views</c> 里删掉。
/// </para>
/// </summary>
internal sealed class VerticalStackItem : PipelineItem<LayoutContext>
{
    /// <summary>容器四周留白。</summary>
    public float Padding { get; set; }

    /// <summary>项间距。</summary>
    public float Spacing { get; set; }

    public override bool Do(LayoutContext ctx)
    {
        float y = ctx.ContentRect.Position.Y + Padding;

        foreach (var view in ctx.Views)
        {
            float h = view.Rect.Size.Y;
            float w = MathF.Max(ctx.ContentRect.Size.X - Padding * 2f, 0f);

            view.Rect = new UIRect(
                new Vector2(ctx.ContentRect.Position.X + Padding, y),
                new Vector2(w, h)
            );
            y += h + Spacing;
        }

        return true;
    }
}
