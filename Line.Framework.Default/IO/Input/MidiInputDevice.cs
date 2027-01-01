using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// MIDI 输入设备：从任意可读 <see cref="Stream"/>（命名管道 / 设备节点 / 内存流 / 测试源）
/// 轮询原始 MIDI 字节，用 <see cref="MidiStreamParser"/> 解析后经 <see cref="InputManager"/>
/// 以 <see cref="MidiEvent"/> 形式分发。
/// <para>
/// <b>平台说明</b>：不依赖任何 OS MIDI API；在 Linux 上可把 <c>/dev/snd/midiC*D*</c>
/// 或自行打开的 <c>/dev/snd/seq</c> 桥接流交给本类，在测试里可直接喂 <see cref="MemoryStream"/>。
/// </para>
/// </summary>
public sealed class MidiInputDevice : IDisposable
{
    private readonly Stream stream;
    private readonly InputManager manager;
    private readonly IWindow window;
    private readonly int deviceId;
    private readonly string name;
    private readonly Lock stateLock = new();
    private readonly Lock stopLock = new(); // 串行化 Stop/Dispose 的取消与释放流程
    private Thread cleanupDone; // 已执行过 取消/关流 清理流程的线程（避免并发 Stop 重复触发）
    private int streamDisposed; // 0/1：自有流只释放一次（StopCore 与 Dispose 共用）
    private Thread thread;
    private readonly MidiStreamParser parser = new();

    private volatile bool running;
    private int disposed; // 0/1，用 Interlocked 保证 Dispose 只执行一次（并发调用幂等）

    /// <summary>是否拥有并释放传入的流。</summary>
    public bool OwnsStream { get; init; } = true;

    /// <summary>
    /// 是否把 <c>Read</c> 返回 0 当作「暂无数据」而不是 EOF（默认 false）。
    /// 非阻塞设备节点/自定义流在无数据时会返回 0，此时应置 true，读取线程会短暂让出后继续轮询。
    /// 可定位流（CanSeek）即使为 false，也会在 Position &lt; Length 时按暂无数据处理。
    /// </summary>
    public bool ZeroReadMeansNoData { get; init; }

    /// <summary>
    /// 取消阻塞中的 <c>Read</c> 的回调（例如关闭管道写端、设置设备超时）。
    /// <para>
    /// <b>OwnsStream=false 时必须提供本回调</b>才能保证 <see cref="Stop"/>/<see cref="Dispose"/>
    /// 立即释放读取线程：本类不能 Dispose 调用方的流，若 Read 永久阻塞且无取消手段，
    /// 后台线程会保持存活（持有 <c>this</c>）直到流有数据或 EOF。
    /// </para>
    /// <para>
    /// OwnsStream=true 时关闭自有流是兜底手段，但**并非所有平台都能靠关闭流打断已阻塞的 Read**
    /// （Linux 上关闭 fd 不会中断阻塞中的 read 系统调用）；阻塞型流/设备节点仍应提供本回调。
    /// </para>
    /// </summary>
    public Action CancelRead { get; init; }

    public int DeviceId => deviceId;

    private bool IsDisposed => Volatile.Read(ref disposed) != 0;

    public string Name => name;

