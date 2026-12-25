using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 交换链壳。
/// <para>
/// 交换链本身不可迁移（换卡时按窗口重建），它的 <see cref="RenderTarget"/>
/// 每帧由驱动轮转、Resize 后还会换实例，因此这里按底层实例缓存一个不登记的壳。
/// </para>
/// </summary>
public sealed class VGpuSwapchain : ISwapchain, IVGpuResource
{
    private readonly VGpuResourceEntry entry;
    private readonly object rtLock = new();
    private IRenderTarget cachedInner;
    private VGpuRenderTarget cachedShell;

    internal VGpuSwapchain(
        ISwapchain inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.Swapchain, this, inner, table, rebuild);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private ISwapchain Inner => (ISwapchain)entry.Resolve();

    public string Name => Inner.Name;

    public IRenderTarget RenderTarget
    {
        get
        {
            var innerRt = Inner.RenderTarget;
            lock (rtLock)
            {
                // 缓存的壳被调用方 Dispose 过（Released）也要重建：
                // SDL3 的底层目标实例会复用，光比较引用会一直返回已释放的壳。
                if (
                    !ReferenceEquals(cachedInner, innerRt)
                    || cachedShell is null
                    || ((IVGpuResource)cachedShell).Entry.IsReleased
                )
                {
                    cachedInner = innerRt;
                    // 不登记：它是交换链的附属视图，生命周期跟交换链走。
                    cachedShell = new VGpuRenderTarget(innerRt, null, null, null, null);
                }

                return cachedShell;
            }
        }
    }

    public void Resize(int width, int height)
    {
        Inner.Resize(width, height);

        // 切换窗口内：交换链要到交接时才换，这里记下来在交接时应用到新交换链。
        if (entry.Owner is { IsSwitching: true })
            entry.ApplyPendingOp(h => ((ISwapchain)h).Resize(width, height));
    }

    public void Swap()
    {
        Inner.Swap();

        // 帧已完整呈现（Veldrid 的呈现就是这次 Swap）：如果迁移早就准备完，
        // 在这里才交接 —— 否则交接提前到「提交之后、Swap 之前」会让这一帧的
        // Swap 落到新交换链上（显示空白/旧内容），旧交换链那一帧却没呈现。
        entry.Owner?.OnSwapchainSwapped();
    }

    public bool SyncToVerticalBlank
    {
        get => Inner.SyncToVerticalBlank;
        set
        {
            Inner.SyncToVerticalBlank = value;

            if (entry.Owner is { IsSwitching: true })
                entry.ApplyPendingOp(h => ((ISwapchain)h).SyncToVerticalBlank = value);
        }
    }

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
