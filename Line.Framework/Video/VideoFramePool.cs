using System.Collections.Concurrent;
using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>
/// 帧像素缓冲池（实例内部用）：按帧尺寸复用 <c>byte[]</c>，
/// 避免 1080p 每帧 8MB 的托管分配（30fps 就是 250MB/s 的 GC 压力）。
/// <para>
/// 复用规则是「引用归零才还池」：<see cref="FrameBuffer"/> 的引用计数归零后
/// 缓冲才会回到池里被下一帧取走，所以不会出现「解码线程覆写了读侧正在用的那一帧」。
/// </para>
/// </summary>
internal sealed class VideoFramePool
{
    private readonly int frameBytes;
    private readonly ConcurrentQueue<byte[]> free = new();

    /// <summary>池上限（同时存活的帧数不会超过预取窗口 + 少量在途帧）。</summary>
    private const int MaxPooled = 16;

    internal VideoFramePool(int frameBytes)
    {
        this.frameBytes = frameBytes;
    }

    internal int FrameBytes => frameBytes;

    internal byte[] Rent()
    {
        while (free.TryDequeue(out var buf))
        {
            if (buf.Length == frameBytes)
                return buf;
        }
        return new byte[frameBytes];
    }

    internal void Return(byte[] buffer)
    {
        if (buffer == null || buffer.Length != frameBytes)
            return;
        if (free.Count >= MaxPooled)
            return;
        free.Enqueue(buffer);
    }
}

/// <summary>
/// 一块被引用计数管理的像素缓冲：所有指向同一块内存的 <see cref="PooledVideoFrame"/>
/// 共享它，最后一个引用释放时缓冲还池。
/// </summary>
internal sealed class FrameBuffer
{
    private readonly VideoFramePool pool;
    private int refs = 1;

    internal FrameBuffer(VideoFramePool pool, byte[] data)
    {
        this.pool = pool;
        Data = data;
    }

    internal byte[] Data { get; }

    internal void AddRef() => Interlocked.Increment(ref refs);

    internal void Release()
    {
        if (Interlocked.Decrement(ref refs) == 0)
            pool.Return(Data);
    }
}

/// <summary>
/// 池化帧。同一块 <see cref="FrameBuffer"/> 上可以挂多个帧对象：
/// <list type="bullet">
/// <item><b>自有帧</b>（<c>owns = true</c>）：<see cref="Dispose"/> 归还一份引用 ——
///       由 <see cref="IVideo.GetFrame"/> 返回给调用方。</item>
/// <item><b>借用视图</b>（<c>owns = false</c>）：<see cref="Dispose"/> 是空操作 ——
///       由 <see cref="IVideo.Current"/> 返回（窗口持有引用）。</item>
/// </list>
/// </summary>
internal sealed class PooledVideoFrame : IVideoFrame
{
    private readonly FrameBuffer buffer;
    private readonly VideoFormat format;
    private readonly long bitrate;
    private readonly int frameBytes;
    private readonly bool owns;
    private int released;

    internal PooledVideoFrame(
        FrameBuffer buffer,
        VideoFormat format,
        long bitrate,
        TimeSpan position,
        long index,
        bool owns
    )
    {
        this.buffer = buffer;
        this.format = format;
        this.bitrate = bitrate;
        frameBytes = format.FrameBytes;
        Position = position;
        Index = index;
        this.owns = owns;
    }

    public ReadOnlyMemory<byte> Pixels => new(buffer.Data, 0, frameBytes);

    /// <summary>底层缓冲（内部用：解码器直接写进它，不走拷贝）。</summary>
    [Mutable]
    internal byte[] BufferData => buffer.Data;

    [Mutable]
    internal FrameBuffer Buffer => buffer;

    public VideoFormat Format => format;

    public int Width => format.Width;

    public int Height => format.Height;

    public VideoPixelFormat PixelFormat => format.PixelFormat;

    public double FrameRate => format.FrameRate;

    public long Bitrate => bitrate;

    public int FrameBytes => frameBytes;

    public TimeSpan Position { get; }

    public long Index { get; }

    /// <summary>
    /// 基于同一块缓冲再给一个<b>自有</b>帧（缓冲引用 +1）——<see cref="IVideo.GetFrame"/> 用。
    /// </summary>
    [Mutable]
    internal PooledVideoFrame Share()
    {
        buffer.AddRef();
        return new PooledVideoFrame(buffer, format, bitrate, Position, Index, owns: true);
    }

    /// <summary>同一帧的<b>借用视图</b>（不占引用，Dispose 是空操作）——<see cref="IVideo.Current"/> 用。</summary>
    [Mutable]
    internal PooledVideoFrame AsBorrow() =>
        owns ? new PooledVideoFrame(buffer, format, bitrate, Position, Index, owns: false) : this;

    /// <summary>归还引用（自有帧才有意义；借用视图与重复 Dispose 都是空操作）。</summary>
    [Mutable]
    public void Dispose()
    {
        if (!owns)
            return;
        if (Interlocked.Exchange(ref released, 1) != 0)
            return;
        buffer.Release();
    }
}
