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

    /// <summary>是否有任意鼠标键被按下（UI 处理器判断是否继续接收拖拽）。</summary>
    public bool AnyButtonDown => down.Count > 0;

    /// <summary>鼠标按键是否被按下。</summary>
    public bool IsMouseButtonDown(MouseButton Button) => down.Contains(Button);
}

/// <summary>鼠标事件处理器：维护光标位置、按键表、滚轮与指针事件。</summary>
public class MouseHandler : MouseState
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

    private bool lockCursor;

    /// <summary>
    /// 锁定光标（相对鼠标模式）：光标被窗口捕获、没有绝对位置，
    /// 鼠标移动以增量累加到 <see cref="MouseState.Position"/>。
    /// <para>
    /// 写入会同步到宿主的 <see cref="IHost.EnableMouseRelative"/>；
    /// 有宿主时读取值以宿主为准（别处改了相对模式这里也能看到）。
    /// 没有宿主时只记在本地。
    /// </para>
    /// </summary>
    public virtual bool LockCursor
    {
        get => Host is { } host ? host.EnableMouseRelative : lockCursor;
        set
        {
            lockCursor = value;
            if (Host is { } host && host.EnableMouseRelative != value)
                host.EnableMouseRelative = value;
        }
    }

    public event Action<IMouse, MouseButton> MouseDown;
    public event Action<IMouse, MouseButton> MouseUp;
    public event Action<IMouse> MouseWheel;
    public event Action<IMouse> MouseMove;

    public event Action<ICursor> CursorDown;
    public event Action<ICursor> CursorMove;
    public event Action<ICursor> CursorUp;

    public override bool Handle(IWindowEvent evt)
    {
        if (!AcceptEvent(evt))
            return false;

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

    /// <summary>
    /// 是否接收该事件。UI 派生类在这里做焦点/命中过滤；
    /// 返回 <c>false</c> 时本处理器完全跳过它。
    /// </summary>
    protected virtual bool AcceptEvent(IWindowEvent evt) => true;

    /// <summary>
    /// 绝对位置映射。UI 派生类在这里把全局坐标反解成控件局部坐标。
    /// </summary>
    protected virtual Vector2 MapPosition(Vector2 position) => position;

    /// <summary>增量映射（旋转/缩放）；默认不变。</summary>
    protected virtual Vector2 MapDelta(Vector2 delta) => delta;

    private void OnButton(MouseButtonEvent e)
    {
        IsPointerTouch = e.IsTouch;

        bool relative = Host?.EnableMouseRelative ?? false;
        float scale = Host?.Scale ?? 1f;

        if (!relative)
        {
            // 按键事件自带坐标：首次进入一个还没收到 Motion 的宿主时，
            // Position 可能仍是 (0,0)。相对模式由增量累加维护，不能用绝对坐标覆盖。
            Vector2 position = MapPosition(e.Position) * scale;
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

        float scale = Host?.Scale ?? 1f;
        Vector2 next;

        if (Host?.EnableMouseRelative ?? false)
        {
            next = Position + MapDelta(e.Delta) * scale;

            if (Host is { } host)
                next = Vector2.Clamp(next, Vector2.Zero, host.Size * scale);
        }
        else
        {
            next = MapPosition(e.Position) * scale;
        }

        if (next == Position)
            return;

        Position = next;
        MouseMove?.Invoke(this);
        CursorMove?.Invoke(this);
    }
}
