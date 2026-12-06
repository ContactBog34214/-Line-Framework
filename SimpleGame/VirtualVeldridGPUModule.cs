using Line.Framework;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.Graphics.Veldrid;
using Line.Framework.Graphics;
using Line.Framework.Graphics.Virtual;

namespace SimpleGame;

/// <summary>
/// 测试用 GPU 模块：在真实的 Veldrid 设备外再套一层
/// <see cref="VirtualGPUDevice"/>，用来验证虚拟设备接管 SimpleGame
/// 全部 GPU 资源后的创建、渲染与释放路径。
/// <para>
/// <b>只用于验证</b>：它多一层转发、多一张资源表，没有性能收益。
/// 通过 <c>--virtualGpu</c> 启用；正常跑 SimpleGame 仍用
/// <see cref="VeldridGPUModule"/>。
/// </para>
/// <para>
/// <b>为什么要单独持有 <see cref="RealDevice"/></b>：虚拟设备刻意<b>不拥有</b>
/// 父设备。这里把真实设备换成虚拟设备交给 <see cref="GPUModule"/> 管理后，
/// 必须自己保存父设备引用并在最后释放，否则真实设备会泄漏。
/// </para>
/// </summary>
public sealed class VirtualVeldridGPUModule : GPUModule
{
    /// <summary>真实的 Veldrid 设备（虚拟设备的父设备）。</summary>
    public IGraphicsDevice? RealDevice { get; private set; }

    /// <summary>对外暴露的虚拟设备；<see cref="GPUModule.Device"/> 就是它。</summary>
    public VirtualGPUDevice? Virtual { get; private set; }

    protected override IGraphicsDevice CreateDevice(
        SwapchainCreateInfo? info,
        out ISwapchain swapchain
    )
    {
        IGraphicsDevice real;

        if (info is { } i)
        {
            real = new VeldridDevice(Backend, i, out swapchain);
        }
        else
        {
            // 没有窗口信息时按约定不创建交换链；接口没标注可空，
            // 这里显式告知编译器这是有意的 null（GPUModule 会判空）。
            swapchain = null!;
            real = new VeldridDevice(Backend);
        }

        RealDevice = real;

        var virtualDevice = new VirtualGPUDevice(real, "SimpleGame.VirtualGPU");
        Virtual = virtualDevice;

        Log.Debug(
            $"[VirtualGPU test] device wrapped: real='{real.Name}', "
                + $"virtual='{virtualDevice.Name}', swapchain={(swapchain != null ? "ok" : "none")}"
        );

        return virtualDevice;
    }

    protected override void OnDispose()
    {
        Log.Debug(
            $"[VirtualGPU test] before dispose: tracked={Virtual?.TrackedResourceCount}, "
                + $"virtualDisposed={Virtual?.IsDisposed}"
        );

        // 释放虚拟设备：它名下的管线、纹理、缓冲、命令列表、资源集……
        // 都会在这里被逆序回收（父设备仍活着，因此走 DisposeWhenIdle）。
        base.OnDispose();

        Log.Debug(
            $"[VirtualGPU test] after virtual dispose: tracked={Virtual?.TrackedResourceCount}, "
                + $"virtualDisposed={Virtual?.IsDisposed}"
        );

        // 把虚拟设备 Dispose 时排进父设备队列的资源排空。
        var real = RealDevice;
        real?.WaitForIdle();

        // ---- 额外验证：父设备释放时，仍活着的虚拟设备会被自动带走 ----
        //
        // 上面的主虚拟设备是我们主动释放的，验证不到「父设备 Dispose 触发
        // 子虚拟设备 Dispose」这条路径。这里再造一个探针虚拟设备 + 一个资源，
        // 然后直接释放父设备，观察探针是否被自动回收。
        VirtualGPUDevice? probe = null;
        try
        {
            if (real != null)
            {
                probe = new VirtualGPUDevice(real, "SimpleGame.Probe");
                probe.ResourceFactory.CreateTexture(
                    new TextureCreateInfo
                    {
                        Width = 1,
                        Height = 1,
                        ArrayLayers = 1,
                        MipLevels = 1,
                        Format = PixelFormat.R8G8B8A8UNorm,
                        Usage = TextureUsage.Sampled,
                    }
                );

                int trackedBefore = probe.TrackedResourceCount;

                real.Dispose();

                Log.Debug(
                    $"[VirtualGPU test] parent-driven cleanup: trackedBefore={trackedBefore}, "
                        + $"probeDisposed={probe.IsDisposed}, trackedAfter={probe.TrackedResourceCount}"
                );
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[VirtualGPU test] parent-driven cleanup probe failed: {ex}");
            real?.Dispose();
        }
        finally
        {
            if (probe is { IsDisposed: false })
                probe.Dispose();

            RealDevice = null;
            Virtual = null;
        }
    }
}
