using Line.Framework.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 增量解码会话：把压缩音频按需解成指定样本格式的交错 PCM 帧。
/// <para>非线程安全：只应由所属 Channel 在混音锁内调用。</para>
/// </summary>
internal sealed class MiniaudioDecoderSession : IDisposable
{
    private IntPtr handle;

    public int Channels { get; }

    public int SampleRate { get; }

    /// <summary>解码器报告的总帧数；不支持查询时为 -1。</summary>
    public long TotalFrames { get; }

    /// <summary>解码输出的样本格式。</summary>
    public AudioFormat Format { get; }

    private MiniaudioDecoderSession(IntPtr handle, int channels, int sampleRate, long totalFrames, AudioFormat format)
    {
        this.handle = handle;
        Channels = Math.Max(1, channels);
        SampleRate = Math.Max(1, sampleRate);
        TotalFrames = totalFrames;
        Format = format;
    }

    public static MiniaudioDecoderSession OpenFile(string path, AudioFormat format)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到音频文件。", path);

        IntPtr handle = MiniaudioNative.lf_ma_decoder_open_file(
            path,
            (int)format,
            out int channels,
            out int sampleRate,
            out long frames
        );
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException($"miniaudio 打开解码器失败：{path}");
        return new MiniaudioDecoderSession(handle, channels, sampleRate, frames, format);
    }

    public static MiniaudioDecoderSession OpenMemory(byte[] data, AudioFormat format)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        if (data.Length == 0)
            throw new ArgumentException("音频数据为空。", nameof(data));

        IntPtr handle = MiniaudioNative.lf_ma_decoder_open_memory(
            data,
            data.Length,
            (int)format,
            out int channels,
            out int sampleRate,
            out long frames
        );
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("miniaudio 打开内存解码器失败。");
        return new MiniaudioDecoderSession(handle, channels, sampleRate, frames, format);
    }

    /// <summary>
    /// 解出最多 <paramref name="frames"/> 帧（交错 <see cref="Format"/> 字节）。
    /// <paramref name="buffer"/> 长度需 ≥ frames × 声道数 × 每样本字节数。
    /// 返回实际帧数，0 表示解码结束。
    /// </summary>
    public int Read(byte[] buffer, int frames)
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
}

/// <summary>
/// 文件 Channel 的 PCM 数据流：随着读取（播放）逐渐把解码结果写进内存
/// （<see cref="MemoryStream"/>），不会一次性把整首歌解出来。
/// <para>
/// 只支持顺序读（<see cref="CanSeek"/> = false）；解码在 <see cref="Read"/> 时按需进行，
/// 每次追加一个块（约 2048 帧）。到达文件末尾后返回 0。
/// </para>
/// <para>
/// <see cref="Format"/> 为 null 表示使用默认样本格式（<see cref="AudioFormat.Float32"/>）；
/// 在开始读取（解码）之前可以通过 <see cref="SetFormat"/> 指定其它 PCM 样本格式
/// （miniaudio 解码时直接转换）。
/// </para>
/// </summary>
public sealed class MiniaudioDecodeStream : Stream
{
    private const int ChunkFrames = 2048;

    private readonly string path;
    private readonly byte[] data;

    private MiniaudioDecoderSession session;
    private readonly MemoryStream buffer = new();
    private long readPos;
    private bool completed;
    private byte[] chunkBuffer = [];
    private bool disposed;

    public int Channels => session.Channels;

    public int SampleRate => session.SampleRate;

    /// <summary>解码器报告的总帧数（不可知为 -1）。</summary>
    public long TotalFrames => session.TotalFrames;

    /// <summary>指定的样本格式；null = 默认（<see cref="AudioFormat.Float32"/>）。</summary>
    public AudioFormat? Format { get; private set; }

    /// <summary>实际用于解码的样本格式。</summary>
    public AudioFormat ResolvedFormat => session.Format;

    /// <summary>当前已解码写入内存的字节数。</summary>
    public long DecodedBytes => buffer.Length;

    private MiniaudioDecodeStream(string path, byte[] data, AudioFormat? format)
    {
        this.path = path;
        this.data = data;
        Format = format;
        session = OpenSession(format ?? AudioFormat.Float32);
        AllocateChunk();
    }

    private MiniaudioDecoderSession OpenSession(AudioFormat format) =>
        path != null
            ? MiniaudioDecoderSession.OpenFile(path, format)
            : MiniaudioDecoderSession.OpenMemory(data, format);

    private void AllocateChunk()
    {
        int bytesPerSample = session.Format.BytesPerSample();
        chunkBuffer = new byte[ChunkFrames * session.Channels * bytesPerSample];
    }

    /// <summary>
    /// 指定（或恢复默认）样本格式；只能在开始读取/解码之前调用（会重新打开解码器）。
    /// </summary>
    public void SetFormat(AudioFormat? format)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(MiniaudioDecodeStream));
        if (buffer.Length > 0 || readPos > 0 || completed)
            throw new InvalidOperationException("已经开始解码，不能再更换样本格式。");
        if (Format == format)
            return;

        var next = OpenSession(format ?? AudioFormat.Float32);
        if (next.Channels != session.Channels || next.SampleRate != session.SampleRate)
        {
            next.Dispose();
            throw new InvalidOperationException("更换格式后声道数/采样率不一致。");
        }

        session.Dispose();
        session = next;
        Format = format;
        AllocateChunk();
    }

    public static MiniaudioDecodeStream OpenFile(string path, AudioFormat? format = null) =>
        new(path, null, format);

    public static MiniaudioDecodeStream OpenMemory(byte[] data, AudioFormat? format = null) =>
        new(null, data, format);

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
        int frameBytes = session.Channels * session.Format.BytesPerSample();
        long framesToRead = ChunkFrames;
        if (session.TotalFrames >= 0)
        {
            long decodedFrames = buffer.Length / frameBytes;
            long remain = session.TotalFrames - decodedFrames;
            if (remain <= 0)
            {
                completed = true;
                return false;
            }
            if (remain < framesToRead)
                framesToRead = remain;
        }

        int needBytes = (int)framesToRead * frameBytes;
        if (chunkBuffer.Length < needBytes)
            chunkBuffer = new byte[needBytes];

        int frames = session.Read(chunkBuffer, (int)framesToRead);
        if (frames <= 0)
        {
            completed = true;
            return false;
        }

        buffer.Write(chunkBuffer, 0, frames * frameBytes);
        return true;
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
