using System.Numerics;
using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// UI 层使用的输入门面（旧 API）。
/// <para>
/// 具体实现位于默认后端的 <c>LegacyInputManager</c>：它包装模块化的
/// <see cref="InputManager"/>，把旧调用转发到对应处理器；没有挂载
/// 所需处理器时直接抛 <see cref="NotSupportedException"/>，
/// 避免“静默失效”。
/// </para>
/// <para>
/// UI 容器只依赖本接口，因此 Core 不需要知道鼠标/键盘处理器的具体类型。
/// </para>
/// </summary>
public interface IInputRoot
{
    IMouse Mouse { get; }
    IKey Keyboard { get; }
    ITouchDevice Touch { get; }

    Vector2 CursorPosition { get; }
    bool IsPointerTouch { get; }

    /// <summary>
    /// 宿主的 UI 缩放：原始事件坐标 × 本值 = UI 坐标。
    /// <para>子 UI 把上级原始事件换算到自己坐标系时需要它。</para>
    /// </summary>
    float Scale { get; }
    bool IsTouchActive { get; }

    bool IsKeyDown(KeyCode key);
    bool IsMouseButtonDown(MouseButton button);

    string GetClipBoardText();
    bool SetClipBoardText(string text);

    /// <summary>
    /// 宿主收到的原始输入事件流（未经任何处理器过滤）。
    /// <para>
    /// 子 UI 用它把上级输入接进自己的<b>模块化 InputManager</b>：
    /// 订阅后换算/过滤，再交给本级处理器重新分发。
    /// </para>
    /// </summary>
    event Action<IWindowEvent> RawEvent;

    event Action<KeyCode> KeyDown;
    event Action<KeyCode> KeyUp;
    event Action<string> TextInput;
    event Action<IMouse, MouseButton> MouseDown;
    event Action<IMouse, MouseButton> MouseUp;
    event Action<IMouse> MouseWheel;
    event Action<IMouse> MouseMove;
    event Action<(ulong Id, ICursor Finger)> FingerDown;
    event Action<(ulong Id, ICursor Finger)> FingerUp;
    event Action<(ulong Id, ICursor Finger)> FingerMove;
    event Action<ICursor> CursorDown;
    event Action<ICursor> CursorMove;
    event Action<ICursor> CursorUp;
}
