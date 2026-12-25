using System.Collections.Concurrent;
using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    public class Application : IDisposable, IName
    {
        protected readonly ConcurrentDictionary<Type, AppModule> appModules = [];

        /// <summary>
        /// 按<b>挂载顺序</b>记录模块。
        /// <para>
        /// <b>不能靠 <see cref="ConcurrentDictionary{TKey,TValue}"/> 的顺序做释放</b>：
        /// 它的枚举顺序没有任何保证，反序释放就可能出现
        /// 「先销毁窗口、后释放 GPU 设备」—— 设备仍 claim 着已销毁的窗口，
        /// SDL 会直接 abort（退出码 134）。
        /// </para>
        /// <para>
        /// 存取都在应用线程上（<see cref="AddModuleCore"/> / <see cref="RemoveModuleCore"/>），
        /// 因此普通 <see cref="List{T}"/> 足够，不需要额外加锁。
        /// </para>
        /// </summary>
        protected readonly List<AppModule> moduleOrder = [];
        public string Name { get; set; } = "";
        public AppModule[] AppModules
        {
            get => [.. appModules.Values];
            init => AddModules(value);
        }

        public Application()
            : this(autoRun: true) { }

        /// <summary>
        /// 创建应用。
        /// </summary>
        /// <param name="autoRun">
        /// 是否自建后台循环（<see cref="RunLoop"/>）。
        /// <para>
        /// <b>用 SDL3 GPU 后端时必须传 false</b>：SDL3 的 GPU API 要求所有调用
        /// 发生在创建设备的那个线程上（通常是主线程），而后台循环一进
        /// <c>await Task.Delay</c> 就漂到线程池，渲染会静默失败或卡死 ——
        /// 表现为「窗口不出现、也没有任何报错」。
        /// </para>
        /// <para>
        /// 传 false 后用 <see cref="AttachToEntry"/> 把节拍挂到主线程上。
        /// </para>
        /// </param>
        public Application(bool autoRun)
        {
            if (autoRun)
                StartBackgroundLoop();
        }

        // ==================================================================
        // 应用线程（single-threaded affinity）
        //
        // **整体约束**：SDL3 的 GPU API 与视频子系统要求「所有调用发生在
        // 同一条线程上」。违反时不会抛托管异常，而是直接写坏 glibc 堆 ——
        // `corrupted size vs. prev_size` / `double free or corruption`
        // / SIGABRT（退出码 134），或者交换链里出现未初始化的颜色块。
        //
        // 所以不只是渲染，**模块的 Init / Dispose、窗口创建、资源上传**
        // 也必须全都在这一条线程上。为此 Application 引入「应用线程」：
        //   - autoRun 时它是循环所在的专用线程；
        //   - AttachToEntry 时它是第一次执行 OnProcess 的那条线程。
        // 其余线程上的 AddModule / RemoveModule 会被投递过来并同步等待。
        // ==================================================================

        private readonly ConcurrentQueue<Action> appThreadQueue = new();
        private readonly ManualResetEventSlim loopStarted = new(false);
        private volatile int appThreadId;
        private volatile bool stopping;

        /// <summary>循环已执行的轮次。超时诊断时打出来，用来区分「没在跑」和「卡住了」。</summary>
        private long loopTicks;

        /// <summary>
        /// 应用线程当前正在执行的投递任务标签（心跳日志用）。
        /// <para>
        /// <b>加 <c>volatile</c></b>：等待方在循环里反复读它来做诊断，
        /// 没有内存屏障时 JIT 可能把读提升到循环外，导致日志一直显示旧值
        ///（表现为「明明在执行某个任务，却报当前工作为空」）。
        /// </para>
        /// </summary>
        private volatile string currentWork;

        /// <summary>当前是否运行在应用线程上（GPU 调用唯一的合法线程）。</summary>
        public bool OnAppThread => Environment.CurrentManagedThreadId == appThreadId;

        /// <summary>
        /// <see cref="Invoke"/> 的心跳日志间隔。
        /// <para>
        /// 每这么久往日志写一条「还在等」，用来区分「卡死」与「只是慢」。
        /// 装配期加载 CJK 字体、初始化音频后端都可能要好几秒，
        /// 静默等待会让人以为是死锁。
        /// </para>
        /// </summary>
        public TimeSpan InvokeHeartbeat { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>
        /// <see cref="Invoke"/> 的硬超时。<b>默认 0 = 不超时，只是持续打心跳</b>。
        /// <para>
        /// <b>不要轻易设成正数</b>：装配期的正常耗时（字体解析、音频设备初始化、
        /// 着色器编译）在慢机器上轻易超过 10 秒，硬超时会把它当成故障掐断，
        /// 反而制造出「启动就崩」。它只适合放在已知有界的调用上。
        /// </para>
        /// </summary>
        public TimeSpan InvokeTimeout { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// 在应用线程上同步执行 <paramref name="action"/>。
        /// <para>
        /// 已经在应用线程上时直接执行（避免自己投递给自己造成死锁）。
        /// 否则投递到队列并阻塞等待 —— 调用方拿到的是「已执行完」的语义，
        /// 这样 <see cref="AddModule"/> 这类同步 API 不需要改成 async。
        /// </para>
        /// <para>
        /// <b>block 期间不要让应用线程依赖本线程</b>，否则互等。
        /// 当前用法只有「装配」与「拆除」，都不涉及反向依赖。
        /// </para>
        /// </summary>
        /// <param name="action">要执行的工作。</param>
        /// <param name="name">给心跳日志用的标签（例如「加载字体」）。</param>
        public void Invoke(Action action, string name = null)
        {
            if (action == null)
                return;

            if (appThreadId == 0 || OnAppThread || stopping)
            {
                // appThreadId 为 0：循环还没跑起来（或根本没有循环）。
                // 此时没有更好的选择，就地执行。
                action();
                return;
            }

            var tcs = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            appThreadQueue.Enqueue(() =>
            {
                // 让心跳日志能显示「应用线程正在做什么」。
                currentWork = name;
                var workClock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    action();

                    // <b>耗时日志是排查「一切都慢」的主要工具</b>：
                    // 只有拿到每一步的真实毫秒数，才能区分「某一步异常」和
                    // 「整个线程被拖慢」。正常情况下这些应该都在毫秒级。
                    Log.Debug(
                        $"[Application] finished \"{name ?? "<unnamed>"}\" in "
                            + $"{workClock.Elapsed.TotalMilliseconds:0.#}ms "
                            + $"(thread {Environment.CurrentManagedThreadId})"
                    );

                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
                finally
                {
                    currentWork = null;
                }
            });

            WaitForWork(tcs, name);
        }

        /// <summary>
        /// 等待投递的任务完成：周期性打心跳，可选硬超时。
        /// </summary>
        private void WaitForWork(TaskCompletionSource tcs, string name)
        {
            var heartbeat = InvokeHeartbeat;

            // 用 TimeSpan? 而不是 DateTime：TimeSpan.MaxValue 表达「不超时」更直接，
            // 也不会和 Stopwatch.Elapsed（同样是 TimeSpan）混型。
            TimeSpan? limit = InvokeTimeout > TimeSpan.Zero ? InvokeTimeout : null;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var lastBeat = TimeSpan.Zero;

            while (true)
            {
                // 单次等待不超过心跳间隔，也绝不越过硬超时。
                var slice = heartbeat > TimeSpan.Zero
                    ? heartbeat - (clock.Elapsed - lastBeat)
                    : TimeSpan.FromSeconds(1);
                if (slice <= TimeSpan.Zero)
                    slice = TimeSpan.FromMilliseconds(100);

                if (tcs.Task.Wait(slice))
                    break;

                if (limit is { } max && clock.Elapsed >= max)
                {
                    Log.Error(
                        $"[Application] app thread did not finish \"{name ?? "<unnamed>"}\" "
                            + $"within {max.TotalSeconds:0.#}s (thread {appThreadId}, "
                            + $"loop {loopTicks}, queued {appThreadQueue.Count})."
                    );
                    throw new TimeoutException(
                        $"App thread did not finish \"{name}\" within {max.TotalSeconds:0.#}s."
                    );
                }

                if (heartbeat > TimeSpan.Zero && clock.Elapsed - lastBeat >= heartbeat)
                {
                    lastBeat = clock.Elapsed;
                    Log.Debug(
                        $"[Application] still waiting for app thread \"{name ?? "<unnamed>"}\""
                            + $" ({clock.Elapsed.TotalSeconds:0.#}s elapsed, "
                            + $"app thread is doing: {currentWork ?? "<idle/unknown>"}, "
                            + $"loop {loopTicks}, queued {appThreadQueue.Count})"
                    );
                }
            }

            // 传播任务内的异常。
            tcs.Task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// 在应用线程上同步执行并取回结果。
        /// <para>
        /// <b>内部使用 <c>GetAwaiter().GetResult()</c> 同步等待</b>，
        /// 所以 <paramref name="func"/> 里<b>不要有真正的异步等待</b>：
        /// 一旦续体漂到线程池，后续的 GPU 调用就不在应用线程上了 ——
        /// 那正是这套机制要防的事。资源加载之所以可以用，是因为
        /// <c>RResourceSet.Load/Release</c> 已实现为完全同步（零 await）。
        /// </para>
        /// </summary>
        public T Invoke<T>(Func<Task<T>> func)
        {
            T result = default;
            Invoke(() => result = func().GetAwaiter().GetResult());
            return result;
        }

        /// <summary>无返回值的 async 版本，同上。</summary>
        public void Invoke(Func<Task> func)
        {
            Invoke(() => func().GetAwaiter().GetResult());
        }

        /// <summary>
        /// 执行队列里所有待办。由应用线程每轮开头调用。
        /// </summary>
        private void DrainAppQueue()
        {
            while (appThreadQueue.TryDequeue(out var work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Log.Error($"[Application] app thread task threw: {ex}");
                }
            }
        }

        /// <summary>
        /// 启动自建循环。<b>必须跑在一条固定的专用线程上</b>。
        /// <para>
        /// <b>为什么不能用 <c>async Task</c> + <c>await Task.Delay</c></b>：
        /// 那样第一次 await 之后续体就跑到线程池上，而且每一轮可能换一条线程。
        /// SDL3 要求单线程，线程漂移的表现是堆被写坏（见上方的总说明）。
        /// </para>
        /// <para>
        /// 用 <c>TaskCreationOptions.LongRunning</c> 而不是 <c>new Thread</c>：
        /// 前者明确表达「长时间占用、不属于线程池的小任务」，运行时会给它
        /// 一条专用线程；同时仍然返回 <see cref="Task"/>，
        /// <see cref="Dispose"/> 里的等待语义不用改。
        /// </para>
        /// </summary>
        private void StartBackgroundLoop()
        {
            RunningTask = Task.Factory.StartNew(
                RunLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );

            // 等线程把自己的 id 写好再返回：否则调用方紧接着 AddModule
            // 会因为 appThreadId == 0 而在**自己这条线程**上建 GPU 设备，
            // 立刻触发本类要防的那个问题。
            if (!loopStarted.Wait(TimeSpan.FromSeconds(5)))
                Log.Error("[Application] loop thread was not ready within 5s.");
        }

        /// <summary>
        /// 循环体（同步，绝不 await）。见 <see cref="StartBackgroundLoop"/>。
        /// </summary>
        protected virtual void RunLoop()
        {
            appThreadId = Environment.CurrentManagedThreadId;

            // 给应用循环线程登记日志名（见 Log.ResolveSource）。
            //
            // 不能用 Thread.Name：这条线程是 Task.Factory.StartNew(LongRunning)
            // 起的，运行时已经把它叫成 ".NET Long Running Task"，而
            // Thread.Name 只允许赋值一次 —— 改不动，只能走登记表。
            // 顺带一提：不登记也不会错，只是日志前缀会退回方法名（[Invoke/…]）。
            Log.BindCurrentThread("App");

            loopStarted.Set();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan target = TimeSpan.Zero;

            while (true)
            {
                loopTicks++;

                // 清掉上一轮的「worker 跑完一轮」信号：本轮的 OnProcess 或
                // 等待期间若有 worker 完成，它会重新 Set，把下面的等待提前唤醒。
                // 必须在 OnProcess 之前清：否则「先 Set 后 Reset」会把唤醒丢掉。
                roundFinishedWake.Reset();

                // 待办优先：装配 / 拆除都是「先做完再继续跑」。
                DrainAppQueue();

                if (stopping)
                    break;

                TimeSpan st = DefaultInterval;
                try
                {
                    st = OnProcess();
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }

                // allowSleep 是「距离下一次有事可做还有多久」。
                //
                // <b>这里曾经写成 `if (st >= 0) st = 10ms`，等于无条件睡 10ms</b>：
                // 帧率被硬顶在 ~100fps，而所有线程间隔配置都形同虚设。
                //
                // 下限只由 <see cref="MinSleep"/> 决定（默认 0 = 不设下限）。
                // 负值必须夹到 0：due 已经过去了，立刻跑就对了，
                // 传负时长给等待函数会让它直接返回，语义上等价，但夹一下更清楚。
                if (st < MinSleep)
                    st = MinSleep;

                if (st < TimeSpan.Zero)
                    st = TimeSpan.Zero;

                if (cancellationToken.IsCancellationRequested)
                    break;

                // 按全局档位等待：即时/标准会在临近目标时自旋，
                // 避免 Thread.Sleep 的定时器粒度把节拍拖成 1/2ms 交替。
                //
                // 若上一轮目标是「提前唤醒」结束的（现在还没到旧 target），
                // 不能继续沿用旧相位：旧 target 还在未来，再累加 st 会把下一拍
                // 继续往后推。这种情况下从「现在 + st」重新起相位。
                bool wokeEarly = clock.Elapsed < target;
                if (wokeEarly)
                {
                    target = clock.Elapsed + st;
                }
                else
                {
                    target += st;
                    if (target < clock.Elapsed)
                        target = clock.Elapsed + st;
                }

                if (
                    !ThreadWaiter.Until(
                        clock,
                        target,
                        ThreadWaiter.SpinThresholdOf(threadWaitMode),
                        cancellationToken.Token,
                        roundFinishedWake
                    )
                )
                    break;
            }
        }

        private Action<CancellationToken> entryTick;

        /// <summary>
        /// 把 <see cref="OnProcess"/> 挂到 <see cref="Entry"/> 的主线程节拍上
        /// （每轮都跑，频率 <c>-1</c> 表示不额外限速）。
        /// <para>
        /// 这是「不自建后台循环」时的正确驱动方式：<see cref="Entry.MainLoop"/>
        /// 是同步阻塞在调用方线程上的，所以 <see cref="OnProcess"/> 与它触发的
        /// 所有 <see cref="AppThread.Do"/> 都落在主线程。
        /// </para>
        /// </summary>
        public void AttachToEntry()
        {
            if (entryTick != null)
                return;

            entryTick = _ =>
            {
                // AttachToEntry 模式下没有专用循环线程，
                // 第一次执行 OnProcess 的线程就被认定为应用线程。
                if (appThreadId == 0)
                    appThreadId = Environment.CurrentManagedThreadId;

                DrainAppQueue();

                if (stopping)
                    Entry.RemoveFunc(entryTick);
                else
                    OnProcess();
            };
            Entry.AddFunc(entryTick, -1);

            Log.Debug("[Application] attached to Entry main-thread tick.");
        }

        /// <summary>撤销 <see cref="AttachToEntry"/> 的注册。</summary>
        public void DetachFromEntry()
        {
            if (entryTick == null)
                return;

            Entry.RemoveFunc(entryTick);
            entryTick = null;
        }

        /// <summary>
        /// 按模块自己声明的组注册（<see cref="AppModule.Group"/>，为 null 时用自身类型）。
        /// <para>
        /// <b>模块的 <see cref="AppModule.Init"/> 总在应用线程上执行</b>：
        /// 里面会创建窗口 / GPU 设备 / 纹理，这些必须与后续渲染同线程
        ///（见类顶部的应用线程说明）。调用方不必自己切线程。
        /// </para>
        /// </summary>
        public void AddModule(AppModule module)
        {
            Invoke(() => AddModuleCore(module.Group ?? module.GetType(), module));
        }

        /// <summary>
        /// 以 <typeparamref name="T"/> 为键注册，<b>忽略模块自己的 <see cref="AppModule.Group"/></b>。
        /// <para>
        /// 只在「同一个实现要占两个位置」这类特殊场景用。普通挂载请用
        /// <see cref="AddModule(AppModule)"/>，让模块自己声明组。
        /// </para>
        /// </summary>
        public void AddModuleAsType<T>(T module)
            where T : AppModule
        {
            Invoke(() => AddModuleCore(typeof(T), module));
        }

        /// <summary>
        /// 注册入口。键冲突直接抛 —— 组是「身份」，同组两个实现说明装配写错了，
        /// 静默让后来者消失只会让问题延后暴露。
        /// <para>
        /// <b>必须在应用线程上调用</b>（由 <see cref="AddModule"/> 保证）。
        /// </para>
        /// </summary>
        protected virtual void AddModuleCore(Type key, AppModule module)
        {
            if (module.TargetApplication == this && appModules.TryGetValue(key, out var self))
            {
                if (ReferenceEquals(self, module))
                    return;
            }

            lock (module._addLock)
            {
                module.TargetApplication ??= this;
            }

            if (module.TargetApplication != this)
                throw new InvalidOperationException(
                    $"{module.GetType().Name} already binded an application."
                );

            if (appModules.TryGetValue(key, out var exist))
                throw new InvalidOperationException(
                    $"Module group {key.Name} already holds {exist.GetType().Name}; "
                        + $"cannot mount {module.GetType().Name}."
                );

            try
            {
                module.MInit();
            }
            catch
            {
                module.TargetApplication = null;
                throw;
            }

            if (!appModules.TryAdd(key, module))
            {
                // 并发下被别人抢先；模块已经 Init 过了，只能标记失败交给调用方处理。
                module.TargetApplication = null;
                throw new InvalidOperationException($"Module group {key.Name} registration race.");
            }

            // 显式记录挂载顺序，释放时严格按它的逆序执行。
            moduleOrder.Add(module);
        }

        public void AddModules(AppModule[] modules)
        {
            foreach (var m in modules)
            {
                AddModule(m);
            }
        }

        public bool TryGetModule(Type moduleType, out AppModule module)
        {
            if (appModules.TryGetValue(moduleType, out module))
                return true;

            // 回退：模块注册在自己的组下（典型：SDL3GPUModule 注册为 GPUModule），
            // 但调用方要的是具体类型。方向反过来时要扫一遍。
            foreach (var m in appModules.Values)
            {
                if (m.GetType() != moduleType)
                    continue;

                module = m;
                return true;
            }

            module = null;
            return false;
        }

        /// <summary>
        /// 按组取模块。先用组键命中，miss 时回退为「扫具体类型」。
        /// </summary>
        public bool TryGetModule<T>(out T module)
            where T : AppModule
        {
            if (TryGetModule(typeof(T), out var m) && m is T t)
            {
                module = t;
                return true;
            }

            module = null;
            return false;
        }

        public void RemoveModule(Type moduleType)
        {
            // 释放同样要在应用线程上：会销毁交换链 / 设备 / 窗口。
            Invoke(() => RemoveModuleCore(moduleType));
        }

        private void RemoveModuleCore(Type moduleType)
        {
            // 先摘键再释放：OnDispose 里若再去查本应用，不会查到一个「已释放但还在表里」的模块。
            if (!appModules.TryGetValue(moduleType, out var m))
            {
                // 允许用具体类型移除注册在组下的模块。
                foreach (var pair in appModules)
                {
                    if (pair.Value.GetType() != moduleType)
                        continue;

                    if (appModules.TryRemove(pair.Key, out m))
                        break;
                }

                if (m == null)
                    return;
            }
            else if (!appModules.TryRemove(moduleType, out _))
            {
                return;
            }

            // 同步维护顺序表，否则后续按顺序释放会指向已释放的模块。
            moduleOrder.Remove(m);

            m.Dispose();
        }

        public void Dispose()
        {
            // ① 先摘掉 Entry 节拍，别让 OnProcess 在拆除过程中又被拉起来。
            DetachFromEntry();

            // ② 拆模块。**模块自己负责先停自己的线程，再释放自己的资源。**
            //
            // 顺序不能由这里统一处理：
            //   - 线程归模块所有（模块自己 RegisterThreads / UnRegisterThread），
            //     GPUModule 甚至必须让渲染线程活着才能在上面释放设备；
            //   - 如果这里先把所有线程停掉，GPUModule 就没有线程可用，
            //     设备只能在不属于它的线程上销毁 —— 又是 134。
            //
            // 所以正确顺序是：逆序拆模块（各自「停线程 → 放资源」），
            // 最后再兜底清掉残留线程。
            try
            {
                Invoke(() =>
                {
                    // ① 先让所有模块停手（停 tick / 停定时器），但都不释放资源。
                    //
                    // 少了这一步，先被释放的模块会把 GPU 资源销毁，
                    // 而渲染 tick 仍在读它们 —— 表现为「关闭时缺纹理」，
                    // 紧接着就是 139。
                    foreach (var m in moduleOrder.ToArray())
                    {
                        try
                        {
                            m.OnShutdown();
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[Application] {m.GetType().Name}.OnShutdown threw: {ex}");
                        }
                    }

                    // ② 严格按**挂载顺序的逆序**释放：
                    //   Resource → Renderer → UI → GPU → Window。
                    // 用 moduleOrder 而不是 appModules.Keys：后者是
                    // ConcurrentDictionary，枚举顺序无保证。用错就可能
                    // 先销毁窗口、再释放 GPU 设备 → SDL abort（134）。
                    for (int n = moduleOrder.Count - 1; n >= 0; n--)
                        RemoveModuleCore(moduleOrder[n].GetType());

                    // ① 停掉所有线程（含模块没自己注销的）。
                    AppThread[] registered;
                    lock (threadsLock)
                        registered = threadSnapshot;

                    foreach (var t in registered)
                        UnRegisterThread(t);
                });
            }
            catch (Exception ex)
            {
                Log.Error($"[Application] teardown phase threw: {ex}");
            }

            // ③ 让循环退出，并**带超时**等待。
            //
            // 无上限地等就是「关窗后卡死」：循环线程若正卡在 SDL 的阻塞调用里
            //（等交换链图像、等 GPU 空闲），它不响应取消，进程永远退不出去。
            stopping = true;
            cancellationToken.Cancel();

            // 在应用线程上调用 Dispose（例如某个模块回调里退出）时不能等自己 ——
            // 那是必然超时的自等待。
            if (!OnAppThread)
            {
                try
                {
                    if (RunningTask != null && !RunningTask.Wait(TimeSpan.FromSeconds(3)))
                        Log.Warning(
                            "[Application] main loop did not exit within 3s; giving up waiting."
                        );
                }
                catch (AggregateException ex)
                {
                    Log.Error($"[Application] main loop exited with error: {ex.InnerException ?? ex}");
                }
            }
        }

        /// <summary>保护 <see cref="threads"/> 与 <see cref="threadSnapshot"/>。</summary>
        protected readonly Lock threadsLock = new();

        /// <summary>
        /// 「某条线程跑完一轮」的唤醒信号：worker 侧 Set，应用循环等待时用。
        /// <para>
        /// 在飞的慢轮一结束就立刻唤醒应用循环补发下一拍，
        /// 既不用让循环在过去的 due 上空转，也不用睡到下一个到期时刻。
        /// </para>
        /// </summary>
        private readonly ManualResetEventSlim roundFinishedWake = new(false);

        private void OnThreadRoundFinished() => roundFinishedWake.Set();

        /// <summary>
        /// 已注册的线程（<see cref="threadsLock"/> 保护）。
        /// <para>
        /// 之前是按 <c>Interval</c> 分桶的 <c>ConcurrentDictionary</c>：每次
        /// <see cref="OnProcess"/> 都要读 <c>.Values</c>（每次复制一份）并逐桶
        /// <c>[.. bag.threads]</c> 快照 —— 在 1kHz 的调度频率下这是纯粹的浪费，
        /// 也是「周期被抬到 5~8ms」的主因之一。
        /// </para>
        /// </summary>
        private readonly List<AppThread> threads = [];

        /// <summary>
        /// 派发用的只读快照（按优先级降序）。只在注册 / 注销时重建，
        /// 于是 <see cref="OnProcess"/> 每轮可以<b>零分配、无锁</b>地遍历。
        /// </summary>
        private AppThread[] threadSnapshot = [];

        /// <summary>重建快照。调用方必须已持有 <see cref="threadsLock"/>。</summary>
        private void RebuildThreadSnapshot()
        {
            // 一次分配，附带排序：优先级决定「同一轮里谁先跑」。
            // 用 Array.Sort 而不是 LINQ OrderBy：前者原地排序，不产生迭代器与中间数组。
            var arr = threads.ToArray();
            Array.Sort(arr, (a, b) => b.Priority.CompareTo(a.Priority));
            threadSnapshot = arr;
        }

        public DynamicValue<double> ProcessingFrequencyMultiplier
        {
            get;
            set
            {
                value?.OnChange -= OnMultiplierChanged;
                field = value;
                field?.OnChange += OnMultiplierChanged;
                if (field != null)
                    stopwatch.Speed = field;
            }
        } = 1;
        protected readonly Stopwatch stopwatch = new();

        /// <summary>应用时钟的当前时刻（供线程计时用）。</summary>
        internal TimeSpan Now => stopwatch.Elapsed;

        private void OnMultiplierChanged(double newValue)
        {
            stopwatch.Speed = newValue;
        }

        public void RegisterThreads(AppThread[] newThreads)
        {
            bool changed = false;

            foreach (var t in newThreads)
            {
                if (t.TargetApplication == this)
                    continue;
                lock (t._addLock)
                {
                    t.TargetApplication ??= this;
                }
                if (t.TargetApplication != this)
                    throw new InvalidOperationException(
                        $"{nameof(t)} already binded an application"
                    );

                // 新线程继承应用的全局档位。放在这里而不是让线程读全局，
                // 是为了允许之后单独覆盖某个线程。
                t.WaitMode = threadWaitMode;

                // 记录当前间隔，作为「间隔变过没有」的基线（见 OnProcess）。
                t._IntervalInBag = t.Interval;

                // <b>注册时不建任何线程</b>：线程在「第一次被派发」时才懒创建
                // （见 AppThread.EnsureWorker），免得一个从没跑过的线程白占一条栈。
                //
                // 唯一在注册期就要线程的是「初始化阶段就得在这条线程上干活」的模块 ——
                // 那种模块自己调 StartWorker（例如 GPU 模块要在渲染线程上建设备）。
                t.OnStart();

                t.RoundFinished -= OnThreadRoundFinished;
                t.RoundFinished += OnThreadRoundFinished;

                lock (threadsLock)
                {
                    threads.Add(t);
                    changed = true;
                }
            }

            // 快照只在集合变化时重建（注册/注销都是低频操作）。
            if (changed)
                lock (threadsLock)
                    RebuildThreadSnapshot();
        }

        public void UnRegisterThread(AppThread thread)
        {
            lock (threadsLock)
            {
                if (!threads.Contains(thread))
                    return;
            }

            try
            {
                thread.Dispose();
            }
            catch (Exception ex)
            {
                // <see cref="AppThread.Dispose"/> 在 Doing 3 秒内没结束时会抛
                // OperationCanceledException，并且会把 _disposed 复位。
                // 那种情况下这个线程仍然「活着」，但这里的调用大多来自应用
                // 退出路径 —— 抛出去只会让后面的模块得不到释放，
                // 所以记一笔、留在表里（进程马上就结束了）。
                Log.Error(
                    $"[Application] thread {thread.Name} could not stop cleanly "
                        + $"(still registered): {ex.Message}"
                );
                return;
            }

            lock (threadsLock)
            {
                threads.Remove(thread);
                RebuildThreadSnapshot();
            }

            thread.RoundFinished -= OnThreadRoundFinished;
        }

        /// <summary>
        /// 线程模型开关，<b>可热切换</b>（<see cref="OnProcess"/> 每轮实时读取）。
        /// <para>
        /// <c>true</c>（默认）：<b>每条注册的线程都跑在自己的 OS 线程上</b>，
        /// 各自的循环按 <see cref="AppThread.Interval"/> 调用
        /// <see cref="AppThread.Do"/>。
        /// </para>
        /// <para>
        /// <c>false</c>（单线程模式）：<b>所有能串的活全部串到应用循环上</b>。
        /// 「有自己线程」的线程也不例外 —— 但它们的 <see cref="AppThread.Do"/>
        /// 仍在自己那条线程上跑（线程亲和不能被破坏），只是「何时跑」改由
        /// 应用循环决定：请求 → 跑一轮 → 回报，而且应用循环会<b>等它跑完</b>。
        /// 于是串行顺序成立，且同一时刻只有一方在跑 <c>Do</c>。
        /// </para>
        /// <para>
        /// 唯一不受本开关影响的是 <see cref="AppThread.RequiresAppThread"/>
        /// 为真的线程 —— 它们本来就只能在应用线程上（Wayland / Windows 的事件泵）。
        /// </para>
        /// <para>
        /// 注意「有没有自己的线程」是<b>懒创建</b>的：第一次派发时才建
        /// （<see cref="AppThread.EnsureWorker"/>），之后一直复用。
        /// 运行期切换 <see cref="MultiThread"/> 只改「这一轮投给谁」。
        /// </para>
        /// </summary>
        public bool MultiThread
        {
            get => multiThread;
            set
            {
                if (multiThread == value)
                    return;

                multiThread = value;

                Log.Info(
                    $"[Application] Thread mode -> {(value ? "multi (dedicated threads)" : "single (serialized on app loop)")}"
                );
            }
        }

        private volatile bool multiThread = true;

        /// <summary>
        /// 全局等待策略。<b>新注册的线程会继承它</b>，改值也会传播到已有线程。
        /// <para>
        /// 语义见 <see cref="ThreadWaitMode"/>：
        /// 即时（7ms 起自旋）、标准（2ms 起自旋，默认）、节能（从不自旋）。
        /// </para>
        /// <para>
        /// 目的很直接：同一套调度代码在「交互应用」和「后台服务」里的
        /// 最优选择是相反的 —— 前者要精度，后者要省电。用一个开关表达，
        /// 而不是让每个模块各自调阈值。
        /// </para>
        /// </summary>
        public ThreadWaitMode ThreadWaitMode
        {
            get => threadWaitMode;
            set
            {
                if (threadWaitMode == value)
                    return;

                threadWaitMode = value;

                // 传播到已注册的线程。逐个改而不是让它们读全局，
                // 是为了保留「单个线程覆盖」的能力（见 AppThread.CustomSpinThreshold）。
                AppThread[] registered;
                lock (threadsLock)
                    registered = threadSnapshot;

                foreach (var t in registered)
                    t.WaitMode = value;
            }
        }

        private ThreadWaitMode threadWaitMode = ThreadWaitMode.Standard;

        /// <summary>
        /// 落后之后（压力解除时）是否追补丢下的帧。
        /// <para>
        /// <see cref="LagCatchUpMode.OneFrame"/>（默认）：最多补一帧；
        /// <see cref="LagCatchUpMode.None"/>：只按正常速度继续，不补。
        /// 无论哪种，都<b>不会</b>把落后期间丢下的整段帧全部追回。
        /// </para>
        /// <para>
        /// 只影响「因上一轮在飞而错过」之后的那一次补偿；单线程模式本来就是同步派发，
        /// 不涉及追补，本属性对它无效。
        /// </para>
        /// </summary>
        public LagCatchUpMode LagCatchUp { get; set; } = LagCatchUpMode.OneFrame;

        public TimeSpan DefaultInterval { get; set; } = TimeSpan.FromMilliseconds(10);

        /// <summary>
        /// 每轮循环的最小休眠。<b>默认 0</b>：该干就干，不在调度层人为设下限。
        /// <para>
        /// 这一轮睡多久，完全由「最近一个线程什么时候开工」决定
        /// （<see cref="OnProcess"/> 取各线程 due 的最小值），
        /// 并以上限 <see cref="DefaultInterval"/> 兜底 —— 否则低频线程
        /// 会把投递到应用线程的任务（Invoke / AddModule）一起拖住。
        /// </para>
        /// <para>
        /// <b>设成 0 不等于空转</b>：没有线程 due 时 <see cref="OnProcess"/>
        /// 返回的仍是 DefaultInterval；只有「0.2ms 后的活」这种情形才会
        /// 立刻再跑一轮，而那一轮本身就是要跑的。
        /// </para>
        /// <para>
        /// 需要省电时把它调大（例如 1ms）即可 —— 那是显式的策略选择，
        /// 不该由框架替使用者默认。
        /// </para>
        /// </summary>
        public TimeSpan MinSleep { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// 本轮 due 的线程（<b>复用缓冲</b>，每轮只改前 <c>dueCount</c> 项）。
        /// <para>
        /// 用 <see cref="List{T}"/> 而不是 <c>ConcurrentQueue</c>：这里只有
        /// 应用循环线程自己读写，队列的线程安全开销纯属浪费。
        /// </para>
        /// </summary>
        private readonly List<AppThread> pendingThreads = [];

        private readonly List<AppThread> needUpdateTimeSpanGroup = [];
        protected readonly CancellationTokenSource cancellationToken = new();

        /// <summary>
        /// 每轮 <see cref="OnProcess"/> 开始时、派发任何线程之前调用的钩子。
        /// <para>
        /// <b>用途是泵事件</b>。这不是可选的优化：SDL3 GPU 的
        /// <c>SDL_WaitAndAcquireGPUSwapchainTexture</c> 会阻塞等合成器给下一张图，
        /// 而 Wayland 下合成器要收到 configure 才会让窗口上屏 —— 那些事件只能靠
        /// <c>PumpEvents</c> 取。如果先跑渲染节拍再泵事件，就会死锁：
        /// 窗口不显示、也永远拿不到图。
        /// </para>
        /// <para>
        /// 必须在这里而不是 <see cref="Entry.DoOnMainThread"/>：后者入的是 OnceFuncs 队列，
        /// 它在 Funcs（本类挂的节拍）之后才执行，顺序上救不了场。
        /// </para>
        /// </summary>
        public Action BeforeProcess { get; set; }

        private int processTicks;

        /// <summary>上一次「OnProcess 慢」告警的时刻（限流用）。</summary>
        /// <remarks>不能用 <see cref="TimeSpan.MinValue"/>：`time - MinValue` 会溢出。</remarks>
        private TimeSpan lastSlowProcessLog = TimeSpan.FromSeconds(-10);

        /// <summary>限流窗口内累计的慢轮耗时（诊断用）。</summary>
        private double lastSlowProcessMs;

        public TimeSpan OnProcess()
        {
            if (cancellationToken.IsCancellationRequested)
                return DefaultInterval;

            // 只保留「第一轮跑起来了」这一条。曾经每 5000 轮打一条心跳，
            // 在不限速（Interval = 0）下循环能跑到十万次/秒 —— 于是变成
            // 每 20ms 刷一条日志，把真正的信息全冲掉了。
            // 需要「还活着」的诊断请看慢轮告警（按时间限流），它更有意义。
            if (processTicks++ == 0)
                Log.Debug("[Application] OnProcess first run (main-thread tick is live).");

            try
            {
                BeforeProcess?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"[Application] BeforeProcess: {ex}");
            }

            if (stopwatch.IsPaused)
                stopwatch.Start();
            TimeSpan time = stopwatch.Elapsed;

            // 自计时：OnProcess 是唯一的定拍者，它慢了所有线程一起慢。
            // 正常情况下几微秒；一旦超过 1ms，说明本轮被谁占住了 ——
            // 不打日志就只能靠猜（这正是「周期卡在 9~10ms」最难查的地方）。
            var processClock = System.Diagnostics.Stopwatch.GetTimestamp();

            // <b>复用同一份缓冲</b>：OnProcess 每秒要跑上千次，
            // 每轮 new 一个列表/队列等于给 GC 送工作量。
            // 这里只做「过期判定」，真正的派发看下面的 due 判断。
            var snapshot = threadSnapshot;
            int dueCount = 0;

            // 遍历不加锁、不复制、不排序：快照已经是「按优先级降序」的数组，
            // 只在注册 / 注销时重建。
            foreach (var t in snapshot)
            {
                if (t._disposed)
                    continue;

                if (t.Interval > time - t.LastDidTime)
                    continue;

                if (dueCount == pendingThreads.Count)
                    pendingThreads.Add(t);
                else
                    pendingThreads[dueCount] = t;

                dueCount++;
            }

            needUpdateTimeSpanGroup.Clear();

            // ⚠️ <b>这里算的是「还要睡多久」，必须是相对时长</b>。
            //
            // 曾经写成 `nt = LastDidTime + Interval`（绝对时刻）然后直接把 nt
            // 当作睡眠时长返回。程序跑了几秒后 nt 就等于「几秒 + 33ms」，
            // 于是每轮 Thread.Sleep(3839ms)，而且醒来后时间戳更大、睡得更久 ——
            // 自激式增长。表现是所有投递到应用线程的任务都要等几秒到几分钟，
            // 而任务本身只需几毫秒；日志上看起来像「每轮翻倍」。
            TimeSpan nowElapsed = stopwatch.Elapsed;

            // ⚠️ 不能用 `allowSleep == default` 当「还没算过」的哨兵：
            // Interval = 0（不限速的线程）算出来的 due 就是 0，与哨兵撞车，
            // 结果会被下面那行当成“没人 due”覆盖成 DefaultInterval ——
            // 不限速的线程于是变成每 10ms 才跑一次。用独立标志位。
            TimeSpan allowSleep = default;
            bool haveDue = false;

            // dueCount 是上面填进 pendingThreads 的有效条数（缓冲是复用的，
            // 不能用 pendingThreads.Count —— 它只增不减）。
            for (int pi = 0; pi < dueCount; pi++)
            {
                var i = pendingThreads[pi];

                if (i.Interval != i._IntervalInBag)
                    needUpdateTimeSpanGroup.Add(i);
                // 首次派发前还没有依赖快照（DependCounterNums 为空）。
                // 先以“依赖的当前计数”为基线：依赖跑过一轮、计数变化之后，
                // 本线程才会被放行。不初始化就直接下标会越界，线程永远起不来。
                if (i.DependCounterNums.Length != i.Depends.Length)
                    i.DependCounterNums = [.. i.Depends.Select(c => c.DoneCounter)];

                int idx = 0;
                foreach (var d in i.Depends)
                {
                    if (d.DoneCounter == i.DependCounterNums[idx])
                        goto ct;
                    idx++;
                }
                goto nx;
                ct:
                continue;
                nx:
                ;
                // <b>这一轮投给谁</b>（每轮实时判断，所以 MultiThread 可热切换）：
                //
                //   onOwnThread = 多线程模式 || RequiresOwnThread（且不能是应用线程专属）
                //
                // 投给自己的线程时：多线程模式下发起后不等（各跑各的）；
                // 单线程模式下等它跑完（串行顺序成立，而线程归属不变）。
                bool onOwnThread = !i.RequiresAppThread && (multiThread || i.RequiresOwnThread);


                if (onOwnThread)
                {
                    bool wait = !multiThread;

                    if (i.RunRound(wait, cancellationToken.Token))
                    {
                        // 本轮的完成由那条线程自己回调 Done（见 RunWorker），
                        // 这里只更新调度用的时间戳。
                        i.DoneCounter++;

                        // 线程补偿：把最近一轮超出 Interval 的耗时从下一拍的
                        // 到期时间里扣掉，也就是让下一次派发提前。
                        //
                        // 只在多线程下做：单线程是同步派发，下一拍本来就以
                        // 「本轮结束」为起点，再提前就会把周期压短。
                        // LastRoundExtra 已夹在 [0, Interval]，所以最长只是
                        // 「提前一个周期」（等价于立刻再跑）—— 也就是最多补一帧。
                        //
                        // 「补一帧」还是「完全不补」由 LagCatchUp 决定：
                        // None 时把 extra 强制为 0，以「现在」为起点按正常速度继续。
                        var extra =
                            multiThread
                            && i.CompensateExtraTime
                            && LagCatchUp == LagCatchUpMode.OneFrame
                                ? i.LastRoundExtra
                                : TimeSpan.Zero;

                        // 间隔可能在测量之后被改小：按当前 Interval 再夹一次。
                        if (extra > i.Interval)
                            extra = i.Interval;
                        if (extra < TimeSpan.Zero)
                            extra = TimeSpan.Zero;

                        i.LastDidTime = stopwatch.Elapsed - extra;
                    }
                    else if (!i.IsRoundInFlight)
                    {
                        // 线程起不来（罕见，例如尚未创建/已取消）：重置相位，
                        // 保持原行为，避免在 due 永远为负的情况下空转。
                        i.LastDidTime = stopwatch.Elapsed;
                    }
                    // else：上一轮还在跑（在飞）。
                    //
                    // <b>这里绝对不能把 LastDidTime 重置成「现在」</b>：
                    // 这一拍不是「没活干」，而是「活还没干完」。保留欠账（不动
                    // LastDidTime）会让 due 停在过去，worker 一清零 roundInFlight，
                    // 应用循环当圈就能立刻补发，只等实际帧耗时，不再白等一个完整
                    // Interval。若重置成现在，帧耗时只要落在 (Interval, 2×Interval)
                    // 就会稳定塌到 1/(2·Interval) —— 目标 960 实测 480 正是这么来的。
                    //
                    // <b>在飞期间不参与睡眠计算</b>：这一拍 RunRound 一定会被挡回，
                    // 而 LastDidTime 故意不动、due 已经停在过去 —— 若把它算进
                    // allowSleep，应用循环会以 0 睡眠空转，和 worker 抢 CPU。
                    // 这期间等的是「它跑完」：由 AppThread.RoundFinished 经
                    // roundFinishedWake 唤醒应用循环（见 RunLoop）。

                    continue;
                }

                // 那条线程正跑着自己的一轮（刚切到单线程时可能有一轮在飞）：
                // 跳过这一拍，别让同一个 Do 并发执行。
                // 注意判 IsRoundInFlight 而不是 Doing —— 后者对「有线程」的
                // 线程是整条 worker 的 Task，永远非 null。
                if (i.IsRoundInFlight)
                    continue;

                i.tokenSource.TryReset();

                // 没有自己的线程：只能在应用循环上原地跑。
                // 第一次派发时认领当前线程，于是 OnThread / Invoke 都指向它
                // （否则 Invoke 会入队等一条并不存在的线程来取）。
                i.AdoptCurrentThread();

                // <b>日志名按作用域切换</b>：串行模式下所有逻辑线程共用应用循环
                // 这一条 OS 线程，而日志登记表是按线程 ID 索引的 ——
                // 不切换的话，最后一个登记的名字（通常是最先派发的输入泵）
                // 会把整条线程的日志都盖成「InputThread」。
                var previousName = Log.SwapThreadName(i.Name);

                try
                {
                    // <b>先泵邮箱</b>：这一轮就占了整条应用循环，期间没有别人
                    // 替它取邮箱。漏掉这一句的后果是 `thread.Invoke(...)`
                    // 永久阻塞（Invoke 默认不设超时）。
                    i.ProcessMessages();

                    // 记时：内联 Do 期间应用循环什么都不能做（含事件泵），
                    // 慢一轮就等于输入卡一轮。超过 1s 说明有人把重活放进了 Do。
                    var doClock = System.Diagnostics.Stopwatch.StartNew();

                    var round = i.Do(i.tokenSource.Token);
                    round?.GetAwaiter().GetResult();

                    if (doClock.Elapsed > TimeSpan.FromSeconds(1))
                        Log.Warning(
                            $"[{i.GetType().Name}] Inline Do for '{i.Name}' took "
                                + $"{doClock.ElapsedMilliseconds}ms; the app loop (including event pump) was blocked."
                        );
                }
                catch (Exception ex)
                {
                    Log.Error($"[{i.GetType().Name}]{ex}");
                }

                try
                {
                    i.Done(stopwatch.Elapsed - i.LastDidTime);
                }
                catch (Exception ex)
                {
                    Log.Error($"[{i.GetType().Name}]{ex}");
                }
                finally
                {
                    // 换回应用循环自己的名字（通常是 "App"）。
                    Log.SwapThreadName(previousName);
                }
                i.DoneCounter++;
                i.LastDidTime = stopwatch.Elapsed;

                // <b>派发后必须刷新依赖快照</b>。
                //
                // 上面的判定是「所有依赖的 DoneCounter 都与我记录的不同 → 可以跑」。
                // 如果只在数组长度变化时刷新记录，那么跑过一次之后记录仍是旧值，
                // 依赖的计数器早已变化 → 每轮都判定「可以跑」，
                // 等于 Depends 完全失效。
                if (i.Depends.Length > 0)
                    i.DependCounterNums = [.. i.Depends.Select(c => c.DoneCounter)];

                // 相对时长：离下一次该跑还有多久。
                TimeSpan due = i.LastDidTime + i.Interval - nowElapsed;
                if (!haveDue || allowSleep > due)
                {
                    allowSleep = due;
                    haveDue = true;
                }
            }

            // 间隔变过的线程：只需要记住新值（派发直接读 Interval，不再分桶）。
            foreach (var i in needUpdateTimeSpanGroup)
                i._IntervalInBag = i.Interval;

            // <b>「这一轮没有线程到期」不等于「未来 DefaultInterval 都没事」</b>。
            //
            // 循环的等待目标是一层层累加的（RunLoop 里的 target += st），而实际
            // 醒来时刻总会比 target 早/晚几微秒；上一轮派发也会消耗掉一点时间。
            // 于是经常出现：醒来时每个线程都只差 1~10µs 才到期，dueCount == 0。
            // 此时若退回 DefaultInterval（10ms），这点相位误差就被放大成
            // <b>所有线程一起停摆 10ms</b> —— 表现为周期稳定地掉到 ~100Hz，
            // 两条计时曲线同时出 10~20ms 的尖峰。
            //
            // 正确做法是把「所有线程里最近的一次到期」当作睡眠时长：
            // 差 2µs 就 2µs 后回来（RunLoop 会夹到 0，立刻再跑一轮），
            // DefaultInterval 只作为上限兜底，而不是「无事可做」的默认值。
            TimeSpan nextDue = DefaultInterval;
            foreach (var t in snapshot)
            {
                if (t._disposed)
                    continue;

                // 在飞（自己的线程上一轮还没结束）：LastDidTime 故意不更新，
                // remaining 是「过去的欠账」。不能拿它决定睡眠 —— 会变成 0 睡眠空转。
                // 这期间等的是它跑完（RoundFinished → roundFinishedWake 唤醒）。
                if (t.IsRoundInFlight)
                    continue;

                var remaining = t.LastDidTime + t.Interval - nowElapsed;
                if (remaining < nextDue)
                    nextDue = remaining;
            }

            allowSleep = nextDue;

            // <b>睡眠上限</b>：这一轮睡多久，决定了
            //   - 投递到应用线程的任务（Invoke / AddModule）最晚多久被处理；
            //   - Doing 完成状态最晚多久被发现。
            // 若不加限制，一个 Interval = 5s 的线程会把整轮睡眠拉到 5s，
            // 期间所有 Invoke 都要干等 —— 加载期表现为「几十秒没反应」。
            //
            // <b>下限是 0</b>（见 Application.MinSleep）：有活就立刻跑。
            // 对 Interval = 0 的线程，due 恒为 0，于是这里返回 0 ——
            // 调用方下一轮不等待，直接再跑一遍，正是「不限速」的意思。
            if (allowSleep > DefaultInterval)
                allowSleep = DefaultInterval;

            // 慢轮告警（限流：2s 一次）。它同时解释了「所有线程的周期都变长」。
            double processMs =
                (System.Diagnostics.Stopwatch.GetTimestamp() - processClock)
                * 1000.0
                / System.Diagnostics.Stopwatch.Frequency;

            if (processMs >= 1.0)
            {
                lastSlowProcessMs += processMs;
                if (time - lastSlowProcessLog > TimeSpan.FromSeconds(2))
                {
                    lastSlowProcessLog = time;
                    Log.Warning(
                        $"[Application] OnProcess took {processMs:0.00}ms"
                            + $" (due={dueCount}/{snapshot.Length}, "
                            + $"multi={multiThread}, cumulative {lastSlowProcessMs:0.0}ms)."
                    );
                    lastSlowProcessMs = 0;
                }
            }

            return allowSleep;
        }

        protected Task RunningTask;
    }
}
