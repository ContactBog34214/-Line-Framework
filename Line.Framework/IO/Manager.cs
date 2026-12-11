using System.Numerics;
using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 输入管理器：把宿主窗口的事件流分发给一组模块化的
/// <see cref="InputHandler"/>。
/// <para>
/// <b>每个 InputModule 独占一个 InputManager</b>：模块负责定时 Pump/Poll 窗口，
/// 管理器只负责“这个事件归谁处理”。手势、焦点、文本编辑都在处理器之外，
/// 通过处理器暴露的状态与事件实现。
/// </para>
/// <para>
/// <b>分发规则</b>：按注册顺序遍历处理器；处理器声明自己能处理的抽象事件
/// 类型或原生事件类型（<see cref="UnknownEvent"/>）后才会被询问；
/// <see cref="InputHandler.Handle"/> 返回 <c>true</c> 即中止分发。
/// 没有任何处理器消费的事件最后交给 <see cref="OnUnknown"/>。
/// </para>
/// </summary>
public class InputManager
{
    /// <summary>
    /// 宿主。<b>类型是 <see cref="IHost"/> 而不是 WindowType</b> ——
    /// 输入只关心「缩放多少、是否相对模式、窗口多大、事件从哪来」。
    /// </summary>
    protected readonly IHost _window;

    /// <summary>宿主（供处理器读取缩放/尺寸/相对模式）。</summary>
    public IHost Host => _window;

    private readonly MouseHandler mouseHandler = new();
    private readonly KeyboardHandler keyboardHandler = new();
    private readonly TouchHandler touchHandler = new();

    private readonly List<InputHandler> handlers = [];
    private readonly Dictionary<Type, InputHandler> handlersByGroup = [];

    /// <summary>已注册的处理器（注册顺序 = 分发顺序）。</summary>
    public IReadOnlyList<InputHandler> Handlers => handlers;

    /// <summary>鼠标状态与事件（由 <see cref="MouseHandler"/> 维护）。</summary>
    public virtual MouseState Mouse => mouseHandler;

    /// <summary>键盘状态与事件（由 <see cref="KeyboardHandler"/> 维护）。</summary>
    public virtual KeyboardState Keyboard => keyboardHandler;

    /// <summary>触摸状态与事件（由 <see cref="TouchHandler"/> 维护）。</summary>
    public virtual TouchState Touch => touchHandler;

    /// <summary>最新一个指针位置（鼠标或触摸）。</summary>
    public Vector2 CursorPosition { get; set; }

    /// <summary>
    /// 没有任何处理器消费的事件。原生事件会直接给 <see cref="UnknownEvent.Native"/>，
    /// 抽象事件则给事件对象本身。
    /// </summary>
    public event Action<object> OnUnknown;

    /// <param name="window">事件来源与坐标缩放提供者；可以为 null（由派生类直接喂事件）。</param>
    /// <param name="registerDefaultHandlers">
    /// 是否自动注册 <see cref="MouseHandler"/> / <see cref="KeyboardHandler"/> /
    /// <see cref="TouchHandler"/>。传 <c>false</c> 时由调用方完全控制注册顺序。
    /// </param>
    public InputManager(IHost window, bool registerDefaultHandlers = true)
    {
        _window = window;

        if (registerDefaultHandlers)
        {
            // 默认处理器按“指针 → 键盘/文本 → 触摸”注册。
            RegisterHandler(mouseHandler);
            RegisterHandler(keyboardHandler);
            RegisterHandler(touchHandler);
        }

        SubscribeEvents();
        CursorMove += i => CursorPosition = i.Position;
    }

    #region 处理器注册

