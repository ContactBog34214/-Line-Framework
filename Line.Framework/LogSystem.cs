/*
 *本人技术不够，所以日志系统是AI写的
 *感谢DeepSeek的神秘代码
 */

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Line.Framework;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

// 单条日志消息
internal class LogEntry
{
    public LogLevel Level { get; }
    public string Message { get; }
    public DateTime Time { get; }

    /// <summary>
    /// 输出方括号里的前一半：<b>线程名优先，方法名兜底</b>。
    /// <para>
    /// 取值在 <see cref="Log.Enqueue"/> 里决定（必须在那条线程上取）：
    /// 产生日志的线程有名字就用它，否则用 <c>[CallerMemberName]</c> 的方法名。
    /// </para>
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// 这条日志代表了多少条重复（0 表示没有折叠）。
    /// <para>
    /// 单独存成字段而不是拼进 <see cref="Message"/>：控制台输出要给这段
    /// 后缀上<b>不同的颜色</b>，拼进字符串就只能整体一色。
    /// 显示位置是行尾：<c>... message (n)</c>。
    /// </para>
    /// </summary>
    public int RepeatCount { get; }

    /// <summary>
    /// 折叠分组键（null 时用 <see cref="Message"/>）。
    /// <para>
    /// <b>为什么需要它</b>：像「took 13ms / took 16ms / took 11ms」这种
    /// 内容里带变量的日志，逐字比较永远不相同，折叠就形同虚设。
    /// 调用方给一个稳定的键（例如去掉数字的那句话），这些日志就能合并。
    /// </para>
    /// </summary>
    public string FoldKey { get; }

    public LogEntry(LogLevel level, string message, string source)
        : this(level, message, source, DateTime.Now, 0, null) { }

    /// <summary>
    /// 带显式时间戳的构造器。
    /// <para>
    /// 折叠输出需要它：那条代表「过去 n 条」的日志必须打上
    /// <b>区间里最后一条的真实时间</b>，而不是结算发生的当下。
    /// </para>
    /// </summary>
    public LogEntry(LogLevel level, string message, string source, DateTime time)
        : this(level, message, source, time, 0, null) { }

    public LogEntry(
        LogLevel level,
        string message,
        string source,
        DateTime time,
        int repeatCount,
        string foldKey
    )
    {
        Level = level;
        Message = message;
        Time = time;
        Source = source;
        RepeatCount = repeatCount;
        FoldKey = foldKey ?? message;
    }

    /// <summary>折叠标记的文本形式（行尾）。</summary>
    public string RepeatSuffix => RepeatCount > 0 ? $" ({RepeatCount})" : string.Empty;

    /// <summary>
    /// 正文（带折叠后缀）。控制台输出用 <see cref="RepeatCount"/> 单独上色，
    /// 所以两边都以它为准。
    /// </summary>
    public string Body => Message + RepeatSuffix;

    // 格式化输出： [2025-04-08 14:30:21.123][Info] 玩家上线
    public override string ToString()
    {
        return $"[{Time:yyyy-MM-dd HH:mm:ss.fff}][{Source}/{Level}] {Body}";
    }
}

//Main
public static class Log
{
    private static readonly ConcurrentQueue<LogEntry> s_queue = new();
    private static readonly CancellationTokenSource s_cancelToken = new();
    private static readonly Task s_workerTask;

    // 配置选项（全部按 volatile / 原子读写，任意线程可并发修改与读取）
    private static volatile bool s_enableConsole = true;
    private static volatile string s_logFilePath = "logs/game.log";
    private static int s_minLevel = (int)LogLevel.Debug;
    private static volatile bool s_enableFileLog = true;
    private static long s_foldWindowTicks = TimeSpan.FromSeconds(3).Ticks;
    private static int s_enableFolding = 1;
    private static readonly Lock s_writeGate = new();
    private static int s_shutdown;

