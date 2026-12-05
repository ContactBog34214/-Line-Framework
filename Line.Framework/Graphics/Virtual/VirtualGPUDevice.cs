namespace Line.Framework.Graphics.Virtual;

/// <summary>
/// 虚拟 GPU 设备：共享父设备的 GPU 上下文，但拥有独立的资源所有权。
/// <para>
/// <b>解决的问题</b>：一个底层 <see cref="IGraphicsDevice"/> 往往被多个使用方共享
/// （UI 材质、后处理、界面模块……）。谁创建的资源由谁释放，在只有一个设备对象时
/// 只能靠约定；虚拟设备把「所有权」变成对象边界 —— 通过
/// <see cref="ResourceFactory"/> 创建的每个资源都记在它名下，
/// <see cref="Dispose"/> 时逆序统一释放。
/// </para>
/// <para>
/// <b>它不复制设备，也不隔离 GPU 状态</b>：命令列表、缓冲、纹理仍然属于同一个
/// 物理设备，跨虚拟设备互相引用在技术上是合法的。隔离的只是「谁负责释放」。
/// 因此不要用它表达「两个互不可见的 GPU 上下文」。
/// </para>
/// <para>
/// <b>与父设备的生命周期</b>：父设备实现 <see cref="IGraphicsDeviceLifetime"/> 时，
/// 本设备会在父设备释放<b>之前</b>自动 <see cref="Dispose"/>，
/// 从而保证资源在 GPU 对象销毁前被回收。没有实现该接口的父设备
/// 只能由调用方保证先释放虚拟设备（构造时会告警）。
/// </para>
/// <para>
/// <b>虚拟设备可以再套虚拟设备</b>：子虚拟设备订阅父虚拟设备的
/// <see cref="Disposing"/>，释放顺序自然是「最内层先释放」。
/// </para>
/// </summary>
public sealed class VirtualGPUDevice : IGraphicsDevice, IGraphicsDeviceLifetime
{
    private readonly IGraphicsDevice parent;
    private readonly GraphicsResourceRegistry resources = new();
    private readonly VirtualResourceFactory factory;
    private readonly Action<IGraphicsDevice> parentDisposing;
    private int disposed;
    private bool parentIsDisposing;

    /// <param name="parent">真正持有 GPU 上下文的设备。</param>
    /// <param name="name">诊断用名字；留空时按 <c>Virtual(父设备名)</c> 生成。</param>
    public VirtualGPUDevice(IGraphicsDevice parent, string name = null)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));

        Name = string.IsNullOrWhiteSpace(name) ? $"Virtual({parent.Name})" : name;
        factory = new VirtualResourceFactory(parent.ResourceFactory, this);
        // 记录「是被父设备带走的」：此时父设备正在销毁，资源应当立即释放，
        // 而不是再排进父设备的延迟释放队列（那条队列马上就不存在了）。
        parentDisposing = _ =>
        {
            parentIsDisposing = true;
            Dispose();
        };

        if (parent is IGraphicsDeviceLifetime lifetime)
            lifetime.Disposing += parentDisposing;
        else
            Log.Warning(
                $"[VirtualGPU] parent '{parent.Name}' does not implement "
                    + $"{nameof(IGraphicsDeviceLifetime)}; '{Name}' will not be disposed "
                    + "automatically with it. Release the virtual device first."
            );
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>被共享的底层设备。虚拟设备<b>不拥有</b>它，不会在释放时带走它。</summary>
    public IGraphicsDevice Parent => parent;

    /// <summary>
    /// 本设备专属的资源工厂。通过它创建的一切都归本设备所有。
    /// </summary>
    public IResourceFactory ResourceFactory => factory;

    /// <inheritdoc/>
    public IGraphicsCapabilities Capabilities => parent.Capabilities;

    /// <summary>当前仍登记在本设备名下的资源数量（诊断用）。</summary>
    public int TrackedResourceCount => resources.Count;

    /// <summary>是否已经释放。</summary>
    public bool IsDisposed => System.Threading.Volatile.Read(ref disposed) != 0;

    /// <summary>
    /// 本设备即将释放时触发（在自身资源被回收<b>之前</b>）。
    /// <para>主要供再下一层的虚拟设备订阅，用来实现「内层先释放」。</para>
    /// </summary>
    public event Action<IGraphicsDevice> Disposing;

    /// <summary>
    /// 等待整个父设备空闲。
    /// <para>
    /// <b>没有「只等本设备」这回事</b>：GPU 队列属于父设备，虚拟设备只是一个
    /// 所有权视角。需要精细同步（例如等待某个材质 pass 完成）时，得由抽象层
    /// 提供 fence，不能靠虚拟设备解决。
    /// </para>
    /// </summary>
    public void WaitForIdle()
    {
        ThrowIfDisposed();
        parent.WaitForIdle();
    }

    /// <inheritdoc/>
    public void SubmitCommands(ICommandList commandList)
    {
        ThrowIfDisposed();
        parent.SubmitCommands(commandList);
    }

    /// <summary>
    /// 转交父设备的延迟释放。
    /// <para>
    /// 若该资源登记在本设备名下，会先从表中移除，避免之后
    /// <see cref="Dispose"/> 再释放一次（虽然各资源 Dispose 幂等，
    /// 但移出能让「表里的都还活着」这一诊断性质成立）。
    /// </para>
    /// </summary>
    public void DisposeWhenIdle(IDisposable resource)
    {
        resources.Remove(resource);
        parent.DisposeWhenIdle(resource);
    }

    /// <summary>释放本设备创建的全部资源（逆序），但<b>不</b>释放父设备。</summary>
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        // 先退订，避免父设备释放时再次进入。
        if (parent is IGraphicsDeviceLifetime lifetime)
            lifetime.Disposing -= parentDisposing;

        // 先通知更内层的虚拟设备：它们可能引用本设备的资源，
        // 必须在本设备的资源回收之前完成各自的清理。
        //
        // 订阅者抛异常不能阻止本设备回收资源：清理流程必须走完，
        // 否则「释放失败」会被放大成整棵子树的泄漏。
        try
        {
            Disposing?.Invoke(this);
        }
        catch (Exception ex)
        {
            Log.Error($"[VirtualGPU] a '{Name}' Disposing subscriber failed: {ex}");
        }
        finally
        {
            Disposing = null;
        }

        // 父设备还活着 → 资源可能仍被在途命令引用，走延迟释放；
        // 父设备正在销毁（本设备是被它带走的）→ 直接释放。
        resources.DisposeAll(parentIsDisposing ? null : parent.DisposeWhenIdle);
    }

    /// <summary>资源是否由本设备创建（且尚未被移出表）。</summary>
    public bool Owns(IDisposable resource) => resources.Contains(resource);

    /// <summary>登记资源；表已随设备释放时返回 <c>false</c>。</summary>
    internal bool Track(IDisposable resource) =>
        !IsDisposed && resources.TryAdd(resource);

    private void ThrowIfDisposed()
    {
        if (IsDisposed)
            throw new ObjectDisposedException(Name);
    }
}
