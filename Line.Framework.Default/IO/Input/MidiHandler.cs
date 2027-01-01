using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>
/// MIDI 处理器：接收 <see cref="MidiEvent"/>，暴露最近一条消息与事件回调。
/// <para>
/// 事件来源见 <see cref="MidiInputDevice"/>（任意 Stream 的原始 MIDI 字节流）。
/// </para>
/// </summary>
public sealed class MidiHandler : InputHandler
{
    private MidiEvent last;

    public override IReadOnlyList<Type> EventTypes => [typeof(MidiEvent)];

    public event Action<MidiEvent> Received;

    public MidiEvent Last
    {
        get
        {
            lock (FrameworkSync.Gate)
                return last;
        }
    }

    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not MidiEvent m)
            return false;
        lock (FrameworkSync.Gate)
            last = m;
        if (Received != null)
        {
            // 逐订阅者隔离：一个订阅者抛异常不影响其余订阅者收到该事件
            foreach (var handler in Received.GetInvocationList())
            {
                try
                {
                    ((Action<MidiEvent>)handler)(m);
                }
                catch (Exception ex)
                {
                    Log.Error($"[m handler] subscriber failed: {ex.Message}", foldKey: "Received.Subscriber");
                }
            }
        }
        return true;
    }
}