    // ---------- 重复日志折叠 ----------
    //
    // 目的：高频重复日志（例如每帧一条「Acquire 花了 13ms」）会把真正有用的
    // 信息挤出屏幕。规则：
    //
    //   1. 新日志若与**上一条**等级、来源、内容都相同，且距其不足
    //      FoldWindow，则不输出，转入折叠计数；
    //   2. 期间再来相同的日志继续累加；
    //   3. 窗口到期后输出一条，时间戳取**区间内最后一条**的时间，
    //      行尾附上 " (n)"；
    //   4. 折叠期间来了一条不同的日志，先把折叠中的结算掉再输出新的。
    //
    // 窗口锚点定在「区间第一条」而不是「最后一条」：后者在持续刷屏时
    // 永远不会到期，等于把一整类日志彻底静默掉 —— 那比刷屏更难查。
    // 现在持续刷屏会每 FoldWindow 结算一行，既能看出还在发生、也知道频率。
    //
    // 全部状态只在工作线程（单消费者）里读写，因此不加锁。

    /// <summary>是否启用重复日志折叠。</summary>
    public static bool EnableFolding
    {
        get => Volatile.Read(ref s_enableFolding) != 0;
        set => Volatile.Write(ref s_enableFolding, value ? 1 : 0);
    }

