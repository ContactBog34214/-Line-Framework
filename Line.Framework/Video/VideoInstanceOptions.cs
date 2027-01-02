using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>播放实例的创建参数（全部有默认值）。</summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public sealed class VideoInstanceOptions
{
    /// <summary>默认参数。</summary>
    public static readonly VideoInstanceOptions Default = new();

    /// <summary>播到末尾后回到开头继续播。</summary>
    public bool Loop { get; init; }

    /// <summary>创建后（拿到首帧）立即开始播放。</summary>
    public bool AutoPlay { get; init; }

    /// <summary>当前帧<b>之前</b>保留几帧在预取窗口里（0 = 只留当前帧）。</summary>
    public int PrefetchBehind { get; init; } = 1;

    /// <summary>当前帧<b>之后</b>预解码几帧（越多越不容易在播放时卡顿，也越吃内存）。</summary>
    public int PrefetchAhead { get; init; } = 2;

    /// <summary>
    /// 向前定位时，若目标距「已解出的最后一帧」不超过该值：
    /// 直接丢帧前进，<b>不重启解码器</b>（省掉一次子进程启动）。
    /// </summary>
    public TimeSpan ForwardSeekReuseThreshold { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>推进倍率（1 = 原速）。</summary>
    public double Speed { get; init; } = 1d;
}
