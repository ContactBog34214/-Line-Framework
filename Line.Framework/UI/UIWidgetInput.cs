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
    private UIInputManager uiManager;

    internal UIWidgetInput(UIWidget owner) => _owner = owner;

    /// <summary>是否已经创建过本级 UI 输入管理器（挂过处理器）。</summary>
    public bool HasUIManager
    {
        get
        {
            lock (FrameworkSync.Gate)
                return uiManager != null;
        }
    }

    /// <summary>
    /// 本级 UI 输入管理器（懒创建）。
    /// <para>
    /// 创建时会自动接上父容器的管理器；根容器没有父级，需要宿主调用
    /// <see cref="UIInputManager.ConnectTo"/> 接入根输入管理器。
    /// </para>
    /// </summary>
    public UIInputManager UIManager => GetOrCreateUIManager();

    /// <summary>取本级 UI 输入管理器；不存在时创建并接到父级。</summary>
    public UIInputManager GetOrCreateUIManager()
    {
        lock (FrameworkSync.Gate)
        {
            if (uiManager != null)
                return uiManager;

            var manager = new UIInputManager(_owner);
            manager.SetParent(_owner.ParentContainer?.Input.GetOrCreateUIManager());
            uiManager = manager;
            return manager;
        }
    }

    /// <summary>从 UI 树摘下时断开父级，避免父管理器继续持有已移除的节点。</summary>
    internal void DetachUIManager()
    {
        lock (FrameworkSync.Gate)
            uiManager?.SetParent(null);
    }

    /// <summary>控件换容器时把管理器挂到新的父级。</summary>
    internal void ReparentUIManager()
    {
        lock (FrameworkSync.Gate)
        {
            if (uiManager == null)
                return;

            uiManager.SetParent(_owner.ParentContainer?.Input.GetOrCreateUIManager());
        }
    }

    /// <summary>
    /// 宿主输入门面（由根容器或宿主注入）。
    /// <para>
    /// 不自动从窗口反查：子控件不该知道窗口在哪，权限与来源由注入方决定。
    /// </para>
    /// </summary>
    private IInputRoot _root;

    public IInputRoot Root
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _root;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _root = value;
        }
    }

    /// <summary>
    /// 屏幕坐标 → 逻辑坐标的折算倍数，由根容器下发。
    /// <para>
    /// <b>当前不参与坐标换算</b>：容器的 <c>Rect</c> 已经把缩放折进去了
    /// （见 <c>UIView.ResetRect</c>），也就是说控件矩形本身就处在屏幕空间，
    /// 于是命中测试与输入都直接吃屏幕坐标即可。
    /// </para>
    /// <para>
    /// 保留这个属性是为了将来做「逻辑坐标与屏幕坐标分离」时用；
    /// 现在它只作为<b>诊断/信息</b>存在，不要拿它去除坐标。
    /// </para>
    /// </summary>
    private float _coordinateScale = 1f;

    public float CoordinateScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _coordinateScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _coordinateScale = value;
        }
    }

    private UIView View => _owner.ParentContainer?.FindView(_owner);

    /// <summary>
    /// 光标坐标（屏幕空间）。
    /// <para>
    /// 与 <see cref="UIView.Rect"/> 同一空间 —— 后者已经把容器缩放折进
    /// offset，所以这里的原始值可以直接参与命中测试与局部坐标换算。
    /// </para>
    /// </summary>
    public Vector2 CursorPosition
    {
        get
        {
            lock (FrameworkSync.Gate)
                return Root?.CursorPosition ?? default;
        }
    }

    /// <summary>
    /// 光标在本控件局部空间的坐标（左上原点）。
    /// <para>直接反解 view 的完整变换（含全部祖先的平移 / 旋转），不需要逐级委托。</para>
    /// </summary>
    public Vector2 CursorLocal
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                var view = View;
            if (view == null)
                return default;

                if (!Matrix3x2.Invert(view.Matrix, out var inverse))
                    return default;

                return Vector2.Transform(CursorPosition, inverse);
            }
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
            lock (FrameworkSync.Gate)
            {
                var view = View;
                return view != null && view.HitTestScreen(CursorPosition);
            }
        }
    }

    /// <summary>滚轮增量（正值向下 / 向右）。</summary>
    public Vector2 WheelDelta
    {
        get
        {
            lock (FrameworkSync.Gate)
                return Root?.Mouse?.WheelDelta ?? default;
        }
    }

    /// <summary>按键是否按下。</summary>
    public bool IsKeyDown(KeyCode key)
    {
        lock (FrameworkSync.Gate)
            return Root?.IsKeyDown(key) ?? false;
    }

    /// <summary>鼠标键是否按下。</summary>
    public bool IsMouseButtonDown(MouseButton button)
    {
        lock (FrameworkSync.Gate)
            return Root?.IsMouseButtonDown(button) ?? false;
    }
}
