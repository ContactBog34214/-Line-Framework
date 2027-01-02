using System.Collections.Concurrent;
using System.Diagnostics;
using TedToolkit.Annotations.Documentations;

namespace Line.Framework;

/// <summary>
/// 一次 <see cref="Entry.Run"/> 的句柄：承载取消、主线程任务与父子关系。
/// <para>
/// <b>Entry 只是门面</b>：所有静态方法最终都转发到“当前句柄”
/// （<see cref="Current"/>，没有时退回 <see cref="Authority"/>）。
/// 线程 / 调度的全局状态因此从 Entry 搬到这里，每个应用（包括套娃里的内层应用）
/// 都拿到自己的句柄。
/// </para>
/// <para>
/// <b>权威（Authority）</b>：所有存活句柄里创建最早的那个，相当于 systemd 的 pid 1。
/// 只有它能直接调用 <see cref="CancelOther"/> / <see cref="CancelAll"/>；
/// 其他句柄调用时会进入权威的 <see cref="Trap"/>。权威被取消或释放后，
/// 权限自动交给下一个存活句柄。
/// </para>
/// <para>
/// <b>取消是结构化的</b>：<see cref="Cancel"/> 取消自己与全部后代；
/// 不会向上影响父句柄。根句柄被取消时，整棵树自然全停。
/// </para>
/// <para>
/// <b>Dispose 等价于 Cancel</b>，并额外把句柄从存活表里摘除（权威因此可能转移）。
/// </para>
/// </summary>
[DesignDecision("entry-handle-per-app", "每个应用使用独立 EntryHandle 承载取消与主线程投递。", "内层应用关闭不能影响外层应用，反之亦然。", "让所有应用共享 Entry 的全局状态。")]
public sealed class EntryHandle : IDisposable
{
    private static readonly object RegistryGate = new();
    private static readonly List<EntryHandle> Live = [];
    private static readonly AsyncLocal<EntryHandle> CurrentSlot = new();
    private static int nextId;

    private readonly CancellationTokenSource cancellation = new();
    private readonly ConcurrentDictionary<Action<CancellationToken>, double> funcs = new();
    private readonly ConcurrentDictionary<Action<CancellationToken>, double> lastRun = new();
    private readonly ConcurrentQueue<Action<CancellationToken>> once = new();
    private readonly List<EntryHandle> children = [];
    private readonly object childGate = new();
    private readonly int id = Interlocked.Increment(ref nextId);
    private readonly EntryHandle parent;

    private Task mainTask;
    private int disposed;

    internal EntryHandle(EntryHandle parent)
    {
        this.parent = parent;

        if (parent != null)
        {
            lock (parent.childGate)
                parent.children.Add(this);
        }
    }

    /// <summary>创建顺序编号（诊断用）。</summary>
    public int Id => id;

    /// <summary>本句柄的取消令牌。</summary>
    public CancellationToken Token => cancellation.Token;

    /// <summary>是否已经 Dispose。</summary>
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>是否已停止（取消或释放）。</summary>
    public bool IsStopped => IsDisposed || Token.IsCancellationRequested;

    /// <summary>是否仍在运行。</summary>
    public bool IsRunning => !IsStopped;

    /// <summary>父句柄；根句柄为 <c>null</c>。</summary>
    public EntryHandle Parent => parent;

    /// <summary>当前存活的子句柄快照。</summary>
    public IReadOnlyList<EntryHandle> Children
    {
        get
        {
            lock (childGate)
                return [.. children];
        }
    }

    /// <summary>
    /// 越权调用 <see cref="CancelOther"/> / <see cref="CancelAll"/> 时的裁决回调。
    /// <para>
    /// <b>只有权威句柄的 Trap 会被调用</b>；参数是发起调用的句柄，
    /// 返回 <c>true</c> 表示放行，<c>false</c> 表示拒绝。拒绝时框架会取消发起方
    /// 并抛出 <see cref="EntryAccessViolationException"/>；回调里也可以自行
    /// <c>Environment.FailFast</c> 之类直接终止进程。
    /// </para>
    /// </summary>
    public Func<EntryHandle, bool> Trap { get; set; }

    /// <summary>
    /// 当前异步上下文的句柄（Enter / Run 期间设置）。
    /// </summary>
    public static EntryHandle Current => CurrentSlot.Value;

    /// <summary>所有存活句柄里创建最早的一个（pid 1）。</summary>
    public static EntryHandle Authority
    {
        get
        {
            lock (RegistryGate)
            {
                foreach (var handle in Live)
                    if (!handle.IsStopped)
                        return handle;
            }

            return null;
        }
    }

