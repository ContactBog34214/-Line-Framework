using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 输入事件处理器：InputManager 的一个模块。
/// <para>
/// 每个处理器声明自己能消费的<b>抽象事件类型</b>（<see cref="EventTypes"/>）
/// 和<b>原生事件类型</b>（<see cref="RawEventTypes"/>，即
/// <see cref="UnknownEvent.Native"/> 的类型）；事件按注册顺序依次询问，
/// 处理器返回 <c>true</c> 表示已消费并中止后续分发。
/// </para>
/// <para>
/// 一个 <see cref="Group"/> 同时只能注册一个处理器（与 AppModule 相同）。
/// 处理器自己保存解析后的状态（光标位置、按键表、点击事件等），
/// 通过 <see cref="InputManager.GetHandler{T}"/> 取用。
/// </para>
/// </summary>
public abstract class InputHandler
{
    /// <summary>所属管理器；注册时由 <see cref="InputManager"/> 写入。</summary>
    public InputManager Manager { get; internal set; }

    /// <summary>宿主（缩放、窗口尺寸、相对鼠标模式）；可能为 null。</summary>
    protected IHost Host => Manager?.Host;

    /// <summary>
    /// 分组键：同一分组只能存在一个处理器。默认按具体类型分组。
    /// </summary>
    public virtual Type Group => GetType();

    /// <summary>本处理器能消费的抽象事件类型（<see cref="IWindowEvent"/> 子类）。</summary>
    public virtual IReadOnlyList<Type> EventTypes => Array.Empty<Type>();

    /// <summary>
    /// 本处理器能消费的原生事件类型（<see cref="UnknownEvent.Native"/> 的类型）。
    /// <para>原生类型属于后端契约，只有具体后端或它的扩展才应声明。</para>
    /// </summary>
    public virtual IReadOnlyList<Type> RawEventTypes => Array.Empty<Type>();

    /// <summary>处理一个事件；返回 <c>true</c> 表示已消费。</summary>
    public virtual bool Handle(IWindowEvent evt) => false;
}
