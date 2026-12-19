using System.Runtime.InteropServices;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 以 <c>float[]</c> 为后端的只读 PCM 字节流（交错 float32、可定位、小端）。
/// <para>解码结果直接按 float 数组存放，不需要再做一次字节拷贝。</para>
/// </summary>
internal sealed class PcmFloatStream : Stream
{
    private readonly float[] samples;
    private long position;

    public PcmFloatStream(float[] samples)
    {
        this.samples = samples ?? throw new ArgumentNullException(nameof(samples));
    }

    /// <summary>底层样本数组（不复制；调用方不得修改）。</summary>
    public float[] Samples => samples;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => (long)samples.Length * sizeof(float);

    public override long Position
    {
        get => position;
        set => position = Math.Clamp(value, 0, Length);
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long remaining = Length - position;
        if (remaining <= 0 || buffer.Length == 0)
            return 0;

        int toRead = (int)Math.Min(buffer.Length, remaining);
        MemoryMarshal.AsBytes(samples.AsSpan()).Slice((int)position, toRead).CopyTo(buffer);
        position += toRead;
        return toRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        Position = target;
        return position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
