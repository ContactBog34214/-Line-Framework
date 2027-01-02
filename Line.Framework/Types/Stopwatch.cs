using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Types;

/// <summary>
/// 高精度、可暂停、可变速、可跳转的计时器。
/// <para>
/// <b>底层用 QPC 时间戳</b>（<c>System.Diagnostics.Stopwatch.GetTimestamp</c>），
/// 对外一律以 <see cref="TimeSpan"/> 表达 —— 内部只存「锚点 + 累计」，不做逐帧累加，
/// 所以长时间运行的漂移不会累积。
/// </para>
/// <para>
/// <b>模型</b>：<c>Elapsed = _base + (now - _anchor) * _speed</c>。
/// 每次暂停、改变倍速、跳转时先把「旧倍速下已经流逝的部分」折算进 <c>_base</c>
/// （称为「落锚」），然后重置锚点。这样任意时刻只有一次乘法，
/// 也不会因为改了倍速而让已经过去的时间被重新缩放。
/// </para>
/// <para>
/// <b>线程安全</b>：全部状态由一把锁保护。跨线程读 <see cref="Elapsed"/> 是安全的，
/// 但不是无锁 —— <c>TimeSpan + 倍速 + 锚点</c> 这组状态没法用单个原子操作维护，
/// 用 <c>Interlocked</c> 拼凑只会让不变量更难保证。实测每次读约几十纳秒，
/// 每帧读几次的开销可以忽略。
/// </para>
/// <para>
/// ⚠️ <b>命名冲突</b>：本类型与 <c>System.Diagnostics.Stopwatch</c> 同名。
/// 同时 <c>using System.Diagnostics;</c> 与本命名空间的文件必须给系统那个起别名，
/// 否则 CS0104。本仓库内已知涉及：<c>Line.Framework/IO/WindowType.cs</c>、
/// <c>SimpleGame/Program.cs</c>。
/// </para>
/// </summary>
public sealed class Stopwatch
{
    /// <summary>
    /// QPC 时间戳单位 → <see cref="TimeSpan"/> tick（100ns）的换算系数。
    /// <para>
    /// 用 <see cref="TimeSpan.TicksPerSecond"/> 而不是手写 1e7，
    /// 避免两处常量漂移。换算必须走 <c>double</c>：
    /// Linux 上 QPC 是纳秒级（Frequency = 1e9），
    /// 直接乘 1e7 在几百秒后就会溢出 <c>long</c>。
    /// </para>
    /// </summary>
    private static readonly double TicksPerTimestamp =
        TimeSpan.TicksPerSecond / (double)System.Diagnostics.Stopwatch.Frequency;

    private readonly Lock _gate = new();

    /// <summary>当前锚点之前已经累计的时长（已按当时的倍速折算）。</summary>
    private TimeSpan _base = TimeSpan.Zero;

    /// <summary>当前锚点的 QPC 时间戳。仅在 <see cref="_running"/> 为真时有意义。</summary>
    private long _anchor;

    private bool _running;

    /// <summary>倍速。</summary>
    private double _speed = 1.0;

    /// <summary>
    /// 创建一个处于运行状态、倍速为 1 的计时器。
    /// </summary>
    public static Stopwatch StartNew()
    {
        var sw = new Stopwatch();
        sw.Start();
        return sw;
    }

