using System.Collections.Concurrent;
using System.Diagnostics;

namespace Line.Framework.Resource;

/// <summary>
/// 资产管理器
/// </summary>
public class ResourceManager : IDisposable
{
    public virtual void Dispose()
    {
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
        Types.Clear();
        IsDisposed = true;
    }

    public bool IsDisposed { get; protected set; } = false;
    readonly ConcurrentDictionary<string, IResource> Resources = [];
    public bool AutoReleaseResources { get; set; } = true;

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

    readonly Dictionary<string, (ulong LastGetTime, ulong NumGet)> Rs = [];
    readonly ConcurrentDictionary<string, ResourceType> Types = [];
    readonly Stopwatch sw = new();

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
        _ = new Timer(OnReleaseTimer, null, 1500, 1500);
    }

    /// <summary>
    /// 定时器回调。<b>同步方法</b>：它只负责把工作投递出去，
    /// 不在线程池上 await —— 那会让后续的释放语句落在别的线程上。
    /// </summary>
    protected virtual void OnReleaseTimer(object a)
    {
        if (!AutoReleaseResources || IsDisposed)
            return;

        try
        {
            if (Dispatcher is { } dispatch)
                dispatch(() => ReleaseIdleResourcesCore());
            else
                ReleaseIdleResourcesCore();
        }
        catch (Exception ex)
        {
            Log.Error($"[ResourceManager] failed to release idle resources: {ex}");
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
        if (Resources.TryGetValue(id, out var obj))
        {
            obj.Release();
            obj.Dispose();
            Resources.TryRemove(id, out _);
        }
        Resources.TryAdd(id, res);
        Rs.TryAdd(id, new((uint)sw.ElapsedMilliseconds, 0));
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
        if (!Resources.TryGetValue(id, out var obj))
        {
            return default;
        }
        var target = obj;
        if (NeedLoaded)
            await LoadResource(id);
        if (target == default)
            return default;
        try
        {
            var t = Rs[id];
            t.LastGetTime = (ulong)sw.ElapsedMilliseconds;
            t.NumGet++;
            Rs[id] = t;
        }
        catch (Exception ex)
        {
            Log.Error($"Get Resource error: {ex}");
        }
        if (target.IsLoaded)
            return (T)target.GetHandle();
        return default;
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
        if (!Resources.TryGetValue(id, out var obj))
        {
            return;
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
        if (!Resources.TryGetValue(id, out var obj))
        {
            return;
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
        if (Dispatcher is { } dispatch)
        {
            var tcs = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            dispatch(() =>
            {
                try
                {
                    // 内部零 await，阻塞等待即可，且能在目标线程上完整跑完。
                    ReleaseIdleResourcesCore().GetAwaiter().GetResult();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });

            return tcs.Task;
        }

        return ReleaseIdleResourcesCore();
    }

    /// <summary>
    /// 释放闲置资源的实际逻辑。<b>必须在资源所属线程上执行</b>。
    /// </summary>
    private async Task ReleaseIdleResourcesCore()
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

                ulong Time = (ulong)sw.ElapsedMilliseconds - rsi.LastGetTime;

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

                    rsi.LastGetTime = (ulong)sw.ElapsedMilliseconds;
                    await res.Release();
                    if (res.IsLoaded)
                        rsi.LastGetTime += 1000 * 30;
                }
                else
                {
                    rsi.NumGet = (ulong)(rsi.NumGet / 1.1);
                }
                Rs[i] = rsi;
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
        if (!Resources.TryGetValue(id, out var obj))
        {
            return;
        }
        obj.Release();
        obj.Dispose();
        Resources.TryRemove(id, out _);
    }

    /// <summary>
    /// 注销指定资产
    /// </summary>
    /// <param name="资产对象"></param>
    public void DisposeResource(IResource resource)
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
            return;
        }
    }

    /// <summary>
    /// 添加资产构建器
    /// </summary>
    /// <param name="构建器ID"></param>
    /// <param name="构建器对象"></param>
    public virtual void AddType(string id, ResourceType t)
    {
        if (t == null)
        {
            return;
        }
        if (Types.TryGetValue(id, out _))
        {
            Types.TryRemove(id, out _);
        }
        Types.TryAdd(id, t);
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
        if (!Types.TryGetValue(id, out _))
        {
            return;
        }
        Types.TryRemove(id, out _);
    }
}
