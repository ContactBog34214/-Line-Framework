using TedToolkit.Annotations.Documentations;

namespace Line.Framework.Graphics.Filters;

/// <summary>
/// 纹理滤镜管线：一条有序管线，按顺序把 <see cref="ITextureFilter"/> 应用到输入纹理上。
/// <para>
/// <b>按级缓存</b>：每一级都记着「上次的输入（纹理引用 + 输入版本）」「上次的滤镜版本 + 启用状态」
/// 和它自己的输出纹理。再次 <see cref="Apply"/> 时：
/// <list type="bullet">
/// <item>这一级没变（输入没换、输入版本没变、滤镜版本没变、启用状态没变）→ 直接复用它的输出，
///       不跑 GPU；下游的输入也就没变，同样能继续复用。</item>
/// <item>这一级变了 → 跑它；并且<b>从这一级往后</b>的所有级都必须重跑（它们的输入换成了新纹理）。
///       这就是「改了管线就从被更改的地方开始」。</item>
/// </list>
/// 启用状态变化、增删滤镜都会让 <see cref="StructureVersion"/> +1（也属于「管线变了」）。
/// </para>
/// </summary>
public sealed class TextureFilterPipeline : IDisposable
{
    private readonly object gate = new();
    private readonly List<ITextureFilter> filters = [];

    /// <summary>结构版本：增删滤镜、切换启用状态时 +1。</summary>
    private long structureVersion;

    // ---- 每级缓存（下标与 filters 一一对应；只在 Apply 时读写） ----
    private sealed class StageCache
    {
        public ITexture Input;
        public long InputVersion = long.MinValue;
        public long FilterVersion = long.MinValue;
        public bool Enabled;
        public ITexture Output; // Enabled = false 时永远是 null（直通）
    }

    private StageCache[] caches = [];

    /// <summary>滤镜数量。</summary>
    public int Count
    {
        get
        {
            lock (gate)
                return filters.Count;
        }
    }

    /// <summary>结构版本（增删 / 启停变化时 +1）。</summary>
    public long StructureVersion => Interlocked.Read(ref structureVersion);

    /// <summary>追加一个滤镜。</summary>
    public void Add(ITextureFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (gate)
        {
            if (filters.Contains(filter))
                return;
            filters.Add(filter);
            caches = new StageCache[filters.Count];
            for (int i = 0; i < caches.Length; i++)
                caches[i] = new StageCache();
            Interlocked.Increment(ref structureVersion);
        }
    }

    /// <summary>移除一个滤镜（按引用）。</summary>
    public bool Remove(ITextureFilter filter)
    {
        if (filter == null)
            return false;
        lock (gate)
        {
            int index = filters.IndexOf(filter);
            if (index < 0)
                return false;
            filters.RemoveAt(index);
            caches = new StageCache[filters.Count];
            for (int i = 0; i < caches.Length; i++)
                caches[i] = new StageCache();
            Interlocked.Increment(ref structureVersion);
            return true;
        }
    }

    /// <summary>清空管线。</summary>
    public void Clear()
    {
        lock (gate)
        {
            if (filters.Count == 0)
                return;
            filters.Clear();
            caches = [];
            Interlocked.Increment(ref structureVersion);
        }
    }

    /// <summary>当前滤镜快照。</summary>
    public ITextureFilter[] Snapshot()
    {
        lock (gate)
            return filters.ToArray();
    }

    /// <summary>
    /// 依次处理：只从「第一个失效的级」开始重跑，前面的复用缓存输出。
    /// </summary>
    /// <param name="device">图形设备（滤镜在它上面创建/提交资源）。</param>
    /// <param name="input">输入纹理。</param>
    /// <param name="inputVersion">输入内容版本（输入内容变了就换一个新的版本号）。</param>
    /// <returns>最终纹理；管线里没有启用的滤镜时就是 <paramref name="input"/> 本身。</returns>
    [ThreadAffinity("必须在渲染线程调用（滤镜在其上创建/提交 GPU 资源）。")]
    [SideEffect(SideEffectKind.INSTANCE_STATE_MUTATION, "更新各级缓存并可能重建滤镜输出纹理。")]
    public ITexture Apply(IGraphicsDevice device, ITexture input, long inputVersion)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (input == null)
            return null;

        ITextureFilter[] snapshot;
        StageCache[] stageCaches;
        lock (gate)
        {
            if (filters.Count == 0)
                return input;
            snapshot = filters.ToArray();
            if (caches.Length != snapshot.Length)
            {
                caches = new StageCache[snapshot.Length];
                for (int i = 0; i < caches.Length; i++)
                    caches[i] = new StageCache();
            }
            stageCaches = caches;
        }

        ITexture current = input;
        long currentVersion = inputVersion;
        bool upstreamChanged = false; // 上一级重跑过 → 本级的输入换了，必须跟着重跑

        for (int i = 0; i < snapshot.Length; i++)
        {
            var filter = snapshot[i];
            var cache = stageCaches[i];

            if (!filter.Enabled)
            {
                // 直通：不跑、不占输出纹理
                if (cache.Enabled)
                {
                    cache.Enabled = false;
                    upstreamChanged = true; // 这一级从「有输出」变成了直通 → 下游输入换了
                }
                cache.Output = null;
                cache.Input = current;
                cache.InputVersion = currentVersion;
                cache.FilterVersion = filter.Version;
                continue;
            }

            bool reusable =
                !upstreamChanged
                && cache.Enabled
                && ReferenceEquals(cache.Input, current)
                && cache.InputVersion == currentVersion
                && cache.FilterVersion == filter.Version
                && cache.Output != null;

            if (reusable)
            {
                current = cache.Output; // 复用（版本不变：下游的输入也没变）
                continue;
            }

            // 这一级要重跑
            var output = filter.Apply(device, current);
            cache.Enabled = true;
            cache.Input = current;
            cache.InputVersion = currentVersion;
            cache.FilterVersion = filter.Version;
            cache.Output = output;

            current = output;
            currentVersion = ++versionCounter; // 新的输出 = 新的内容版本，下游必须重跑
            upstreamChanged = true;
        }

        return current;
    }

    /// <summary>每次滤镜产出新纹理时用的内容版本（单调递增，全局即可）。</summary>
    private long versionCounter;

    /// <summary>
    /// 释放管线：<b>连同管线里的滤镜一起 Dispose</b>（滤镜自己持有 GPU 资源：离屏目标、着色器、管线…）。
    /// <para>滤镜的 Dispose 应走设备的延迟释放（<c>DisposeWhenIdle</c>），别在 GPU 还在用的时候直接销毁。</para>
    /// </summary>
    public void Dispose()
    {
        ITextureFilter[] snapshot;
        lock (gate)
        {
            snapshot = filters.ToArray();
            filters.Clear();
            caches = [];
        }

        foreach (var f in snapshot)
        {
            try
            {
                f.Dispose();
            }
            catch
            {
                // 单个滤镜释放失败不影响其余
            }
        }
    }
}
