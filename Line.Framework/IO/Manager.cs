using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 输入管理器：模块化事件分发。
/// <para>
/// 只负责三件事：<b>注册处理器</b>、<b>按顺序分发事件</b>、<b>暴露原始事件流</b>。
/// 鼠标/键盘/触摸的具体实现位于默认后端（<c>LegacyInputManager</c> 与
/// <c>MouseHandler</c> 等），Core 不内置任何默认处理器。
/// </para>
/// <para>
/// <b>原始事件流</b>（<see cref="RawEvent"/>）用于子 UI：嵌套 UI 的
/// InputManager 可以订阅上级管理器的原始事件，在自己的处理器里换算坐标/
/// 过滤后通过 <see cref="Dispatch"/> 重新分发到本级处理器。
/// </para>
/// </summary>
public class InputManager
{
    protected readonly IHost _window;

    /// <summary>宿主（供处理器读取缩放/尺寸/相对模式）。</summary>
    public IHost Host => _window;

    private readonly List<InputHandler> handlers = [];
    private readonly Dictionary<Type, InputHandler> handlersByGroup = [];

    /// <summary>已注册的处理器快照（注册顺序 = 分发顺序）。</summary>
    public IReadOnlyList<InputHandler> Handlers
    {
        get
        {
            lock (FrameworkSync.Gate)
                return handlers.ToArray();
        }
    }

    /// <summary>
    /// 原始事件流：每收到一个事件（无论是否被本管理器消费）都会触发。
    /// <para>
    /// 在处理器分发<b>之后</b>触发，订阅者读到的指针/按键状态已经更新；
    /// 子 UI 管理器用它订阅上级输入，再交给自己的处理器处理/再分发。
    /// </para>
    /// </summary>
    private Action<IWindowEvent> rawEvent;

    public event Action<IWindowEvent> RawEvent
    {
        add
        {
            lock (FrameworkSync.Gate)
                rawEvent += value;
        }
        remove
        {
            lock (FrameworkSync.Gate)
                rawEvent -= value;
        }
    }

    /// <summary>
    /// 没有任何处理器消费的事件。原生事件给 <see cref="UnknownEvent.Native"/>，
    /// 抽象事件给事件对象本身。
    /// </summary>
    private Action<object> onUnknown;

    public event Action<object> OnUnknown
    {
        add
        {
            lock (FrameworkSync.Gate)
                onUnknown += value;
        }
        remove
        {
            lock (FrameworkSync.Gate)
                onUnknown -= value;
        }
    }

    public InputManager(IHost window)
    {
        _window = window;
        SubscribeEvents();
    }

    /// <summary>
    /// 无宿主的独立管理器：事件由调用方通过 <see cref="Dispatch"/> 送入。
    /// <para>UI 层每个节点自己的管理器走这个入口。</para>
    /// </summary>
    public InputManager() { }

    #region 处理器注册

    /// <summary>
    /// 注册一个处理器。同一个 <see cref="InputHandler.Group"/> 只能有一个，
    /// 重复注册抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public void RegisterHandler(InputHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (FrameworkSync.Gate)
        {
            var group = handler.Group ?? handler.GetType();
            if (handlersByGroup.ContainsKey(group))
            {
                throw new InvalidOperationException(
                    $"An input handler for group '{group.Name}' is already registered "
                        + $"({handlersByGroup[group].GetType().Name})."
                );
            }

            handler.Manager = this;
            handlersByGroup.Add(group, handler);
            handlers.Add(handler);
        }
    }

    /// <summary>注销处理器；不存在时返回 <c>false</c>。</summary>
    public bool UnregisterHandler(InputHandler handler)
    {
        if (handler == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (!handlers.Remove(handler))
                return false;

            handlersByGroup.Remove(handler.Group ?? handler.GetType());
            handler.Manager = null;
            return true;
        }
    }

    /// <summary>按类型取处理器；找不到时抛 <see cref="KeyNotFoundException"/>。</summary>
    public T GetHandler<T>()
        where T : InputHandler
    {
        if (TryGetHandler<T>(out var handler))
            return handler;

        throw new KeyNotFoundException($"No input handler registered for {typeof(T).Name}.");
    }

    /// <summary>按类型取处理器；不存在时返回 <c>false</c>。</summary>
    public bool TryGetHandler<T>(out T handler)
        where T : InputHandler
    {
        lock (FrameworkSync.Gate)
        {
            if (handlersByGroup.TryGetValue(typeof(T), out var byGroup) && byGroup is T typed)
            {
                handler = typed;
                return true;
            }

            foreach (var h in handlers)
            {
                if (h is T match)
                {
                    handler = match;
                    return true;
                }
            }

            handler = null;
            return false;
        }
    }

    #endregion

    #region 分发

    protected virtual void SubscribeEvents()
    {
        if (_window != null)
            _window.OnEvent += Dispatch;
    }

    /// <summary>
    /// 分发一个事件：先触发 <see cref="RawEvent"/>，再按注册顺序询问
    /// 声明了该类型的处理器；第一个返回 <c>true</c> 的中止。
    /// 子 UI 处理器也可以直接调用本方法把换算后的事件送入本级。
    /// </summary>
    public virtual Task Dispatch(IWindowEvent evt)
    {
        TryDispatch(evt);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 同步分发并返回是否有处理器消费。
    /// <para>
    /// UI 树的路由需要“本级是否消费”的结果；处理器返回 <c>true</c>
    /// 只截断本级后续处理器，<b>不影响</b>调用方是否继续向下传播。
    /// </para>
    /// </summary>
    public bool TryDispatch(IWindowEvent evt)
    {
        if (evt == null)
            return false;

        lock (FrameworkSync.Gate)
        {
            bool handled = false;

            foreach (var handler in handlers)
            {
                if (!Declares(handler, evt))
                    continue;

                if (handler.Handle(evt))
                {
                    handled = true;
                    break;
                }
            }

            // 原始事件流在处理器之后触发：订阅者（子 UI）读到的
            // 指针状态、按键表已经是本事件处理完的样子。
            rawEvent?.Invoke(evt);

            if (!handled)
                onUnknown?.Invoke(evt is UnknownEvent unknown ? unknown.Native ?? evt : evt);

            return handled;
        }
    }

    /// <summary>本管理器是否有处理器声明处理该事件（含原生事件类型）。</summary>
    public bool HandlesEvent(IWindowEvent evt)
    {
        if (evt == null)
            return false;

        lock (FrameworkSync.Gate)
            return handlers.Any(h => Declares(h, evt));
    }

    private static bool Declares(InputHandler handler, IWindowEvent evt)
    {
        var eventType = evt.GetType();

        foreach (var declared in handler.EventTypes)
        {
            if (declared.IsAssignableFrom(eventType))
                return true;
        }

        if (evt is UnknownEvent { Native: { } native })
        {
            var nativeType = native.GetType();
            foreach (var declared in handler.RawEventTypes)
            {
                if (declared.IsAssignableFrom(nativeType))
                    return true;
            }
        }

        return false;
    }

    #endregion
}
