using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// PCM 流 → float 帧的增量缓冲：按需从流里读取并按 <see cref="Format"/> 把样本转换成
/// 管线的 float（[-1,1]）存进内部数组；可定位流可一次性载入，或直接接管已有 float 数组。
/// <para>供 Channel 实现（含第三方后端）复用。</para>
/// </summary>
public sealed class PcmStreamBuffer
{
    private readonly Lock _lock = new();
    private readonly Stream stream;
    private readonly int channelCount;

    private AudioFormat format;
    private int bytesPerSample;
    private int frameBytes;

    private float[] data = [];
    private int head; // data 数组中活动窗口的起始帧偏移（惰性压缩，避免每次 trim 都拷贝整段）
    private int dataFrames; // 当前窗口内的帧数（有界，int 足够）
    private long baseFrame; // 窗口基址（绝对帧号，64 位防长时间流溢出）
    private bool eof;

    private int pendingBytes;
    private byte[] pending;
    private byte[] staging = [];

    /// <summary>接管一段已有的交错 float32 数据（不复制）。</summary>
    public PcmStreamBuffer(float[] samples, int channels)
    {
        stream = null;
        channelCount = channels;
        format = AudioFormat.Float32;
        bytesPerSample = sizeof(float);
        frameBytes = channels * bytesPerSample;
        data = samples;
        dataFrames = samples.Length / channels;
        eof = true;
        pending = new byte[frameBytes];
    }

