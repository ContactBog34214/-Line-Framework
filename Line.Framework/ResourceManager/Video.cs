using Line.Framework.Resource;
using Line.Framework.Video;

namespace Line.Framework.Resource.Video;

/// <summary>
/// 视频资源：包装一个按需打开的 <see cref="VideoHandle"/>（内部持有 <see cref="IVideoDecoder"/>）。
/// <para>
/// 与 <c>RAudio</c> 同构：Create 时只把数据（byte[] / 格式字符串）存下来，
/// 解码（打开子进程 / 解析封装）延迟到 <see cref="Load"/>；
/// 重载代价是重新拉起解码器，允许自动回收（<see cref="CanBeFree"/> = true）。
/// </para>
/// </summary>
public sealed class RVideo : IResource
{
    private readonly Func<IVideoDecoder> openDecoder;
    private VideoHandle handle;
    private bool disposed;

    /// <summary>
    /// 构造视频资源。
    /// </summary>
    /// <param name="openDecoder">
    /// 打开解码器的工厂（由 <see cref="TVideo"/> 按「格式 + 数据」或「文件路径」提供）。
    /// 每次调用必须返回<b>新的</b>解码器实例（Release 后 Load 会再次调用）。
    /// </param>
    public RVideo(Func<IVideoDecoder> openDecoder)
    {
        this.openDecoder = openDecoder ?? throw new ArgumentNullException(nameof(openDecoder));
    }

    public bool IsLoaded => handle != null;

    public bool CanBeFree => true;

    /// <summary>使用句柄（<see cref="VideoHandle"/>）。</summary>
    public object GetHandle() => handle;

    /// <summary>
    /// 装载：立即返回。<see cref="VideoHandle"/> 构造函数只启动后台解码线程，
    /// 真正耗时的「拉起解码器 / 探测封装 / 解首帧」在后台线程完成（不阻塞调用线程）。
    /// </summary>
    public Task Load()
    {
        if (handle != null)
            return Task.CompletedTask;
        handle = new VideoHandle(openDecoder);
        return Task.CompletedTask;
    }

    /// <summary>释放句柄（立即返回；解码器由后台线程退出前释放），保留数据以便再次加载。</summary>
    public Task Release()
    {
        handle?.Dispose();
        handle = null;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Release().GetAwaiter().GetResult();
    }
}

/// <summary>
/// 视频资源构建器：按「格式 + 数据」或「文件路径」把输入装成 <see cref="RVideo"/>。
/// <para>
/// 与音频一样默认走「格式 + 数据」：<see cref="Create(Stream)"/> 把流读成 byte[]，
/// 打开方式由 <paramref name="openByFormat"/> 的 format 参数决定（如 <c>"mp4"</c> / <c>"mkv"</c> /
/// <c>"webm"</c>），具体解码由 <see cref="IVideoDecoderFactory"/> 的实现自己认
/// （Default 后端目前对格式只做提示，交给 ffmpeg 子进程识别封装）。
/// </para>
/// </summary>
public sealed class TVideo : ResourceType
{
    private readonly Func<string, byte[], IVideoDecoder> openByFormat;
    private readonly Func<string, IVideoDecoder> openByPath;

    /// <summary>
    /// 构造视频资源类型。
    /// </summary>
    /// <param name="openByFormat">
    /// (format, data) → 解码器；Default 的实现把数据落临时文件后交给 ffmpeg
    /// （格式字符串只作提示/选择后端用，ffmpeg 自己识别封装）。
    /// </param>
    /// <param name="openByPath">
    /// path → 解码器；可选。提供后 <see cref="Open(string)"/> 可直接打开文件
    /// （不复制数据，交给 ffmpeg 从路径读）；null 时只支持「格式 + 数据」。
    /// </param>
    public TVideo(Func<string, byte[], IVideoDecoder> openByFormat, Func<string, IVideoDecoder> openByPath = null)
    {
        this.openByFormat = openByFormat ?? throw new ArgumentNullException(nameof(openByFormat));
        this.openByPath = openByPath;
    }

    /// <summary>
    /// 按「格式 + 数据」打开（不经资源管理器，直接拿句柄）。立即返回：
    /// 解码器在后台线程打开，不阻塞调用方。
    /// </summary>
    public VideoHandle Open(string format, byte[] data) => new(() => openByFormat(format, data));

    /// <summary>按文件路径打开（需要构造时提供 openByPath）。立即返回，解码器后台打开。</summary>
    public VideoHandle Open(string path)
    {
        if (openByPath == null)
            throw new InvalidOperationException(
                "此 TVideo 未提供按路径打开的实现（构造时 openByPath 为 null）。"
            );
        return new VideoHandle(() => openByPath(path));
    }

    /// <summary>默认创建：把流读成 byte[]（资源管理器走这条路径），格式默认 "mp4"。</summary>
    public override Task<IResource> Create(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] data = ms.ToArray();
        return Task.FromResult<IResource>(new RVideo(() => openByFormat(DefaultFormat, data)));
    }

    /// <summary>按指定格式 + 数据创建资源（不经资源管理器也可以直接用）。</summary>
    public IResource Create(string format, byte[] data) =>
        new RVideo(() => openByFormat(format, data));

    /// <summary>按文件路径创建资源（不复制数据，解码器直接从路径读；需要提供 openByPath）。</summary>
    public IResource CreateFromPath(string path)
    {
        if (openByPath == null)
            throw new InvalidOperationException(
                "此 TVideo 未提供按路径打开的实现（构造时 openByPath 为 null）。"
            );
        return new RVideo(() => openByPath(path));
    }

    /// <summary>默认格式提示。实际封装识别交给解码后端（Default 后端是 ffmpeg，它自识别）。</summary>
    public const string DefaultFormat = "mp4";
}
