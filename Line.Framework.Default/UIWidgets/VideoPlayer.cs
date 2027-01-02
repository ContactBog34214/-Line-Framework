using System.Diagnostics;
using System.Numerics;
using Line.Framework.Audio;
using Line.Framework.Graphics;
using Line.Framework.Graphics.Filters;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Video;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 基础视频控件：从资源管理器（或显式注入）取视频通道，创建 <see cref="IVideo"/> 播放实例，
/// 每换一帧用 <see cref="VideoGraphicsExtensions"/>（<c>ToTexture</c>）把帧上载进自建纹理并铺满控件。
/// <para>
/// 生命周期：<see cref="VideoId"/> 指向资源管理器里的 <c>RVideo</c>（句柄是 <see cref="IVideoChannel"/>）；
/// 控件持有租约（防止自动回收），内容缓存按 <see cref="IVideo.Version"/> 变化重建 ——
/// 每换一帧重画顶点并上载像素；帧不变走缓存，开销为零。
/// </para>
/// <para>
/// 纹理是控件<b>自建</b>的（构造时传入设备与 UI 资源布局）：创建与上载都在渲染线程的
/// <see cref="BuildContent"/> 里完成（SDL3 要求 GPU 调用与设备同线程）。
/// 解码由 <see cref="IVideo"/> 的后台线程负责，控件只消费已发布的当前帧。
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

    /// <summary>视频资源 ID（资源管理器里的 "Video" 类型）。改动会重置租约与实例。</summary>
    public string VideoId
    {
        get => _videoId;
        set
        {
            if (_videoId == value)
                return;
            _videoId = value ?? "";
            _loadFailed = false;
            _reportedError = false;
            // 先停实例再放租约：租约一放，资源管理器就可能回收通道（删临时文件），
            // 而实例的解码子进程还在读它。
            ReleaseInstance();
            ReleaseLease();
            DisposeTexture();
            _lastFrameVersion = -1;
            InvalidateContent();
        }
    }

    /// <summary>背景色（铺满整个控件；视频未加载/未画出时可见）。</summary>
    public DynamicValue<RgbaFloat> BackgroundColor { get; set; } = new(new RgbaFloat(0f, 0f, 0f, 1f));

    /// <summary>纹理着色（与视频帧相乘）。</summary>
    public DynamicValue<RgbaFloat> Color { get; set; } = new(new RgbaFloat(1f, 1f, 1f, 1f));

    /// <summary>
    /// 视频的时钟：音频在就用「音频时间」（可挂加速等插件），音频炸了退到单调计时器，
    /// 恢复后重新绑回音频。<see cref="IVideo.Position"/> 就绑在它的 <see cref="VideoClock.Now"/> 上。
    /// </summary>
    private readonly VideoClock _clock = new();

    // 视频音轨：每条轨一个音频 Channel + 播放实例（全部挂在同一个 Group 下），
    // 切轨只切谁出声（音量 0/1），不重开流 —— 不会再有 0/1 交替的抖动。
    private readonly object _audioGate = new();
    private readonly List<TrackAudio> _trackAudios = [];
    private TrackAudio _selectedAudio;
    private IAudioPlaybackContext _audioContext;
    private TimeSpan _audioBase;
    private bool _audioStarting;
    private bool _audioWarned;

    /// <summary>当前这轮音频是否已经自然放完（0/1）。放完后再调 Play 会把流「从头重播」，所以要先挡住。</summary>
    private int _audioEnded;

    /// <summary>一条音轨的音频对象（Channel ≈ 数据源，Audio ≈ 播放实例）。</summary>
    private sealed class TrackAudio
    {
        public int Track;
        public IAudioChannel Channel;
        public IAudio Audio;

        public void StopAndDispose()
        {
            try { Audio?.Stop(); } catch { }
            try { Audio?.Dispose(); } catch { }
            try { Channel?.Dispose(); } catch { }
            Audio = null;
            Channel = null;
        }
    }

    private IResourceLease _lease;
    private IResourceProvider _leaseProvider;
    private IVideo _video;
    private IVideoChannel _channel;
    private long _lastFrameVersion = -1;
    private long _seenVersion = -1;

    // 自建纹理与资源集（首帧解出后按帧尺寸创建；换分辨率时重建）
    private ITexture texture;
    private IResourceSet resourceSet;
    private int texWidth;
    private int texHeight;
    private VideoPixelFormat texFormat;

    // 滤镜用的复用缓冲/材质（按帧尺寸重建，避免每帧分配几十 MB）
    private PixelMaterial filterMaterial;
    private byte[] filteredPixels;
    private int filterWidth;
    private int filterHeight;
    private bool _reportedFilterError;
    private double _filterMs;
    private int _filterCount;

    /// <summary>诊断日志去重。</summary>
    private bool _reportedError;
    private bool _loadFailed; // 该资源加载失败过：在 VideoId 变之前不再每帧重试
    private bool _reportedFirstFrame;
    private bool _reportedTexError;

    /// <summary>当前播放实例（通道就绪后非空）。</summary>
    public IVideo Video => _video;

    /// <summary>
    /// 实例首次就绪时自动开始播放（默认 false）。
    /// <para>Init 时立即 <c>Play()</c> 是无效的（实例尚未创建），用它实现「装载完就播」。</para>
    /// </summary>
    public bool AutoPlay { get; set; }

    /// <summary>循环播放（建实例时生效）。</summary>
    public bool Loop { get; set; }

    /// <summary>当前帧之后预解码几帧（建实例时生效）。</summary>
    public int PrefetchAhead { get; set; } = 2;

    /// <summary>当前帧之前保留几帧（建实例时生效）。</summary>
    public int PrefetchBehind { get; set; } = 1;

    /// <summary>
    /// 像素材质滤镜管线（<see cref="FilterContainer"/>）：加进滤镜后，<b>每换一帧</b>先在 CPU 上
    /// 过一遍滤镜再把结果上载到纹理。例如：
    /// <code>player.Filters.Add(new BoxBlurFilter(3));</code>
    /// <para>
    /// 与视频核心保持解耦：视频核心（<c>Line.Framework.Video</c>）不认识图形，滤镜是控件这一层
    /// 按 <see cref="PixelMaterial"/> 做的。空管线（Count == 0）时走零拷贝直传路径。
    /// </para>
    /// <para>
    /// 注意这是 CPU 上逐帧处理，尺寸越大越慢（1080p 建议慎用，或只在预览/小窗时开）。
    /// </para>
    /// </summary>
    public FilterContainer Filters { get; } = new();

    /// <summary>
    /// 是否同时播放视频里的音轨（默认 true）。
    /// <para>
    /// 音频环境默认从 <see cref="UIContext"/> 取 <see cref="IAudioPlaybackContext"/>
    /// （由 AudioModule 挂上去）；取不到或音频不可用时只是不放声音，不影响画面。
    /// </para>
    /// </summary>
    public bool AudioEnabled { get; set; } = true;

    /// <summary>
    /// 显式指定的音频播放上下文；null（默认）= 从 <see cref="UIContext"/> 取
    /// <see cref="IAudioPlaybackContext"/>。
    /// </summary>
    public IAudioPlaybackContext AudioContext { get; set; }

    /// <summary>
    /// 视频总时长（<b>可赋值</b>）：读 = 当前生效时长（实例的 <see cref="IVideo.Duration"/>，
    /// 没有实例时退回通道元数据）；赋值 = 覆盖它（例如只播前 N 秒），赋<b>负值</b> = 取消覆盖。
    /// <para>时钟的夹取与「播完进 Ended」的判定都跟着它走。</para>
    /// </summary>
    public TimeSpan Duration
    {
        get
        {
            var video = _video;
            if (video != null)
                return video.Duration;
            var info = _channel?.Info;
            return info != null ? info.Duration : TimeSpan.FromSeconds(-1);
        }
        set
        {
            var video = _video;
            if (video != null)
                video.Duration = value;
        }
    }

    /// <summary>选中的音轨（受 <see cref="_audioGate"/> 保护）。</summary>
    private int _audioTrack;

    /// <summary>
    /// 选哪条音轨（多音轨视频用；0 = 第一条，对应 <see cref="IVideoChannel.AudioTracks"/> 的下标）。
    /// <para>
    /// 每条音轨在挂音频时都会建一个音频实例（同一个 Group），切轨只是把选中的那条放开音量、
    /// 其它静音（不重开流，所以即时生效、没有断音）。
    /// </para>
    /// </summary>
    public int AudioTrack
    {
        get
        {
            lock (_audioGate)
                return _audioTrack;
        }
        set
        {
            int v = Math.Max(0, value);
            lock (_audioGate)
            {
                if (_audioTrack == v)
                    return;
                _audioTrack = v;
            }
        }
    }

    /// <summary>
    /// 重新加载：清掉「上次加载失败」的标记并重新取资源 / 建实例。
    /// <para>
    /// 加载失败后（FFmpeg 缺失、文件损坏、实例创建失败…）控件会停在只画背景的状态而不再每帧重试；
    /// 资源修好后（或用户想再试一次）调它即可恢复。也可以在资源重新登记后由宿主调用。
    /// </para>
    /// </summary>
    public void Reload()
    {
        ReleaseInstance();
        DisposeTexture();
        _loadFailed = false;
        _reportedError = false;
        InvalidateContent();
    }

    /// <summary>便捷播放控制（实例未就绪时是 no-op）。</summary>
    public void Play() => _video?.Play();

    /// <summary>便捷暂停。</summary>
    public void Pause() => _video?.Pause();

    /// <summary>便捷停止（回到第 0 帧）。</summary>
    public void Stop() => _video?.Stop();

    /// <summary>
    /// 定位（立即返回）：时钟直接挪到目标时间，音频（如果挂着）按目标时间重开一条。
    /// 画面由解码线程跟着时钟对齐。
    /// </summary>
    public void Seek(TimeSpan position)
    {
        if (_video == null)
            return;

        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;

        var channel = _channel;
        TrackAudio selected;
        IAudioPlaybackContext audioCtx;
        lock (_audioGate)
        {
            selected = _selectedAudio;
            audioCtx = _audioContext;
        }

        // 播完之后（Ended）要先离开 Ended，否则后续 Play() 是 no-op（「点了播放什么也没有」）。
        // Pause 允许从 Ended 进 Paused，之后画面由时钟对齐到新位置。
        if (_video.State == VideoPlayerState.Ended)
            _video.Pause();

        var ctx = AudioEnabled && selected != null && channel != null && channel.HasAudio
            ? ResolveAudioContext()
            : null;

        if (ctx != null && ctx.Available && ReferenceEquals(audioCtx, ctx))
        {
            // 挂着音频：按目标时间把全部音轨的流重开一遍（PCM 流不可定位），时钟由 StartAudio 挪过去
            StartAudio(ctx, channel, position, SnapshotAudios());
        }
        else
        {
            // 没音频：只挪计时器，画面跟着时钟跳
            StopAudio();
            _clock.ToTimer(position);
        }
    }

    /// <inheritdoc/>
    /// <remarks>视频帧铺到控件矩形，重画即矢量缩放。</remarks>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        if (string.IsNullOrEmpty(_videoId))
        {
            ReleaseLease();
            ReleaseInstance();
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

        if (_video == null)
        {
            if (_loadFailed)
                return; // 已经确定加载失败：只画背景，不再每帧重试/抛异常

            IVideoChannel channel;
            try
            {
                // 不阻塞渲染线程：任务未完成（资源还在装载）时本帧跳过、下一帧重试
                var task = provider.GetResource<IVideoChannel>(_videoId);
                if (!task.IsCompleted)
                {
                    ContentIncomplete = true;
                    return;
                }
                // 通道归资源管理器所有（控件持有租约保活），不是从 Task 那里转移所有权；
                // 分析器会把 Task.Result 当成「借用自 task」，所以下面的保存/使用都关掉 TAL009。
#pragma warning disable TAL009
                channel = task.Result;
            }
            catch (Exception ex)
            {
                if (!_reportedError)
                {
                    _reportedError = true;
                    Log.Error($"[VideoPlayer] '{Name}' failed to get resource '{_videoId}': {ex.Message}");
                }
                _loadFailed = true; // 记住失败，别每帧再来一次
                return;
            }

            if (channel == null)
            {
                // 资源登记了但还没 Load（通道未打开）：下一帧重试
                ContentIncomplete = true;
                return;
            }

            try
            {
                var video = channel.CreateVideo(
                    new VideoInstanceOptions
                    {
                        AutoPlay = AutoPlay,
                        Loop = Loop,
                        PrefetchAhead = PrefetchAhead,
                        PrefetchBehind = PrefetchBehind,
                    }
                );
                _channel = channel;
                _video = video;
                // 时间轴交给时钟：优先音频时间，音频不可用时是计时器
                // （视频解码不需要效果器，时间轴可以完全由别人当主时钟）
                _clock.DurationProvider = () => video.Duration;
                video.Position = new DynamicValue<TimeSpan>(() => _clock.Now());
                _clock.ToTimer(TimeSpan.Zero);
            }
            catch (Exception ex)
            {
                // 例如不可定位的原始帧流被第二个控件共用（只允许一个实例）：
                // 不能让异常逃到渲染线程去（会掐断渲染循环）。
                if (!_reportedError)
                {
                    _reportedError = true;
                    Log.Error($"[VideoPlayer] '{Name}' failed to create video instance: {ex.Message}");
                }
                _loadFailed = true;
                return;
            }
#pragma warning restore TAL009
        }

        // 用 UseCurrent 拿帧：回调期间该帧的缓冲被额外持有，worker 换帧也回收不走它，
        // 不会出现「正在上传这一帧、缓冲已经被下一帧覆写」的撕裂。
        //
        // 版本号在拿到帧之后再读一次（记成「这一帧的版本」）：读版本和读帧之间 worker 可能换帧，
        // 这时记成旧版本号只会让下一帧再传一次（无害）；反过来把它当成「换帧中途」丢掉这一帧
        // 会黑一帧 —— 那才是肉眼可见的「画面闪一下」。
        long versionBefore = _video.Version;
        bool sawFrame = false;
        bool uploaded = false;
        long frameVersion = versionBefore;
        int frameWidth = 0;
        int frameHeight = 0;

        _video.UseCurrent(frame =>
        {
            sawFrame = true;
            frameVersion = _video.Version;
            if (frameVersion == _lastFrameVersion)
                return; // 没换帧：走内容缓存，不用重新上传
            frameWidth = frame.Width;
            frameHeight = frame.Height;
            uploaded = UploadFrame(frame);
        });

        if (!sawFrame)
        {
            // 还没解出首帧：下一帧重试
            ContentIncomplete = true;
            return;
        }

        if (frameVersion != _lastFrameVersion)
        {
            if (uploaded)
            {
                _lastFrameVersion = frameVersion;
                if (!_reportedFirstFrame)
                {
                    _reportedFirstFrame = true;
                    Log.Debug($"[VideoPlayer] '{Name}' first frame uploaded ({frameWidth}x{frameHeight}).");
                }
            }
            else
            {
                // 纹理没建起来/上传失败：必须置 ContentIncomplete，否则这一帧的结果会被缓存住，
                // 而 OnComposing 只在帧版本变化时才让缓存失效 —— 视频停在暂停/停止态
                //（帧版本不变）时就再也不重试，画面一直黑屏。
                ContentIncomplete = true;
            }
        }

        if (resourceSet != null)
            writer.Quad(Vector2.Zero, size, Color.Value, resourceSet);
    }

    /// <summary>把帧上载进自建纹理（必要时重建纹理/资源集）。失败返回 false。</summary>
    private bool UploadFrame(IVideoFrame frame)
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

        // 要上载的像素：有滤镜就先在 CPU 上过一遍滤镜（统一输出 RGBA8），没滤镜直接传帧自带的缓冲
        VideoPixelFormat uploadFormat = frame.PixelFormat;
        ReadOnlySpan<byte> uploadPixels = frame.Pixels.Span;
        if (Filters.Count > 0)
        {
            if (!TryApplyFilters(frame, out var filtered))
            {
                return false; // 滤镜出错：这一帧不传（已经记过日志）
            }
            uploadFormat = VideoPixelFormat.Rgba8;
            uploadPixels = filtered;
        }

        // 尺寸和像素格式都相同 → 直接在原纹理上更新（不重建）
        bool sameTarget =
            texture != null
            && resourceSet != null
            && texWidth == frame.Width
            && texHeight == frame.Height
            && texFormat == uploadFormat;

        if (sameTarget)
        {
            try
            {
                texture.Update(uploadPixels);
                _reportedTexError = false;
                return true;
            }
            catch (Exception ex)
            {
                if (!_reportedTexError)
                {
                    _reportedTexError = true;
                    Log.Error($"[VideoPlayer] '{Name}' texture upload failed: {ex.Message}");
                }
                DisposeTexture();
                return false;
            }
        }

        // 需要重建：先建新的，全部成功后再回收旧的（任何一步失败都要把新分配的也回收掉）
        ITexture newTexture = null;
        IResourceSet newSet = null;
        try
        {
            newTexture = dev.ResourceFactory.CreateTexture(
                new TextureCreateInfo
                {
                    Width = (uint)frame.Width,
                    Height = (uint)frame.Height,
                    Format = uploadFormat.ToPixelFormat(),
                    Usage = TextureUsage.Sampled,
                    MipLevels = 1,
                    ArrayLayers = 1,
                }
            );
            newSet = dev.ResourceFactory.CreateResourceSet(new() { Layout = lay, Texture = newTexture });
            newTexture.Update(uploadPixels);
        }
        catch (Exception ex)
        {
            if (!_reportedTexError)
            {
                _reportedTexError = true;
                Log.Error($"[VideoPlayer] '{Name}' texture upload failed: {ex.Message}");
            }
            if (newSet != null)
                dev.DisposeWhenIdle(newSet);
            if (newTexture != null)
                dev.DisposeWhenIdle(newTexture);
            return false;
        }

        var oldTexture = texture;
        var oldSet = resourceSet;
        texture = newTexture;
        resourceSet = newSet;
        texWidth = frame.Width;
        texHeight = frame.Height;
        texFormat = uploadFormat;
        _reportedTexError = false;

        if (oldSet != null)
            dev.DisposeWhenIdle(oldSet);
        if (oldTexture != null)
            dev.DisposeWhenIdle(oldTexture);
        return true;
    }

    /// <summary>
    /// 把一帧过一遍 <see cref="Filters"/>（CPU 端的 <see cref="PixelMaterial"/> 管线）。
    /// 复用材质与输出缓冲（尺寸变了才重建），避免每帧分配几十 MB。
    /// </summary>
    private bool TryApplyFilters(IVideoFrame frame, out ReadOnlySpan<byte> pixels)
    {
        pixels = default;
        if (frame.PixelFormat != VideoPixelFormat.Rgba8)
        {
            if (!_reportedFilterError)
            {
                _reportedFilterError = true;
                Log.Error(
                    $"[VideoPlayer] '{Name}' filters only support Rgba8 frames (got {frame.PixelFormat})."
                );
            }
            return false;
        }

        int w = frame.Width,
            h = frame.Height;
        if (filterMaterial == null || filterWidth != w || filterHeight != h)
        {
            filterMaterial = new PixelMaterial(w, h);
            filteredPixels = new byte[w * h * 4];
            filterWidth = w;
            filterHeight = h;
        }

        try
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            filterMaterial.LoadRgba32(frame.Pixels.Span);
            var material = filterMaterial; // PixelMaterial 是类；Apply 用 ref 便于滤镜换掉材质
            Filters.Apply(ref material);
            if (!ReferenceEquals(material, filterMaterial))
                filterMaterial = material;
            filterMaterial.SaveRgba32(filteredPixels);

            _filterMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                / System.Diagnostics.Stopwatch.Frequency;
            if (++_filterCount >= 30)
            {
                Log.Debug(
                    $"[VideoPlayer] '{Name}' filters ({Filters.Count}) cost {_filterMs / _filterCount:0.00}ms/frame "
                        + $"({w}x{h})."
                );
                _filterCount = 0;
                _filterMs = 0;
            }
            _reportedFilterError = false;
        }
        catch (Exception ex)
        {
            if (!_reportedFilterError)
            {
                _reportedFilterError = true;
                Log.Error($"[VideoPlayer] '{Name}' filter failed: {ex.Message}");
            }
            return false;
        }

        pixels = filteredPixels;
        return true;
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
        texFormat = default;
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

    // ------------------------------------------------------------------ 音轨（与视频同步）

    private IAudioPlaybackContext ResolveAudioContext()
    {
        if (AudioContext != null)
            return AudioContext;
        return TryGetContextCapability<IAudioPlaybackContext>(out var ctx) ? ctx : null;
    }

    /// <summary>
    /// 每帧调用：管音轨（懒创建 / 状态跟随 / 换环境重挂 / 切轨）并把视频时钟绑到音频上。
    /// <para>
    /// <b>多音轨</b>：每条音轨都建一个音频实例，挂在同一个 <see cref="IAudioPlaybackContext.Group"/>
    /// 下；选中的那条音量 1、其余 0。切轨只是改音量 + 换时钟源，<b>不重开音频流</b>。
    /// </para>
    /// <para>
    /// <b>时间轴</b>：视频解码不需要效果器，所以把 <see cref="IVideo.Position"/> 绑成
    /// 一个 <see cref="VideoClock"/>：音频在响就用「音频时间」（音频可以挂加速等插件，
    /// 它走多快画面就跟多快），音频炸了就自动退到单调计时器，音频恢复后再绑回来。
    /// </para>
    /// </summary>
    private void EnsureAudio()
    {
        // 声音出任何问题（音频系统被换掉/已释放、设备掉了…）都只影响声音，绝不往画面这边抛：
        // 这里是 BuildContent/OnComposing 的路径，抛出去会连这一帧的画面一起丢掉。
        try
        {
            EnsureAudioCore();
        }
        catch (Exception ex)
        {
            if (!_audioWarned)
            {
                _audioWarned = true;
                Log.Warning(
                    $"[VideoPlayer] '{Name}' audio error, video keeps playing: {ex.Message}",
                    foldKey: "VideoPlayer.Audio"
                );
            }
            // 音频对象可能已经跟着被释放的音频系统一起死了：丢掉引用、切回计时器，下一帧用新上下文重挂
            _clock.ToTimer();
            DropAudioReferences();
        }
    }

    private void EnsureAudioCore()
    {
        var video = _video;
        if (video == null)
            return;

        // 计时器模式下跟着播放状态走：暂停时别继续往前走
        if (video.State == VideoPlayerState.Playing)
            _clock.Resume();
        else
            _clock.Pause();

        if (!AudioEnabled)
        {
            StopAudio();
            return;
        }

        var channel = _channel;
        if (channel == null || !channel.HasAudio)
            return;

        var ctx = ResolveAudioContext();
        if (ctx == null)
        {
            // 没有音频环境（未装音频模块）：只放画面，时钟继续用计时器
            _clock.ToTimer();
            return;
        }

        if (!ctx.Available)
        {
            // 设备还在后台开（切设备/刚启动时）：催一下，本帧先走计时器，开好了下一帧再挂
            _ = ctx.EnsureStartedAsync();
            _clock.ToTimer();
            return;
        }

        // 这几个字段在**同一把锁里**一起读（分开读会拿到半新半旧的快照）
        TrackAudio selected;
        IAudioPlaybackContext audioCtx;
        int wantTrack;
        bool starting;
        lock (_audioGate)
        {
            starting = _audioStarting;
            selected = _selectedAudio;
            audioCtx = _audioContext;
            wantTrack = _audioTrack;
        }
        if (starting)
            return;

        // 音频已经放完（音频流通常比视频最后一点早几毫秒结束）：
        // 时钟切回计时器让它走到末尾，视频就会正常进 Ended；同时别再 Play 音频（会重播）。
        if (Volatile.Read(ref _audioEnded) != 0)
            _clock.ToTimer();

        if (selected != null && !ReferenceEquals(audioCtx, ctx))
        {
            // 音频环境换了（上层换了音频后端/设备）：旧的音频对象不能再用，按当前时间重挂
            StartAudio(ctx, channel, _clock.Now(), SnapshotAudios());
            return;
        }

        if (selected == null)
        {
            StartAudio(ctx, channel, _clock.Now(), null);
            return;
        }

        // 切轨：只切谁出声（音量），不重开流
        if (selected.Track != wantTrack)
            SwitchAudioTrack(channel, wantTrack, video);

        // 播完了：循环播放就把时钟拨回 0 再播（外部时钟模式下视频自己不会循环）
        if (video.State == VideoPlayerState.Ended && video.Loop)
        {
            Seek(TimeSpan.Zero);
            video.Play();
        }

        SyncAudioState(video, SnapshotAudios());
    }

    /// <summary>当前全部音轨音频的快照（受锁）。</summary>
    private List<TrackAudio> SnapshotAudios()
    {
        lock (_audioGate)
            return [.. _trackAudios];
    }

    /// <summary>
    /// 切音轨：把选中的那条放开音量、其它静音，并把时钟换绑到这条轨的音频上。
    /// 不重开音频流（即时生效、没有断音，也不会反复重开）。
    /// </summary>
    private void SwitchAudioTrack(IVideoChannel channel, int wantTrack, IVideo video)
    {
        TrackAudio target;
        List<TrackAudio> all;
        TimeSpan baseTime;
        lock (_audioGate)
        {
            if (_selectedAudio == null)
                return;
            all = [.. _trackAudios];
            target = all.FirstOrDefault(t => t.Track == wantTrack) ?? all[0];
            _selectedAudio = target;
            baseTime = _audioBase;
        }

        foreach (var t in all)
        {
            try { t.Audio?.Volume.SetValue(ReferenceEquals(t, target) ? 1d : 0d); } catch { }
        }

        // 时钟换到新的那条轨上（它和原来那条是同时开的，位置一致）
        _clock.BindAudio(target.Audio, baseTime);
        try
        {
            SyncAudioState(video, all);
        }
        catch
        {
            // 状态同步失败不影响画面
        }

        Log.Debug($"[VideoPlayer] '{Name}' audio track -> {target.Track}.");
    }

    /// <summary>丢掉音频对象引用（不 Dispose —— 所属音频系统可能已经释放了它们）。</summary>
    private void DropAudioReferences()
    {
        lock (_audioGate)
        {
            _trackAudios.Clear();
            _selectedAudio = null;
            _audioContext = null;
            _audioBase = default;
        }
    }

    /// <summary>
    /// 后台线程上把**每条音轨**各建一个音频（Channel + Audio，全部挂在同一个 Group 下），
    /// 会拉起 ffmpeg + 建通道，不能放渲染线程。
    /// </summary>
    private void StartAudio(
        IAudioPlaybackContext ctx,
        IVideoChannel channel,
        TimeSpan start,
        List<TrackAudio> oldAudios
    )
    {
        lock (_audioGate)
        {
            if (_audioStarting)
                return;
            _audioStarting = true;
            Volatile.Write(ref _audioEnded, 0);
            _trackAudios.Clear();
            _selectedAudio = null;
            _audioContext = null;
        }

        // 音频还没就绪前，时钟先走计时器（从 start 起）
        _clock.ToTimer(start);

        var video = _video;
        Task.Run(() =>
        {
            // 旧的先停掉（在后台做，不占渲染线程）
            if (oldAudios != null)
            {
                foreach (var t in oldAudios)
                    t.StopAndDispose();
            }

            var created = new List<TrackAudio>();
            try
            {
                // 设备可能在后台开着：等到它好（本方法本来就在后台线程上）
                ctx.EnsureStartedAsync().GetAwaiter().GetResult();
                if (!ctx.Available || ctx.Output == null)
                    throw new InvalidOperationException("音频设备尚未就绪");

                for (int i = 0; i < channel.AudioTrackCount; i++)
                {
                    var ac = channel.AudioTracks[i].CreateAudioChannel(ctx.System, start);
                    try
                    {
                        var au = ac.CreateAudio(ctx.Output, ctx.Group);
                        au.Volume.SetValue(0d); // 默认静音，选中哪条再放开
                        // 自然放完（音频流到末尾）时记一下：之后别再调 Play（流不可定位，重播会跳回缓冲窗口开头）
                        au.Ended += _ => Volatile.Write(ref _audioEnded, 1);
                        created.Add(new TrackAudio { Track = i, Channel = ac, Audio = au });
                    }
                    catch
                    {
                        try { ac.Dispose(); } catch { }
                        throw;
                    }
                }
                if (created.Count == 0)
                    throw new InvalidOperationException("没有可用的音轨");
            }
            catch (Exception ex)
            {
                if (!_audioWarned)
                {
                    _audioWarned = true;
                    Log.Warning(
                        $"[VideoPlayer] '{Name}' audio disabled: {ex.Message}",
                        foldKey: "VideoPlayer.Audio"
                    );
                }
                foreach (var t in created)
                    t.StopAndDispose();
                created.Clear();
            }

            TrackAudio selected;
            bool stale;
            lock (_audioGate)
            {
                stale = !ReferenceEquals(_video, video) || _video == null;
                if (!stale && created.Count > 0)
                {
                    _trackAudios.Clear();
                    _trackAudios.AddRange(created);
                    // 选中的轨可能超出这条视频的音轨数（换了片源）：夹回合法范围，
                    // 并把 _audioTrack 同步成实际选中的那条（否则每帧都会以为「要切轨」）
                    int want = Math.Clamp(_audioTrack, 0, created.Count - 1);
                    selected = created[want];
                    _audioTrack = selected.Track;
                    _selectedAudio = selected;
                    _audioContext = ctx;
                    _audioBase = start;
                }
                else
                {
                    selected = null;
                }
                _audioStarting = false;
            }

            if (stale || created.Count == 0)
            {
                // 实例已经换了/释放了、或者这条视频没起来音轨：刚建的直接还回去
                foreach (var t in created)
                    t.StopAndDispose();
                return;
            }

            // 只留选中音轨出声，其余静音
            foreach (var t in created)
            {
                try { t.Audio?.Volume.SetValue(ReferenceEquals(t, selected) ? 1d : 0d); } catch { }
            }

            // 时钟绑到选中的那条轨（它走多快画面就跟多快；音频上挂的加速等插件天然生效）
            _clock.BindAudio(selected.Audio, start);
            try
            {
                SyncAudioState(video, created);
                _audioWarned = false; // 挂好了：以后再出问题还能再记一次
                Log.Debug(
                    $"[VideoPlayer] '{Name}' audio attached at {start.TotalSeconds:0.00}s "
                        + $"({created.Count} track(s), selected {selected.Track}, "
                        + $"{selected.Audio.ChannelCount}ch/{selected.Audio.Channel.SampleRate}Hz)."
                );
            }
            catch
            {
                // 状态同步失败不影响画面
            }
        });
    }

    private void SyncAudioState(IVideo video, List<TrackAudio> audios)
    {
        foreach (var t in audios)
        {
            var audio = t.Audio;
            if (audio == null)
                continue;
            try
            {
                switch (video.State)
                {
                    case VideoPlayerState.Playing:
                        if (audio.State != PlayState.Playing && Volatile.Read(ref _audioEnded) == 0)
                            audio.Play();
                        break;
                    case VideoPlayerState.Paused:
                        if (audio.State == PlayState.Playing)
                            audio.Pause();
                        break;
                    case VideoPlayerState.Stopped:
                        if (audio.State != PlayState.Stopped)
                            audio.Stop();
                        break;
                    case VideoPlayerState.Ended:
                        if (audio.State == PlayState.Playing)
                            audio.Pause();
                        break;
                }
            }
            catch
            {
                // 某条轨的音频出错不影响其它轨/画面
            }
        }
    }

    /// <summary>停掉并释放全部音轨的音频对象（幂等）。</summary>
    private void StopAudio()
    {
        _clock.ToTimer();
        List<TrackAudio> audios;
        lock (_audioGate)
        {
            audios = [.. _trackAudios];
            _trackAudios.Clear();
            _selectedAudio = null;
            _audioContext = null;
            _audioBase = default;
        }
        if (audios.Count == 0)
            return;
        // 释放会杀 ffmpeg 子进程 + 等它退出（可达几百毫秒），放后台，别卡渲染/更新线程
        Task.Run(() =>
        {
            foreach (var t in audios)
                t.StopAndDispose();
        });
    }

    private void ReleaseInstance()
    {
        StopAudio();
        _video?.Dispose();
        _video = null;
        _channel = null;
        _lastFrameVersion = -1;
        _seenVersion = -1;
        _reportedFirstFrame = false;
    }

    /// <summary>
    /// 视频时钟：优先「音频时间」（音频可挂加速/变速插件，音频走多快画面就跟多快），
    /// 音频读失败（对象被释放/系统没了）自动退到单调计时器；恢复后由 <see cref="BindAudio"/> 绑回去。
    /// <para>线程安全：解码线程（通过 Position 的 lambda）与渲染线程都会读它。</para>
    /// </summary>
    private sealed class VideoClock
    {
        private readonly object gate = new();
        private readonly System.Diagnostics.Stopwatch sw = new();
        private TimeSpan timerBase;
        private TimeSpan last;
        private IAudio audio;
        private TimeSpan audioBase;

        /// <summary>
        /// 取总时长的回调（读 <see cref="IVideo.Duration"/>）：每次现取，
        /// 所以给视频改了时长（覆盖）也立刻生效。
        /// </summary>
        public Func<TimeSpan> DurationProvider { get; set; }

        /// <summary>现在应该显示的时间。</summary>
        public TimeSpan Now()
        {
            lock (gate)
            {
                var t = NowCore();
                TimeSpan duration = TimeSpan.Zero;
                try
                {
                    var provider = DurationProvider;
                    if (provider != null)
                        duration = provider();
                }
                catch
                {
                    // 时长读不到就当未知（不夹）
                }
                if (duration > TimeSpan.Zero && t > duration)
                    t = duration;
                if (t < TimeSpan.Zero)
                    t = TimeSpan.Zero;
                last = t;
                return t;
            }
        }

        private TimeSpan NowCore()
        {
            {
                var a = audio;
                if (a != null)
                {
                    try
                    {
                        return audioBase + a.Position;
                    }
                    catch
                    {
                        // 音频炸了：从最后一次好时间切到计时器，继续往前走
                        audio = null;
                        timerBase = last;
                        sw.Restart();
                    }
                }
                return timerBase + sw.Elapsed;
            }
        }

        /// <summary>把时钟绑到音频（<paramref name="start"/> = 音频流对应的起点时间）。</summary>
        public void BindAudio(IAudio a, TimeSpan start)
        {
            lock (gate)
            {
                audioBase = start;
                audio = a;
            }
        }

        /// <summary>切回计时器（从「现在」接着走）。</summary>
        public void ToTimer()
        {
            lock (gate)
            {
                var t = NowNoLock();
                audio = null;
                timerBase = t;
                sw.Restart();
            }
        }

        /// <summary>切回计时器并跳到 <paramref name="t"/>。</summary>
        public void ToTimer(TimeSpan t)
        {
            lock (gate)
            {
                audio = null;
                timerBase = t < TimeSpan.Zero ? TimeSpan.Zero : t;
                last = timerBase;
                sw.Restart();
            }
        }

        /// <summary>计时器模式下的「继续走」（播放时调用）。</summary>
        public void Resume()
        {
            lock (gate)
            {
                if (audio == null && !sw.IsRunning)
                    sw.Start();
            }
        }

        /// <summary>计时器模式下的「停住」（暂停/停止时调用）。</summary>
        public void Pause()
        {
            lock (gate)
            {
                if (audio == null && sw.IsRunning)
                {
                    timerBase += sw.Elapsed;
                    last = timerBase;
                    sw.Reset();
                }
            }
        }

        private TimeSpan NowNoLock()
        {
            var a = audio;
            if (a != null)
            {
                try
                {
                    last = audioBase + a.Position;
                    return last;
                }
                catch
                {
                    audio = null;
                    sw.Restart();
                }
            }
            last = timerBase + sw.Elapsed;
            return last;
        }
    }

    /// <summary>
    /// 每帧 Compose 前调用（UIContainer.OnComposing）：检查是否有新帧。
    /// <para>
    /// <b>关键</b>：内容是按 <see cref="UIWidget.ContentVersion"/> 缓存的，
    /// 只在版本变化时才调用 <see cref="BuildContent"/>。视频帧由后台线程不断更新，
    /// 所以必须在这里「发现新帧 → <c>InvalidateContent()</c>」，否则画面会停在第一帧。
    /// </para>
    /// </summary>
    protected override void OnComposing(Vector2 size, float scale)
    {
        var video = _video;
        if (video == null)
            return;

        // 每帧对齐声音（懒创建；创建在后台线程上，不卡渲染线程）
        EnsureAudio();

        long version = video.Version;
        if (version != _seenVersion)
        {
            _seenVersion = version;
            InvalidateContent();
        }
    }

    /// <inheritdoc/>
    protected override void OnDetached()
    {
        ReleaseInstance();
        ReleaseLease();
        DisposeTexture();
        base.OnDetached();
    }
}
