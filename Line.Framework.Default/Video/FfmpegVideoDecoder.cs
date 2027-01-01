using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// 基于 <c>ffmpeg</c> 子进程的视频解码器（默认后端）：探测用 <c>ffprobe</c>，
/// 解码用 <c>ffmpeg -f rawvideo -pix_fmt rgba</c> 逐帧读标准输出。
/// <para>
/// <b>为什么不 P/Invoke libav*</b>：FFmpeg 各版本的 <c>AVFrame</c>/<c>AVCodecContext</c>
/// 结构体布局会变，绑定一个版本等于跟发行版 ABI 赌运气；调用命令行工具跨平台、
/// 不增加原生依赖（与框架「默认后端可替换」的取向一致）。代价是依赖用户机器上有
/// <c>ffmpeg</c>（找不到时构造/打开抛带提示的 <see cref="NotSupportedException"/>）。
/// </para>
/// </summary>
public sealed class FfmpegVideoDecoder : IVideoDecoder
{
    private readonly string path;
    private readonly string tempFile;
    private readonly VideoInfo info;

    private Process process;
    private Stream stdout;
    private long seekStartFrame;
    private long decodedIndex;
    private BlockingCollection<double> stderrTimestamps;
    private static readonly Regex PtsTimeRegex = new(@"pts_time:\s*([-+0-9.eE]+)", RegexOptions.Compiled);

    private FfmpegVideoDecoder(string path, string tempFile)
    {
        this.path = path;
        this.tempFile = tempFile;
        info = Probe(path);
        StartProcess(TimeSpan.Zero, startAtFrame: 0);
    }

    /// <summary>打开视频文件。</summary>
    public static FfmpegVideoDecoder Open(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("视频文件不存在。", path);
        return new FfmpegVideoDecoder(path, null);
    }

