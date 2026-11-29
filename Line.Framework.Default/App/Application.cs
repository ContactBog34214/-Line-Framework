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
        /// 装配期加载 CJK 字体、初始化 Bass 都可能要好几秒，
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
            loopStarted.Set();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan target = TimeSpan.Zero;

            while (true)
            {
                loopTicks++;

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
                if (st < MinSleep)
                    st = MinSleep;

                if (cancellationToken.IsCancellationRequested)
                    break;

                // 按全局档位等待：即时/标准会在临近目标时自旋，
                // 避免 Thread.Sleep 的定时器粒度把节拍拖成 1/2ms 交替。
                target += st;
                if (target < clock.Elapsed)
                    target = clock.Elapsed + st;

                if (
                    !ThreadWaiter.Until(
                        clock,
                        target,
                        ThreadWaiter.SpinThresholdOf(threadWaitMode),
                        cancellationToken.Token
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

                    // ③ 兜底：模块没自己注销的线程（异常路径、忘了调的模块）
                    // 在这里统一停掉，避免进程退出时还挂着活线程。
                    foreach (var i in _Threads.Values)
                    foreach (var t in i.threads.ToArray())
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

        protected readonly Lock threadBagLock = new();

        protected readonly ConcurrentDictionary<
            TimeSpan,
            (Lock l, List<AppThread> threads)
        > _Threads = [];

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

        private void OnMultiplierChanged(double newValue)
        {
            stopwatch.Speed = newValue;
        }

        public void RegisterThreads(AppThread[] threads)
        {
            foreach (var t in threads)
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

                var nowInterval = t.Interval;
                (Lock, List<AppThread>) bag = new();
                lock (threadBagLock)
                {
                    if (!_Threads.TryGetValue(nowInterval, out bag))
                        bag = new(new(), []);
                    _Threads.TryAdd(nowInterval, bag);
                }

                t._IntervalInBag = nowInterval;

                // 新线程继承应用的全局档位。放在这里而不是让线程读全局，
                // 是为了允许之后单独覆盖某个线程。
                t.WaitMode = threadWaitMode;

                // 独占型：起一条独立线程，Do 自己跑满整个生命周期。
                //
                // 必须用 LongRunning：它是一条长期占用的线程，
                // 放进线程池会长期霸占一个 pool 槽位（默认上限 = CPU 核数），
                // 几个这样的线程就能把线程池饿死。
                //
                // Doing 存的就是这条线程的 Task：AppThread.Dispose 里的
                // Doing.Wait(3000) 因此能等到它真正退出。
                if (t.IsDedicated)
                {
                    var dedicated = t;

                    // <b>必须 Unwrap</b>：RunDedicated 返回 Task，
                    // 所以 StartNew(Func<Task>) 产生的是 Task&lt;Task&gt;。
                    // 直接把它存进 Doing 的话，外层 Task 在 RunDedicated
                    // <b>第一次 await 让出时</b>就完成了 —— 于是
                    // AppThread.Dispose 里的 Doing.Wait 立刻返回，
                    // UnRegisterThread 认为「线程已停」，而循环其实还在跑，
                    // 结果就是拆除时窗口在回调里被销毁（缺纹理 / 139）。
                    t.Doing = Task.Factory
                        .StartNew(
                            () => dedicated.RunDedicated(),
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default
                        )
                        .Unwrap();
                }
                else
                {
                    t.OnStart();
                }

                lock (bag.Item1)
                    bag.Item2.Add(t);
            }
        }

        public void UnRegisterThread(AppThread thread)
        {
            if (!_Threads.TryGetValue(thread._IntervalInBag, out var bag))
                return;
            if (!bag.threads.Contains(thread))
                return;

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
                // 所以记一笔、留在桶里（进程马上就结束了）。
                Log.Error(
                    $"[Application] thread {thread.Name} could not stop cleanly "
                        + $"(still in its bucket): {ex.Message}"
                );
                return;
            }

            lock (bag.l)
            {
                bag.threads.Remove(thread);
                lock (threadBagLock)
                    if (bag.threads.Count == 0)
                        _Threads.TryRemove(thread._IntervalInBag, out _);
            }
        }

        public bool MultiThread { get; set; } = true;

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
                lock (threadBagLock)
                {
                    foreach (var bag in _Threads.Values)
                    {
                        lock (bag.l)
                        {
                            foreach (var t in bag.threads)
                                t.WaitMode = value;
                        }
                    }
                }
            }
        }

        private ThreadWaitMode threadWaitMode = ThreadWaitMode.Standard;

        public TimeSpan DefaultInterval { get; set; } = TimeSpan.FromMilliseconds(10);

        /// <summary>
        /// 每轮循环的最小休眠。太小会空转吃满一个核，太大会压住帧率上限。
        /// <para>
        /// 500µs 是折中：Task.Delay 在 Linux 上的实际精度约 1ms，
        /// 低于它基本等于「不休眠」。真要跑 960fps 得改成忙等（spin），
        /// 那会占满一整核，不适合默认开启。
        /// </para>
        /// </summary>
        public TimeSpan MinSleep { get; set; } = TimeSpan.FromMicroseconds(500);

        private readonly ConcurrentQueue<AppThread> pendingThreads = [];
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

        public TimeSpan OnProcess()
        {
            if (cancellationToken.IsCancellationRequested)
                return DefaultInterval;

            if (++processTicks == 1)
                Log.Debug("[Application] OnProcess first run (main-thread tick is live).");
            else if (processTicks % 5000 == 0)
                Log.Debug($"[Application] OnProcess has run {processTicks} iterations.");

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
            pendingThreads.Clear();

            // 串行遍历，不用 Parallel.ForEach：
            //   1) SDL3 GPU / D3D11 要求 GPU 调用发生在创建设备的线程上，
            //      并行派发会把 Do 甩到池线程；
            //   2) bag.threads 是 List，RegisterThreads / 换桶会同时改它，
            //      无锁并行读会读到中间态。
            foreach (var bag in _Threads.Values)
            {
                AppThread[] snapshot;
                lock (bag.l)
                    snapshot = [.. bag.threads];

                foreach (var t in snapshot.OrderBy(c => -c.Priority))
                {
                    // 独占型线程自己管自己的循环，不参与节拍派发 ——
                    // 派发它只会重复调用 Do，而 Do 是跑满整个生命周期的长循环。
                    if (t.IsDedicated)
                        continue;

                    if (t.Doing != null && (t.Doing.IsCompleted || t.Doing.IsCanceled))
                    {
                        try
                        {
                            t.Doing.GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[{t.GetType().Name}]{ex}");
                        }
                        try
                        {
                            t.Done(time - t.LastDidTime);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[{t.GetType().Name}]{ex}");
                        }
                        t.Doing = null;
                    }
                    if (t._disposed)
                        continue;
                    var dt = time - t.LastDidTime;
                    if (t.Interval <= dt)
                        pendingThreads.Enqueue(t);
                    t._nextTime = t.LastDidTime + t.Interval;

                    if (t.Depends.Length != t.DependCounterNums.Length)
                        t.DependCounterNums = [.. t.Depends.Select(c => c.DoneCounter)];
                }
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
            TimeSpan allowSleep = default;

            foreach (var i in pendingThreads.OrderBy(c => c._nextTime))
            {
                if (i.Interval != i._IntervalInBag)
                    needUpdateTimeSpanGroup.Add(i);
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
                if (i.Doing != null && MultiThread)
                    continue;
                i.tokenSource.TryReset();
                if (MultiThread)
                {
                    i.Doing = i.Do(i.tokenSource.Token);
                }
                else
                {
                    try
                    {
                        if (i.Doing == null)
                            i.Do(i.tokenSource.Token).GetAwaiter().GetResult();
                        else
                        {
                            i.Doing.GetAwaiter().GetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[{i.GetType().Name}]{ex}");
                    }
                    i.Doing = null;
                    try
                    {
                        i.Done(stopwatch.Elapsed - i.LastDidTime);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[{i.GetType().Name}]{ex}");
                    }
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
                if (allowSleep == default || allowSleep > due)
                    allowSleep = due;
            }
            foreach (var i in needUpdateTimeSpanGroup)
            {
                var n = i.Interval;
                if (i._IntervalInBag == n)
                    continue;
                if (!_Threads.TryGetValue(i._IntervalInBag, out var bag))
                    continue;
                lock (bag.l)
                {
                    bag.threads.Remove(i);
                    if (bag.threads.Count == 0)
                        lock (threadBagLock)
                            _Threads.TryRemove(i._IntervalInBag, out _);
                }
                lock (threadBagLock)
                {
                    if (!_Threads.TryGetValue(n, out bag))
                        bag = new(new(), []);
                    _Threads.TryAdd(n, bag);
                }
                lock (bag.l)
                    bag.threads.Add(i);
                i._IntervalInBag = i.Interval;
            }
            if (allowSleep == default)
                allowSleep = DefaultInterval;

            // <b>睡眠上限</b>：这一轮睡多久，决定了
            //   - 投递到应用线程的任务（Invoke / AddModule）最晚多久被处理；
            //   - Doing 完成状态最晚多久被发现。
            // 若不加限制，一个 Interval = 5s 的线程会把整轮睡眠拉到 5s，
            // 期间所有 Invoke 都要干等 —— 加载期表现为「几十秒没反应」。
            //
            // 上限取 DefaultInterval（10ms）：对高频线程没有影响
            //（它们的 due 更短，取 min 会赢），对低频线程只是多醒几次。
            if (allowSleep > DefaultInterval)
                allowSleep = DefaultInterval;

            return allowSleep;
        }

        protected Task RunningTask;
    }
}
