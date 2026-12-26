using System.Numerics;
using Line.Framework.IO;
using Line.Framework.UI;

namespace Line.Framework.Default.IO.Input;

/// <summary>UI 键盘处理器：只有所属控件在焦点链上才接收键/文本。</summary>
public class UIKeyboardHandler : KeyboardHandler
{
    private readonly UIInputContext ui;

    public UIKeyboardHandler(UIInputManager manager) => ui = new UIInputContext(manager);

    public UIInputContext UI => ui;

    protected override bool AcceptEvent(IWindowEvent evt) => ui.IsOwnerFocused;
}

/// <summary>
/// UI 鼠标处理器：坐标反解到控件局部空间；未聚焦且指针不在控件内时
/// 不接收（已经按住的不算，拖拽可以继续到外面）。
/// </summary>
public class UIMouseHandler : MouseHandler
{
    private readonly UIInputContext ui;

    public UIMouseHandler(UIInputManager manager) => ui = new UIInputContext(manager);

    public UIInputContext UI => ui;

    /// <summary>
    /// 本级管理器没有宿主（<c>new InputManager()</c>），窗口级光标操作
    /// （相对鼠标模式、移动光标）走根链上的宿主。
    /// </summary>
    protected override IHost CursorHost => ui.Manager.Host;

    /// <summary>只有所属控件（或其后代）在焦点链上时才允许锁定光标；
    /// 未聚焦时写 <c>true</c> 是无操作（<c>false</c> 始终可以写，用来解锁）。</summary>
    public override bool LockCursor
    {
        get => base.LockCursor;
        set
        {
            if (value && !ui.IsOwnerFocused)
                return;
            base.LockCursor = value;
        }
    }

    /// <summary>
    /// 写 <see cref="MouseHandler.Position"/>：
    /// <list type="bullet">
    /// <item>只有所属控件（或其后代）在焦点链上才生效，未聚焦时写入是无操作；</item>
    /// <item>传入值是<b>本控件的局部坐标</b>，先换算成 UI 空间的全局绝对坐标再交给基类
    ///       （由基类请求宿主把系统光标移过去）。</item>
    /// </list>
    /// </summary>
    public override Vector2 Position
    {
        get => base.Position;
        set
        {
            if (!ui.IsOwnerFocused)
                return;

            base.Position = ui.ToScreen(value);
        }
    }

    protected override bool AcceptEvent(IWindowEvent evt)
    {
        if (ui.IsOwnerFocused || AnyButtonDown)
            return true;

        return ui.IsPointerInside(UIInputContext.EventPoint(evt));
    }

    protected override Vector2 MapPosition(Vector2 position) => ui.ToLocal(position);

    protected override Vector2 MapDelta(Vector2 delta) => ui.ToLocalDirection(delta);
}

/// <summary>
/// UI 触摸处理器：坐标反解到控件局部空间；未聚焦、没有本控件认识的
/// 触摸点、且触点不在控件内时不接收。
/// </summary>
public class UITouchHandler : TouchHandler
{
    private readonly UIInputContext ui;

    public UITouchHandler(UIInputManager manager) => ui = new UIInputContext(manager);

    public UIInputContext UI => ui;

    protected override bool AcceptEvent(IWindowEvent evt)
    {
        if (ui.IsOwnerFocused || Touches.Count > 0)
            return true;

        return ui.IsPointerInside(UIInputContext.EventPoint(evt));
    }

    protected override Vector2 MapPosition(Vector2 position) => ui.ToLocal(position);
}
