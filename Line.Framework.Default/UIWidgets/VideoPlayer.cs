using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Resource.Video;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 基础视频控件：从资源管理器（或显式注入）取 <see cref="VideoHandle"/>，
/// 每换一帧把 RGBA 像素上载进自建的 <see cref="ITexture"/> 并铺满控件。
/// <para>
/// 生命周期：<see cref="VideoId"/> 指向资源管理器里的 <c>RVideo</c>；控件持有租约
/// （防止自动回收），内容缓存按 <see cref="VideoHandle.FrameVersion"/> 变化重建——
/// 每换一帧重画顶点并上传像素；帧不变走缓存，开销为零。
/// </para>
/// <para>
/// 纹理是控件<b>自建</b>的（构造时传入设备与 UI 资源布局）：创建与上载都在渲染线程
/// 的 <see cref="BuildContent"/> 里完成（SDL3 要求 GPU 调用与设备同线程）。
/// 解码由 <see cref="VideoHandle"/> 的后台线程负责，控件只消费已发布的帧。
/// </para>
/// </summary>
public class VideoPlayer : UIContainer
{
    /// <summary>显式指定的资源提供者（构造注入）；null 时从 Context 取。</summary>
    private readonly IResourceProvider _providerOverride;

    private readonly IGraphicsDevice device;
    private readonly IResourceLayout layout;

    /// <param name="manager">资源管理器；null（默认）= 从 Context 取。</param>
    /// <param name="device">
    /// GPU 设备（用于创建视频帧纹理）。null（默认）= 用 <see cref="GraphicsDevice"/> 属性
    /// 由宿主赋值（SimpleGame 在 BuildUI 里赋）。
    /// </param>
    /// <param name="layout">
    /// UI 纹理资源布局（与 <c>UIImage</c>/渲染器一致）。null 时同上由宿主赋值。
    /// </param>
    public VideoPlayer(ResourceManager manager = null, IGraphicsDevice device = null, IResourceLayout layout = null)
    {
        _providerOverride = manager;
        this.device = device;
        this.layout = layout;
    }

    /// <summary>宿主注入的设备/布局（构造未给时用；渲染线程只读）。</summary>
    public static IGraphicsDevice GraphicsDevice { get; set; }
    public static IResourceLayout GraphicsLayout { get; set; }

    private string _videoId = "";

    /// <summary>视频资源 ID（资源管理器里的 "Video" 类型）。改动会重置租约与缓存。</summary>
    public string VideoId
    {
        get => _videoId;
        set
        {
            if (_videoId == value)
                return;
            _videoId = value ?? "";
            ReleaseLease();
            DisposeTexture();
            _handle = null;
            _lastFrameVersion = -1;
            autoPlayed = false;
            InvalidateContent();
        }
    }

    /// <summary>背景色（铺满整个控件；视频未加载/未画出时可见）。</summary>
    public DynamicValue<RgbaFloat> BackgroundColor { get; set; } = new(new RgbaFloat(0f, 0f, 0f, 1f));

    /// <summary>纹理着色（与视频帧相乘）。</summary>
    public DynamicValue<RgbaFloat> Color { get; set; } = new(new RgbaFloat(1f, 1f, 1f, 1f));

    private IResourceLease _lease;
    private IResourceProvider _leaseProvider;
    private VideoHandle _handle;
    private long _lastFrameVersion = -1;

    // 自建纹理与资源集（首帧解出后按帧尺寸创建；换分辨率时重建）
    private ITexture texture;
    private IResourceSet resourceSet;
    private int texWidth;
    private int texHeight;

    /// <summary>诊断日志去重。</summary>
    private bool _reportedFirstFrame;
    private bool _reportedError;
    private bool _reportedNoHandle;
    private bool _reportedTexError;

    /// <summary>当前视频句柄（<see cref="VideoId"/> 有效且已装载后非空）；播放控制用它。</summary>
    public VideoHandle Handle => _handle;

    /// <summary>
    /// 句柄首次就绪时自动开始播放（默认 false）。
    /// <para>Init 时立即 <c>Play()</c> 是无效的（句柄尚未生成），用它实现「装载完就播」。</para>
    /// </summary>
    public bool AutoPlay { get; set; }

    private bool autoPlayed;

