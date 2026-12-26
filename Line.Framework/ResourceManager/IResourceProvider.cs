namespace Line.Framework.Resource;

/// <summary>
/// 「按 ID 取资源」的能力接口（Context 能力之一）。
/// <para>
/// 控件<b>不再</b>通过构造参数拿资源管理器，而是从所属容器的 <c>UIContext</c> 取这份能力：
/// <c>ResourceModule</c> 会把自己的 <see cref="ResourceManager"/> 挂到 UI 根容器的 Context 上
/// （见 <c>UIModule.BindContextServices</c>）。控件构造参数里传的 manager 仍可作为显式覆盖。
/// </para>
/// <para>
/// 单独抽成接口是为了让 Core 不依赖 <c>Line.Framework.Default</c>：
/// 控件只认这份能力，具体后端（Default 的 ResourceManager、虚拟/测试环境）各自实现。
/// </para>
/// </summary>
public interface IResourceProvider
{
    /// <summary>取资源使用句柄（语义同 <see cref="ResourceManager.GetResource{T}"/>）。</summary>
    Task<T> GetResource<T>(string id, bool NeedLoaded = true);

    /// <summary>
    /// 取可释放的引用租约（语义同 <see cref="ResourceManager.AcquireLease"/>）；
    /// 资源不存在时返回 <c>null</c>。
    /// </summary>
    IResourceLease AcquireLease(string id);

    /// <summary>资源是否已加载（语义同 <see cref="ResourceManager.ResourceIsLoaded"/>）。</summary>
    bool ResourceIsLoaded(string id);
}

/// <summary>
/// 资源引用租约：<see cref="IDisposable.Dispose"/> 时解除引用。
/// <see cref="ResourceManager.ResourceLease"/> 实现本接口。
/// </summary>
public interface IResourceLease : IDisposable
{
    /// <summary>租约对应的资源 ID。</summary>
    string Id { get; }
}
