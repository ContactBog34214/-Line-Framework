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
    private readonly IGraphicsDevice current;
    private readonly VGpuResourceTable table = new();
    private readonly VGpuResourceFactory factory;
    private int disposed;

    /// <param name="device">真正持有 GPU 上下文的后端设备；本设备接管它的所有权。</param>
    /// <param name="name">诊断用名字；留空时按 <c>V(后端设备名)</c> 生成。</param>
    public VGraphicsDevice(IGraphicsDevice device, string name = null)
    {
        current = device ?? throw new ArgumentNullException(nameof(device));
        Name = string.IsNullOrWhiteSpace(name) ? $"V({device.Name})" : name;
        factory = new VGpuResourceFactory(device, table);
    }

    /// <summary>当前有效的后端设备（只读；切换只会在最后一刻改它）。</summary>
    public IGraphicsDevice Current => current;

    /// <summary>托管的资源表（全部 <c>VGpu*</c> 壳都在这里；可查询、可枚举）。</summary>
    public VGpuResourceTable Resources => table;

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public IResourceFactory ResourceFactory => factory;

    /// <inheritdoc/>
    public IGraphicsCapabilities Capabilities => current.Capabilities;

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

        return fences.SubmitCommandsAndAcquireFence(UnwrapCommandList(commandList));
    }

    /// <inheritdoc/>
    public void DisposeWhenIdle(IDisposable resource)
    {
        ThrowIfDisposed();

        if (resource is IVGpuResource handled)
        {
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

        current.Dispose();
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