    /// <summary>
    /// 折叠窗口：连续相同的日志在这段时间内合并成一条。
    /// <para>
    /// 锚定在区间起点，因此持续刷屏时每 <see cref="FoldWindow"/> 输出一行。
    /// </para>
    /// </summary>
    public static TimeSpan FoldWindow
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref s_foldWindowTicks));
        set => Interlocked.Exchange(ref s_foldWindowTicks, value.Ticks);
    }

    /// <summary>
    /// 最后一条被处理（不管输出还是折叠）的原始日志，
    /// 「与上一条相同」就是跟它比。
    /// <para>
    /// 必须记原始条目而不是输出条目：结算后的输出带着 " (n)" 后缀，
    /// 拿它比较会导致「结算 → 无法匹配 → 正常输出 → 再折叠」的交替。
    /// </para>
    /// </summary>
    private static LogEntry s_lastRaw;

    /// <summary>正在折叠的区间代表（区间内的第一条原始日志）。</summary>
    private static LogEntry s_foldSeed;

    /// <summary>本轮折叠累计了多少条（不含已输出的第一条）。</summary>
    private static int s_foldCount;

    /// <summary>折叠区间内最后一条日志的时间 —— 结算时用它做时间戳。</summary>
    private static DateTime s_foldLastTime;

    /// <summary>
    /// 启用或禁用输出日志到文件
    /// </summary>
    /// <param name="enable"></param>
    public static void EnableFileLog(bool enable) => s_enableFileLog = enable;

    static Log()
    {
        // 启动后台线程处理日志队列
        s_workerTask = Task.Run(ProcessQueueAsync, s_cancelToken.Token);
        AppDomain.CurrentDomain.ProcessExit += (s, e) => Shutdown();
    }

    // 设置最小输出级别（例如只输出 Warning 以上）
    /// <summary>
    /// 最小记录级别
    /// </summary>
    /// <param name="日志等级"></param>
    public static void SetMinLevel(LogLevel level) => Volatile.Write(ref s_minLevel, (int)level);

    /// <summary>
    /// 当前配置下该级别是否会被输出。
    /// <para>
    /// 用于跳过「构造昂贵的诊断字符串」这类开销 ——
    /// 直接调 <c>Log.Debug</c> 也能过滤，但参数会先被拼出来。
    /// </para>
    /// </summary>
    public static bool IsEnabled(LogLevel level) => (int)level >= Volatile.Read(ref s_minLevel);

    // 设置是否输出到控制台
    /// <summary>
    /// 启用或禁用输出日志到控制台
    /// </summary>
    /// <param name="enable"></param>
    public static void EnableConsole(bool enable) => s_enableConsole = enable;

    // 设置日志文件路径（使用前确保目录存在）
    /// <summary>
    /// 设置输出日志文件路径
    /// </summary>
    /// <param name="文件路径"></param>
    public static void SetLogFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            s_enableFileLog = false;
            return;
        }
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        s_logFilePath = filePath;
        s_enableFileLog = true;
    }

    // ---------- 公开的日志 API ----------
    //
    // foldKey：折叠分组键。日志内容里带变量（耗时、计数、尺寸…）时，
    // 逐字比较永远不相同，折叠就会失效 —— 这时传一个去掉变量的稳定键。
    // 不传则用消息本身比较（适用于内容固定的日志）。

    /// <summary>
    /// 输出调试信息
    /// </summary>
    /// <param name="信息"></param>
    /// <param name="调用者"></param>
    /// <param name="foldKey">折叠分组键；为 null 时用消息本身。</param>
    public static void Debug(
        object msg,
        [CallerMemberName] string member = "",
        string foldKey = null
    ) => Enqueue(LogLevel.Debug, $"{msg}", member, foldKey);

    /// <summary>
    /// 输出信息
    /// </summary>
    /// <param name="信息"></param>
    /// <param name="调用者"></param>
    /// <param name="foldKey">折叠分组键；为 null 时用消息本身。</param>
    public static void Info(object msg, [CallerMemberName] string member = "", string foldKey = null) =>
        Enqueue(LogLevel.Info, $"{msg}", member, foldKey);

    /// <summary>
    /// 输出警告
    /// </summary>
    /// <param name="信息"></param>
    /// <param name="调用者"></param>
    /// <param name="foldKey">折叠分组键；为 null 时用消息本身。</param>
    public static void Warning(
        object msg,
        [CallerMemberName] string member = "",
        string foldKey = null
    ) => Enqueue(LogLevel.Warning, $"{msg}", member, foldKey);

    /// <summary>
    /// 输出错误
    /// </summary>
    /// <param name="信息"></param>
    /// <param name="调用者"></param>
    /// <param name="foldKey">折叠分组键；为 null 时用消息本身。</param>
    public static void Error(
        object msg,
        [CallerMemberName] string member = "",
        string foldKey = null
    ) => Enqueue(LogLevel.Error, $"{msg}", member, foldKey);

    private static void Enqueue(LogLevel level, string msg, string source, string foldKey = null)
    {
        if ((int)level < Volatile.Read(ref s_minLevel))
            return; // 低于设定级别直接丢弃

        // 必须在<b>这里</b>解析来源，不能等到消费者线程再算：那条线程是日志
        // 工作线程，跟产生这条日志的线程根本不是同一条。
        s_queue.Enqueue(
            new LogEntry(level, msg, ResolveSource(source), DateTime.Now, 0, foldKey)
        );
    }

    // ---------- 线程名 ----------
    //
    // 目标：括号里尽可能显示「哪条线程」，只有实在不知道时才退回方法名。

    /// <summary>
    /// 线程 ID → 显示名。用登记表而不是只读 <see cref="Thread.Name"/>，原因是：
    /// <c>Task.Factory.StartNew(..., LongRunning)</c> 起的线程已经被运行时
    /// 命名成 ".NET Long Running Task"，而 <c>Thread.Name</c> <b>只允许赋值一次</b>，
    /// 想改成自己的名字会抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    private static readonly ConcurrentDictionary<int, string> s_threadNames = new();

    /// <summary>
    /// 给<b>当前线程</b>登记一个显示名（日志里优先用它）。
    /// <para>
    /// 框架内部由 <c>AppThread</c> 在自己启动时调用；使用方给自己的线程起名
    /// 也可以直接调它，比 <c>Thread.Name</c> 更可靠（不受上面那条限制）。
    /// </para>
    /// </summary>
    public static void BindCurrentThread(string name)
    {
        if (string.IsNullOrEmpty(name))
            return;

        s_threadNames[Environment.CurrentManagedThreadId] = name;
    }

    /// <summary>取消当前线程的登记（线程退出前调用，避免 ID 复用后串名）。</summary>
    public static void UnbindCurrentThread() =>
        s_threadNames.TryRemove(Environment.CurrentManagedThreadId, out _);

    /// <summary>
    /// 切换当前线程的显示名，返回切换前的名字（可能为 <c>null</c>）。
    /// <para>
    /// 给<b>一条 OS 线程上轮流跑多个逻辑线程</b>的场景用（串行/单线程模式）：
    /// 那种情况下所有逻辑线程共用同一条 OS 线程，而登记表是按线程 ID 索引的 ——
    /// 谁最后登记，整条线程的日志就都变成谁的名字。所以要在派发前后
    /// 「换上 → 干活 → 换回」，像作用域一样。
    /// </para>
    /// <para>
    /// 传 <c>null</c>/空串表示清除当前登记。
    /// </para>
    /// </summary>
    public static string SwapThreadName(string name)
    {
        int id = Environment.CurrentManagedThreadId;
        s_threadNames.TryGetValue(id, out var previous);

        if (string.IsNullOrEmpty(name))
            s_threadNames.TryRemove(id, out _);
        else
            s_threadNames[id] = name;

        return previous;
    }

    /// <summary>
    /// 运行时给线程起的通用名字 —— 对所有同类线程都相同，没有区分度，
    /// 一律当作「没有名字」。包括 ".NET Long Running Task"、".NET TP Worker" 等。
    /// </summary>
    private static bool IsRuntimeDefaultThreadName(string name) =>
        name.StartsWith(".NET ", StringComparison.Ordinal);

    /// <summary>决定括号里的前半部分：登记名 → OS 线程名 → 调用方方法名。</summary>
    private static string ResolveSource(string member)
    {
        // ① 显式登记（框架的 AppThread 都走这条）。
        if (s_threadNames.TryGetValue(Environment.CurrentManagedThreadId, out var bound))
            return bound;

        // ② OS 线程名，但跳过运行时给的通用名。
        var threadName = Thread.CurrentThread.Name;
        if (!string.IsNullOrEmpty(threadName) && !IsRuntimeDefaultThreadName(threadName))
            return threadName;

        // ③ 兜底：调用方方法名（[CallerMemberName]）。
        return member;
    }

    /// <summary>
    /// 两条日志是否属于「同一条」。
    /// <para>
    /// 除等级与<b>折叠键</b>外也比来源：不同模块打出同一句话时折叠成一条会丢信息。
    /// </para>
    /// </summary>
    private static bool IsSame(LogEntry a, LogEntry b) =>
        a != null
        && b != null
        && a.Level == b.Level
        && string.Equals(a.Source, b.Source, StringComparison.Ordinal)
        && string.Equals(a.FoldKey, b.FoldKey, StringComparison.Ordinal);

    // 异步处理队列
    private static async Task ProcessQueueAsync()
    {
        while (!s_cancelToken.Token.IsCancellationRequested)
        {
            // 等待有消息，避免空转CPU
            while (s_queue.TryDequeue(out var entry))
                ProcessEntry(entry);

            // 折叠窗口可能在没有新日志的情况下到期，必须主动检查 ——
            // 否则「最后一次刷屏」会永远不结算。
            FlushFoldIfExpired();

            await Task.Delay(50); // 无消息时短暂休眠
        }

        // 退出前把剩余日志处理完
        while (s_queue.TryDequeue(out var entry))
            ProcessEntry(entry);
        FlushFold();
    }

    /// <summary>
    /// 处理一条日志：折叠 / 结算 / 直接输出，三选一。
    /// </summary>
    private static void ProcessEntry(LogEntry entry)
    {
        if (!EnableFolding)
        {
            WriteNow(entry);
            s_lastRaw = entry;
            return;
        }

        // 它要和「上一条」比，所以先取快照 —— 下面的分支会改写 s_lastRaw。
        var previous = s_lastRaw;

        // ① 正在折叠，且这条属于同一组 → 继续累加，不输出。
        if (s_foldCount > 0 && IsSame(s_foldSeed, entry))
        {
            s_foldCount++;
            s_foldLastTime = entry.Time;
            s_lastRaw = entry;

            // 窗口锚在区间起点，持续刷屏也能定期结算。
            FlushFoldIfExpired();
            return;
        }

        // ② 折叠中但内容不同 → 先把攒着的结算掉（这就是「输出新日志前先折叠」）。
        if (s_foldCount > 0)
            FlushFold();

        // ③ 与上一条相同且间隔够近 → 开始新的一轮折叠（本条不输出）。
        if (
            previous != null
            && IsSame(previous, entry)
            && entry.Time - previous.Time < FoldWindow
        )
        {
            s_foldSeed = entry;
            s_foldCount = 1;
            s_foldLastTime = entry.Time;
            s_lastRaw = entry;
            return;
        }

        // ④ 正常输出
        WriteNow(entry);
        s_lastRaw = entry;
    }

    /// <summary>
    /// 折叠窗口到期则结算。
    /// </summary>
    private static void FlushFoldIfExpired()
    {
        if (s_foldCount <= 0)
            return;

        // 锚点是区间第一条：持续刷屏时也能周期性输出，
        // 避免「一直在发生」变成「一条都看不到」。
        if (DateTime.Now - s_foldSeed.Time < FoldWindow)
            return;

        FlushFold();
    }

    /// <summary>
    /// 立即结算折叠中的日志：输出 <c>原文 (n)</c>，时间取区间内最后一条。
    /// </summary>
    private static void FlushFold()
    {
        if (s_foldCount <= 0)
        {
            s_foldSeed = null;
            return;
        }

        var seed = s_foldSeed;
        var folded = new LogEntry(
            seed.Level,
            seed.Message,
            seed.Source,
            s_foldLastTime,
            s_foldCount,
            seed.FoldKey
        );

        WriteNow(folded);

        // s_lastRaw 保持指向原始条目（由 ProcessEntry 维护），
        // 这里不能把它改成带 " (n)" 后缀的输出，否则后续比较会失配。
        s_foldSeed = null;
        s_foldCount = 0;
    }

    private static void WriteNow(LogEntry entry)
    {
        WriteToConsole(entry);
        // 文件写入同步完成：折叠之后日志量已经很低，
        // 保持严格顺序比追求吞吐更重要。
        WriteToFile(entry);
    }

    /// <summary>
    /// 折叠标记（行尾 <c>(n)</c>）的颜色。
    /// <para>
    /// 刻意不随等级变化：折叠本身就是要「一眼看出这行不是原始条目」，
    /// 用固定色（青色）和正文的级别色区分开最直观。
    /// </para>
    /// </summary>
    private static ConsoleColor FoldSuffixColor { get; set; } = ConsoleColor.Cyan;

    private static void WriteToConsole(LogEntry entry)
    {
        if (!s_enableConsole)
            return;

        lock (s_writeGate)
        {
            var originalColor = Console.ForegroundColor;
        var levelColor = entry.Level switch
        {
            LogLevel.Warning => ConsoleColor.Yellow,
            LogLevel.Error => ConsoleColor.Red,
            LogLevel.Debug => ConsoleColor.Gray,
            _ => ConsoleColor.White,
        };

        try
        {
            // 逐段写而不是 WriteLine(entry)：折叠标记要单独上色，
            // 就必须把一行拆成多次 Write。
            Console.ForegroundColor = levelColor;
            Console.Write($"[{entry.Time:yyyy-MM-dd HH:mm:ss.fff}][{entry.Source}/{entry.Level}] ");
            Console.Write(entry.Message);

            if (entry.RepeatCount > 0)
            {
                Console.ForegroundColor = FoldSuffixColor;
                Console.Write(entry.RepeatSuffix);

                // 下一行还要用级别色，这里换回去（WriteLine 只负责换行）。
                Console.ForegroundColor = levelColor;
            }

            Console.WriteLine();
        }
        finally
        {
            // 用 finally：控制台 I/O 抛异常时也必须还原颜色，
            // 否则整个终端会一直停在黄色/青色。
            Console.ForegroundColor = originalColor;
        }
        }
    }

    private static void WriteToFile(LogEntry entry)
    {
        if (!s_enableFileLog || string.IsNullOrEmpty(s_logFilePath))
            return;
        try
        {
            lock (s_writeGate)
                File.AppendAllText(s_logFilePath, entry + Environment.NewLine);
        }
        catch (Exception ex)
        {
            // 这里不要再写日志，避免死循环，直接输出到控制台错误
            Console.WriteLine($"failed to write log file: {ex.Message}");
        }
    }

    // 关闭日志系统（程序退出时调用）
    /// <summary>
    /// 关闭日志系统
    /// </summary>
    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref s_shutdown, 1) != 0)
            return;

        try
        {
            s_cancelToken.Cancel();
            try
            {
                s_workerTask?.Wait(2000);
            }
            catch { }
        }
        catch (ObjectDisposedException) { }
    }
}
