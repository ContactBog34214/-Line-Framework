using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// FFmpeg 后端的播放实例：一个 ffmpeg 子进程顺序解码成 RGBA8 原始帧，
/// 逐帧读进 <see cref="VideoInstanceBase"/> 提供的池化缓冲（不经二次拷贝）。
/// <para>
/// 定位策略由基类决定（命中窗口不动解码器 / 小范围向前丢帧 / 其余重启子进程），
/// 这里只负责「拉起子进程并解码」。
/// </para>
/// </summary>
public sealed class FfmpegVideoInstance : VideoInstanceBase
{
    private static readonly Regex PtsTimeRegex = new(@"pts_time:\s*([-+0-9.eE]+)", RegexOptions.Compiled);

    private readonly string path;

    /// <summary>子进程字段的互斥：worker 线程启动子进程，Dispose 会从别的线程打断（杀进程）。</summary>
    private readonly object procGate = new();

    /// <summary>已请求释放（Dispose）：之后 worker 不许再拉起新的子进程。</summary>
    private bool stopping;

    private Process process;
    private Stream stdout;
    private BlockingCollection<double> stderrTimestamps;
    private long decodedIndex;
    private long seekStartFrame;

    internal FfmpegVideoInstance(IVideoChannel channel, string path, VideoInstanceOptions options)
        : base(channel, options)
    {
        this.path = path;
        StartWorker();
    }

    protected override void ResetCore() => StartProcess(TimeSpan.Zero);

    protected override void SeekCore(TimeSpan position) => StartProcess(position < TimeSpan.Zero ? TimeSpan.Zero : position);

