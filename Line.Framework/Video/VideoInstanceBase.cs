using Line.Framework.Types;
using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Lifetime;

// 内部实现需要对帧做引用计数/归还（本质上可变）；对外的不可变契约由 IVideoFrame 上的
// [Const] 保证，所以这里不再逐处声明 TAC304。
#pragma warning disable TAC304

namespace Line.Framework.Video;

/// <summary>
/// 播放实例的公共实现（后端继承它，只需要说清楚「怎么解下一帧 / 怎么定位」）：
/// 时间轴、预取窗口、帧缓冲池、后台解码线程、命令投递全部在这里。
/// <para>
/// <b>线程模型</b>：窗口/解码器只在后台 worker 线程上碰；
/// 对外 API 只做「置标志 + Pulse」，除了 <see cref="GetFrame"/>（它明确要结果）。
/// </para>
/// <para>
/// <b>派生类注意</b>：基类构造不启动线程 —— 派生类把自己准备好之后调
/// <see cref="StartWorker"/>（否则 worker 可能先跑起来访问到未初始化的字段）。
/// </para>
/// </summary>
public abstract class VideoInstanceBase : IVideo
{
    private readonly object gate = new();
    private readonly IVideoChannel channel;
    private readonly VideoInfo info;
    private readonly VideoFormat format;
    private readonly VideoFramePool pool;
    private readonly long bitrate;
    private readonly TimeSpan forwardReuseThreshold;
    private readonly bool autoPlay;
    private Thread worker;

    // ---- 可变配置 ----
    private bool loop;
    private double speed = 1d;
    private int prefetchBehind;
    private int prefetchAhead;

    // ---- 命令 ----
    private bool stopRequested;
    private bool resetRequested;
    private bool dead; // worker 已退出（异常/释放后不再接受播放命令）
    private TimeSpan? seekRequest;
    private PendingGet pendingGet;
    private bool disposed;

    // ---- 状态（只由 worker 写；对外用 volatile/Interlocked 读）----
    private VideoPlayerState state = VideoPlayerState.Stopped;
    private long positionTicks;
    private long version;

    [Mutable]
    private PooledVideoFrame currentOwned; // 窗口持有的当前帧（带引用）

    private volatile IVideoFrame currentBorrow; // Current 返回的借用视图

    private bool eof;

    /// <summary>下一帧应该出现的墙上时钟时间戳（0 = 尚未起拍；播放节拍用 deadline 制累加）。</summary>
    private long nextDeadlineTicks;

    // 预取窗口：按 Index 升序的定长数组 + 计数。
    // （用数组而不是 List<T>：数组索引不是方法调用，不会被 [Const] 契约当成「可能变」的读。）
    /// <summary>内部时钟（读解码线程维护的 positionTicks）；默认的 <see cref="Position"/> 就是它。</summary>
    private readonly DynamicValue<TimeSpan> internalClock;

    /// <summary>当前时间轴：要么是 <see cref="internalClock"/>，要么是外部绑进来的时钟（lambda）。</summary>
    private volatile DynamicValue<TimeSpan> positionClock;

    [Mutable]
    private PooledVideoFrame[] window = new PooledVideoFrame[8];

    private int windowCount;

    /// <param name="channel">所属通道（元数据/格式/码率从它取）。</param>
    /// <param name="options">实例参数（null = 默认）。</param>
    protected VideoInstanceBase(IVideoChannel channel, VideoInstanceOptions options)
    {
        this.channel = channel ?? throw new ArgumentNullException(nameof(channel));
        options ??= VideoInstanceOptions.Default;
        info = channel.Info;
        format = channel.Format;
        bitrate = info.Bitrate;
        pool = new VideoFramePool(format.FrameBytes);
        loop = options.Loop;
        autoPlay = options.AutoPlay;
        prefetchBehind = Math.Max(0, options.PrefetchBehind);
        prefetchAhead = Math.Max(0, options.PrefetchAhead);
        forwardReuseThreshold = options.ForwardSeekReuseThreshold;
        speed = options.Speed > 0 ? options.Speed : 1d;
        internalClock = new DynamicValue<TimeSpan>(() => TimeSpan.FromTicks(Interlocked.Read(ref positionTicks)));
        positionClock = internalClock;
    }

