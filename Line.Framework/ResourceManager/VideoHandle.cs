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

/// <summary>
/// 视频资源的「使用句柄」：<see cref="RVideo"/> 通过 <see cref="IResource.GetHandle"/> 暴露给控件。
/// <para>
/// 它包住一个 <see cref="IVideoDecoder"/>，提供 Play/Pause/Seek/Stop 等控制与「当前帧」访问；
/// 解码在后台线程按 <see cref="VideoInfo.FrameRate"/> 节拍推进，当前帧通过原子引用发布 ——
/// 控件侧拿到的永远是完整的一帧，不加锁。
/// </para>
/// </summary>
public sealed class VideoHandle : IDisposable
{
    private IVideoDecoder decoder;
    private readonly object gate = new();

    // 双缓冲当前帧：解码线程写 back，原子换到 front；控件读 front（不再改动）。
    private VideoFrame front;
    private VideoFrame back;
    private long frontVersion; // 发布序号（每发布一帧 +1，用于控件判断「换帧了」）

    private VideoPlayerState state = VideoPlayerState.Stopped;
    private long positionMs; // 已播放时长（按帧推进累计，Paused 不增）
    private Thread thread;
    private volatile bool running;
    private long generation; // 控制代数：Seek/Stop/Play 后 +1，让旧循环立即作废
    private bool disposed;

    internal VideoHandle(IVideoDecoder decoder)
    {
        this.decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        // 打开即先解出第一帧（Stopped 状态也有画面）
        Publish(decoder.ReadFrame());
    }

    /// <summary>视频信息。</summary>
    public VideoInfo Info => decoder?.Info;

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

    /// <summary>当前已发布的帧（可能为 null：尚未解出首帧或已释放）。</summary>
    public VideoFrame CurrentFrame => Volatile.Read(ref front);

    /// <summary>当前帧的发布序号；控件用它与上次值比较判断「换帧了」。</summary>
    public long FrameVersion => Volatile.Read(ref frontVersion);

    /// <summary>是否正在播放。</summary>
    public bool IsPlaying
    {
        get
        {
            lock (gate)
                return state == VideoPlayerState.Playing;
        }
    }

    /// <summary>开始播放（已在播放/已播完时是 no-op；Ended 后请先 <see cref="Reset"/>）。</summary>
    public void Play()
    {
        lock (gate)
        {
            if (disposed || decoder == null)
                return;
            if (state == VideoPlayerState.Playing)
                return;
            state = VideoPlayerState.Playing;
            StartThread();
        }
    }

    /// <summary>暂停（保持当前帧）。</summary>
    public void Pause()
    {
        lock (gate)
        {
            if (state == VideoPlayerState.Playing)
                state = VideoPlayerState.Paused;
        }
    }

    /// <summary>停止：回到第 0 帧并停在 Stopped。</summary>
    public void Stop()
    {
        lock (gate)
        {
            if (disposed || decoder == null)
                return;
            state = VideoPlayerState.Stopped;
            Interlocked.Increment(ref generation); // 作废当前循环（若在播放）
            Interlocked.Exchange(ref positionMs, 0);
            decoder.Reset();
            Publish(decoder.ReadFrame());
        }
    }

    /// <summary>回到开头并停止（等效 <see cref="Stop"/>）。</summary>
    public void Reset() => Stop();

    /// <summary>
    /// 定位到指定时间。返回是否定位成功（不支持的解码器返回 false）。
    /// 定位后停在暂停态（播放中需要调用方再 <see cref="Play"/>），帧立即解出并发布。
    /// </summary>
    public bool Seek(TimeSpan position)
    {
        lock (gate)
        {
            if (disposed || decoder == null)
                return false;
            // 先 Seek 成功才作废旧循环：失败时保持现状（循环继续，状态不破坏）
            if (!decoder.Seek(position))
                return false;
            Interlocked.Increment(ref generation);
            Publish(decoder.ReadFrame());
            Interlocked.Exchange(ref positionMs, (long)position.TotalMilliseconds);
            // Seek 后停在暂停态（调用方需要继续播放时再 Play）；若原在播放，重启解码循环
            if (state == VideoPlayerState.Playing)
                state = VideoPlayerState.Paused;
            return true;
        }
    }

    /// <summary>发布一帧到读侧（解码线程与控制线程都可能调用；内部持 gate）。</summary>
    private void Publish(VideoFrame frame)
    {
        if (frame == null)
            return;
        // 先写帧引用、后递增版本号：读侧看到新版本号时帧一定已经是新的
        Volatile.Write(ref front, frame);
        Interlocked.Increment(ref frontVersion);
    }

    /// <summary>启动解码线程（已在运行则 no-op）。调用方必须持 gate。</summary>
    private void StartThread()
    {
        if (thread != null && thread.IsAlive)
            return;
        running = true;
        long gen = Interlocked.Read(ref generation);
        thread = new Thread(() => DecodeLoop(gen))
        {
            IsBackground = true,
            Name = "VideoDecode",
        };
        thread.Start();
    }

    /// <summary>
    /// 解码循环：按帧率节拍解下一帧并发布；到末尾置 Ended。
    /// Seek/Stop/Play 会推进 <see cref="generation"/>，旧循环检测到代数变化立即退出。
    /// </summary>
    private void DecodeLoop(long gen)
    {
        try
        {
            double frameMs = decoder.Info.FrameRate > 0
                ? 1000.0 / decoder.Info.FrameRate
                : 1000.0 / 30.0;
            while (running && !Volatile.Read(ref disposed))
            {
                // 代数变了（Seek/Stop/Reset）：这个循环立即作废
                if (Interlocked.Read(ref generation) != gen)
                    return;
                if (Volatile.Read(ref disposed))
                    return; // Dispose 已开始：不再触碰 decoder
                bool playing;
                lock (gate)
                {
                    playing = state == VideoPlayerState.Playing;
                }
                if (!playing)
                {
                    Thread.Sleep(8);
                    continue;
                }
                if (Volatile.Read(ref disposed))
                    return;

                var frame = decoder.ReadFrame();
                // ReadFrame 期间可能发生 Seek/Stop（generation 已变、位置已重置）：
                // 此时本帧是旧时间轴上的，直接作废退出，不得覆盖新状态
                if (Interlocked.Read(ref generation) != gen)
                    return;
                if (frame == null)
                {
                    // 播完：停在最后一帧
                    lock (gate)
                        state = VideoPlayerState.Ended;
                    return;
                }
                Publish(frame);
                Interlocked.Add(ref positionMs, (long)frameMs);

                // 帧率节拍（粗节拍即可：解码耗时本身就有波动）
                int sleep = (int)(frameMs - 2);
                if (sleep > 0)
                    Thread.Sleep(sleep);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[VideoHandle] decode loop failed: {ex.Message}", foldKey: "VideoHandle.Decode");
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            running = false;
            Interlocked.Increment(ref generation);
        }
        try
        {
            // 循环每帧/每次暂停轮询都会检查 generation 与 disposed，正常几十毫秒内退出；
            // 给足余量（2s）等待线程真正退出后再释放 decoder，避免线程访问已释放对象
            thread?.Join(2000);
        }
        catch { }
        lock (gate)
        {
            decoder?.Dispose();
            decoder = null;
            front = null;
            back = null;
        }
    }
}
