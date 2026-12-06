using System.Numerics;

namespace Line.Framework.UI;

/// <summary>
/// 屏幕 UI 空间里的凸四边形裁剪区（由轴对齐矩形经父变换旋转而来）。
/// <para>
/// <see cref="UIView.ClipRect"/> 是<b>父容器局部空间</b>的轴对齐矩形；容器子树
/// 拿到它时已经越过自己的变换，直接当屏幕矩形用会错位。父容器在
/// <see cref="UIContainer.Compose"/> 时用<b>自己的变换</b>把四个角转好再传下去，
/// 于是子容器（尤其是 <c>ShaderContainer</c> 这种离屏容器）不需要逆变换
/// 就能做几何裁剪。
/// </para>
/// <para>
/// 用值类型是为了避免每帧每容器分配数组；四个角固定，凸四边形足够表达
/// 旋转后的矩形裁剪区。
/// </para>
/// </summary>
public readonly struct UIClipQuad
{
    public readonly Vector2 P0;
    public readonly Vector2 P1;
    public readonly Vector2 P2;
    public readonly Vector2 P3;

    /// <summary>false 表示“没有裁剪”，四个角无意义。</summary>
    public readonly bool IsValid;

    public UIClipQuad(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, bool isValid = true)
    {
        // VertexClipper 的“内侧”判定依赖绕序，镜像变换（负缩放）会把它翻过来。
        // 在这里统一成 y 向下的顺时针，调用方不需要关心自己的变换是否含镜像。
        float area =
            (p1.X - p0.X) * (p1.Y + p0.Y)
            + (p2.X - p1.X) * (p2.Y + p1.Y)
            + (p3.X - p2.X) * (p3.Y + p2.Y)
            + (p0.X - p3.X) * (p0.Y + p3.Y);

        if (area > 0f)
        {
            // 逆时针（在 y 向下的屏幕坐标里）：交换两个对角点即可反转绕序，
            // 四边形本身不变。
            (p1, p3) = (p3, p1);
        }

        P0 = p0;
        P1 = p1;
        P2 = p2;
        P3 = p3;
        IsValid = isValid;
    }

    /// <summary>
    /// 把父容器局部空间的轴对齐矩形，用父容器的变换换算成屏幕空间的凸四边形。
    /// </summary>
    public static UIClipQuad FromRect(in UIRect rect, in Matrix3x2 transform)
    {
        if (rect.IsEmpty)
            return default;

        return new UIClipQuad(
            Vector2.Transform(new Vector2(rect.Position.X, rect.Position.Y), transform),
            Vector2.Transform(new Vector2(rect.Right, rect.Position.Y), transform),
            Vector2.Transform(new Vector2(rect.Right, rect.Bottom), transform),
            Vector2.Transform(new Vector2(rect.Position.X, rect.Bottom), transform)
        );
    }

    /// <summary>按下标取角点（0..3，按归一化后的绕序）。</summary>
    public Vector2 this[int index] =>
        index switch
        {
            0 => P0,
            1 => P1,
            2 => P2,
            3 => P3,
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

    /// <summary>把四个角拷进调用方的缓冲，返回点数（无裁剪时返回 0）。</summary>
    public int CopyCorners(Span<Vector2> destination)
    {
        if (!IsValid || destination.Length < 4)
            return 0;

        destination[0] = P0;
        destination[1] = P1;
        destination[2] = P2;
        destination[3] = P3;
        return 4;
    }
}
