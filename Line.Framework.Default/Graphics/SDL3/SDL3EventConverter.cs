using System.Numerics;
using System.Runtime.InteropServices;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using SDL3;
using TedToolkit.Annotations.Maintenance;

namespace Line.Framework.Default.Graphics.SDL3;

/// <summary>
/// SDL3 原生事件 → 抽象层事件。
/// <para>
/// <b>必须在入队时调用</b>：文本等字段指向 SDL 内部缓冲区，下一次
/// <c>SDL_PumpEvents</c> 就覆写。
/// </para>
/// <para>
/// 成员名全部按 <c>SDL3-CS.xml</c>（NuGet 包内文档）核对过。
/// </para>
/// </summary>
internal static class SDL3EventConverter
{
    /// <summary>
    /// 转换。无法映射的类型返回 <see cref="UnknownEvent"/>（不丢弃）。
    /// </summary>
    public static IWindowEvent Convert(IWindow window, SDL.Event evt)
    {
        // SDL3 的时间戳在公共头上：Event.Common.Timestamp（毫秒，uint64）。
        // 不要写 evt.Timestamp —— Event 本身没有这个字段。
        var time = TimeSpan.FromMilliseconds(evt.Common.Timestamp);
        var type = (SDL.EventType)evt.Type;

        // <b>设计约定</b>：能完整转换的事件不带原生副本 —— 抽象层已经无损
        // 表达了它的全部信息。只有<b>转换不了</b>的类型才落到
        // <see cref="UnknownEvent"/> 并携带原始 <c>SDL.Event</c>。
        //
        // 所以这里不传 native：如果某个字段抽象层没收录，那是「该补抽象层」，
        // 而不是「留个后门让调用方去读 SDL 结构」。
        return type switch
        {
            SDL.EventType.KeyDown => new KeyboardEvent(
                window,
                time,
                (KeyCode)(uint)evt.Key.Key,
                isDown: true,
                isRepeat: evt.Key.Repeat,
                ConvertModifiers(evt.Key.Mod)
            ),

            SDL.EventType.KeyUp => new KeyboardEvent(
                window,
                time,
                (KeyCode)(uint)evt.Key.Key,
                isDown: false,
                isRepeat: false,
                ConvertModifiers(evt.Key.Mod)
            ),

            SDL.EventType.MouseMotion => new MouseMotionEvent(
                window,
                time,
                new Vector2(evt.Motion.X, evt.Motion.Y),
                new Vector2(evt.Motion.XRel, evt.Motion.YRel),
                ConvertButtonMask(evt.Motion.State)
            ),

            SDL.EventType.MouseButtonDown => new MouseButtonEvent(
                window,
                time,
                ToMouseButton(evt.Button.Button),
                isDown: true,
                new Vector2(evt.Button.X, evt.Button.Y),
                (byte)Math.Max(1, (int)evt.Button.Clicks)
            ),

            SDL.EventType.MouseButtonUp => new MouseButtonEvent(
                window,
                time,
                ToMouseButton(evt.Button.Button),
                isDown: false,
                new Vector2(evt.Button.X, evt.Button.Y),
                (byte)Math.Max(1, (int)evt.Button.Clicks)
            ),

            SDL.EventType.MouseWheel => new MouseWheelEvent(
                window,
                time,
                new Vector2(evt.Wheel.X, evt.Wheel.Y),
                evt.Wheel.Direction == SDL.MouseWheelDirection.Flipped,
                new Vector2(evt.Wheel.MouseX, evt.Wheel.MouseY)
            ),

            SDL.EventType.TextInput => new TextInputEvent(
                window,
                time,
                evt.Text.Text != nint.Zero ? Marshal.PtrToStringUTF8(evt.Text.Text) : string.Empty
            ),

            SDL.EventType.TextEditing => new TextEditingEvent(
                window,
                time,
                evt.Edit.Text != nint.Zero ? Marshal.PtrToStringUTF8(evt.Edit.Text) : string.Empty,
                evt.Edit.Start,
                evt.Edit.Length
            ),

            // SDL 的触摸坐标是 <b>0..1 归一化</b>的，而抽象层的
            // <see cref="TouchEvent"/> 约定是窗口逻辑坐标 —— 必须在这里
            // 乘窗口尺寸，否则触摸点全部挤在左上角。
            SDL.EventType.FingerDown => new TouchEvent(
                window,
                time,
                (long)evt.TFinger.FingerID,
                TouchPhase.Began,
                ToWindowPosition(window, evt.TFinger.X, evt.TFinger.Y),
                ToWindowPosition(window, evt.TFinger.DX, evt.TFinger.DY),
                evt.TFinger.Pressure,
                isPrimary: true
            ),

            SDL.EventType.FingerMotion => new TouchEvent(
                window,
                time,
                (long)evt.TFinger.FingerID,
                TouchPhase.Moved,
                ToWindowPosition(window, evt.TFinger.X, evt.TFinger.Y),
                ToWindowPosition(window, evt.TFinger.DX, evt.TFinger.DY),
                evt.TFinger.Pressure,
                isPrimary: true
            ),

            SDL.EventType.FingerUp => new TouchEvent(
                window,
                time,
                (long)evt.TFinger.FingerID,
                TouchPhase.Ended,
                ToWindowPosition(window, evt.TFinger.X, evt.TFinger.Y),
                ToWindowPosition(window, evt.TFinger.DX, evt.TFinger.DY),
                evt.TFinger.Pressure,
                isPrimary: true
            ),

            // <b>必须映射</b>：触摸被取消（窗口失焦、系统手势接管等）时
            // SDL 只发这一个事件，之后不会再有 FingerUp。漏掉它的话，
            // 上层永远等不到「这根手指结束了」—— 触摸点会一直留在界面上。
            SDL.EventType.FingerCanceled => new TouchEvent(
                window,
                time,
                (long)evt.TFinger.FingerID,
                TouchPhase.Canceled,
                ToWindowPosition(window, evt.TFinger.X, evt.TFinger.Y),
                ToWindowPosition(window, evt.TFinger.DX, evt.TFinger.DY),
                evt.TFinger.Pressure,
                isPrimary: true
            ),

            // ---- 笔 ----
            //
            // 同样<b>不做任何转换</b>：笔就是笔，不会被伪造成鼠标或触摸
            //（那由 SDL 的 PenMouseEvents / PenTouchEvents 控制，
            // SDL3Window 已经在初始化时把它们关掉了）。
            //
            // 压力与倾角来自独立的 PenAxis 事件流；<c>PenEvent</c> 需要单值，
            // 这里给中性值 —— 真要精确值时应给抽象层补状态合并，
            // 而不是让调用方读原始结构。
            SDL.EventType.PenDown => ToPenEvent(window, time, evt, PenPhase.Down),

            SDL.EventType.PenUp => ToPenEvent(window, time, evt, PenPhase.Up),

            // 悬停与描绘都走 PenMotion，靠 PenState 里的 Down 位区分 ——
            // 这是 SDL 的约定（文档明确说要看 PenInputFlags.Down）。
            SDL.EventType.PenMotion => ToPenEvent(
                window,
                time,
                evt,
                (evt.PMotion.PenState & SDL.PenInputFlags.Down) != 0
                    ? PenPhase.Move
                    : PenPhase.Hover
            ),

            // ---- 手柄 ----
            SDL.EventType.GamepadButtonDown => HandleGamepadButton(window, time, evt, true),

            SDL.EventType.GamepadButtonUp => HandleGamepadButton(window, time, evt, false),

            SDL.EventType.GamepadAxisMotion => HandleGamepadAxis(window, time, evt),

            SDL.EventType.GamepadAdded => HandleGamepadAdded(window, time, evt),

            SDL.EventType.GamepadRemoved => HandleGamepadRemoved(window, time, evt),

            // ---- Joystick（原始设备） ----
            SDL.EventType.JoystickButtonDown => JoystickEvent.ButtonChanged(
                window,
                time,
                (int)evt.JButton.Which,
                evt.JButton.Button,
                true
            ),

            SDL.EventType.JoystickButtonUp => JoystickEvent.ButtonChanged(
                window,
                time,
                (int)evt.JButton.Which,
                evt.JButton.Button,
                false
            ),

            SDL.EventType.JoystickAxisMotion => JoystickEvent.AxisChanged(
                window,
                time,
                (int)evt.JAxis.Which,
                evt.JAxis.Axis,
                Math.Clamp(evt.JAxis.Value / 32768f, -1f, 1f)
            ),

            SDL.EventType.JoystickHatMotion => JoystickEvent.HatChanged(
                window,
                time,
                (int)evt.JHat.Which,
                evt.JHat.Hat,
                ToHatDirection(evt.JHat.Value)
            ),

            SDL.EventType.JoystickAdded => HandleJoystickAdded(window, time, evt),

            SDL.EventType.JoystickRemoved => HandleJoystickRemoved(window, time, evt),

            SDL.EventType.WindowCloseRequested => new WindowCloseEvent(window, time),

            // 转换不了的类型：携带原始事件，交给消费方自己判断。
            _ => new UnknownEvent(window, time, evt),
        };
    }

