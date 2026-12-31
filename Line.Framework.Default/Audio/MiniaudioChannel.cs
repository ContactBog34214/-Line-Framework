using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 后端的普通 PCM Channel：直接包装调用方给出的 PCM 流（指定格式），
/// 不继承 <see cref="VirtualAudioChannel"/>（它不是虚拟后端的 Channel）。
/// <para>
/// 可定位流（文件/字节/可定位 PCM 流）在创建时读入全部数据、长度已知、可任意 seek；
/// 不可定位流按需增量读取，长度未知时返回 <see cref="AudioMath.UnknownLength"/>（-1s）。
/// </para>
/// <para>
/// 释放语义：<see cref="Dispose"/> 后进入待释放态，已有 Audio 仍可用，
/// 最后一个 Audio 释放时才丢弃 PCM 数据并释放流。
/// </para>
/// </summary>
public class MiniaudioChannel : IAudioChannel, IPcmChannelSource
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

    public AudioFormat Format { get; private set; }

    public int ChannelCount { get; }

    public int SampleRate { get; }

    public TimeSpan Length =>
        EffectiveLengthFrames() is var frames && frames >= 0
            ? TimeSpan.FromSeconds((double)frames / SampleRate)
            : AudioMath.UnknownLength;

    public bool IsDisposeRequested { get; private set; }

    /// <param name="stream">PCM 流（所有随 Channel 一起释放）。</param>
    /// <param name="format">样本格式，当前仅支持 <see cref="AudioFormat.Float32"/>。</param>
    /// <param name="knownLengthFrames">已知总帧数（-1 = 未知，之后以流结束时的已读帧数为准）。</param>
    /// <param name="allowSeek">非可定位流是否也按可定位处理（缓冲从 0 起增长）。</param>
    internal MiniaudioChannel(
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

        seekable = allowSeek;
        if (knownLengthFrames >= 0)
            lengthFrames = knownLengthFrames;
    }

    /// <summary>
    /// 更换样本格式（只能在开始读取之前；同时通知缓冲按新格式解读字节）。
    /// </summary>
    protected void ChangeFormat(AudioFormat format)
    {
        buffer.SetFormat(format);
        Format = format;
    }

    /// <summary>当前样本格式是否仍可更换（尚未开始读取）。</summary>
    protected bool CanChangeFormat => buffer.BufferedFrames == 0 && !buffer.IsComplete;

    private long EffectiveLengthFrames()
    {
        if (lengthFrames >= 0)
            return lengthFrames;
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
            return;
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

        int margin = Math.Max(0, SampleRate);
        int target = min == double.MaxValue
            ? buffer.BufferedFrames
            : (int)Math.Floor(min) - margin;
        if (target > buffer.BaseFrame)
            buffer.TrimBefore(target);
    }

    public IAudio CreateAudio(IAudioOutput output, IAudioGroup group = null)
    {
        lock (system.SyncRoot)
        {
            if (IsDisposeRequested || released)
                throw new ObjectDisposedException(nameof(IAudioChannel));

            VirtualAudio audio = system.CreateAudioCore(this, output, group);
            liveAudios++;
            // 立即登记初始位置：未开始播放的新实例也必须参与卸载下限计算。
            if (!seekable && !released)
                livePositions[audio] = buffer.BaseFrame;
            return audio;
        }
    }

    public void Dispose()
    {
        lock (system.SyncRoot)
        {
            if (IsDisposeRequested)
                return;
            IsDisposeRequested = true;
            if (liveAudios <= 0)
                ReleaseData();
        }
        GC.SuppressFinalize(this);
    }

    internal void OnAudioDisposed()
    {
        lock (system.SyncRoot)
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
                Log.Error($"[Miniaudio] 释放 PCM 流异常：{ex}");
            }
        }
        system.RemoveChannel(this);
    }
}
