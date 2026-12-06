using Line.Framework;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Graphics;
using Line.Framework.Graphics.Virtual;

namespace SimpleGame;

/// <summary>
/// 测试用 GPU 模块：在真实的 SDL3 设备外套一层 <see cref="VirtualGPUDevice"/>。
/// <para>
/// 用途与 <see cref="VirtualVeldridGPUModule"/> 相同，但走 SDL3 后端 ——
/// SDL3 的 fence 只能在提交时取得，和 Veldrid 的「先建 fence 再提交」不同，
/// 因此需要单独验证虚拟设备的按提交延迟释放。
/// </para>
/// </summary>
public sealed class VirtualSDL3GPUModule : GPUModule
{
    /// <summary>真实的 SDL3 设备（虚拟设备的父设备）。</summary>
    public IGraphicsDevice? RealDevice { get; private set; }

    /// <summary>对外暴露的虚拟设备。</summary>
    public VirtualGPUDevice? Virtual { get; private set; }

    protected override IGraphicsDevice CreateDevice(
        SwapchainCreateInfo? info,
        out ISwapchain swapchain
    )
    {
        IGraphicsDevice real;

        if (info is { } i)
        {
            real = new SDL3Device(Backend, i, out swapchain);
        }
        else
        {
            // 没有窗口信息时按约定不创建交换链；接口没标注可空。
            swapchain = null!;
            real = new SDL3Device(Backend);
        }

        RealDevice = real;

        var virtualDevice = new VirtualGPUDevice(real, "SimpleGame.VirtualSDL3GPU");
        Virtual = virtualDevice;

        Log.Debug(
            $"[VirtualGPU test] SDL3 device wrapped: real='{real.Name}', "
                + $"virtual='{virtualDevice.Name}', fences={virtualDevice.SupportsFences}, "
                + $"swapchain={(swapchain != null ? "ok" : "none")}"
        );

        return virtualDevice;
    }

    protected override void OnDispose()
    {
        base.OnDispose();

        var real = RealDevice;
        real?.WaitForIdle();
        real?.Dispose();

        RealDevice = null;
        Virtual = null;
    }
}
