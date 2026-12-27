using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// 三角形 → 凸多边形的几何裁剪。
/// <para>
/// <b>为什么在 CPU 上裁</b>：抽象层没有 scissor（SDL3 只有单视口、Veldrid 的
/// scissor 未接入），而裁剪矩形还可能随父级旋转变成非轴对齐四边形。
/// 在顶点空间做 Sutherland–Hodgman 是唯一两个后端结果一致的做法。
/// </para>
/// <para>
/// <b>结果重三角化成扇形</b>，顶点数永远是 3 的倍数，不会出现
/// 「半个三角形被丢掉」这种渲染错位。
/// </para>
/// <para>
/// <b>缓冲由调用方提供</b>：<see cref="Vertex"/> 含托管引用，不能 <c>stackalloc</c>；
/// 而这个方法要按三角形反复调用，逐次分配数组会把 GC 压力堆起来。
/// 因此把两个工作缓冲做成本类的字段，整帧复用。
/// </para>
/// </summary>
public sealed class VertexClipper
{
    /// <summary>工作缓冲的初始容量；真正的上限是「三角形 3 点 + 裁剪多边形 N 边」。</summary>
    private const int InitialCapacity = 16;

    private Vertex[] _verts = new Vertex[InitialCapacity];
    private Vector2[] _pos = new Vector2[InitialCapacity];
    private Vertex[] _outVerts = new Vertex[InitialCapacity];
    private Vector2[] _outPos = new Vector2[InitialCapacity];

    /// <summary>
    /// 把一个三角形裁到凸多边形内，结果三角化后写出。
    /// </summary>
    /// <param name="clipPolygon">本地空间的凸多边形（顺时针或逆时针均可）</param>
    /// <returns>写出的顶点数（0 表示完全在裁剪区外）</returns>
    public int ClipAndEmit(
        ReadOnlySpan<Vector2> clipPolygon,
        in Vertex v0,
        in Vertex v1,
        in Vertex v2,
        IVertexWriter output
    )
    {
        lock (FrameworkSync.Gate)
            return ClipAndEmitCore(clipPolygon, v0, v1, v2, output);
    }

    private int ClipAndEmitCore(
        ReadOnlySpan<Vector2> clipPolygon,
        in Vertex v0,
        in Vertex v1,
        in Vertex v2,
        IVertexWriter output
    )
    {
        int polygonCount = clipPolygon.Length;
        if (polygonCount < 3)
            return 0;

        // 三角形被 N 条边依次裁剪，顶点数最多 3+N（每条边最多新增 1 点）。
        // 多级裁剪的凸多边形可能远超固定容量，必须按实际边数扩容，
        // 否则超出的三角形会被当成“完全在裁剪区外”静默丢弃。
        EnsureCapacity(polygonCount + 3);

        _verts[0] = v0;
        _pos[0] = v0.Position;
        _verts[1] = v1;
        _pos[1] = v1.Position;
        _verts[2] = v2;
        _pos[2] = v2.Position;
        int count = 3;

        // 凸多边形 = 各边半平面的交，逐条边裁剪
        for (int e = 0; e < polygonCount; e++)
        {
            Vector2 a = clipPolygon[e];
            Vector2 b = clipPolygon[(e + 1) % polygonCount];
            Vector2 edge = b - a;

            int outCount = 0;

            for (int i = 0; i < count; i++)
            {
                int j = (i + 1) % count;

                Vector2 cur = _pos[i];
                Vector2 nxt = _pos[j];

                bool curIn = Cross(edge, cur - a) >= 0f;
                bool nxtIn = Cross(edge, nxt - a) >= 0f;

                if (curIn)
                {
                    _outPos[outCount] = cur;
                    _outVerts[outCount] = _verts[i];
                    outCount++;
                }

                if (curIn != nxtIn)
                {
                    float t = IntersectT(cur, nxt, a, edge);
                    _outPos[outCount] = Vector2.Lerp(cur, nxt, t);
                    _outVerts[outCount] = Lerp(_verts[i], _verts[j], t);
                    outCount++;
                }
            }

            count = outCount;
            if (count < 3)
                return 0;

            // 拷回工作缓冲，进入下一条边
            for (int i = 0; i < count; i++)
            {
                _pos[i] = _outPos[i];
                _verts[i] = _outVerts[i];
            }
        }

        if (count < 3)
            return 0;

        // 扇形三角化：顶点顺序不变，因此绕序与原三角形一致。
        int written = 0;
        for (int i = 1; i + 1 < count; i++)
        {
            output.Triangle(_verts[0], _verts[i], _verts[i + 1]);
            written += 3;
        }

        return written;
    }

    /// <summary>
    /// 保证四个工作缓冲都能装下 <paramref name="needed"/> 个点。
    /// <para>只在裁剪多边形变大时发生（嵌套裁剪），之后整帧复用。</para>
    /// </summary>
    private void EnsureCapacity(int needed)
    {
        if (needed <= _pos.Length)
            return;

        int size = Math.Max(needed, _pos.Length * 2);
        Array.Resize(ref _verts, size);
        Array.Resize(ref _pos, size);
        Array.Resize(ref _outVerts, size);
        Array.Resize(ref _outPos, size);
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    /// <summary>
    /// 线段 p→q 与过 a、方向 edge 的直线的交点参数。
    /// </summary>
    private static float IntersectT(Vector2 p, Vector2 q, Vector2 a, Vector2 edge)
    {
        Vector2 d = q - p;
        float denom = Cross(d, edge);
        if (MathF.Abs(denom) < 1e-9f)
            return 0f;

        float t = Cross(a - p, edge) / denom;
        return Math.Clamp(t, 0f, 1f);
    }

    private static Vertex Lerp(in Vertex x, in Vertex y, float t) =>
        new(
            Vector2.Lerp(x.Position, y.Position, t),
            new RgbaFloat(
                x.Color.R + (y.Color.R - x.Color.R) * t,
                x.Color.G + (y.Color.G - x.Color.G) * t,
                x.Color.B + (y.Color.B - x.Color.B) * t,
                x.Color.A + (y.Color.A - x.Color.A) * t
            ),
            Vector2.Lerp(x.UV, y.UV, t),
            // 交点沿用线段起点的资源集：同一三角形必然由同一次 Quad/Triangle 写出，
            // 两端资源集一致。
            x.ResourceSet
        );
}
