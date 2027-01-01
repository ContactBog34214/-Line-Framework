using System.Collections.Concurrent;
using Line.Framework.Video;

namespace Line.Framework.Resource.Video;

/// <summary>视频播放器状态。</summary>
public enum VideoPlayerState
{
    /// <summary>已打开但未开始播放（停在第一帧）。</summary>
    Stopped,

    /// <summary>正在播放（解码线程按帧率推进）。</summary>
    Playing,

    /// <summary>已暂停（保持当前帧）。</summary>
    Paused,

    /// <summary>已播完（停在最后一帧）。</summary>
    Ended,
}

/// <summary>一帧的不可变快照：帧与版本号始终一起发布/读取（不会出现「新版本号配旧帧」）。</summary>
public sealed class VideoFrameSnapshot
{
    public readonly VideoFrame Frame;
    public readonly long Version;

    /// <summary>像素缓冲是否已归还（0/1，防止重复归还导致同一块缓冲被两个发布者复用）。</summary>
    internal int Released;

    public VideoFrameSnapshot(VideoFrame frame, long version)
    {
        Frame = frame;
        Version = version;
    }
}

/// <summary>
/// 视频资源的「使用句柄」：<see cref="RVideo"/> 通过 <see cref="IResource.GetHandle"/> 暴露给控件。
/// <para>
/// <b>线程模型（性能关键）</b>：解码器（<see cref="IVideoDecoder"/>）从打开到释放<b>只由内部
/// 那条后台解码线程触碰</b>；控件/逻辑线程调用 <see cref="Play"/>/<see cref="Pause"/>/
/// <see cref="Stop"/>/<see cref="Seek"/> 时只做「置标志 + Pulse」的命令投递，<b>立即返回、不阻塞</b>。
/// 载入（拉起 ffmpeg / 解首帧）、定位（重启子进程）、停止（Reset+读首帧）、释放（杀进程）这些
/// 耗时操作全部在后台线程完成 —— 否则它们会把渲染线程/UI 线程卡住（卡顿）。
/// </para>
/// <para>
/// 当前帧用不可变快照 <see cref="VideoFrameSnapshot"/> 原子发布（帧 + 版本号一起换），读侧只做
/// 一次原子读，不加锁。
/// </para>
/// </summary>
public sealed class VideoHandle : IDisposable
{
    private readonly Func<IVideoDecoder> openDecoder;
    private readonly object gate = new();

    private IVideoDecoder decoder; // 只在解码线程上访问（Dispose 在解码线程退出后执行）
    private bool decoderOpened;

    // 发布快照：帧 + 版本号不可变对象，原子引用交换
    private VideoFrameSnapshot snapshot;
    private long nextVersion;

    private VideoPlayerState state = VideoPlayerState.Stopped;
    private long positionMs;
    private TimeSpan? seekRequest; // 待执行的定位请求（由解码线程执行）
    private bool resetRequested; // 待执行的回到开头（Stop）
    private bool stopRequested; // 解码线程退出
    private bool disposed;
    private Thread worker;

