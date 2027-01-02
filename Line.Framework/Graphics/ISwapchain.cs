using Line.Framework.Types;
using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Graphics;

/// <summary>
/// 交换链：呈现到窗口的那组后备缓冲。
/// <para>
/// <b>后端差异（调用方需要按约定写代码）</b>：
/// <list type="bullet">
/// <item><see cref="Resize"/>：Veldrid 必须与窗口像素尺寸保持同步，否则 present 失败
///       （表现为窗口永不更新）；SDL3 会自动跟随，是空操作。
///       因此<b>总是调用</b>即可。</item>
/// <item><see cref="Swap"/>：Veldrid 必需；SDL3 在提交命令时已自动呈现，是空操作。
///       同样<b>总是调用</b>即可。</item>
/// </list>
/// 两条都「无条件调用就能跨后端工作」，不需要判断后端。
/// </para>
/// <para>
/// 尺寸必须用像素尺寸（<c>SDL_GetWindowSizeInPixels</c>）而非逻辑尺寸，
/// 否则 HiDPI / 分数缩放下会因尺寸不匹配而静默呈现失败。
/// </para>
/// </summary>
public interface ISwapchain : IDisposable, IName
{
    /// <summary>
    /// 通知交换链窗口尺寸变化（像素尺寸）。
    /// SDL3 下是空操作；Veldrid 下必需。
    /// </summary>
    void Resize(int width, int height);

    /// <summary>
    /// 本交换链的渲染目标，用作命令列表的 <c>SetRenderTarget</c> 参数。
    /// <para>
    /// 它的纹理每帧由驱动轮转，因此 <see cref="IRenderTarget.ColorTextures"/>
    /// 是空列表（不可采样）。<b>不要跨帧缓存这个对象</b> ——
    /// Veldrid 在 Resize 后会换一个新的底层实例。
    /// </para>
    /// </summary>
    [return: Borrow]
    IRenderTarget RenderTarget { get; }

    /// <summary>呈现当前帧。SDL3 下是空操作（提交即呈现）。</summary>
    void Swap();

    /// <summary>
    /// 垂直同步开关，<b>每张交换链独立</b>。
    /// <para>
    /// <b>生效时机</b>：三个后端都是<b>延迟</b>的，都在下一次取呈现图像之前落地 ——
    /// 它们底层都需要重建或重新配置呈现路径：
    /// <list type="bullet">
    /// <item>Veldrid / Vulkan：下一次 acquire 时重建交换链（会先 WaitForIdle，那一帧丢失）。</item>
    /// <item>Veldrid / D3D11：立即改 <c>Present</c> 的 SyncInterval。</item>
    /// <item>SDL3：下一次 acquire 前调 <c>SDL_SetGPUSwapchainParameters</c> 切 present mode。</item>
    /// </list>
    /// 因此「设了之后立刻读帧率」看不到变化是正常的，至少要等一帧。
    /// </para>
    /// <para>
    /// 读取返回的是<b>期望值</b>，不一定是当前硬件实际生效的值 ——
    /// present mode 可能被合成器降级（SDL3 会打 warning）。
    /// </para>
    /// </summary>
    bool SyncToVerticalBlank { get; set; }
}
