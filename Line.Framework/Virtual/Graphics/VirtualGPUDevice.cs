using Line.Framework.Graphics;
namespace Line.Framework.Virtual.Graphics;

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
/// <b>按提交延迟释放</b>：父设备实现 <see cref="IGraphicsDeviceFences"/> 时，
/// 每次提交都会取得一个 fence；<see cref="DisposeWhenIdle"/> 的资源挂在
/// “覆盖它最后一次使用”的那次提交上，fence 完成即可释放，不需要
/// <see cref="IGraphicsDevice.WaitForIdle"/> 把整条管线打空。父设备不支持
/// fence 时退回父设备的延迟释放路径。
/// </para>
/// <para>
/// <b>虚拟设备可以再套虚拟设备</b>：子虚拟设备订阅父虚拟设备的
/// <see cref="Disposing"/>，释放顺序自然是「最内层先释放」。
/// </para>
/// </summary>
public sealed class VirtualGPUDevice : IGraphicsDevice, IGraphicsDeviceLifetime, IGraphicsDeviceFences
{
    private readonly IGraphicsDevice parent;
    private readonly IGraphicsDeviceFences parentFences;
    private readonly GraphicsResourceRegistry resources = new();
    private readonly VirtualResourceFactory factory;
    private readonly Action<IGraphicsDevice> parentDisposing;
    private int disposed;
    private bool parentIsDisposing;

    // 按提交跟踪的资源延迟释放：等覆盖它的那次提交完成即可，不必让设备空闲。
    private sealed class SubmissionBatch
    {
        public IGraphicsFence Fence;
        public readonly List<IDisposable> Resources = [];
        public bool Completed;
    }

    private readonly object submissionGate = new();
    private readonly List<SubmissionBatch> pendingSubmissions = [];
    private SubmissionBatch lastSubmission;
    private bool loggedFenceMode;

    /// <param name="parent">真正持有 GPU 上下文的设备。</param>
    /// <param name="name">诊断用名字；留空时按 <c>Virtual(父设备名)</c> 生成。</param>
    public VirtualGPUDevice(IGraphicsDevice parent, string name = null)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        parentFences = parent as IGraphicsDeviceFences;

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

    /// <summary>仍在等 fence 的提交批次数（诊断用）。</summary>
    public int PendingSubmissionCount
    {
        get
        {
            lock (submissionGate)
                return pendingSubmissions.Count;
        }
    }

