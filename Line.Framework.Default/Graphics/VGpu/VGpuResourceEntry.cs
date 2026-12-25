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

    // ---- 切换（异步迁移）期间的「待定后端对象」与待补放操作 ----
    // 迁移期间旧句柄继续给旧卡用（渲染不中断）；新后端对象先存在这里，
    // 到交接那一刻再统一换成当前句柄。
    private object pendingHandle;

    private List<Action<object>> pendingOps;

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
        Func<IGraphicsDevice, object, object> rebuild = null,
        Action prewarm = null
    )
    {
        Kind = kind;
        Shell = shell;
        handle = inner;
        this.table = table;
        this.rebuild = rebuild;
        Prewarm = prewarm;
        Name = inner?.Name ?? kind.ToString();
        Owner = table?.Device;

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

    /// <summary>所属的 VGraphicsDevice（不登记的条目为 <c>null</c>）。</summary>
    internal VGraphicsDevice Owner { get; }

    /// <summary>是否已经释放。</summary>
    public bool IsReleased => Volatile.Read(ref released) != 0;

    /// <summary>当前有效的后端对象（未释放时非 null）。</summary>
    public object Handle => Volatile.Read(ref handle);

    /// <summary>迁移用的重建入口（<c>null</c> = 不可迁移）。</summary>
    internal Func<IGraphicsDevice, object, object> Rebuild => rebuild;

    /// <summary>
    /// 迁移前的后台预热（可空）。目前用于着色器：把 GLSL→SPIR-V 的编译挪到后台，
    /// 避免迁移分片里出现一次 100ms 级的编译卡顿。
    /// </summary>
    internal Action Prewarm { get; }

    private int prewarmDone;

    /// <summary>后台预热是否已完成（见 <see cref="Prewarm"/>）。</summary>
    internal bool PrewarmDone => Volatile.Read(ref prewarmDone) != 0;

    /// <summary>标记后台预热完成（可开始迁移本条目）。</summary>
    internal void MarkPrewarmDone() => Volatile.Write(ref prewarmDone, 1);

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

    /// <summary>是否已经为「正在进行的切换」建好了待定后端对象。</summary>
    internal bool HasPendingHandle => Volatile.Read(ref pendingHandle) != null;

    /// <summary>待定后端对象（尚未交接时为 null）。</summary>
    internal object PendingHandle => Volatile.Read(ref pendingHandle);

    /// <summary>登记待定后端对象（迁移完成、尚未交接）。</summary>
    internal void SetPendingHandle(object newHandle) => Volatile.Write(ref pendingHandle, newHandle);

    /// <summary>丢弃待定后端对象（失败回滚用），返回它以便调用方释放。</summary>
    internal object TakePendingHandle()
    {
        pendingOps?.Clear();
        return Interlocked.Exchange(ref pendingHandle, null);
    }

    /// <summary>
    /// 交接：把待定后端对象换成当前句柄，返回旧句柄（没有待定对象时返回 <c>null</c>）。
    /// </summary>
    internal object CommitPending()
    {
        var pending = Interlocked.Exchange(ref pendingHandle, null);
        if (pending == null)
            return null;

        pendingOps?.Clear();
        return Interlocked.Exchange(ref handle, pending);
    }

    /// <summary>
    /// 迁移期解析依赖用：优先待定对象（它已经在新设备上），否则退回当前句柄。
    /// 只应在重建新后端对象的上下文里用（见 <see cref="VGpuUnwrap.Res{T}"/>）。
    /// </summary>
    internal object ResolvePending()
    {
        if (Volatile.Read(ref released) != 0)
            throw new ObjectDisposedException(Name);

        return Volatile.Read(ref pendingHandle) ?? Volatile.Read(ref handle);
    }

    /// <summary>
    /// 把一次「会改资源内容的操作」补到新后端上：
    /// 该资源已经有待定对象就立刻应用，否则先排队（迁完立刻补放）。
    /// </summary>
    internal void ApplyPendingOp(Action<object> op)
    {
        var pending = Volatile.Read(ref pendingHandle);
        if (pending != null)
        {
            op(pending);
            return;
        }

        (pendingOps ??= []).Add(op);
    }

    /// <summary>迁移完成后补放迁移期间排队的操作。</summary>
    internal void DrainPendingOps()
    {
        var pending = Volatile.Read(ref pendingHandle);
        if (pending == null || pendingOps is not { Count: > 0 } ops)
            return;

        foreach (var op in ops)
            op(pending);

        ops.Clear();
    }

    /// <summary>
    /// 置为已释放（终态）并交出后端对象的所有权。
    /// </summary>
    /// <returns>后端对象；已经释放过时返回 <c>null</c>，调用方不应再释放它。</returns>
    public object Release()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return null;

        pendingOps?.Clear();
        (Interlocked.Exchange(ref pendingHandle, null) as IDisposable)?.Dispose();

        var inner = Interlocked.Exchange(ref handle, null);
        table?.Remove(Id);
        return inner;
    }
}