    /// <summary>
    /// 构造笔事件。
    /// <para>
    /// <b>倾斜与压力暂时给中性值</b>：SDL3 把它们放在 <c>PenAxis</c> 事件里，
    /// 而那是一个独立的「轴变化」事件流，需要维护每支笔的状态才能合并进
    /// 单个 <see cref="PenEvent"/>。当前没有画笔功能在用这些字段，
    /// 先保证「笔事件能正确送达」这条主链是通的。
    /// </para>
    /// <para>
    /// 坐标沿用 SDL 的归一化值（0~1），与 <see cref="TouchEvent"/> 保持一致 ——
    /// 换算成逻辑坐标是上层的事（它才知道窗口尺寸与缩放）。
    /// </para>
    /// </summary>
    [TemporaryImplementation(
        "笔倾斜与压力暂给中性值：SDL3 把倾斜/压力放在独立的 PenAxis 事件流里，"
            + "需要维护每支笔的状态才能合并进单个 PenEvent。",
        RemoveWhen = "需要画笔倾斜/压力并解析 SDL3 PenAxis 事件时。"
    )]
    private static PenEvent ToPenEvent(
        IWindow window,
        TimeSpan time,
        SDL.Event evt,
        PenPhase phase
    )
    {
        // PenDown / PenUp / PenMotion 共用同一段结构布局（前三字段一致），
        // 但 SDL3-CS 把 PMotion 单独暴露成字段，其它两种也从它读。
        return new PenEvent(
            window,
            time,
            // SDL 的 Which 是笔实例 ID（含 PenID 与 touch/pen 标志位）。
            // 这里保留原值，上层只当不透明标识用。
            evt.PMotion.Which,
            phase,
            new Vector2(evt.PMotion.X, evt.PMotion.Y),
            // SDL3 的笔事件结构里没有独立的 DX/DY（那是触摸才有的）。
            delta: Vector2.Zero,
            pressure: 1f,
            tilt: Vector2.Zero,
            isEraser: (evt.PMotion.PenState & SDL.PenInputFlags.EraserTip) != 0
        );
    }

