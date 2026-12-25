using Line.Framework;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.Graphics.SDL3;
using Line.Framework.Default.Graphics.Veldrid;
using Line.Framework.Default.Graphics.VGpu;
using Line.Framework.Graphics;

namespace SimpleGame;

/// <summary>
/// VGPU 测试模块（<c>--vgpu</c> 启用）：把后端设备包进
/// <see cref="VGraphicsDevice"/>，并支持运行中在 SDL3 GPU 与 Veldrid
/// 两个后端之间切换（默认以 SDL3 启动；界面右上角有切换按钮）。
/// <para>
/// 切换走 <see cref="VGraphicsDevice.Switch"/>：按依赖顺序把资源表里所有可迁移资源
/// 重建到目标设备（纹理/缓冲经读回拷内容），完成后 <c>Current</c> 换成目标、旧设备被释放。
/// </para>
/// </summary>
public sealed class VGraphicsGPUModule : GPUModule
{
    /// <summary>对外暴露的 VGraphicsDevice；<see cref="GPUModule.Device"/> 就是它。</summary>
    public VGraphicsDevice? VDevice { get; private set; }

    private int onSdl3;

    /// <summary>当前后端是否是 SDL3（否则是 Veldrid）。</summary>
    public bool OnSDL3 => Volatile.Read(ref onSdl3) != 0;

    private SwapchainCreateInfo? swapchainInfo;
    private int switching;
    private int pendingToSdl3;

    // 两个后端设备只创建一次，来回切换时复用（避免反复创建/销毁 Vulkan 实例 ——
    // NVIDIA 驱动在多实例反复创建/销毁时会崩在原生层）。
    private IGraphicsDevice? sdl3Device;
    private IGraphicsDevice? veldridDevice;

    protected override IGraphicsDevice CreateDevice(
        SwapchainCreateInfo? info,
        out ISwapchain swapchain
    )
    {
        swapchainInfo = info;
        Volatile.Write(ref onSdl3, 1);

        IGraphicsDevice real = CreateBackend(sdl3: true, info, out var rawSwapchain);
        var v = new VGraphicsDevice(real, "SimpleGame.VGraphicsDevice");
        VDevice = v;

        // 切换是异步的（分段迁移，交接完成才触发 Switched）。
        v.Switched += _ =>
        {
            bool sdl3Now = Volatile.Read(ref pendingToSdl3) != 0;
            Volatile.Write(ref onSdl3, sdl3Now ? 1 : 0);
            Log.Info(
                $"[VGpu test] switched to {(sdl3Now ? "SDL3" : "Veldrid")} "
                    + $"(tracked resources: {v.Resources.Count})"
            );
        };
        v.SwitchFailed += ex => Log.Error($"[VGpu test] switch failed: {ex}");

        // 把设备创建时顺手建出的交换链包成壳（切换时按描述在目标上重建）。
        swapchain = rawSwapchain != null ? v.AdoptSwapchain(rawSwapchain, info!.Value) : null!;

        // 预创建另一个后端设备（Veldrid 建 Vulkan 设备 + 交换链要 100ms 以上）：
        // 第一次切到它时不再在帧里卡这一下。
        if (info is { } preInfo)
        {
            veldridDevice = new VeldridDevice(Backend, preInfo, out var initialSwapchain);
            (initialSwapchain as IDisposable)?.Dispose();
        }


        Log.Debug(
            $"[VGpu test] started on SDL3: device='{v.Name}', "
                + $"swapchain={(rawSwapchain != null ? "ok" : "none")}"
        );

        return v;
    }

    /// <summary>
    /// 请求在 SDL3 / Veldrid 之间切换（可以从任意线程调；实际切换在 GPU 线程上跑）。
    /// </summary>
    /// <param name="toSdl3"><c>true</c> 切到 SDL3；<c>false</c> 切到 Veldrid。</param>
    public void RequestSwitchTo(bool toSdl3)
    {
        if (VDevice is null or { IsDisposed: true })
            return;

        if (Interlocked.Exchange(ref switching, 1) != 0)
        {
            Log.Debug("[VGpu test] switch already in progress; request ignored.");
            return;
        }

        OnGpuThread(
            () =>
            {
                try
                {
                    if (OnSDL3 == toSdl3)
                    {
                        Log.Debug($"[VGpu test] already on {(toSdl3 ? "SDL3" : "Veldrid")}.");
                        return;
                    }

                    Log.Info($"[VGpu test] switching to {(toSdl3 ? "SDL3" : "Veldrid")} ...");

                    if (VDevice.IsSwitching)
                    {
                        Log.Debug("[VGpu test] a switch is still in progress; request ignored.");
                        return;
                    }

                    var target = CreateBackend(toSdl3, swapchainInfo, out var targetSwapchain);
                    Volatile.Write(ref pendingToSdl3, toSdl3 ? 1 : 0);

                    // 异步：只登记目标并开迁移队列，之后每帧片段推进；交接完成时触发 Switched。
                    VDevice.Switch(target, targetSwapchain);
                }
                catch (Exception ex)
                {
                    Log.Error($"[VGpu test] switch failed: {ex}");
                }
                finally
                {
                    Volatile.Write(ref switching, 0);
                }
            },
            "vgpu switch"
        );
    }

    /// <summary>请求在 SDL3 / Veldrid 之间来回切换（测试钩子用）。</summary>
    public void RequestToggle() => RequestSwitchTo(!OnSDL3);

    private IGraphicsDevice CreateBackend(
        bool sdl3,
        SwapchainCreateInfo? info,
        out ISwapchain swapchain
    )
    {
        if (sdl3)
        {
            if (sdl3Device == null)
            {
                if (info is { } i)
                    return sdl3Device = new SDL3Device(Backend, i, out swapchain);

                swapchain = null!;
                return sdl3Device = new SDL3Device(Backend);
            }

            // 复用已有设备：只按描述新建一条交换链。
            swapchain = info is { } ci ? sdl3Device.ResourceFactory.CreateSwapchain(ci) : null!;
            return sdl3Device;
        }

        if (veldridDevice == null)
        {
            if (info is { } v)
                return veldridDevice = new VeldridDevice(Backend, v, out swapchain);

            swapchain = null!;
            return veldridDevice = new VeldridDevice(Backend);
        }

        swapchain = info is { } vci ? veldridDevice.ResourceFactory.CreateSwapchain(vci) : null!;
        return veldridDevice;
    }
}
