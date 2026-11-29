using Line.Framework.Default.Graphics.Veldrid;
using Line.Framework.Graphics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// Veldrid 后端。
    /// <para>
    /// <b>Vulkan 必须有 surface</b>：present queue family 只能在建设备时靠 surface 定下来。
    /// 所以 <paramref name="info"/> 为 null 时给出的是「无交换链设备」，
    /// 它只能离屏渲染 —— 若之后还想上屏，必须重建整个设备，不是补一条交换链就够。
    /// </para>
    /// </summary>
    public sealed class VeldridGPUModule : GPUModule
    {
        protected override IGraphicsDevice CreateDevice(
            SwapchainCreateInfo? info,
            out ISwapchain swapchain
        )
        {
            if (info is { } i)
                return new VeldridDevice(Backend, i, out swapchain);

            swapchain = null;
            return new VeldridDevice(Backend);
        }
    }
}
