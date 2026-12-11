using System.Numerics;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// 鼠标状态与处理器（默认后端实现）。
/// <para>
/// 需要使用时由调用方显式挂到 <see cref="InputManager"/> 上 ——
/// 新输入层刻意不内置任何默认处理器。
/// </para>
/// </summary>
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

/// <summary>鼠标事件处理器：维护光标位置、按键表、滚轮与指针事件。</summary>
public sealed class MouseHandler : MouseState
{
    private static readonly Type[] HandledEvents =
    [
        typeof(MouseButtonEvent),
        typeof(MouseWheelEvent),
        typeof(MouseMotionEvent),
    ];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    /// <summary>当前指针事件是否由触摸转换而来。</summary>
    public bool IsPointerTouch { get; internal set; }

    public event Action<IMouse, MouseButton> MouseDown;
    public event Action<IMouse, MouseButton> MouseUp;
    public event Action<IMouse> MouseWheel;
    public event Action<IMouse> MouseMove;

    public event Action<ICursor> CursorDown;
    public event Action<ICursor> CursorMove;
    public event Action<ICursor> CursorUp;

    public override bool Handle(IWindowEvent evt)
    {
        switch (evt)
        {
            case MouseButtonEvent b:
                OnButton(b);
                return true;

            case MouseWheelEvent w:
                WheelDelta = w.Delta;
                MouseWheel?.Invoke(this);
                return true;

            case MouseMotionEvent m:
                OnMotion(m);
                return true;

            default:
                return false;
        }
    }

    private void OnButton(MouseButtonEvent e)
    {
        IsPointerTouch = e.IsTouch;

        if (Host is { } host && !host.EnableMouseRelative)
        {
            // 按键事件自带坐标：首次进入一个还没收到 Motion 的宿主时，
            // Position 可能仍是 (0,0)。相对模式由增量累加维护，不能用绝对坐标覆盖。
            Vector2 position = e.Position * host.Scale;
            if (position != Position)
            {
                Position = position;
                CursorMove?.Invoke(this);
            }
        }

        if (e.IsDown)
        {
            if (!down.Contains(e.Button))
                down.Add(e.Button);

            MouseDown?.Invoke(this, e.Button);
            CursorDown?.Invoke(this);
        }
        else
        {
            down.Remove(e.Button);
            MouseUp?.Invoke(this, e.Button);
            CursorUp?.Invoke(this);
        }
    }

    private void OnMotion(MouseMotionEvent e)
    {
        IsPointerTouch = e.IsTouch;

        if (Host is not { } host)
            return;

        Vector2 next;

        if (host.EnableMouseRelative)
        {
            next = Position + e.Delta * host.Scale;
            next = Vector2.Clamp(next, Vector2.Zero, host.Size * host.Scale);
        }
        else
        {
            next = e.Position * host.Scale;
        }

        if (next == Position)
            return;

        Position = next;
        MouseMove?.Invoke(this);
        CursorMove?.Invoke(this);
    }
}
