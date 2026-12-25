using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// 可变图形设备（VGraphicsDevice）：包住一台后端设备，对外仍是同一套
/// <see cref="IGraphicsDevice"/>；通过它创建的所有资源都是 <c>VGpu*</c> 壳，
/// 由 <see cref="Resources"/> 这张表统一登记。
/// <para>
/// <b>当前阶段（M1）</b>：壳、条目、资源表与转发已经就位，但还没有「切换」——
/// 所有资源都落在 <see cref="Current"/> 上，壳的每次调用直接转发到底层对象。
/// 之后加切换时，壳与表这一层不需要动，改的只是条目怎么解析。
/// </para>
/// <para>
/// <b>所有权</b>：本设备拥有传入的后端设备 —— <see cref="Dispose"/> 会先逆序释放
/// 自己托管的全部资源，再释放后端设备。
/// </para>
/// </summary>
public sealed class VGraphicsDevice
    : IGraphicsDevice,
        IGraphicsDeviceFences,
        IGraphicsDeviceLifetime
{
    private IGraphicsDevice current;
    private readonly VGpuResourceTable table = new();
    private readonly VGpuResourceFactory factory;
    private readonly Lock switchLock = new();
    private readonly List<IGraphicsDevice> ownedDevices = [];
    private VGpuFence.FenceEpoch fenceEpoch = new();
    private int disposed;

    /// <param name="device">真正持有 GPU 上下文的后端设备；本设备接管它的所有权。</param>
    /// <param name="name">诊断用名字；留空时按 <c>V(后端设备名)</c> 生成。</param>
    public VGraphicsDevice(IGraphicsDevice device, string name = null)
    {
        current = device ?? throw new ArgumentNullException(nameof(device));
        Name = string.IsNullOrWhiteSpace(name) ? $"V({device.Name})" : name;
        factory = new VGpuResourceFactory(device, table);
        ownedDevices.Add(device);
    }

    /// <summary>当前有效的后端设备（只读；切换只会在最后一刻改它）。</summary>
    public IGraphicsDevice Current => Volatile.Read(ref current);

    /// <summary>
    /// 接纳一个「设备创建时顺手建出的交换链」：把它包成壳并登记进表，
    /// 之后切换时按 <paramref name="createInfo"/> 在目标设备上重建。
    /// <para>
    /// Veldrid 这类必须在创建设备时同时给交换链描述的后端需要它；
    /// 返回的壳交给 <c>GPUModule.MainSwapchain</c>。
    /// </para>
    /// </summary>
    public ISwapchain AdoptSwapchain(ISwapchain inner, SwapchainCreateInfo createInfo)
    {
        if (inner is null)
            throw new ArgumentNullException(nameof(inner));

        return new VGpuSwapchain(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateSwapchain(createInfo)
        );
    }

    /// <summary>
    /// 切换到目标设备：把资源表里所有可迁移资源按依赖顺序重建到目标设备上，
    /// 成功后 <see cref="Current"/> 换成目标并释放旧设备。
    /// <para>
    /// <b>调用约定</b>：必须在 GPU 线程上、帧边界（没有正在录制/在飞的命令）调用；
    /// 本方法内部会先 <see cref="WaitForIdle"/> 排空旧设备。
    /// </para>
    /// <para>
    /// <b>失败回滚</b>：任何一个资源重建失败，已重建的会被换回旧句柄并释放，
    /// <see cref="Current"/> 不变，旧设备保持可用；目标设备由调用方负责释放。
    /// </para>
    /// </summary>
    /// <param name="target">目标后端设备（本设备接管所有权）。</param>
    /// <param name="targetSwapchain">
    /// 目标设备创建时已经建好的交换链（Veldrid 这类必须在建设备时给交换链的后端）；
    /// 传 <c>null</c> 时交换链按描述在目标上重建。
    /// </param>
    public void Switch(IGraphicsDevice target, ISwapchain targetSwapchain = null)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        lock (switchLock)
        {
            ThrowIfDisposed();

            if (ReferenceEquals(target, current))
                return;

            // 先把旧设备排空：保证没有在飞命令还在引用旧后端对象。
            current.WaitForIdle();

            // 按依赖顺序迁移：被依赖的种类先走。
            var entries = table
                .SnapshotEntries()
                .Where(e => e.Rebuild != null)
                .OrderBy(e => SwitchOrderOf(e.Kind))
                .ThenBy(e => e.Id)
                .ToArray();

            var done = new List<(VGpuResourceEntry Entry, object Old, object New)>(entries.Length);

            try
            {
                foreach (var entry in entries)
                {
                    object newHandle =
                        entry.Kind == VGpuResourceKind.Swapchain && targetSwapchain != null
                            ? targetSwapchain
                            : entry.Rebuild(target, entry.Handle);

                    done.Add((entry, entry.SwapHandle(newHandle), newHandle));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[VGraphicsDevice] migrate failed, rolling back: {ex}");
                // 回滚：换回旧句柄并释放这次新建的对象（逆序，依赖者先释放）。
                for (int i = done.Count - 1; i >= 0; i--)
                {
                    var d = done[i];
                    d.Entry.SwapHandle(d.Old);
                    (d.New as IDisposable)?.Dispose();
                }

                // 目标设备同样不立刻销毁（多设备并存时立刻销毁会触发驱动崩溃），
                // 交给退出时统一回收。目标设备的所有权因此始终归本设备。
                if (!ownedDevices.Contains(target))
                    ownedDevices.Add(target);
                throw;
            }

            var old = current;
            Volatile.Write(ref current, target);
            factory.SetDevice(target);

            // 旧设备的 fence 一律视为已完成（切换前已 WaitForIdle 排空）。
            var oldEpoch = fenceEpoch;
            fenceEpoch = new VGpuFence.FenceEpoch();
            oldEpoch.Retire();

            // 旧后端对象已无人引用（设备已排空）：逆序释放，然后释放旧设备。
            for (int i = done.Count - 1; i >= 0; i--)
            {
                try
                {
                    (done[i].Old as IDisposable)?.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"[VGraphicsDevice] '{Name}' old resource dispose failed: {ex.Message}");
                }
            }

            // 旧设备先留着不销毁：在部分驱动（NVIDIA Vulkan）上，多实例并存时销毁设备
            // 会引发原生层崩溃（139）。旧设备上的资源已全部释放，设备上下文保留到
            // 本设备 Dispose 时统一销毁 —— 调用方也可以把同一个设备再次交给
            // Switch 复用（避免反复创建/销毁 Vulkan 实例）。
            if (!ownedDevices.Contains(old))
                ownedDevices.Add(old);
            Log.Debug($"[VGraphicsDevice] switch commit done");
        }
    }

    /// <summary>迁移顺序：数值小的先迁（被依赖者在前）。</summary>
    private static int SwitchOrderOf(VGpuResourceKind kind) =>
        kind switch
        {
            VGpuResourceKind.Sampler => 0,
            VGpuResourceKind.Texture => 1,
            VGpuResourceKind.Buffer => 2,
            VGpuResourceKind.ResourceLayout => 3,
            VGpuResourceKind.Shader => 4,
            VGpuResourceKind.TextureView => 5,
            VGpuResourceKind.ResourceSet => 6,
            VGpuResourceKind.Pipeline => 7,
            VGpuResourceKind.RenderTarget => 8,
            VGpuResourceKind.CommandList => 9,
            VGpuResourceKind.Swapchain => 10,
            _ => 11,
        };

    /// <summary>托管的资源表（全部 <c>VGpu*</c> 壳都在这里；可查询、可枚举）。</summary>
    public VGpuResourceTable Resources => table;

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public IResourceFactory ResourceFactory => factory;

    /// <inheritdoc/>
    public IGraphicsCapabilities Capabilities => Current.Capabilities;

    /// <inheritdoc/>
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>本设备即将释放时触发（在自身资源与后端设备被释放之前）。</summary>
    public event Action<IGraphicsDevice> Disposing;

    /// <inheritdoc/>
    public void WaitForIdle()
    {
        ThrowIfDisposed();
        current.WaitForIdle();
    }

    /// <inheritdoc/>
    public void SubmitCommands(ICommandList commandList)
    {
        ThrowIfDisposed();
        current.SubmitCommands(UnwrapCommandList(commandList));
    }

    /// <inheritdoc/>
    public IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList)
    {
        ThrowIfDisposed();

        if (current is not IGraphicsDeviceFences fences)
            throw new NotSupportedException(
                $"Backend device '{current.Name}' does not implement {nameof(IGraphicsDeviceFences)}."
            );

        var fence = fences.SubmitCommandsAndAcquireFence(UnwrapCommandList(commandList));
        return fence == null ? null : new VGpuFence(fence, fenceEpoch);
    }

    /// <inheritdoc/>
    public void DisposeWhenIdle(IDisposable resource)
    {
        ThrowIfDisposed();

        if (resource is IVGpuResource handled)
        {
            // 渲染目标若拥有纹理（按格式创建），它们随目标一起释放。
            if (resource is VGpuRenderTarget rt && rt.OwnedShells is { Length: > 0 } owned)
            {
                foreach (var t in owned)
                    DisposeWhenIdle(t);
            }

            // 「延迟释放」对外语义不变：壳立即失活（终态），后端对象交给设备去延迟回收。
            if (handled.Entry.Release() is IDisposable inner)
                current.DisposeWhenIdle(inner);
            return;
        }

        current.DisposeWhenIdle(resource);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        try
        {
            Disposing?.Invoke(this);
        }
        catch (Exception ex)
        {
            Log.Error($"[VGraphicsDevice] a '{Name}' Disposing subscriber failed: {ex}");
        }
        finally
        {
            Disposing = null;
        }

        // 逆创建顺序释放自己托管的资源（id 单调递增 ≈ 创建顺序）：
        // 资源集引用纹理、管线引用着色器 —— 后创建的先释放。
        foreach (var entry in table.SnapshotEntries().OrderByDescending(e => e.Id))
        {
            try
            {
                if (entry.Release() is IDisposable inner)
                    inner.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"[VGraphicsDevice] '{Name}' resource dispose failed: {ex}");
            }
        }

        // 释放本设备用过的全部后端设备：当前设备先释放，其余随后
        //（复用过的设备仍留在 ownedDevices 里，每个只释放一次）。
        var cur = Volatile.Read(ref current);
        try
        {
            cur.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"[VGraphicsDevice] '{Name}' backend device dispose failed: {ex}");
        }

        for (int i = ownedDevices.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(ownedDevices[i], cur))
                continue;

            try
            {
                ownedDevices[i].Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"[VGraphicsDevice] '{Name}' backend device dispose failed: {ex}");
            }
        }

        ownedDevices.Clear();
    }

    private ICommandList UnwrapCommandList(ICommandList commandList)
    {
        if (commandList is null)
            throw new ArgumentNullException(nameof(commandList));

        if (commandList is IVGpuResource handled)
            return (ICommandList)handled.Entry.Resolve();

        return commandList;
    }

    private void ThrowIfDisposed()
    {
        if (IsDisposed)
            throw new ObjectDisposedException(Name);
    }
}
