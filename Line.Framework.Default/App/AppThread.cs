using System.Collections.Concurrent;
using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    /// <summary>
    /// 应用的调度单元。两种形态：
    /// <list type="bullet">
    /// <item><b>节拍型</b>（默认）：<see cref="Do"/> 由 <see cref="Application.OnProcess"/>
    ///       按 <see cref="Interval"/> 派发，跑在 Application 的循环线程上。
    ///       <see cref="Do"/> 内部<b>不能</b>阻塞 —— 它一阻塞，整轮调度都停了。</item>
    /// <item><b>独占型</b>（<see cref="IsDedicated"/> 为真）：注册时由
    ///       <see cref="Application"/> 起一条独立的 OS 线程，<see cref="Do"/>
    ///       自己负责完整循环（含休眠），只在取消时返回。适合「需要长时间
    ///       独占一条线程」的活，例如渲染、SDL 事件泵。</item>
    /// </list>
    /// <para>
    /// <b>线程是线程，模块是模块</b>：本类不持有任何业务状态，模块在自己的
    /// <c>Init</c> 里创建并注册它、在 <c>OnDispose</c> 里注销。需要把活干到
    /// 这条线程上时，用 <see cref="Invoke"/> / <see cref="Post"/>（仅独占型）。
    /// </para>
    /// </summary>
    public abstract class AppThread : IName
    {
        public Application TargetApplication { get; internal set; }

        public virtual string Name => this.GetType().Name;

        public virtual required int Priority { get; set; }

        public virtual TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(2);

        internal TimeSpan _IntervalInBag;

        public virtual AppThread[] Depends { get; } = [];

        internal int[] DependCounterNums = [];

        protected internal abstract void OnStart();

        protected internal abstract Task Do(CancellationToken token);

        public virtual event Action<TimeSpan> OnDone;

        internal Task Doing;
        internal TimeSpan LastDidTime;
        internal int DoneCounter = int.MinValue;
        internal readonly CancellationTokenSource tokenSource = new();
        internal bool _disposed = false;
        private readonly Lock _disposeLock = new();
        internal readonly Lock _addLock = new();
        internal TimeSpan _nextTime = new();

        // ---------------------------------------------------------------- 独占线程

        /// <summary>
        /// 是否独占一条独立线程。
        /// <para>
        /// 为 <c>true</c> 时：<see cref="Application"/> 注册时用
        /// <c>LongRunning</c> 起线程，<see cref="Do"/> 跑满整个生命周期
        ///（内部自己写 while + 休眠），不会被按 <see cref="Interval"/> 反复派发。
        /// </para>
        /// <para>
        /// 为 <c>false</c>（默认）时：<see cref="Do"/> 是一轮的活，
        /// 由 <see cref="Application.OnProcess"/> 定时调用，且<b>必须立即返回</b>。
        /// </para>
        /// </summary>
        public virtual bool IsDedicated => false;

        /// <summary>
        /// 独占线程的 OS 线程 ID（未启动时为 0）。用于断言「这段代码在正确的线程上」。
        /// </summary>
        public int ThreadId { get; private set; }

        /// <summary>当前是否正跑在本线程上。</summary>
        public bool OnThread => ThreadId != 0 && Environment.CurrentManagedThreadId == ThreadId;

        /// <summary>
        /// 投递给本线程执行的任务队列。
        /// <para>
        /// <b>只在独占型下有意义</b>：节拍型的活本来就跑在 Application 的
        /// 循环线程上，没有「另一条线程」可投递。
        /// </para>
        /// </summary>
        private readonly ConcurrentQueue<Action> mailbox = new();

        /// <summary>
        /// 排队等待处理的任务数（诊断用）。
        /// </summary>
        public int PendingWorkCount => mailbox.Count;

        /// <summary>
        /// 把任务投递到本线程（不等待）。
        /// <para>
        /// 已经在目标线程上时直接执行 —— 避免自己等自己。
        /// </para>
        /// </summary>
        public void Post(Action work)
        {
            if (work == null)
                return;

            if (OnThread)
            {
                work();
                return;
            }

            mailbox.Enqueue(work);
        }

        /// <summary>
        /// 在本线程上执行并等待完成。
        /// <para>
        /// 已经在目标线程上时直接执行。**不要在目标线程上对同一个线程
        /// 调用它**（虽然 OnThread 分支挡掉了自己等自己，但嵌套场景仍可能
        /// 因消息泵未运行而永久等待）。
        /// </para>
        /// </summary>
        /// <param name="work">要执行的工作。</param>
        /// <param name="name">标签，仅用于异常日志。</param>
        /// <param name="timeout">等待上限；<see cref="TimeSpan.Zero"/> 表示不超时。</param>
        public void Invoke(
            Action work,
            string name = null,
            TimeSpan timeout = default
        )
        {
            if (work == null)
                return;

            if (OnThread)
            {
                work();
                return;
            }

            var tcs = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            mailbox.Enqueue(() =>
            {
                try
                {
                    work();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });

            if (timeout > TimeSpan.Zero)
            {
                if (!tcs.Task.Wait(timeout))
                    throw new TimeoutException(
                        $"{Name} did not run \"{name ?? "<unnamed>"}\" within "
                            + $"{timeout.TotalSeconds:0.#}s (queued {mailbox.Count})."
                    );
                tcs.Task.GetAwaiter().GetResult();
                return;
            }

            tcs.Task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// 取出并执行邮箱里的任务。<b>由独占型的 <see cref="Do"/> 循环主动调用</b>。
        /// <para>
        /// 设计成「谁跑循环谁泵」而不是由基类包一层：<see cref="Do"/> 的循环
        /// 边界只有实现自己知道（休眠在哪、先干活还是先泵），基类猜不准。
        /// </para>
        /// </summary>
        /// <returns>本次处理的任务数。</returns>
        protected int ProcessMessages()
        {
            int n = 0;
            while (mailbox.TryDequeue(out var work))
            {
                n++;
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Log.Error($"[{Name}] queued work threw: {ex}");
                }
            }
            return n;
        }

        /// <summary>
        /// 独占线程的入口：记录线程 ID → <see cref="OnStart"/> → <see cref="Do"/>。
        /// 由 <see cref="Application"/> 调用，业务代码不要直接调。
        /// </summary>
        internal async Task RunDedicated()
        {
            ThreadId = Environment.CurrentManagedThreadId;
            try
            {
                OnStart();
                await Do(tokenSource.Token);
            }
            catch (OperationCanceledException)
            {
                // 正常退出路径。
            }
            catch (Exception ex)
            {
                Log.Error($"[{Name}] dedicated thread crashed: {ex}");
            }
            finally
            {
                // 让 ThreadId 归零：之后 OnThread 恒 false，Invoke 会走队列
                //（此时队列无人消费，调用方的超时保护就是最后一道防线）。
                ThreadId = 0;
            }
        }

        /// <summary>
        /// 精确等待到某个时刻。
        /// <para>
        /// <b>为什么不能只用 <c>Thread.Sleep</c> / <c>Task.Delay</c></b>：
        /// Linux 上它们受系统定时器粒度限制（常见 1ms 或 4ms），
        /// 请求 1.04ms 会被舍入到 1ms 或 2ms，于是节拍在两者之间反复跳动。
        /// 对渲染无所谓，但对「每轮耗时」这类要拿来画柱状图的量，
        /// 会直接表现成锯齿。
        /// </para>
        /// <para>
        /// 做法是<b>粗睡 + 自旋</b>：先睡到距离目标 <see cref="SpinThreshold"/> 以内，
        /// 剩下的用 <see cref="Thread.SpinWait"/> 补齐。自旋期间占满一个核 ——
        /// 这是精确节拍的必然代价，故阈值默认 2ms，超出的部分仍走睡眠。
        /// </para>
        /// </summary>
        /// <param name="clock">计时基准（通常是循环开头 <c>StartNew</c> 的那个）。</param>
        /// <param name="target">目标时刻（相对于 <paramref name="clock"/>）。</param>
        /// <param name="token">取消令牌；自旋中也会检查。</param>
        /// <returns><c>true</c> 表示已到达目标；<c>false</c> 表示被取消。</returns>
        protected bool HibernateUntil(
            System.Diagnostics.Stopwatch clock,
            TimeSpan target,
            CancellationToken token
        )
        {
            while (true)
            {
                if (token.IsCancellationRequested)
                    return false;

                var remaining = target - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return true;

                // 差得还多：先让出 CPU 睡一段，留出阈值余量。
                if (remaining > SpinThreshold)
                {
                    var sleep = remaining - SpinThreshold;
                    try
                    {
                        Thread.Sleep(sleep);
                    }
                    catch (ThreadInterruptedException)
                    {
                        return false;
                    }
                    continue;
                }

                // 进入自旋区：SpinWait 会在适当时机自己 yield，
                // 既比裸 while 省电，又比 Sleep 精确。
                SpinWait sw = default;
                while (clock.Elapsed < target)
                {
                    if (token.IsCancellationRequested)
                        return false;

                    sw.SpinOnce();
                }
                return true;
            }
        }

        /// <summary>
        /// 进入自旋的距离阈值。越小越精确、越费 CPU。
        /// <para>
        /// 2ms 是折中：Linux 的定时器粒度通常在 1~4ms，留 2ms 余量能盖住抖动；
        /// 更小的值会让睡眠阶段几乎失效，变成全程自旋。
        /// </para>
        /// </summary>
        protected TimeSpan SpinThreshold { get; set; } = TimeSpan.FromMilliseconds(2);

        internal void Done(TimeSpan span)
        {
            OnDone?.Invoke(span);
        }

        internal void Dispose()
        {
            if (_disposed)
                return;
            lock (_disposeLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                try
                {
                    tokenSource?.Cancel();
                    Doing?.Wait(3000);
                    if (!(Doing?.IsCompleted ?? true))
                        throw new OperationCanceledException($"Time out");
                    OnDispose();
                    GC.SuppressFinalize(this);
                }
                catch
                {
                    _disposed = false;
                    throw;
                }
            }
        }

        protected abstract void OnDispose();
    }
}