    /// <summary>
    /// SDL 修饰键 → 抽象层修饰键。
    /// <para>
    /// 注意 SDL3-CS 的命名是 <c>LGUI</c> / <c>RGUI</c>（全大写），不是 <c>LGui</c>。
    /// </para>
    /// </summary>
    private static KeyModifiers ConvertModifiers(SDL.Keymod mod)
    {
        var result = KeyModifiers.None;
        var m = (uint)mod;

        if ((m & (uint)SDL.Keymod.LShift) != 0)
            result |= KeyModifiers.LShift;
        if ((m & (uint)SDL.Keymod.RShift) != 0)
            result |= KeyModifiers.RShift;
        if ((m & (uint)SDL.Keymod.LCtrl) != 0)
            result |= KeyModifiers.LCtrl;
        if ((m & (uint)SDL.Keymod.RCtrl) != 0)
            result |= KeyModifiers.RCtrl;
        if ((m & (uint)SDL.Keymod.LAlt) != 0)
            result |= KeyModifiers.LAlt;
        if ((m & (uint)SDL.Keymod.RAlt) != 0)
            result |= KeyModifiers.RAlt;
        if ((m & (uint)SDL.Keymod.LGUI) != 0)
            result |= KeyModifiers.LGui;
        if ((m & (uint)SDL.Keymod.RGUI) != 0)
            result |= KeyModifiers.RGui;
        if ((m & (uint)SDL.Keymod.Num) != 0)
            result |= KeyModifiers.NumLock;
        if ((m & (uint)SDL.Keymod.Caps) != 0)
            result |= KeyModifiers.CapsLock;
        if ((m & (uint)SDL.Keymod.Mode) != 0)
            result |= KeyModifiers.Mode;

        return result;
    }

