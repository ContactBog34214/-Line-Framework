using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>Joystick 处理器：维护原始设备的按钮/轴/帽状态。</summary>
public sealed class JoystickHandler : InputHandler
{
    private readonly Dictionary<int, JoystickState> devices = [];

    public override IReadOnlyList<Type> EventTypes => [typeof(JoystickEvent)];

    public event Action<JoystickEvent> Changed;

    public IReadOnlyList<JoystickState> Devices
    {
        get
        {
            lock (FrameworkSync.Gate)
                return devices.Values.ToArray();
        }
    }

    public bool TryGet(int deviceId, out JoystickState state)
    {
        lock (FrameworkSync.Gate)
            return devices.TryGetValue(deviceId, out state);
    }

    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not JoystickEvent j)
            return false;

        lock (FrameworkSync.Gate)
        {
            if (!devices.TryGetValue(j.DeviceId, out var state))
            {
                state = new JoystickState(j.DeviceId, j.DeviceName);
                devices[j.DeviceId] = state;
            }

            switch (j.Type)
            {
                case JoystickEventType.Connected:
                    state.IsConnected = true;
                    if (!string.IsNullOrEmpty(j.DeviceName))
                        state.Name = j.DeviceName;
                    break;
                case JoystickEventType.Disconnected:
                    state.IsConnected = false;
                    state.Clear();
                    break;
                case JoystickEventType.Button:
                    state.SetButton(j.ButtonIndex, j.IsDown);
                    break;
                case JoystickEventType.Axis:
                    state.SetAxis(j.AxisIndex, j.AxisValue);
                    break;
                case JoystickEventType.Hat:
                    state.SetHat(j.HatIndex, j.Hat);
                    break;
            }
        }

        var ChangedSnapshot = Changed; // 先取快照：check-then-use 期间并发退订会变 null
        if (ChangedSnapshot != null)
        {
            // 逐订阅者隔离：一个订阅者抛异常不影响其余订阅者收到该事件
            foreach (var handler in ChangedSnapshot.GetInvocationList())
            {
                try
                {
                    ((Action<JoystickEvent>)handler)(j);
                }
                catch (Exception ex)
                {
                    Log.Error($"[j handler] subscriber failed: {ex.Message}", foldKey: "Changed.Subscriber");
                }
            }
        }
        return true;
    }
}
