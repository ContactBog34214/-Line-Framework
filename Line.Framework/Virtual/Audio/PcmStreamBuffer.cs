using System.Runtime.InteropServices;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// PCM 流 → float 帧的增量缓冲：按需从流里读取（可定位流一次性载入，或直接接管已有数组），
/// 供 Channel 实现（含第三方后端）复用。
/// </summary>
public sealed class PcmStreamBuffer
{
    private readonly Stream stream;
    private readonly int channelCount;
    private readonly int frameBytes;

    private float[] data = [];
    private int dataFrames;
    private bool eof;

    private int pendingBytes;
    private byte[] pending;

    /// <summary>接管一段已有的交错 float 数据（不复制）。</summary>
    public PcmStreamBuffer(float[] samples, int channels)
    {
        stream = null;
        channelCount = channels;
        frameBytes = channels * sizeof(float);
        data = samples;
        dataFrames = samples.Length / channels;
        eof = true;
        pending = new byte[frameBytes];
    }

    public PcmStreamBuffer(Stream stream, int channels)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        channelCount = channels;
        frameBytes = channels * sizeof(float);
        pending = new byte[frameBytes];
    }

    public int BufferedFrames => dataFrames;

    public bool IsComplete => eof;

    /// <summary>确保第 frameIndex 帧已缓冲（必要时继续从流里读）。返回该帧当前是否可用。</summary>
    public bool EnsureFrame(int frameIndex)
    {
        if (frameIndex < dataFrames)
            return true;
        if (eof || stream == null)
            return false;
        Fill(frameIndex + 1);
        return frameIndex < dataFrames;
    }

    /// <summary>读取样本；越界返回 0。</summary>
    public float GetSample(int frame, int channel)
    {
        if (frame < 0 || frame >= dataFrames)
            return 0f;
        return data[frame * channelCount + channel];
    }

    /// <summary>可定位流：一次性读入全部 PCM。</summary>
    public void LoadAll()
    {
        const int chunkFrames = 4096;
        while (!eof && stream != null)
            Fill(dataFrames + chunkFrames);
    }

    /// <summary>丢弃全部缓冲（释放时用）。</summary>
    public void Reset()
    {
        data = [];
        dataFrames = 0;
        eof = true;
        pendingBytes = 0;
    }

    /// <summary>从流里读取直到达到目标帧数或 EOF。</summary>
    private void Fill(int targetFrames)
    {
        const int chunkFrames = 4096;
        while (dataFrames < targetFrames && !eof && stream != null)
        {
            int wantFrames = Math.Min(targetFrames - dataFrames, chunkFrames);

            int needFloats = (dataFrames + wantFrames) * channelCount;
            if (data.Length < needFloats)
                Array.Resize(ref data, Math.Max(needFloats, data.Length * 2 + channelCount * 2048));

            int byteStart = dataFrames * frameBytes;
            int byteCapacity = wantFrames * frameBytes;
            Span<byte> dest = MemoryMarshal.AsBytes(data.AsSpan()).Slice(byteStart, byteCapacity);

            int copied = 0;
            if (pendingBytes > 0)
            {
                pending.AsSpan(0, pendingBytes).CopyTo(dest);
                copied = pendingBytes;
                pendingBytes = 0;
            }

            int read = stream.Read(dest[copied..]);
            if (read <= 0)
            {
                eof = true;
                pendingBytes = 0; // 不完整的尾帧丢弃
                break;
            }

            int total = copied + read;
            int frames = total / frameBytes;
            int remainder = total - frames * frameBytes;
            if (remainder > 0)
            {
                dest.Slice(frames * frameBytes, remainder).CopyTo(pending);
                pendingBytes = remainder;
            }
            dataFrames += frames;
        }
    }
}
