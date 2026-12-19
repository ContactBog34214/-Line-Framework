using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.Virtual.Graphics;

/// <summary>
/// 虚拟设备产生的资源登记表。
/// <para>
/// <b>用途</b>：<c>VirtualGPUDevice</c> 通过自己的 <see cref="IResourceFactory"/>
/// 创建的所有资源都登记在这里，虚拟设备释放时一次性带走它们 ——
/// 调用方只需要「用虚拟设备建资源」，不需要逐一手工 Dispose。
/// </para>
/// <para>
/// <b>释放顺序是创建顺序的逆序</b>。这不是随意的：资源之间存在依赖
/// （资源集引用纹理 / 缓冲，管线引用着色器与布局），而 C# 里没有可靠的
/// 依赖图可查。逆序是唯一在「调用方按依赖先后创建」这一常见写法下正确的顺序；
/// 若调用方乱序创建，逆序至少不会比正序更差。
/// </para>
/// <para>
/// <b>重复释放</b>：表不感知外部对资源的单独 <c>Dispose</c>。若调用方自己释放过
/// 某个资源，释放表再调一次 —— 框架内各资源的 <c>Dispose</c> 都是幂等的
/// （句柄字段置空后短路），因此不会重复释放底层对象。需要提前出表时用
/// <see cref="Remove"/>（<c>VirtualGPUDevice.DisposeWhenIdle</c> 会走这条路径）。
/// </para>
/// <para>
/// <b>线程</b>：内部加锁。创建/释放通常都在渲染线程，但虚拟设备的
/// <c>Dispose</c> 可能由应用线程触发，因此保留这层保护；它只保护表本身，
/// 不保护被登记资源的线程安全。
/// </para>
/// </summary>
public sealed class GraphicsResourceRegistry
{
    private readonly List<IDisposable> resources = [];
    private readonly object gate = new();
    private bool disposed;

    /// <summary>当前登记的资源数量（诊断用）。</summary>
    public int Count
    {
        get
        {
            lock (gate)
                return resources.Count;
        }
    }

    /// <summary>
    /// 登记一个资源。
    /// </summary>
    /// <returns>
    /// 表已释放（或 <paramref name="resource"/> 为 null）时返回 <c>false</c>，
    /// 调用方必须自行释放该资源，否则会泄漏。
    /// </returns>
    public bool TryAdd(IDisposable resource)
    {
        if (resource is null)
            return false;

        lock (gate)
        {
            if (disposed)
                return false;

            resources.Add(resource);
            return true;
        }
    }

    /// <summary>把一个资源移出表（之后释放表不会再碰它）。</summary>
    public bool Remove(IDisposable resource)
    {
        if (resource is null)
            return false;

        lock (gate)
            return resources.Remove(resource);
    }

    /// <summary>资源是否仍登记在表里。</summary>
    public bool Contains(IDisposable resource)
    {
        if (resource is null)
            return false;

        lock (gate)
            return resources.Contains(resource);
    }

    /// <summary>
    /// 逆序释放全部登记资源并清空。可重复调用，只有第一次生效。
    /// <para>
    /// <b>单个资源释放失败不会中断整体流程</b>：继续释放其余资源并记录错误。
    /// 目的是尽量回收，避免一个坏资源把整张表留在半释放状态。
    /// </para>
    /// </summary>
    /// <param name="disposeAction">
    /// 实际的释放动作；null 表示直接 <c>Dispose</c>。
    /// <para>
    /// 设备仍然存活时，调用方应传入 <c>IGraphicsDevice.DisposeWhenIdle</c> ——
    /// 资源可能还被已提交但未完成的命令引用，直接释放是未定义行为。
    /// 设备正在销毁时则直接释放（延迟队列已没有意义）。
    /// </para>
    /// </param>
    public void DisposeAll(Action<IDisposable> disposeAction = null)
    {
        IDisposable[] snapshot;

        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            snapshot = [.. resources];
            resources.Clear();
        }

        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            try
            {
                if (disposeAction is null)
                    snapshot[i].Dispose();
                else
                    disposeAction(snapshot[i]);
            }
            catch (Exception ex)
            {
                Log.Error($"[VirtualGPU] failed to dispose '{Describe(snapshot[i])}': {ex}");
            }
        }
    }

    private static string Describe(IDisposable resource) =>
        resource is IName named && !string.IsNullOrEmpty(named.Name)
            ? named.Name
            : resource.GetType().Name;
}
