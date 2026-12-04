using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 椭圆 / 圆。
/// <para>
/// 命中测试覆写为椭圆不等式 —— 这是新体系把 <see cref="UIWidget.HitTest"/>
/// 做成“局部坐标 + 尺寸”的直接收益：控件不需要知道自己的绝对位置或旋转。
/// </para>
/// </summary>
public class UICircle : UIWidget
{
    private RgbaFloat _color = new(0f, 0f, 0f, 1f);

    /// <summary>填充色。</summary>
    public RgbaFloat color
    {
        get => _color;
        set
        {
            if (_color.R == value.R && _color.G == value.G && _color.B == value.B && _color.A == value.A)
                return;

            _color = value;
            InvalidateContent();
        }
    }

    /// <summary>扇形分段数（决定圆的平滑度）。低于 3 时什么都不画。</summary>
    public DynamicValue<uint> Precision { get; set; } = 20;

    /// <summary>圆心在自身矩形里的相对位置（0..1）。</summary>
    public Vector2 Middle { get; set; } = new(0.5f);

    /// <inheritdoc/>
    /// <remarks>
    /// 扇形是按尺寸现算的，放大时重画能得到更平滑的圆弧 —— 拉伸反而会露出多边形棱角。
    /// </remarks>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        uint precision = Precision.Value;
        if (precision < 3 || size.X <= 0 || size.Y <= 0)
            return;

        var center = new Vector2(size.X * Middle.X, size.Y * Middle.Y);
        var half = size * 0.5f;

        // 圆 → 本地坐标的极角端点
        Vector2 PointAt(uint i)
        {
            float rad = (float)i / precision * MathF.Tau;
            return new Vector2(
                center.X + MathF.Cos(rad) * half.X,
                center.Y + MathF.Sin(rad) * half.Y
            );
        }

        var centerVertex = new Vertex(center, _color, new Vector2(0.5f, 0.5f), null);

        // 扇形三角化：中心点 + 相邻两个端点。
        for (uint i = 0; i < precision; i++)
        {
            var a = new Vertex(PointAt(i), _color, Vector2.Zero, null);
            var b = new Vertex(PointAt(i + 1), _color, Vector2.Zero, null);
            writer.Triangle(centerVertex, a, b);
        }
    }

    /// <inheritdoc/>
    protected override bool HitTest(Vector2 local, Vector2 size)
    {
        // 圆周上的点算命中，所以先用矩形快速否决。
        if (local.X < 0f || local.Y < 0f || local.X >= size.X || local.Y >= size.Y)
            return false;

        var half = size * 0.5f;
        if (half.X <= 0f || half.Y <= 0f)
            return false;

        var center = new Vector2(size.X * Middle.X, size.Y * Middle.Y);
        float dx = local.X - center.X;
        float dy = local.Y - center.Y;

        return dx * dx / (half.X * half.X) + dy * dy / (half.Y * half.Y) <= 1f;
    }
}
