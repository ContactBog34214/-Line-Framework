using System.Collections.Concurrent;

namespace Line.Framework.Video;

/// <summary>
/// 视频解码器注册表：按注册顺序询问工厂，第一个能解的就用。
/// <para>
/// 核心不内置任何解码后端；默认后端的 FFmpeg 工厂通过
/// <c>VideoModule</c>（或手动调用 <see cref="Register"/>）注册进来。
/// </para>
/// </summary>
public static class VideoDecoders
{
    private static readonly List<IVideoDecoderFactory> factories = [];

    /// <summary>已注册的工厂（快照）。</summary>
    public static IReadOnlyList<IVideoDecoderFactory> Factories
    {
        get
        {
            lock (factories)
                return factories.ToArray();
        }
    }

    /// <summary>注册一个工厂（同一个实例重复注册只算一次；插到最前面优先匹配）。</summary>
    public static void Register(IVideoDecoderFactory factory, bool prepend = false)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (factories)
        {
            if (factories.Contains(factory))
                return;
            if (prepend)
                factories.Insert(0, factory);
            else
                factories.Add(factory);
        }
    }

    /// <summary>注销工厂。</summary>
    public static bool Unregister(IVideoDecoderFactory factory)
    {
        lock (factories)
            return factories.Remove(factory);
    }

    /// <summary>从文件路径创建解码器；没有可用工厂时抛 <see cref="NotSupportedException"/>。</summary>
    public static IVideoDecoder Open(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        IVideoDecoderFactory[] snapshot;
        lock (factories)
            snapshot = factories.ToArray();
        foreach (var f in snapshot)
        {
            if (f.CanDecode(path))
                return f.Open(path);
        }
        if (snapshot.Length == 0)
            throw new NotSupportedException(
                "没有注册任何视频解码器工厂（默认后端可用 VideoModule 或 VideoDecoders.Register(FfmpegVideoDecoderFactory) 注册）。"
            );
        throw new NotSupportedException($"没有能解码 '{path}' 的视频解码器。");
    }

    /// <summary>从流创建解码器；没有可用工厂时抛 <see cref="NotSupportedException"/>。</summary>
    public static IVideoDecoder Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        IVideoDecoderFactory[] snapshot;
        lock (factories)
            snapshot = factories.ToArray();
        foreach (var f in snapshot)
        {
            if (f.CanDecode(stream))
                return f.Open(stream);
        }
        if (snapshot.Length == 0)
            throw new NotSupportedException(
                "没有注册任何视频解码器工厂（默认后端可用 VideoModule 或 VideoDecoders.Register(FfmpegVideoDecoderFactory) 注册）。"
            );
        throw new NotSupportedException("没有能解码该流的视频解码器。");
    }
}