    protected override bool TryDecodeFrame(byte[] destination, out TimeSpan time, out long index)
    {
        time = TimeSpan.Zero;
        index = 0;
        // 本地快照：Dispose/Seek 会从别的线程把字段置空并 kill 进程（InterruptCore），
        // 直接读字段会在置空瞬间拿到 null。
        var proc = process;
        var outStream = stdout;
        if (proc == null || outStream == null)
            return false;

        int total = 0;
        int frameBytes = destination.Length;
        while (total < frameBytes)
        {
            int read;
            try
            {
                read = outStream.Read(destination, total, frameBytes - total);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
            {
                // 管道被关掉（子进程被杀/退出）
                return false;
            }
            if (read <= 0)
            {
                // EOF（含不完整尾帧）是终态：直接收掉子进程，后续调用立即返回 false
                int code = 0;
                try
                {
                    if (proc.HasExited)
                        code = proc.ExitCode;
                }
                catch
                {
                    // 进程可能已退出
                }
                KillProcess();
                if (code != 0)
                    Log.Warning($"[FfmpegVideoInstance] ffmpeg exited (exit={code}): end of stream or decode failed.");
                return false;
            }
            total += read;
        }

        // 这一帧的真实 PTS（showinfo 在 stderr 里按输出顺序给出，-copyts 保留源时间轴）
        double ptsTime = -1;
        var queue = stderrTimestamps;
        if (queue != null && TryTakePts(queue, out double pts))
            ptsTime = pts;

        double fps = Info.FrameRate;
        if (ptsTime >= 0)
        {
            time = TimeSpan.FromSeconds(ptsTime);
            index = fps > 0 ? (long)Math.Round(ptsTime * fps) : seekStartFrame + decodedIndex;
        }
        else
        {
            time = fps > 0
                ? TimeSpan.FromSeconds((seekStartFrame + decodedIndex) / fps)
                : TimeSpan.Zero;
            index = seekStartFrame + decodedIndex;
        }
        decodedIndex++;
        return true;
    }

    /// <summary>
    /// 取这一帧的 PTS。
    /// <para>
    /// <b>不能不等</b>：PTS 是按输出顺序排队的，这一帧没取到（超时）就会让<b>后面所有帧</b>
    /// 的时间/帧序号整体错位一帧（播放按 Index 推进 → 跳帧/重复帧）。
    /// </para>
    /// <para>
    /// 也不能无限等：stderr 泵可能因为子进程退出而结束（队列 CompleteAdding），
    /// 所以用短超时轮询，队列关了且空了就立刻返回 false；
    /// 万一总超时（2s，异常情况），把残留的 PTS <b>清空</b>，避免下一帧拿到这一帧的 PTS。
    /// </para>
    /// </summary>
    private static bool TryTakePts(BlockingCollection<double> queue, out double pts)
    {
        const int sliceMs = 20;
        const int totalMs = 2000;
        int waited = 0;
        while (true)
        {
            try
            {
                if (queue.TryTake(out pts, sliceMs))
                    return true;
            }
            catch (InvalidOperationException)
            {
                pts = 0;
                return false;
            }

            if (queue.IsCompleted && queue.Count == 0)
            {
                pts = 0;
                return false;
            }

            waited += sliceMs;
            if (waited >= totalMs)
            {
                // 只丢掉「这一帧」对应的那一条（队列里可能已经排着后面帧的 PTS，不能全清空）：
                // 这一帧退回按帧率推算，后面的帧仍能各就各位不错位。
                queue.TryTake(out _);
                pts = 0;
                return false;
            }
        }
    }

    protected override void ReleaseCore() => KillProcess();

    /// <summary>
    /// Dispose 时从别的线程打断阻塞读：直接杀掉子进程让 stdout.Read 返回。
    /// 同时置 <see cref="stopping"/>：worker 正在启动的进程会被它拦下（不会再起新的）。
    /// </summary>
    protected override void InterruptCore()
    {
        lock (procGate)
        {
            stopping = true;
            KillProcessLocked();
        }
    }

    private void StartProcess(TimeSpan seekTo)
    {
        // 整个「拉起子进程 + 发布字段」都在锁里：否则 Dispose 的 KillProcess 可能正好插在
        // Process.Start 之后、stdout 赋值之前把字段置空（NRE），或者在它之后又起一个新进程。
        lock (procGate)
        {
            if (stopping)
                return;
            KillProcessLocked();
            StartProcessLocked(seekTo);
        }
    }

    private void StartProcessLocked(TimeSpan seekTo)
    {
        string exe = FfmpegTools.Require("ffmpeg");
        var sb = new System.Text.StringBuilder();
        // showinfo 把每一输出帧的真实 PTS 打到 stderr（-copyts 保留源时间轴），
        // 这样定位后返回的 Time/Index 与像素对应的帧一致（VFR 也准确）。
        // -noautorotate：输出尺寸与 ffprobe 的编码宽高一致（不做自动旋转交换）。
        sb.Append("-hide_banner -nostats -loglevel info -nostdin -noautorotate ");
        if (seekTo > TimeSpan.Zero)
            sb.Append($"-copyts -ss {seekTo.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture)} ");
        sb.Append($"-i {FfmpegTools.Quote(path)} -map 0:v:0 -vf showinfo -f rawvideo -pix_fmt rgba {FfmpegTools.PassThroughArgs()} - ");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = sb.ToString(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw FfmpegTools.MissingTool("ffmpeg");
        }
        catch (Exception ex) when (ex is not NotSupportedException)
        {
            throw FfmpegTools.MissingTool("ffmpeg", ex);
        }

        Stream outStream;
        try
        {
            outStream = proc.StandardOutput.BaseStream;
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
            throw;
        }

        if (stopping)
        {
            // 起进程的过程中被 Dispose 了：立刻还回去，不留子进程
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { outStream.Dispose(); } catch { }
            try { proc.Dispose(); } catch { }
            return;
        }

        process = proc;
        stdout = outStream;
        seekStartFrame = Info.Format.TimeToIndex(seekTo);
        decodedIndex = 0;
        var queue = new BlockingCollection<double>(new ConcurrentQueue<double>());
        stderrTimestamps = queue;
        // 后台排空 stderr（showinfo 帧时间戳 + 错误信息），避免管道写满卡住子进程。
        // 这个泵比方法活得久是故意的（它跟着子进程走到 EOF），queue 的生命周期由本类管理，
        // 所以这里关掉 TAL010。
#pragma warning disable TAL010
        _ = Task.Run(() =>
        {
            try
            {
                string line;
                while ((line = proc.StandardError.ReadLine()) != null)
                {
                    int idx = line.IndexOf("pts_time:", StringComparison.Ordinal);
                    if (idx < 0)
                        continue;
                    var m = PtsTimeRegex.Match(line);
                    if (
                        m.Success
                        && double.TryParse(
                            m.Groups[1].Value,
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out double pts
                        )
                    )
                    {
                        try
                        {
                            queue.Add(pts);
                        }
                        catch (InvalidOperationException)
                        {
                            // 已 CompleteAdding
                            break;
                        }
                    }
                }
            }
            catch
            {
                // 进程退出/管道关闭
            }
            finally
            {
                try { queue.CompleteAdding(); } catch { }
            }
        });
#pragma warning restore TAL010
    }

    private void KillProcess()
    {
        lock (procGate)
            KillProcessLocked();
    }

    private void KillProcessLocked()
    {
        var proc = process;
        if (proc == null)
            return;
        process = null;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
            proc.WaitForExit(500);
        }
        catch
        {
            // 进程可能已退出
        }
        try { stdout?.Dispose(); } catch { }
        try { proc.Dispose(); } catch { }
        try { stderrTimestamps?.CompleteAdding(); } catch { }
        stderrTimestamps = null;
        stdout = null;
    }
}
