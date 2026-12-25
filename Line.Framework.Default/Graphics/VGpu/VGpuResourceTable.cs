using System.Collections.Concurrent;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 托管资源表：所有通过 <see cref="VGraphicsDevice"/> 创建的资源条目都登记在这里。
/// <para>
/// <b>它就是池</b>：表对壳是强引用（条目持有壳），所以调用方丢掉引用不会回收资源 ——
/// 资源还在表里，可以再查回来（<see cref="GetAll{T}"/> / <see cref="TryGet{T}"/>）。
/// 只有显式释放（壳的 <c>Dispose</c>，或设备的 <c>DisposeWhenIdle</c>）才会摘除。
/// </para>
/// <para>
/// <b>查询是快照</b>：<see cref="GetAll{T}"/> 返回列表副本，但里面的壳是活着的同一个实例
/// （引用相等）。查询在任何时刻都安全 —— 若某个资源正在迁移，使用它时照常走解析流程。
/// </para>
/// <para>
/// 线程安全：内部是 <see cref="ConcurrentDictionary{TKey, TValue}"/>。
/// </para>
/// </summary>
public sealed class VGpuResourceTable
{
    private readonly ConcurrentDictionary<long, VGpuResourceEntry> entries = new();
    private long nextId;

    /// <summary>归属的 VGraphicsDevice（条目用它判断是否处在切换窗口里）。</summary>
    internal VGraphicsDevice Device { get; set; }

    /// <summary>当前登记的资源数量。</summary>
    public int Count => entries.Count;

    internal long Add(VGpuResourceEntry entry)
    {
        var id = Interlocked.Increment(ref nextId);
        entries[id] = entry;
        return id;
    }

    internal void Remove(long id)
    {
        entries.TryRemove(id, out _);
    }

    /// <summary>当前登记的全部条目（供设备整体释放用；不对外暴露）。</summary>
    internal VGpuResourceEntry[] SnapshotEntries() => [.. entries.Values];

    /// <summary>
    /// 取出全部指定类型的资源壳（例如 <c>GetAll&lt;VGpuTexture&gt;()</c>）。
    /// 返回列表副本；元素是活着的壳本身。
    /// </summary>
    public IReadOnlyList<T> GetAll<T>()
        where T : class
    {
        var result = new List<T>();
        foreach (var entry in entries.Values)
        {
            if (!entry.IsReleased && entry.Shell is T shell)
                result.Add(shell);
        }
        return result;
    }

    /// <summary>
    /// 按 id 查资源壳；已释放或 id 不存在时返回 <c>false</c>。
    /// <para>
    /// id 来自各资源壳的 <c>Id</c> 属性（例如 <c>texture.Id</c>），先 <see cref="GetAll{T}"/>
    /// 枚举到壳、再拿它的 <c>Id</c> 反查即可。
    /// </para>
    /// </summary>
    public bool TryGet<T>(long id, out T shell)
        where T : class
    {
        if (
            entries.TryGetValue(id, out var entry)
            && !entry.IsReleased
            && entry.Shell is T found
        )
        {
            shell = found;
            return true;
        }

        shell = null;
        return false;
    }
}
