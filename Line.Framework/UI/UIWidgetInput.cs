using System.Numerics;
using Line.Framework.IO;

namespace Line.Framework.UI;

/// <summary>
/// 单控件的子输入管理器：<b>读的是全局输入，给的是局部坐标</b>。
/// <para>
/// 只是一层薄包装，不做事件系统。多级委托链会让“这次点击落在谁头上”要穿好几层才查得出来，
/// 而 UI 真正需要的只有两件事：<b>我能不能读到键鼠状态</b>、<b>光标在我这里是哪一点</b>。
/// </para>
/// <para>
/// <b>坐标换算一律反解 view 的完整矩阵</b>，和命中测试共用同一份几何。
/// </para>
/// </summary>
public sealed class UIWidgetInput
{
    private readonly UIWidget _owner;

    internal UIWidgetInput(UIWidget owner) => _owner = owner;

    /// <summary>
    /// 宿主全局输入管理器（由根容器或宿主注入）。
    /// <para>
    /// 不自动从窗口反查：子控件不该知道窗口在哪，权限与来源由注入方决定。
    /// </para>
    /// </summary>
    public InputManager Root { get; set; }

    private UIView View => _owner.ParentContainer?.FindView(_owner);

    /// <summary>光标在 UI 空间的绝对坐标（未换算）。</summary>
    public Vector2 CursorPosition => Root?.CursorPosition ?? default;

    /// <summary>
    /// 光标在本控件局部空间的坐标（左上原点）。
    /// <para>直接反解 view 的完整变换（含全部祖先的平移 / 旋转），不需要逐级委托。</para>
    /// </summary>
    public Vector2 CursorLocal
    {
        get
        {
            var view = View;
            if (view == null)
                return default;

            if (!Matrix3x2.Invert(view.Matrix, out var inverse))
                return default;

            return Vector2.Transform(CursorPosition, inverse);
        }
    }

    /// <summary>
    /// 光标是否落在本控件身上（与命中测试共用同一个 <see cref="UIWidget.HitTest"/>）。
    /// <para>
    /// 不受 <see cref="TouchMode"/> 影响：这里回答的是“几何上在不在里面”，
    /// 而不是“能不能吃掉点击”。一个 <c>None</c> 的装饰层依然会报告 true，
    /// 这对“悬停变色”之类是需要的。
    /// </para>
    /// </summary>
    public bool CursorInside
    {
        get
        {
            var view = View;
            return view != null && view.HitTestScreen(CursorPosition);
        }
    }

    /// <summary>滚轮增量（正值向下 / 向右）。</summary>
    public Vector2 WheelDelta => Root?.Mouse?.WheelDelta ?? default;

    /// <summary>按键是否按下。</summary>
    public bool IsKeyDown(KeyCode key) => Root?.IsKeyDown(key) ?? false;

    /// <summary>鼠标键是否按下。</summary>
    public bool IsMouseButtonDown(MouseButton button) => Root?.IsMouseButtonDown(button) ?? false;
}
