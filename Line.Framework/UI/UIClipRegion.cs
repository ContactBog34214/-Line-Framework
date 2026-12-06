using System.Numerics;

namespace Line.Framework.UI;

/// <summary>
/// 屏幕 UI 空间的凸多边形裁剪区，用来把多层 <see cref="UIClipItem"/> 求交。
/// <para>
/// 单个裁剪矩形变换后是 <see cref="UIClipQuad"/>；但两个凸四边形求交可能得到
/// 最多 8 个顶点，再叠一层还会继续增加。所以向下传递的不再是固定四边形，
/// 而是“已经求好的凸多边形”。只有真的存在裁剪时才分配数组 —— 没有裁剪的
/// 常规 UI 路径仍然是零分配的值类型传递。
/// </para>
/// <para>
/// 顶点顺序统一为屏幕坐标（y 向下）的顺时针，与
/// <see cref="VertexClipper"/> 的“内侧”判定一致。
/// </para>
/// </summary>
public readonly struct UIClipRegion
{
    /// <summary>null = 没有裁剪；非 null 但点数 &lt; 3 = 被完全裁掉。</summary>
    private readonly Vector2[] points;

    private UIClipRegion(Vector2[] points)
    {
        this.points = points;
    }

    /// <summary>是否存在裁剪（包括“完全裁掉”）。</summary>
    public bool HasClip => points != null;

    /// <summary>
    /// 空集：存在裁剪，但什么都留不下（例如尺寸为 0 的 <see cref="UIClipItem"/>）。
    /// <para>
    /// 必须与 <c>default</c>（无裁剪）区分开：一个零尺寸的裁剪项不能退化成
    /// “不裁剪”，否则容器会把自己与子树画到边界之外。
    /// </para>
    /// </summary>
    public static UIClipRegion Empty { get; } = new([]);

    /// <summary>裁剪多边形的顶点数；无裁剪时为 0。</summary>
    public int Count => points?.Length ?? 0;

    /// <summary>有裁剪，但交集为空：调用方应当一个顶点都不写。</summary>
    public bool IsEmpty => points != null && points.Length < 3;

    /// <summary>顶点（无裁剪时为空 span）。</summary>
    public ReadOnlySpan<Vector2> Points => points;

    /// <summary>由四边形构成裁剪区。</summary>
    public static UIClipRegion FromQuad(in UIClipQuad quad)
    {
        if (!quad.IsValid)
            return default;

        return new UIClipRegion([quad.P0, quad.P1, quad.P2, quad.P3]);
    }

    /// <summary>由父容器局部空间的轴对齐矩形换算而来。</summary>
    public static UIClipRegion FromRect(in UIRect rect, in Matrix3x2 transform) =>
        FromQuad(UIClipQuad.FromRect(rect, transform));

    /// <summary>
    /// 与另一个凸四边形求交。这是多层裁剪的核心：
    /// 已累积的区域逐边裁到新的四边形里，结果仍然是凸多边形。
    /// </summary>
    public UIClipRegion Intersect(in UIClipQuad quad)
    {
        if (!quad.IsValid)
            return this;
        if (points == null)
            return FromQuad(quad);
        if (points.Length < 3)
            return this; // 已经是空集，再交还是空集

        // 每与一条边求裁，顶点数最多 +1；四条边预留 +4 足够。
        int capacity = points.Length + 4;
        var src = new Vector2[capacity];
        var dst = new Vector2[capacity];
        Array.Copy(points, src, points.Length);

        int count = points.Length;

        for (int e = 0; e < 4; e++)
        {
            Vector2 a = quad[e];
            Vector2 b = quad[(e + 1) % 4];

            count = ClipEdge(src, count, a, b, dst);
            if (count < 3)
                return new UIClipRegion([]);

            (src, dst) = (dst, src);
        }

        var result = new Vector2[count];
        Array.Copy(src, result, count);
        return new UIClipRegion(result);
    }

    /// <summary>
    /// Sutherland–Hodgman 单边裁剪：保留 <c>Cross(b-a, p-a) &gt;= 0</c> 的一侧。
    /// </summary>
    private static int ClipEdge(
        Vector2[] input,
        int count,
        Vector2 a,
        Vector2 b,
        Vector2[] output
    )
    {
        Vector2 edge = b - a;
        int outCount = 0;

        for (int i = 0; i < count; i++)
        {
            int j = (i + 1) % count;
            Vector2 cur = input[i];
            Vector2 nxt = input[j];

            bool curIn = Cross(edge, cur - a) >= 0f;
            bool nxtIn = Cross(edge, nxt - a) >= 0f;

            if (curIn)
                output[outCount++] = cur;

            if (curIn != nxtIn)
            {
                float t = IntersectT(cur, nxt, a, edge);
                output[outCount++] = Vector2.Lerp(cur, nxt, t);
            }
        }

        return outCount;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static float IntersectT(Vector2 p, Vector2 q, Vector2 a, Vector2 edge)
    {
        Vector2 d = q - p;
        float denom = Cross(d, edge);
        if (MathF.Abs(denom) < 1e-9f)
            return 0f;

        return Math.Clamp(Cross(a - p, edge) / denom, 0f, 1f);
    }
}
