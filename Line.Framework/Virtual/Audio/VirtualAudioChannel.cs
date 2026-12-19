using System.Runtime.InteropServices;
using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频数据：一段 PCM 流（<see cref="AudioFormat.Float32"/> 交错）+ 格式描述。
/// <para>
/// <b>可定位流</b>（文件/字节解码结果、可定位的 PCM 流）：构造时读入全部数据，
/// <see cref="Length"/> 为实际时长，可任意 seek。
/// <b>不可定位流</b>（例如输入采集流）：按需增量读取，未结束时
/// <see cref="Length"/> 为 <see cref="AudioMath.UnknownLength"/>（-1s），
/// 流结束后长度即为已读到的数据长度。
/// </para>
/// <para>
/// 释放语义：<see cref="Dispose"/> 后进入待释放态，已有 Audio 仍可用，
/// 最后一个 Audio 释放时才丢弃 PCM 数据并释放流。
/// </para>
/// </summary>
public class VirtualAudioChannel : IAudioChannel
{
    private const int BlockAlign = sizeof(float);

    private readonly VirtualAudioSystem system;
    private readonly Stream stream;
    private readonly bool ownsStream;
    private readonly bool seekable;

    private float[] data = [];
    private int dataFrames;
    private bool eof;
    private long lengthFrames = -1;
    private int liveAudios;
    private bool released;

    private int pendingBytes;
    private byte[] pending = [];

    public Stream Stream => stream;

    public AudioFormat Format { get; }

    public int ChannelCount { get; }

    public int SampleRate { get; }

    /// <summary>帧字节数（声道数 × 4）。</summary>
    private int FrameBytes => ChannelCount * BlockAlign;

    public TimeSpan Length =>
        lengthFrames < 0
            ? AudioMath.UnknownLength
            : TimeSpan.FromSeconds((double)lengthFrames / SampleRate);

    public bool IsDisposeRequested { get; private set; }

    /// <summary>已缓冲的总帧数（可定位流 = 全部帧数）。</summary>
    internal int BufferedFrames => dataFrames;

    /// <summary>流是否已读完。</summary>
    internal bool IsComplete => eof;

    /// <summary>是否能定位（决定是否支持任意 seek / 循环）。</summary>
    internal bool IsSeekable => seekable && !released;

    /// <summary>长度是否已知。</summary>
    internal bool HasFiniteLength => lengthFrames >= 0;

    /// <summary>可定位流允许 seek 的上界（帧）：长度已知用总帧数，否则用已缓冲帧数。</summary>
    internal int SeekUpperBound =>
        HasFiniteLength ? (int)Math.Min(lengthFrames, int.MaxValue) : dataFrames;

    internal VirtualAudioSystem System => system;

