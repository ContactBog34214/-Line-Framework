using System.Numerics;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.UI;

/// <summary>
/// 原始窗口事件 → UI 空间事件：只换算坐标，其他字段原样保留。
/// <para>
/// 根级 UIInputManager 用它把「窗口逻辑坐标」统一成「UI 坐标」，
/// 之后整棵树里的 UI 处理器再按各自 view 的逆矩阵换算到局部坐标。
/// </para>
/// </summary>
public static class UIEventTransform
{
    /// <param name="pointerPosition">
    /// 可选：指针的权威 UI 坐标。相对鼠标模式下事件自带的绝对坐标没有意义，
    /// 必须用处理器累积出来的位置；为 <c>null</c> 时退回事件坐标 × scale。
    /// </param>
    public static IWindowEvent Scale(
        IWindowEvent evt,
        float scale,
        Func<Vector2?> pointerPosition = null
    )
    {
        if (evt == null)
            return evt;

        if (pointerPosition == null && MathF.Abs(scale - 1f) < 1e-6f)
            return evt;

        Vector2 Pointer(Vector2 fallback) => pointerPosition?.Invoke() ?? fallback * scale;

        return evt switch
        {
            MouseMotionEvent m => new MouseMotionEvent(
                m.Window,
                m.Time,
                Pointer(m.Position),
                m.Delta * scale,
                m.Buttons,
                m.IsTouch
            ),
            MouseButtonEvent b => new MouseButtonEvent(
                b.Window,
                b.Time,
                b.Button,
                b.IsDown,
                Pointer(b.Position),
                b.ClickCount,
                b.IsTouch
            ),
            // 滚轮增量是“格数”，不随 UI 缩放；只有光标位置要换算。
            MouseWheelEvent w => new MouseWheelEvent(
                w.Window,
                w.Time,
                w.Delta,
                w.IsFlipped,
                Pointer(w.MousePosition)
            ),
            TouchEvent t => new TouchEvent(
                t.Window,
                t.Time,
                t.FingerId,
                t.Phase,
                t.Position * scale,
                t.Delta * scale,
                t.Pressure,
                t.IsPrimary
            ),
            PenEvent p => new PenEvent(
                p.Window,
                p.Time,
                p.PenId,
                p.Phase,
                p.Position * scale,
                p.Delta * scale,
                p.Pressure,
                p.Tilt,
                p.IsEraser
            ),
            _ => evt,
        };
    }

    /// <summary>只换算一个点（供处理器做局部换算前使用）。</summary>
    public static Vector2 ScalePoint(Vector2 point, float scale) => point * scale;
}
