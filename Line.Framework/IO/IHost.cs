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
    /// 输入管理器。由宿主创建并持有，UI 只读。
    /// </summary>
    InputManager Input { get; }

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
    /// 输入事件流。<see cref="InputManager"/> 订阅它。
    /// <para>
    /// <b>序列语义</b>：不可丢、必须保序（与窗口状态事件的「最新值」语义相反）。
    /// </para>
    /// </summary>
    event Func<IWindowEvent, Task> OnEvent;

    /// <summary>
    /// 每呈现一帧时触发，参数是该帧的周期（毫秒）。
    /// <c>UIScreen</c> 用它驱动 UI 的逐帧逻辑。
    /// </summary>
    event Action<double> OnRender;

    /// <summary>
    /// 每更新一次时触发，参数是该轮的周期（毫秒）。
    /// </summary>
    event Action<double> OnUpdate;
}
