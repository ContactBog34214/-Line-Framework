using System.Numerics;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.Default.App.Modules.Tests
{
    /// <summary>
    /// 最小验证模块：画一个会旋转的彩色三角形。
    /// <para>
    /// 目的是把「管线 → 顶点格式 → NDC 换算 → 分批 → 呈现」整条链路单独验出来，
    /// 不牵扯合成器与 UI。三角形能正常旋转，说明渲染侧全对；
    /// 之后再接 <c>Compositor</c>，出问题就只可能是合成阶段的事。
    /// </para>
    /// <para>
    /// <b>只实现 <see cref="AutoRendererModule.BuildFrame"/></b>：着色器、管线、
    /// 顶点布局、分批提交全部继承自 <see cref="SpriteRendererModule"/>。
    /// 那一套如果要改，说明是基类的问题，不该在这里复制一份。
    /// </para>
    /// <para>
    /// 依赖 <see cref="GPUModule"/>（取设备与交换链），挂载顺序需在其后。
    /// </para>
    /// </summary>
    public sealed class TriangleTestModule : AutoRendererModule
    {
        /// <summary>三角形半径占窗口短边的比例，换分辨率不会跑出屏幕。</summary>
        public float RadiusRatio { get; init; } = 0.25f;

        /// <summary>旋转速度（度/秒）。0 表示不转（静止时更好判断颜色对不对）。</summary>
        public float DegreesPerSecond { get; init; } = 90f;

        private readonly Line.Framework.Types.Stopwatch clock =
            Line.Framework.Types.Stopwatch.StartNew();

        protected override void BuildFrame(List<Vertex> into)
        {
            var target = Swapchain?.RenderTarget;
            if (target == null)
                return;

            float w = target.Width;
            float h = target.Height;
            float cx = w * 0.5f;
            float cy = h * 0.5f;
            float radius = Math.Min(w, h) * RadiusRatio;

            float angle = (float)(clock.ElapsedSeconds * DegreesPerSecond);

            // 三个顶点三色，能同时验证：顶点色插值、顶点顺序（没被剔除）、Y 轴方向。
            AddVertex(into, cx, cy, radius, angle + 0f, new RgbaFloat(1f, 0.2f, 0.2f, 1f));
            AddVertex(into, cx, cy, radius, angle + 120f, new RgbaFloat(0.2f, 1f, 0.2f, 1f));
            AddVertex(into, cx, cy, radius, angle + 240f, new RgbaFloat(0.2f, 0.4f, 1f, 1f));
        }

        private static void AddVertex(
            List<Vertex> into,
            float cx,
            float cy,
            float radius,
            float degrees,
            RgbaFloat color
        )
        {
            float rad = degrees * MathF.PI / 180f;
            var p = new Vector2(cx + MathF.Cos(rad) * radius, cy + MathF.Sin(rad) * radius);

            // UV 取 (0.5,0.5)：白纹理的任何位置都是纯白，同时避开 (0,0) 边界上
            // 个别驱动在算 mip/LOD 时的不确定结果。
            // ResourceSet 留 null → 渲染器回填白纹理资源集，顺便验证这条回填路径。
            into.Add(new Vertex(p, color, new Vector2(0.5f, 0.5f)));
        }

        protected override void OnDispose()
        {
            clock.Pause();
            base.OnDispose();
        }
    }
}
