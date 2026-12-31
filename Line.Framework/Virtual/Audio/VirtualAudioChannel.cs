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
public class VirtualAudioChannel : IAudioChannel, IPcmChannelSource
{
    private readonly SoftwareAudioSystem system;
    private readonly Stream stream;
    private readonly bool ownsStream;
    private readonly bool seekable;
    private readonly PcmStreamBuffer buffer;

    private long lengthFrames = -1;
    private int liveAudios;
    private bool released;

    // 流式 Channel 的已消费帧卸载：记录每个存活 Audio 的当前位置（持系统锁访问）。
    private readonly Dictionary<VirtualAudio, double> livePositions = new();

    public Stream Stream => stream;

    public AudioFormat Format { get; }

    public int ChannelCount { get; }

    public int SampleRate { get; }

    public TimeSpan Length =>
        EffectiveLengthFrames() is var frames && frames >= 0
            ? TimeSpan.FromSeconds((double)frames / SampleRate)
            : AudioMath.UnknownLength;

    public bool IsDisposeRequested { get; private set; }

    internal SoftwareAudioSystem System => system;

    /// <summary>
    /// 构造一个 PCM 流 Channel。
    /// <para>
    /// <paramref name="knownLengthFrames"/> ≥ 0 时长度直接按它算（文件 Channel 的
    /// 总帧数由解码器给出）；<paramref name="allowSeek"/> 为真时把非可定位的
    /// 「顺序 PCM 流」也当作可定位（内部缓冲从 0 起逐步增长，可回退到已缓冲位置）。
    /// </para>
    /// </summary>
    protected internal VirtualAudioChannel(
        SoftwareAudioSystem system,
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

        _ = format.BytesPerSample(); // 校验格式有效
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), "声道数必须大于 0。");
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "采样率必须大于 0。");

        // 解码结果（float[] 后端）：直接采用，不复制。
        if (stream is PcmFloatStream pcmFloat && format == AudioFormat.Float32)
        {
            seekable = true;
            buffer = new PcmStreamBuffer(pcmFloat.Samples, channels);
            lengthFrames = buffer.BufferedFrames;
            return;
        }

        buffer = new PcmStreamBuffer(stream, channels, format);

        if (stream.CanSeek)
        {
            seekable = true;
            long bytes = Math.Max(0, stream.Length - stream.Position);
            lengthFrames = bytes / (channels * sizeof(float));
            buffer.LoadAll();
            lengthFrames = buffer.BufferedFrames;
            return;
        }

        // 顺序流：默认不可定位；文件 Channel 传 allowSeek 走「缓冲增长 + 长度已知」模式
        seekable = allowSeek;
        if (knownLengthFrames >= 0)
            lengthFrames = knownLengthFrames;
    }

    private long EffectiveLengthFrames()
    {
        if (lengthFrames >= 0)
            return lengthFrames;
        // 未知长度的流在读完后就确定了
        return buffer.IsComplete ? buffer.BufferedFrames : -1;
    }

    // ---- IPcmChannelSource 显式实现（供混音引擎使用） ----

    int IPcmChannelSource.BufferedFrames => buffer.BufferedFrames;

    bool IPcmChannelSource.IsComplete => buffer.IsComplete;

    bool IPcmChannelSource.IsSeekable => seekable && !released;

    bool IPcmChannelSource.HasFiniteLength => EffectiveLengthFrames() >= 0;

    int IPcmChannelSource.SeekUpperBound =>
        EffectiveLengthFrames() is var frames && frames >= 0
            ? (int)Math.Min(frames, int.MaxValue)
            : buffer.BufferedFrames;

    bool IPcmChannelSource.EnsureFrame(int frameIndex) => buffer.EnsureFrame(frameIndex);

    float IPcmChannelSource.GetSample(int frame, int channel) => buffer.GetSample(frame, channel);

    void IPcmChannelSource.OnAudioDisposed() => OnAudioDisposed();

    int IPcmChannelSource.BaseFrame => buffer.BaseFrame;

    void IPcmChannelSource.ReportPosition(VirtualAudio audio, double positionFrames)
    {
        if (seekable || released)
            return; // 可定位 Channel 需要保留全部数据
        livePositions[audio] = positionFrames;
        TrimConsumed();
    }

    /// <summary>卸载所有存活 Audio 都已消费的历史帧（保留 1 秒余量；没有存活 Audio 时卸到流头）。</summary>
    private void TrimConsumed()
    {
        if (seekable || released)
            return;

        double min = double.MaxValue;
        List<VirtualAudio> dead = null;
        foreach (var kv in livePositions)
        {
            if (kv.Key.IsDisposed)
            {
                (dead ??= []).Add(kv.Key);
                continue;
            }
            if (kv.Value < min)
                min = kv.Value;
        }
        if (dead != null)
            foreach (var d in dead)
                livePositions.Remove(d);

        int margin = Math.Max(0, SampleRate); // 1 秒余量（给插值/微小回退留空间）
        int target = min == double.MaxValue
            ? buffer.BufferedFrames
            : (int)Math.Floor(min) - margin;
        if (target > buffer.BaseFrame)
            buffer.TrimBefore(target);
    }

    public IAudio CreateAudio(IAudioOutput output, IAudioGroup group = null)
    {
        lock (system.Sync)
        {
            if (IsDisposeRequested || released)
                throw new ObjectDisposedException(nameof(IAudioChannel));

            VirtualAudio audio = system.CreateAudioCore(this, output, group);
            liveAudios++;
            // 立即登记初始位置：即使新实例还没开始播放，也不能让其它实例的消费把它接管的
            // 历史帧卸载掉（否则它开始播放时读到的全是已卸载的帧，流式 Channel 永久静音）。
            if (!seekable && !released)
                livePositions[audio] = buffer.BaseFrame;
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
            TrimConsumed();
            if (liveAudios <= 0 && IsDisposeRequested)
                ReleaseData();
        }
    }

    private void ReleaseData()
    {
        if (released)
            return;
        released = true;
        buffer.Reset();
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
