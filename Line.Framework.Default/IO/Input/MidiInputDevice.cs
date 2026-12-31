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
    private readonly string eventWindowFallback;
    private readonly Thread thread;
    private readonly MidiStreamParser parser = new();

    private volatile bool running;
    private volatile bool disposed;

    /// <summary>是否拥有并释放传入的流。</summary>
    public bool OwnsStream { get; init; } = true;

    public int DeviceId => deviceId;

    public string Name => name;

    public MidiInputDevice(Stream stream, InputManager manager, IWindow window = null, int deviceId = 0, string name = null)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        this.window = window;
        this.deviceId = deviceId;
        this.name = name ?? "MIDI";
        thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = $"MidiInput[{name ?? "MIDI"}]",
        };
    }

    /// <summary>开始后台读取线程。</summary>
    public void Start()
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(MidiInputDevice));
        if (running)
            return;
        running = true;
        thread.Start();
    }

    /// <summary>停止读取（可再次 Start）。</summary>
    public void Stop()
    {
        running = false;
        if (thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(500);
    }

    private void Loop()
    {
        byte[] buffer = new byte[256];
        while (running && !disposed)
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

            if (read <= 0)
            {
                // 流暂时没有数据：短睡避免忙等；流结束（CanSeek 且到末尾）则退出
                if (stream.CanSeek && stream.Position >= stream.Length)
                    break;
                Thread.Sleep(5);
                continue;
            }

            var messages = parser.Feed(buffer.AsSpan(0, read));
            foreach (var m in messages)
            {
                var evt = MidiStreamParser.ToEvent(
                    window,
                    TimeSpan.FromMilliseconds(Environment.TickCount64),
                    deviceId,
                    name,
                    m
                );
                manager?.TryDispatch(evt);
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        running = false;
        if (thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(500);
        if (OwnsStream)
        {
            try { stream.Dispose(); } catch { }
        }
    }
}
