using System.Diagnostics;
using System.Globalization;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.UI;

namespace SimpleGame;

/// <summary>
/// 启动期性能测试。启动选项：
/// <list type="bullet">
/// <item><c>--perfTest</c> / <c>--perfTest=秒数</c>：启动后先热身，再统计并输出性能报告，最后自动关窗退出。</item>
/// <item><c>--perfWarmup=秒数</c>：热身时长（默认 2s）。</item>
/// </list>
/// <para>
/// 输出三组原始周期（单位 ms）：
/// <list type="bullet">
/// <item><b>render frame</b>：<c>ui.OnRender</c> 的 dt，即每帧渲染的实际周期；</item>
/// <item><b>render tick</b>：渲染线程每轮 <c>Do</c> 的完成间隔；</item>
/// <item><b>update tick</b>：更新线程每轮 <c>Do</c> 的完成间隔。</item>
/// </list>
/// 并把 render frame 周期与目标周期 T=1000/FramePerSecond 的分布特征打出来 ——
/// 帧率上限墙（旧 bug：单帧耗时落在 (T, 2T) 时被压到 1/(2T)）会表现为
/// <b>p50 贴住 2T</b>；修复后 p50 会贴近实际单帧耗时。
/// </para>
/// </summary>
internal static class PerfTest
{
    private const int MaxSamples = 500_000;

    private static bool enabled;
    private static double warmupSec = 2.0;
    private static double measureSec = 8.0;

    private static readonly object gate = new();
    private static readonly List<double> renderFrameMs = new();
    private static readonly List<double> renderTickMs = new();
    private static readonly List<double> updateTickMs = new();
    private static volatile bool collecting;

    private static double targetFps;
    private static double targetIntervalMs;
    private static Action closeAction;

    public static bool Enabled => enabled;

    /// <summary>解析启动选项；在创建应用前调用。</summary>
    public static void Configure(string[] args)
    {
        double measure = 8.0;
        double warmup = 2.0;

        foreach (var arg in args)
        {
            if (arg == "--perfTest")
            {
                enabled = true;
                continue;
            }

            const string measurePrefix = "--perfTest=";
            if (arg.StartsWith(measurePrefix, StringComparison.Ordinal))
            {
                // 固定用不变文化：逗号小数点的 locale 下 "3.5" 会被当成 35。
                if (
                    double.TryParse(
                        arg[measurePrefix.Length..],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double secs
                    )
                    && secs > 0
                )
                {
                    enabled = true;
                    measure = secs;
                }
                continue;
            }

            const string warmupPrefix = "--perfWarmup=";
            if (arg.StartsWith(warmupPrefix, StringComparison.Ordinal))
            {
                if (
                    double.TryParse(
                        arg[warmupPrefix.Length..],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double secs
                    )
                    && secs >= 0
                )
                    warmup = secs;
            }
        }

        measureSec = measure;
        warmupSec = warmup;
    }

    /// <summary>挂上采样钩子并启动测量线程。未启用时直接返回。</summary>
    public static void Attach(
        AppThread renderThread,
        AppThread updateThread,
        UIModule ui,
        double framePerSecond,
        Action onFinished
    )
    {
        if (!enabled)
            return;

        targetFps = framePerSecond;
        targetIntervalMs = framePerSecond > 0 ? 1000.0 / framePerSecond : 0;
        closeAction = onFinished;

        if (ui != null)
            ui.OnRender += OnRenderFrame;
        if (renderThread != null)
            renderThread.OnDone += OnRenderTick;
        if (updateThread != null)
            updateThread.OnDone += OnUpdateTick;

        Log.Info(
            $"[PerfTest] enabled: warmup={warmupSec:0.##}s measure={measureSec:0.##}s "
                + $"target={framePerSecond:0.#}fps (T={targetIntervalMs:0.###}ms)"
        );

        _ = Task.Run(RunAsync);
    }

    private static void OnRenderFrame(double dtMs)
    {
        if (!collecting)
            return;
        lock (gate)
        {
            if (renderFrameMs.Count < MaxSamples)
                renderFrameMs.Add(dtMs);
        }
    }

    private static void OnRenderTick(TimeSpan span)
    {
        if (!collecting)
            return;
        lock (gate)
        {
            if (renderTickMs.Count < MaxSamples)
                renderTickMs.Add(span.TotalMilliseconds);
        }
    }

    private static void OnUpdateTick(TimeSpan span)
    {
        if (!collecting)
            return;
        lock (gate)
        {
            if (updateTickMs.Count < MaxSamples)
                updateTickMs.Add(span.TotalMilliseconds);
        }
    }

