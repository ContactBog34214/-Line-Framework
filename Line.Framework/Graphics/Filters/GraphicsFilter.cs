using Line.Framework.Types;

namespace Line.Framework.Graphics.Filters;

/// <summary>原地修改材质的滤镜委托（泛型材质的通用形态）。</summary>
public delegate void GraphicsFilterDelegate<TMaterial>(ref TMaterial material);

/// <summary>
/// 泛型滤镜：包装一个「输入材质并原地更改」的委托。
/// <para>值类型包装，管线持有它不产生额外间接层；可从委托隐式转换。</para>
/// </summary>
public readonly struct GraphicsFilter<TMaterial>
{
    private readonly GraphicsFilterDelegate<TMaterial> apply;

    public GraphicsFilter(GraphicsFilterDelegate<TMaterial> apply)
    {
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
    }

    public bool IsEmpty => apply == null;

    /// <summary>把滤镜应用到材质上（原地修改）。</summary>
    public void Apply(ref TMaterial material)
    {
        if (apply == null)
            return;
        apply(ref material);
    }

    public static implicit operator GraphicsFilter<TMaterial>(GraphicsFilterDelegate<TMaterial> apply) =>
        new(apply);
}

/// <summary>像素材质滤镜的公共接口（预设滤镜与自定义滤镜都实现它）。</summary>
public interface IPixelFilter
{
    /// <summary>滤镜名（调试/显示）。</summary>
    string Name { get; }

    /// <summary>是否启用（禁用时 <see cref="FilterContainer"/> 跳过它）。</summary>
    bool Enabled { get; set; }

    /// <summary>原地处理材质。</summary>
    void Apply(ref PixelMaterial material);
}

/// <summary>
/// 像素材质滤镜的抽象基类：统一 <see cref="Enabled"/> 开关与名称。
/// </summary>
public abstract class PixelFilter : IPixelFilter
{
    /// <inheritdoc />
    public virtual string Name => GetType().Name;

    private volatile bool enabled = true;

    /// <inheritdoc />
    /// <remarks>可能在其他线程切换，用 volatile 字段保证可见性。</remarks>
    public bool Enabled
    {
        get => enabled;
        set => enabled = value;
    }

    /// <inheritdoc />
    public abstract void Apply(ref PixelMaterial material);
}

/// <summary>
/// 滤镜管线容器：一条有序管线，按添加顺序把滤镜应用到输入材质上（原地修改）。
/// <para>
/// 非泛型 <see cref="FilterContainer"/> 操作 <see cref="PixelMaterial"/>；泛型
/// <see cref="FilterContainer{TMaterial}"/> 可用于任意材质类型（含自定义材质）。
/// 支持增删、按索引访问、启用/禁用单个滤镜，以及把另一条管线整体追加进来。
/// </para>
/// </summary>
public class FilterContainer<TMaterial>
{
    private readonly List<GraphicsFilter<TMaterial>> filters = [];

    /// <summary>容器内部同步对象（派生类扩展自己的附加状态时共用同一把锁，保证多步操作原子）。</summary>
    protected internal readonly object Gate = new();

    /// <summary>滤镜数量。</summary>
    public int Count
    {
        get
        {
            lock (Gate)
                return filters.Count;
        }
    }

    /// <summary>追加一个滤镜。</summary>
    public void Add(GraphicsFilter<TMaterial> filter)
    {
        lock (Gate)
            filters.Add(filter);
    }

    /// <summary>在指定位置插入滤镜。</summary>
    public void Insert(int index, GraphicsFilter<TMaterial> filter)
    {
        lock (Gate)
            filters.Insert(index, filter);
    }

    /// <summary>移除与给定滤镜相等的第一个条目。</summary>
    public virtual bool Remove(GraphicsFilter<TMaterial> filter)
    {
        lock (Gate)
            return filters.Remove(filter);
    }

    /// <summary>移除指定位置的滤镜。</summary>
    public virtual void RemoveAt(int index)
    {
        lock (Gate)
            filters.RemoveAt(index);
    }

    /// <summary>清空管线。</summary>
    public virtual void Clear()
    {
        lock (Gate)
            filters.Clear();
    }

    /// <summary>按索引取/替换滤镜。</summary>
    public virtual GraphicsFilter<TMaterial> this[int index]
    {
        get
        {
            lock (Gate)
                return filters[index];
        }
        set
        {
            lock (Gate)
                filters[index] = value;
        }
    }

    /// <summary>把另一条管线里的滤镜按顺序追加到末尾。</summary>
    public virtual void AddRange(FilterContainer<TMaterial> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        AddFilters(other.SnapshotFilters());
    }

    /// <summary>原子取当前滤镜列表快照（供派生类在需要时同步扫描）。</summary>
    protected internal GraphicsFilter<TMaterial>[] SnapshotFilters()
    {
        lock (Gate)
            return filters.ToArray();
    }

    /// <summary>把快照里的滤镜原子追加进管线（调用方已持有 Gate 时同样安全，Monitor 可重入）。</summary>
    protected void AddFilters(GraphicsFilter<TMaterial>[] snapshot)
    {
        lock (Gate)
            filters.AddRange(snapshot);
    }

