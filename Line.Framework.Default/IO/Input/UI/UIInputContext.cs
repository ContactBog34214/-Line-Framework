using System.Numerics;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using Line.Framework.UI;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// UI 处理器的公用上下文：所属节点、焦点判断、坐标反解。
/// <para>
/// 处理器组合它，而不是让设备处理器去继承 UI 专用类型 ——
/// C# 单继承下 <c>UIMouseHandler</c> 必须派生自 <c>MouseHandler</c> 才能复用
/// 状态机，UI 相关能力放在这里按需调用。
/// </para>
/// </summary>
public sealed class UIInputContext
{
    public UIInputContext(UIInputManager manager)
    {
        Manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public UIInputManager Manager { get; }

    public UIWidget Owner => Manager.Owner;

    /// <summary>所属控件或其后代是否在焦点链上。</summary>
    public bool IsOwnerFocused
    {
        get
        {
            // 焦点只存在根容器的 Focus 列表里；非根容器自己的 Focus
            // 永远是空的，必须走 ParentContainer.FocusRoot。
            var focusRoot = Owner.ParentContainer?.FocusRoot ?? Owner as UIContainer;
            if (focusRoot == null)
                return false;

            foreach (var focused in focusRoot.Focus)
            {
                for (UIWidget w = focused; w != null; w = w.ParentContainer)
                {
                    if (ReferenceEquals(w, Owner))
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>UI 空间坐标 → 本控件局部坐标。</summary>
    public Vector2 ToLocal(Vector2 screenPoint)
    {
        var view = Owner.ParentContainer?.FindView(Owner);
        if (view == null || !Matrix3x2.Invert(view.Matrix, out var inverse))
            return screenPoint;

        return Vector2.Transform(screenPoint, inverse);
    }

    /// <summary>本控件局部坐标 → UI 空间的全局坐标（<see cref="ToLocal"/> 的逆变换）。</summary>
    public Vector2 ToScreen(Vector2 localPoint)
    {
        var view = Owner.ParentContainer?.FindView(Owner);
        if (view == null)
            return localPoint;

        return Vector2.Transform(localPoint, view.Matrix);
    }

    /// <summary>方向/增量映射：只跟随旋转与缩放，不叠加平移。</summary>
    public Vector2 ToLocalDirection(Vector2 direction)
    {
        var view = Owner.ParentContainer?.FindView(Owner);
        if (view == null || !Matrix3x2.Invert(view.Matrix, out var inverse))
            return direction;

        return Vector2.TransformNormal(direction, inverse);
    }

    /// <summary>该 UI 空间点是否落在本控件几何范围内。</summary>
    public bool IsPointerInside(Vector2 screenPoint)
    {
        var view = Owner.ParentContainer?.FindView(Owner);
        return view != null && view.HitTestScreen(screenPoint);
    }

    /// <summary>从指针事件里取 UI 空间坐标。</summary>
    public static Vector2 EventPoint(IWindowEvent evt) =>
        evt switch
        {
            MouseMotionEvent m => m.Position,
            MouseButtonEvent b => b.Position,
            MouseWheelEvent w => w.MousePosition,
            TouchEvent t => t.Position,
            PenEvent p => p.Position,
            _ => default,
        };
}
