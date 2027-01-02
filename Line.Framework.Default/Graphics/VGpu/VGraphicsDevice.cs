using System.Diagnostics;
using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// 可变图形设备（VGraphicsDevice）：包住一台后端设备，对外仍是同一套
/// <see cref="IGraphicsDevice"/>；通过它创建的所有资源都是 <c>VGpu*</c> 壳，
/// 由 <see cref="Resources"/> 这张表统一登记。
/// <para>
/// <b>切换（异步、分段迁移）</b>：<see cref="Switch"/> 只登记目标并立刻返回，
/// 之后每帧提交命令后做一小段迁移（<see cref="MigrationSliceMs"/> 时间片），
/// 期间 <see cref="Current"/> 仍是旧设备、所有渲染与更新照旧落在旧设备上，不会被堵住。
/// 迁移期间对资源内容的修改（纹理/缓冲的 Update、交换链 Resize / vsync）会照常
/// 应用到旧设备，并记进队列补到新设备上（资源还没迁完就排队，迁完立刻补放）。
/// 全部资源准备好后做「交接」（<see cref="CompleteSwitch"/>）：先排空旧设备，
/// 再把所有待定句柄一次性换成当前句柄（含交换链）、<see cref="Current"/> 换成目标、
/// 释放旧后端对象 —— 旧设备保持渲染直到这一刻。
/// </para>
/// <para>
/// <b>所有权</b>：本设备拥有用过的全部后端设备（含被切换走的旧设备）——
/// <see cref="Dispose"/> 时先逆序释放托管的全部资源，再释放这些设备。
/// </para>
/// </summary>
public sealed class VGraphicsDevice
    : IGraphicsDevice,
        IGraphicsDeviceFences,
        IGraphicsDeviceLifetime
{
    /// <summary>每帧迁移时间片（毫秒）：够小才不会明显拖慢帧，够大才迁得完。</summary>
    private const double MigrationSliceMs = 0.5;

    private IGraphicsDevice current;
    private readonly VGpuResourceTable table = new();
    private readonly VGpuResourceFactory factory;
    private readonly Lock switchLock = new();
    private readonly List<IGraphicsDevice> ownedDevices = [];
    private VGpuFence.FenceEpoch fenceEpoch = new();
    private int disposed;

    // ---- 切换状态机 ----
    private int switching;
    private IGraphicsDevice switchTarget;
    private ISwapchain switchTargetSwapchain;
    private readonly List<VGpuResourceEntry> switchEntries = [];
    private readonly List<VGpuResourceEntry> switchSwapchains = [];
    private int switchCursor;
    private int commitReady;

    /// <summary>正在重建「目标设备上的资源」时为 true（依赖解析应取待定对象）。</summary>
    [ThreadStatic]
    internal static bool InMigrationRebuild;

    /// <param name="device">真正持有 GPU 上下文的后端设备；本设备接管它的所有权。</param>
    /// <param name="name">诊断用名字；留空时按 <c>V(后端设备名)</c> 生成。</param>
    public VGraphicsDevice(IGraphicsDevice device, string name = null)
    {
        current = device ?? throw new ArgumentNullException(nameof(device));
        Name = string.IsNullOrWhiteSpace(name) ? $"V({device.Name})" : name;
        table.Device = this;
        factory = new VGpuResourceFactory(this, table);
        ownedDevices.Add(device);
    }

    /// <summary>当前有效的后端设备（切换只会在交接那一刻改它）。</summary>
    public IGraphicsDevice Current => Volatile.Read(ref current);

    /// <summary>是否正处在切换窗口里（迁移中、尚未交接）。</summary>
    public bool IsSwitching => Volatile.Read(ref switching) != 0;

    /// <summary>切换完成（交接完毕）时触发，参数为新的当前设备。在 GPU 线程上触发。</summary>
    public event Action<IGraphicsDevice> Switched;

    /// <summary>切换失败（已回滚，<see cref="Current"/> 不变）时触发。在 GPU 线程上触发。</summary>
    public event Action<Exception> SwitchFailed;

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

        var shell = new VGpuSwapchain(
            inner,
            table,
            (target, _) => target.ResourceFactory.CreateSwapchain(createInfo)
        );

        OnResourceCreated(((IVGpuResource)shell).Entry);
        return shell;
    }

    /// <summary>
    /// 开始切换到目标设备：只登记目标并建好迁移队列，立刻返回。
    /// <para>
    /// 迁移在之后每帧提交命令后的时间片里推进（<see cref="PumpMigration"/>），
    /// 期间旧设备照常渲染、更新不被打断；全部迁完后自动交接
    /// （<see cref="Switched"/> 事件）。
    /// </para>
    /// <para>
    /// <b>调用约定</b>：必须在 GPU 线程上调用。本方法会 <see cref="WaitForIdle"/>
    /// 排空一次旧设备（迁移要读回它的数据），但不等迁移。
    /// </para>
    /// </summary>
    /// <param name="target">目标后端设备（本设备接管所有权）。</param>
    /// <param name="targetSwapchain">
    /// 目标设备的交换链（在交接时才会换上）；<c>null</c> 时按描述在目标上重建。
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

            if (Volatile.Read(ref switching) != 0)
                throw new InvalidOperationException("A switch is already in progress.");

            // 排空旧设备：迁移读回旧设备的数据要有一个稳定的起点。
            // 之后它继续渲染，不受影响。
            current.WaitForIdle();

            switchEntries.Clear();
            switchSwapchains.Clear();
            switchCursor = 0;

            // 按依赖顺序迁移：被依赖的种类先走。
            var entries = table
                .SnapshotEntries()
                .Where(e => e.Rebuild != null)
                .OrderBy(e => SwitchOrderOf(e.Kind))
                .ThenBy(e => e.Id);

            foreach (var entry in entries)
            {
                if (entry.Kind == VGpuResourceKind.Swapchain)
                    switchSwapchains.Add(entry);
                else
                    switchEntries.Add(entry);
            }

            // 后台预编译着色器（glslang 约 100ms/个，放迁移分片里会卡帧）。
            // 迁移分片走到着色器时如果已经编好就直接命中缓存。
            List<VGpuResourceEntry> prewarmEntries = null;
            foreach (var e in switchEntries)
            {
                if (e.Prewarm != null)
                    (prewarmEntries ??= []).Add(e);
            }

            if (prewarmEntries != null)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    foreach (var e in prewarmEntries)
                    {
                        try
                        {
                            e.Prewarm();
                        }
                        catch { }
                        finally
                        {
                            e.MarkPrewarmDone();
                        }
                    }
                });
            }

            switchTarget = target;
            switchTargetSwapchain = targetSwapchain;
            Volatile.Write(ref switching, 1);
        }
    }

    /// <summary>
    /// 切换窗口内新建的资源：也排进迁移队列（创建先落在旧设备上，
    /// 等队列轮到时再建一份到新设备并拷内容）。
    /// </summary>
    internal void OnResourceCreated(VGpuResourceEntry entry)
    {
        if (Volatile.Read(ref switching) == 0 || entry.Rebuild == null)
            return;

        lock (switchLock)
        {
            if (Volatile.Read(ref switching) == 0)
                return;

            if (entry.Kind == VGpuResourceKind.Swapchain)
                switchSwapchains.Add(entry);
            else
                switchEntries.Add(entry);
        }
    }

    /// <summary>
    /// 推进迁移：每帧提交命令后调用，按时间片搬一小段，搬完即交接。
    /// </summary>
    private void PumpMigration()
    {
        if (Volatile.Read(ref switching) == 0)
            return;

        var clock = Stopwatch.StartNew();
        int migrated = 0;

        while (true)
        {
            // 时间片用完就留给下一帧（至少做一条，避免永远原地不动）。
            if (migrated > 0 && clock.Elapsed.TotalMilliseconds >= MigrationSliceMs)
                break;

            VGpuResourceEntry entry = null;

            lock (switchLock)
            {
                if (Volatile.Read(ref switching) == 0)
                    return;

                if (switchCursor < switchEntries.Count)
                {
                    entry = switchEntries[switchCursor];

                    // 预热还没做完（着色器还在后台编译）：这一帧先停在这里，
                    // 游标不推进 —— 否则就要在帧里同步等编译（100ms 级卡顿）。
                    if (entry.Prewarm != null && !entry.PrewarmDone)
                        return;

                    switchCursor++;
                }
            }

            if (entry == null)
                break;

            if (entry.IsReleased || entry.HasPendingHandle)
                continue;

            object newHandle;
            var target = switchTarget;
            var oldHandle = entry.Handle;

            InMigrationRebuild = true;
            try
            {
                newHandle = entry.Rebuild(target, oldHandle);
            }
            catch (Exception ex)
            {
                // 把失败的那条资源带上：不然只剩一句「内存不足」，不知道是哪张纹理
                FailSwitch(
                    new InvalidOperationException(
                        $"migrating {entry.Kind} '{entry.Name}' failed: {ex.Message}",
                        ex
                    )
                );
                return;
            }
            finally
            {
                InMigrationRebuild = false;
            }

            // 新设备对象就绪（内容已从旧设备拷过来，含此刻之前的所有修改）：
            // 之后的操作直接写它；之前排队的操作在这里补放（幂等，重复一次无害）。
            entry.SetPendingHandle(newHandle);
            entry.DrainPendingOps();
            migrated++;

        }


        bool allDone;
        lock (switchLock)
            allDone = switchCursor >= switchEntries.Count;

        if (!allDone)
            return;

        // 有交换链时：不在这里直接交接（此刻还在「提交之后、Swap 之前」）——
        // 交接早了，这一帧的 Swap 会落到新交换链上（显示空白/旧内容），
        // 旧交换链那一帧也没呈现（Veldrid 的呈现靠 Swap）。
        // 标记 ready，等这一帧的 Swap 完成后由 OnSwapchainSwapped 触发交接。
        if (switchSwapchains.Count > 0)
        {
            Volatile.Write(ref commitReady, 1);
            return;
        }

        CompleteSwitch();
    }

    /// <summary>
    /// 交换链 Swap 之后的通知：迁移已就绪时在这里做交接（帧边界、上一帧已呈现）。
    /// </summary>
    internal void OnSwapchainSwapped()
    {
        if (Volatile.Read(ref switching) == 0 || Volatile.Read(ref commitReady) == 0)
            return;

        lock (switchLock)
        {
            if (switchCursor < switchEntries.Count)
                return;
        }

        CompleteSwitch();
    }

    /// <summary>
    /// 交接：交换链换到目标（并补放迁移期间记在它上面的 Resize / vsync）、
    /// 全部待定句柄一次性换成当前句柄、<see cref="Current"/> 换成目标、
    /// 释放旧后端对象。旧设备保持渲染直到这里。
    /// </summary>
    private void CompleteSwitch()
    {
        IGraphicsDevice target;
        ISwapchain targetSwapchain;
        VGpuResourceEntry[] swapchains;

        lock (switchLock)
        {
            if (Volatile.Read(ref switching) == 0)
                return;

            target = switchTarget;
            targetSwapchain = switchTargetSwapchain;
            swapchains = [.. switchSwapchains];
        }

        try
        {
            // 1) 交换链：最后一个步骤。把目标交换链设为待定句柄，
            //    并补放迁移期间对交换链记下的操作（Resize / vsync）。
            for (int i = 0; i < swapchains.Length; i++)
            {
                var entry = swapchains[i];
                if (entry.IsReleased || entry.HasPendingHandle)
                    continue;

                object newSwapchain =
                    i == 0 && targetSwapchain != null
                        ? targetSwapchain
                        : entry.Rebuild(target, entry.Handle);

                entry.SetPendingHandle(newSwapchain);
                entry.DrainPendingOps();
            }

            // 2) 排空旧设备：最后一帧还可能在旧设备上跑着，旧句柄要等它跑完才能释放。
            current.WaitForIdle();

            // 2.5) 渲染目标的内容在迁移期间被旧设备继续画过（GPU 写入，操作日志记不到）：
            //      交接前把它们的最新内容从旧设备拷到新设备，否则新设备第一帧会显示
            //      迁移那一刻的旧内容（「一帧内容是前几帧的画面」）。
            RefreshRenderTargetTextures();

            // 3) 一次性交接：所有待定句柄换成当前句柄，收集旧句柄。
            var oldHandles = new List<(long Id, IDisposable Handle)>();
            foreach (var entry in table.SnapshotEntries())
            {
                var old = entry.CommitPending();
                if (old is IDisposable d)
                    oldHandles.Add((entry.Id, d));
            }

            // 4) Current 换成目标；旧设备 fence 视为已完成。
            var oldDevice = current;
            Volatile.Write(ref current, target);
            if (!ownedDevices.Contains(target))
                ownedDevices.Add(target);

            var oldEpoch = fenceEpoch;
            fenceEpoch = new VGpuFence.FenceEpoch();
            oldEpoch.Retire();

            // 5) 释放旧后端对象（逆创建序：依赖者先释放）。
            oldHandles.Sort((a, b) => b.Id.CompareTo(a.Id));
            foreach (var (_, handle) in oldHandles)
            {
                try
                {
                    handle.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        $"[VGraphicsDevice] '{Name}' old resource dispose failed: {ex.Message}"
                    );
                }
            }

            // 旧设备保留在 ownedDevices 里（资源已清空，设备上下文留到 Dispose
            // —— 也可以再次交给 Switch 复用，避免反复创建/销毁 Vulkan 实例）。
            if (!ownedDevices.Contains(oldDevice))
                ownedDevices.Add(oldDevice);
        }
        catch (Exception ex)
        {
            FailSwitch(ex);
            return;
        }

        ResetSwitchState();

        RaiseSafely(Switched, target, "Switched");
    }

    /// <summary>
    /// 把各 RenderTarget 的颜色附件纹理的最新内容从旧设备同步到待定（新设备）纹理上。
    /// <para>
    /// 纹理/缓冲在迁移期间的修改靠操作队列补放；但渲染目标的内容是 GPU 直接写的，
    /// 没法记操作 —— 交接前统一重拷一次。
    /// </para>
    /// </summary>
    private void RefreshRenderTargetTextures()
    {
        HashSet<VGpuResourceEntry> done = null;

        foreach (var entry in table.SnapshotEntries())
        {
            if (entry.IsReleased || entry.Shell is not VGpuRenderTarget rt)
                continue;
            if (rt.ColorShells is not { Length: > 0 } shells)
                continue;

            foreach (var shell in shells)
            {
                if (shell is not IVGpuResource res)
                    continue;

                var texEntry = res.Entry;
                if (texEntry.IsReleased || texEntry.HasPendingHandle == false)
                    continue;
                if (texEntry.PendingHandle is not ITexture newTex)
                    continue;
                if (texEntry.Handle is not ITexture oldTex)
                    continue;
                if (oldTex.SampleCount != SampleCount.Count1)
                    continue;

                // 多个 RT 可能共用同一张纹理：只同步一次。
                if (done != null && !done.Add(texEntry))
                    continue;
                if (done == null)
                    done = [texEntry];

                try
                {
                    VGpuResourceFactory.CopyTextureContent(oldTex, newTex);
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        $"[VGraphicsDevice] '{Name}' render target texture resync failed: {ex.Message}"
                    );
                }
            }
        }
    }

    /// <summary>切换失败：丢弃待定对象，<see cref="Current"/> 保持旧设备不变。</summary>
    private void FailSwitch(Exception ex)
    {
        Log.Error($"[VGraphicsDevice] '{Name}' switch failed, rolled back: {ex}");

        IGraphicsDevice target;

        lock (switchLock)
        {
            target = switchTarget;

            // 丢弃已经建好的待定对象。
            foreach (var entry in table.SnapshotEntries())
            {
                if (entry.TakePendingHandle() is IDisposable d)
                {
                    try
                    {
                        d.Dispose();
                    }
                    catch (Exception dex)
                    {
                        Log.Warning($"[VGraphicsDevice] rollback dispose failed: {dex.Message}");
                    }
                }
            }

            if (target != null && !ownedDevices.Contains(target))
                ownedDevices.Add(target);
        }

        ResetSwitchState();

        RaiseSafely(SwitchFailed, ex, "SwitchFailed");
    }

    private void ResetSwitchState()
    {
        lock (switchLock)
        {
            switchEntries.Clear();
            switchSwapchains.Clear();
            switchCursor = 0;
            switchTarget = null;
            switchTargetSwapchain = null;
            Volatile.Write(ref commitReady, 0);
            Volatile.Write(ref switching, 0);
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

        // 帧边界：推进切换（时间片）。
        PumpMigration();
    }

    /// <inheritdoc/>
    public IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList)
    {
        ThrowIfDisposed();

        if (current is not IGraphicsDeviceFences fences)
            throw new NotSupportedException(
                $"Backend device '{current.Name}' does not implement {nameof(IGraphicsDeviceFences)}."
            );

        // fence 属于这次提交（旧设备）：先记下它属于哪个代次，再推进切换
        //（切换可能在这次调用里就交接，旧代次随之退役）。
        var epoch = fenceEpoch;
        var fence = fences.SubmitCommandsAndAcquireFence(UnwrapCommandList(commandList));

        PumpMigration();

        return fence == null ? null : new VGpuFence(fence, epoch);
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

        Volatile.Write(ref switching, 0);

        // 逐个调用订阅者：一个抛异常不能让后面的订阅者漏收（例如内层设备继续释放）。
        RaiseSafely(Disposing, this, "Disposing");
        Disposing = null;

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

    /// <summary>
    /// 逐个调用多播订阅者：单个订阅者抛异常只记日志，不影响其余订阅者收到通知。
    /// </summary>
    private void RaiseSafely<T>(Action<T> handlers, T arg, string what)
    {
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<T>)handler)(arg);
            }
            catch (Exception ex)
            {
                Log.Error($"[VGraphicsDevice] '{Name}' {what} subscriber failed: {ex}");
            }
        }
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
