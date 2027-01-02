using System.Collections.Concurrent;
using System.Diagnostics;
using TedToolkit.Annotations.Documentations;

namespace Line.Framework.Resource;

/// <summary>
/// 资产管理器
/// </summary>
[ThreadSafety(ThreadSafetyKind.CONDITIONALLY_THREAD_SAFE, "内部共享集合由 FrameworkSync.Gate 与并发字典保护；资源 Release 通过 Dispatcher 封送到所属线程。")]
public class ResourceManager : IDisposable, IResourceProvider
{
    [Idempotent]
    [SideEffect(SideEffectKind.RESOURCE_RELEASE, "释放全部已加载资源并停止自动回收定时器。")]
    public virtual void Dispose()
    {
        lock (FrameworkSync.Gate)
            DisposeCore();
    }

    private void DisposeCore()
    {
        if (IsDisposed)
            return;

        // 先停掉自动回收定时器并标记销毁：否则定时器可能在释放过程中
        // 又投递一批回收任务进来。Timer 本身也必须 Dispose ——
        // 它持有 ResourceManager 的引用，漏掉会让每创建一个管理器
        //（例如每个 ruleset 的独立 ResourceManager）就永久泄漏一条定时器。
        IsDisposed = true;
        StopReleaseTimer();

        List<IResource> resources = [];
        resources.AddRange(Resources.Values);
        foreach (var i in resources)
        {
            try
            {
                i.Release();
                i.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"{ex}");
            }
        }
        Resources.Clear();
        Rs.Clear();
        Pins.Clear();
        Types.Clear();
    }

    private bool _isDisposed;

    public bool IsDisposed
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _isDisposed;
        }
        protected set
        {
            lock (FrameworkSync.Gate)
                _isDisposed = value;
        }
    }
    readonly ConcurrentDictionary<string, IResource> Resources = [];

    private bool autoReleaseResources = true;

    /// <summary>
    /// 是否在后台按 <see cref="IdleThreshold"/> 自动回收闲置资源。
    /// <para>
    /// 关闭时<b>不再保留定时器</b>（原来无论开关，每个管理器都会一直挂着
    /// 一条 1.5s 的 Timer 回调）：<c>ResourceModule</c> 默认就是关闭，
    /// 现在这些管理器不再产生周期性唤醒。
    /// </para>
    /// </summary>
    public bool AutoReleaseResources
    {
        get
        {
            lock (FrameworkSync.Gate)
                return autoReleaseResources;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (autoReleaseResources == value)
                    return;

                autoReleaseResources = value;
                if (value)
                    EnsureReleaseTimer();
                else
                    StopReleaseTimer();
            }
        }
    }

    /// <summary>
    /// 资源空闲多久之后才允许被自动释放。
    /// <para>
    /// <b>必须有绝对下限</b>：字体这类资源的重载代价是「重新解析整个 TTF +
    /// 重建全部已用字形纹理」，几十秒级；把阈值设成按使用次数缩放（曾经是
    /// <c>NumGet * 300</c> 毫秒）会让「刚用过」等于「立刻可回收」。
    /// </para>
    /// <para>
    /// 默认 60 秒：装配期反复取用不会触发，长时间闲置的表单/关卡资源仍能被回收。
    /// </para>
    /// </summary>
    public TimeSpan IdleThreshold { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 每个资产的使用统计。自动回收跑在资源线程上，而
    /// <see cref="GetResource{T}"/> 可能在加载线程/渲染线程上同时更新，
    /// 因此必须是并发字典 —— 原来的普通 <see cref="Dictionary{TKey,TValue}"/>
    /// 在两边同时写时可能损坏内部结构。
    /// </summary>
    readonly ConcurrentDictionary<string, (ulong LastGetTime, ulong NumGet)> Rs = [];

    /// <summary>
    /// 外部引用计数：&gt; 0 的资源不会被自动回收。
    /// <para>
    /// 用途：UI 内容缓存会把 <c>IResourceSet</c> 烘进顶点，之后很长时间
    /// 不再调用 <see cref="GetResource{T}"/>，仅凭“最后取用时间”会被误判为
    /// 闲置。控件应在内容构建时 <see cref="Pin"/>（或用
    /// <see cref="AcquireLease"/>）并在内容失效/控件释放时解除。
    /// </para>
    /// <para>
    /// <b>只约束自动回收</b>：显式 <see cref="ReleaseResource"/> /
    /// <see cref="DisposeResource"/> 仍然立即生效。
    /// </para>
    /// </summary>
    readonly ConcurrentDictionary<string, int> Pins = [];

    readonly ConcurrentDictionary<string, ResourceType> Types = [];
    readonly ConcurrentDictionary<string, string> Aliases = [];
    readonly Stopwatch sw = new();

    private readonly object timerGate = new();
    private Timer releaseTimer;
    private bool warnedNoDispatcher;

    /// <summary>
    /// 把「释放闲置资源」这批工作封送到资源所属线程的回调。
    /// <para>
    /// <b>必须设置</b>：本类的清理定时器跑在线程池上，而 <see cref="IResource.Release"/>
    /// 对纹理 / 字体来说会释放 GPU 资源 —— SDL3 要求这类调用与渲染同线程，
    /// 否则会静默写坏堆（134 / 画面花块）。
    /// </para>
    /// <para>
    /// 传 <c>null</c> 表示就地执行。只有在「没有任何 GPU 资源」的场合
    ///（例如纯逻辑测试）才可以留空。
    /// </para>
    /// </summary>
    public Action<Action> Dispatcher { get; set; }

    public ResourceManager()
    {
        sw.Start();
        EnsureReleaseTimer();
    }

    private void EnsureReleaseTimer()
    {
        lock (timerGate)
        {
            if (IsDisposed || !autoReleaseResources || releaseTimer != null)
                return;

            releaseTimer = new Timer(OnReleaseTimer, null, 1500, 1500);
        }
    }

    private void StopReleaseTimer()
    {
        Timer timer;
        lock (timerGate)
        {
            timer = releaseTimer;
            releaseTimer = null;
        }

        timer?.Dispose();
    }

    /// <summary>
    /// 定时器回调。<b>同步方法</b>：它只负责把工作投递出去，
    /// 不在线程池上 await —— 那会让后续的释放语句落在别的线程上。
    /// </summary>
    protected virtual void OnReleaseTimer(object a)
    {
        if (!AutoReleaseResources || IsDisposed)
            return;

        // 没有 Dispatcher 就不能在定时器线程上做自动回收：
        // 纹理/字体释放是 GPU 调用，SDL3 要求与渲染线程一致，
        // 放错线程会静默写坏堆（139 / 画面花块）。
        // 纯 CPU 的调用方可以设置 Dispatcher = work => work() 显式允许就地执行。
        if (Dispatcher is not { } dispatch)
        {
            if (!warnedNoDispatcher)
            {
                warnedNoDispatcher = true;
                Log.Debug(
                    "[ResourceManager] auto-release is disabled: no Dispatcher is set "
                        + "(GPU resource release must run on the resource thread)."
                );
            }

            return;
        }

        try
        {
            dispatch(() => ReleaseIdleResources());
        }
        catch (Exception ex)
        {
            Log.Error($"[ResourceManager] failed to enqueue idle release: {ex}");
        }
    }

    /// <summary>
    /// 向资产管理器添加新(外来)资产
    /// </summary>
    /// <param name="资产ID"></param>
    /// <param name="资产对象"></param>
    public virtual void AddResource(string id, IResource res)
    {
        if (res == null)
        {
            return;
        }
        lock (FrameworkSync.Gate)
        {
            if (Resources.TryGetValue(id, out var obj))
            {
                obj.Release();
                obj.Dispose();
                Resources.TryRemove(id, out _);

                // 旧资源上的引用不转移到同名新资源。
                Pins.TryRemove(id, out _);
            }
            Resources.TryAdd(id, res);

            // 直接覆盖而不是 TryAdd：同名资源替换后旧的使用统计必须重置，
            // 否则新资源会继承旧资源的“最后取用时间”。
            Rs[id] = ((ulong)sw.ElapsedMilliseconds, 0);
        }
    }

    /// <summary>
    /// 获取指定ID 的资产<b>使用句柄</b>（不是资源对象本身）。
    /// <para>
    /// 返回的是 <see cref="IResource.GetHandle"/> 的结果，类型由资源类决定：
    /// <c>RResourceSet</c> → <c>ResourceSetArg</c>，<c>Font</c> → <c>Font</c>。
    /// 因此 <typeparamref name="T"/> 必须写句柄类型，不要写资源类名 ——
    /// 写资源类名会抛 InvalidCastException。
    /// </para>
    /// <para>
    /// 要访问资源对象本身（配置、状态），用 <see cref="GetResourceObject"/>。
    /// </para>
    /// </summary>
    /// <typeparam name="句柄类型"></typeparam>
    /// <param name="资产ID"></param>
    /// <param name="是否在未加载时自动加载"></param>
    /// <returns>资产</returns>
    public virtual async Task<T> GetResource<T>(string id, bool NeedLoaded = true)
    {
        if (id == null)
            return default;

        IResource target;
        lock (FrameworkSync.Gate)
        {
            id = ResolveAlias(id);
            if (!Resources.TryGetValue(id, out var obj))
            {
                return default;
            }
            target = obj;
        }
        if (NeedLoaded)
            await LoadResource(id);
        if (target == default)
            return default;
        // 并发更新使用统计：渲染线程取纹理、加载线程取字体、定时器线程读，
        // 三边都可能同时进来。ConcurrentDictionary 的 AddOrUpdate 保证原子性。
        ulong now = (ulong)sw.ElapsedMilliseconds;
        Rs.AddOrUpdate(id, _ => (now, 1), (_, t) => (now, t.NumGet + 1));
        if (target.IsLoaded)
            return (T)target.GetHandle();
        return default;
    }

    /// <summary>
    /// 增加一个外部引用，阻止该资源被自动回收。
    /// <para>
    /// 每次 <see cref="Pin"/> 必须配对一次 <see cref="Unpin"/>；
    /// 推荐直接用 <see cref="AcquireLease"/> 拿一个可释放的租约。
    /// </para>
    /// </summary>
    /// <param name="id">资产ID。</param>
    /// <returns>资源存在并成功计数时为 true；不存在时返回 false。</returns>
    public bool Pin(string id)
    {
        if (id == null || !Resources.ContainsKey(id))
            return false;

        Pins.AddOrUpdate(id, 1, (_, n) => n + 1);

        // 引用期间视为“正在使用”，避免解除引用后立刻被判定为空闲。
        Touch(id);
        return true;
    }

    /// <summary>减少一个外部引用。<b>只在确实 Pin 过时调用。</b></summary>
    public void Unpin(string id)
    {
        if (id == null || IsDisposed)
            return;

        while (true)
        {
            if (!Pins.TryGetValue(id, out var current))
                return;

            if (current <= 1)
            {
                if (Pins.TryRemove(id, out _))
                    break;

                continue;
            }

            if (Pins.TryUpdate(id, current - 1, current))
                break;
        }

        // 解除引用的时刻重新计时：租约持有期间可能远超 IdleThreshold。
        Touch(id);
    }

    /// <summary>获取可释放的引用租约；资源不存在时返回 <c>null</c>。</summary>
    [Postcondition("返回 null 表示资源不存在；非 null 的租约 Dispose 时解除引用。")]
    [SideEffect(SideEffectKind.INSTANCE_STATE_MUTATION, "增加资源的外部引用计数（Pin）。")]
    public ResourceLease AcquireLease(string id) => Pin(id) ? new ResourceLease(this, id) : null;

    /// <inheritdoc/>
    IResourceLease IResourceProvider.AcquireLease(string id) => AcquireLease(id);

    /// <summary>当前外部引用数（诊断用）。</summary>
    public int GetPinCount(string id) => id != null && Pins.TryGetValue(id, out var n) ? n : 0;

    /// <summary>刷新“最后取用时间”，不改变使用次数。</summary>
    private void Touch(string id)
    {
        ulong now = (ulong)sw.ElapsedMilliseconds;
        Rs.AddOrUpdate(id, _ => (now, 1), (_, t) => (now, t.NumGet));
    }

    /// <summary>
    /// 资源引用租约：<see cref="Dispose"/> 时自动 <see cref="Unpin"/>。
    /// <para>UI 控件在内容构建时拿一个并保存到字段，控件释放或换资源时释放它。</para>
    /// </summary>
    public sealed class ResourceLease : IResourceLease
    {
        private readonly ResourceManager manager;
        private readonly string id;
        private int disposed;

        internal ResourceLease(ResourceManager manager, string id)
        {
            this.manager = manager;
            this.id = id;
        }

        public string Id => id;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            manager.Unpin(id);
        }
    }

    /// <summary>
    /// 加载指定ID的资产
    /// </summary>
    /// <param name="资产ID"></param>
    /// <returns></returns>
    public virtual async Task LoadResource(string id)
    {
        if (id == null)
            return;
        IResource obj;
        lock (FrameworkSync.Gate)
        {
            if (!Resources.TryGetValue(id, out obj))
            {
                return;
            }
        }
        if (!obj.IsLoaded)
            await obj.Load();
    }

    /// <summary>
    /// 获取资产是否加载
    /// </summary>
    /// <param name="资产ID"></param>
    /// <returns>加载状态</returns>
    public virtual bool ResourceIsLoaded(string id)
    {
        if (id == null)
            return false;
        if (!Resources.TryGetValue(id, out var obj))
        {
            return false;
        }
        return obj.IsLoaded;
    }

    /// <summary>
    /// 释放指定资产ID的资源
    /// </summary>
    /// <param name="资产ID"></param>
    /// <returns></returns>
    public virtual async Task ReleaseResource(string id)
    {
        if (id == null)
            return;
        IResource obj;
        lock (FrameworkSync.Gate)
        {
            if (!Resources.TryGetValue(id, out obj))
            {
                return;
            }
        }
        await obj.Release();
    }

    /// <summary>
    /// 获取所有资产的ID
    /// </summary>
    /// <returns>资产ID(List)</returns>
    public virtual List<string> GetAllResourceId()
    {
        List<string> a = [];
        a.AddRange(Resources.Keys);
        return a;
    }

    /// <summary>
    /// 获取资产<b>对象本身</b>（<see cref="IResource"/>），而不是它的使用句柄。
    /// <para>
    /// <b>与 <see cref="GetResource{T}"/> 的区别</b>：后者返回的是
    /// <see cref="IResource.GetHandle"/> 的结果，那个类型与资源类无关 ——
    /// 例如 <c>RResourceSet</c> 的句柄是 <c>ResourceSetArg</c>，
    /// <c>Font</c> 的句柄是 <c>Font</c> 自己。因此
    /// <c>GetResource&lt;RResourceSet&gt;</c> 会抛 InvalidCastException。
    /// </para>
    /// <para>
    /// 需要访问资源对象的<b>配置或状态</b>（如
    /// <c>RResourceSet.EnableMipmap</c>）时用本方法；
    /// 需要拿来绘制时用 <see cref="GetResource{T}"/>。
    /// </para>
    /// </summary>
    /// <param name="id">资产ID。</param>
    /// <returns>资产对象；不存在时返回 null。</returns>
    public virtual IResource GetResourceObject(string id)
    {
        if (id == null)
            return null;
        return Resources.TryGetValue(id, out var obj) ? obj : null;
    }

    /// <summary>
    /// 释放所有不活跃的资产。
    /// <para>
    /// 有 <see cref="Dispatcher"/> 时会先封送过去；否则就地执行。
    /// </para>
    /// <para>
    /// <b>返回的 Task 必须能等到真正的释放完成</b>：封送路径上若直接返回
    /// <c>CompletedTask</c>，调用方 await 完就以为释放已经生效，
    /// 实际上工作还在队列里 —— 于是「释放后立刻重新加载」这种操作会和
    /// 排队的清理互相踩。
    /// </para>
    /// </summary>
    public virtual Task ReleaseIdleResources()
    {
        if (IsDisposed)
            return Task.CompletedTask;

        if (Dispatcher is { } dispatch)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            dispatch(() =>
            {
                try
                {
                    ReleaseIdleResourcesCore();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });

            return tcs.Task;
        }

        ReleaseIdleResourcesCore();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 释放闲置资源的实际逻辑。<b>必须在资源所属线程上执行</b>。
    /// <para>
    /// <b>刻意保持同步</b>：这里逐个调用 <see cref="IResource.Release"/>，
    /// 一旦出现 <c>await</c>，续体可能被调度到线程池，之后的释放就落在
    /// 错误的线程上（SDL3 上直接 139）。所以统一用同步等待，
    /// 和 <c>RResourceSet.Load/Release</c> 的约定一致。
    /// </para>
    /// </summary>
    private void ReleaseIdleResourcesCore()
    {
        foreach (var i in Resources.Keys)
        {
            try
            {
                if (!Rs.TryGetValue(i, out var rsi))
                    continue;

                if (!Resources.TryGetValue(i, out var res) || res == null)
                    continue;

                // 资源自己拒绝被回收（典型：字体 —— 重载要重新解析整个 TTF）。
                if (!res.CanBeFree)
                    continue;

                // 仍有外部引用（通常是 UI 内容缓存）时绝不能回收：
                // 缓存里的顶点还在引用这个 ResourceSet，释放后就是空白 / 花屏。
                if (Pins.TryGetValue(i, out var pinCount) && pinCount > 0)
                    continue;

                ulong now = (ulong)sw.ElapsedMilliseconds;

                // ⚠️ 不能直接 `now - LastGetTime`：资源释放后仍处于加载态时，
                // 下面会把 LastGetTime 推到未来 30 秒作为退避；下一次定时器
                // 相减会无符号下溢成天文数字，于是每 1.5 秒又释放一次，
                // 退避完全失效（表现为反复重载 / 闪烁）。
                ulong Time = now > rsi.LastGetTime ? now - rsi.LastGetTime : 0;

                // ⚠️ <b>这里曾经只写 `Time > rsi.NumGet * 300`，是「加载奇慢」的元凶</b>：
                // NumGet 的初值是 0，于是条件退化成 `Time > 0` —— 恒真。
                // 定时器 1.5 秒一跳，任何资源在创建后 1.5 秒就被整个释放，
                // 下次取用时 IsLoaded 为 false → 完整重新加载一遍
                //（CJK 字体重新解析字形要几十秒）。
                //
                // 而且「被用过 1 次」时阈值只有 1 * 300 = 300ms，
                // 照样每 1.5 秒被释放一次 —— 同一个 bug 的第二种形态。
                //
                // 现在的规则很朴素：<b>空闲超过 IdleThreshold 才释放</b>。
                // 「用得多就留得久」这个想法本身没错，但实现必须有一个
                // 绝对下限，否则「刚用过」反而等于「立刻可回收」。
                bool idleTooLong = Time > (ulong)IdleThreshold.TotalMilliseconds;

                if (idleTooLong)
                {
                    Log.Debug(
                        $"[ResourceManager] releasing idle resource '{i}'"
                            + $" (idle {Time / 1000.0:0.#}s, used {rsi.NumGet} times)"
                    );

                    res.Release().GetAwaiter().GetResult();

                    // 释放后仍加载态（资源拒绝卸载 / 重新加载失败）：
                    // 推到 30 秒后再试，避免定时器每跳都重试。
                    ulong stamp = res.IsLoaded ? now + 1000 * 30 : now;
                    Rs[i] = (stamp, rsi.NumGet);
                }
                else
                {
                    // 使用次数只用于日志统计；缓慢衰减，避免长时间运行后溢出。
                    Rs[i] = (rsi.LastGetTime, (ulong)(rsi.NumGet / 1.1));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Release faild:{ex}");
            }
        }
    }

    /// <summary>
    /// 注销指定资产
    /// </summary>
    /// <param name="资产ID"></param>
    public void DisposeResource(string id)
    {
        lock (FrameworkSync.Gate)
        {
            if (!Resources.TryGetValue(id, out var obj))
            {
                return;
            }
            obj.Release();
            obj.Dispose();
            Resources.TryRemove(id, out _);
            Rs.TryRemove(id, out _);
            Pins.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// 注销指定资产
    /// </summary>
    /// <param name="资产对象"></param>
    public void DisposeResource(IResource resource)
    {
        lock (FrameworkSync.Gate)
        {
            if (Resources.Values.ToList().IndexOf(resource) == -1)
            {
                return;
            }
            foreach (var i in Resources)
            {
                if (i.Value != resource)
                    continue;
                i.Value.Release();
                i.Value.Dispose();
                Resources.TryRemove(i.Key, out _);
                Rs.TryRemove(i.Key, out _);
                Pins.TryRemove(i.Key, out _);
                return;
            }
        }
    }

    /// <summary>
    /// 添加资产构建器
    /// </summary>
    /// <param name="构建器ID"></param>
    /// <param name="构建器对象"></param>
    /// <summary>
    /// 给资源登记别名（例如字体家族名 → 字体资源 id）。
    /// <para>已存在同名别名时保留旧值并返回 <c>false</c>。</para>
    /// </summary>
    public bool AddAlias(string alias, string resourceId)
    {
        if (string.IsNullOrEmpty(alias) || string.IsNullOrEmpty(resourceId))
            return false;

        return Aliases.TryAdd(alias, resourceId);
    }

    /// <summary>把别名解析成真实资源 id；没有别名时原样返回。</summary>
    public string ResolveAlias(string id) =>
        id != null && Aliases.TryGetValue(id, out var target) ? target : id;

    public virtual void AddType(string id, ResourceType t)
    {
        if (t == null)
        {
            return;
        }
        lock (FrameworkSync.Gate)
        {
            if (Types.TryGetValue(id, out _))
            {
                Types.TryRemove(id, out _);
            }
            Types.TryAdd(id, t);
        }
    }

    /// <summary>
    /// 获取资产构建器
    /// </summary>
    /// <param name="构建器ID"></param>
    /// <returns>构建器对象</returns>
    public virtual ResourceType GetResourceType(string id)
    {
        if (Types.TryGetValue(id, out var obj))
        {
            return obj;
        }
        return null;
    }

    /// <summary>
    /// 获取所有资产构建器
    /// </summary>
    /// <returns>所有资产构建器(List)</returns>
    public virtual List<string> GetAllTypeId()
    {
        List<string> a = [];
        a.AddRange(Types.Keys);
        return a;
    }

    /// <summary>
    /// 使用构建器创建资产
    /// </summary>
    /// <param name="构建器ID"></param>
    /// <param name="资产ID"></param>
    /// <param name="数据流"></param>
    /// <returns>创建后的资产对象</returns>
    public virtual async Task<IResource> Create(string TypeId, string targetId, Stream stream)
    {
        if (!Types.TryGetValue(TypeId, out var t))
        {
            return null;
        }
        if (Resources.TryGetValue(targetId, out _))
        {
            return null;
        }
        try
        {
            var res = await t.Create(stream);
            AddResource(targetId, res);
            return res;
        }
        catch (Exception ex)
        {
            Log.Error($"{ex}");
        }
        return null;
    }

    /// <summary>
    /// 注销指定资产构建器
    /// </summary>
    /// <param name="资产构建器ID"></param>
    public void DisposeType(string id)
    {
        lock (FrameworkSync.Gate)
        {
            if (!Types.TryGetValue(id, out _))
            {
                return;
            }
            Types.TryRemove(id, out _);
        }
    }
}
