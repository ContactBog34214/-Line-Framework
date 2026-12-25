using System.Collections.Concurrent;
using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    /// <summary>
    /// 应用的调度单元：一段按 <see cref="Interval"/> 反复执行的活。
    /// <para>
    /// <b><see cref="Do"/> 只放「每次执行要做的代码」</b> —— 不许自己写
    /// <c>while</c> 循环、不许自己 <c>Sleep</c>、不许自己算周期。定拍全部由
    /// <see cref="Application.OnProcess"/> 负责：到点了它要么直接内联调用，
    /// 要么向线程发一次「跑一轮」的请求。
    /// </para>
    /// <list type="bullet">
    /// <item><b>多线程模式</b>（默认）：每一轮都投给这条线程自己的线程，发起后不等。</item>
    /// <item><b>单线程模式</b>：<see cref="RequiresOwnThread"/> 为真的线程仍然
    ///       投给自己的线程，但<b>等它跑完</b>再轮到下一条；其余线程直接内联执行。</item>
    /// </list>
    /// <para>
    /// 另有两个硬约束：<see cref="RequiresAppThread"/>（只能在应用线程，
    /// 例如 Wayland 的事件泵）与 <see cref="RequiresOwnThread"/>（只能在
    /// 自己的线程，例如绑定了 GPU 设备的渲染）。
    /// </para>
    /// <para>
    /// <b>线程是线程，模块是模块</b>：本类不持有任何业务状态，模块在自己的
    /// <c>Init</c> 里创建并注册它、在 <c>OnDispose</c> 里注销。需要把活干到
    /// 这条线程上时，用 <see cref="Invoke"/> / <see cref="Post"/>。
    /// </para>
    /// </summary>
    public abstract class AppThread : IName
    {
        public Application TargetApplication { get; internal set; }

        private string name;

        /// <summary>
        /// 线程名。默认是<b>自己的类名</b>（<see cref="object.GetType"/>），可以自定义。
        /// <para>
        /// 它同时是两处东西的名字：
        /// </para>
        /// <list type="bullet">
        /// <item><b>日志前缀</b>：线程起来的瞬间就登记给 <see cref="Log"/>，
        ///       于是这条线程打的每条日志都是 <c>[Name/Level]</c>。</item>
        /// <item><b>OS 线程名</b>：<c>new Thread</c> 能改就改；
        ///       <c>Task.Factory.StartNew(LongRunning)</c> 起的那条线程
        ///       已经被运行时命名成 ".NET Long Running Task"，而
        ///       <c>Thread.Name</c> 只允许赋值一次 —— 改不动，
        ///       只能靠上面那条登记来保证日志里显示正确。</item>
        /// </list>
        /// <para>
        /// 注意它是<b>可写</b>的，且没有 <c>virtual</c>：派生类想改名请赋值
        /// （构造器里 <c>Name = "xxx"</c>），不要再重写属性 —— 那样基类
        /// 就不知道该用哪个名字去登记了。
        /// </para>
        /// </summary>
        public string Name
        {
            get => name ?? GetType().Name;
            set => name = value;
        }

        public virtual required int Priority { get; set; }

        public virtual TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(2);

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

        /// <summary>最近一次被派发时的 <c>Interval</c>，用来发现运行期间的间隔变更。</summary>
        internal TimeSpan _IntervalInBag = new();

        // ---------------------------------------------------------------- 线程归属与邮箱

        /// <summary>
        /// 本线程的 OS 线程 ID（未认领 / 串行模式下为 0）。
        /// 用于断言「这段代码在正确的线程上」。
        /// </summary>
        public int ThreadId { get; private set; }

        /// <summary>当前是否正跑在本线程上。</summary>
        public bool OnThread => ThreadId != 0 && Environment.CurrentManagedThreadId == ThreadId;

        /// <summary>
        /// 投递给本线程执行的任务队列。
        /// <para>
        /// 由这条线程的循环每轮开头泵一次（见 <see cref="RunWorker"/>），
        /// 串行模式下由应用循环代泵（见 <see cref="Application.OnProcess"/>）。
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
        /// 取出并执行邮箱里的任务。
        /// <para>
        /// <b>谁来调</b>：自己的线程上由 <see cref="RunWorker"/> 每轮开头调；
        /// 内联派发时由 <see cref="Application.OnProcess"/> 代劳。
        /// </para>
        /// <para>
        /// <c>protected internal</c> 而不是 <c>protected</c>：<see cref="Application"/>
        /// 不是派生类，但必须能调用它。
        /// </para>
        /// </summary>
        /// <returns>本次处理的任务数。</returns>
        protected internal int ProcessMessages()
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
        /// 精确等待到某个时刻。语义与实现见 <see cref="ThreadWaiter.Until"/>。
        /// <para>
        /// 自旋阈值来自 <see cref="WaitMode"/>（或 <see cref="CustomSpinThreshold"/>
        /// 覆盖）—— 档位选择本质是「精度换 CPU」。
        /// </para>
        /// </summary>
        protected bool HibernateUntil(
            System.Diagnostics.Stopwatch clock,
            TimeSpan target,
            CancellationToken token
        ) => ThreadWaiter.Until(clock, target, EffectiveSpinThreshold, token);

        /// <summary>
        /// 等待策略。决定「离目标还有多久就开始自旋」。
        /// <para>
        /// 默认 <see cref="ThreadWaitMode.Standard"/>。通常由
        /// <see cref="Application.ThreadWaitMode"/> 统一设置 ——
        /// 应用会把档位传播给所有线程，单独改某个线程只在特定场景下有意义
        ///（例如渲染线程要比调度线程更精确）。
        /// </para>
        /// </summary>
        public ThreadWaitMode WaitMode { get; set; } = ThreadWaitMode.Standard;

        /// <summary>
        /// 自定义自旋阈值。<b>非 null 时覆盖 <see cref="WaitMode"/> 推出的值。</b>
        /// <para>
        /// 只有需要「档位之外的精确值」时才用；正常情况请设
        /// <see cref="WaitMode"/>，它的三个档位是经过权衡的。
        /// </para>
        /// </summary>
        public TimeSpan? CustomSpinThreshold { get; set; }

        /// <summary>
        /// 实际生效的自旋阈值。
        /// <para>
        /// 优先 <see cref="CustomSpinThreshold"/>，否则由 <see cref="WaitMode"/> 决定
        ///（数值集中在 <see cref="ThreadWaiter.SpinThresholdOf"/>）。
        /// </para>
        /// </summary>
        protected TimeSpan EffectiveSpinThreshold =>
            CustomSpinThreshold ?? ThreadWaiter.SpinThresholdOf(WaitMode);

        #region 自己的线程

        /// <summary>
        /// <b>必须留在应用循环线程上</b>（不受 <see cref="Application.MultiThread"/> 影响）。
        /// <para>
        /// 这不是「想不想独占」的偏好，而是<b>平台约束</b>：
        /// Wayland 下 <c>wl_display</c> 与创建窗口的线程绑定，
        /// 换一条线程 <c>PumpEvents</c> 会直接卡死；Windows 也要求主线程。
        /// 所以 <c>InputEventThread</c> 在「不能跨线程泵」时把它设成 <c>true</c>。
        /// </para>
        /// </summary>
        public virtual bool RequiresAppThread => false;

        /// <summary>
        /// <b>是否始终在自己的线程上执行</b>（唯一的线程归属开关）。
        /// <list type="bullet">
        /// <item><c>true</c>：两种模式下都起一条自己的线程。单线程模式下由应用循环
        ///       「点名」并<b>等它跑完</b>，所以串行顺序依然成立。</item>
        /// <item><c>false</c>：多线程模式下仍跑在自己的线程上（各跑各的）；
        ///       单线程模式下直接内联到应用循环执行。</item>
        /// </list>
        /// <para>
        /// 用在「资源绑定了线程」的场景：GPU 设备与交换链绑定在创建设备的那条
        /// 线程上，换线程调 GPU 是未定义行为 —— 渲染因此声明 <c>true</c>。
        /// </para>
        /// <para>
        /// 与 <see cref="RequiresAppThread"/> 正好相反：那个是「只能在应用线程」。
        /// </para>
        /// </summary>
        public virtual bool RequiresOwnThread => false;

        /// <summary>
        /// <b>这一拍多花的耗时，是否要在下一次调度时提前补回来</b>（仅多线程模式生效）。
        /// <para>
        /// 多线程模式下应用循环按 <see cref="Interval"/> 派发、<b>不等结果</b>：
        /// 唤醒延迟、调度抖动、<c>Do</c> 本身耗时都会让实际节拍比
        /// <see cref="Interval"/> 更长，而且这份误差会一直留在相位上。
        /// 置 <c>true</c> 时，调度方会把最近一轮「实际周期 − Interval」的部分
        /// 从下一拍的到期时间里扣掉（即下一次派发提前），让长期平均周期
        /// 收敛到 <see cref="Interval"/>。
        /// </para>
        /// <para>
        /// 单线程模式是同步派发，下一拍本来就是「本轮结束 + Interval」，
        /// 不需要也无法提前，所以本属性只在多线程下生效。
        /// </para>
        /// <para>
        /// 提前量最多一个 <see cref="Interval"/>（超出再多也只是「立刻再跑」），
        /// 不会把到期时间推到过去之外更远。
        /// </para>
        /// <para>
        /// 是否真的启用这份提前量还受 <see cref="Application.LagCatchUp"/> 约束：
        /// <see cref="LagCatchUpMode.OneFrame"/>（默认）才补，至多补一帧；
        /// <see cref="LagCatchUpMode.None"/> 时按正常速度继续，不补。
        /// </para>
        /// </summary>
        public abstract bool CompensateExtraTime { get; }

        /// <summary>上一轮 <see cref="Do"/> 的开始时刻（Stopwatch ticks；-1 = 还没有过）。</summary>
        private long _lastRoundStartTicks = -1;

        /// <summary>最近一轮超出 <see cref="Interval"/> 的耗时（Stopwatch ticks）。</summary>
        private long _lastRoundExtraTicks;

        /// <summary>
        /// 最近一轮超出 <see cref="Interval"/> 的耗时（非负，且不超过 <see cref="Interval"/>）。
        /// 供 <see cref="Application.OnProcess"/> 在 <see cref="CompensateExtraTime"/> 为真时补偿。
        /// </summary>
        internal TimeSpan LastRoundExtra =>
            TimeSpan.FromTicks(Volatile.Read(ref _lastRoundExtraTicks));

        /// <summary>
        /// 一轮 <see cref="Do"/> 真正结束时触发（在 worker 线程上；触发时
        /// <see cref="IsRoundInFlight"/> 已清零）。
        /// <para>
        /// 供应用循环做「提前醒来」的信号：在飞的慢轮一结束就立刻补发下一拍，
        /// 不必让应用循环在过去的 due 上空转、也不用等到某个到期时刻。
        /// </para>
        /// </summary>
        internal event Action RoundFinished;

        /// <summary>本轮是否正在跑（防止同一线程叠两轮）。</summary>
        private int roundInFlight;

        /// <summary>本轮是否正在执行。</summary>
        internal bool IsRoundInFlight => Volatile.Read(ref roundInFlight) != 0;

        /// <summary>是否已经有自己的线程（懒创建）。</summary>
        internal bool HasWorker => workerStarted;

        /// <summary>
        /// 线程是否已经<b>被创建过</b>。与 <see cref="worker"/> 分开：后者由线程
        /// 自己写入，创建后到它真正跑起来之间有个窗口，用它会漏判成「还没建」。
        /// </summary>
        private volatile bool workerStarted;

        private Thread worker;

        /// <summary>保护 <see cref="worker"/> 的创建（渲染线程会在注册期主动启动，
        /// 与应用循环的首次派发可能同时发生）。</summary>
        private readonly Lock workerLock = new();

        /// <summary>「跑一轮」的请求信号：应用循环发，线程收到就执行一次 <see cref="Do"/>。</summary>
        private readonly SemaphoreSlim roundRequest = new(0, 1);

        /// <summary>本轮的完成通知；只在「等它跑完」时挂（多线程模式不挂）。</summary>
        private volatile TaskCompletionSource roundDone;

        /// <summary>
        /// 应用循环调用：让这条线程跑一轮 <see cref="Do"/>。
        /// <para>
        /// 线程到这时才第一次创建（<see cref="EnsureWorker"/>）：注册时不建线程，
        /// 免得一个从没被调度过的线程白占一条栈。
        /// </para>
        /// </summary>
        /// <param name="waitForCompletion">
        /// <c>true</c>：等它跑完（单线程模式 + <see cref="RequiresOwnThread"/>）；
        /// <c>false</c>：只发起不等（多线程模式）。
        /// </param>
        /// <returns><c>false</c> 表示这一拍没跑（线程起不来 / 上一轮还没结束）。</returns>
        internal bool RunRound(bool waitForCompletion, CancellationToken token)
        {
            if (!EnsureWorker())
                return false;

            // 上一轮还没结束：这一拍跳过。tick 比 Interval 长时宁可掉拍，
            // 也不叠加 —— 叠加会让同一个对象被两轮同时改。
            if (Interlocked.CompareExchange(ref roundInFlight, 1, 0) != 0)
                return false;

            var tcs = waitForCompletion
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;

            // 先挂完成通知再发请求，否则对方可能跑完时这里还是 null（通知丢失）。
            roundDone = tcs;

            try
            {
                roundRequest.Release();
            }
            catch (SemaphoreFullException)
            {
                // 上一个请求还没被消费（理论上被 roundInFlight 挡住了，这里是兜底）。
                // 绝不能让它冒泡 —— 它会让 OnProcess 抛异常，而 RunLoop 捕获后
                // 会按 DefaultInterval 睡一整轮，表现为「周期固定卡在 10ms」。
                Log.Error($"[{Name}] Previous round request was not consumed (SemaphoreFull); merging into this round.");
            }

            if (tcs == null)
                return true;

            // <b>有心跳、也有上限</b>：永不返回就等于整条应用循环（含事件泵）停摆。
            // 丢一拍远好过让程序停止响应。
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var logged = TimeSpan.Zero;

            try
            {
                while (!tcs.Task.Wait(TimeSpan.FromMilliseconds(200), token))
                {
                    if (waited.Elapsed > TimeSpan.FromSeconds(5))
                    {
                        Log.Error(
                            $"[{Name}] Round did not finish within 5s; skipping this tick (ThreadId={ThreadId})."
                        );
                        return false;
                    }

                    if (waited.Elapsed - logged > TimeSpan.FromSeconds(2))
                    {
                        logged = waited.Elapsed;
                        Log.Warning(
                            $"[{Name}] App loop has been waiting {logged.TotalSeconds:0.#}s for this round to finish."
                        );
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 关闭路径。
            }
            finally
            {
                roundDone = null;
            }

            return true;
        }

        /// <summary>确保线程存在（懒创建；已存在直接返回）。</summary>
        private bool EnsureWorker()
        {
            // 快路径：绝大多数调用（每秒上千次）线程早就有了，不该为此抢锁。
            if (workerStarted)
                return true;

            // 慢路径可能被两方同时触发（注册期的 StartWorker 与首次派发的 RunRound），
            // 加锁避免建出两条线程。
            lock (workerLock)
            {
                if (workerStarted)
                    return true;

                if (tokenSource.IsCancellationRequested)
                    return false;

                // 先置位再起线程：从此刻起别的调用方不该再建第二条。
                workerStarted = true;

                var self = this;
                Doing = Task.Factory
                    .StartNew(
                        () => self.RunWorker(),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                    .Unwrap();

                return true;
            }
        }

        /// <summary>
        /// 启动线程并等它就绪（<see cref="ThreadId"/> 可用）。
        /// <para>
        /// 给「初始化阶段就要在这条线程上干活」的模块用（例如 GPU 模块要在
        /// 渲染线程上创建设备）。用「等 ThreadId」而不是「等一次 Do」：
        /// 后者要求先发一轮请求，而那时设备还不存在，Do 什么也做不了。
        /// </para>
        /// </summary>
        internal bool StartWorker(TimeSpan timeout)
        {
            if (!EnsureWorker())
                return false;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (ThreadId == 0 && clock.Elapsed < timeout)
                Thread.Sleep(1);

            return ThreadId != 0;
        }

        /// <summary>
        /// 在<b>当前线程</b>上认领这条逻辑线程。
        /// <para>
        /// 只做一件事：把 <see cref="ThreadId"/> 指向当前线程，于是
        /// <see cref="OnThread"/> 为真、<see cref="Invoke"/> 直接执行而不是入队
        /// 等一条并不存在的线程来取。
        /// </para>
        /// <para>
        /// <b>刻意不登记日志名</b>：串行模式下一条 OS 线程上轮流跑多个逻辑线程，
        /// 登记表按线程 ID 索引，谁最后登记整条线程就都变成谁的名字
        /// （表现为「单线程模式下所有日志都挂着输入线程的名字」）。
        /// 日志名由派发方用 <see cref="Log.SwapThreadName"/> 按作用域临时切换。
        /// </para>
        /// <para>幂等：已经认领过就直接返回。</para>
        /// </summary>
        internal void AdoptCurrentThread()
        {
            if (ThreadId != 0)
                return;

            ThreadId = Environment.CurrentManagedThreadId;
        }

        /// <summary>
        /// 线程主循环：<b>泵邮箱 → 等一次请求 → 跑一轮 <see cref="Do"/> → 回报</b>。
        /// <para>
        /// <b>定拍不在这里</b>：什么时候跑由应用循环决定
        /// （多线程模式下它到点就发请求、不等结果；单线程模式下发请求并等回报）。
        /// 这样「每轮只在目标线程上执行一次 Do」这条在两种模式下完全一致，
        /// 也不需要任何额外的互斥锁。
        /// </para>
        /// <para>
        /// <b>全程同步</b>（<c>GetAwaiter().GetResult()</c> 而不是 <c>await</c>）：
        /// 没有 SynchronizationContext 时，<c>await</c> 的续体会甩到线程池，
        /// 于是 GPU 调用就跑到别的线程上了 —— 那是 134 的来源。
        /// </para>
        /// </summary>
        internal Task RunWorker()
        {
            ThreadId = Environment.CurrentManagedThreadId;

            // 给 OS 线程起名（调试器 / htop 里能看见）。LongRunning 起的线程
            // 已被运行时命名成 ".NET Long Running Task"，改不动 —— 那种情况
            // 靠登记表保证日志里显示正确。
            if (string.IsNullOrEmpty(Thread.CurrentThread.Name))
                Thread.CurrentThread.Name = Name;
            Log.BindCurrentThread(Name);

            worker = Thread.CurrentThread;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan lastDoneAt = TimeSpan.Zero;

            try
            {
                OnStart();

                while (!tokenSource.IsCancellationRequested)
                {
                    // 邮箱优先，而且必须**每轮都泵**：这条线程在不跑 Do 的时候
                    // 也要能响应 Invoke（例如 GPU 模块要在这条线程上建设备）。
                    // 2ms 的轮询间隔对命令类调用足够，又不至于空转烧核。
                    ProcessMessages();

                    bool requested;
                    try
                    {
                        requested = roundRequest.Wait(
                            TimeSpan.FromMilliseconds(2),
                            tokenSource.Token
                        );
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (!requested)
                        continue;

                    tokenSource.TryReset();

                    // 记录真实节拍：本次 Do 开始到上一轮 Do 开始（含等待与唤醒延迟）。
                    // 与 Interval 的差就是这一拍「多花的耗时」，供调度方补偿。
                    var roundStart = clock.Elapsed;
                    if (_lastRoundStartTicks >= 0)
                    {
                        var period = TimeSpan.FromTicks(roundStart.Ticks - _lastRoundStartTicks);
                        var extra = period - Interval;
                        if (extra < TimeSpan.Zero)
                            extra = TimeSpan.Zero;
                        if (extra > Interval)
                            extra = Interval;
                        Volatile.Write(ref _lastRoundExtraTicks, extra.Ticks);
                    }
                    _lastRoundStartTicks = roundStart.Ticks;

                    bool exit = false;
                    try
                    {
                        var round = Do(tokenSource.Token);
                        round?.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        // <b>只有本线程自己被取消才算退出</b>：Do 内部偶然抛出的
                        // OCE 不该让线程静默消失（那会让应用循环永远等不到回报）。
                        exit = tokenSource.IsCancellationRequested;
                        if (!exit)
                            Log.Error(
                                $"[{Name}] Do threw OperationCanceledException (ignored)"
                            );
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[{Name}] Do threw: {ex}");
                    }
                    finally
                    {
                        // 收尾必须做全，否则这一轮永远不会被标记完成。
                        try
                        {
                            Done(clock.Elapsed - lastDoneAt);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[{Name}] OnDone threw: {ex}");
                        }
                        lastDoneAt = clock.Elapsed;

                        Volatile.Write(ref roundInFlight, 0);
                        roundDone?.TrySetResult();

                        try
                        {
                            RoundFinished?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[{Name}] RoundFinished handler threw: {ex}");
                        }
                    }

                    if (exit)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出路径。
            }
            catch (Exception ex)
            {
                Log.Error($"[{Name}] worker thread crashed: {ex}");
            }
            finally
            {
                // 退出必须留痕：线程一消失，应用循环点名就永远等不到回报
                // （表现为整个程序卡死，而日志里只有沉默）。
                // 顺序要紧：先打日志再解绑名字，否则前缀会退化成方法名。
                Log.Debug(
                    $"[{Name}] worker exiting (canceled={tokenSource.IsCancellationRequested})",
                    foldKey: "AppThread.Exit"
                );

                ThreadId = 0;
                worker = null;
                Log.UnbindCurrentThread();
            }

            return Task.CompletedTask;
        }

        #endregion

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

                    // 有 worker 时，Do 跑在 Doing 那条工作线程的循环里；
                    // 没有 worker（纯内联）时 Doing 是 null，无需等待。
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
