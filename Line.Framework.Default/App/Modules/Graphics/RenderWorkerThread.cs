using System.Diagnostics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 渲染线程：GPU 设备所属的唯一线程。
    /// <para>
    /// <b>为什么必须是独占线程</b>：SDL3 要求所有 GPU 调用与
    /// <c>SDL_CreateGPUDevice</c> 同线程。把渲染放在 Application 的循环里
    /// 意味着「渲染一帧 = 阻塞事件泵一整帧」，输入延迟直接等于帧时长。
    /// 独立出去之后两者互不影响。
    /// </para>
    /// <para>
    /// <b>由 <see cref="GPUModule"/> 创建并拥有</b>，注册给
    /// <see cref="Application"/> 只是为了「统一停止」：模块自己知道怎么起、
    /// 怎么停，Application 不需要理解渲染。
    /// </para>
    /// </summary>
    public sealed class RenderWorkerThread : AppThread
    {
        public override bool IsDedicated => true;

        /// <summary>
        /// 每轮的主体工作。由渲染模块通过 <see cref="SetTick"/> 注入。
        /// <para>
        /// 用回调而不是继承：线程不该知道「渲染什么」，
        /// 否则每加一种渲染器都要派生一个新线程。
        /// </para>
        /// </summary>
        private Func<CancellationToken, Task> tick;

        /// <summary>线程起来后置位，供 Init 同步等待。</summary>
        private readonly ManualResetEventSlim ready = new(false);

        /// <summary>
        /// 创建渲染线程。
        /// <para>
        /// <b><see cref="System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"/></b>
        /// 是必需的：<see cref="AppThread.Priority"/> 声明为 <c>required</c>，
        /// 而正常写法要求调用方在对象初始化器里给值。渲染线程的优先级是固定的
        /// （100，低于窗口事件泵），没必要让每个调用方重复写一遍，
        /// 因此在这里一次性设好并声明「这个构造器已经满足了 required 成员」。
        /// </para>
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public RenderWorkerThread()
        {
            Priority = 100;
            Interval = TimeSpan.FromMilliseconds(1);
        }

        /// <summary>
        /// 设置每轮要做的事。<b>必须在 <see cref="Start"/> 之前或线程启动初期调用。</b>
        /// </summary>
        public void SetTick(Func<CancellationToken, Task> onTick) => tick = onTick;

        /// <summary>是否已经启动过（防重复 Start 造成永久等待）。</summary>
        private bool started;

        /// <summary>
        /// 启动线程并等待它就绪（<see cref="ThreadId"/> 已可用）。
        /// </summary>
        /// <param name="app">
        /// 所属应用。<b>必须显式传入</b>：本方法在模块的 <c>Init</c> 里调用，
        /// 那时 <see cref="AppThread.TargetApplication"/> 还是 null（它由
        /// <see cref="Application.RegisterThreads"/> 赋值），用属性去注册
        /// 会静默跳过、线程永远起不来。
        /// </param>
        public void Start(Application app)
        {
            if (app == null)
                throw new ArgumentNullException(
                    nameof(app),
                    "RenderWorkerThread.Start needs the Application; TargetApplication is "
                        + "not set until RegisterThreads runs."
                );

            if (started)
                throw new InvalidOperationException(
                    $"{Name} has already been started; create a new instance instead. "
                        + "Re-registering a running thread is a no-op in RegisterThreads, "
                        + "which would make the readiness wait below time out."
                );

            started = true;
            app.RegisterThreads([this]);

            if (!ready.Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException(
                    $"{Name} did not become ready within 5s (thread failed to start)."
                );
        }

        protected internal override void OnStart() { }

        protected internal override Task Do(CancellationToken token)
        {
            ready.Set();

            RunLoop(token);
            return Task.CompletedTask;
        }

        /// <summary>
        /// 渲染循环。<b>完全同步</b>：GPU 调用要求固定在创建 device 的线程上，
        /// 任何 <c>await</c> 都可能把续体甩到线程池 —— 那就成了 134。
        /// </summary>
        private void RunLoop(CancellationToken token)
        {
            var clock = Stopwatch.StartNew();

            // 目标时刻累加，避免每轮误差累积导致频率漂移。
            TimeSpan target = Interval;

            while (!token.IsCancellationRequested)
            {
                // 邮箱优先：resize / vsync / 关闭 这类命令都要在下一帧之前落地。
                ProcessMessages();

                try
                {
                    // 阻塞等待 tick 完成，不 await（见方法说明）。
                    tick?.Invoke(token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Error($"[{Name}] render tick threw: {ex}");
                }

                // 精确节拍（粗睡 + 自旋）：Task.Delay / Sleep 的系统粒度
                // 会让实际帧间隔在 1ms / 2ms 之间跳。
                if (!HibernateUntil(clock, target, token))
                    break;

                target += Interval;
                if (target < clock.Elapsed)
                    target = clock.Elapsed + Interval;
            }
        }

        protected override void OnDispose()
        {
            // 不 Dispose ready：Start 的 Wait 可能还挂在上面（例如启动失败后
            // 立刻走拆除路径），Dispose 会让它抛 ObjectDisposedException。
            // ManualResetEventSlim 不带内核句柄时只占托管内存，
            // 进程/对象回收时自然释放，这里留着没有代价。
        }
    }
}
