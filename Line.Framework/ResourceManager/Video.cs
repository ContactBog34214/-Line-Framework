using Line.Framework.Resource;
using Line.Framework.Video;

namespace Line.Framework.Resource.Video;

/// <summary>
/// 视频资源：包装一个按需打开的 <see cref="IVideoChannel"/>（视频数据源）。
/// <para>
/// 与 <c>RAudio</c> 同构：<see cref="TVideo"/> 的 Create 只把输入（编码数据 / 文件路径）
/// 记下来，真正拉解码器/探测封装延迟到 <see cref="Load"/>；
/// <see cref="GetHandle"/> 返回的就是 <see cref="IVideoChannel"/>
/// （和 <c>RAudio.GetHandle()</c> 返回 <c>IAudioChannel</c> 一致）。
/// </para>
/// <para>
/// 允许自动回收（<see cref="CanBeFree"/> = true）：<see cref="Release"/> 释放通道后，
/// 下次访问会重新打开。
/// </para>
/// </summary>
public sealed class RVideo : IResource
{
    private readonly Func<IVideoChannel> open;
    private IVideoChannel channel;
    private volatile bool disposed; // 后台 Load 线程会读它，必须 volatile

    /// <summary>释放代数：每次 Release 自增。在途的 Load 完成后若发现代数变了，就丢弃自己打开的通道。</summary>
    private int generation;

    /// <param name="open">打开通道的工厂（每次调用都要返回新的通道实例）。</param>
    public RVideo(Func<IVideoChannel> open)
    {
        this.open = open ?? throw new ArgumentNullException(nameof(open));
    }

    public bool IsLoaded => channel != null;

    public bool CanBeFree => true;

    /// <summary>使用句柄（<see cref="IVideoChannel"/>）。</summary>
    public object GetHandle() => channel;

    /// <summary>
    /// 装载：打开通道（拉起 ffprobe 探测封装 + 音频信息）。
    /// <para>
    /// <b>真正的探测放在后台线程</b>（返回未完成的 Task）：资源管理器在渲染线程上调
    /// <c>GetResource</c> 时，正是靠「Task 还没完成 → 这一帧跳过、下一帧重试」来保持不卡顿的；
    /// 同步探测会把渲染线程卡住几百毫秒。
    /// </para>
    /// </summary>
    public Task Load()
    {
        if (channel != null)
            return Task.CompletedTask;
        int startedAt = Volatile.Read(ref generation);
        return Task.Run(() =>
        {
            // 并发 Load 只保留第一个结果
            var c = open();
            if (Interlocked.CompareExchange(ref channel, c, null) != null)
            {
                c.Dispose();
                return;
            }
            // 探测期间被 Dispose/Release 了：后台任务不能把通道又写回一个已释放的资源，
            // 否则 IsLoaded 会变回 true 且这个通道再也没人释放。
            // 注意只清「自己写进去的那个」通道（CompareExchange 按值交换）：
            // 直接 Release() 会把另一个并发 Load 刚写好的有效通道也取走释放。
            if (disposed || Volatile.Read(ref generation) != startedAt)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref channel, null, c), c))
                    c.Dispose();
            }
        });
    }

    /// <summary>释放通道（保留输入数据，之后可以再次 Load）。</summary>
    public Task Release()
    {
        // 代数 +1：让还没跑完的 Load 知道「你那次打开已经作废了」
        Interlocked.Increment(ref generation);
        var c = Interlocked.Exchange(ref channel, null);
        c?.Dispose();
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
/// 视频资源构建器：把「编码数据 / 文件路径」装成 <see cref="RVideo"/>（打开延迟到 Load）。
/// <para>
/// 真正的解码由 <see cref="IVideoBackend"/> 负责（默认后端是 FFmpeg）。
/// </para>
/// </summary>
public sealed class TVideo : ResourceType
{
    private readonly IVideoBackend backend;

    /// <param name="backend">视频后端（默认后端的 <c>FfmpegVideoBackend</c>）。</param>
    public TVideo(IVideoBackend backend)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    /// <summary>默认创建：把流读成 byte[]（编码数据），格式由后端自己识别封装。</summary>
    public override Task<IResource> Create(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Task.FromResult<IResource>(Create(ms.ToArray()));
    }

    /// <summary>按编码字节创建资源。</summary>
    public IResource Create(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        return new RVideo(() => backend.FromEncodedData(data));
    }

    /// <summary>
    /// 按文件路径创建资源（<b>不复制数据</b>，解码器直接读文件 —— 大视频走这条）。
    /// </summary>
    public IResource CreateFromPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        return new RVideo(() => backend.FromFile(path));
    }
}
