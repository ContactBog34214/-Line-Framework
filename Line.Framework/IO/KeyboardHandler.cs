using Line.Framework.IO.Events;

namespace Line.Framework.IO;

/// <summary>
/// 键盘处理器：维护按键表，分发音符/按键事件。
/// <para>文本输入与物理按键是两条独立事件流，但都由本处理器消费。</para>
/// </summary>
public sealed class KeyboardHandler : KeyboardState
{
    private static readonly Type[] HandledEvents = [typeof(KeyboardEvent), typeof(TextInputEvent)];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    public event Action<KeyCode> KeyDown;
    public event Action<KeyCode> KeyUp;

    /// <summary>已提交的文本（输入法上屏、粘贴等）。</summary>
    public event Action<string> TextInput;

    public override bool Handle(IWindowEvent evt)
    {
        switch (evt)
        {
            case KeyboardEvent k:
                OnKey(k);
                return true;

            case TextInputEvent t:
                if (!string.IsNullOrEmpty(t.Text))
                    TextInput?.Invoke(t.Text);
                return true;

            default:
                return false;
        }
    }

    private void OnKey(KeyboardEvent e)
    {
        if (e.IsDown)
        {
            // 重复事件不重复加列表，但照常通知 —— 消费方可能需要按键重复。
            if (!Keys.Contains(e.Key))
                Keys.Add(e.Key);

            KeyDown?.Invoke(e.Key);
        }
        else
        {
            Keys.Remove(e.Key);
            KeyUp?.Invoke(e.Key);
        }
    }
}