    // ------------------------------------------------------------------ 后端要实现的三个动作

    /// <summary>解码下一帧到 <paramref name="destination"/>（长度 = 帧字节数）。到末尾返回 false。</summary>
    protected abstract bool TryDecodeFrame(byte[] destination, out TimeSpan time, out long index);

    /// <summary>让下一帧从 <paramref name="position"/>（或其后最近的一帧）开始解码。</summary>
    protected abstract void SeekCore(TimeSpan position);

    /// <summary>回到开头（下一帧从第 0 帧开始）。</summary>
    protected abstract void ResetCore();

    /// <summary>worker 线程退出前调用：释放解码器（杀子进程 / 删临时文件等）。</summary>
    protected virtual void ReleaseCore() { }

    /// <summary>
    /// 从<b>任意线程</b>打断 worker 正在阻塞的解码调用（例如杀掉子进程，让 stdout 的阻塞读返回）。
    /// <see cref="Dispose"/> 调它，避免 worker 卡在 Read 里导致 <see cref="ReleaseCore"/> 永远跑不到。
    /// 实现必须是线程安全且可重复调用的。
    /// </summary>
    protected virtual void InterruptCore() { }

    /// <summary>启动后台解码线程（派生类构造的最后一步调它）。</summary>
    protected void StartWorker()
    {
        if (worker != null)
            return;
        worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "VideoDecode",
        };
        worker.Start();
    }

    // ------------------------------------------------------------------ IVideo

    public IVideoChannel Channel => channel;

    public VideoInfo Info => info;

    /// <summary>时长覆盖（Ticks）；-1 = 没覆盖，用元数据里的时长。</summary>
    private long durationOverrideTicks = -1;

    public TimeSpan Duration
    {
        get
        {
            long o = Interlocked.Read(ref durationOverrideTicks);
            return o >= 0 ? TimeSpan.FromTicks(o) : info.Duration;
        }
        set
        {
            // 负值 = 取消覆盖（回到元数据时长）
            Interlocked.Exchange(ref durationOverrideTicks, value < TimeSpan.Zero ? -1 : value.Ticks);
            Wake(); // 解码线程可能正在按旧时长决定要不要进 Ended / 夹定位
        }
    }

    /// <summary>时长是否已知（覆盖值或元数据）。</summary>
    private bool HasKnownDuration => Duration >= TimeSpan.Zero;

    public DynamicValue<TimeSpan> Position
    {
        get => positionClock;
        set
        {
            // null 或标量：定位到该时间，读侧回到内部时钟（读到的永远是当前时间）
            if (value == null || !value.IsDynamic)
            {
                positionClock = internalClock;
                if (value != null)
                    RequestSeek(value.Value);
                else
                    Wake();
                return;
            }

            // Lambda：绑外部时钟（解码线程按它对齐当前帧）
            positionClock = value;
            Wake();
        }
    }

    /// <summary>当前是不是跟着外部时钟走（而不是自己的播放节拍）。</summary>
    private bool UsingExternalClock => !ReferenceEquals(positionClock, internalClock);

    /// <summary>把读到的外部时间塞进目标范围（负数→0，超时长→时长）。</summary>
    private TimeSpan ClampTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            return TimeSpan.Zero;
        if (HasKnownDuration && value > Duration)
            return Duration;
        return value;
    }

    /// <summary>请求定位到指定时间（立即返回；解码线程去做）。</summary>
    private void RequestSeek(TimeSpan time)
    {
        TimeSpan target = ClampTime(time);
        lock (gate)
        {
            if (disposed || dead)
                return;
            seekRequest = target;
            resetRequested = false;
            // Ended 时按「定位后停在暂停态」的语义切走，否则 Play 会因 Ended 直接 no-op
            if (state == VideoPlayerState.Ended)
                state = VideoPlayerState.Paused;
            Interlocked.Exchange(ref positionTicks, target.Ticks);
            Monitor.PulseAll(gate);
        }
    }

    private void Wake()
    {
        lock (gate)
            Monitor.PulseAll(gate);
    }

    public VideoPlayerState State
    {
        get
        {
            lock (gate)
                return state;
        }
        set
        {
            // 赋值就是对应的动作（和 Play()/Pause()/Stop() 等价）。
            // Ended 是「播到末尾」自然进入的只读状态：赋它不做事。
            switch (value)
            {
                case VideoPlayerState.Playing:
                    Play();
                    break;
                case VideoPlayerState.Paused:
                    Pause();
                    break;
                case VideoPlayerState.Stopped:
                    Stop();
                    break;
            }
        }
    }

    public bool Loop
    {
        get
        {
            lock (gate)
                return loop;
        }
        set
        {
            lock (gate)
                loop = value;
        }
    }

    public double Speed
    {
        get
        {
            lock (gate)
                return speed;
        }
        set
        {
            if (value <= 0)
                return;
            lock (gate)
                speed = value;
        }
    }

    public IVideoFrame Current
    {
        [return: Borrow]
        get => currentBorrow;
    }

    public long Version => Interlocked.Read(ref version);

    /// <summary>
    /// 在「当前帧保证有效」的前提下使用它（给缓冲额外 AddRef，回调结束后归还）。
    /// <para>
    /// 这是给「不想直接读 <see cref="Current"/>（借用语义）」的调用方准备的：
    /// 回调期间窗口不会回收这一帧，即使 worker 正在换帧。
    /// </para>
    /// </summary>
    public void UseCurrent(Action<IVideoFrame> use)
    {
        if (use == null)
            return;
        UseCurrent(frame =>
        {
            use(frame);
            return true;
        });
    }

    /// <inheritdoc/>
    public TResult UseCurrent<TResult>(Func<IVideoFrame, TResult> use)
    {
        if (use == null)
            return default;

        // 「读 currentOwned」和「AddRef」必须在同一把锁里：否则 worker 可能在两步之间
        // 把它从窗口清掉并还池，之后 AddRef 的是引用已经归零的缓冲（同一块 byte[] 会被新帧复用）。
        // worker 侧改 currentOwned 的地方（SetCurrent / ClearWindow / TrimWindow）都取这把锁。
        PooledVideoFrame pinned;
        lock (gate)
        {
            if (currentOwned == null)
                return default;
            pinned = currentOwned.Share();
        }
        try
        {
            return use(pinned);
        }
        finally
        {
            pinned.Dispose();
        }
    }

    [return: Owned]
    public IVideoFrame GetFrame(TimeSpan time)
    {
        var req = new PendingGet(time);
        lock (gate)
        {
            if (disposed || dead)
                return null;
            // 一次只挂一个请求：后来的覆盖前一个（被覆盖的那个立刻拿到 null）
            pendingGet?.Complete(null);
            pendingGet = req;
            Monitor.PulseAll(gate);
        }

        // 阻塞等结果（唯一会阻塞的 API）。超时返回 null，避免解码器卡死时调用方陪葬。
        if (!req.Wait(TimeSpan.FromSeconds(30)))
        {
            req.Cancel();
            lock (gate)
            {
                if (ReferenceEquals(pendingGet, req))
                    pendingGet = null;
            }
        }
        return req.Take();
    }

    public void Play()
    {
        lock (gate)
        {
            // 解码线程已经没了就别再切成 Playing（会永远停在「正在播放但画面不动」）
            if (disposed || dead)
                return;
            if (state == VideoPlayerState.Playing || state == VideoPlayerState.Ended)
                return;
            state = VideoPlayerState.Playing;
            // 重新起拍（否则暂停很久后一恢复就按旧 deadline 狂追）
            nextDeadlineTicks = 0;
            Monitor.PulseAll(gate);
        }
    }

    public void Pause()
    {
        lock (gate)
        {
            // Ended 也允许「暂停」→ Paused：这样播完之后定位/再次 Play 才走得通
            // （Play 在 Ended 时是 no-op，得先离开 Ended）
            if (state == VideoPlayerState.Playing || state == VideoPlayerState.Ended)
            {
                state = VideoPlayerState.Paused;
                nextDeadlineTicks = 0;
                Monitor.PulseAll(gate);
            }
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (disposed)
                return;
            state = VideoPlayerState.Stopped;
            resetRequested = true;
            seekRequest = null;
            nextDeadlineTicks = 0;
            Interlocked.Exchange(ref positionTicks, 0);
            Monitor.PulseAll(gate);
        }
    }

    public void Reset() => Stop();

    public int PrefetchBehind
    {
        get
        {
            lock (gate)
                return prefetchBehind;
        }
        set
        {
            lock (gate)
            {
                prefetchBehind = Math.Max(0, value);
                Monitor.PulseAll(gate); // PulseAll 必须在锁内调用（否则抛 SynchronizationLockException）
            }
        }
    }

    public int PrefetchAhead
    {
        get
        {
            lock (gate)
                return prefetchAhead;
        }
        set
        {
            lock (gate)
            {
                prefetchAhead = Math.Max(0, value);
                Monitor.PulseAll(gate); // 同上：必须在锁内
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            stopRequested = true;
            pendingGet?.Complete(null);
            pendingGet = null;
            Monitor.PulseAll(gate);
        }

        // 先打断 worker 可能正在做的阻塞读（例如 ffmpeg stdout），否则它醒不过来
        try
        {
            InterruptCore();
        }
        catch
        {
            // 打断失败不影响后续等待
        }

        // 等 worker 退出（带**短**超时）：它退出前会调 ReleaseCore 杀掉解码子进程。
        // 不等的话进程快速退出时后台线程会被直接掐断，finally 不执行 → ffmpeg 子进程残留；
        // 但等太久会拖住调用方（控件在渲染线程上释放实例），所以只等 200ms（正常收尾 < 1 帧），
        // 剩下的情况 worker 会在做完手上的事之后自己退出并收尾。
        var w = worker;
        if (w != null && !ReferenceEquals(Thread.CurrentThread, w))
            w.Join(200);

        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------ worker

    private void WorkerLoop()
    {
        try
        {
            // 打开就解出首帧（停在 Stopped 也有画面）
            ResetCore();
            eof = false;
            DecodeIntoWindow();
            if (windowCount > 0)
                SetCurrent(window[0]);
            PrefetchAheadFrames();
            TrimWindow();
            if (autoPlay)
            {
                lock (gate)
                {
                    state = VideoPlayerState.Playing;
                    nextDeadlineTicks = 0;
                }
            }

            while (true)
            {
                bool doReset = false;
                bool doSeek = false;
                TimeSpan seekTo = default;
                PendingGet get;
                bool playing;
                lock (gate)
                {
                    if (stopRequested)
                        break;
                    if (resetRequested)
                    {
                        resetRequested = false;
                        doReset = true;
                    }
                    if (seekRequest.HasValue)
                    {
                        seekTo = seekRequest.Value;
                        seekRequest = null;
                        doSeek = true;
                    }
                    get = pendingGet;
                    pendingGet = null;
                    playing = state == VideoPlayerState.Playing;
                }

                if (doReset || doSeek)
                {
                    if (doReset)
                        SeekAndPublish(TimeSpan.Zero, forceRestart: true);
                    else
                        SeekAndPublish(seekTo, forceRestart: false);

                    // 这一轮里同时挂着的 GetFrame 不能被丢掉（丢掉的话调用方要等满 30s 超时）。
                    // 它自己会再定位到目标时间，所以放在 reset/seek 之后处理即可。
                    if (get != null)
                        HandleGet(get);
                    continue;
                }
                if (get != null)
                {
                    HandleGet(get);
                    continue;
                }
                if (UsingExternalClock)
                {
                    // 跟着外部时钟（例如绑到音频）时由时钟决定当前帧；
                    // 不播放时也对齐一次（暂停/播完后定位，画面要跟着时钟走）
                    FollowClockStep(playing);
                    if (!playing)
                    {
                        PrefetchAheadFrames();
                        TrimWindow();
                        WaitIdle();
                    }
                }
                else if (playing)
                {
                    PlayStep();
                }
                else
                {
                    PrefetchAheadFrames();
                    TrimWindow();
                    WaitIdle();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[Video] worker failed: {ex.Message}", foldKey: "Video.Worker");
            lock (gate)
            {
                state = VideoPlayerState.Stopped;
                Monitor.PulseAll(gate);
            }
        }
        finally
        {
            lock (gate)
            {
                ClearWindow();
                pendingGet?.Complete(null);
                pendingGet = null;
                Monitor.PulseAll(gate);
            }
            lock (gate)
                dead = true;
            try
            {
                ReleaseCore();
            }
            catch
            {
                // 退出路径：忽略释放异常
            }
        }
    }

    private void WaitIdle()
    {
        lock (gate)
        {
            if (
                !stopRequested
                && state != VideoPlayerState.Playing
                && seekRequest == null
                && !resetRequested
                && pendingGet == null
            )
                Monitor.Wait(gate, 50);
        }
    }

    // ------------------------------------------------------------------ 预取窗口（只在 worker 线程上动）

    [Mutable]
    private void WindowAdd([Mutable] PooledVideoFrame frame)
    {
        if (windowCount == window.Length)
        {
            var bigger = new PooledVideoFrame[window.Length * 2];
            Array.Copy(window, bigger, windowCount);
            window = bigger;
        }
        window[windowCount++] = frame;
    }

    /// <summary>丢掉窗口里最旧的一帧（返回被丢掉的那一帧；调用方负责 Dispose）。</summary>
    [Mutable]
    private PooledVideoFrame WindowRemoveFirst()
    {
        if (windowCount == 0)
            return null;
        var first = window[0];
        for (int i = 1; i < windowCount; i++)
            window[i - 1] = window[i];
        window[--windowCount] = null;
        return first;
    }

    /// <summary>
    /// 丢掉窗口里最旧的一帧，但<b>跳过</b> <paramref name="keep"/>（当前帧不能从窗口里被踢掉：
    /// <see cref="Current"/> 的借用视图靠窗口那份引用保活）。没有可丢的返回 null。
    /// </summary>
    [Mutable]
    private PooledVideoFrame WindowRemoveOldestExcept([Mutable] PooledVideoFrame keep)
    {
        for (int i = 0; i < windowCount; i++)
        {
            if (ReferenceEquals(window[i], keep))
                continue;
            var dropped = window[i];
            for (int j = i + 1; j < windowCount; j++)
                window[j - 1] = window[j];
            window[--windowCount] = null;
            return dropped;
        }
        return null;
    }

    [Mutable]
    private void WindowClear()
    {
        for (int i = 0; i < windowCount; i++)
            window[i].Dispose();
        Array.Clear(window, 0, windowCount);
        windowCount = 0;
    }

    [Mutable]
    private int WindowIndexOf([Mutable] PooledVideoFrame frame)
    {
        for (int i = 0; i < windowCount; i++)
        {
            if (ReferenceEquals(window[i], frame))
                return i;
        }
        return -1;
    }

    // ------------------------------------------------------------------ 取帧 / 预取

    /// <summary>解一帧放进窗口（不改当前帧）。</summary>
    [Mutable]
    private void DecodeIntoWindow()
    {
        byte[] buf = pool.Rent();
        if (!TryDecodeFrame(buf, out var time, out var index))
        {
            pool.Return(buf);
            eof = true;
            return;
        }
        var frame = new PooledVideoFrame(new FrameBuffer(pool, buf), format, bitrate, time, index, owns: true);
        WindowAdd(frame);
    }

    [Mutable]
    private void SetCurrent([Mutable] PooledVideoFrame frame)
    {
        // 与 UseCurrent 的「读 currentOwned + AddRef」互斥（见 UseCurrent 的说明）
        lock (gate)
        {
            currentOwned = frame;
            currentBorrow = frame.AsBorrow();
        }
        Interlocked.Exchange(ref positionTicks, frame.Position.Ticks);
        Interlocked.Increment(ref version);
    }

    /// <summary>补满「当前帧之后」的预取帧数。</summary>
    [Mutable]
    private void PrefetchAheadFrames()
    {
        if (currentOwned == null)
            return;
        int ahead = CountAhead();
        int want;
        lock (gate)
            want = prefetchAhead;
        while (!eof && ahead < want)
        {
            int before = windowCount;
            DecodeIntoWindow();
            if (windowCount == before)
                break;
            if (window[windowCount - 1].Index > currentOwned.Index)
                ahead++;
        }
    }

    [Mutable]
    private int CountAhead()
    {
        int ahead = 0;
        for (int i = 0; i < windowCount; i++)
        {
            if (window[i].Index > currentOwned.Index)
                ahead++;
        }
        return ahead;
    }

    /// <summary>
    /// 丢掉离当前帧太远的旧帧（保留当前帧之前 <see cref="PrefetchBehind"/> 帧）。
    /// <para>
    /// 但无论如何都至少多留 2 帧：<see cref="Current"/> 返回的是<b>借用</b>，
    /// 换帧那一刻渲染线程可能还在读上一帧的像素 —— 留 2 帧宽限（约 2 个帧周期，
    /// 1080p 30fps 约 66ms，足够覆盖一次 8MB 纹理上传 + 偶发的 GC 暂停）
    /// 保证那块缓冲不会在换帧的瞬间被还池并被新帧覆写。
    /// </para>
    /// </summary>
    [Mutable]
    private void TrimWindow()
    {
        lock (gate)
        {
            if (currentOwned == null)
                return;
            int ci = WindowIndexOf(currentOwned);
            if (ci < 0)
                return;
            int keep = Math.Max(prefetchBehind, 2);
            while (ci > keep)
            {
                var first = WindowRemoveFirst();
                first?.Dispose();
                ci--;
            }
        }
    }

    [Mutable]
    private void ClearWindow()
    {
        // 持 gate：防止 UseCurrent 在「读到 currentOwned」和「AddRef」之间把它还池
        lock (gate)
        {
            WindowClear();
            currentOwned = null;
            currentBorrow = null;
        }
    }

    // ------------------------------------------------------------------ 定位

    /// <summary>
    /// 定位并按需发布：命中窗口 → 不碰解码器；向前小范围 → 丢帧前进；
    /// 其余 → 重启解码器。
    /// </summary>
    [Mutable]
    private void SeekAndPublish(TimeSpan target, bool forceRestart)
    {
        if (target < TimeSpan.Zero)
            target = TimeSpan.Zero;
        if (HasKnownDuration && target > Duration)
            target = Duration;

        if (!forceRestart)
        {
            // 1) 目标在窗口覆盖范围内：直接换当前帧
            if (TrySelectFromWindow(target))
                return;

            // 2) 向前小范围：丢帧前进，不重启解码器
            if (!eof && windowCount > 0)
            {
                var last = window[windowCount - 1];
                if (
                    target >= last.Position
                    && target - last.Position <= forwardReuseThreshold
                    && SkipForwardTo(target)
                )
                    return;
            }
        }

        // 3) 重启解码器
        ClearWindow();
        SeekCore(target);
        eof = false;
        DecodeIntoWindow();
        if (windowCount > 0)
            SetCurrent(window[0]);
        PrefetchAheadFrames();
        TrimWindow();
    }

    [Mutable]
    private bool TrySelectFromWindow(TimeSpan target)
    {
        if (windowCount == 0)
            return false;
        if (target < window[0].Position)
            return false;
        if (target > window[windowCount - 1].Position + format.FrameDuration)
            return false;

        var pick = window[0];
        for (int i = 0; i < windowCount; i++)
        {
            if (window[i].Position <= target)
                pick = window[i];
            else
                break;
        }
        // 选中的还是当前帧就别动（SetCurrent 会 +1 版本号 → 内容缓存失效、纹理重传）
        if (!ReferenceEquals(pick, currentOwned))
            SetCurrent(pick);
        PrefetchAheadFrames();
        TrimWindow();
        return true;
    }

    /// <summary>
    /// 跟随外部时钟走一步（<see cref="Position"/> 被绑成了 Lambda，例如绑在音频上）：
    /// 读一次时钟，把当前帧对齐过去。命中预取窗口时几乎零开销，时钟追上来了就丢帧/重开解码器。
    /// </summary>
    [Mutable]
    private void FollowClockStep(bool playing)
    {
        TimeSpan target;
        try
        {
            target = positionClock.Value;
        }
        catch (Exception ex)
        {
            // 外部时钟炸了（典型：绑到的音频被释放了）：这一步退回内部时钟，别让 worker 死掉
            Log.Warning($"[Video] external clock failed, falling back: {ex.Message}", foldKey: "Video.Clock");
            positionClock = internalClock;
            return;
        }

        target = ClampTime(target);

        // 时钟走到头了：切 Ended（不再往后再解帧）。
        // 循环播放由外层（控件）把时钟拨回 0 再 Play —— 视频自己不知道外部时钟怎么循环。
        if (HasKnownDuration && target >= Duration)
        {
            lock (gate)
            {
                if (state == VideoPlayerState.Playing)
                {
                    state = VideoPlayerState.Ended;
                    Monitor.PulseAll(gate);
                }
            }
            return;
        }

        SeekAndPublish(target, forceRestart: false);

        if (!playing)
            return; // 暂停/播完态：只对齐帧，不睡

        // 时钟由别人推进，这里不用按帧率睡整帧：小睡一下再看（半个帧周期，4~33ms）
        double sp;
        lock (gate)
            sp = speed > 0 ? speed : 1d;
        int waitMs = (int)Math.Clamp(format.FrameDuration.TotalMilliseconds / 2 / sp, 4, 33);
        lock (gate)
        {
            if (
                !stopRequested
                && state == VideoPlayerState.Playing
                && seekRequest == null
                && !resetRequested
                && pendingGet == null
            )
                Monitor.Wait(gate, waitMs);
        }
    }

    /// <summary>从「已解出的最后一帧」继续丢帧解码，直到覆盖 <paramref name="target"/>。</summary>
    [Mutable]
    private bool SkipForwardTo(TimeSpan target)
    {
        while (!eof)
        {
            var last = window[windowCount - 1];
            if (last.Position >= target)
            {
                SetCurrent(last);
                PrefetchAheadFrames();
                TrimWindow();
                return true;
            }

            long prevIndex = last.Index;
            DecodeIntoWindow();
            if (eof || windowCount == 0 || window[windowCount - 1].Index == prevIndex)
                break;

            // 丢帧过程中不要让窗口无限长（阈值默认 2s ≈ 60 帧 × 8MB！）：
            // 只保留「当前帧 + 刚解出的这一帧」，中间被跳过的帧立刻还池。
            while (windowCount > 2)
            {
                var dropped = WindowRemoveOldestExcept(currentOwned);
                if (dropped == null)
                    break;
                dropped.Dispose();
            }
        }

        if (windowCount > 0 && window[windowCount - 1].Position >= target)
        {
            SetCurrent(window[windowCount - 1]);
            PrefetchAheadFrames();
            TrimWindow();
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ 播放推进

    [Mutable]
    private void PlayStep()
    {
        if (currentOwned == null)
        {
            // 首帧解不出来（文件损坏/编解码器不支持）：不要每轮都重启子进程（热循环），
            // 试一次拿不到就停在 Ended。
            SeekAndPublish(TimeSpan.Zero, forceRestart: true);
            if (currentOwned == null)
            {
                lock (gate)
                {
                    if (state == VideoPlayerState.Playing)
                        state = VideoPlayerState.Ended;
                }
            }
            return;
        }

        // 下一帧：优先用预取好的
        PooledVideoFrame next = null;
        for (int i = 0; i < windowCount; i++)
        {
            if (window[i].Index > currentOwned.Index)
            {
                next = window[i];
                break;
            }
        }
        if (next == null && !eof)
        {
            int before = windowCount;
            DecodeIntoWindow();
            if (windowCount > before && window[windowCount - 1].Index > currentOwned.Index)
                next = window[windowCount - 1];
        }

        if (next == null)
        {
            if (eof)
            {
                bool shouldLoop;
                lock (gate)
                {
                    shouldLoop = loop;
                    if (!shouldLoop && state == VideoPlayerState.Playing)
                        state = VideoPlayerState.Ended;
                    nextDeadlineTicks = 0;
                }
                if (shouldLoop)
                    SeekAndPublish(TimeSpan.Zero, forceRestart: true);
            }
            return;
        }

        SetCurrent(next);

        // 时长（可能被覆盖成比片源短）到了就从 Playing 收成 Ended
        if (HasKnownDuration && next.Position >= Duration)
        {
            lock (gate)
            {
                if (state == VideoPlayerState.Playing)
                {
                    state = VideoPlayerState.Ended;
                    nextDeadlineTicks = 0;
                    Monitor.PulseAll(gate);
                }
            }
            PrefetchAheadFrames();
            TrimWindow();
            return;
        }

        PrefetchAheadFrames();
        TrimWindow();

        double sp;
        lock (gate)
            sp = speed;

        // 按「墙上时钟」的截止时间算节拍（deadline 制）：
        // 只睡固定 frameDuration 的话，每帧都会多出解码/预取的耗时 → 实际永远比原速慢几 %，
        // 有音轨时声音会慢慢跑到画面前面（音画不同步）。
        // deadline 用「上一帧的截止时间 + 目标间隔」累加，而不是「从现在往后睡」，
        // 这样偶尔的慢帧不会把整个节奏拖慢（误差不累积）。
        double targetMs = format.FrameDuration.TotalMilliseconds / sp;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double freq = System.Diagnostics.Stopwatch.Frequency;
        if (nextDeadlineTicks == 0)
            nextDeadlineTicks = now;
        nextDeadlineTicks += (long)(targetMs * freq / 1000.0);
        double waitMs = (nextDeadlineTicks - now) * 1000.0 / freq;
        if (waitMs < -targetMs * 3)
        {
            // 落后太多（暂停后恢复 / 解码卡顿）：重新起拍，别一口气狂追
            nextDeadlineTicks = now;
            waitMs = 0;
        }

        int sleep = (int)waitMs;
        if (sleep > 0)
        {
            lock (gate)
            {
                if (
                    !stopRequested
                    && state == VideoPlayerState.Playing
                    && seekRequest == null
                    && !resetRequested
                    && pendingGet == null
                )
                    Monitor.Wait(gate, sleep);
            }
        }
    }

    // ------------------------------------------------------------------ GetFrame

    [Mutable]
    private void HandleGet(PendingGet req)
    {
        try
        {
            SeekAndPublish(req.Time, forceRestart: false);
            PooledVideoFrame pick = null;
            for (int i = 0; i < windowCount; i++)
            {
                if (window[i].Position <= req.Time)
                    pick = window[i];
                else
                    break;
            }
            if (pick == null && windowCount > 0)
                pick = window[0];
            req.Complete(pick?.Share());
        }
        catch (Exception ex)
        {
            Log.Error($"[Video] GetFrame failed: {ex.Message}", foldKey: "Video.GetFrame");
            req.Complete(null);
        }
    }

    /// <summary>
    /// GetFrame 的一次请求（跨线程交付结果）。
    /// <para>
    /// 用 <see cref="Monitor"/> 等而不是 <see cref="ManualResetEventSlim"/>：
    /// 每次 GetFrame 都会 new 一个请求对象，这样不带任何需要 Dispose 的 OS 句柄。
    /// </para>
    /// </summary>
    private sealed class PendingGet
    {
        private readonly object gate = new();
        private IVideoFrame result;
        private bool completed; // 已经交付过结果（哪怕是 null）—— 等待方据此立刻返回，别等到超时
        private bool cancelled;
        private bool taken;

        internal PendingGet(TimeSpan time)
        {
            Time = time;
        }

        internal TimeSpan Time { get; }

        /// <summary>
        /// 交付结果。调用方可能已经等超时走人了（<see cref="Cancel"/>）：
        /// 这时交出去的自有帧没人 Dispose，必须在这里立刻释放，否则缓冲池会漏。
        /// </summary>
        internal void Complete(IVideoFrame frame)
        {
            lock (gate)
            {
                if (cancelled || taken || completed)
                {
                    frame?.Dispose();
                    return;
                }
                result = frame;
                completed = true;
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>调用方放弃等待（超时/被覆盖）：之后 Complete 交来的帧会被直接释放。</summary>
        internal void Cancel()
        {
            lock (gate)
            {
                cancelled = true;
                Monitor.PulseAll(gate);
            }
        }

        internal bool Wait(TimeSpan timeout)
        {
            lock (gate)
            {
                if (completed || cancelled)
                    return result != null;

                long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
                while (!completed && !cancelled)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        return false;
                    Monitor.Wait(gate, (int)Math.Min(remaining, 50));
                }
                return result != null;
            }
        }

        /// <summary>取走结果（所有权转交给调用方；重复调用返回 null）。</summary>
        internal IVideoFrame Take()
        {
            lock (gate)
            {
                taken = true;
                var r = result;
                result = null;
                return r;
            }
        }
    }
}