    /// <summary>
    /// SDL 鼠标 state 掩码 → 抽象层集合。
    /// <para>
    /// SDL3-CS 把 <c>SDL_BUTTON_MASK(X)</c> 暴露成<b>方法</b>
    /// <c>SDL.ButtonMask(int)</c>，参数是 1 起的按键号 —— 不是枚举成员。
    /// </para>
    /// </summary>
    private static MouseButtons ConvertButtonMask(SDL.MouseButtonFlags state)
    {
        var s = (uint)state;
        var result = MouseButtons.None;

        if ((s & (uint)SDL.ButtonMask(1)) != 0)
            result |= MouseButtons.Left;
        if ((s & (uint)SDL.ButtonMask(2)) != 0)
            result |= MouseButtons.Middle;
        if ((s & (uint)SDL.ButtonMask(3)) != 0)
            result |= MouseButtons.Right;
        if ((s & (uint)SDL.ButtonMask(4)) != 0)
            result |= MouseButtons.X1;
        if ((s & (uint)SDL.ButtonMask(5)) != 0)
            result |= MouseButtons.X2;

        return result;
    }

    /// <summary>
    /// 归一化触摸坐标（0..1）→ 窗口逻辑坐标。
    /// <para>窗口尺寸未知（事件早于布局）时退化为 0，不抛异常打断事件流。</para>
    /// </summary>
    private static Vector2 ToWindowPosition(IWindow window, float x, float y)
    {
        var size = window?.Size ?? Vector2.Zero;
        return new Vector2(x * size.X, y * size.Y);
    }

    // 连接/断开时同时维护 SDL 设备句柄：没有打开过的设备不会产生按钮/轴事件。
    private static IWindowEvent HandleGamepadAdded(IWindow window, TimeSpan time, SDL.Event evt)
    {
        uint which = evt.GDevice.Which;
        // 打开失败（权限/占用/驱动问题）时不报告 Connected，避免消费方误以为设备可用；
        // 转成 UnknownEvent 保留原始事件不丢弃。
        if (!SDL3DeviceTracker.OpenGamepad(which))
            return new UnknownEvent(window, time, evt);
        return GamepadEvent.Connected(window, time, (int)which, SafeGamepadName(which));
    }

    private static IWindowEvent HandleGamepadRemoved(IWindow window, TimeSpan time, SDL.Event evt)
    {
        uint which = evt.GDevice.Which;
        string name = SafeGamepadName(which);
        // 只有曾成功打开（报告过 Connected）的设备才报告 Disconnected，避免出现从未连接过的断开事件
        if (!SDL3DeviceTracker.CloseGamepad(which))
            return new UnknownEvent(window, time, evt);
        return GamepadEvent.Disconnected(window, time, (int)which, name);
    }

    private static IWindowEvent HandleJoystickAdded(IWindow window, TimeSpan time, SDL.Event evt)
    {
        uint which = evt.JDevice.Which;
        if (!SDL3DeviceTracker.OpenJoystick(which))
            return new UnknownEvent(window, time, evt);
        return JoystickEvent.Connected(window, time, (int)which, SafeJoystickName(which));
    }

    private static IWindowEvent HandleJoystickRemoved(IWindow window, TimeSpan time, SDL.Event evt)
    {
        uint which = evt.JDevice.Which;
        string name = SafeJoystickName(which);
        if (!SDL3DeviceTracker.CloseJoystick(which))
            return new UnknownEvent(window, time, evt);
        return JoystickEvent.Disconnected(window, time, (int)which, name);
    }

    private static string SafeGamepadName(uint which)
    {
        try { return SDL.GetGamepadNameForID(which); }
        catch { return null; }
    }

    private static string SafeJoystickName(uint which)
    {
        try { return SDL.GetJoystickNameForID(which); }
        catch { return null; }
    }

