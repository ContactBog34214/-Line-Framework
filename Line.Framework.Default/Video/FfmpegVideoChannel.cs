using System.Globalization;
using System.Text.Json;
using Line.Framework.Audio;
using Line.Framework.Video;
using TedToolkit.Annotations.Documentations;
using TedToolkit.Assertions;

namespace Line.Framework.Default.Video;

/// <summary>
/// FFmpeg 后端的视频通道（数据源）：探测封装（ffprobe）得到元数据，
/// 解码帧交给 <see cref="FfmpegVideoInstance"/>，音频轨交给 <see cref="FfmpegAudioStream"/>。
/// <para>
/// 从流/字节创建时数据会落到临时文件（进程退出前删掉），路径创建则直接用原文件。
/// </para>
/// </summary>
public sealed class FfmpegVideoChannel : IVideoChannel
{
    private readonly string path;
    private readonly string tempFile;
    private readonly VideoInfo info;
    private bool disposed;

    private FfmpegVideoChannel(string path, string tempFile, VideoInfo info)
    {
        this.path = path;
        this.tempFile = tempFile;
        this.info = info;
        foreach (var t in info.AudioTracks)
            tracks.Add(new Track(this, t));
    }

    /// <summary>从文件路径打开（不复制数据）。</summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> 为空。</exception>
    /// <exception cref="FileNotFoundException">文件不存在。</exception>
    public static FfmpegVideoChannel FromFile(
        [BeNonEmptyStringPrecondition(exceptionType: typeof(ArgumentException))] string path
    )
    {
        path.Must().BeNonEmptyString();
        if (!File.Exists(path))
            throw new FileNotFoundException("视频文件不存在。", path);
        return new FfmpegVideoChannel(path, null, Probe(path));
    }