    /// <summary>
    /// 构造一个 PCM 流 Channel。
    /// <para>
    /// <paramref name="knownLengthFrames"/> ≥ 0 时长度直接按它算（文件 Channel 的
    /// 总帧数由解码器给出）；<paramref name="allowSeek"/> 为真时把非可定位的
    /// 「顺序 PCM 流」也当作可定位（内部缓冲从 0 起逐步增长，可回退到已缓冲位置）。
    /// </para>
    /// </summary>
    protected internal VirtualAudioChannel(
        VirtualAudioSystem system,
        Stream stream,
        AudioFormat format,
        int channels,
        int sampleRate,
        bool ownsStream = true,
        long knownLengthFrames = -1,
        bool allowSeek = false
    )
    {
        this.system = system;
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.ownsStream = ownsStream;
        Format = format;
        ChannelCount = channels;
        SampleRate = sampleRate;

        if (format != AudioFormat.Float32)
            throw new NotSupportedException($"虚拟音频套件仅支持 {AudioFormat.Float32}。");
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), "声道数必须大于 0。");
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "采样率必须大于 0。");

        pending = new byte[FrameBytes];

        // 解码结果（float[] 后端）：直接采用，不复制。
        if (stream is PcmFloatStream pcmFloat)
        {
            seekable = true;
            data = pcmFloat.Samples;
            dataFrames = data.Length / channels;
            eof = true;
            lengthFrames = dataFrames;
            return;
        }

        if (stream.CanSeek)
        {
            seekable = true;
            long bytes = Math.Max(0, stream.Length - stream.Position);
            lengthFrames = bytes / FrameBytes;
            LoadAll();
            return;
        }

        // 顺序流：默认不可定位；文件 Channel 传 allowSeek 走「缓冲增长 + 长度已知」模式
        seekable = allowSeek;
        if (knownLengthFrames >= 0)
            lengthFrames = knownLengthFrames;
    }

    /// <summary>可定位流：一次性读入全部 PCM。</summary>
    private void LoadAll()
    {
        const int chunkFrames = 4096;
        // 至少能容纳已知帧数
        int expectedFrames = (int)Math.Min(lengthFrames, int.MaxValue / FrameBytes);
        if (data.Length < expectedFrames * ChannelCount)
            Array.Resize(ref data, expectedFrames * ChannelCount);

        while (!eof && !released)
            Fill(dataFrames + chunkFrames);
        // 实际可读帧可能与长度不一致，以读到的为准
        lengthFrames = dataFrames;
        eof = true;
    }

    /// <summary>
    /// 确保第 <paramref name="frameIndex"/> 帧已缓冲（必要时从流里继续读）。
    /// 返回该帧当前是否可用。
    /// </summary>
    internal bool EnsureFrame(int frameIndex)
    {
        if (frameIndex < dataFrames)
            return true;
        if (eof || released)
            return false;
        Fill(frameIndex + 1);
        return frameIndex < dataFrames;
    }

    /// <summary>读取样本；越界返回 0。</summary>
    internal float GetSample(int frame, int channel)
    {
        if (frame < 0 || frame >= dataFrames)
            return 0f;
        return data[frame * ChannelCount + channel];
    }

    /// <summary>从流里读取直到达到目标帧数或 EOF。</summary>
    private void Fill(int targetFrames)
    {
        const int chunkFrames = 4096;
        while (dataFrames < targetFrames && !eof && !released)
        {
            int wantFrames = Math.Min(targetFrames - dataFrames, chunkFrames);

            int needFloats = (dataFrames + wantFrames) * ChannelCount;
            if (data.Length < needFloats)
                Array.Resize(ref data, Math.Max(needFloats, data.Length * 2 + ChannelCount * 2048));

            int byteStart = dataFrames * FrameBytes;
            int byteCapacity = wantFrames * FrameBytes;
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
                if (pendingBytes > 0)
                    pendingBytes = 0; // 不完整的尾帧丢弃
                break;
            }

            int total = copied + read;
            int frames = total / FrameBytes;
            int remainder = total - frames * FrameBytes;
            if (remainder > 0)
            {
                dest.Slice(frames * FrameBytes, remainder).CopyTo(pending);
                pendingBytes = remainder;
            }
            dataFrames += frames;
        }

        if (eof)
        {
            // 流结束后长度就确定了（未知长度流在此刻补上实际时长）
            lengthFrames = dataFrames;
        }
    }

    public IAudio CreateAudio(IAudioOutput output, IAudioGroup group = null)
    {
        if (output is not VirtualAudioOutput vOutput || vOutput.System != system)
            throw new ArgumentException("Output 必须属于同一音频系统。", nameof(output));
        if (vOutput.IsDisposed)
            throw new ObjectDisposedException(nameof(IAudioOutput));
        if (group != null)
        {
            if (group is not VirtualAudioGroup vGroup || vGroup.Output != output)
                throw new ArgumentException("Group 必须属于同一个 Output。", nameof(group));
            if (vGroup.IsDisposed)
                throw new ObjectDisposedException(nameof(IAudioGroup));
        }

        lock (system.Sync)
        {
            if (IsDisposeRequested || released)
                throw new ObjectDisposedException(nameof(IAudioChannel));

            VirtualAudio audio = new(system, this, vOutput, (VirtualAudioGroup)group);
            liveAudios++;
            if (group != null)
                ((VirtualAudioGroup)group).AddAudio(audio);
            return audio;
        }
    }

    public void Dispose()
    {
        lock (system.Sync)
        {
            if (IsDisposeRequested)
                return;
            IsDisposeRequested = true;
            if (liveAudios <= 0)
                ReleaseData();
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>由 Audio 释放时回调；最后一个存活 Audio 释放后若已请求释放则真正回收数据。</summary>
    internal void OnAudioDisposed()
    {
        lock (system.Sync)
        {
            if (liveAudios > 0)
                liveAudios--;
            if (liveAudios <= 0 && IsDisposeRequested)
                ReleaseData();
        }
    }

    private void ReleaseData()
    {
        if (released)
            return;
        released = true;
        data = [];
        dataFrames = 0;
        eof = true;
        if (ownsStream)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"[VirtualAudio] 释放 PCM 流异常：{ex}");
            }
        }
        system.RemoveChannel(this);
    }
}
