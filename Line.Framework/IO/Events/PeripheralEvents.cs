namespace Line.Framework.IO.Events;

/// <summary>手柄按钮（按 Xbox 风格命名；值由核心定义，后端自行映射）。</summary>
public enum GamepadButton
{
    /// <summary>A / 叉（下）。</summary>
    South,

    /// <summary>B / 圈（右）。</summary>
    East,

    /// <summary>X / 方（左）。</summary>
    West,

    /// <summary>Y / 三角（上）。</summary>
    North,

    /// <summary>Select / Back / Share。</summary>
    Back,

    /// <summary>Guide / Home / PS 键。</summary>
    Guide,

    /// <summary>Start / Menu / Options。</summary>
    Start,

    /// <summary>左摇杆按下。</summary>
    LeftStick,

    /// <summary>右摇杆按下。</summary>
    RightStick,

    /// <summary>左肩键（LB / L1）。</summary>
    LeftShoulder,

    /// <summary>右肩键（RB / R1）。</summary>
    RightShoulder,

    /// <summary>十字键上。</summary>
    DpadUp,

    /// <summary>十字键下。</summary>
    DpadDown,

    /// <summary>十字键左。</summary>
    DpadLeft,

    /// <summary>十字键右。</summary>
    DpadRight,

    /// <summary>其他/额外按钮（Misc1~Misc6）。</summary>
    Misc1,

    Misc2,
    Misc3,
    Misc4,
    Misc5,
    Misc6,

    /// <summary>背键（Paddle1~Paddle4）。</summary>
    Paddle1,
    Paddle2,
    Paddle3,
    Paddle4,

    /// <summary>触控板（DS4/DualSense）。</summary>
    Touchpad,
}

/// <summary>手柄模拟轴。</summary>
public enum GamepadAxis
{
    /// <summary>左摇杆 X（-1 左 ~ 1 右）。</summary>
    LeftX,

    /// <summary>左摇杆 Y（-1 上 ~ 1 下）。</summary>
    LeftY,

    /// <summary>右摇杆 X。</summary>
    RightX,

    /// <summary>右摇杆 Y。</summary>
    RightY,

    /// <summary>左扳机（0 ~ 1）。</summary>
    LeftTrigger,

    /// <summary>右扳机（0 ~ 1）。</summary>
    RightTrigger,
}

/// <summary>手柄事件类型。</summary>
public enum GamepadEventType
{
    /// <summary>按钮状态变化。</summary>
    Button,

    /// <summary>轴值变化。</summary>
    Axis,

    /// <summary>设备已连接。</summary>
    Connected,

    /// <summary>设备已断开。</summary>
    Disconnected,
}

/// <summary>
/// 游戏手柄事件（按钮 / 轴 / 连接与断开）。
/// <para>
/// 一个类型承载全部手柄变化：消费方按 <see cref="Type"/> 分派。设备用
/// <see cref="DeviceId"/> 区分（同一时刻可连接多个手柄）。
/// </para>
/// </summary>
public sealed class GamepadEvent : IWindowEvent
{
    public GamepadEvent(IWindow window, TimeSpan time, int deviceId, string deviceName, GamepadEventType type)
    {
        Window = window;
        Time = time;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Type = type;
    }

    public static GamepadEvent ButtonChanged(
        IWindow window, TimeSpan time, int deviceId, GamepadButton button, bool isDown
    ) => new(window, time, deviceId, null, GamepadEventType.Button) { Button = button, IsDown = isDown };

    public static GamepadEvent AxisChanged(
        IWindow window, TimeSpan time, int deviceId, GamepadAxis axis, float value
    ) => new(window, time, deviceId, null, GamepadEventType.Axis) { Axis = axis, AxisValue = value };

    public static GamepadEvent Connected(IWindow window, TimeSpan time, int deviceId, string deviceName) =>
        new(window, time, deviceId, deviceName, GamepadEventType.Connected);

    public static GamepadEvent Disconnected(IWindow window, TimeSpan time, int deviceId, string deviceName) =>
        new(window, time, deviceId, deviceName, GamepadEventType.Disconnected);

    public IWindow Window { get; }

    public TimeSpan Time { get; }

    /// <summary>手柄实例 id（后端分配，连接期间稳定）。</summary>
    public int DeviceId { get; }

    /// <summary>设备名（连接事件通常带，其他事件可为 null）。</summary>
    public string DeviceName { get; }

    public GamepadEventType Type { get; }

    /// <summary>按钮（<see cref="GamepadEventType.Button"/> 时有效）。</summary>
    public GamepadButton Button { get; private init; }

    /// <summary>按钮是否按下（<see cref="GamepadEventType.Button"/> 时有效）。</summary>
    public bool IsDown { get; private init; }

    /// <summary>轴（<see cref="GamepadEventType.Axis"/> 时有效）。</summary>
    public GamepadAxis Axis { get; private init; }

    /// <summary>轴值：摇杆 -1~1，扳机 0~1（<see cref="GamepadEventType.Axis"/> 时有效）。</summary>
    public float AxisValue { get; private init; }
}

/// <summary>Joystick 事件类型。</summary>
public enum JoystickEventType
{
    /// <summary>按钮状态变化。</summary>
    Button,

    /// <summary>轴值变化。</summary>
    Axis,