    /// <summary>
    /// 打开视频流：先落到临时文件（进程退出/Dispose 时删除），流本身由调用方保持打开。
    /// </summary>
    public static FfmpegVideoDecoder Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string temp = Path.Combine(Path.GetTempPath(), $"lf-video-{Guid.NewGuid():N}.bin");
        try
        {
            using (var fs = File.Create(temp))
                stream.CopyTo(fs);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
        try
        {
            return new FfmpegVideoDecoder(temp, temp);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 打开内存中的视频数据（「格式 + 数据」形态）：数据落临时文件后交给 ffmpeg
    /// （格式字符串只作临时文件扩展名提示，封装识别由 ffmpeg 自己完成）。
    /// </summary>
    public static FfmpegVideoDecoder Open(string format, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        string ext = SafeExtension(format);
        string temp = Path.Combine(Path.GetTempPath(), $"lf-video-{Guid.NewGuid():N}{ext}");
        try
        {
            File.WriteAllBytes(temp, data);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
        try
        {
            return new FfmpegVideoDecoder(temp, temp);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 把调用方给的格式字符串收成安全的临时文件扩展名（白名单：ASCII 字母/数字，1~16 位）。
    /// <para>
    /// 不能直接用 <paramref name="format"/> 拼路径：它是公开 API 传进来的，
    /// 若含 <c>/</c>、<c>..</c>、<c>:</c> 等字符，<see cref="Path.Combine(string,string)"/>
    /// 会拼出跳目录的非法路径（把数据写到预期之外的位置）。
    /// 只作 ffmpeg 的封装提示用，认不出来就退回 <c>.bin</c>。
    /// </para>
    /// </summary>
    private static string SafeExtension(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return ".bin";

        string f = format.Trim().TrimStart('.').ToLowerInvariant();
        if (f.Length == 0 || f.Length > 16)
            return ".bin";
        foreach (char c in f)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return ".bin";
        }
        return "." + f;
    }

    /// <summary>找不到 ffmpeg/ffprobe 等环境问题统一抛 <see cref="NotSupportedException"/>。</summary>
    private static NotSupportedException MissingTool(string tool, Exception inner = null) =>
        new($"视频解码需要外部工具 '{tool}'（FFmpeg）：请安装 FFmpeg 并确保它在 PATH 中。", inner);

    private static string FindTool(string name)
    {
        string exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, exe);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // 非法 PATH 项直接跳过
            }
        }
        return null;
    }

    private static string RunCapture(string tool, string args, out int exitCode)
    {
        string exe = FindTool(tool) ?? throw MissingTool(tool);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw MissingTool(tool);
        // 必须并发排空 stdout/stderr：只读其一会在另一根管道写满时互相等待死锁。
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        string output = ReadAwaited(outTask);
        string error = ReadAwaited(errTask);
        exitCode = p.ExitCode;
        return string.IsNullOrEmpty(output) ? error : output;
    }

    private static string ReadAwaited(Task<string> task)
    {
        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Quote(string arg) => "\"" + arg.Replace("\"", "\\\"") + "\"";

    private static VideoInfo Probe(string path)
    {
        string json = RunCapture(
            "ffprobe",
            $"-v error -select_streams v:0 -show_entries stream=width,height,r_frame_rate,avg_frame_rate,nb_frames,duration:format=duration -of json {Quote(path)}",
            out int code
        );
        if (code != 0)
            throw new InvalidDataException($"ffprobe 无法解析视频：{json}");

        int width = 0,
            height = 0;
        double frameRate = 0;
        long frameCount = -1;
        double duration = -1;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var s = streams[0];
                if (s.TryGetProperty("width", out var w))
                    width = w.GetInt32();
                if (s.TryGetProperty("height", out var h))
                    height = h.GetInt32();
                double fps = ParseRational(GetString(s, "avg_frame_rate"));
                if (fps <= 0)
                    fps = ParseRational(GetString(s, "r_frame_rate"));
                frameRate = fps > 0 ? fps : 0;
                if (s.TryGetProperty("nb_frames", out var nb) && long.TryParse(nb.GetString(), out var n))
                    frameCount = n;
                if (double.TryParse(GetString(s, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    duration = d;
            }
            if (duration <= 0 && root.TryGetProperty("format", out var fmt))
            {
                if (double.TryParse(GetString(fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    duration = d;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"ffprobe 输出无法解析：{ex.Message}", ex);
        }

        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"无法确定视频分辨率（ffprobe 输出：{json}）");

        if (frameCount < 0 && frameRate > 0 && duration > 0)
            frameCount = (long)Math.Round(duration * frameRate);

        return new VideoInfo
        {
            Width = width,
            Height = height,
            FrameRate = frameRate,
            Duration = duration >= 0 ? TimeSpan.FromSeconds(duration) : TimeSpan.FromSeconds(-1),
            FrameCount = frameCount,
        };
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static double ParseRational(string s)
    {
        if (string.IsNullOrEmpty(s))
            return 0;
        int slash = s.IndexOf('/');
        if (slash < 0)
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        if (
            double.TryParse(s.AsSpan(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
            && double.TryParse(s.AsSpan(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
            && den != 0
        )
            return num / den;
        return 0;
    }

    private void StartProcess(TimeSpan seekTo, long startAtFrame)
    {
        KillProcess();

        string exe = FindTool("ffmpeg") ?? throw MissingTool("ffmpeg");
        var sb = new System.Text.StringBuilder();
        // showinfo 把每一输出帧的真实 PTS 打到 stderr（-copyts 保留源时间轴），
        // 这样 seek 后返回的 Time/Index 与像素对应的帧一致（VFR 也准确）。
        // -noautorotate：输出尺寸与 ffprobe 的编码宽高一致（不做自动旋转交换）。
        sb.Append("-hide_banner -nostats -loglevel info -nostdin -noautorotate ");
        if (seekTo > TimeSpan.Zero)
            sb.Append(
                $"-copyts -ss {seekTo.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture)} "
            );
        sb.Append($"-i {Quote(path)} -map 0:v:0 -vf showinfo -f rawvideo -pix_fmt rgba -fps_mode passthrough - ");
        string args = sb.ToString();

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            process = Process.Start(psi) ?? throw MissingTool("ffmpeg");
        }
        catch (Exception ex) when (ex is not NotSupportedException)
        {
            throw MissingTool("ffmpeg", ex);
        }
        stdout = process.StandardOutput.BaseStream;
        seekStartFrame = startAtFrame;
        decodedIndex = 0;
        stderrTimestamps = new BlockingCollection<double>(new ConcurrentQueue<double>());
        var timestamps = stderrTimestamps;
        // 后台排空 stderr（showinfo 帧时间戳 + 错误信息），避免管道写满卡住子进程
        _ = Task.Run(() =>
        {
            try
            {
                string line;
                while ((line = process?.StandardError.ReadLine()) != null)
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
                        timestamps.Add(pts);
                }
            }
            catch
            {
                // 进程退出/管道关闭
            }
            finally
            {
                try { timestamps.CompleteAdding(); } catch { }
            }
        });
    }

    private void KillProcess()
    {
        if (process == null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.WaitForExit(500);
        }
        catch
        {
            // 进程可能已退出
        }
        try { stdout?.Dispose(); } catch { }
        try { process.Dispose(); } catch { }
        try { stderrTimestamps?.CompleteAdding(); } catch { }
        stderrTimestamps = null;
        process = null;
        stdout = null;
    }

    public VideoInfo Info => info;

    // 帧缓冲环形复用（3 份）：1080p 每帧 8MB，若每帧 new 一次，30fps 就是 250MB/s 的
    // 托管分配，会带来持续 Gen2 GC 压力（播放卡顿）。调用方（VideoHandle）在发布前
    // 会把像素拷进自己的快照缓冲，所以这里 3 份轮换足够安全。
    private byte[][] frameRing;
    private int frameRingIndex;

    private byte[] RentFrameBuffer(int frameBytes)
    {
        if (frameRing == null || frameRing[0].Length != frameBytes)
        {
            frameRing = [new byte[frameBytes], new byte[frameBytes], new byte[frameBytes]];
            frameRingIndex = 0;
        }
        byte[] buf = frameRing[frameRingIndex];
        frameRingIndex = (frameRingIndex + 1) % frameRing.Length;
        return buf;
    }

    public VideoFrame ReadFrame()
    {
        if (process == null)
            return null;

        int frameBytes = info.FrameBytes;
        byte[] buffer = RentFrameBuffer(frameBytes);
        int total = 0;
        while (total < frameBytes)
        {
            int read;
            try
            {
                read = stdout.Read(buffer, total, frameBytes - total);
            }
            catch (ObjectDisposedException)
            {
                process = null;
                return null;
            }
            if (read <= 0)
            {
                // EOF（含不完整尾帧）是终态：直接释放子进程与管道，
                // 后续再 ReadFrame 立即返回 null。
                int code = 0;
                try
                {
                    if (process != null && process.HasExited)
                        code = process.ExitCode;
                }
                catch { }
                KillProcess();
                if (code != 0)
                    Log.Warning($"[FfmpegVideoDecoder] ffmpeg 解码结束（exit={code}），已到末尾或源无法继续解码。");
                return null;
            }
            total += read;
        }

        // 取这一帧的真实 PTS（showinfo 在 stderr 里按输出顺序给出）
        double ptsTime = -1;
        var queue = stderrTimestamps;
        if (queue != null)
        {
            try
            {
                double pts;
                if (queue.TryTake(out pts, 2000))
                    ptsTime = pts;
            }
            catch (InvalidOperationException)
            {
                // 队列已 CompleteAdding
            }
        }
        double fps = info.FrameRate > 0 ? info.FrameRate : 0;
        long index;
        TimeSpan time;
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
        return new VideoFrame(buffer, info.Width, info.Height, time, index);
    }

    public bool Seek(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;
        if (info.HasKnownDuration && position > info.Duration)
            position = info.Duration;

        long startIndex = info.FrameRate > 0 ? (long)Math.Round(position.TotalSeconds * info.FrameRate) : 0;
        try
        {
            StartProcess(position, startIndex);
            return true;
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public void Reset() => Seek(TimeSpan.Zero);

    public void Dispose()
    {
        KillProcess();
        if (tempFile != null)
        {
            try { File.Delete(tempFile); } catch { }
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>默认后端的 FFmpeg 解码器工厂：接受所有文件/流（能不能解由 ffprobe 判断）。</summary>
public sealed class FfmpegVideoDecoderFactory : IVideoDecoderFactory
{
    /// <summary>是否禁用（例如用户明确不想依赖外部 ffmpeg 时可先检查）。</summary>
    public bool CanDecode(string path) => !string.IsNullOrEmpty(path);

    public bool CanDecode(Stream stream) => stream != null && stream.CanRead;

    /// <summary>「格式 + 数据」形态：数据落临时文件（扩展名取格式提示），交给 ffmpeg。</summary>
    public IVideoDecoder Open(string format, byte[] data) => FfmpegVideoDecoder.Open(format, data);

    public IVideoDecoder Open(string path) => FfmpegVideoDecoder.Open(path);

    public IVideoDecoder Open(Stream stream) => FfmpegVideoDecoder.Open(stream);
}