    /// <summary>存活句柄快照（按创建顺序）。</summary>
    public static IReadOnlyList<EntryHandle> ActiveHandles
    {
        get
        {
            lock (RegistryGate)
                return [.. Live];
        }
    }

    #region 主线程任务

    /// <summary>把一次性任务提交到主线程。</summary>
    [SideEffect(SideEffectKind.INSTANCE_STATE_MUTATION, "把一次性任务加入本句柄的主线程队列。")]
    public void DoOnMainThread(Action<CancellationToken> action)
    {
        if (action != null)
            once.Enqueue(action);
    }

    /// <summary>注册一个按频率在主线程执行的任务。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="func"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException"><paramref name="frequency"/> 不合法或 action 已注册。</exception>
    /// <exception cref="ObjectDisposedException">句柄已停止。</exception>
    [Precondition<InvalidOperationException>("frequency 必须大于 0 或等于 -1，且同一 action 不能重复注册。")]
    [Precondition<ObjectDisposedException>("句柄尚未停止。")]
    [SideEffect(SideEffectKind.INSTANCE_STATE_MUTATION, "把任务及频率登记到本句柄的主线程任务表。")]
    public void AddFunc(Action<CancellationToken> func, double frequency)
    {
        if (func is null)
            throw new ArgumentNullException(nameof(func));
        if (frequency <= 0 && frequency != -1)
            throw new InvalidOperationException($"Frequency cannot be {frequency}");
        if (IsStopped)
            throw new ObjectDisposedException($"EntryHandle#{id}");
        if (!funcs.TryAdd(func, frequency))
            throw new InvalidOperationException("Action already exists");

        lastRun[func] = 0;
    }

    /// <summary>更新任务频率。</summary>
    public void UpdateFunc(Action<CancellationToken> func, double frequency)
    {
        if (frequency <= 0 && frequency != -1)
            throw new InvalidOperationException($"Frequency cannot be {frequency}");
        if (!funcs.TryGetValue(func, out var value))
            throw new InvalidOperationException("Action does not exist");

        funcs.TryUpdate(func, frequency, value);
    }

    /// <summary>取任务频率；不存在时返回 0。</summary>
    public double GetFuncFrequency(Action<CancellationToken> func) =>
        funcs.TryGetValue(func, out var value) ? value : 0;

    /// <summary>移除任务。</summary>
    public void RemoveFunc(Action<CancellationToken> func)
    {
        funcs.TryRemove(func, out _);
        lastRun.TryRemove(func, out _);
    }

    #endregion

    #region 取消

    /// <summary>
    /// 取消本句柄及其全部后代。不会影响父句柄。
    /// </summary>
    public void Cancel() => CancelCore();

    /// <summary>
    /// 取消其他应用（本句柄及其子树之外的存活句柄）。
    /// <para>只有权威句柄可以直接调用；其他句柄会进入权威的 <see cref="Trap"/>。</para>
    /// </summary>
    public void CancelOther()
    {
        RequireAuthority(nameof(CancelOther));

        var keep = new HashSet<EntryHandle>();
        CollectSubtree(this, keep);

        // 取消“其他”句柄时，调用方自己的子树必须被保护：
        // 取消父句柄会级联到它的全部后代，调用方自然也在其中。
        foreach (var handle in ActiveHandles)
            if (!keep.Contains(handle))
                handle.CancelCore(keep);
    }

    /// <summary>
    /// 取消全部存活句柄（包括自己）。
    /// <para>只有权威句柄可以直接调用；其他句柄会进入权威的 <see cref="Trap"/>。</para>
    /// </summary>
    public void CancelAll()
    {
        RequireAuthority(nameof(CancelAll));

        foreach (var handle in ActiveHandles)
            handle.CancelCore();
    }

    /// <summary>释放等价于取消，并把句柄从存活表里摘除。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        CancelCore();

        lock (RegistryGate)
            Live.Remove(this);

