using System.Numerics;
using Line.Framework.Default.IO.Input;
using Line.Framework.IO;

namespace Line.Framework.Default.IO;

/// <summary>
/// 旧输入 API 门面：包装模块化的 <see cref="InputManager"/>，
/// 把历史调用转发到对应处理器。
/// <para>
/// 处理器<b>不会自动挂载</b>：调用某个旧成员时如果缺少它需要的处理器，
/// 直接抛 <see cref="NotSupportedException"/>，避免静默失效。
/// 例如没有 <see cref="MouseHandler"/> 时访问 <see cref="Mouse"/> /
/// <see cref="MouseDown"/> / <see cref="IsMouseButtonDown"/> 都会抛。
/// </para>
/// </summary>
public sealed class LegacyInputManager : IInputRoot
{
    private readonly InputManager manager;

    private Vector2 cursorPosition;
    private MouseHandler subscribedMouse;
    private TouchHandler subscribedTouch;

    private Action<ICursor> cursorDown;
    private Action<ICursor> cursorMove;
    private Action<ICursor> cursorUp;

    public LegacyInputManager(InputManager manager)
    {
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    /// <summary>底层模块化管理器。</summary>
    public InputManager Manager => manager;

    private T Require<T>()
        where T : InputHandler
    {
        if (manager.TryGetHandler<T>(out var handler))
            return handler;

        throw new NotSupportedException(
            $"{typeof(T).Name} is not mounted on the InputManager. "
                + $"Register it explicitly: manager.RegisterHandler(new {typeof(T).Name}())."
        );
    }

    #region 状态

    public IMouse Mouse => Require<MouseHandler>();

    public IKey Keyboard => Require<KeyboardHandler>();

    public ITouchDevice Touch => Require<TouchHandler>();

    public Vector2 CursorPosition
    {
        get
        {
            EnsurePointerSubscriptions();
            return cursorPosition;
        }
    }

    /// <summary>宿主缩放（原始窗口坐标 → UI 坐标）。</summary>
    public float Scale => manager.Host?.Scale ?? 1f;

    public bool IsPointerTouch => Require<MouseHandler>().IsPointerTouch;

    public bool IsTouchActive => Require<TouchHandler>().Touches.Count > 0;

    public bool IsKeyDown(KeyCode key) => Require<KeyboardHandler>().IsKeyDown(key);

    public bool IsMouseButtonDown(MouseButton button) =>
        Require<MouseHandler>().IsMouseButtonDown(button);

    public string GetClipBoardText() => manager.Host?.GetClipboardText();

    public bool SetClipBoardText(string text) =>
        manager.Host?.SetClipboardText(text ?? "") ?? false;

    #endregion

    #region 事件

    /// <summary>原始事件流，直接转发底层管理器。</summary>
    public event Action<IWindowEvent> RawEvent
    {
        add => manager.RawEvent += value;
        remove => manager.RawEvent -= value;
    }

    public event Action<KeyCode> KeyDown
    {
        add => Require<KeyboardHandler>().KeyDown += value;
        remove
        {
            if (manager.TryGetHandler<KeyboardHandler>(out var h))
                h.KeyDown -= value;
        }
    }

    public event Action<KeyCode> KeyUp
    {
        add => Require<KeyboardHandler>().KeyUp += value;
        remove
        {
            if (manager.TryGetHandler<KeyboardHandler>(out var h))
                h.KeyUp -= value;
        }
    }

    public event Action<string> TextInput
    {
        add => Require<KeyboardHandler>().TextInput += value;
        remove
        {
            if (manager.TryGetHandler<KeyboardHandler>(out var h))
                h.TextInput -= value;
        }
    }

    public event Action<IMouse, MouseButton> MouseDown
    {
        add => Require<MouseHandler>().MouseDown += value;
        remove
        {
            if (manager.TryGetHandler<MouseHandler>(out var h))
                h.MouseDown -= value;
        }
    }

    public event Action<IMouse, MouseButton> MouseUp
    {
        add => Require<MouseHandler>().MouseUp += value;
        remove
        {
            if (manager.TryGetHandler<MouseHandler>(out var h))
                h.MouseUp -= value;
        }
    }

    public event Action<IMouse> MouseWheel
    {
        add => Require<MouseHandler>().MouseWheel += value;
        remove
        {
            if (manager.TryGetHandler<MouseHandler>(out var h))
                h.MouseWheel -= value;
        }
    }

    public event Action<IMouse> MouseMove
    {
        add => Require<MouseHandler>().MouseMove += value;
        remove
        {
            if (manager.TryGetHandler<MouseHandler>(out var h))
                h.MouseMove -= value;
        }
    }

    public event Action<(ulong Id, ICursor Finger)> FingerDown
    {
        add => Require<TouchHandler>().FingerDown += value;
        remove
        {
            if (manager.TryGetHandler<TouchHandler>(out var h))
                h.FingerDown -= value;
        }
    }

    public event Action<(ulong Id, ICursor Finger)> FingerUp
    {
        add => Require<TouchHandler>().FingerUp += value;
        remove
        {
            if (manager.TryGetHandler<TouchHandler>(out var h))
                h.FingerUp -= value;
        }
    }

    public event Action<(ulong Id, ICursor Finger)> FingerMove
    {
        add => Require<TouchHandler>().FingerMove += value;
        remove
        {
            if (manager.TryGetHandler<TouchHandler>(out var h))
                h.FingerMove -= value;
        }
    }

    /// <summary>
    /// 指针按下（鼠标 + 触摸）。
    /// <para>
    /// 至少需要挂载鼠标或触摸处理器之一，否则订阅时抛
    /// <see cref="NotSupportedException"/>。
    /// </para>
    /// </summary>
    public event Action<ICursor> CursorDown
    {
        add
        {
            EnsurePointerSubscriptions();
            cursorDown += value;
        }
        remove => cursorDown -= value;
    }

    public event Action<ICursor> CursorMove
    {
        add
        {
            EnsurePointerSubscriptions();
            cursorMove += value;
        }
        remove => cursorMove -= value;
    }

    public event Action<ICursor> CursorUp
    {
        add
        {
            EnsurePointerSubscriptions();
            cursorUp += value;
        }
        remove => cursorUp -= value;
    }

    private void EnsurePointerSubscriptions()
    {
        MouseHandler mouse = manager.TryGetHandler<MouseHandler>(out var m) ? m : null;
        TouchHandler touch = manager.TryGetHandler<TouchHandler>(out var t) ? t : null;

        if (mouse == null && touch == null)
        {
            throw new NotSupportedException(
                "No pointer handler is mounted on the InputManager. "
                    + "Register a MouseHandler or TouchHandler before using cursor APIs."
            );
        }

        if (!ReferenceEquals(subscribedMouse, mouse))
        {
            if (subscribedMouse != null)
            {
                subscribedMouse.CursorDown -= HandleCursorDown;
                subscribedMouse.CursorMove -= HandleCursorMove;
                subscribedMouse.CursorUp -= HandleCursorUp;
            }

            subscribedMouse = mouse;
            if (mouse != null)
            {
                mouse.CursorDown += HandleCursorDown;
                mouse.CursorMove += HandleCursorMove;
                mouse.CursorUp += HandleCursorUp;
            }
        }

        if (!ReferenceEquals(subscribedTouch, touch))
        {
            if (subscribedTouch != null)
            {
                subscribedTouch.CursorDown -= HandleCursorDown;
                subscribedTouch.CursorMove -= HandleCursorMove;
                subscribedTouch.CursorUp -= HandleCursorUp;
            }

            subscribedTouch = touch;
            if (touch != null)
            {
                touch.CursorDown += HandleCursorDown;
                touch.CursorMove += HandleCursorMove;
                touch.CursorUp += HandleCursorUp;
            }
        }

        // 首次订阅时处理器可能已经处理过事件：用它的当前状态初始化缓存，
        // 否则 CursorPosition 会一直返回 (0,0)，直到下一次指针事件。
        if (mouse != null)
            cursorPosition = mouse.Position;
        else if (touch != null)
        {
            foreach (var point in touch.Touches.Values)
            {
                cursorPosition = point.Position;
                break;
            }
        }
    }

    private void HandleCursorDown(ICursor cursor)
    {
        cursorPosition = cursor.Position;
        cursorDown?.Invoke(cursor);
    }

    private void HandleCursorMove(ICursor cursor)
    {
        cursorPosition = cursor.Position;
        cursorMove?.Invoke(cursor);
    }

    private void HandleCursorUp(ICursor cursor)
    {
        cursorPosition = cursor.Position;
        cursorUp?.Invoke(cursor);
    }

    #endregion
}
