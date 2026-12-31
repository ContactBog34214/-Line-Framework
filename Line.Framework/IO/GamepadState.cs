using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>单个手柄的当前状态快照（由处理器根据事件更新）。</summary>
public sealed class GamepadState
{
    private readonly Dictionary<GamepadButton, bool> buttons = [];
    private readonly Dictionary<GamepadAxis, float> axes = [];

    public GamepadState(int deviceId, string name = null)
    {
        DeviceId = deviceId;
        Name = name;
    }

    public int DeviceId { get; }

    /// <summary>设备名（连接事件提供；可能为 null）。</summary>
    public string Name { get; set; }

    /// <summary>是否仍处于连接状态。</summary>
    public bool IsConnected { get; set; } = true;

    public void SetButton(GamepadButton button, bool down) => buttons[button] = down;

    public void SetAxis(GamepadAxis axis, float value) => axes[axis] = value;

    /// <summary>按钮是否按下（未出现过的按钮视为松开）。</summary>
    public bool IsButtonDown(GamepadButton button) => buttons.TryGetValue(button, out var v) && v;

    /// <summary>轴当前值（未出现过的轴视为 0）。</summary>
    public float GetAxis(GamepadAxis axis) => axes.TryGetValue(axis, out var v) ? v : 0f;

    public void Clear()
    {
        buttons.Clear();
        axes.Clear();
    }
}

/// <summary>单个 Joystick 的当前状态快照。</summary>
public sealed class JoystickState
{
    private readonly Dictionary<int, bool> buttons = [];
    private readonly Dictionary<int, float> axes = [];
    private readonly Dictionary<int, HatDirection> hats = [];

    public JoystickState(int deviceId, string name = null)
    {
        DeviceId = deviceId;
        Name = name;
    }

    public int DeviceId { get; }

    public string Name { get; set; }

    public bool IsConnected { get; set; } = true;

    public void SetButton(int index, bool down) => buttons[index] = down;

    public void SetAxis(int index, float value) => axes[index] = value;

    public void SetHat(int index, HatDirection direction) => hats[index] = direction;

    public bool IsButtonDown(int index) => buttons.TryGetValue(index, out var v) && v;

    public float GetAxis(int index) => axes.TryGetValue(index, out var v) ? v : 0f;

    public HatDirection GetHat(int index) => hats.TryGetValue(index, out var v) ? v : HatDirection.Centered;

    public void Clear()
    {
        buttons.Clear();
        axes.Clear();
        hats.Clear();
    }
}
