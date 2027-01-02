using System.Buffers.Binary;
using TedToolkit.Annotations.Documentations;
using TedToolkit.Assertions;

namespace Line.Framework.Audio;

/// <summary>
/// WAV 写出流：接收<b>交错 float32 PCM 字节</b>写入，产出 32-bit 浮点 WAV（format tag 3）。
/// <para>
/// 用法：把它设成 <see cref="IAudio.OutputWriter"/>，<see cref="IAudio"/> 会把最终输出
/// （经插件与自身音量后、源声道数/采样率）写进来；<see cref="Dispose"/> 时回填 RIFF/data 长度并
/// （默认）关闭底层流。底层流必须可定位（Seek），通常是 <see cref="FileStream"/> 或 <see cref="MemoryStream"/>。
/// </para>
/// </summary>
public sealed class WavWriterStream : Stream
{
    private const int HeaderSize = 44;

    /// <summary>数据部分的最大字节数：RIFF 尺寸字段是 32 位无符号（总大小 = 36 + data）。</summary>
    private const long MaxDataBytes = uint.MaxValue - 36L;

    private readonly Stream inner;
    private readonly bool leaveOpen;
    private readonly long headerStart;
    private long dataBytes;
    private bool disposed;

    /// <summary>声道数。</summary>
    public int Channels { get; }

    /// <summary>采样率（Hz）。</summary>
    public int SampleRate { get; }

    /// <summary>已写入的数据字节数。</summary>
    public long DataBytes => dataBytes;

    /// <summary>已写入的时长。</summary>
    public TimeSpan Duration =>
        TimeSpan.FromSeconds((double)dataBytes / (Channels * sizeof(float) * SampleRate));

    /// <exception cref="ArgumentNullException"><paramref name="inner"/> 为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="inner"/> 不可写或不可定位。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channels"/> 或 <paramref name="sampleRate"/> 不为正。</exception>
    public WavWriterStream(
        [BeWritableStreamPrecondition(exceptionType: typeof(ArgumentException))]
        [BeSeekableStreamPrecondition(exceptionType: typeof(ArgumentException))]
        Stream inner,
        int channels,
        int sampleRate,
        bool leaveOpen = false
    )
    {
        if (inner == null)
            throw new ArgumentNullException(nameof(inner));
        inner.Must().BeWritableStream();
        inner.Must().BeSeekableStream();
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), "声道数必须大于 0。");
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "采样率必须大于 0。");

        this.inner = inner;
        this.leaveOpen = leaveOpen;
        Channels = channels;
        SampleRate = sampleRate;
        headerStart = inner.Position;

        WriteHeader(0);
    }

    private void WriteHeader(long dataSize)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        int byteRate = SampleRate * Channels * sizeof(float);
        int blockAlign = Channels * sizeof(float);

        "RIFF"u8.CopyTo(header[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)(36 + dataSize));
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16); // fmt 块大小
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 3); // IEEE float
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], (ushort)Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 32); // 每样本 32 位
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], (uint)dataSize);

        long pos = inner.Position;
        inner.Position = headerStart;
        inner.Write(header);
        // 写完头部后，若之前还没写数据（构造时 pos 在头部范围内）就停在头部末尾；否则回到原位置
        inner.Position = pos >= headerStart + HeaderSize ? pos : headerStart + HeaderSize;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => !disposed;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
        if (!disposed)
            inner.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(WavWriterStream));
        if (buffer.Length == 0)
            return;

        if (dataBytes + buffer.Length > MaxDataBytes)
            throw new InvalidOperationException(
                $"WAV 大小超过 RIFF 32 位上限（约 4GB），无法继续写入（已写 {dataBytes} 字节）。"
            );

        inner.Write(buffer);
        dataBytes += buffer.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed)
            return;
        disposed = true;

        if (disposing)
        {
            try
            {
                WriteHeader(dataBytes);
                inner.Flush();
            }
            finally
            {
                if (!leaveOpen)
                    inner.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