    private static IWindowEvent HandleGamepadButton(IWindow window, TimeSpan time, SDL.Event evt, bool isDown)
    {
        // 未覆盖的新按钮值不能伪装成 Misc1：转 UnknownEvent 保留原始事件，不产生假按键
        if (!TryGamepadButton(evt.GButton.Button, out var button))
            return new UnknownEvent(window, time, evt);
        return GamepadEvent.ButtonChanged(window, time, (int)evt.GButton.Which, button, isDown);
    }

    private static IWindowEvent HandleGamepadAxis(IWindow window, TimeSpan time, SDL.Event evt)
    {
        if (!TryGamepadAxis(evt.GAxis.Axis, out var axis))
            return new UnknownEvent(window, time, evt);
        return GamepadEvent.AxisChanged(
            window,
            time,
            (int)evt.GAxis.Which,
            axis,
            Math.Clamp(evt.GAxis.Value / 32768f, -1f, 1f)
        );
    }

    private static bool TryGamepadButton(byte button, out GamepadButton result)
    {
        switch ((SDL.GamepadButton)button)
        {
            case SDL.GamepadButton.South: result = GamepadButton.South; return true;
            case SDL.GamepadButton.East: result = GamepadButton.East; return true;
            case SDL.GamepadButton.West: result = GamepadButton.West; return true;
            case SDL.GamepadButton.North: result = GamepadButton.North; return true;
            case SDL.GamepadButton.Back: result = GamepadButton.Back; return true;
            case SDL.GamepadButton.Guide: result = GamepadButton.Guide; return true;
            case SDL.GamepadButton.Start: result = GamepadButton.Start; return true;
            case SDL.GamepadButton.LeftStick: result = GamepadButton.LeftStick; return true;
            case SDL.GamepadButton.RightStick: result = GamepadButton.RightStick; return true;
            case SDL.GamepadButton.LeftShoulder: result = GamepadButton.LeftShoulder; return true;
            case SDL.GamepadButton.RightShoulder: result = GamepadButton.RightShoulder; return true;
            case SDL.GamepadButton.DPadUp: result = GamepadButton.DpadUp; return true;
            case SDL.GamepadButton.DPadDown: result = GamepadButton.DpadDown; return true;
            case SDL.GamepadButton.DPadLeft: result = GamepadButton.DpadLeft; return true;
            case SDL.GamepadButton.DPadRight: result = GamepadButton.DpadRight; return true;
            case SDL.GamepadButton.Misc1: result = GamepadButton.Misc1; return true;
            case SDL.GamepadButton.Misc2: result = GamepadButton.Misc2; return true;
            case SDL.GamepadButton.Misc3: result = GamepadButton.Misc3; return true;
            case SDL.GamepadButton.Misc4: result = GamepadButton.Misc4; return true;
            case SDL.GamepadButton.Misc5: result = GamepadButton.Misc5; return true;
            case SDL.GamepadButton.Misc6: result = GamepadButton.Misc6; return true;
            case SDL.GamepadButton.LeftPaddle1: result = GamepadButton.Paddle1; return true;
            case SDL.GamepadButton.RightPaddle1: result = GamepadButton.Paddle2; return true;
            case SDL.GamepadButton.LeftPaddle2: result = GamepadButton.Paddle3; return true;
            case SDL.GamepadButton.RightPaddle2: result = GamepadButton.Paddle4; return true;
            case SDL.GamepadButton.Touchpad: result = GamepadButton.Touchpad; return true;
            default: result = default; return false;
        }
    }

    private static bool TryGamepadAxis(byte axis, out GamepadAxis result)
    {
        switch ((SDL.GamepadAxis)axis)
        {
            case SDL.GamepadAxis.LeftX: result = GamepadAxis.LeftX; return true;
            case SDL.GamepadAxis.LeftY: result = GamepadAxis.LeftY; return true;
            case SDL.GamepadAxis.RightX: result = GamepadAxis.RightX; return true;
            case SDL.GamepadAxis.RightY: result = GamepadAxis.RightY; return true;
            case SDL.GamepadAxis.LeftTrigger: result = GamepadAxis.LeftTrigger; return true;
            case SDL.GamepadAxis.RightTrigger: result = GamepadAxis.RightTrigger; return true;
            default: result = default; return false;
        }
    }

