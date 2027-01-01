using Line.Framework.Audio;
using Line.Framework.Video;

namespace Line.Framework.Default.Video;

/// <summary>
/// 「解码后的原始帧数据 + 格式」的通道：不依赖任何外部工具，
/// 直接按 <see cref="VideoFormat.FrameBytes"/> 从流里一帧一帧读。
/// <para>
/// 可定位的流支持随机取帧；不可定位的流只能顺序播（定位请求会被忽略）。
/// 没有音频轨。
/// </para>
/// </summary>
public sealed class RawVideoChannel : IVideoChannel
{
    private readonly Stream frames;
    private readonly VideoFormat format;
    private readonly VideoInfo info;
    private readonly long frameCount;
    private readonly long startOffset;

    public RawVideoChannel(Stream rawFrames, VideoFormat format)
    {
        frames = rawFrames ?? throw new ArgumentNullException(nameof(rawFrames));
        this.format = format ?? throw new ArgumentNullException(nameof(format));
        if (format.Width <= 0 || format.Height <= 0)
            throw new ArgumentException("VideoFormat 的宽高必须为正。", nameof(format));

        // 起始偏移：数据可能不是从流位置 0 开始的（调用方先读过文件头再交进来），
        // 帧数计算与所有定位都必须基于它，否则会读到错位的数据。
        startOffset = frames.CanSeek ? frames.Position : 0;
        frameCount = frames.CanSeek ? Math.Max(0, (frames.Length - startOffset) / format.FrameBytes) : -1;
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

    public AudioFormat AudioFormat => AudioFormat.Float32;

    public int AudioChannelCount => 0;

    public int AudioSampleRate => 0;

    public Stream OpenAudioStream() => throw new InvalidOperationException("原始帧通道没有音频轨。");

    public IVideo CreateVideo(VideoInstanceOptions options = null) =>
        new RawVideoInstance(this, frames, format, startOffset, options);

    public void Dispose()
    {
        // 流的所有权归调用方（通道只是借来读），不在这里释放
    }
}

/// <summary>原始帧通道的播放实例：从流里顺序读帧。</summary>
internal sealed class RawVideoInstance : VideoInstanceBase
{
    private readonly Stream stream;
    private readonly VideoFormat format;
    private readonly long startOffset;
    private long nextIndex;

    internal RawVideoInstance(
        IVideoChannel channel,
        Stream stream,
        VideoFormat format,
        long startOffset,
        VideoInstanceOptions options
    )
        : base(channel, options)
    {
        this.stream = stream;
        this.format = format;
        this.startOffset = startOffset;
        StartWorker();
    }

    protected override bool TryDecodeFrame(byte[] destination, out TimeSpan time, out long index)
    {
        int total = 0;
        int frameBytes = destination.Length;
        while (total < frameBytes)
        {
            int read = stream.Read(destination, total, frameBytes - total);
            if (read <= 0)
            {
                time = TimeSpan.Zero;
                index = 0;
                return false;
            }
            total += read;
        }
        index = nextIndex++;
        time = format.IndexToTime(index);
        return true;
    }

    protected override void SeekCore(TimeSpan position)
    {
        if (!stream.CanSeek)
            return; // 不可定位的流：定位请求忽略（继续顺序解码）

        int frameBytes = Math.Max(1, format.FrameBytes);
        long frames = Math.Max(0, (stream.Length - startOffset) / frameBytes);
        long index = Math.Max(0, format.TimeToIndex(position));
        if (index >= frames)
            index = Math.Max(0, frames - 1);
        stream.Position = startOffset + index * frameBytes;
        nextIndex = index;
    }

    protected override void ResetCore() => SeekCore(TimeSpan.Zero);

    protected override void ReleaseCore()
    {
        // 流所有权归调用方，这里不释放
    }
}