    /// <summary>便捷播放控制（句柄未就绪时是 no-op）。</summary>
    public void Play() => _handle?.Play();

    /// <summary>便捷暂停。</summary>
    public void Pause() => _handle?.Pause();

    /// <summary>便捷停止（回到第 0 帧）。</summary>
    public void Stop() => _handle?.Stop();

    /// <summary>便捷定位（返回是否成功；句柄未就绪时 false）。</summary>
    public bool Seek(TimeSpan position) => _handle?.Seek(position) ?? false;

    /// <inheritdoc/>
    /// <remarks>视频帧铺到控件矩形，重画即矢量缩放。</remarks>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        if (string.IsNullOrEmpty(_videoId))
        {
            ReleaseLease();
            DisposeTexture();
            writer.Quad(Vector2.Zero, size, BackgroundColor.Value);
            return;
        }

        if (!TryResolveProvider(out var provider))
        {
            ReleaseLease();
            ContentIncomplete = true;
            return;
        }

        SyncLease(provider);

        writer.Quad(Vector2.Zero, size, BackgroundColor.Value);

        VideoHandle handle;
        try
        {
            // 不阻塞渲染线程：任务未完成（资源还在装载）时本帧跳过、下一帧重试
            var task = provider.GetResource<VideoHandle>(_videoId);
            if (!task.IsCompleted)
            {
                ContentIncomplete = true;
                return;
            }
            handle = task.Result;
        }
        catch (Exception ex)
        {
            if (!_reportedError)
            {
                _reportedError = true;
                Log.Error($"[VideoPlayer] '{Name}' failed to get resource '{_videoId}': {ex.Message}");
            }
            ContentIncomplete = true;
            return;
        }

        if (handle == null)
        {
            // 资源登记了但还没 Load（解码器未打开）：下一帧重试
            ContentIncomplete = true;
            return;
        }

        _reportedError = false;
        _handle = handle;

        // AutoPlay：句柄首次就绪且资源从未播过时自动开始（ Init 时立即 Play 是无效的，
        // 那时句柄还是 null）
        if (AutoPlay && !autoPlayed)
        {
            autoPlayed = true;
            handle.Play();
        }

        // 一次原子读取「帧 + 版本号」快照（两者永远一致，不会出现新版本配旧帧）
        var snap = handle.Snapshot;
        if (snap?.Frame == null)
        {
            // 尚未解出首帧（后台线程正在打开解码器）：下一帧重试，不阻塞渲染线程
            ContentIncomplete = true;
            return;
        }

        var frame = snap.Frame;
        long version = snap.Version;
        if (version != _lastFrameVersion)
        {
            if (!EnsureTexture(frame.Width, frame.Height))
            {
                // 纹理还没建起来（设备/布局未就绪、CreateTexture 抛异常）：
                // 必须置 ContentIncomplete，否则这一帧的结果会被缓存住，
                // 而 OnComposing 只在帧版本变化时才让缓存失效 ——
                // 视频停在暂停/停止态（帧版本不变）时就再也不重试，画面一直黑屏。
                ContentIncomplete = true;
            }
            else
            {
                try
                {
                    texture.Update(frame.Pixels);
                    // ITexture.Update 的契约是「只在调用期间读 source」（实现会先拷进自己的
                    // 暂存/传输缓冲，两个后端都是同步 CPU 拷贝），所以返回后就能把像素缓冲
                    // 还给解码线程复用，不存在 GPU 还没读就被新帧覆写的风险。
                    handle.ReleaseFrame(snap);
                    _lastFrameVersion = version; // 成功上载后才记版本：失败/未就绪时下一帧会重试
                    if (!_reportedFirstFrame)
                    {
                        _reportedFirstFrame = true;
                        Log.Info($"[VideoPlayer] '{Name}' 首帧已上载 {frame.Width}x{frame.Height}。");
                    }
                }
                catch (Exception ex)
                {
                    if (!_reportedTexError)
                    {
                        _reportedTexError = true;
                        Log.Error($"[VideoPlayer] '{Name}' texture update failed: {ex.Message}");
                    }
                    ContentIncomplete = true;
                }
            }
        }

