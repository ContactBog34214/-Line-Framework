using Line.Framework.Audio;
using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// 「解码后的原始帧数据 + 格式」的通道：不依赖任何外部工具，
/// 直接按 <see cref="VideoFormat.FrameBytes"/> 从流里一帧一帧读。
/// <para>
/// 可定位的流支持随机取帧、也能被多个实例复用（每个实例各自按帧序号读，
/// 读取位置互不影响）；不可定位的流只能顺序播，且只允许<b>一个</b>实例。
/// </para>
/// <para>没有音频轨。</para>
/// </summary>
public sealed class RawVideoChannel : IVideoChannel
{
    private readonly RawFrameSource source;
    private readonly VideoFormat format;
    private readonly VideoInfo info;
    private readonly long frameCount;

    public RawVideoChannel(Stream rawFrames, VideoFormat format)
    {
        if (rawFrames == null)
            throw new ArgumentNullException(nameof(rawFrames));
        this.format = format ?? throw new ArgumentNullException(nameof(format));
        if (format.Width <= 0 || format.Height <= 0)
            throw new ArgumentException("VideoFormat 的宽高必须为正。", nameof(format));

        source = new RawFrameSource(rawFrames, format);
        frameCount = source.FrameCount;
        info = new VideoInfo
        {
            Format = format,
            Duration =
                frameCount >= 0 && format.FrameRate > 0
                    ? TimeSpan.FromSeconds(frameCount / format.FrameRate)
                    : TimeSpan.FromSeconds(-1),
            FrameCount = frameCount,
            Bitrate = 0,
            Container = "raw",
            HasAudio = false,
        };
    }

    public VideoInfo Info => info;

    public VideoFormat Format => format;

    public TimeSpan Duration => info.Duration;

    public long FrameCount => frameCount;

    public bool HasAudio => false;

    public IReadOnlyList<VideoAudioTrackInfo> AudioTracks => [];

    public int AudioTrackCount => 0;

    public AudioFormat AudioFormat => AudioFormat.Float32;

    public int AudioChannelCount => 0;

    public int AudioSampleRate => 0;

    public int GetAudioChannelCount(int track) => 0;

    public int GetAudioSampleRate(int track) => 0;

    public Stream OpenAudioStream() => throw new InvalidOperationException("原始帧通道没有音频轨。");

    public Stream OpenAudioStream(TimeSpan start) => OpenAudioStream();

    public Stream OpenAudioStream(int track, TimeSpan start) => OpenAudioStream();

    public IVideo CreateVideo(VideoInstanceOptions options = null) => source.CreateInstance(this, options);

    public void Dispose()
    {
        // 流的所有权归调用方（通道只是借来读），不在这里释放
    }
}

/// <summary>
/// 原始帧的读取状态（通道持有）：可定位流用「偏移 + 锁」的方式支持多实例各自读自己的帧
/// （共享同一个 Stream 的读位置会被实例互相破坏）；不可定位流只允许单实例顺序读。
/// </summary>
internal sealed class RawFrameSource
{
    private readonly Stream stream;
    private readonly object gate = new();
    private readonly int frameBytes;
    private readonly long startOffset;
    private readonly long frameCount;
    private int singleInstanceTaken;

    internal RawFrameSource(Stream stream, VideoFormat format)
    {
        this.stream = stream;
        frameBytes = Math.Max(1, format.FrameBytes);
        // 起始偏移：数据可能不是从流位置 0 开始的（调用方先读过文件头再交进来），
        // 帧数计算与所有定位都必须基于它，否则会读到错位的数据。
        startOffset = stream.CanSeek ? stream.Position : 0;
        frameCount = stream.CanSeek ? Math.Max(0, (stream.Length - startOffset) / frameBytes) : -1;
    }

    internal long FrameCount => frameCount;

    internal RawVideoInstance CreateInstance(IVideoChannel channel, VideoInstanceOptions options)
    {
        if (!stream.CanSeek && Interlocked.Exchange(ref singleInstanceTaken, 1) != 0)
            throw new InvalidOperationException("不可定位的原始帧流只能创建一个播放实例。");
        return new RawVideoInstance(channel, this, options);
    }

    /// <summary>实例释放时归还名额（只对不可定位流的单实例限制有意义）。</summary>
    internal void ReleaseInstance()
    {
        if (!stream.CanSeek)
            Interlocked.Exchange(ref singleInstanceTaken, 0);
    }

    /// <summary>读第 <paramref name="index"/> 帧到 <paramref name="destination"/>。</summary>
    internal bool TryRead(long index, byte[] destination)
    {
        lock (gate)
        {
            if (stream.CanSeek)
            {
                long offset = startOffset + index * frameBytes;
                if (offset < 0 || offset + frameBytes > stream.Length)
                    return false;
                stream.Position = offset;
            }

            int total = 0;
            while (total < frameBytes)
            {
                int read = stream.Read(destination, total, frameBytes - total);
                if (read <= 0)
                    return false;
                total += read;
            }
            return true;
        }
    }
}

/// <summary>原始帧通道的播放实例：按自己的帧序号读帧。</summary>
internal sealed class RawVideoInstance : VideoInstanceBase
{
    private readonly RawFrameSource source;
    private readonly VideoFormat format;
    private long nextIndex;

    internal RawVideoInstance(IVideoChannel channel, RawFrameSource source, VideoInstanceOptions options)
        : base(channel, options)
    {
        this.source = source;
        format = channel.Format;
        StartWorker();
    }

    protected override bool TryDecodeFrame(byte[] destination, out TimeSpan time, out long index)
    {
        long i = nextIndex;
        if (!source.TryRead(i, destination))
        {
            time = TimeSpan.Zero;
            index = 0;
            return false;
        }
        nextIndex = i + 1;
        index = i;
        time = format.IndexToTime(i);
        return true;
    }

    protected override void SeekCore(TimeSpan position)
    {
        if (source.FrameCount < 0)
            return; // 不可定位的流：定位请求忽略（继续顺序解码）
        long index = Math.Max(0, format.TimeToIndex(position));
        if (source.FrameCount > 0 && index >= source.FrameCount)
            index = source.FrameCount - 1;
        nextIndex = index;
    }

    protected override void ResetCore() => SeekCore(TimeSpan.Zero);

    protected override void ReleaseCore()
    {
        // 流所有权归调用方，这里不释放；但要把不可定位流的单实例名额还回去
        source.ReleaseInstance();
    }
}
