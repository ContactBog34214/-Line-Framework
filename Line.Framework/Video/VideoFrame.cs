namespace Line.Framework.Video;

/// <summary>解码出的一帧视频（交错 RGBA8，行优先，无额外对齐）。</summary>
public sealed class VideoFrame
{
    /// <summary>像素数据：长度 = Width * Height * 4（R,G,B,A 顺序）。</summary>
    public byte[] Pixels { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>帧在源时间轴上的呈现时间。</summary>
    public TimeSpan Time { get; }

    /// <summary>帧序号（从 0 开始，按解码顺序）。</summary>
    public long Index { get; }

    public VideoFrame(byte[] pixels, int width, int height, TimeSpan time, long index)
    {
        Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        if (pixels.Length < width * height * 4)
            throw new ArgumentException("像素缓冲长度不足（需要 Width * Height * 4 字节）。", nameof(pixels));
        Width = width;
        Height = height;
        Time = time;
        Index = index;
    }

    /// <summary>把像素复制到目标缓冲（长度需至少 Width * Height * 4）。</summary>
    public void CopyTo(Span<byte> destination)
    {
        int needed = Width * Height * 4;
        if (destination.Length < needed)
            throw new ArgumentException("目标缓冲太小。", nameof(destination));
        Pixels.AsSpan(0, needed).CopyTo(destination);
    }
}