        if (resourceSet != null)
            writer.Quad(Vector2.Zero, size, Color.Value, resourceSet);
    }

    /// <summary>
    /// 确保自建纹理与资源集与帧尺寸匹配（尺寸变化时重建；创建/释放都在渲染线程）。
    /// 返回纹理是否可用。
    /// </summary>
    private bool EnsureTexture(int width, int height)
    {
        var dev = device ?? GraphicsDevice;
        var lay = layout ?? GraphicsLayout;
        if (dev == null || lay == null)
        {
            if (!_reportedTexError)
            {
                _reportedTexError = true;
                Log.Error(
                    "[VideoPlayer] no GPU device/layout for video texture "
                    + "(pass them to the constructor or set VideoPlayer.GraphicsDevice/GraphicsLayout)."
                );
            }
            return false;
        }
        if (texture != null && texWidth == width && texHeight == height)
            return true;

        DisposeTexture();
        try
        {
            texWidth = width;
            texHeight = height;
            texture = dev.ResourceFactory.CreateTexture(
                new TextureCreateInfo
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    Format = PixelFormat.R8G8B8A8UNorm,
                    Usage = TextureUsage.Sampled,
                    MipLevels = 1,
                    ArrayLayers = 1,
                }
            );
            resourceSet = dev.ResourceFactory.CreateResourceSet(
                new() { Layout = lay, Texture = texture }
            );
            _reportedTexError = false;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[VideoPlayer] '{Name}' failed to create video texture {width}x{height}: {ex.Message}");
            DisposeTexture();
            return false;
        }
    }

    private void DisposeTexture()
    {
        var dev = device ?? GraphicsDevice;
        if (dev != null)
        {
            // 交给设备的延迟释放：资源可能仍被在途命令引用（SDL3 延迟回收）。
            if (resourceSet != null)
                dev.DisposeWhenIdle(resourceSet);
            if (texture != null)
                dev.DisposeWhenIdle(texture);
        }
        else
        {
            resourceSet?.Dispose();
            texture?.Dispose();
        }
        resourceSet = null;
        texture = null;
        texWidth = 0;
        texHeight = 0;
    }

    /// <summary>
    /// 解析资源提供者：构造注入的覆盖优先，否则从 Context 取。
    /// </summary>
    private bool TryResolveProvider(out IResourceProvider provider)
    {
        if (_providerOverride != null)
        {
            provider = _providerOverride;
            return true;
        }

        return TryGetContextCapability(out provider);
    }

    /// <summary>内容缓存存活期间持有租约，防止自动回收把仍在引用的资源释放掉。</summary>
    private void SyncLease(IResourceProvider provider)
    {
        if (!ReferenceEquals(provider, _leaseProvider))
        {
            _lease?.Dispose();
            _lease = null;
            _leaseProvider = provider;
        }
        _lease ??= provider.AcquireLease(_videoId);
    }

    private void ReleaseLease()
    {
        _lease?.Dispose();
        _lease = null;
        _leaseProvider = null;
    }

    /// <summary>上一帧见到的视频帧版本（用于每帧比较：新帧到来时让内容缓存失效、重画并上传）。</summary>
    private long _seenVersion = -1;

    /// <summary>
    /// 每帧 Compose 前调用（UIContainer.OnComposing）：检查是否有新帧。
    /// <para>
    /// <b>关键</b>：UIWidget 的内容是按 <see cref="UIWidget.ContentVersion"/> 缓存的，
    /// 只在版本变化时才调用 <see cref="BuildContent"/>。视频帧由后台线程不断更新，
    /// 所以必须在这里「发现新帧 → <c>InvalidateContent()</c>」，否则画面会停在第一帧。
    /// </para>
    /// </summary>
    protected override void OnComposing(Vector2 size, float scale)
    {
        var handle = _handle;
        if (handle == null)
            return;
        long version = handle.FrameVersion;
        if (version != _seenVersion)
        {
            _seenVersion = version;
            InvalidateContent();
        }
    }

    /// <inheritdoc/>
    protected override void OnDetached()
    {
        ReleaseLease();
        DisposeTexture();
        // 重新附加后要能重画首帧：清掉帧版本与句柄缓存，并让 AutoPlay 重新生效
        _handle = null;
        _lastFrameVersion = -1;
        _seenVersion = -1;
        autoPlayed = false;
        _reportedFirstFrame = false;
        base.OnDetached();
    }
}
