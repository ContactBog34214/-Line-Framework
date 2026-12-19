using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 输入采集用的有界环形缓冲（交错 float32 帧）。
/// <para>写满时丢弃最旧的数据（实时监听场景更合适）。线程安全（自己的锁）。</para>
/// </summary>
public sealed class InputRingBuffer
{
    private readonly object gate = new();
    private readonly int channels;
    private float[] buffer; // 以帧为单位
    private int head;
    private int count;

    public InputRingBuffer(int channels, int capacityFrames = 48000 * 2)
    {
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels));
        if (capacityFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        this.channels = channels;
        buffer = new float[capacityFrames * channels];
    }

    public int CapacityFrames => buffer.Length / channels;

    public int FramesAvailable
    {
        get
        {
            lock (gate)
                return count;
        }
    }

    /// <summary>写入交错 float32 帧（不满一帧的尾巴丢弃）；满时丢弃最旧数据。</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        int frames = samples.Length / channels;
        if (frames <= 0)
            return;

        lock (gate)
        {
            int cap = CapacityFrames;
            if (frames > cap)
            {
                samples = samples[((frames - cap) * channels)..];
                frames = cap;
            }

            if (count + frames > cap)
            {
                // 丢弃最旧的数据以腾出空间
                int drop = count + frames - cap;
                head = (head + drop) % cap;
                count -= drop;
            }

            int tail = (head + count) % cap;
            int first = Math.Min(frames, cap - tail);
            samples[..(first * channels)].CopyTo(buffer.AsSpan(tail * channels));
            if (first < frames)
                samples[(first * channels)..].CopyTo(buffer.AsSpan());
            count += frames;
        }
    }

    /// <summary>读出最多 <paramref name="destination"/>.Length / channels 帧。返回读到的帧数。</summary>
    public int Read(Span<float> destination)
    {
        int wantFrames = destination.Length / channels;
        if (wantFrames <= 0)
            return 0;

        lock (gate)
        {
            int frames = Math.Min(wantFrames, count);
            if (frames <= 0)
                return 0;

            int cap = CapacityFrames;
            int first = Math.Min(frames, cap - head);
            buffer.AsSpan(head * channels, first * channels).CopyTo(destination);
            if (first < frames)
                buffer.AsSpan(0, (frames - first) * channels).CopyTo(destination[(first * channels)..]);
            head = (head + frames) % cap;
            count -= frames;
            return frames;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            head = 0;
            count = 0;
        }
    }
}
