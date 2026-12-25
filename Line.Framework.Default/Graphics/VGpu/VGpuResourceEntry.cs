using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 资源条目：资源壳只持有它，后端对象与生命周期状态都在这里。
/// <para>
/// <b>为什么需要条目</b>：壳是给调用方看的稳定身份，跨设备切换不变；
/// 真正属于某张显卡的后端对象每次切换都要换。把「壳」与「后端对象」分开，
/// 调用方手里的引用才能一直是同一个。
/// </para>
/// <para>
/// <b>Released 是终态</b>：一旦释放（<see cref="Release"/>），条目不再解析出任何后端对象，
/// 之后对壳的任何调用都会抛 <see cref="ObjectDisposedException"/>，不会「复活」。
/// </para>
/// </summary>
internal sealed class VGpuResourceEntry
{
    private readonly VGpuResourceTable table;
    private readonly Func<IGraphicsDevice, object, object> rebuild;
    private object handle;
    private int released;

    /// <param name="kind">资源种类。</param>
    /// <param name="shell">对应的资源壳（表查询时用）。</param>
    /// <param name="inner">后端对象。</param>
    /// <param name="table">登记表；传 <c>null</c> 表示不登记（例如交换链的瞬时渲染目标）。</param>
    /// <param name="rebuild">
    /// 迁移用的重建入口：给定目标设备创建新的后端对象（旧对象已被释放/不可用时）。
    /// 传 <c>null</c> 表示该资源不可迁移。
    /// </param>
    internal VGpuResourceEntry(
        VGpuResourceKind kind,
        object shell,
        IName inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    )
    {
        Kind = kind;
        Shell = shell;
        handle = inner;
        this.table = table;
        this.rebuild = rebuild;
        Name = inner?.Name ?? kind.ToString();

        if (table != null)
            Id = table.Add(this);
    }

    /// <summary>在资源表里的唯一标识（不登记的条目为 0）。</summary>
    public long Id { get; }

    /// <summary>资源种类。</summary>
    public VGpuResourceKind Kind { get; }

    /// <summary>对应的资源壳。</summary>
    public object Shell { get; }

    /// <summary>创建时的名字（释放后仍可读，用于诊断/异常信息）。</summary>
    public string Name { get; }

    /// <summary>是否已经释放。</summary>
    public bool IsReleased => Volatile.Read(ref released) != 0;

    /// <summary>当前有效的后端对象（未释放时非 null）。</summary>
    public object Handle => Volatile.Read(ref handle);

    /// <summary>迁移用的重建入口（<c>null</c> = 不可迁移）。</summary>
    internal Func<IGraphicsDevice, object, object> Rebuild => rebuild;

    /// <summary>
    /// 把当前有效后端对象换成 <paramref name="newHandle"/>，返回旧对象（切换时用）。
    /// </summary>
    internal object SwapHandle(object newHandle) => Interlocked.Exchange(ref handle, newHandle);

    /// <summary>
    /// 解析当前有效的后端对象。
    /// </summary>
    /// <exception cref="ObjectDisposedException">条目已释放（终态，不会复活）。</exception>
    public object Resolve()
    {
        if (Volatile.Read(ref released) != 0)
            throw new ObjectDisposedException(Name);

        return Volatile.Read(ref handle);
    }

    /// <summary>
    /// 置为已释放（终态）并交出后端对象的所有权。
    /// </summary>
    /// <returns>后端对象；已经释放过时返回 <c>null</c>，调用方不应再释放它。</returns>
    public object Release()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return null;

        var inner = Interlocked.Exchange(ref handle, null);
        table?.Remove(Id);
        return inner;
    }
}
