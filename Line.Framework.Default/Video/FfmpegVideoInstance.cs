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
        if (process == null)
            return false;

        int total = 0;
        int frameBytes = destination.Length;
        while (total < frameBytes)
        {
            int read;
            try
            {
                read = stdout.Read(destination, total, frameBytes - total);
            }
            catch (ObjectDisposedException)
            {
                process = null;
                return false;
            }
            if (read <= 0)
            {
                // EOF（含不完整尾帧）是终态：直接收掉子进程，后续调用立即返回 false
                int code = 0;
                try
                {
                    if (process != null && process.HasExited)
                        code = process.ExitCode;
                }
                catch
                {
                    // 进程可能已退出
                }
                KillProcess();
                if (code != 0)
                    Log.Warning($"[FfmpegVideoInstance] ffmpeg 解码结束（exit={code}），已到末尾或源无法继续解码。");
                return false;
            }
            total += read;
        }

        // 这一帧的真实 PTS（showinfo 在 stderr 里按输出顺序给出，-copyts 保留源时间轴）
        double ptsTime = -1;
        var queue = stderrTimestamps;
        if (queue != null)
        {
            try
            {
                // 到这里时 showinfo 的那一行通常已经写进 stderr 了（ffmpeg 先写 stderr 再写 stdout），
                // 所以超时给得很短：认不到就退回按帧率推算，绝不为了等一个 PTS 卡住整条解码线。
                if (queue.TryTake(out double pts, 200))
                    ptsTime = pts;
            }
            catch (InvalidOperationException)
            {
                // 队列已 CompleteAdding
            }
        }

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

    protected override void ReleaseCore() => KillProcess();

    /// <summary>
    /// Dispose 时从别的线程打断阻塞读：直接杀掉子进程让 stdout.Read 返回。
    /// <see cref="KillProcess"/> 自己把字段清空 + 捕获所有异常，可重复调用。
    /// </summary>
    protected override void InterruptCore() => KillProcess();

    private void StartProcess(TimeSpan seekTo)
    {
        KillProcess();

        string exe = FfmpegTools.Require("ffmpeg");
        var sb = new System.Text.StringBuilder();
        // showinfo 把每一输出帧的真实 PTS 打到 stderr（-copyts 保留源时间轴），
        // 这样定位后返回的 Time/Index 与像素对应的帧一致（VFR 也准确）。
        // -noautorotate：输出尺寸与 ffprobe 的编码宽高一致（不做自动旋转交换）。
        sb.Append("-hide_banner -nostats -loglevel info -nostdin -noautorotate ");
        if (seekTo > TimeSpan.Zero)
            sb.Append($"-copyts -ss {seekTo.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture)} ");
        sb.Append($"-i {FfmpegTools.Quote(path)} -map 0:v:0 -vf showinfo -f rawvideo -pix_fmt rgba -fps_mode passthrough - ");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = sb.ToString(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            process = Process.Start(psi) ?? throw FfmpegTools.MissingTool("ffmpeg");
        }
        catch (Exception ex) when (ex is not NotSupportedException)
        {
            throw FfmpegTools.MissingTool("ffmpeg", ex);
        }
        stdout = process.StandardOutput.BaseStream;
        seekStartFrame = Info.Format.TimeToIndex(seekTo);
        decodedIndex = 0;
        var queue = new BlockingCollection<double>(new ConcurrentQueue<double>());
        stderrTimestamps = queue;
        var proc = process;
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