    /// <summary>
    /// 注册一个处理器。同一个 <see cref="InputHandler.Group"/> 只能有一个，
    /// 重复注册会抛 <see cref="InvalidOperationException"/>（与 AppModule 一致）。
    /// </summary>
    public void RegisterHandler(InputHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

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

    /// <summary>注销处理器；不存在时返回 <c>false</c>。</summary>
    public bool UnregisterHandler(InputHandler handler)
    {
        if (handler == null || !handlers.Remove(handler))
            return false;

        handlersByGroup.Remove(handler.Group ?? handler.GetType());
        handler.Manager = null;
        return true;
    }

    /// <summary>
    /// 按类型取处理器；分组键就是 <typeparamref name="T"/>，找不到时抛异常。
    /// </summary>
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
        if (
            handlersByGroup.TryGetValue(typeof(T), out var byGroup)
            && byGroup is T typed
        )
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

    #endregion

    // 事件门面：保持 InputManager 的旧调用方式，实际监听在对应处理器上。
    public event Action<KeyCode> KeyDown
    {
        add => keyboardHandler.KeyDown += value;
        remove => keyboardHandler.KeyDown -= value;
    }

    public event Action<KeyCode> KeyUp
    {
        add => keyboardHandler.KeyUp += value;
        remove => keyboardHandler.KeyUp -= value;
    }

    public event Action<string> TextInput
    {
        add => keyboardHandler.TextInput += value;
        remove => keyboardHandler.TextInput -= value;
    }

    public event Action<IMouse, MouseButton> MouseDown
    {
        add => mouseHandler.MouseDown += value;
        remove => mouseHandler.MouseDown -= value;
    }

    public event Action<IMouse, MouseButton> MouseUp
    {
        add => mouseHandler.MouseUp += value;
        remove => mouseHandler.MouseUp -= value;
    }

    /// <summary>滚轮事件；增量见 <see cref="MouseState.WheelDelta"/>。</summary>
    public event Action<IMouse> MouseWheel
    {
        add => mouseHandler.MouseWheel += value;
        remove => mouseHandler.MouseWheel -= value;
    }

    public event Action<IMouse> MouseMove
    {
        add => mouseHandler.MouseMove += value;
        remove => mouseHandler.MouseMove -= value;
    }

    public event Action<(ulong Id, TouchPoint Finger)> FingerDown
    {
        add => touchHandler.FingerDown += value;
        remove => touchHandler.FingerDown -= value;
    }

    public event Action<(ulong Id, TouchPoint Finger)> FingerUp
    {
        add => touchHandler.FingerUp += value;
        remove => touchHandler.FingerUp -= value;
    }

    public event Action<(ulong Id, TouchPoint Finger)> FingerMove
    {
        add => touchHandler.FingerMove += value;
        remove => touchHandler.FingerMove -= value;
    }

    /// <summary>指针设备按下（鼠标与触摸共用的事件流）。</summary>
    public virtual event Action<ICursor> CursorDown;

    /// <summary>指针设备移动（鼠标与触摸共用的事件流）。</summary>
    public virtual event Action<ICursor> CursorMove;

    /// <summary>指针设备松开（鼠标与触摸共用的事件流）。</summary>
    public virtual event Action<ICursor> CursorUp;

    internal void RaiseCursorDown(ICursor cursor) => CursorDown?.Invoke(cursor);

    internal void RaiseCursorMove(ICursor cursor) => CursorMove?.Invoke(cursor);

    internal void RaiseCursorUp(ICursor cursor) => CursorUp?.Invoke(cursor);

    #region 分发

    protected virtual void SubscribeEvents()
    {
        // 宿主为 null 时不订阅：完全由派生类喂事件。
        if (_window != null)
            _window.OnEvent += HandleEvent;
    }

    /// <summary>
    /// 事件分发入口：按注册顺序询问声明了该类型的处理器，
    /// 第一个返回 <c>true</c> 的处理器中止分发。
    /// </summary>
    protected virtual Task HandleEvent(IWindowEvent evt)
    {
        if (evt == null)
            return Task.CompletedTask;

        foreach (var handler in handlers)
        {
            if (!Declares(handler, evt))
                continue;

            if (handler.Handle(evt))
                return Task.CompletedTask;
        }

        // 没有任何处理器消费：交给兜底。
        OnUnknown?.Invoke(evt is UnknownEvent unknown ? unknown.Native ?? evt : evt);
        return Task.CompletedTask;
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

    #region 状态 / 剪贴板

    /// <summary>获取剪切板文本。</summary>
    public virtual string GetClipBoardText() => _window?.GetClipboardText();

    /// <summary>写入剪切板文本。</summary>
    public virtual bool SetClipBoardText(string text) =>
        _window?.SetClipboardText(text ?? "") ?? false;

    /// <summary>判断按键是否按下。</summary>
    public virtual bool IsKeyDown(KeyCode key) => Keyboard.IsKeyDown(key);

    /// <summary>判断鼠标按键是否按下。</summary>
    public virtual bool IsMouseButtonDown(MouseButton button) => Mouse.IsMouseButtonDown(button);

    /// <summary>是否有任意触摸点处于按下状态。</summary>
    public bool IsTouchActive => Touch.Touches.Count > 0;

    /// <summary>当前指针事件是否由触摸转换而来。</summary>
    public bool IsPointerTouch => mouseHandler.IsPointerTouch;

    #endregion
}

/// <summary>鼠标状态（同时可作为自定义处理器的基类）。</summary>
public class MouseState : InputHandler, IMouse
{
    /// <summary>光标绝对位置。</summary>
    public Vector2 Position { get; set; } = new();

    /// <summary>滚轮增量。</summary>
    public Vector2 WheelDelta { get; set; } = new();

    internal List<MouseButton> down = [];

    /// <summary>鼠标按键是否被按下。</summary>
    public bool IsMouseButtonDown(MouseButton Button) => down.Contains(Button);
}

/// <summary>键盘状态（同时可作为自定义处理器的基类）。</summary>
public class KeyboardState : InputHandler, IKey
{
    /// <summary>当前被按下的按键。</summary>
    public List<KeyCode> Keys { get; set; } = [];

    /// <summary>按键是否被按下。</summary>
    public bool IsKeyDown(KeyCode key) => Keys.Contains(key);
}

/// <summary>触摸状态（同时可作为自定义处理器的基类）。</summary>
public class TouchState : InputHandler, ITouchDevice
{
    /// <summary>所有触摸点。</summary>
    public Dictionary<ulong, ICursor> Touches { get; set; } = new();

    /// <summary>获取触摸点。</summary>
    public ICursor GetTouch(ulong Id) =>
        Touches.TryGetValue(Id, out var result) ? result : null;
}

/// <summary>单个触摸点。</summary>
public class TouchPoint : ICursor
{
    /// <summary>触摸点绝对位置。</summary>
    public Vector2 Position { get; set; } = new();
}
