using System.Numerics;

namespace Line.Framework.IO;

/// <summary>
/// UI / 输入所依赖的「宿主窗口」契约。
/// <para>
/// <b>为什么需要这一层</b>：<see cref="InputManager"/> 与
/// <c>UIScreen</c> 原本直接绑死 <c>WindowType</c>，于是「换掉 WindowType」
/// 就必须连带重写整个 UI 层。把两者真正用到的那一小撮成员抽出来之后，
/// 宿主可以是旧 <c>WindowType</c>，也可以是 App 的某个模块 ——
/// UI 与输入不需要知道谁在给自己提供窗口。
/// </para>
/// <para>
/// <b>刻意保持极小</b>：这里只放「UI 与输入确实读到的东西」。
/// 窗口句柄、后端、交换链、渲染循环一概不放 —— 那些属于别的层，
/// 放进来就又变回一个 <c>WindowType</c>。
/// </para>
/// </summary>
public interface IHost
{
    /// <summary>
    /// 旧输入门面。由宿主创建并持有，UI 只读。
    /// <para>
    /// 模块化的 <see cref="InputManager"/> 只做事件分发；UI 需要的状态与
    /// 事件走这层门面，由宿主决定挂哪些处理器。
    /// </para>
    /// </summary>
    IInputRoot Input { get; }

    /// <summary>
    /// 内容缩放。UI 坐标 = 窗口逻辑坐标 × 本值。
    /// </summary>
    float Scale { get; }

    /// <summary>
    /// 窗口逻辑尺寸（未乘 <see cref="Scale"/>）。
    /// 输入层用它把相对模式的虚拟光标钳制在窗口内。
    /// </summary>
    Vector2 Size { get; }

    /// <summary>
    /// 文本输入开关。纯转发给窗口实现。
    /// </summary>
    bool TextInput { get; set; }

    /// <summary>
    /// 相对鼠标模式。输入层用它决定「用增量累加」还是「用绝对位置」。
    /// </summary>
    bool EnableMouseRelative { get; set; }

    /// <summary>
    /// 把系统光标移到指定位置（窗口逻辑坐标，与 <see cref="Size"/> 同一空间，左上原点）。
    /// <para>
    /// 默认空实现：不支持的宿主（没有系统光标，或后端不支持）什么都不做 ——
    /// 写 <c>IMouse.Position</c> 时只会更新处理器里的位置，外部无反应。
    /// </para>
    /// </summary>
    void SetCursorPosition(Vector2 position) { }

    /// <summary>
    /// 输入事件流。<see cref="InputManager"/> 订阅它。
    /// <para>
    /// <b>序列语义</b>：不可丢、必须保序（与窗口状态事件的「最新值」语义相反）。
    /// </para>
    /// </summary>
    event Func<IWindowEvent, Task> OnEvent;

    /// <summary>
    /// 读取系统剪贴板文本；不支持/为空时返回 <c>null</c> 或空串。
    /// <para>
    /// 由宿主实现具体的平台调用（当前默认后端是 SDL3）。
    /// Core 的输入层不再直接引用任何窗口库。
    /// </para>
    /// </summary>
    string GetClipboardText();

    /// <summary>写入系统剪贴板；不支持时返回 <c>false</c>。</summary>
    bool SetClipboardText(string text);

    // 刻意<b>没有</b> OnUpdate / OnRender：
    //
    // 输入与 UI 的逐帧节拍不该是同一条线。渲染节拍归渲染模块（谁画谁驱动），
    // 逻辑更新由使用方自己起线程（<c>AppThread</c>）—— 框架没有资格替它决定速率。
    // 早期把 OnUpdate 放在这个契约里，直接导致「UIModule 被迫养一条更新线程」，
    // 而那正是使用者自己的逻辑该占的位置。
}