    public MidiInputDevice(Stream stream, InputManager manager, IWindow window = null, int deviceId = 0, string name = null)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        this.window = window;
        this.deviceId = deviceId;
        this.name = name ?? "MIDI";
    }

    /// <summary>开始后台读取线程（每次 Start 创建新线程，可在 Stop 后重新 Start）。</summary>
    public void Start()
    {
        lock (stateLock)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MidiInputDevice));
            // 以线程是否存活为准（旧的 running 标志可能在线程即将退出的窗口里仍为 true）；
            // 旧线程仍存活时不能另起线程（并发读同一 Stream），显式抛异常而不是静默不启动。
            if (thread != null && thread.IsAlive)
                throw new InvalidOperationException(
                    "上一次读取线程尚未退出（流被阻塞且无法取消），无法重新 Start；请提供 CancelRead 或等待线程退出。"
                );
            thread = null;
            running = true;
            thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = $"MidiInput[{name ?? "MIDI"}]",
            };
            thread.Start();
        }
    }

    /// <summary>
    /// 停止读取。可再次 <see cref="Start"/>；若读取正阻塞在 <c>Read</c> 上，
    /// 先调用 <see cref="CancelRead"/>，等待超时后直接关闭流以解除阻塞
    /// （此时流不可再用，之后 Start 会立即遇到 EOF 退出）。
    /// </summary>
    public void Stop()
    {
        Thread t;
        lock (stateLock)
        {
            running = false;
            t = thread;
        }
        if (t == null || Thread.CurrentThread == t)
            return;
        lock (stopLock)
        {
            StopCore(t);
        }
    }

    private void StopCore(Thread t)
    {
        if (ReferenceEquals(cleanupDone, t) || (!t.IsAlive && !ReferenceEquals(thread, t)))
            return; // 另一个调用者已清理过该线程
        cleanupDone = t;
        if (t.Join(300))
        {
            ClearThread(t);
            return;
        }
        try
        {
            CancelRead?.Invoke();
        }
        catch
        {
            // 忽略回调异常
        }
        if (t.Join(500))
        {
            ClearThread(t);
            return;
        }
        // 阻塞在 Read 里：只有本类拥有流时才关闭流来解除阻塞（OwnsStream=false 时
        // 流属于调用方，不能擅自 Dispose）；不拥有流时线程保持后台阻塞，等流自然有数据/EOF 退出。
        if (OwnsStream)
        {
            DisposeOwnedStream();
            t.Join(500);
        }
        // 只有线程确实退出才清空 thread；仍在阻塞时保留引用，Start 会因 IsAlive 拒绝再起
        // 第二个读取线程（避免两个线程并发读同一个 Stream）。
        ClearThread(t);
    }

    // 事件时间基准：进程内一次性确定（创建设备时记下 SDL 秒数对应的起点），
    // 之后一律用 Environment.TickCount64 单调递增推算，避免中途在两种时间源之间跳变。
    private static long timeBaseOffset;

    /// <summary>
    /// SDL 初始化/模块启动后由 InputModule 调用：把 MIDI 事件时间基准对齐到当前 SDL_GetTicks()，
    /// 使 MIDI 与 SDL 外设事件时间可比较（未调用时基准为 Environment.TickCount64）。
    /// </summary>
    private static int timeBaseSynced;

    internal static void SyncTimeBaseToSdl()
    {
        // 只同步一次：重复初始化/重新映射会让时间基准跳变甚至倒退
        if (Interlocked.CompareExchange(ref timeBaseSynced, 1, 0) != 0)
            return;
        try
        {
            ulong ticks = SDL3.SDL.GetTicks();
            if (ticks != 0)
                timeBaseOffset = (long)ticks - Environment.TickCount64;
        }
        catch
        {
            // SDL 不可用：保持 TickCount64 基准
        }
    }


    /// <summary>事件时间（毫秒）：与 SDL 手柄事件同一基准（SDL_GetTicks），且全程单调。</summary>
    private static TimeSpan NowTime() =>
        TimeSpan.FromMilliseconds(timeBaseOffset + Environment.TickCount64);

    private void ClearThread(Thread t)
    {
        lock (stateLock)
        {
            if (ReferenceEquals(thread, t) && !t.IsAlive)
                thread = null;
        }
    }

    private void Loop()
    {
        byte[] buffer = new byte[256];
        try
        {
            while (running && !IsDisposed)
            {
                int read;
                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);
                }
                catch
                {
                    break;
                }

                // 读取返回 0：可定位流还有剩余数据、或 ZeroReadMeansNoData（非阻塞设备节点）时
                // 只是「暂无数据」，短暂让出后继续轮询；否则按 Stream 契约视为 EOF。
                if (read == 0)
                {
                    // 暂无数据判定：
                    // - 可定位流：仅未到末尾时算暂无数据（普通文件读到末尾 = EOF）；
                    // - 非可定位 FileStream（设备节点/字符设备）NoData；普通文件 EOF 正常退出；
                    // - 其他非可定位流：ZeroReadMeansNoData 显式开启时算暂无数据，否则按 Stream 契约当 EOF。
                    bool noData = false;
                    if (!IsDisposed && running)
                    {
                        try
                        {
                            // 暂无数据仅由调用方显式声明（ZeroReadMeansNoData）或可定位流未到末尾决定；
                            // 不按 FileStream 长度猜设备节点（管道 EOF 时 Length 也为 0，会误判）。
                            noData = ZeroReadMeansNoData || (stream.CanSeek && stream.Position < stream.Length);
                        }
                        catch
                        {
                            // 外部（OwnsStream=false）关闭流后访问 Position/Length 会抛异常：直接退出线程
                            break;
                        }
                    }
                    if (noData)
                    {
                        Thread.Sleep(1);
                        continue;
                    }
                    break;
                }
                // 在派发前再检查一次 running，避免 Stop 之后仍投递旧数据。
                if (!running || IsDisposed || read < 0)
                    break;

                List<MidiMessage> messages;
                try
                {
                    messages = parser.Feed(buffer.AsSpan(0, read));
                }
                catch (Exception ex)
                {
                    // 解析异常不应拖垮后台线程（未处理异常会终止整个进程）
                    Log.Error($"[MidiInputDevice] parse failed: {ex.Message}", foldKey: "MidiInputDevice.Parse");
                    continue;
                }
                if (!running || IsDisposed)
                    break;
                foreach (var m in messages)
                {
                    // Stop 可能在分发过程中发生：逐条检查，避免停止后仍投递旧消息
                    if (!running || IsDisposed)
                        break;
                    try
                    {
                        var evt = MidiStreamParser.ToEvent(
                            window,
                            NowTime(),
                            deviceId,
                            name,
                            m
                        );
                        manager?.TryDispatch(evt);
                    }
                    catch (Exception ex)
                    {
                        // 订阅者/处理器抛异常：隔离掉这一条，避免输入线程崩溃
                        Log.Error($"[MidiInputDevice] dispatch failed: {ex.Message}", foldKey: "MidiInputDevice.Dispatch");
                    }
                }
            }
        }
        finally
        {
            // 只清自己这一代线程的状态：旧线程退出不能把新线程的 running 误置 false
            lock (stateLock)
            {
                if (ReferenceEquals(thread, Thread.CurrentThread))
                {
                    running = false;
                    thread = null;
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Stop();
        if (OwnsStream)
            DisposeOwnedStream();
    }

    /// <summary>只释放一次自有流（StopCore 与 Dispose 可能并发触发）。</summary>
    private void DisposeOwnedStream()
    {
        if (!OwnsStream)
            return;
        if (Interlocked.Exchange(ref streamDisposed, 1) != 0)
            return;
        try
        {
            stream.Dispose();
        }
        catch { }
    }
}