    /// <summary>把管线按顺序应用到材质上（原地修改）。</summary>
    public void Apply(ref TMaterial material)
    {
        GraphicsFilter<TMaterial>[] snapshot;
        lock (Gate)
            snapshot = filters.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i].Apply(ref material);
    }

}

/// <summary>
/// 像素材质滤镜管线（预设滤镜 / <see cref="IPixelFilter"/> 可直接加入）。
/// </summary>
public sealed class FilterContainer : FilterContainer<PixelMaterial>
{
    // 记录 IPixelFilter 包装出的委托，支持按滤镜对象移除（而不只是按索引）。
    private readonly Dictionary<IPixelFilter, GraphicsFilter<PixelMaterial>> wrappers = new();

    /// <summary>添加一个实现 <see cref="IPixelFilter"/> 的滤镜（预设或自定义）；同一实例重复添加会被忽略。</summary>
    public void Add(IPixelFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (Gate)
        {
            if (wrappers.ContainsKey(filter))
                return; // 已经在管线里：不重复添加，避免产生无法按滤镜移除的孤儿包装器
            GraphicsFilter<PixelMaterial> wrapper = new(
                (ref PixelMaterial m) =>
                {
                    if (filter.Enabled)
                        filter.Apply(ref m);
                }
            );
            wrappers[filter] = wrapper;
            Add(wrapper);
        }
    }

    /// <summary>移除先前用 <see cref="Add(IPixelFilter)"/> 添加的滤镜。</summary>
    public bool Remove(IPixelFilter filter)
    {
        if (filter == null)
            return false;
        lock (Gate)
        {
            if (!wrappers.Remove(filter, out var wrapper))
                return false;
            return Remove(wrapper);
        }
    }

    /// <inheritdoc />
    public override void Clear()
    {
        lock (Gate)
        {
            wrappers.Clear();
            base.Clear();
        }
    }

    /// <inheritdoc />
    public override void AddRange(FilterContainer<PixelMaterial> other)
    {
        ArgumentNullException.ThrowIfNull(other);

        // 1) 在 other.Gate 下一次锁定里同时快照 filters 与 wrappers（保证两者一致）。
        GraphicsFilter<PixelMaterial>[] filterSnapshot;
        List<KeyValuePair<IPixelFilter, GraphicsFilter<PixelMaterial>>> wrapperSnapshot = null;
        lock (other.Gate)
        {
            filterSnapshot = other.SnapshotFilters();
            if (other is FilterContainer pixelOther)
                wrapperSnapshot = new(pixelOther.wrappers);
        }

        // 反查包装器 → IPixelFilter，便于跳过目标容器里已存在的同一滤镜（避免重复包装）
        Dictionary<GraphicsFilter<PixelMaterial>, IPixelFilter> reverse = null;
        if (wrapperSnapshot != null)
        {
            reverse = new(wrapperSnapshot.Count);
            foreach (var kv in wrapperSnapshot)
                reverse[kv.Value] = kv.Key;
        }

        // 2) 在同一把目标锁内一次性更新 filters 与 wrappers（两步原子，无中间间隙）。
        lock (Gate)
        {
            foreach (var f in filterSnapshot)
            {
                if (reverse != null && reverse.TryGetValue(f, out var pf))
                {
                    if (wrappers.ContainsKey(pf))
                        continue; // 目标里已经有同一 IPixelFilter：跳过，避免留下无法按对象移除的旧包装
                    wrappers[pf] = f;
                }
                Add(f);
            }
        }
    }

    /// <inheritdoc />
    public override bool Remove(GraphicsFilter<PixelMaterial> filter)
    {
        lock (Gate)
        {
            bool removed = base.Remove(filter);
            if (removed)
                PruneWrappers();
            return removed;
        }
    }

    /// <inheritdoc />
    public override void RemoveAt(int index)
    {
        lock (Gate)
        {
            base.RemoveAt(index);
            PruneWrappers();
        }
    }

    /// <inheritdoc />
    public override GraphicsFilter<PixelMaterial> this[int index]
    {
        get => base[index];
        set
        {
            lock (Gate)
            {
                base[index] = value;
                PruneWrappers();
            }
        }
    }

    /// <summary>基类增删/替换后清理已不在管线里的包装器映射（调用方已持有 Gate）。</summary>
    private void PruneWrappers()
    {
        if (wrappers.Count == 0)
            return;
        var current = new HashSet<GraphicsFilter<PixelMaterial>>(SnapshotFilters());
        List<IPixelFilter> dead = null;
        foreach (var kv in wrappers)
        {
            if (!current.Contains(kv.Value))
                (dead ??= new()).Add(kv.Key);
        }
        if (dead != null)
        {
            foreach (var k in dead)
                wrappers.Remove(k);
        }
    }

    /// <summary>
    /// 对 <see cref="PixelMaterial"/> 应用管线（原地修改）并返回结果材质。
    /// 滤镜允许通过 <c>ref</c> 替换材质引用，返回结果保证替换能传回调用方。
    /// </summary>
    public PixelMaterial Apply(PixelMaterial material)
    {
        Apply(ref material);
        return material;
    }

    /// <summary>对材质副本应用管线并返回结果（不修改输入材质）。</summary>
    public PixelMaterial ApplyCopy(PixelMaterial source)
    {
        var clone = source.Clone();
        Apply(ref clone);
        return clone;
    }
}