    /// <summary>帽（hat / POV）方向变化。</summary>
    Hat,

    /// <summary>设备已连接。</summary>
    Connected,

    /// <summary>设备已断开。</summary>
    Disconnected,
}

/// <summary>Joystick 帽（POV）方向（可组合方向，按位或）。</summary>
[Flags]
public enum HatDirection
{
    Centered = 0,
    Up = 1 << 0,
    Right = 1 << 1,
    Down = 1 << 2,
    Left = 1 << 3,
}

/// <summary>
/// 通用 Joystick 事件（不经过手柄映射的原始设备）。
/// <para>
/// 与 <see cref="GamepadEvent"/> 分开：手柄是「映射后的标准布局」，
/// Joystick 是「原始按钮/轴/帽索引」——飞行摇杆、街机摇杆、方向盘等只有 Joystick 语义。
/// </para>
/// </summary>
public sealed class JoystickEvent : IWindowEvent
{
    public JoystickEvent(IWindow window, TimeSpan time, int deviceId, string deviceName, JoystickEventType type)
    {
        Window = window;
        Time = time;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Type = type;
    }

    public static JoystickEvent ButtonChanged(
        IWindow window, TimeSpan time, int deviceId, int buttonIndex, bool isDown
    ) => new(window, time, deviceId, null, JoystickEventType.Button) { ButtonIndex = buttonIndex, IsDown = isDown };

    public static JoystickEvent AxisChanged(
        IWindow window, TimeSpan time, int deviceId, int axisIndex, float value
    ) => new(window, time, deviceId, null, JoystickEventType.Axis) { AxisIndex = axisIndex, AxisValue = value };

    public static JoystickEvent HatChanged(
        IWindow window, TimeSpan time, int deviceId, int hatIndex, HatDirection direction
    ) => new(window, time, deviceId, null, JoystickEventType.Hat) { HatIndex = hatIndex, Hat = direction };

    public static JoystickEvent Connected(IWindow window, TimeSpan time, int deviceId, string deviceName) =>
        new(window, time, deviceId, deviceName, JoystickEventType.Connected);

    public static JoystickEvent Disconnected(IWindow window, TimeSpan time, int deviceId, string deviceName) =>
        new(window, time, deviceId, deviceName, JoystickEventType.Disconnected);

    public IWindow Window { get; }

    public TimeSpan Time { get; }

    public int DeviceId { get; }

    public string DeviceName { get; }

    public JoystickEventType Type { get; }

    public int ButtonIndex { get; private init; }

    public bool IsDown { get; private init; }

    public int AxisIndex { get; private init; }

    /// <summary>轴值（按 SDL 约定：大多数轴 -1~1，扳机/油门 0~1 或 -1~1）。</summary>
    public float AxisValue { get; private init; }

    public int HatIndex { get; private init; }

    public HatDirection Hat { get; private init; }
}

/// <summary>MIDI 消息类型（按状态字节高 4 位分类）。</summary>
public enum MidiMessageType
{
    Unknown,
    NoteOff,
    NoteOn,
    PolyPressure,
    ControlChange,
    ProgramChange,
    ChannelPressure,
    PitchBend,
    SysEx,
    Raw,
}

/// <summary>
/// MIDI 事件：一条已解析的 MIDI 消息（通道消息 / SysEx / 无法识别的原始字节）。
/// </summary>
public sealed class MidiEvent : IWindowEvent
{
    public MidiEvent(
        IWindow window,
        TimeSpan time,
        int deviceId,
        string deviceName,
        MidiMessageType type,
        int channel,
        int data1,
        int data2,
        ReadOnlyMemory<byte> data
    )
    {
        Window = window;
        Time = time;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Type = type;
        Channel = channel;
        Data1 = data1;
        Data2 = data2;
        Data = data;
    }

    public IWindow Window { get; }

    public TimeSpan Time { get; }

    public int DeviceId { get; }

    public string DeviceName { get; }

    public MidiMessageType Type { get; }

    /// <summary>MIDI 通道（0~15；系统消息为 -1）。</summary>
    public int Channel { get; }

    /// <summary>
    /// 第一个数据字节（0~127）。含义随类型：NoteOn/Off 是音符号（60 = 中央 C），
    /// ControlChange 是控制器号，PitchBend 是低 7 位……
    /// </summary>
    public int Data1 { get; }

    /// <summary>第二个数据字节（0~127）：NoteOn 力度、ControlChange 数值等；单数据字节消息为 0。</summary>
    public int Data2 { get; }

    /// <summary>PitchBend 的合并 14 位值（0~16383，中心 8192）；其他类型为 0。</summary>
    public int PitchBendValue =>
        Type == MidiMessageType.PitchBend ? (Data2 << 7) | Data1 : 0;

    /// <summary>原始消息字节（不含实时字节）。</summary>
    public ReadOnlyMemory<byte> Data { get; }
}

/// <summary>通用外设描述（设备枚举结果）。</summary>
public enum DeviceType
{
    Gamepad,
    Joystick,
    Midi,
    Pen,
    Touch,
}

/// <summary>通用外设描述：id、名字、类型、是否已连接。</summary>
public sealed class DeviceDescriptor
{
    public int Id { get; init; }

    public string Name { get; init; }

    public DeviceType Type { get; init; }

    public bool IsConnected { get; init; } = true;
}
