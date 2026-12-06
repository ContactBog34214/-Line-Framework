namespace Line.Framework;

/// <summary>
/// 主线程入口：<b>只是门面</b>。
/// <para>
/// 线程 / 调度 / 取消状态已经全部搬进 <see cref="EntryHandle"/>，本类只负责
/// 把静态调用转发给“当前句柄”（<see cref="EntryHandle.Current"/>），
/// 没有异步上下文时退回 <see cref="EntryHandle.Authority"/>。
/// </para>
/// <para>
/// <b>为什么要句柄</b>：套娃（窗口里的窗口）里每个应用都需要自己的取消与
/// 主线程投递通道。如果它们都共用 Entry 的全局状态，内层应用一关就会
/// 把外层一起带走，或者反过来谁也没法单独停下来。
/// </para>
/// <para>
/// <b>Run 的目标方法签名</b>：<c>Func&lt;EntryHandle, string[], Task&gt;</c>。
/// 第一参数从旧的 <c>CancellationToken</c> 变成了句柄 —— 令牌仍然可以从
/// <see cref="EntryHandle.Token"/> 取到。
/// </para>
/// </summary>
public static class Entry
{
    /// <summary>
    /// 主线程泵的基准频率（Hz）。&lt;= 0 表示不主动休眠。
    /// </summary>
    public static double BaseFrequency { get; set; } = 10000;

    /// <summary>是否还有存活的应用在运行。</summary>
    public static bool Running => EntryHandle.Authority != null;

    /// <summary>新增主线程托管任务（投递到当前句柄）。</summary>
    public static void AddFunc(Action<CancellationToken> func, double frequency) =>
        Handle.AddFunc(func, frequency);

    /// <summary>移除主线程托管任务。</summary>
    public static void RemoveFunc(Action<CancellationToken> func) => Handle.RemoveFunc(func);

    /// <summary>更新主线程托管任务的频率。</summary>
    public static void UpdateFunc(Action<CancellationToken> func, double frequency) =>
        Handle.UpdateFunc(func, frequency);

    /// <summary>取主线程托管任务的频率；不存在时返回 0。</summary>
    public static double GetFuncFrequency(Action<CancellationToken> func) =>
        Handle.GetFuncFrequency(func);

    /// <summary>把一次性任务提交到主线程。</summary>
    public static void DoOnMainThread(Action<CancellationToken> action) =>
        Handle.DoOnMainThread(action);

    /// <summary>
    /// 运行一个应用。根调用负责驱动共享的主线程泵；在已有句柄的上下文里调用时
    /// 创建子句柄，只等待自己的主任务，不再启动第二条泵。
    /// </summary>
    /// <param name="main">目标方法，参数为本应用的句柄与命令行参数。</param>
    /// <param name="args">命令行参数。</param>
    public static Task Run(Func<EntryHandle, string[], Task> main, string[] args) =>
        EntryHandle.Run(main, args, trap: null);

    /// <inheritdoc cref="Run(Func{EntryHandle, string[], Task}, string[])"/>
    /// <param name="trap">
    /// 越权取消的裁决回调，只对最外层（权威）句柄生效。
    /// 见 <see cref="EntryHandle.Trap"/>。
    /// </param>
    public static Task Run(
        Func<EntryHandle, string[], Task> main,
        string[] args,
        Func<EntryHandle, bool> trap
    ) => EntryHandle.Run(main, args, trap);

    /// <summary>取消当前应用（连同它的后代）。</summary>
    public static Task Cancel()
    {
        (EntryHandle.Current ?? EntryHandle.Authority)?.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>强制停止当前应用（等价于取消 + 从存活表摘除）。</summary>
    public static void ForceStop() =>
        (EntryHandle.Current ?? EntryHandle.Authority)?.Dispose();

    private static EntryHandle Handle =>
        EntryHandle.Current
        ?? EntryHandle.Authority
        ?? throw new InvalidOperationException(
            "No active EntryHandle; call Entry.Run before using Entry methods."
        );
}