    private static GamepadButton ToGamepadButton(byte button) =>
        (SDL.GamepadButton)button switch
        {
            SDL.GamepadButton.South => GamepadButton.South,
            SDL.GamepadButton.East => GamepadButton.East,
            SDL.GamepadButton.West => GamepadButton.West,
            SDL.GamepadButton.North => GamepadButton.North,
            SDL.GamepadButton.Back => GamepadButton.Back,
            SDL.GamepadButton.Guide => GamepadButton.Guide,
            SDL.GamepadButton.Start => GamepadButton.Start,
            SDL.GamepadButton.LeftStick => GamepadButton.LeftStick,
            SDL.GamepadButton.RightStick => GamepadButton.RightStick,
            SDL.GamepadButton.LeftShoulder => GamepadButton.LeftShoulder,
            SDL.GamepadButton.RightShoulder => GamepadButton.RightShoulder,
            SDL.GamepadButton.DPadUp => GamepadButton.DpadUp,
            SDL.GamepadButton.DPadDown => GamepadButton.DpadDown,
            SDL.GamepadButton.DPadLeft => GamepadButton.DpadLeft,
            SDL.GamepadButton.DPadRight => GamepadButton.DpadRight,
            SDL.GamepadButton.Misc1 => GamepadButton.Misc1,
            SDL.GamepadButton.Misc2 => GamepadButton.Misc2,
            SDL.GamepadButton.Misc3 => GamepadButton.Misc3,
            SDL.GamepadButton.Misc4 => GamepadButton.Misc4,
            SDL.GamepadButton.Misc5 => GamepadButton.Misc5,
            SDL.GamepadButton.Misc6 => GamepadButton.Misc6,
            SDL.GamepadButton.LeftPaddle1 => GamepadButton.Paddle1,
            SDL.GamepadButton.RightPaddle1 => GamepadButton.Paddle2,
            SDL.GamepadButton.LeftPaddle2 => GamepadButton.Paddle3,
            SDL.GamepadButton.RightPaddle2 => GamepadButton.Paddle4,
            SDL.GamepadButton.Touchpad => GamepadButton.Touchpad,
            _ => GamepadButton.Misc1,
        };

    private static GamepadAxis ToGamepadAxis(byte axis) =>
        (SDL.GamepadAxis)axis switch
        {
            SDL.GamepadAxis.LeftX => GamepadAxis.LeftX,
            SDL.GamepadAxis.LeftY => GamepadAxis.LeftY,
            SDL.GamepadAxis.RightX => GamepadAxis.RightX,
            SDL.GamepadAxis.RightY => GamepadAxis.RightY,
            SDL.GamepadAxis.LeftTrigger => GamepadAxis.LeftTrigger,
            SDL.GamepadAxis.RightTrigger => GamepadAxis.RightTrigger,
            _ => GamepadAxis.LeftX,
        };

    private static HatDirection ToHatDirection(byte value)
    {
        var hat = (SDL.JoystickHat)value;
        var result = HatDirection.Centered;
        if (hat is SDL.JoystickHat.Up or SDL.JoystickHat.RightUp or SDL.JoystickHat.LeftUp)
            result |= HatDirection.Up;
        if (hat is SDL.JoystickHat.Down or SDL.JoystickHat.RightDown or SDL.JoystickHat.LeftDown)
            result |= HatDirection.Down;
        if (hat is SDL.JoystickHat.Right or SDL.JoystickHat.RightUp or SDL.JoystickHat.RightDown)
            result |= HatDirection.Right;
        if (hat is SDL.JoystickHat.Left or SDL.JoystickHat.LeftUp or SDL.JoystickHat.LeftDown)
            result |= HatDirection.Left;
        return result;
    }

    /// <summary>
    /// SDL 的按键号（1 = 左，2 = 中，3 = 右，4/5 = 侧键）→ 抽象层。
    /// </summary>
    private static MouseButton ToMouseButton(byte button) =>
        button switch
        {
            1 => MouseButton.Left,
            2 => MouseButton.Middle,
            3 => MouseButton.Right,
            4 => MouseButton.X1,
            5 => MouseButton.X2,
            _ => MouseButton.Left, // 未知按键归到左键，避免抛异常打断事件流
        };
}
