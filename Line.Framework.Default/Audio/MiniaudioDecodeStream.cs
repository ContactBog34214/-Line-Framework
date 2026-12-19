using System.Runtime.InteropServices;
using Line.Framework.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 增量解码会话：把压缩音频按需解成交错 float32 PCM 帧。
/// <para>非线程安全：只应由所属 Channel 在混音锁内调用。</para>
/// </summary>
internal sealed class MiniaudioDecoderSession : IDisposable
{
    private IntPtr handle;
    private float[] scratch = [];

    public int Channels { get; }

    public int SampleRate { get; }

    /// <summary>解码器报告的总帧数；不支持查询时为 -1。</summary>
    public long TotalFrames { get; }

    private MiniaudioDecoderSession(IntPtr handle, int channels, int sampleRate, long totalFrames)
    {
        this.handle = handle;
        Channels = Math.Max(1, channels);
        SampleRate = Math.Max(1, sampleRate);
        TotalFrames = totalFrames;
    }

    public static MiniaudioDecoderSession OpenFile(string path, AudioFileFormat? format)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到音频文件。", path);

        IntPtr handle = MiniaudioNative.lf_ma_decoder_open_file(
            path,
            (int)(format ?? 0),
            out int channels,
            out int sampleRate,
            out long frames
        );
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException($"miniaudio 打开解码器失败：{path}");
        return new MiniaudioDecoderSession(handle, channels, sampleRate, frames);
    }

    public static MiniaudioDecoderSession OpenMemory(byte[] data, AudioFileFormat? format)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        if (data.Length == 0)
            throw new ArgumentException("音频数据为空。", nameof(data));

        IntPtr handle = MiniaudioNative.lf_ma_decoder_open_memory(
            data,
            data.Length,
            (int)(format ?? 0),
            out int channels,
            out int sampleRate,
            out long frames
        );
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("miniaudio 打开内存解码器失败。");
        return new MiniaudioDecoderSession(handle, channels, sampleRate, frames);
    }

    /// <summary>
    /// 解出最多 <paramref name="frames"/> 帧（交错 float32）。
    /// 返回实际帧数，0 表示解码结束。
    /// </summary>
    public int Read(float[] buffer, int frames)
    {
        if (handle == IntPtr.Zero || frames <= 0)
            return 0;

        int r = MiniaudioNative.lf_ma_decoder_read(handle, buffer, frames, out int read);
        if (r != 0)
            return 0;
        return read;
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero)
            return;
        MiniaudioNative.lf_ma_decoder_close(handle);
        handle = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }

    internal float[] EnsureScratch(int floats)
    {
        if (scratch.Length < floats)
            scratch = new float[floats];
        return scratch;
    }
}

/// <summary>
/// 文件 Channel 的 PCM 数据流：随着读取（播放）逐渐把解码结果写进内存
/// （<see cref="MemoryStream"/>），不会一次性把整首歌解出来。
/// <para>
/// 只支持顺序读（<see cref="CanSeek"/> = false）；解码在 <see cref="Read"/> 时按需进行，
/// 每次追加一个块（约 2048 帧）。到达文件末尾后返回 0。
/// </para>
/// </summary>
public sealed class MiniaudioDecodeStream : Stream
{
    private const int ChunkFrames = 2048;

    private readonly MiniaudioDecoderSession session;
    private readonly MemoryStream buffer = new();
    private long readPos;
    private bool completed;
    private float[] chunkBuffer = [];
    private bool disposed;

    public int Channels => session.Channels;

    public int SampleRate => session.SampleRate;

    /// <summary>解码器报告的总帧数（不可知为 -1）。</summary>
    public long TotalFrames => session.TotalFrames;

    /// <summary>指定的文件编码格式；null = 自动识别。</summary>
    public AudioFileFormat? FileFormat { get; }

    /// <summary>当前已解码写入内存的字节数。</summary>
    public long DecodedBytes => buffer.Length;

    private MiniaudioDecodeStream(MiniaudioDecoderSession session, AudioFileFormat? format)
    {
        this.session = session;
        FileFormat = format;
        chunkBuffer = new float[ChunkFrames * session.Channels];
    }

    public static MiniaudioDecodeStream OpenFile(string path, AudioFileFormat? format = null) =>
        new(MiniaudioDecoderSession.OpenFile(path, format), format);

    public static MiniaudioDecodeStream OpenMemory(byte[] data, AudioFileFormat? format = null) =>
        new(MiniaudioDecoderSession.OpenMemory(data, format), format);

    public override bool CanRead => !disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("解码流不支持 Length。");

    public override long Position
    {
        get => readPos;
        set => throw new NotSupportedException("解码流不支持定位。");
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("解码流不支持定位。");

    public override void SetLength(long value) => throw new NotSupportedException("解码流不支持写入。");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("解码流不支持写入。");

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        if (disposed || destination.Length == 0)
            return 0;

        int total = 0;
        while (total < destination.Length)
        {
            if (readPos >= buffer.Length)
            {
                if (completed || !DecodeChunk())
                    break;
            }

            long available = buffer.Length - readPos;
            if (available <= 0)
                break;

            int take = (int)Math.Min(available, destination.Length - total);
            buffer.GetBuffer().AsSpan((int)readPos, take).CopyTo(destination[total..]);
            readPos += take;
            total += take;
        }
        return total;
    }

    /// <summary>解一块并追加进内存流；返回是否解到了数据。</summary>
    private bool DecodeChunk()
    {
        long framesToRead = ChunkFrames;
        if (session.TotalFrames >= 0)
        {
            long decodedFrames = buffer.Length / (session.Channels * sizeof(float));
            long remain = session.TotalFrames - decodedFrames;
            if (remain <= 0)
            {
                completed = true;
                return false;
            }
            if (remain < framesToRead)
                framesToRead = remain;
        }

        int capacity = (int)framesToRead * session.Channels;
        if (chunkBuffer.Length < capacity)
            chunkBuffer = new float[capacity];

        int frames = session.Read(chunkBuffer, (int)framesToRead);
        if (frames <= 0)
        {
            completed = true;
            return false;
        }

        int bytes = frames * session.Channels * sizeof(float);
        buffer.Write(MemoryMarshal.AsBytes(chunkBuffer.AsSpan(0, frames * session.Channels)));
        return bytes > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposed)
        {
            disposed = true;
            session.Dispose();
            buffer.Dispose();
        }
        base.Dispose(disposing);
    }
}
