namespace Line.Framework.Graphics;

/// <summary>
/// 图形设备的生命周期通知（可选接口）。
/// <para>
/// <b>为什么是可选接口而不是 <see cref="IGraphicsDevice"/> 的成员</b>：
/// 设备实现可能来自第三方或测试替身，要求它们实现一个新事件是破坏性变更；
/// 而「谁需要知道设备要没了」只有虚拟设备这类派生层。
/// 因此把通知拆成一个可以按需实现的窄接口，见
/// <c>VirtualGPUDevice</c> 的用法。
/// </para>
/// <para>
/// <b>触发时机</b>：必须在底层 GPU 对象被释放<b>之前</b>触发。
/// 订阅者要在这里释放依赖设备的资源；晚一步就会对着已经销毁的设备
/// 调 <c>Release</c>，表现为驱动层崩溃或静默泄漏。
/// </para>
/// </summary>
public interface IGraphicsDeviceLifetime
{
    /// <summary>
    /// 设备即将释放。参数是被释放的设备本身。
    /// <para>
    /// 实现方应在 <c>Dispose</c> 的最开始触发一次，并把事件清空 ——
    /// 重复 <c>Dispose</c> 不应重复触发。
    /// </para>
    /// </summary>
    event Action<IGraphicsDevice> Disposing;
}
