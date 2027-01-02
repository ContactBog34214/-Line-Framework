using Line.Framework.Graphics;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.UI;

/// <summary>
/// 每帧共享的顶点大缓冲（arena）的写入器。
/// <para>
/// arena 本身就是一个可复用的 <c>List&lt;Vertex&gt;</c> —— 它同时充当
/// <c>AutoRendererModule.frameCache</c>，因此从“写顶点”到“上传 GPU”之间
/// 不再有任何一次全量复制。所有容器按文档顺序往同一个缓冲里追加，
/// 每层只上报自己那段 <c>(start, count)</c>。
/// </para>
/// <para>
/// <b>线程</b>：所有操作由框架共享门保护；底层列表仍由调用方持有，不要绕过写入器直接改它。
/// </para>
/// </summary>
public sealed class ArenaWriter : IArenaWriter
{
    private readonly List<Vertex> _arena;

    /// <param name="arena">由渲染线程独占持有的顶点缓冲</param>
    public ArenaWriter(List<Vertex> arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        _arena = arena;
    }

    /// <summary>
    /// 被包装的缓冲本体（<c>BuildFrame</c> 拿到的就是它）。
    /// </summary>
    public List<Vertex> Arena => _arena;

    /// <inheritdoc/>
    public int Count
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _arena.Count;
        }
    }

    /// <inheritdoc/>
    public int Mark()
    {
        lock (FrameworkSync.Gate)
            return _arena.Count;
    }

    /// <inheritdoc/>
    public void Rewind(int mark)
    {
        lock (FrameworkSync.Gate)
            RewindCore(mark);
    }

    private void RewindCore(int mark)
    {
        // 越界说明调用方把 mark 记错了（例如跨容器复用）。这里必须抛，
        // 否则“打回”会变成“把别人的顶点也一起吃掉”，症状极难追。
        if ((uint)mark > (uint)_arena.Count)
            throw new ArgumentOutOfRangeException(
                nameof(mark),
                Boxer.Box(mark),
                $"Rewind target exceeds current vertex count ({_arena.Count})."
            );

        // List<T>.Count 是只读属性（只有 Capacity 可写），截断要用 RemoveRange。
        // 尾部区间的删除在 List 内部就是「清零引用 + 改 _size」，代价是 O(被丢弃的顶点数)，
        // 而这里的清零正好有用：被丢弃的 Vertex 若持有 IResourceSet，会立刻释放引用，
        // 不至于让一块纹理因为「一帧里曾经写过又被撤掉」而拖后才被资源管理器回收。
        _arena.RemoveRange(mark, _arena.Count - mark);
    }

    /// <inheritdoc/>
    public void Triangle(in Vertex v0, in Vertex v1, in Vertex v2)
    {
        lock (FrameworkSync.Gate)
        {
            _arena.Add(v0);
            _arena.Add(v1);
            _arena.Add(v2);
        }
    }

    /// <inheritdoc/>
    public void Quad(in Vertex tl, in Vertex tr, in Vertex bl, in Vertex br)
    {
        Triangle(tl, tr, bl);
        Triangle(tr, bl, br);
    }
}