    /// <summary>本设备是否在用按提交的 fence（父设备支持时为 true）。</summary>
    public bool SupportsFences => parentFences != null;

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
    /// 所有权视角。需要精细同步时用 <see cref="IGraphicsDeviceFences"/> 的
    /// 提交 fence；本方法只用于“整条管线都可以打空”的场合。
    /// </para>
    /// </summary>
    public void WaitForIdle()
    {
        ThrowIfDisposed();
        parent.WaitForIdle();

        // 设备已空闲，所有在途提交都完成：把排队资源直接释放掉。
        ReleaseSubmissions(waitForCompletion: false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 父设备支持 fence 时，每次提交都顺带取一个 fence 并登记成批次；
    /// 之后 <see cref="DisposeWhenIdle"/> 的资源只等对应批次完成，
    /// 不再触发整设备空闲。
    /// </remarks>
    public void SubmitCommands(ICommandList commandList)
    {
        ThrowIfDisposed();

        if (parentFences == null)
        {
            parent.SubmitCommands(commandList);
            return;
        }

        var fence = parentFences.SubmitCommandsAndAcquireFence(commandList);
        if (fence == null)
        {
            // 提交本身已经发生（不能重试）；只是没有 fence 可用，
            // 之后的延迟释放退回父设备的整设备空闲路径。
            lock (submissionGate)
                lastSubmission = null;
            return;
        }

        if (!loggedFenceMode)
        {
            loggedFenceMode = true;
            Log.Debug(
                $"[VirtualGPU] '{Name}' defers disposal by per-submission fences "
                    + "(no device-wide idle waits)."
            );
        }

        var batch = new SubmissionBatch { Fence = fence };
        lock (submissionGate)
        {
            pendingSubmissions.Add(batch);
            lastSubmission = batch;
        }

        ReapCompletedSubmissions();
    }

    /// <summary>
    /// 提交并返回 fence（转发给父设备）。
    /// <para>
    /// <b>不登记到本设备的延迟释放批次</b>：fence 的所有权归调用方，
    /// 由它负责 Dispose。本设备的 <see cref="DisposeWhenIdle"/> 仍走自己的
    /// 批次逻辑，两者互不影响。
    /// </para>
    /// </summary>
    public IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList)
    {
        ThrowIfDisposed();

        if (parentFences == null)
            throw new NotSupportedException(
                $"Parent device '{parent.Name}' does not implement {nameof(IGraphicsDeviceFences)}."
            );

        return parentFences.SubmitCommandsAndAcquireFence(commandList);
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
        if (resource == null)
            return;

        resources.Remove(resource);

        // 父设备正在销毁：排队已经毫无意义，资源立即释放。
        if (parentIsDisposing)
        {
            DisposeResource(resource);
            return;
        }

        bool attached = false;

        if (parentFences != null)
        {
            lock (submissionGate)
            {
                var last = lastSubmission;

                // last 已经完成（且被回收）时不能再挂上去，
                // 否则资源会留在一个永远不会再被处理的批次里。
                if (last != null && !last.Completed && pendingSubmissions.Contains(last))
                {
                    last.Resources.Add(resource);
                    attached = true;
                }
            }
        }

        if (!attached)
        {
            // 没有可用的提交 fence：交给父设备的延迟释放（会等设备空闲）。
            parent.DisposeWhenIdle(resource);
            return;
        }

        // 批次可能在本帧之前就已经完成，立刻检查一次。
        ReapCompletedSubmissions();
    }

    /// <summary>
    /// 回收已经完成的提交批次：释放其资源与 fence。
    /// 触发点是每次提交 / 延迟释放登记，不需要额外线程。
    /// </summary>
    private void ReapCompletedSubmissions()
    {
        List<SubmissionBatch> completed = null;

        lock (submissionGate)
        {
            for (int i = pendingSubmissions.Count - 1; i >= 0; i--)
            {
                var batch = pendingSubmissions[i];
                if (!batch.Fence.IsSignaled)
                    continue;

                batch.Completed = true;
                pendingSubmissions.RemoveAt(i);
                (completed ??= []).Add(batch);
            }
        }

        if (completed == null)
            return;

        foreach (var batch in completed)
        {
            foreach (var resource in batch.Resources)
                DisposeResource(resource);

            DisposeFence(batch.Fence);
        }
    }

    /// <summary>取出全部待处理批次；<paramref name="waitForCompletion"/> 时逐个等 fence。</summary>
    private void ReleaseSubmissions(bool waitForCompletion)
    {
        SubmissionBatch[] batches;

        lock (submissionGate)
        {
            batches = [.. pendingSubmissions];
            pendingSubmissions.Clear();
            lastSubmission = null;

            foreach (var batch in batches)
                batch.Completed = true;
        }

        foreach (var batch in batches)
        {
            if (waitForCompletion)
            {
                try
                {
                    batch.Fence.Wait();
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        $"[VirtualGPU] '{Name}' fence wait failed during release: {ex.Message}"
                    );
                }
            }

            foreach (var resource in batch.Resources)
                DisposeResource(resource);

            DisposeFence(batch.Fence);
        }
    }

    private void DisposeResource(IDisposable resource)
    {
        try
        {
            resource.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"[VirtualGPU] '{Name}' resource dispose failed: {ex}");
        }
    }

    private void DisposeFence(IGraphicsFence fence)
    {
        try
        {
            fence.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"[VirtualGPU] '{Name}' fence dispose failed: {ex}");
        }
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

        // 先处理按提交跟踪的那部分：父设备还活着就等各自的 fence，
        // 被父设备带走时不能再等（设备正在销毁），直接放行。
        ReleaseSubmissions(waitForCompletion: !parentIsDisposing);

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
