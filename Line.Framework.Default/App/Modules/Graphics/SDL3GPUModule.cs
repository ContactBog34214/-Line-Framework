using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Graphics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// SDL3 GPU 后端。
    /// <para>
    /// 可以没有交换链就建设备（<c>SDL_CreateGPUDevice</c> 不要求 surface），
    /// 所以 <paramref name="info"/> 为 null 时依然可用，用于离屏 / 测试。
    /// </para>
    /// </summary>
    public sealed class SDL3GPUModule : GPUModule
    {
        protected override IGraphicsDevice CreateDevice(
            SwapchainCreateInfo? info,
            out ISwapchain swapchain
        )
        {
            if (info is { } i)
            {
                // 失败时设备已在构造器内自行释放并抛 —— 不留半初始化对象。
                return new SDL3Device(Backend, i, out swapchain);
            }
            swapchain = null;
            return new SDL3Device(Backend);
        }
    }
}
