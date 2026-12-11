using System.Numerics;
using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 触摸处理器：维护多点触摸表，发出手指事件并把触摸点汇入指针事件流。
/// </summary>
public sealed class TouchHandler : TouchState
{
    private static readonly Type[] HandledEvents = [typeof(TouchEvent)];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    public event Action<(ulong Id, TouchPoint Finger)> FingerDown;
    public event Action<(ulong Id, TouchPoint Finger)> FingerUp;
    public event Action<(ulong Id, TouchPoint Finger)> FingerMove;

    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not TouchEvent e)
            return false;

        if (Host is not { } host)
            return true;

        // 事件里的坐标是逻辑坐标（0~Size），这里换算到 UI 空间。
        Vector2 position = e.Position * host.Scale;

        // 后端的手指 ID 是 long，触摸表用 ulong 做键。
        ulong id = (ulong)e.FingerId;

        switch (e.Phase)
        {
            case TouchPhase.Began:
            {
                var finger = new TouchPoint { Position = position };
                Touches.TryAdd(id, finger);
                FingerDown?.Invoke((id, finger));
                Manager.RaiseCursorDown(finger);
                break;
            }

            case TouchPhase.Moved:
            {
                if (Touches.TryGetValue(id, out var touch) && touch is TouchPoint t)
                {
                    t.Position = position;
                    FingerMove?.Invoke((id, t));
                    Manager.RaiseCursorMove(t);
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
                    Manager.RaiseCursorUp(t);
                }
                break;
            }
        }

        return true;
    }
}
