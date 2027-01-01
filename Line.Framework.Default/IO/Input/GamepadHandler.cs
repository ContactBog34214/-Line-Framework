using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// 手柄处理器：根据 <see cref="GamepadEvent"/> 维护每个手柄的按钮/轴/连接状态。
/// <para>挂到 <see cref="InputManager"/> 后可用 <see cref="Devices"/> / <see cref="TryGet"/> 查询。</para>
/// </summary>
public sealed class GamepadHandler : InputHandler
{
    private readonly Dictionary<int, GamepadState> devices = [];

    public override IReadOnlyList<Type> EventTypes => [typeof(GamepadEvent)];

    /// <summary>最近一次手柄事件（订阅者可据此做即时响应）。</summary>
    public event Action<GamepadEvent> Changed;

    /// <summary>当前已知的手柄（含已断开、状态标为未连接）。</summary>
    public IReadOnlyList<GamepadState> Devices
    {
        get
        {
            lock (FrameworkSync.Gate)
                return devices.Values.ToArray();
        }
    }

    public bool TryGet(int deviceId, out GamepadState state)
    {
        lock (FrameworkSync.Gate)
            return devices.TryGetValue(deviceId, out state);
    }

    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not GamepadEvent g)
            return false;

        lock (FrameworkSync.Gate)
        {
            if (!devices.TryGetValue(g.DeviceId, out var state))
            {
                state = new GamepadState(g.DeviceId, g.DeviceName);
                devices[g.DeviceId] = state;
            }

            switch (g.Type)
            {
                case GamepadEventType.Connected:
                    state.IsConnected = true;
                    if (!string.IsNullOrEmpty(g.DeviceName))
                        state.Name = g.DeviceName;
                    break;
                case GamepadEventType.Disconnected:
                    state.IsConnected = false;
                    state.Clear();
                    break;
                case GamepadEventType.Button:
                    state.SetButton(g.Button, g.IsDown);
                    break;
                case GamepadEventType.Axis:
                    state.SetAxis(g.Axis, g.AxisValue);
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
                    ((Action<GamepadEvent>)handler)(g);
                }
                catch (Exception ex)
                {
                    Log.Error($"[g handler] subscriber failed: {ex.Message}", foldKey: "Changed.Subscriber");
                }
            }
        }
        return true;
    }
}
