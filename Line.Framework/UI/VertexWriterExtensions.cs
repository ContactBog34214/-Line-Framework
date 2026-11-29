using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// <see cref="IVertexWriter"/> 的形状化便利入口。
/// <para>
/// 这些扩展方法只做“按矩形铺一个 quad”，不改变顶点数量语义，
/// 因此放在扩展里而不是接口上：控件需要的是“画一块矩形”，
/// 而不是多一组可以覆写的接口成员。
/// </para>
/// </summary>
public static class VertexWriterExtensions
{
    /// <summary>
    /// 用一个矩形铺一个 quad，UV 取满 0..1。
    /// </summary>
    /// <param name="w">写入器</param>
    /// <param name="position">左上角（局部空间）</param>
    /// <param name="size">尺寸；任一分量 &lt;= 0 时什么都不写</param>
    /// <param name="color">顶点色（alpha 应为控件自身的不透明度，不含祖先累乘）</param>
    /// <param name="resourceSet">纹理资源集；null 表示纯色（渲染器用白纹理）</param>
    public static void Quad(
        this IVertexWriter w,
        Vector2 position,
        Vector2 size,
        RgbaFloat color,
        IResourceSet resourceSet = null
    ) => w.Quad(position, size, color, resourceSet, Vector2.Zero, Vector2.One);

    /// <summary>
    /// 用一个矩形铺一个 quad，UV 取指定范围（图集切块用）。
    /// </summary>
    public static void Quad(
        this IVertexWriter w,
        Vector2 position,
        Vector2 size,
        RgbaFloat color,
        IResourceSet resourceSet,
        Vector2 uvMin,
        Vector2 uvMax
    )
    {
        // 尺寸为 0 是合法状态（还没布局出来 / 被压扁），写退化三角形只会浪费顶点。
        if (size.X <= 0 || size.Y <= 0)
            return;

        float x0 = position.X;
        float y0 = position.Y;
        float x1 = position.X + size.X;
        float y1 = position.Y + size.Y;

        var tl = new Vertex(new Vector2(x0, y0), color, new Vector2(uvMin.X, uvMin.Y), resourceSet);
        var tr = new Vertex(new Vector2(x1, y0), color, new Vector2(uvMax.X, uvMin.Y), resourceSet);
        var bl = new Vertex(new Vector2(x0, y1), color, new Vector2(uvMin.X, uvMax.Y), resourceSet);
        var br = new Vertex(new Vector2(x1, y1), color, new Vector2(uvMax.X, uvMax.Y), resourceSet);

        w.Quad(tl, tr, bl, br);
    }

    /// <summary>
    /// 用一条轴对齐线段铺一个 quad（粗细沿 Y）。
    /// <para>
    /// 只提供轴对齐版本：斜线应由调用方给出两个端点自行算几何，
    /// 不要在这里加一个万能实现 —— 那会让“一条线到底该有多少顶点”重新变得不确定。
    /// </para>
    /// </summary>
    public static void LineHorizontal(
        this IVertexWriter w,
        Vector2 from,
        float length,
        float thickness,
        RgbaFloat color,
        IResourceSet resourceSet = null
    ) => w.Quad(from, new Vector2(length, thickness), color, resourceSet);
}
