namespace Line.Framework.IO.Events;

/// <summary>
/// 无法转换的原始事件。
/// <para>
/// <b>抽象层的分界线就在这里</b>：能完整转换的事件用对应的抽象类型，
/// 并且<b>不</b>携带原生副本 —— 抽象层已经无损表达了它的全部信息。
/// 只有<b>转换不了</b>的类型才落到本类，此时 <see cref="Native"/> 是
/// 唯一的内容来源。
/// </para>
/// <para>
/// <b>兜底而不是丢弃</b>：后端的某些事件类型没有对应的预设（手柄、剪贴板、
/// 传感器、拖放、手势…），把它们塞进这里交给消费方自己判断，比静默丢弃好 ——
/// 「事件不见了」是最难查的一类问题。
/// </para>
/// </summary>
public sealed class UnknownEvent : IWindowEvent
{
    public UnknownEvent(IWindow window, TimeSpan time, object native, bool isGlobal = false)
    {
        Window = window;
        Time = time;
        Native = native;
        IsGlobal = isGlobal;
    }

    /// <inheritdoc />
    public IWindow Window { get; }

    /// <inheritdoc />
    public TimeSpan Time { get; }

    /// <summary>
    /// 后端原生事件（<c>SDL3.SDL.Event</c> 或 <c>SDL2.SDL.SDL_Event</c> 的装箱）。
    /// <para>
    /// <b>本类的内容全部在这里</b> —— 没有抽象化，所以也谈不上「字段映射
    /// 有没有遗漏」。需要读它时请先判断类型：
    /// <c>if (e.Native is SDL3.SDL.Event raw) ...</c>
    /// </para>
    /// <para>
    /// <b>不要长期依赖它的类型</b>：那是后端契约，换后端就变。若某类事件
    /// 经常被这样读取，说明应该给它补一个抽象类型，而不是让调用方
    /// 长期贴着原生结构写代码。
    /// </para>
    /// <para>
    /// <b>有效性</b>：装箱的是一份<b>值拷贝</b>，不指向 SDL 内部缓冲区，
    /// 因此可以安全地跨帧保存。<c>SDL.Event</c> 是结构体，唯一例外是
    /// 其中的字符串指针字段 —— 需要文本时请先解码，不要留到下一次
    /// <c>SDL_PumpEvents</c> 之后再用。
    /// </para>
    /// </summary>
    public object Native { get; }

    /// <summary>
    /// 是否是「无来源窗口」的全局事件（被路由到 <see cref="Window"/> 代管）。
    /// </summary>
    public bool IsGlobal { get; }
}