    /// <summary>从编码字节打开：先落临时文件（扩展名取格式提示）。</summary>
    public static FfmpegVideoChannel FromEncodedData(byte[] data, string formatHint = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        string temp = NewTempPath(formatHint);
        try
        {
            File.WriteAllBytes(temp, data);
            return new FfmpegVideoChannel(temp, temp, Probe(temp));
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>从编码流打开：先读进临时文件。</summary>
    public static FfmpegVideoChannel FromEncodedStream(Stream encoded, string formatHint = null)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        string temp = NewTempPath(formatHint);
        try
        {
            using (var fs = File.Create(temp))
                encoded.CopyTo(fs);
            return new FfmpegVideoChannel(temp, temp, Probe(temp));
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static string NewTempPath(string formatHint) =>
        Path.Combine(
            Path.GetTempPath(),
            $"lf-video-{Guid.NewGuid():N}{FfmpegTools.SafeExtension(formatHint)}"
        );

    private static void TryDelete(string file)
    {
        try
        {
            if (file != null)
                File.Delete(file);
        }
        catch
        {
            // 临时文件删不掉不影响功能
        }
    }

    // ------------------------------------------------------------------ IVideoChannel

    public VideoInfo Info => info;

    public VideoFormat Format => info.Format;

    public TimeSpan Duration => info.Duration;

    public long FrameCount => info.FrameCount;

    public bool HasAudio => tracks.Count > 0;

    /// <summary>每条音轨都带自己的「描述 + 开流」：播放器可以给每条轨各建一个音频实例。</summary>
    public IReadOnlyList<IVideoAudioTrack> AudioTracks => tracks;

    public AudioFormat AudioFormat => AudioFormat.Float32;

    private List<IVideoAudioTrack> tracks = [];

    /// <summary>一条 FFmpeg 音轨：描述（Info）+ 按时间开 PCM 流（-map 0:a:N）。</summary>
    private sealed class Track : IVideoAudioTrack
    {
        private readonly FfmpegVideoChannel owner;

        internal Track(FfmpegVideoChannel owner, VideoAudioTrackInfo info)
        {
            this.owner = owner;
            Info = info;
        }

        public VideoAudioTrackInfo Info { get; }

        public AudioFormat Format => AudioFormat.Float32;

        public int Channels => Info.Channels;

        public int SampleRate => Info.SampleRate;

        public Stream OpenStream(TimeSpan start)
        {
            ObjectDisposedException.ThrowIf(owner.disposed, owner);
            return new FfmpegAudioStream(owner.path, Info.Channels, Info.SampleRate, start, Info.Index);
        }
    }

    public IVideo CreateVideo(VideoInstanceOptions options = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var instance = new FfmpegVideoInstance(this, path, options);
        return instance;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        TryDelete(tempFile);
    }

    // ------------------------------------------------------------------ 探测

    private static VideoInfo Probe(string path)
    {
        string json = FfmpegTools.RunCapture(
            "ffprobe",
            "-v error -show_entries "
                + "stream=codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,nb_frames,duration,bit_rate,channels,sample_rate"
                + ":stream_tags=language,title:stream_disposition=default"
                + ":format=duration,bit_rate,format_name -of json "
                + FfmpegTools.Quote(path),
            out int code
        );
        if (code != 0)
            throw new InvalidDataException($"ffprobe 无法解析视频：{json}");

        int width = 0,
            height = 0;
        double frameRate = 0,
            duration = -1;
        long frameCount = -1,
            bitrate = 0;
        string container = null;
        var audioTracks = new List<VideoAudioTrackInfo>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("streams", out var streams))
            {
                foreach (var s in streams.EnumerateArray())
                {
                    string type = GetString(s, "codec_type");
                    if (type == "video" && width == 0)
                    {
                        if (s.TryGetProperty("width", out var w))
                            width = w.GetInt32();
                        if (s.TryGetProperty("height", out var h))
                            height = h.GetInt32();
                        double fps = ParseRational(GetString(s, "avg_frame_rate"));
                        if (fps <= 0)
                            fps = ParseRational(GetString(s, "r_frame_rate"));
                        frameRate = fps > 0 ? fps : 0;
                        if (s.TryGetProperty("nb_frames", out var nb)
                            && long.TryParse(nb.GetString(), out var n)
                            && n > 0)
                            frameCount = n;
                        if (TryParseDouble(GetString(s, "duration"), out var d) && d > 0)
                            duration = d;
                        if (TryParseLong(GetString(s, "bit_rate"), out var br))
                            bitrate = br;
                    }
                    else if (type == "audio")
                    {
                        // 每条音频流都是独立的一条音轨（序号按出现顺序，对应 ffmpeg 的 -map 0:a:N）
                        int channels = 0,
                            sampleRate = 0;
                        if (s.TryGetProperty("channels", out var ch))
                            channels = ch.GetInt32();
                        if (s.TryGetProperty("sample_rate", out var sr)
                            && int.TryParse(sr.GetString(), out var rate))
                            sampleRate = rate;

                        string language = null,
                            title = null;
                        if (s.TryGetProperty("tags", out var tags))
                        {
                            language = GetString(tags, "language");
                            title = GetString(tags, "title");
                        }

                        bool isDefault = false;
                        if (s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("default", out var d))
                            isDefault = d.ValueKind == JsonValueKind.Number ? d.GetInt32() != 0 : false;

                        long trackBitrate = 0;
                        if (TryParseLong(GetString(s, "bit_rate"), out var tbr))
                            trackBitrate = tbr;

                        audioTracks.Add(
                            new VideoAudioTrackInfo
                            {
                                Index = audioTracks.Count,
                                Codec = GetString(s, "codec_name"),
                                Language = language,
                                Title = title,
                                Channels = channels,
                                SampleRate = sampleRate,
                                Bitrate = trackBitrate,
                                IsDefault = isDefault,
                            }
                        );
                    }
                }
            }

            if (root.TryGetProperty("format", out var fmt))
            {
                container = GetString(fmt, "format_name");
                if (duration <= 0 && TryParseDouble(GetString(fmt, "duration"), out var d) && d > 0)
                    duration = d;
                if (bitrate <= 0 && TryParseLong(GetString(fmt, "bit_rate"), out var br))
                    bitrate = br;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"ffprobe 输出无法解析：{ex.Message}", ex);
        }

        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"无法确定视频分辨率（ffprobe 输出：{json}）");

        if (frameCount < 0 && frameRate > 0 && duration > 0)
            frameCount = (long)Math.Round(duration * frameRate);

        return new VideoInfo
        {
            Format = new VideoFormat
            {
                Width = width,
                Height = height,
                PixelFormat = VideoPixelFormat.Rgba8,
                FrameRate = frameRate,
            },
            Duration = duration >= 0 ? TimeSpan.FromSeconds(duration) : TimeSpan.FromSeconds(-1),
            FrameCount = frameCount,
            Bitrate = bitrate,
            Container = container,
            HasAudio = audioTracks.Count > 0,
            AudioChannels = audioTracks.Count > 0 ? audioTracks[0].Channels : 0,
            AudioSampleRate = audioTracks.Count > 0 ? audioTracks[0].SampleRate : 0,
            AudioTracks = audioTracks,
        };
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool TryParseDouble(string s, out double value) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static bool TryParseLong(string s, out long value) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static double ParseRational(string s)
    {
        if (string.IsNullOrEmpty(s))
            return 0;
        int slash = s.IndexOf('/');
        if (slash < 0)
            return TryParseDouble(s, out var v) ? v : 0;
        if (
            TryParseDouble(s[..slash], out var num)
            && TryParseDouble(s[(slash + 1)..], out var den)
            && den != 0
        )
            return num / den;
        return 0;
    }
}
