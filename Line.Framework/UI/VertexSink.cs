using System.Runtime.InteropServices;
using Line.Framework.Graphics;

namespace Line.Framework.UI;

/// <summary>
/// 控件自己的内容缓冲：整段重建用。
/// <para>
/// 与 <see cref="ArenaWriter"/> 的区别是<b>没有 Mark/Rewind</b> ——
/// 控件的 <c>BuildContent</c> 每次都是“清空 + 重写”，语义上不存在“回滚一部分”。
/// 因此控件只能拿到 <see cref="IVertexWriter"/>，看不到区间标记能力。
/// </para>
/// <para>
/// <b>缓存内容一律是局部空间</b>：原点在控件左上角、尺寸等于构建时传入的 size，
/// 顶点色里<b>不含</b>祖先透明度。锚点、旋转、平移、透明度累乘全部由 view 在
/// 每帧写入 arena 时完成。这样滚动列表挪位置、控件做淡入淡出都不会让缓存失效。
/// </para>
/// <para>
/// 失效条件是 <c>(ContentVersion, size)</c> 两个都相同才算命中，
/// 见 <c>UIView</c> 的缓存判定。本类只负责存，不管何时该重建。
/// </para>
/// </summary>
public sealed class VertexSink : IVertexWriter
{
    private readonly Lock _lock = FrameworkSync.Gate;
    private readonly List<Vertex> _vertices = [];

    /// <summary>
    /// 只读快照，供 view 变换后写入 arena。
    /// </summary>
    public ReadOnlySpan<Vertex> Span
    {
        get
        {
            lock (_lock)
                return _vertices.ToArray();
        }
    }

    internal ReadOnlySpan<Vertex> SpanRaw
    {
        get
        {
            lock (_lock)
                return CollectionsMarshal.AsSpan(_vertices);
        }
    }

    /// <inheritdoc/>
    public int Count
    {
        get
        {
            lock (_lock)
                return _vertices.Count;
        }
    }

    /// <summary>
    /// 清空，准备重建。
    /// <para>
    /// 容量回收参考旧 <c>UIDrawCollector</c> 的阈值思路：只有明显超配时才
    /// TrimExcess，避免大文本控件一缩一胀就反复分配。
    /// </para>
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _vertices.Clear();
            if (_vertices.Capacity > _vertices.Count * 1.2 + 200)
                _vertices.TrimExcess();
        }
    }

    /// <inheritdoc/>
    public void Triangle(in Vertex v0, in Vertex v1, in Vertex v2)
    {
        lock (_lock)
        {
            _vertices.Add(v0);
            _vertices.Add(v1);
            _vertices.Add(v2);
        }
    }

    /// <inheritdoc/>
    public void Quad(in Vertex tl, in Vertex tr, in Vertex bl, in Vertex br)
    {
        Triangle(tl, tr, bl);
        Triangle(tr, bl, br);
    }
}