    internal VideoHandle(Func<IVideoDecoder> openDecoder)
    {
        this.openDecoder = openDecoder ?? throw new ArgumentNullException(nameof(openDecoder));
        worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "VideoDecode",
        };
        worker.Start();
    }

    /// <summary>视频信息；解码器尚未打开（载入中）时返回 null。</summary>
    public VideoInfo Info
    {
        get
        {
            lock (gate)
                return decoderOpened ? decoder?.Info : null;
        }
    }

    /// <summary>播放状态。</summary>
    public VideoPlayerState State
    {
        get
        {
            lock (gate)
                return state;
        }
    }

    /// <summary>已播放时长（暂停/停止时保持不变）。</summary>
    public TimeSpan Position => TimeSpan.FromMilliseconds(Interlocked.Read(ref positionMs));

    /// <summary>当前已发布的帧快照（帧与版本号一致）；尚未解出首帧或已释放时为 null。</summary>
    /// <summary>原子读取当前帧快照（帧与版本号一致）；尚未解出首帧或已释放时为 null。</summary>
    public VideoFrameSnapshot Snapshot => Volatile.Read(ref snapshot);

    /// <summary>当前帧（可能为 null：尚未解出首帧或已释放）。</summary>
    public VideoFrame CurrentFrame => Snapshot?.Frame;

    /// <summary>当前帧的发布序号；控件用它与上次值比较判断「换帧了」。</summary>
    public long FrameVersion => Snapshot?.Version ?? -1;

    /// <summary>是否正在播放。</summary>
    public bool IsPlaying
    {
        get
        {
            lock (gate)
                return state == VideoPlayerState.Playing;
        }
    }

    /// <summary>开始播放（已在播放/已播完时是 no-op；Ended 后请先 <see cref="Reset"/>）。立即返回。</summary>
    public void Play()
    {
        lock (gate)
        {
            if (disposed)
                return;
            if (state == VideoPlayerState.Playing)
                return;
            if (state == VideoPlayerState.Ended)
                return;
            state = VideoPlayerState.Playing;
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>暂停（保持当前帧）。立即返回。</summary>
    public void Pause()
    {
        lock (gate)
        {
            if (state == VideoPlayerState.Playing)
            {
                state = VideoPlayerState.Paused;
                Monitor.PulseAll(gate);
            }
        }
    }

    /// <summary>停止：回到第 0 帧并停在 Stopped。立即返回（真正的 Reset+读首帧在解码线程上做）。</summary>
    public void Stop()
    {
        lock (gate)
        {
            if (disposed)
                return;
            state = VideoPlayerState.Stopped;
            resetRequested = true;
            seekRequest = null;
            Interlocked.Exchange(ref positionMs, 0);
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>回到开头并停止（等效 <see cref="Stop"/>）。</summary>
    public void Reset() => Stop();

    /// <summary>
    /// 请求定位到指定时间。立即返回：返回 false 只在句柄已释放时；
    /// 真正的 <c>decoder.Seek</c> 在解码线程执行，定位于下一帧发布后生效。
    /// 定位后停在暂停态（需要继续播放请再调用 <see cref="Play"/>）。
    /// </summary>
    public bool Seek(TimeSpan position)
    {
        lock (gate)
        {
            if (disposed)
                return false;
            seekRequest = position;
            resetRequested = false;
            // Playing 或 Ended 都切到 Paused：定位后停在暂停态（之后 Play 才能继续播）。
            // Ended 必须一并切走，否则 Play() 会因为 Ended 直接 no-op，定位后再也播不起来。
            if (state == VideoPlayerState.Playing || state == VideoPlayerState.Ended)
                state = VideoPlayerState.Paused;
            Monitor.PulseAll(gate);
            return true;
        }
    }

    // 像素缓冲池：解码器实现可以复用帧缓冲（IVideoDecoder 允许），所以发布前要把像素
    // 拷进自己的缓冲，读侧（控件上载纹理）在任意时刻读到的一帧都是稳定的。
    //
    // 复用规则是「读侧用完才归还」（ReleaseFrame）：只有已经归还的缓冲才会被下一次发布取走，
    // 因此不存在「解码线程转圈覆写了读侧正在拷贝的那一帧」的撕裂（固定 3 份轮换做不到这点
    // —— 渲染线程被抢占/GC 暂停超过 3 帧周期就会撞上）。
    // 读侧不归还时退化成每帧新分配一块（不会出错，只是有 GC 压力），所以归还是可选的。
    private readonly ConcurrentQueue<byte[]> freeBuffers = new();

    /// <summary>缓冲池上限：再多也没意义（同时在读的帧数不会超过几个）。</summary>
    private const int MaxPooledBuffers = 8;

    private byte[] RentBuffer(int length)
    {
        while (freeBuffers.TryDequeue(out var buf))
        {
            if (buf.Length == length)
                return buf;
            // 尺寸对不上（换分辨率了）：丢掉，让 GC 回收
        }
        return new byte[length];
    }

    /// <summary>
    /// 归还一帧的像素缓冲（读侧用完这一帧后调用）：归还后该缓冲才允许被下一帧复用。
    /// <para>
    /// 重复归还、传入 null 都是安全的（幂等）。不调用也不会出错，只是每帧都要新分配。
    /// </para>
    /// </summary>
    public void ReleaseFrame(VideoFrameSnapshot snap)
    {
        if (snap == null)
            return;
        // 只允许归还一次：否则同一块缓冲可能同时交给两个快照，重新引入撕裂
        if (Interlocked.Exchange(ref snap.Released, 1) != 0)
            return;
        var pixels = snap.Frame?.Pixels;
        if (pixels == null || freeBuffers.Count >= MaxPooledBuffers)
            return;
        freeBuffers.Enqueue(pixels);
    }

    /// <summary>发布一帧（解码线程唯一调用者；原子交换快照引用）。</summary>
    private void Publish(VideoFrame frame)
    {
        if (frame == null)
            return;
        byte[] src = frame.Pixels;
        byte[] dst = RentBuffer(src.Length);
        Buffer.BlockCopy(src, 0, dst, 0, src.Length);

        var stable = new VideoFrame(dst, frame.Width, frame.Height, frame.Time, frame.Index);
        var snap = new VideoFrameSnapshot(stable, ++nextVersion);
        Volatile.Write(ref snapshot, snap);
    }

    /// <summary>
    /// 解码线程主循环：独占 decoder，按命令驱动。
    /// 打开 / 播放 / 定位 / 停止 / 释放全部在这里完成，调用方永不阻塞。
    /// </summary>
    private void WorkerLoop()
    {
        try
        {
            // 1) 打开解码器（拉起子进程/探测封装/读首帧）——耗时的部分都在这里，不阻塞调用方
            IVideoDecoder dec;
            try
            {
                dec = openDecoder();
            }
            catch (Exception ex)
            {
                Log.Error($"[VideoHandle] open decoder failed: {ex.Message}", foldKey: "VideoHandle.Open");
                lock (gate)
                {
                    state = VideoPlayerState.Stopped;
                    stopRequested = true;
                }
                return;
            }

            lock (gate)
            {
                decoder = dec;
                decoderOpened = true;
            }
            Publish(dec.ReadFrame()); // 首帧（停在 Stopped 也有画面）

            double frameMs = dec.Info.FrameRate > 0 ? 1000.0 / dec.Info.FrameRate : 1000.0 / 30.0;

            while (true)
            {
                bool doReset;
                TimeSpan? doSeek;
                bool playing;
                lock (gate)
                {
                    if (stopRequested)
                        break;
                    doReset = resetRequested;
                    doSeek = seekRequest;
                    resetRequested = false;
                    seekRequest = null;
                    playing = state == VideoPlayerState.Playing;
                }

                if (doReset)
                {
                    // Stop：回到第 0 帧（在解码线程上做，不阻塞调用方）
                    // 和 Seek/正常解码一样要包 try/catch：解码器子进程可能已崩、临时文件可能已失效，
                    // dec.Reset() 抛出的异常不能冒泡去弄死解码线程（那样 Play() 会变成静默 no-op，
                    // 调用方却还以为可以播）。
                    try
                    {
                        dec.Reset();
                        Publish(dec.ReadFrame());
                        Interlocked.Exchange(ref positionMs, 0);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[VideoHandle] reset failed: {ex.Message}", foldKey: "VideoHandle.Reset");
                    }
                    continue;
                }

                if (doSeek.HasValue)
                {
                    // Seek：在解码线程上做（可能重启子进程，耗时但调用方早已返回）
                    bool ok;
                    try
                    {
                        ok = dec.Seek(doSeek.Value);
                    }
                    catch
                    {
                        ok = false;
                    }
                    if (ok)
                    {
                        // 读定位后的那一帧同样可能抛（子进程刚死/临时文件没了），
                        // 不能让它冒泡弄死解码线程
                        try
                        {
                            Publish(dec.ReadFrame());
                            Interlocked.Exchange(ref positionMs, (long)doSeek.Value.TotalMilliseconds);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[VideoHandle] read after seek failed: {ex.Message}", foldKey: "VideoHandle.Seek");
                        }
                    }
                    // 不在这里改状态：Seek() 已经在调用侧把 Playing/Ended 切成了 Paused，
                    // 解码线程再无条件改一次会吞掉「Seek 之后立刻 Play」——那时 state 已经是
                    // Playing，这里改成 Paused 就再也不播了。
                    lock (gate)
                        Monitor.PulseAll(gate);
                    continue;
                }

                if (!playing)
                {
                    // 空闲：等待命令（最多 50ms 醒一次检查退出）
                    lock (gate)
                    {
                        if (!stopRequested && state != VideoPlayerState.Playing && seekRequest == null && !resetRequested)
                            Monitor.Wait(gate, 50);
                    }
                    continue;
                }

                // 播放：解下一帧（唯一访问 decoder 的线程）
                VideoFrame frame;
                try
                {
                    frame = dec.ReadFrame();
                }
                catch (Exception ex)
                {
                    Log.Error($"[VideoHandle] decode loop failed: {ex.Message}", foldKey: "VideoHandle.Decode");
                    // 线程要退出了：先把状态归位，别让 State/IsPlaying 永远停在 Playing
                    // （那样 Play() 会因「已在播放」直接返回，故障也看不出来）
                    lock (gate)
                    {
                        state = VideoPlayerState.Stopped;
                        Monitor.PulseAll(gate);
                    }
                    break;
                }

                if (frame == null)
                {
                    lock (gate)
                    {
                        if (state == VideoPlayerState.Playing)
                            state = VideoPlayerState.Ended;
                    }
                    continue;
                }
                Publish(frame);
                Interlocked.Add(ref positionMs, (long)frameMs);

                // 帧率节拍：用 Monitor.Wait 等（可被 Play/Pause/Seek/Stop/Dispose 立即叫醒）
                int sleep = (int)(frameMs - 2);
                if (sleep > 0)
                {
                    lock (gate)
                    {
                        if (!stopRequested && state == VideoPlayerState.Playing && seekRequest == null && !resetRequested)
                            Monitor.Wait(gate, sleep);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[VideoHandle] worker failed: {ex.Message}", foldKey: "VideoHandle.Worker");
            // 解码线程要退出了：把状态改成 Stopped，不要让 UI 还显示「可播放」
            lock (gate)
            {
                state = VideoPlayerState.Stopped;
                Monitor.PulseAll(gate);
            }
        }
        finally
        {
            // 释放 decoder（杀子进程/删临时文件）也在解码线程上做，调用方 Dispose 不阻塞。
            // 只在锁内交换引用 + 唤醒，真正的 Dispose 放到锁外：
            // 它可能耗时（等子进程退出），持锁做会让 State/Play/Pause/Dispose 的调用方
            // （包括每帧读状态的渲染线程）一起卡住。
            IVideoDecoder dec;
            lock (gate)
            {
                dec = decoder;
                decoder = null;
                decoderOpened = false;
                Monitor.PulseAll(gate);
            }
            try
            {
                dec?.Dispose();
            }
            catch { }
        }
    }

    /// <summary>
    /// 释放句柄：立即返回（只置标志 + 唤醒解码线程），解码器由解码线程退出前自行释放
    /// （杀子进程/删临时文件），因此不会卡住调用线程。
    /// </summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            stopRequested = true;
            Monitor.PulseAll(gate);
        }
    }
}
