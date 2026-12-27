using System.Numerics;
using Line.Framework.IO;

namespace Line.Framework.UI;

/// <summary>
/// UI 根容器：专门用作一棵 UI 树的根（<see cref="UIContainer"/> 的根特化）。
/// <para>
/// <b>为什么不直接用 <see cref="UIContainer"/></b>：根节点比普通容器多承担三件只属于根的事 ——
/// <list type="bullet">
/// <item><b>输入来源</b>：<see cref="SourceIM"/> 指定根输入管理器从哪个
///       <see cref="InputManager"/> 接收事件（换源自动重连）。为 <c>null</c> 时
///       由宿主决定来源（<c>UIModule</c> 默认接到 <c>InputModule.Input</c>）。</item>
/// <item><b>输入接入</b>：<see cref="ConnectInput"/> 把根 <see cref="UIInputManager"/>
///       接到来源，<see cref="IngressScale"/> 同步坐标折算；<see cref="DisconnectInput"/> 断开。</item>
/// <item><b>焦点请求队列</b>：输入线程 <see cref="RequestFocus"/> 记录点击位置，
///       渲染线程在下一帧开头 <see cref="TryConsumeFocusRequest"/> 取出并 <see cref="UIContainer.FocusAt"/>。</item>
/// </list>
/// </para>
/// </summary>
public class UIRootContainer : UIContainer
{
    private InputManager sourceIM;
    private InputManager connectedSource;
    private float ingressScale = 1f;

    public UIRootContainer()
    {
        Name = "root";
        // 根不是可点区域，否则「点在空白处」会命中根节点并让焦点永远不为空。
        TouchMode = TouchMode.Children;
    }

    /// <summary>
    /// 根输入管理器的数据来源（<see cref="InputManager"/>）。
    /// <para>
    /// <c>null</c> = 由宿主决定（<c>UIModule</c> 会接到 <c>InputModule.Input</c>）；
    /// 非 <c>null</c> 时宿主改接这个来源 —— 由宿主在下一帧同步生效（见 <c>UIModule</c>）。
    /// </para>
    /// </summary>
    public InputManager SourceIM
    {
        get
        {
            lock (FrameworkSync.Gate)
                return sourceIM;
        }
        set
        {
            lock (FrameworkSync.Gate)
                sourceIM = value;
        }
    }

    /// <summary>当前已接上的来源管理器；未接入时为 <c>null</c>。</summary>
    public InputManager ConnectedSource
    {
        get
        {
            lock (FrameworkSync.Gate)
                return connectedSource;
        }
    }

    /// <summary>窗口坐标 → UI 坐标的折算倍数（同步到根 <see cref="UIInputManager.IngressScale"/>）。</summary>
    public float IngressScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return ingressScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                ingressScale = value;
                if (connectedSource != null)
                    Input.UIManager.IngressScale = value;
            }
        }
    }

    /// <summary>
    /// 把根输入管理器接到 <paramref name="source"/>（与 <see cref="UIInputManager.ConnectTo"/> 语义一致：
    /// 同一来源重复调用只更新缩放/指针提供者）。
    /// </summary>
    /// <param name="source">输入来源；<c>null</c> 等价于断开。</param>
    /// <param name="ingressScale">窗口坐标 → UI 坐标的折算倍数。</param>
    /// <param name="pointerPosition">可选：指针的权威 UI 坐标（相对鼠标模式用）。</param>
    public void ConnectInput(
        InputManager source,
        float ingressScale = 1f,
        Func<Vector2?> pointerPosition = null
    )
    {
        lock (FrameworkSync.Gate)
        {
            connectedSource = source;
            this.ingressScale = ingressScale;
            Input.UIManager.ConnectTo(source, ingressScale, pointerPosition);
        }
    }

    /// <summary>断开根输入管理器与来源的订阅。</summary>
    public void DisconnectInput()
    {
        lock (FrameworkSync.Gate)
        {
            connectedSource = null;
            Input.UIManager.Disconnect();
        }
    }

    // ---- 焦点请求：事件线程写入，渲染线程消费 ----
    // 用「序号 + 拆分坐标」而不是直接共享一个 Vector2：
    // Vector2 是 8 字节结构，跨线程写入不保证原子（可能读到半个新值），
    // 而 float 字段的写入是原子的。
    private volatile int focusRequestSeq;
    private int focusConsumedSeq;
    private volatile float focusRequestX;
    private volatile float focusRequestY;

    /// <summary>
    /// 请求把输入焦点交给该屏幕坐标处的控件。
    /// <para>任何线程可调用；真正的命中测试发生在渲染线程的下一帧开头（<see cref="TryConsumeFocusRequest"/>）。</para>
    /// </summary>
    public void RequestFocus(Vector2 point)
    {
        lock (FrameworkSync.Gate)
        {
            focusRequestX = point.X;
            focusRequestY = point.Y;

            // 最后写序号：保证读到新序号的消费者一定也读到新坐标。
            focusRequestSeq = focusRequestSeq + 1;
        }
    }

    /// <summary>
    /// 取出待处理的焦点请求（只取最新的一个）。
    /// <para>由渲染线程在每帧开头调用；没有新请求时返回 <c>false</c>。</para>
    /// </summary>
    public bool TryConsumeFocusRequest(out Vector2 point)
    {
        lock (FrameworkSync.Gate)
        {
            int seq = focusRequestSeq;
            if (seq == focusConsumedSeq)
            {
                point = default;
                return false;
            }

            focusConsumedSeq = seq;
            point = new Vector2(focusRequestX, focusRequestY);
            return true;
        }
    }
}
