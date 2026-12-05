using System.Numerics;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.UIWidgets.Virtual;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.App.Modules.UI
{
    /// <summary>
    /// 把新 UI 容器树画到窗口上的渲染器模块。
    /// <para>
    /// 分层：<see cref="UIModule"/>（输入 / 缩放 / 根）→ 本模块（驱动合成器）
    /// → <see cref="SpriteRendererModule"/>（内容坐标 → NDC、分批、提交）。
    /// </para>
    /// <para>
    /// <b>arena 就是基类的 frameCache</b>：<c>BuildFrame</c> 拿到的 <c>List&lt;Vertex&gt;</c>
    /// 每次调用前已被清空，合成器直接往里写。于是「写顶点」到「上传 GPU」之间
    /// <b>没有任何一次全量复制</b> —— 旧版这里是 合成器返回数组 → 逐个乘系数再拷一遍。
    /// </para>
    /// </summary>
    public sealed class UIRendererModule : AutoRendererModule
    {
        private UIModule ui;
        private ArenaWriter arena;
        private List<Vertex> arenaOwner;
        private int frame;
        private bool dumpedTree;

        /// <summary>
        /// 清屏色。UI 全屏铺满时它并不可见，但窗口缩放的那一帧、
        /// 或者 UI 根有透明区域时会露出来 —— 用不透明深色，
        /// 免得 Wayland 把「全透明」理解成「这张 buffer 什么都不用画」。
        /// </summary>
        public RgbaFloat Background { get; set; } = new(0f, 0f, 0f, 1f);

        /// <summary>
        /// 合成器（可替换：调试线框、只画某棵子树、统计顶点数）。
        /// <para><b>实现不得持有跨 root 的状态</b>，否则两棵根会互相串。</para>
        /// </summary>
        public IUIContainerCompositor Compositor { get; set; } = new DefaultUIContainerCompositor();

        /// <summary>上一帧写入的顶点数（诊断用）。</summary>
        public int LastVertexCount { get; private set; }

        /// <summary>
        /// 是否输出逐帧诊断日志（帧统计与一次性树导出）。
        /// <para>默认关闭：高频运行时它们会刷屏，需要排查时再打开。</para>
        /// </summary>
        public bool EnableDiagnostics { get; set; }

        /// <summary>
        /// 根容器 Scale 的生效值（非法值按 1）。
        /// <para>
        /// 指针坐标要按它换算：Scale 把内容压进逻辑空间的左上一块，
        /// 屏幕坐标却是全屏，两者相差就是这个倍数。
        /// </para>
        /// </summary>
        public float RootPointerScale
        {
            get
            {
                float s = ui?.Root?.Scale?.Value ?? 1f;
                return s > 0f && !float.IsNaN(s) ? s : 1f;
            }
        }

        protected override void Init()
        {
            // 先解析依赖，再 base.Init()：base 会在末尾注册渲染节拍线程，
            // 而 autoRun 为真时 Application 的循环可能马上就来取一帧。
            if (!TargetApplication.TryGetModule<UIModule>(out var u) || !u.Inited)
                throw new InvalidOperationException("UIRendererModule requires a UIModule.");

            ui = u;
            base.Init();
        }

        /// <summary>
        /// arena 里是 UI 空间坐标，所以 NDC 换算要用 UI 空间尺寸而不是像素尺寸。
        /// <para>
        /// 旧版是「合成器输出 UI 坐标 → 本模块逐顶点乘 <c>target/screen</c>」；
        /// 现在这一步直接并进了渲染器的缩放系数，省掉一次整帧拷贝。
        /// </para>
        /// </summary>
        protected override Vector2 ResolveContentSize(uint targetWidth, uint targetHeight) =>
            ui?.RootSize ?? new Vector2(targetWidth, targetHeight);

        protected override void BuildFrame(List<Vertex> into)
        {
            var target = Swapchain?.RenderTarget;
            if (target == null || ui?.Root == null)
                return;

            // UI 的逐帧逻辑必须先跑完，合成器采到的才是这一帧该有的状态。
            double now = clock.ElapsedSeconds * 1000.0;
            double dt = now - lastFrameTime;
            lastFrameTime = now;
            ui.RaiseRender(dt);

            var screen = ui.RootSize;
            if (screen.X <= 0 || screen.Y <= 0 || target.Width == 0 || target.Height == 0)
                return;

            // 根容器的「布局尺寸」= 屏幕尺寸 / 根 Scale。
            //
            // 子项的 Rect 全部乘了 Scale（见 UIView.ResetRect），所以：
            //   布局尺寸 × Scale = 屏幕尺寸  →  正好铺满，不会沿某个方向溢出。
            // 用屏幕尺寸直接当布局尺寸，Scale>1 时内容会超出屏幕右/下边界。
            float rootScale = RootPointerScale;
            var layoutSize = screen / MathF.Max(rootScale, 1e-6f);

            if (!ReferenceEquals(arenaOwner, into))
            {
                arenaOwner = into;
                arena = new ArenaWriter(into);
            }

            frame++;

            // ---- 焦点：点击时转移，不是每帧跟随指针 ----
            // 指针当前悬停在谁身上属于“查询”，用 Root.GetWidgetAt(point) 取；
            // 焦点只在用户按下时改变。请求由事件线程投递，在这里（渲染线程）
            // 才真正做命中测试，因为布局快照归本线程所有。
            if (ui.TryConsumeFocusRequest(out var clickPoint))
                ui.Root.FocusAt(clickPoint);

            try
            {
                var (_, count) = Compositor.Composite(ui.Root, arena, layoutSize, frame);
                LastVertexCount = count;

                // 不可见的 UIWindow 没有父级 Compose 调用，由这里按 1fps 补驱动。
                UIWindow.TickHiddenWindows();

                // 第 2 帧起布局才真正可用（第 1 帧 PrepareViews 刚建 view）。
                if (EnableDiagnostics && (frame == 2 || frame % 600 == 0))
                    Log.Debug(
                        $"[UIRenderer] frame={frame} arena={into.Count} "
                            + $"screen={screen.X}x{screen.Y} layout={layoutSize.X}x{layoutSize.Y} s={rootScale} "
                            + $"focus=[{string.Join(",", ui.Root.Focus.Select(w => w.Name))}]"
                    );

                // 一次性导出整棵树各控件的顶点数。查“某控件不显示”时先看这个：
                // verts=0 → 布局/缓存问题；verts>0 → 几何没问题，问题在纹理或混合。
                if (EnableDiagnostics && !dumpedTree && count > 0)
                {
                    dumpedTree = true;
                    Log.Debug("[UIRenderer] tree dump:\n" + ui.Root.Describe());
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[UIRenderer] compose failed: {ex}");
            }
        }

        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();
        private double lastFrameTime;

        /// <summary>用本模块自己的清屏色覆盖基类那个固定值。</summary>
        protected override RgbaFloat ClearColor => Background;

        protected override void OnDispose()
        {
            ui = null;
            arena = null;
            arenaOwner = null;
            base.OnDispose();
        }
    }
}
