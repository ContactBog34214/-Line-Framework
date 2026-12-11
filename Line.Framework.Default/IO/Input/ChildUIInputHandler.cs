using Line.Framework.IO;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// 子 UI 输入桥：订阅上级 <see cref="IInputRoot.RawEvent"/>，
/// 把事件换算到本级坐标后，通过本级 <see cref="InputManager"/> 重新分发。
/// <para>
/// 它本身<b>不是</b>事件消费者：<see cref="InputHandler.EventTypes"/> 为空，
/// 上级事件不会走分发链进到它这里，而是由原始事件流直接驱动。
/// </para>
/// <para>
/// 典型用法：嵌套窗口 / 虚拟屏把自己的 InputManager 挂上它的一个子类，
/// 在 <see cref="Translate"/> 里做坐标反解与焦点过滤，只把真正属于本级的
/// 事件返回；返回的事件会依次进入本级分发（鼠标/键盘处理器再消费）。
/// </para>
/// </summary>
public abstract class ChildUIInputHandler : InputHandler
{
    private IInputRoot parent;

    /// <summary>当前上级输入门面；未挂接时为 <c>null</c>。</summary>
    public IInputRoot Parent => parent;

    /// <summary>
    /// 挂接（或切换）上级输入源。同一个源重复挂接返回 <c>false</c>。
    /// </summary>
    public bool Attach(IInputRoot root)
    {
        if (ReferenceEquals(parent, root))
            return false;

        Detach();

        parent = root;
        if (parent != null)
            parent.RawEvent += HandleParentRawEvent;

        return true;
    }

    /// <summary>断开上级输入源；未挂接时无操作。</summary>
    public void Detach()
    {
        if (parent == null)
            return;

        parent.RawEvent -= HandleParentRawEvent;
        parent = null;
    }

    private void HandleParentRawEvent(IWindowEvent evt)
    {
        if (evt == null || Manager == null)
            return;

        foreach (var translated in Translate(evt))
        {
            if (translated != null)
                DispatchToChild(translated);
        }
    }

    /// <summary>
    /// 把一个上级事件换算成本级事件（可返回 0 个、1 个或多个）。
    /// <para>返回 <c>null</c> 元素会被忽略。</para>
    /// </summary>
    protected abstract IEnumerable<IWindowEvent> Translate(IWindowEvent evt);

    /// <summary>
    /// 送入本级。默认直接分发；需要额外经过宿主事件队列时重写。
    /// </summary>
    protected virtual void DispatchToChild(IWindowEvent evt) => Manager?.Dispatch(evt);
}