    private static async Task RunAsync()
    {
        Log.Info($"[PerfTest] warmup {warmupSec:0.##}s ...");
        await Task.Delay(TimeSpan.FromSeconds(warmupSec));

        lock (gate)
        {
            renderFrameMs.Clear();
            renderTickMs.Clear();
            updateTickMs.Clear();
        }

        var sw = Stopwatch.StartNew();
        collecting = true;
        Log.Info($"[PerfTest] measuring {measureSec:0.##}s ...");

        double lastReport = 0;
        while (sw.Elapsed.TotalSeconds < measureSec)
        {
            await Task.Delay(200);
            double t = sw.Elapsed.TotalSeconds;

            if (t - lastReport >= 1.0)
            {
                lastReport = t;
                int frames;
                lock (gate)
                    frames = renderFrameMs.Count;
                Log.Info($"[PerfTest] t={t:0.0}s frames={frames} fps={frames / t:0.0}");
            }
        }

        double elapsed = sw.Elapsed.TotalSeconds;
        collecting = false;

        Report(elapsed);
        closeAction?.Invoke();
    }

    private static void Report(double elapsedSec)
    {
        double[] frames;
        double[] renderTicks;
        double[] updateTicks;
        lock (gate)
        {
            frames = [.. renderFrameMs];
            renderTicks = [.. renderTickMs];
            updateTicks = [.. updateTickMs];
        }

        Log.Info("[PerfTest] ================= Result =================");
        Log.Info(
            $"[PerfTest] duration={elapsedSec:0.00}s  target={targetFps:0.#}fps "
                + $"(T={targetIntervalMs:0.###}ms)"
        );

        // 达到采样上限后回调就不再记录：后面的报告不能把「被截断的样本数 / 完整时长」
        // 当作真实速率，否则 FPS 看上去偏低。
        bool anyTruncated =
            frames.Length >= MaxSamples
            || renderTicks.Length >= MaxSamples
            || updateTicks.Length >= MaxSamples;
        if (anyTruncated)
        {
            Log.Info(
                $"[PerfTest] NOTE: sample cap reached (MaxSamples={MaxSamples}) — "
                    + "rates are capped-count / full duration (underestimate) and "
                    + "percentiles cover only the capped samples."
            );
        }

        LogSeries("render frame (ui.OnRender dt)", frames, elapsedSec, "frames");
        LogSeries("render tick (thread Do interval)", renderTicks, elapsedSec, "ticks");
        LogSeries("update tick (thread Do interval)", updateTicks, elapsedSec, "ticks");

        // 上限墙判据：旧 bug 下会被压到 2T 附近（目标 960 → 480）。
        if (frames.Length > 0 && targetIntervalMs > 0)
        {
            var s = Stats(frames);
            double ratio = s.p50 / targetIntervalMs;
            int bandCount = 0;
            int spikeCount = 0;
            foreach (double v in frames)
            {
                if (v >= targetIntervalMs * 1.5 && v <= targetIntervalMs * 2.2)
                    bandCount++;
                if (v > targetIntervalMs * 2.2)
                    spikeCount++;
            }

            double bandPct = bandCount * 100.0 / frames.Length;
            double spikePct = spikeCount * 100.0 / frames.Length;
            Log.Info(
                $"[PerfTest] wall check: p50/T={ratio:0.000}  "
                    + $"in[1.5T,2.2T]={bandPct:0.0}%  >2.2T={spikePct:0.0}%  "
                    + $"achieved={s.n / elapsedSec:0.0}fps"
            );

            bool stillWall = ratio is >= 1.5 and <= 2.2 && bandPct >= 50.0;
            Log.Info(
                stillWall
                    ? "[PerfTest] => HALF-RATE WALL STILL PRESENT (周期集中在 2T 附近)"
                    : "[PerfTest] => no half-rate wall (周期不再集中在 2T)"
            );
        }

        Log.Info("[PerfTest] ==========================================");
    }

    private static void LogSeries(string name, double[] values, double elapsedSec, string unit)
    {
        if (values.Length == 0)
        {
            Log.Info($"[PerfTest] {name}: no samples");
            return;
        }

        var s = Stats(values);
        Log.Info(
            $"[PerfTest] {name}: n={s.n} ({s.n / elapsedSec:0.0}/s) "
                + $"mean={s.mean:0.000} p50={s.p50:0.000} p90={s.p90:0.000} "
                + $"p99={s.p99:0.000} max={s.max:0.000} min={s.min:0.000} ms"
        );
    }

    private readonly record struct SeriesStats(
        int n,
        double mean,
        double min,
        double p50,
        double p90,
        double p99,
        double max
    );

    private static SeriesStats Stats(double[] values)
    {
        var copy = (double[])values.Clone();
        Array.Sort(copy);

        double sum = 0;
        foreach (double v in copy)
            sum += v;

        static double At(double[] a, double p) =>
            a[Math.Clamp((int)(p * (a.Length - 1) + 0.5), 0, a.Length - 1)];

        return new SeriesStats(
            copy.Length,
            sum / copy.Length,
            copy[0],
            At(copy, 0.50),
            At(copy, 0.90),
            At(copy, 0.99),
            copy[^1]
        );
    }
}
