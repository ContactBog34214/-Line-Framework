using System.Numerics;
using Line.Framework.Audio;
using Line.Framework.Graphics;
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

    // 视频音轨：音频 Channel + 播放实例 + 这段音频流对应的视频起点时间（用于对齐判断）
    private readonly object _audioGate = new();
    private IAudioChannel _audioChannel;
    private IAudio _audio;
    private IAudioPlaybackContext _audioContext;
    private TimeSpan _audioBase;
    private bool _audioStarting;
    private bool _audioWarned;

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

    /// <summary>便捷定位（立即返回；真正的定位在解码线程上做）。</summary>
    public void Seek(TimeSpan position)
    {
        if (_video != null)
            _video.Position = position;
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

        // 尺寸和像素格式都相同 → 直接在原纹理上更新（不重建）
        bool sameTarget =
            texture != null
            && resourceSet != null
            && texWidth == frame.Width
            && texHeight == frame.Height
            && texFormat == frame.PixelFormat;

        if (sameTarget)
        {
            try
            {
                frame.UpdateTexture(texture);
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
            newTexture = frame.ToTexture(dev, reuse: null);
            newSet = dev.ResourceFactory.CreateResourceSet(new() { Layout = lay, Texture = newTexture });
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
        texFormat = frame.PixelFormat;
        _reportedTexError = false;

        if (oldSet != null)
            dev.DisposeWhenIdle(oldSet);
        if (oldTexture != null)
            dev.DisposeWhenIdle(oldTexture);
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
    /// 每帧调用：音轨还没建就建（后台线程），已经在播就对齐状态与时间。
    /// <para>
    /// 音频流不可定位（是 ffmpeg 子进程吐的 PCM），所以「视频跳到别处」只能按目标时间
    /// <b>重开一条</b>音频通道，这里用 <see cref="_audioBase"/> 记录当前这条流对应的视频起点，
    /// 偏差超过阈值就重开。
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
            // 音频对象可能已经跟着被释放的音频系统一起死了：丢掉引用，下一帧用新上下文重挂
            DropAudioReferences();
        }
    }

    private void EnsureAudioCore()
    {
        if (!AudioEnabled)
        {
            StopAudio();
            return;
        }

        var video = _video;
        var channel = _channel;
        if (video == null || channel == null || !channel.HasAudio)
            return;

        var ctx = ResolveAudioContext();
        if (ctx == null || !ctx.Available)
            return; // 没有音频环境（未装音频模块 / 没有音频设备）：只放画面

        IAudio audio;
        TimeSpan audioBase;
        IAudioPlaybackContext audioCtx;
        lock (_audioGate)
        {
            if (_audioStarting)
                return;
            audio = _audio;
            audioBase = _audioBase;
            audioCtx = _audioContext;
        }

        if (audio != null && !ReferenceEquals(audioCtx, ctx))
        {
            // 音频环境换了（例如上层换了音频后端/设备）：旧的音频对象不能再用，按当前视频时间重挂
            StartAudio(ctx, channel, video.Position, audio, _audioChannel);
            return;
        }

        if (audio == null)
        {
            StartAudio(ctx, channel, video.Position, null, null);
            return;
        }

        // 视频时间 vs 音频时间。
        // 大偏差（真的跳位置了）→ 按视频时间重开一条音频流；
        // 小偏差 → 调视频推进速率（绝不改音频速率：那会变调）。
        double drift = (audioBase + audio.Position - video.Position).TotalSeconds;
        if (Math.Abs(drift) > ReseatDriftSeconds)
        {
            StartAudio(ctx, channel, video.Position, audio, _audioChannel);
            return;
        }

        SyncAudioState(video, audio);
        NudgeVideoSpeed(video, drift);
    }

    /// <summary>丢掉音频对象引用（不 Dispose —— 所属音频系统可能已经释放了它们）。</summary>
    private void DropAudioReferences()
    {
        lock (_audioGate)
        {
            _audio = null;
            _audioChannel = null;
            _audioContext = null;
            _audioBase = default;
        }
    }

    /// <summary>后台线程上建音频（会拉起 ffmpeg + 建 miniaudio 通道，不能放渲染线程）。</summary>
    private void StartAudio(
        IAudioPlaybackContext ctx,
        IVideoChannel channel,
        TimeSpan start,
        IAudio oldAudio,
        IAudioChannel oldChannel
    )
    {
        lock (_audioGate)
        {
            if (_audioStarting)
                return;
            _audioStarting = true;
            _audio = null;
            _audioChannel = null;
            _audioContext = null;
        }

        var video = _video;
        Task.Run(() =>
        {
            // 旧的那条先停掉（在后台做，不占渲染线程）
            try
            {
                oldAudio?.Stop();
            }
            catch
            {
                // 忽略
            }
            try { oldAudio?.Dispose(); } catch { }
            try { oldChannel?.Dispose(); } catch { }

            IAudioChannel audioChannel = null;
            IAudio audio = null;
            try
            {
                audioChannel = channel.CreateAudioChannel(ctx.System, start);
                audio = audioChannel.CreateAudio(ctx.Output, ctx.Group);
                audio.Speed.SetValue(1f); // 音频永远原速（改速率会变调）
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
                try { audioChannel?.Dispose(); } catch { }
                audio = null;
                audioChannel = null;
            }

            bool stale;
            lock (_audioGate)
            {
                stale = !ReferenceEquals(_video, video) || _video == null;
                if (!stale)
                {
                    _audio = audio;
                    _audioChannel = audioChannel;
                    _audioContext = ctx;
                    _audioBase = start;
                }
                _audioStarting = false;
            }

            if (stale)
            {
                // 实例已经换了/释放了：刚建的直接用掉
                try { audio?.Dispose(); } catch { }
                try { audioChannel?.Dispose(); } catch { }
                return;
            }

            if (audio != null && video != null)
            {
                try
                {
                    SyncAudioState(video, audio);
                    _audioWarned = false; // 挂好了：以后再出问题还能再记一次
                    Log.Debug(
                        $"[VideoPlayer] '{Name}' audio attached at {start.TotalSeconds:0.00}s "
                            + $"({audio.ChannelCount}ch/{audio.Channel.SampleRate}Hz, state={audio.State})."
                    );
                }
                catch
                {
                    // 状态同步失败不影响画面
                }
            }
        });
    }

    /// <summary>音频与视频差到这个秒数就认为「真的跳了位置」，重开音频流（否则用速率微调追）。</summary>
    private const double ReseatDriftSeconds = 1.0;

    /// <summary>
    /// 用<b>视频的推进速率</b>把小的音画偏差拉回来（绝不改音频速率 ——
    /// 音频改速率就是改音调，用户一听就知道「低了/高了」）。
    /// <para>
    /// drift &gt; 0：音频比视频靠前 → 视频推进加快去追；反之放慢。
    /// 只在小范围内调，视觉上看不出来（本来就是解码在推进）。
    /// </para>
    /// </summary>
    private static void NudgeVideoSpeed(IVideo video, double drift)
    {
        if (video.State != VideoPlayerState.Playing)
            return;

        double adjust = Math.Clamp(drift * 0.8, -0.15, 0.5);
        double target = Math.Clamp(1.0 + adjust, 0.85, 1.6);
        if (Math.Abs(video.Speed - target) > 0.002)
            video.Speed = target;
    }

    private static void SyncAudioState(IVideo video, IAudio audio)
    {
        switch (video.State)
        {
            case VideoPlayerState.Playing:
                if (audio.State != PlayState.Playing)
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

    /// <summary>停掉并释放当前音轨（幂等）。</summary>
    private void StopAudio()
    {
        IAudio audio;
        IAudioChannel channel;
        lock (_audioGate)
        {
            audio = _audio;
            channel = _audioChannel;
            _audio = null;
            _audioChannel = null;
            _audioContext = null;
            _audioBase = default;
        }
        if (audio == null && channel == null)
            return;

        try
        {
            audio?.Stop();
        }
        catch
        {
            // 忽略
        }
        try { audio?.Dispose(); } catch { }
        try { channel?.Dispose(); } catch { }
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
