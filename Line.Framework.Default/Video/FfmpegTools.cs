using System.Diagnostics;

namespace Line.Framework.Default.Video;

/// <summary>ffmpeg / ffprobe 的查找与一次性调用辅助。</summary>
internal static class FfmpegTools
{
    /// <summary>一次性 ffprobe/ffmpeg 调用的最长等待（挂住的进程不能拖死加载线程）。</summary>
    private const int CaptureTimeoutMs = 10000;

    /// <summary>找不到外部工具时统一抛这个（带提示）。</summary>
    internal static NotSupportedException MissingTool(string tool, Exception inner = null) =>
        new($"视频解码需要外部工具 '{tool}'（FFmpeg）：请安装 FFmpeg 并确保它在 PATH 中。", inner);

    /// <summary>在 PATH 里找可执行文件。</summary>
    internal static string Find(string name)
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

    internal static string Require(string tool) => Find(tool) ?? throw MissingTool(tool);

    /// <summary>跑一个短命令并取回 stdout（stdout 为空时返回 stderr）。</summary>
    internal static string RunCapture(string tool, string args, out int exitCode)
    {
        string exe = Require(tool);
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
        // 带超时等待：ffprobe 遇到损坏/怪异封装可能挂住，不能无限等
        if (!p.WaitForExit(CaptureTimeoutMs))
        {
            try
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(500);
            }
            catch
            {
                // 进程可能刚好退出
            }
            // 不再无限等读任务：极端情况下（进程杀不掉 / 管道没关）会永久卡住调用线程。
            // 给它们一点时间收尾，没结束就放弃（任务本身会在管道关闭后自行完成）。
            try
            {
                Task.WaitAny([outTask, errTask], 500);
            }
            catch
            {
                // 读任务本身的异常与这里无关
            }
            exitCode = -1;
            return $"'{tool}' 超时（>{CaptureTimeoutMs}ms）未返回，已终止。";
        }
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

    private static string cachedFpsArgs;
    private static readonly object fpsArgsGate = new();

    /// <summary>
    /// 「不做帧率转换（按源时间戳逐帧输出）」的参数。
    /// <para>
    /// <c>-fps_mode passthrough</c> 是 FFmpeg 5.1 才有的选项；更老的版本（Ubuntu 20.04/22.04 的
    /// ffmpeg 4.x）只认 <c>-vsync 0</c>；而 <c>-vsync</c> 在新版本（如 7+/9.x）已经被删掉。
    /// 所以按实际 ffmpeg 版本挑一个，避免「元数据能读、播放没画面」。
    /// </para>
    /// </summary>
    internal static string PassThroughArgs()
    {
        lock (fpsArgsGate)
        {
            if (cachedFpsArgs != null)
                return cachedFpsArgs;

            var (major, minor) = FfmpegVersion();
            bool supportsFpsMode = major > 5 || (major == 5 && minor >= 1);
            cachedFpsArgs = supportsFpsMode ? "-fps_mode passthrough" : "-vsync 0";
            return cachedFpsArgs;
        }
    }

    private static (int Major, int Minor) FfmpegVersion()
    {
        try
        {
            string text = RunCapture("ffmpeg", "-hide_banner -version", out int code);
            if (code == 0 && !string.IsNullOrEmpty(text))
            {
                // 形如：ffmpeg version 9.0.2 Copyright ...
                int at = text.IndexOf("version ", StringComparison.Ordinal);
                if (at >= 0)
                {
                    string rest = text[(at + "version ".Length)..];
                    int end = 0;
                    while (end < rest.Length && (char.IsDigit(rest[end]) || rest[end] == '.'))
                        end++;
                    var parts = rest[..end].Split('.', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 1 && int.TryParse(parts[0], out int major))
                    {
                        int minor = 0;
                        if (parts.Length >= 2)
                            int.TryParse(parts[1], out minor);
                        return (major, minor);
                    }
                }
            }
        }
        catch
        {
            // 认不出版本就按新版本试（-fps_mode）
        }
        return (int.MaxValue, 0);
    }

    /// <summary>命令行参数里的路径引用。</summary>
    internal static string Quote(string arg) => "\"" + arg.Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// 把调用方给的格式字符串收成安全的临时文件扩展名（白名单：ASCII 字母/数字，1~16 位）。
    /// <para>
    /// 不能直接把 format 拼进路径：它是公开 API 传进来的，含 <c>/</c>、<c>..</c>、<c>:</c>
    /// 会拼出跳目录的非法路径。它只作 ffmpeg 的封装提示用，认不出来就退回 <c>.bin</c>。
    /// </para>
    /// </summary>
    internal static string SafeExtension(string format)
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
}
