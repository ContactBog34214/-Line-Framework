using System.Diagnostics;
using System.Globalization;
using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// 用 ffmpeg 子进程把视频里的音频轨解成 <b>float32 交错 PCM</b> 的只读流。
/// <para>
/// 只读、不可定位、长度未知（流式，不落内存）；所有权归调用方，Dispose 会杀掉子进程。
/// 可以直接交给音频系统：<c>system.CreateChannel(stream, AudioFormat.Float32, ch, rate)</c>。
/// </para>
/// </summary>
public sealed class FfmpegAudioStream : Stream
{
    private readonly Process process;
    private readonly Stream stdout;
    private bool disposed;

    internal FfmpegAudioStream(string path, int channels, int sampleRate, TimeSpan start = default)
    {
        string exe = FfmpegTools.Require("ffmpeg");
        var args = "-hide_banner -nostats -loglevel error -nostdin -noautorotate ";
        if (start > TimeSpan.Zero)
            args += $"-ss {start.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture)} ";
        args += $"-i {FfmpegTools.Quote(path)} -vn -f f32le -acodec pcm_f32le -ac {channels} -ar {sampleRate} -";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        process = Process.Start(psi) ?? throw FfmpegTools.MissingTool("ffmpeg");
        stdout = process.StandardOutput.BaseStream;
        // 排空 stderr，避免管道写满卡住子进程
        _ = Task.Run(() =>
        {
            try
            {
                while (process.StandardError.ReadLine() != null) { }
            }
            catch
            {
                // 进程退出
            }
        });
    }

    public override bool CanRead => !disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("音频 PCM 流长度未知（流式）。");

    public override long Position
    {
        get => throw new NotSupportedException("音频 PCM 流不可定位。");
        set => throw new NotSupportedException("音频 PCM 流不可定位。");
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            return stdout.Read(buffer, offset, count);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // 管道被关掉（子进程播完/被杀）：当作 EOF。
            // Windows 上匿名管道断开抛的是 IOException（"管道已结束"），不是 ObjectDisposedException。
            return 0;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            return stdout.Read(buffer);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            return 0;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposed)
            return;
        disposed = true;
        if (disposing)
        {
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
            try { stdout.Dispose(); } catch { }
            try { process.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
