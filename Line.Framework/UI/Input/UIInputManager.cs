using Line.Framework.IO;

namespace Line.Framework.UI;

/// <summary>
/// UI 节点的输入管理器：和根 <see cref="InputManager"/> 用法一致，
/// 但事件来源是父级 UIInputManager（根级则是根 InputManager）。
/// <para>
/// <b>传播规则</b>：本级处理器先处理；无论是否处理成功，都把事件继续交给
/// 所有接受的子级 UIInputManager。父级消费<b>不阻止</b>子级再消费，
/// 处理器返回 <c>true</c> 只截断本级后续处理器。
/// </para>
/// <para>
/// <b>子节点</b>：只有已经创建过 UIInputManager（挂过处理器）的子控件才参与；
/// 不会为了传播去实例化整棵树。
/// </para>
/// </summary>
public sealed class UIInputManager
{
    private readonly List<UIInputManager> children = [];
    private readonly object childGate = new();

    private InputManager source;
    private Func<System.Numerics.Vector2?> pointerPosition;

    public UIInputManager(UIWidget owner)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Manager = new InputManager();
    }

    /// <summary>所属 UI 控件。</summary>
    public UIWidget Owner { get; }

    /// <summary>本级处理器表：注册、分发、RawEvent/OnUnknown 都在这里。</summary>
    public InputManager Manager { get; }

    /// <summary>
    /// 根级接入的宿主的宿主（沿 <see cref="Parent"/> 链找到接了根输入管理器的那一级）。
    /// 没有接入、或根管理器本身没有宿主时为 <c>null</c>。
    /// <para>
    /// 本级 <see cref="Manager"/> 是无宿主的（UI 节点自己的管理器走
    /// <c>new InputManager()</c>），UI 处理器想碰窗口级能力（相对鼠标、移光标）
    /// 就得经过这里。
    /// </para>
    /// </summary>
    public IHost Host
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                for (var m = this; m != null; m = m.Parent)
                {
                    if (m.source != null)
                        return m.source.Host;
                }

                return null;
            }
        }
    }

    /// <summary>父级 UI 输入管理器；根节点为 <c>null</c>。</summary>
    private UIInputManager _parent;

    public UIInputManager Parent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _parent;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                _parent = value;
        }
    }

    /// <summary>已创建的子级管理器（不含未挂过处理器的控件）。</summary>
    public IReadOnlyList<UIInputManager> Children
    {
        get
        {
            lock (FrameworkSync.Gate)
                return children.ToArray();
        }
    }

    /// <summary>
    /// 只接收本级处理器声明能处理的事件。
    /// <para>
    /// <c>false</c>（默认）时所有事件都会进入本级管理器；
    /// <c>true</c> 时本级只处理自己声明过的类型，但仍会为有需求的子级转发。
    /// </para>
    /// </summary>
    private bool _onlyHandledEvents;

    public bool OnlyHandledEvents
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _onlyHandledEvents;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _onlyHandledEvents = value;
        }
    }

    /// <summary>
    /// 是否接收某个事件。返回 <c>false</c> 时该节点及其子树都收不到这个事件。
    /// <para>默认全部接收；控件可以在这里按焦点/命中做过滤。</para>
    /// </summary>
    private Func<UIInputManager, IWindowEvent, bool> _acceptEvent;

    public Func<UIInputManager, IWindowEvent, bool> AcceptEvent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _acceptEvent;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _acceptEvent = value;
        }
    }

    /// <summary>根级接入的坐标缩放（原始窗口坐标 → UI 坐标）。</summary>
    private float _ingressScale = 1f;

    public float IngressScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _ingressScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _ingressScale = value;
        }
    }

    /// <summary>
    /// 把根级管理器接进来：订阅它的 <see cref="InputManager.RawEvent"/>，
    /// 按 <see cref="IngressScale"/> 换算坐标后送入本级。
    /// </summary>
    /// <param name="pointerPosition">
    /// 可选：指针的权威 UI 坐标（相对鼠标模式下事件坐标不可用）。
    /// </param>
    public void ConnectTo(
        InputManager root,
        float ingressScale = 1f,
        Func<System.Numerics.Vector2?> pointerPosition = null
    )
    {
        lock (FrameworkSync.Gate)
        {
            if (ReferenceEquals(source, root))
            {
                IngressScale = ingressScale;
                this.pointerPosition = pointerPosition;
                return;
            }

            Disconnect();

            source = root;
            IngressScale = ingressScale;
            this.pointerPosition = pointerPosition;

            if (source != null)
                source.RawEvent += HandleSourceEvent;
        }
    }

    /// <summary>断开根级事件源。</summary>
    public void Disconnect()
    {
        lock (FrameworkSync.Gate)
        {
            if (source == null)
                return;

            source.RawEvent -= HandleSourceEvent;
            source = null;
        }
    }

    /// <summary>挂到父级管理器下；传 <c>null</c> 表示成为根。</summary>
    public void SetParent(UIInputManager parent)
    {
        lock (FrameworkSync.Gate)
        {
            if (ReferenceEquals(Parent, parent))
                return;

            Parent?.RemoveChild(this);
            Parent = parent;
            parent?.AddChild(this);
        }
    }

    /// <summary>本级或任一子级是否需要这个事件。</summary>
    public bool InterestedIn(IWindowEvent evt)
    {
        if (evt == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (!OnlyHandledEvents || Manager.HandlesEvent(evt))
                return true;

            foreach (var child in Children)
            {
                if (child.InterestedIn(evt))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 分发一个事件：本级处理器 → 所有接受的子级。
    /// <para>返回本级是否有处理器消费；该结果不参与子级传播判断。</para>
    /// </summary>
    public bool Dispatch(IWindowEvent evt)
    {
        if (evt == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (AcceptEvent is { } accept && !accept(this, evt))
                return false;

            bool localWanted = !OnlyHandledEvents || Manager.HandlesEvent(evt);
            bool handled = localWanted && Manager.TryDispatch(evt);

            foreach (var child in Children)
            {
                if (!child.InterestedIn(evt))
                    continue;

                child.Dispatch(evt);
            }

            return handled;
        }
    }

    private void HandleSourceEvent(IWindowEvent evt)
    {
        lock (FrameworkSync.Gate)
            Dispatch(UIEventTransform.Scale(evt, IngressScale, pointerPosition));
    }

    private void AddChild(UIInputManager child)
    {
        lock (FrameworkSync.Gate)
        {
            if (!children.Contains(child))
                children.Add(child);
        }
    }

    private void RemoveChild(UIInputManager child)
    {
        lock (FrameworkSync.Gate)
            children.Remove(child);
    }
}