    /// <summary>是否正在走时。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _running;
        }
    }

    /// <summary>是否已暂停（等价于 <c>!IsRunning</c>）。</summary>
    public bool IsPaused => !IsRunning;

    /// <summary>
    /// 倍速。<b>1 为实时；0 等价于冻结（但仍是「运行中」）；负数允许倒流。</b>
    /// <para>
    /// 赋值时会先把旧倍速下已经流逝的部分落锚，所以「加速 2 倍跑 1 秒再改回 1 倍」
    /// 得到的是 2 秒，而不是把前面的 2 秒重新按 1 倍算成 1 秒。
    /// </para>
    /// <para>
    /// 负数用于回放 / 倒带；此时 <see cref="Elapsed"/> 允许为负，不做钳制 ——
    /// 计时器不该替调用方决定「时间不能倒退」。
    /// </para>
    /// </summary>
    public double Speed
    {
        get
        {
            lock (_gate)
                return _speed;
        }
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    Boxer.Box(value),
                    "Speed must be a finite number."
                );

            lock (_gate)
            {
                Anchor();
                _speed = value;
            }
        }
    }

    /// <summary>
    /// 从创建/重置/上次暂停以来经过的时长（已应用倍速）。
    /// <para>
    /// 这是唯一的时间出口：所有其它时间相关成员都应基于它派生，
    /// 不要在别处再算一遍 <c>GetTimestamp</c>，否则两处会因为读取时刻不同而互相对不上。
    /// </para>
    /// </summary>
    public TimeSpan Elapsed
    {
        get
        {
            lock (_gate)
            {
                if (!_running)
                    return _base;

                double ticks = (System.Diagnostics.Stopwatch.GetTimestamp() - _anchor)
                    * TicksPerTimestamp
                    * _speed;

                // 就近取整而不是截断：截断会在每次落锚时丢不到 1 tick 的零头，
                // 而落锚是频繁发生的（暂停、改倍速、跳转），累起来会肉眼可见。
                return _base + TimeSpan.FromTicks((long)Math.Round(ticks));
            }
        }
    }

    /// <summary><see cref="Elapsed"/> 的 tick 数（1 tick = 100ns）。</summary>
    public long ElapsedTicks => Elapsed.Ticks;

    /// <summary><see cref="Elapsed"/> 的总秒数。</summary>
    public double ElapsedSeconds => Elapsed.TotalSeconds;

    /// <summary>
    /// 开始（或从暂停中恢复）。已在运行时无操作 —— <b>不会重置锚点</b>，
    /// 所以重复调用不会吞掉已流逝的时间。
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_running)
                return;

            _anchor = System.Diagnostics.Stopwatch.GetTimestamp();
            _running = true;
        }
    }

    /// <summary>
    /// 暂停。暂停期间 <see cref="Elapsed"/> 冻结，且读取没有换算开销。
    /// 已暂停时无操作（幂等）。
    /// </summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (!_running)
                return;

            Anchor();
            _running = false;
        }
    }

    /// <summary>
    /// 清零并暂停，<b>同时把倍速恢复为 1</b>。
    /// <para>
    /// 倍速一起重置是有意的：<c>Reset</c> 的语义是「回到初始状态」，
    /// 留下倍速会让「重置后还是 2 倍速」这种隐性状态流传到下一次使用。
    /// 只想清零保留倍速请用 <see cref="Seek"/>。
    /// </para>
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _base = TimeSpan.Zero;
            _running = false;
            _speed = 1.0;
        }
    }

    /// <summary>等价于 <see cref="Reset"/> + <see cref="Start"/>。</summary>
    public void Restart()
    {
        Reset();
        Start();
    }

    /// <summary>
    /// 跳转到指定时刻（暂停中与运行中都可用）。
    /// <para>
    /// 运行中跳转不会打断走时：落锚到目标值后立即以当前时刻为新锚点继续。
    /// 这是「seek」而不是「从头跑到那里」—— 副作用（事件、回调）不会被补发，
    /// 调用方若需要补发必须自己做。
    /// </para>
    /// </summary>
    /// <param name="value">目标时长，允许为负（配合负倍速做倒带）。</param>
    public void Seek(TimeSpan value)
    {
        lock (_gate)
        {
            _base = value;

            if (_running)
                _anchor = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// 在当前值上叠加一个偏移（<c>Seek(Elapsed + delta)</c> 的原子版本）。
    /// <para>
    /// 不要用 <c>sw.Seek(sw.Elapsed + delta)</c> 代替：那是两次加锁，
    /// 中间可能被别的线程插入一次 <see cref="Pause"/>，得到的时间就不是你期望的那个。
    /// </para>
    /// </summary>
    public void Advance(TimeSpan delta)
    {
        lock (_gate)
        {
            // 只动 _base，<b>不要重设 _anchor</b>：
            // _anchor 到此刻的那段时长还没折算进 _base，
            // 重设锚点会把这段时间直接丢掉。
            _base = _base + delta;
        }
    }

    /// <summary>
    /// 落锚：把「从锚点到此刻、按当前倍速流逝的时长」折算进 <see cref="_base"/>，
    /// 并把锚点移到此刻。调用方必须已持有 <see cref="_gate"/>。
    /// </summary>
    private void Anchor()
    {
        if (!_running)
            return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();

        _base += TimeSpan.FromTicks(
            (long)Math.Round((now - _anchor) * TicksPerTimestamp * _speed)
        );

        _anchor = now;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        lock (_gate)
        {
            string state = _running ? "Running" : "Paused";
            return $"{Elapsed} ({state}, x{_speed})";
        }
    }
}