        if (parent != null)
        {
            lock (parent.childGate)
                parent.children.Remove(this);
        }
    }

    /// <param name="protect">
    /// 需要跳过的子树（用于 CancelOther：调用方及其后代不能被父级的级联取消带走）。
    /// </param>
    private void CancelCore(HashSet<EntryHandle> protect = null)
    {
        if (protect != null && protect.Contains(this))
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放过：取消令牌的行为等价于已取消。
        }

        EntryHandle[] kids;
        lock (childGate)
            kids = [.. children];

        foreach (var child in kids)
            child.CancelCore(protect);
    }

    private static void CollectSubtree(EntryHandle root, HashSet<EntryHandle> into)
    {
        into.Add(root);
        foreach (var child in root.Children)
            CollectSubtree(child, into);
    }

    private void RequireAuthority(string operation)
    {
        if (IsStopped)
            throw new ObjectDisposedException($"EntryHandle#{id}");

        var authority = Authority;
        if (ReferenceEquals(authority, this))
            return;

        bool allow = authority?.Trap?.Invoke(this) ?? false;
        if (allow)
            return;

        CancelCore();
        throw new EntryAccessViolationException(this, authority, operation);
    }

    #endregion

    #region 运行与调度

    /// <summary>
    /// 创建句柄、执行目标方法；根句柄负责驱动共享的主线程泵。
    /// </summary>
    internal static async Task Run(
        Func<EntryHandle, string[], Task> main,
        string[] args,
        Func<EntryHandle, bool> trap
    )
    {
        ArgumentNullException.ThrowIfNull(main);

        var parent = Current;
        var handle = new EntryHandle(parent);

        // 只有最外层（没有父句柄）的 Trap 有权威意义。
        if (parent == null && trap != null)
            handle.Trap = trap;

        lock (RegistryGate)
            Live.Add(handle);

        var previous = CurrentSlot.Value;
        CurrentSlot.Value = handle;

        try
        {
            handle.mainTask = main(handle, args) ?? Task.CompletedTask;

            // 只有根句柄驱动泵；嵌套 Run 只是等待自己的主任务，
            // 它的主线程任务由根的泵统一执行。
            if (parent == null)
                PumpUntil(handle);

            await handle.mainTask;
        }
        finally
        {
            CurrentSlot.Value = previous;
            handle.Dispose();
        }
    }

    /// <summary>
    /// 在所有存活句柄之间轮流调度，直到根句柄的主任务结束或被取消。
    /// </summary>
    private static void PumpUntil(EntryHandle primary)
    {
        var stopwatch = Stopwatch.StartNew();
        double lastSleep = 0;

        while (!(primary.mainTask?.IsCompleted ?? true) && !primary.Token.IsCancellationRequested)
        {
            double now = stopwatch.Elapsed.TotalMilliseconds;

            foreach (var handle in ActiveHandles)
            {
                if (handle.IsStopped)
                    continue;

                // 让任务内部的静态 Entry.* 调用解析到它自己的句柄。
                var previous = CurrentSlot.Value;
                CurrentSlot.Value = handle;
                try
                {
                    handle.Pump(now);
                }
                finally
                {
                    CurrentSlot.Value = previous;
                }
            }

            double wait = Entry.BaseFrequency > 0 ? 1000d / Entry.BaseFrequency : 0;
            double afterPump = stopwatch.Elapsed.TotalMilliseconds;
            double sleep = wait - Math.Min(wait, afterPump - lastSleep);
            if (sleep < 0)
                sleep = 0;

            lastSleep = afterPump + sleep;

            try
            {
                Task.Delay(TimeSpan.FromMilliseconds(sleep), primary.Token)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

    private void Pump(double nowMs)
    {
        var token = Token;
        List<Action<CancellationToken>> due = null;

        foreach (var pair in funcs)
        {
            double frequency = pair.Value;
            double interval = frequency > 0 ? 1000d / frequency : 0;

            if (!lastRun.TryGetValue(pair.Key, out double last))
            {
                lastRun[pair.Key] = 0;
                last = 0;
            }

            if (nowMs - last < interval)
                continue;

            lastRun[pair.Key] = nowMs;
            (due ??= []).Add(pair.Key);
        }

        if (due != null)
        {
            foreach (var func in due)
            {
                try
                {
                    func(token);
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }
            }
        }

        while (once.TryDequeue(out var action))
        {
            try
            {
                action?.Invoke(token);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        }
    }

    #endregion
}

/// <summary>
/// 非权威句柄调用 <see cref="EntryHandle.CancelOther"/> /
/// <see cref="EntryHandle.CancelAll"/>，且权威的 Trap 拒绝（或没有 Trap）时抛出。
/// </summary>
public sealed class EntryAccessViolationException : Exception
{
    public EntryAccessViolationException(
        EntryHandle caller,
        EntryHandle authority,
        string operation
    )
        : base(
            $"EntryHandle#{caller?.Id} is not allowed to call {operation}; "
                + $"the authoritative handle is {(authority == null ? "<none>" : $"#{authority.Id}")}."
        )
    {
        Caller = caller;
        Authority = authority;
        Operation = operation;
    }

    /// <summary>发起越权调用的句柄。</summary>
    public EntryHandle Caller { get; }

    /// <summary>当时的权威句柄。</summary>
    public EntryHandle Authority { get; }

    /// <summary>被调用的操作名。</summary>
    public string Operation { get; }
}
