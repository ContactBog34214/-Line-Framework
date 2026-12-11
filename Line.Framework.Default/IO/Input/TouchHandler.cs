using System.Numerics;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>触摸点。</summary>
public class TouchPoint : ICursor
{
    /// <summary>触摸点绝对位置。</summary>
    public Vector2 Position { get; set; } = new();
}

/// <summary>触摸状态与处理器（默认后端实现）。</summary>
public class TouchState : InputHandler, ITouchDevice
{
    /// <summary>所有触摸点。</summary>
    public Dictionary<ulong, ICursor> Touches { get; set; } = new();

    /// <summary>获取触摸点。</summary>
    public ICursor GetTouch(ulong Id) => Touches.TryGetValue(Id, out var result) ? result : null;
}

/// <summary>触摸处理器：维护多点触摸表，发出手指与指针事件。</summary>
public class TouchHandler : TouchState
{
    /// <summary>是否接收该事件。UI 派生类在这里做焦点/命中过滤。</summary>
    protected virtual bool AcceptEvent(IWindowEvent evt) => true;

    /// <summary>绝对位置映射。UI 派生类反解成控件局部坐标。</summary>
    protected virtual Vector2 MapPosition(Vector2 position) => position;

    private static readonly Type[] HandledEvents = [typeof(TouchEvent)];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    public event Action<(ulong Id, ICursor Finger)> FingerDown;
    public event Action<(ulong Id, ICursor Finger)> FingerUp;
    public event Action<(ulong Id, ICursor Finger)> FingerMove;

    public event Action<ICursor> CursorDown;
    public event Action<ICursor> CursorMove;
    public event Action<ICursor> CursorUp;

    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not TouchEvent e)
            return false;

        if (!AcceptEvent(e))
            return false;

        float scale = Host?.Scale ?? 1f;
        Vector2 position = MapPosition(e.Position) * scale;
        ulong id = (ulong)e.FingerId;

        switch (e.Phase)
        {
            case TouchPhase.Began:
            {
                var finger = new TouchPoint { Position = position };
                Touches.TryAdd(id, finger);
                FingerDown?.Invoke((id, finger));
                CursorDown?.Invoke(finger);
                break;
            }

            case TouchPhase.Moved:
            {
                if (Touches.TryGetValue(id, out var touch) && touch is TouchPoint t)
                {
                    t.Position = position;
                    FingerMove?.Invoke((id, t));
                    CursorMove?.Invoke(t);
                }
                break;
            }

            case TouchPhase.Ended:
            case TouchPhase.Canceled:
            {
                if (Touches.TryGetValue(id, out var touch) && touch is TouchPoint t)
                {
                    Touches.Remove(id);
                    t.Position = position;
                    FingerUp?.Invoke((id, t));
                    CursorUp?.Invoke(t);
                }
                break;
            }
        }

        return true;
    }
}
