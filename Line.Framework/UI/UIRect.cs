using System.Numerics;

namespace Line.Framework.UI;

/// <summary>
/// UI 空间的轴对齐矩形（左上原点，Y 向下）。
/// <para>
/// 不用 <c>System.Drawing.RectangleF</c>：那套 API 是“整数语义 + 浮点壳”，
/// 它的 <c>IntersectsWith</c> / <c>Contains</c> 对边界与负宽度的处理是给窗口系统用的，
/// 和「布局算出来的浮点矩形」不是一回事。这里只保留布局真正需要的几个操作，
/// 每个的边界语义都写死。
/// </para>
/// <para>
/// <b>越界语义统一为「半开区间」</b>：包含左/上边界，不包含右/下边界。
/// 命中测试与裁剪都用这个约定，避免出现“相邻两个控件在共享边界上都命中”。
/// </para>
/// </summary>
public readonly struct UIRect
{
    /// <summary>左上角。</summary>
    public readonly Vector2 Position;

    /// <summary>尺寸（宽、高均不小于 0）。</summary>
    public readonly Vector2 Size;

    public UIRect(Vector2 position, Vector2 size)
    {
        Position = position;
        // 负尺寸是布局算错（或还没布局）的产物，钳到 0 而不是保留：
        // 负宽高会让 Intersect 与 Contains 的推导全部失效，
        // 而这类错误在画面上表现为“某个控件莫名不见”，极难反查。
        Size = new Vector2(MathF.Max(size.X, 0f), MathF.Max(size.Y, 0f));
    }

    public UIRect(float x, float y, float width, float height)
        : this(new Vector2(x, y), new Vector2(width, height)) { }

    /// <summary>右边界（不含）。</summary>
    public float Right => Position.X + Size.X;

    /// <summary>下边界（不含）。</summary>
    public float Bottom => Position.Y + Size.Y;

    /// <summary>面积；判断“空矩形”用这个而不是比较两个分量。</summary>
    public float Area => Size.X * Size.Y;

    /// <summary>宽或高为 0。</summary>
    public bool IsEmpty => Size.X <= 0f || Size.Y <= 0f;

    /// <summary>中心点。</summary>
    public Vector2 Center => Position + Size * 0.5f;

    /// <summary>
    /// 点是否在矩形内（半开区间）。
    /// </summary>
    public bool Contains(Vector2 point) =>
        point.X >= Position.X
        && point.X < Right
        && point.Y >= Position.Y
        && point.Y < Bottom;

    /// <summary>
    /// 两矩形求交；无交集时返回零尺寸矩形（位置取 <paramref name="a"/> 的左上角，
    /// 便于把它当成“完全裁掉”传给写出端）。
    /// </summary>
    public UIRect Intersect(in UIRect other)
    {
        float x0 = MathF.Max(Position.X, other.Position.X);
        float y0 = MathF.Max(Position.Y, other.Position.Y);
        float x1 = MathF.Min(Right, other.Right);
        float y1 = MathF.Min(Bottom, other.Bottom);

        if (x1 <= x0 || y1 <= y0)
            return new UIRect(Position, Vector2.Zero);

        return new UIRect(new Vector2(x0, y0), new Vector2(x1 - x0, y1 - y0));
    }

    /// <summary>
    /// 把 UI 空间的点换算到本矩形内部的局部坐标（左上为原点）。
    /// <para>
    /// <b>命中测试与输入分发必须共用这一个函数。</b>
    /// 旧代码里 <c>UIWidget.MousePosition</c> 的旋转是“先取反再转”，
    /// 而合成阶段的正向变换是“直接转”，两处符号约定不一致 ——
    /// 任何一方被改动都会变成“点得到但位置偏”。这里只保留一份实现。
    /// </para>
    /// <para>
    /// <b>旋转是绕控件中心</b>，不是绕左上角；逆变换顺序与
    /// <c>Compositor.GetVertices</c> 的正变换严格互逆：
    /// 正变换为 <c>p' = R(p - anchor*size) + anchor*size + position</c>。
    /// </para>
    /// </summary>
    /// <param name="point">UI 空间坐标</param>
    /// <param name="rotationDegrees">控件旋转（度，顺时针为正）</param>
    /// <param name="anchor">锚点，0..1</param>
    public Vector2 ToLocal(Vector2 point, float rotationDegrees, Vector2 anchor)
    {
        Vector2 pivot = Position + Size * anchor;
        Vector2 d = point - pivot;

        if (rotationDegrees != 0f)
        {
            // 正变换用的是 +sin/+rotation，逆变换取负角即可（旋转矩阵正交）。
            float rad = -rotationDegrees * (MathF.PI / 180f);
            float cos = MathF.Cos(rad);
            float sin = MathF.Sin(rad);
            d = new Vector2(d.X * cos - d.Y * sin, d.X * sin + d.Y * cos);
        }

        // 回到“左上角为原点”的局部坐标。
        return d + Size * anchor;
    }
}
