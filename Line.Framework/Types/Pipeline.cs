namespace Line.Framework.Types;

/// <summary>
/// 有序的环节集合：按 <see cref="IPipelineItem{T}.Priority"/> 升序执行，
/// 相同优先级按加入先后执行，任一环节返回 <c>false</c> 即中断本轮。
/// <para>
/// <b>本类自身也是 <see cref="IPipelineItem{T}"/></b>，因此管线可以嵌进管线：
/// 外层把一整段布局规则当成一个环节用，优先级与中断语义在外层同样成立。
/// 为了避免自引用导致的无限递归，运行中的管线被再次进入会立刻抛异常
/// （A 嵌在 B 里、B 又嵌在 A 里同样会被这条拦住）。
/// </para>
/// <para>
/// <b>顺序的稳定性</b>：排序键的第二段是自增序号，不是列表下标。下标在
/// <see cref="Remove"/> 之后会整体前移，而序号永不复用 —— 这保证「同优先级的相对顺序」
/// 在任何增删次序下都是确定的，布局结果不会因为一次移除而整体跳位。
/// </para>
/// <para>
/// <b>线程</b>：状态由一把私有锁保护，执行由独立的运行门串行化；执行环节时
/// <b>不持有</b>状态锁，所以父管线嵌子管线、子管线又通知父管线（例如改优先级）
/// 不会产生锁顺序死锁。同一线程内允许在环节里增删，本轮仍按进入时的快照执行。
/// </para>
/// </summary>
/// <typeparam name="T">上下文类型（引用类型）</typeparam>
public sealed class Pipeline<T> : IPipelineItem<T>
{
    private readonly Lock _gate = new();
    private readonly Lock _runGate = new();
    private readonly List<Entry> _entries = [];

    /// <summary>排序结果缓存；结构或任一环节更新时作废。</summary>
    private IPipelineItem<T>[] _snapshot;

    private int _nextSequence;
    private bool _running;
    private int _priority;

    private readonly struct Entry(IPipelineItem<T> item, int sequence)
    {
        public readonly IPipelineItem<T> Item = item;
        public readonly int Sequence = sequence;
    }

    /// <summary>环节数量。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <inheritdoc/>
    public int Priority
    {
        get
        {
            lock (_gate)
                return _priority;
        }
        set
        {
            Action<IPipelineItem<T>> handler;
            lock (_gate)
            {
                if (_priority == value)
                    return;
                _priority = value;
                handler = onUpdate;
            }
            handler?.Invoke(this);
        }
    }

    /// <inheritdoc/>
    /// <remarks>管线被当作父管线的一环时，收到的是<b>发生变化的那个子环节</b>。</remarks>
    private Action<IPipelineItem<T>> onUpdate;

    public event Action<IPipelineItem<T>> OnUpdate
    {
        add
        {
            lock (_gate)
                onUpdate += value;
        }
        remove
        {
            lock (_gate)
                onUpdate -= value;
        }
    }

    /// <summary>
    /// 加入一个环节。
    /// </summary>
    /// <returns>已存在（同一实例）时返回 <c>false</c>，不做任何改动。</returns>
    public bool Add(IPipelineItem<T> item)
    {
        ArgumentNullException.ThrowIfNull(item);

        lock (_gate)
        {
            // 同一实例加两次会让它在快照里出现两遍，表现为“这个环节被执行了两次”
            // （布局项会写两次 Slot，虽然幂等，但 filter 之类会重复统计）。
            for (int i = 0; i < _entries.Count; i++)
                if (ReferenceEquals(_entries[i].Item, item))
                    return false;

            _entries.Add(new Entry(item, _nextSequence++));
            item.OnUpdate += HandleItemUpdated;
            Invalidate();
            return true;
        }
    }

    /// <summary>
    /// 移除一个环节。
    /// </summary>
    /// <returns>不在集合里时返回 <c>false</c>。</returns>
    public bool Remove(IPipelineItem<T> item)
    {
        ArgumentNullException.ThrowIfNull(item);

        lock (_gate)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!ReferenceEquals(_entries[i].Item, item))
                    continue;

                _entries[i].Item.OnUpdate -= HandleItemUpdated;
                _entries.RemoveAt(i);
                Invalidate();
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 清空全部环节（会解除对外的更新订阅）。
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var e in _entries)
                e.Item.OnUpdate -= HandleItemUpdated;

            if (_entries.Count == 0)
                return;

            _entries.Clear();
            Invalidate();
        }
    }

    /// <summary>
    /// 是否包含该环节。
    /// </summary>
    public bool Contains(IPipelineItem<T> item)
    {
        lock (_gate)
        {
            foreach (var e in _entries)
                if (ReferenceEquals(e.Item, item))
                    return true;
            return false;
        }
    }

    /// <summary>
    /// 依次执行全部环节。
    /// </summary>
    /// <param name="ctx">上下文，<b>就地修改</b>，原样返回</param>
    /// <returns><paramref name="ctx"/> 本身（便于链式书写）</returns>
    /// <exception cref="InvalidOperationException">本管线正处于执行中（自引用或循环嵌套）</exception>
    public T Run(T ctx)
    {
        // 上下文是引用类型；对值类型闭包这里恒为 false，不做额外处理。
        if (ctx is null)
            throw new ArgumentNullException(nameof(ctx));

        // 快照是缓冲复用的：运行期间有人 Add/Remove 是允许的（不会炸集合修改），
        // 但本轮仍然按进入时的成员执行 —— 这样可以保证“同一帧内管线版本一致”，
        // 避免某个环节改动了管线之后，后续环节看到的是半新半旧的成员集。
        lock (_runGate)
        {
            IPipelineItem<T>[] items;
            lock (_gate)
            {
                if (_running)
                    throw new InvalidOperationException(
                        "Pipeline is already running. A pipeline nested inside itself would recurse forever."
                    );

                _running = true;
                items = GetSnapshot();
            }

            try
            {
                for (int i = 0; i < items.Length; i++)
                    if (!items[i].Do(ctx))
                        break;
                return ctx;
            }
            finally
            {
                lock (_gate)
                    _running = false;
            }
        }
    }

    /// <inheritdoc/>
    public bool Do(T ctx)
    {
        Run(ctx);
        // 作为外层管线的一环，嵌套管线本身不中断 —— 它已经把内部的 false 消化在自己那一层。
        return true;
    }

    private void HandleItemUpdated(IPipelineItem<T> item)
    {
        Action<IPipelineItem<T>> handler;
        lock (_gate)
        {
            // 优先级可能在 Do 里被改写（例如“按内容长度重排”这类 item），
            // 所以任何环节更新都作废排序快照，而不仅仅依赖结构变化。
            Invalidate();
            handler = onUpdate;
        }
        handler?.Invoke(item);
    }

    private void Invalidate() => _snapshot = null;

    private IPipelineItem<T>[] GetSnapshot()
    {
        if (_snapshot != null)
            return _snapshot;

        var sorted = _entries.ToArray();

        // Array.Sort 不是稳定排序：同优先级的相对次序由序号比较决定，
        // 所以结果唯一且与增删次序无关（不依赖 sort 的稳定性）。
        Array.Sort(
            sorted,
            static (a, b) =>
            {
                int c = a.Item.Priority.CompareTo(b.Item.Priority);
                return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
            }
        );

        var result = new IPipelineItem<T>[sorted.Length];
        for (int i = 0; i < sorted.Length; i++)
            result[i] = sorted[i].Item;

        _snapshot = result;
        return result;
    }
}
