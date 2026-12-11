using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.Default.IO.Input;

/// <summary>键盘状态与处理器（默认后端实现）。</summary>
public class KeyboardState : InputHandler, IKey
{
    /// <summary>当前被按下的按键。</summary>
    public List<KeyCode> Keys { get; set; } = [];

    /// <summary>按键是否被按下。</summary>
    public bool IsKeyDown(KeyCode key) => Keys.Contains(key);
}

/// <summary>键盘处理器：维护按键表，分发音符/按键事件。</summary>
public class KeyboardHandler : KeyboardState
{
    private static readonly Type[] HandledEvents = [typeof(KeyboardEvent), typeof(TextInputEvent)];

    public override IReadOnlyList<Type> EventTypes => HandledEvents;

    public event Action<KeyCode> KeyDown;
    public event Action<KeyCode> KeyUp;
    public event Action<string> TextInput;

    public override bool Handle(IWindowEvent evt)
    {
        if (!AcceptEvent(evt))
            return false;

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

    /// <summary>是否接收该事件。UI 派生类用它判断焦点。</summary>
    protected virtual bool AcceptEvent(IWindowEvent evt) => true;

    private void OnKey(KeyboardEvent e)
    {
        if (e.IsDown)
        {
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