    public PcmStreamBuffer(Stream stream, int channels, AudioFormat format = AudioFormat.Float32)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        channelCount = channels;
        ApplyFormat(format);
    }

    /// <summary>当前把流样本转换成 float 时按哪种样本格式解读。</summary>
    public AudioFormat Format
    {
        get
        {
            lock (_lock)
                return format;
        }
    }

    /// <summary>已从流里读取的总帧数（绝对上界；卸载不会改变它）。</summary>
    public long BufferedFrames
    {
        get
        {
            lock (_lock)
                return baseFrame + dataFrames;
        }
    }

    /// <summary>当前窗口的起始帧（绝对帧号）；可定位/全量载入时恒为 0。</summary>
    public long BaseFrame
    {
        get
        {
            lock (_lock)
                return baseFrame;
        }
    }

    public bool IsComplete
    {
        get
        {
            lock (_lock)
                return eof;
        }
    }

    /// <summary>
    /// 还没开始读取时更换样本格式（用于「指定解码格式」）；已有缓冲数据时抛异常。
    /// </summary>
    public void SetFormat(AudioFormat newFormat)
    {
        lock (_lock)
        {
            if (dataFrames > 0 || baseFrame > 0 || eof)
                throw new InvalidOperationException("已经开始读取数据，不能再更换格式。");
            ApplyFormat(newFormat);
        }
    }

    private void ApplyFormat(AudioFormat newFormat)
    {
        format = newFormat;
        bytesPerSample = newFormat.BytesPerSample();
        frameBytes = channelCount * bytesPerSample;
        pending = new byte[frameBytes];
        pendingBytes = 0;
    }

    /// <summary>确保第 frameIndex 帧已缓冲（必要时继续从流里读）。返回该帧当前是否可用。</summary>
    public bool EnsureFrame(long frameIndex)
    {
        lock (_lock)
        {
            if (frameIndex < baseFrame)
                return false; // 历史帧已被卸载
            if (frameIndex < baseFrame + dataFrames)
                return true;
            if (eof || stream == null)
                return false;
            Fill(frameIndex + 1);
            return frameIndex < baseFrame + dataFrames;
        }
    }

    /// <summary>读取样本（已转成 float）；越界返回 0。</summary>
    public float GetSample(long frame, int channel)
    {
        lock (_lock)
        {
            if (frame < baseFrame || frame >= baseFrame + dataFrames)
                return 0f;
            return data[(head + (int)(frame - baseFrame)) * channelCount + channel];
        }
    }

    /// <summary>可定位流：一次性读入全部 PCM。</summary>
    public void LoadAll()
    {
        lock (_lock)
        {
            const int chunkFrames = 4096;
            while (!eof && stream != null)
                Fill(baseFrame + dataFrames + chunkFrames);
        }
    }

    /// <summary>卸载第 <paramref name="frame"/> 帧之前的历史帧（流式缓冲自动卸载用）。</summary>
    public void TrimBefore(long frame)
    {
        lock (_lock)
        {
            if (frame <= baseFrame)
                return;

            // 卸载目标不能越过已缓冲的数据末尾（例如欠载期间位置被高倍速推得很远时）：
            // 否则 BufferedFrames = baseFrame + dataFrames 会虚报未读帧，时间轴错位。
            long bufferedEnd = baseFrame + dataFrames;
            if (frame > bufferedEnd)
                frame = bufferedEnd;
            if (frame <= baseFrame)
                return;

            int drop = (int)(frame - baseFrame);
            baseFrame += drop;
            dataFrames -= drop;
            head += drop;

            // 惰性压缩：头偏移积累到一定程度才搬移一次活动窗口（均摊 O(1)），
            // 而不是每次混音步都拷近 1 秒的历史 PCM。
            int capacityFrames = data.Length / channelCount;
            if (head > 0 && (head >= capacityFrames / 2 || head >= 8192))
            {
                int activeSamples = dataFrames * channelCount;
                if (activeSamples > 0)
                    Array.Copy(data, head * channelCount, data, 0, activeSamples);
                head = 0;
                if (capacityFrames > 16384 && activeSamples < capacityFrames * channelCount / 4)
                    Array.Resize(ref data, Math.Max(activeSamples, 8192 * channelCount));
            }
        }
    }

    /// <summary>丢弃全部缓冲（释放时用）。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            data = [];
            head = 0;
            dataFrames = 0;
            baseFrame = 0;
            eof = true;
            pendingBytes = 0;
        }
    }

    /// <summary>从流里读取直到达到目标帧数或 EOF（可轮询流暂时没数据时返回，不算结束）。</summary>
    private void Fill(long targetFrames)
    {
        const int chunkFrames = 4096;
        while (baseFrame + dataFrames < targetFrames && !eof && stream != null)
        {
            // 可轮询流（输入采集）：一次尽量多拿一块，减少加锁/轮询次数；
            // 普通流按需要的帧数读，避免无谓阻塞。
            int wantFrames = stream is IPollablePcmStream
                ? chunkFrames
                : (int)Math.Min(targetFrames - (baseFrame + dataFrames), chunkFrames);
            int wantBytes = wantFrames * frameBytes;
            if (staging.Length < wantBytes)
                staging = new byte[Math.Max(wantBytes, 4096)];

            Span<byte> dest = staging.AsSpan(0, wantBytes);
            int copied = 0;
            if (pendingBytes > 0)
            {
                pending.AsSpan(0, pendingBytes).CopyTo(dest);
                copied = pendingBytes;
            }

            int read;
            if (stream is IPollablePcmStream poll)
            {
                read = poll.PollRead(dest[copied..]);
                if (read <= 0)
                {
                    if (poll.IsEnded)
                    {
                        eof = true;
                        pendingBytes = 0;
                    }
                    // 没结束只是暂时没数据（欠载）：保留 pending 原样，等下一轮再读
                    break;
                }
            }
            else
            {
                read = stream.Read(dest[copied..]);
                if (read <= 0)
                {
                    eof = true;
                    pendingBytes = 0; // 不完整的尾帧丢弃
                    break;
                }
            }

            int total = copied + read;
            pendingBytes = 0; // pending 已被消费
            int frames = total / frameBytes;
            int remainder = total - frames * frameBytes;
            if (remainder > 0)
            {
                dest.Slice(frames * frameBytes, remainder).CopyTo(pending);
                pendingBytes = remainder;
            }

            AppendFrames(dest[..(frames * frameBytes)], frames);
            dataFrames += frames;
        }
    }

    /// <summary>把原始字节（恰好 frames 帧）转换成 float 追加进 data。</summary>
    /// <summary>把原始字节（恰好 frames 帧）转换成 float 追加进 data。</summary>
    private void AppendFrames(ReadOnlySpan<byte> raw, int frames)
    {
        int samples = frames * channelCount;
        int needFloats = (head + dataFrames + frames) * channelCount;
        if (data.Length < needFloats)
        {
            // 先压缩头部空闲区，再决定是否扩容
            if (head > 0)
            {
                int activeSamples = dataFrames * channelCount;
                if (activeSamples > 0)
                    Array.Copy(data, head * channelCount, data, 0, activeSamples);
                head = 0;
                needFloats = (dataFrames + frames) * channelCount;
            }
            if (data.Length < needFloats)
                Array.Resize(ref data, Math.Max(needFloats, data.Length * 2 + channelCount * 2048));
        }

        int baseFloat = (head + dataFrames) * channelCount;
        if (format == AudioFormat.Float32)
        {
            raw.CopyTo(MemoryMarshal.AsBytes(data.AsSpan()).Slice(baseFloat * sizeof(float), raw.Length));
            return;
        }

        for (int i = 0; i < samples; i++)
            data[baseFloat + i] = ConvertSample(raw, i * bytesPerSample);
    }

    private float ConvertSample(ReadOnlySpan<byte> raw, int offset)
    {
        switch (format)
        {
            case AudioFormat.UInt8:
                return (raw[offset] - 128) / 128f;
            case AudioFormat.Int16:
                return BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(offset, 2)) / 32768f;
            case AudioFormat.Int24:
                int v24 = raw[offset] | (raw[offset + 1] << 8) | (raw[offset + 2] << 16);
                if ((v24 & 0x800000) != 0)
                    v24 |= unchecked((int)0xFF000000);
                return v24 / 8388608f;
            case AudioFormat.Int32:
                return BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4)) / 2147483648f;
            case AudioFormat.Float32:
                return BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(offset, 4));
            case AudioFormat.Float64:
                return (float)BinaryPrimitives.ReadDoubleLittleEndian(raw.Slice(offset, 8));
            default:
                return 0f;
        }
    }
}
