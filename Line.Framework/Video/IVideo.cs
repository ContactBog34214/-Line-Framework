using Line.Framework.Types;
using TedToolkit.Annotations.Lifetime;
using TedToolkit.Annotations.Documentations;

namespace Line.Framework.Video;

/// <summary>
/// 视频播放实例：时间轴 + 当前帧 + 预取 + 播放控制（相当于音频的 <c>IAudio</c>）。
/// <para>
/// <b>线程模型</b>：解码只发生在实例内部的后台解码线程上；
/// <see cref="Play"/> / <see cref="Pause"/> / <see cref="Stop"/> /
/// <see cref="Position"/> 的 setter 都只是投递命令 + 唤醒，<b>立即返回</b>（不卡渲染线程）。
/// <see cref="GetFrame"/> 是唯一会阻塞的 API（它明确要结果）。
/// </para>
/// <para>
/// <b>预取</b>：解码线程会在 <see cref="Position"/> 前后各保留若干帧
/// （<see cref="PrefetchBehind"/> / <see cref="PrefetchAhead"/>），
/// 播放推进与读取 <see cref="Current"/> 都直接命中缓存。
/// </para>
/// </summary>
public interface IVideo : IDisposable
{
    /// <summary>所属通道。</summary>
    IVideoChannel Channel { get; }

    /// <summary>元数据。</summary>
    VideoInfo Info { get; }

    /// <summary>
    /// 总时长（<b>可赋值</b>）：默认取通道元数据里的时长；赋值 = 覆盖它
    /// （例如只播前 N 秒，或元数据时长不准时手工修正）。赋<b>负值</b> = 取消覆盖、回到元数据时长。
    /// <para>
    /// 覆盖值会同时影响「定位的夹取范围」和「播到末尾进入 <see cref="VideoPlayerState.Ended"/> 的判定」。
    /// </para>
    /// </summary>
    TimeSpan Duration { get; set; }

    /// <summary>
    /// 时间轴位置（<see cref="DynamicValue{T}"/>，写法同音频节点的 <c>Volume</c>/<c>Speed</c>）。
    /// <para>
    /// <b>读</b>：<c>video.Position.Value</c> = 当前时间。<br/>
    /// <b>赋标量</b>：<c>video.Position = TimeSpan.FromSeconds(5)</c> = 请求定位（立即返回，
    /// 解码线程完成定位后 <see cref="Current"/> 才换成目标帧）。<br/>
    /// <b>赋 Lambda</b>：<c>video.Position = new DynamicValue&lt;TimeSpan&gt;(() =&gt; 某时钟)</c> =
    /// <b>跟随外部时钟</b>（解码线程按这个时间对齐当前帧）。
    /// </para>
    /// <para>
    /// 视频解码不需要效果器/插件，所以时间轴可以整个交给别人当主时钟——
    /// 典型用法是绑到音频（音频能挂加速/变速插件：音频走多快，画面就跟多快），
    /// 音频挂了就退回自己的计时器（赋标量/内部时钟），音频恢复后再绑回来。
    /// </para>
    /// </summary>
    DynamicValue<TimeSpan> Position { get; set; }

    /// <summary>
    /// 播放状态（<b>可赋值</b>，写法同音频的 <c>Play()/Pause()/Stop()</c>）：
    /// <list type="bullet">
    /// <item><see cref="VideoPlayerState.Playing"/> = 播放（= <see cref="Play"/>）</item>
    /// <item><see cref="VideoPlayerState.Paused"/> = 暂停（= <see cref="Pause"/>）</item>
    /// <item><see cref="VideoPlayerState.Stopped"/> = 停止并回到开头（= <see cref="Stop"/>）</item>
    /// <item><see cref="VideoPlayerState.Ended"/> = <b>只读结果</b>（播到末尾自然进入），赋值无效</item>
    /// </list>
    /// </summary>
    VideoPlayerState State { get; set; }

    /// <summary>是否循环播放。</summary>
    bool Loop { get; set; }

    /// <summary>推进倍率（&gt;0，1 = 原速）。</summary>
    double Speed { get; set; }

    /// <summary>
    /// 当前帧（<b>借用</b>：不要 Dispose；在当前帧还留在预取窗口里时有效）。
    /// 尚未解出任何帧时为 <c>null</c>。
    /// </summary>
    IVideoFrame Current { [return: Borrow] get; }

    /// <summary>换帧序号：每换一帧 +1（控件用它判断「换帧了」，比比较像素便宜）。</summary>
    long Version { get; }

    /// <summary>
    /// 在「当前帧保证有效」的前提下使用它：回调期间该帧的缓冲会被额外持有一份引用，
    /// 预取窗口不会把它回收给新帧覆写。<paramref name="use"/> 为 null 或没有当前帧时不做任何事。
    /// <para>
    /// 要跨调用保留帧、或担心被换帧/texture 上传与 worker 竞争时用它，
    /// 而不是直接读 <see cref="Current"/>。
    /// </para>
    /// </summary>
    void UseCurrent(Action<IVideoFrame> use);

    /// <summary><see cref="UseCurrent(Action{IVideoFrame})"/> 的带返回值版本；没有当前帧时返回 default。</summary>
    TResult UseCurrent<TResult>(Func<IVideoFrame, TResult> use);

    /// <summary>
    /// 取指定时间的帧（<b>自有</b>：用完 <c>Dispose()</c> 归还缓冲）。
    /// <para>命中预取窗口时立即返回；否则先定位到该时间再解码。取不到返回 <c>null</c>。</para>
    /// </summary>
    [MayBlock(MayBlockKind.WAIT, "未命中预取窗口时阻塞等待解码线程解出目标帧。")]
    [SideEffect(SideEffectKind.RESOURCE_ACQUISITION, "返回自有帧（持有缓冲引用），调用方需 Dispose 归还。")]
    [return: Owned]
    IVideoFrame GetFrame(TimeSpan time);

    /// <summary>开始播放（已在播/已播完时是 no-op：播完请先设 <see cref="Position"/>）。立即返回。</summary>
    void Play();

    /// <summary>暂停（保持当前帧）。立即返回。</summary>
    void Pause();

    /// <summary>停止：回到开头并停在 Stopped。立即返回。</summary>
    void Stop();

    /// <summary>回到开头（等效 <see cref="Stop"/>）。</summary>
    void Reset();

    /// <summary>当前帧之前保留几帧（热更新；越小越省内存）。</summary>
    int PrefetchBehind { get; set; }

    /// <summary>当前帧之后预解码几帧（热更新）。</summary>
    int PrefetchAhead { get; set; }
}
