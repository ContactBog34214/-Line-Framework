using System.Numerics;
using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 鼠标事件处理器：维护光标位置、按键表与滚轮增量，并发出鼠标/指针事件。
/// </summary>
public sealed class MouseHandler : MouseState
{
    private static readonly Type[] HandledEvents =
    [
        typeof(MouseButtonEvent),
        typeof(MouseWheelEvent),
        typeof(MouseMotionEvent),
    ];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    /// <summary>当前指针事件是否由触摸转换而来（嵌套窗口仍需要区分触摸语义）。</summary>
    public bool IsPointerTouch { get; internal set; }

    /// <summary>鼠标按下。</summary>
    public event Action<IMouse, MouseButton> MouseDown;

    /// <summary>鼠标松开。</summary>
    public event Action<IMouse, MouseButton> MouseUp;

    /// <summary>鼠标滚轮滚动（<see cref="MouseState.WheelDelta"/> 为增量）。</summary>
    public event Action<IMouse> MouseWheel;

    /// <summary>鼠标移动。</summary>
    public event Action<IMouse> MouseMove;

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

        if (Host is { } host)
        {
            // 按键事件自带坐标：首次进入一个还没收到 Motion 的宿主时，
            // Position 可能仍是 (0,0)。相对模式由增量累加维护，不能用绝对坐标覆盖。
            if (!host.EnableMouseRelative)
            {
                Vector2 position = e.Position * host.Scale;
                if (position != Position)
                {
                    Position = position;
                    Manager.RaiseCursorMove(this);
                }
            }
        }

        if (e.IsDown)
        {
            if (!down.Contains(e.Button))
                down.Add(e.Button);

            MouseDown?.Invoke(this, e.Button);
            Manager.RaiseCursorDown(this);
        }
        else
        {
            down.Remove(e.Button);
            MouseUp?.Invoke(this, e.Button);
            Manager.RaiseCursorUp(this);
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
            // Delta 是逻辑坐标增量，同样乘 Scale 换算到 UI 空间；
            // 相对模式没有天然边界，必须钳制在窗口内。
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
        Manager.RaiseCursorMove(this);
    }
}
