using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.Default.App.Modules.UI
{
    /// <summary>
    /// 把 UI 控件树画到窗口上的渲染器模块。
    /// <para>
    /// 分层是：<see cref="UIModule"/>（输入 / 坐标 / 根）
    /// → 本模块（合成 UI 顶点、喂给渲染器）
    /// → <see cref="SpriteRendererModule"/>（像素 → NDC、分批、提交）。
    /// 三者之间只传 <see cref="Vertex"/>，谁也不认识谁的内部结构。
    /// </para>
    /// <para>
    /// 挂载顺序：<b>在 <see cref="UIModule"/> 与 <see cref="GPUModule"/> 之后</b>。
    /// </para>
    /// </summary>
    public sealed class UIRendererModule : AutoRendererModule
    {
        private UIModule ui;
        private ICompositor compositor;

        /// <summary>
        /// 清屏色。UI 全屏铺满时它并不可见，但窗口缩放的那一帧、
        /// 或者 UI 根有透明区域时会露出来 —— 用不透明深色，
        /// 免得 Wayland 把「全透明」理解成「这张 buffer 什么都不用画」。
        /// </summary>
        public RgbaFloat Background { get; set; } = new(0f, 0f, 0f, 1f);

        protected override void Init()
        {
            // 先解析依赖，再 base.Init()：
            // base 会在末尾注册渲染节拍线程，而 autoRun 为真时
            // Application 的循环可能马上就来取一帧 —— 那时 ui 必须已经就绪。
            if (!TargetApplication.TryGetModule<UIModule>(out var u) || !u.Inited)
                throw new InvalidOperationException("UIRendererModule requires a UIModule.");

            ui = u;
            compositor = new Compositor();

            base.Init();
        }

        /// <summary>
        /// 一帧的顶点来自合成器。
        /// <para>
        /// <b>坐标换算在这里而不在渲染器里</b>：合成器输出的是 UI 空间坐标
        /// （<c>窗口逻辑尺寸 × Scale</c>），而 <see cref="SpriteRendererModule"/>
        /// 按「目标像素尺寸」做 NDC 换算。两者相差一个比例系数，
        /// 在这边乘回去，渲染器就保持「输入即像素」这条简单契约。
        /// </para>
        /// <para>
        /// 等价于旧渲染器里的
        /// <c>ndc' = (ndc + (1-s, s-1)) / s</c> 那行 —— 那行化简后就是
        /// 「用 UI 空间尺寸代替窗口尺寸做 NDC」。这里改成在像素空间乘系数，
        /// 数学上一致，但不再需要注释三大段解释「为什么不用视口」。
        /// </para>
        /// </summary>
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

            var screen = ui.Size * ui.Scale;
            if (screen.X <= 0 || screen.Y <= 0 || target.Width == 0 || target.Height == 0)
                return;

            IEnumerable<Vertex> source;
            try
            {
                // Composite 内部会用 Task.Run 并行请求各控件的绘制数据，
                // 但它自己会 await 完成 —— 这里同步等待是安全的：
                // 它不会再回调渲染线程。
                source = compositor.Composite(ui.Root).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Error($"[UIRendererModule] compose failed: {ex}");
                return;
            }

            float kx = target.Width / screen.X;
            float ky = target.Height / screen.Y;

            foreach (var v in source)
            {
                into.Add(
                    new Vertex(
                        new(v.Position.X * kx, v.Position.Y * ky),
                        v.Color,
                        v.UV,
                        v.ResourceSet
                    )
                );
            }
        }

        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();
        private double lastFrameTime;

        /// <summary>
        /// 用本模块自己的清屏色覆盖基类那个固定值。
        /// </summary>
        protected override RgbaFloat ClearColor => Background;

        protected override void OnDispose()
        {
            ui = null;
            compositor = null;
            base.OnDispose();
        }
    }
}
