using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Resource.Video;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 基础视频控件：从资源管理器（或显式注入）取 <c>"Video"</c> 资源，
/// 把当前解码帧渲染成一张纹理铺满控件。
/// <para>
/// 生命周期：<see cref="VideoId"/> 指向资源管理器里的 <see cref="RVideo"/>；
/// 控件持有租约（防止自动回收），内容缓存按 <see cref="VideoHandle.FrameVersion"/>
/// 变化重建 —— 每换一帧重画一次顶点（不换帧走缓存，开销为零）。
/// </para>
/// <para>
/// 播放控制：<see cref="Handle"/> 暴露 <c>Play/Pause/Stop/Seek</c>（也可以直接拿资源句柄自己控制）。
/// 控件本身只负责「画当前帧」，播放逻辑都在 <see cref="VideoHandle"/> 里。
/// </para>
/// </summary>
public class VideoPlayer : UIWidget
{
    /// <summary>显式指定的资源提供者（构造注入）；null 时从 Context 取。</summary>
    private readonly IResourceProvider _providerOverride;

    /// <param name="manager">资源管理器；null（默认）= 从 Context 取。</param>
    public VideoPlayer(ResourceManager manager = null)
    {
        _providerOverride = manager;
    }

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
            _handle = null;
            _lastFrameVersion = -1;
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

    /// <summary>诊断日志去重。</summary>
    private bool _reportedError;
    private bool _reportedNoHandle;

    /// <summary>
    /// 当前视频句柄（<see cref="VideoId"/> 有效且已装载后非空）；播放控制用它。
    /// </summary>
    public VideoHandle Handle => _handle;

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

        ResourceSetArg arg;
        VideoHandle handle;
        try
        {
            handle = provider.GetResource<VideoHandle>(_videoId).GetAwaiter().GetResult();
            arg = provider.GetResource<ResourceSetArg>(_videoId).GetAwaiter().GetResult();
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

        if (arg?.ResourceSet == null)
        {
            // 尚未装载完（解码器还在打开/首帧未解出）：下一帧重试
            ContentIncomplete = true;
            return;
        }

        _reportedError = false;
        _handle = handle;

        var frame = handle?.CurrentFrame;
        long version = handle?.FrameVersion ?? -1;
        bool frameChanged = version != _lastFrameVersion;
        _lastFrameVersion = version;

        // 每帧解出新帧时把像素上载进纹理（GPU Update 是廉价流上传）；
        // 帧没变走缓存顶点，不重画也不上载。
        if (frame != null && frameChanged)
        {
            try
            {
                arg.Texture.Update(frame.Pixels);
            }
            catch (Exception ex)
            {
                if (!_reportedNoHandle)
                {
                    _reportedNoHandle = true;
                    Log.Error(
                        $"[VideoPlayer] '{Name}' texture update failed ({arg.Texture.Width}x{arg.Texture.Height} vs frame {frame.Width}x{frame.Height}): {ex.Message}"
                    );
                }
            }
        }

        writer.Quad(Vector2.Zero, size, Color.Value, arg.ResourceSet);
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

    /// <inheritdoc/>
    protected override void OnDetached()
    {
        ReleaseLease();
        base.OnDetached();
    }
}
