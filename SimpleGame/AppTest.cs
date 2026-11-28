using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Tests;
using Line.Framework.Graphics;
using Line.Framework.IO;

namespace SimpleGame
{
    /// <summary>
    /// 模块化 App 的端到端验证入口。
    /// <para>
    /// 验证链：模块装配 → 服务/组查找 → 线程调度 → 三角形渲染 → 呈现。
    /// 全程不碰 UI 与合成器，失败时能立刻定位到是哪一层。
    /// </para>
    /// </summary>
    public class AppTest
    {
        public Application app;

        public async Task Main(string[] args)
        {
            Log.EnableFileLog(false);
            Log.EnableConsole(true);
            Log.SetMinLevel(LogLevel.Debug);
            Log.Info("App Test");

            // autoRun: true —— 用 Application 自建的专用循环线程。
            //
            // **整个应用都在一条线程上**：Application 会记住这条「应用线程」，
            // 之后所有 AddModule / RemoveModule（也就是模块的 Init / Dispose，
            // 里面会建窗口、建 GPU 设备、传纹理）都由它投递到该线程执行。
            //
            // 这条约束是 SDL3 的硬要求：GPU API 与视频子系统都要求
            // 「所有调用同一条线程」。违反时**不抛托管异常**，而是直接写坏
            // glibc 堆 —— `corrupted size vs. prev_size` / `double free`
            // / SIGABRT(134)，或者交换链里出现未初始化的颜色块。
            // 曾经就因为循环用 async + await Task.Delay（续体漂到线程池）、
            // 而模块在主线程 Init，两边不同线程而炸了整整两轮。
            //
            // 与之配套：不要再调 AttachToEntry，否则会有两条驱动路径。
            app = new(autoRun: true) { Name = "App Test", AppModules = [] };

            // ---- 1. 窗口：具体后端由派生模块决定，注册在 WindowModule 组下 ----
            var window = new SDL3WindowModule(
                new()
                {
                    Title = "App Test",
                    Width = 1280,
                    Height = 720,
                    Flags = WindowFlags.Resizable | WindowFlags.MouseFocus | WindowFlags.InputFocus,
                }
            );

            // ---- 2. 图形设备：同样按组注册，消费方只认 GPUModule ----
            var gpu = new SDL3GPUModule { Backend = GraphicBackend.Vulkan };

            // ---- 3. 渲染器：tick 挂到渲染线程上 ----
            // FramePerSecond = 0 表示不限速（交给 vsync / GPU 自然节奏）；
            // ContinueWhenSwap = false → 交换阻塞，画面最稳，先验这条路径。
            var triangle = new TriangleTestModule
            {
                FramePerSecond = 240,
                ContinueWhenSwap = false,
            };

            app.AddModule(window);
            app.AddModule(gpu);
            app.AddModule(triangle);
            VerifyModules();

            // 事件泵已由 WindowModule 自己的节拍线程负责（Pump + 分发），
            // 这里不再需要 BeforeProcess 手动泵 —— 两处都泵不会出问题
            // （Sdl3EventPump 内部有 1ms 节流），但会让「谁在驱动事件」变得含糊。

            // ---- 主循环：只负责检查退出 ----
            // 渲染与更新由 Application 自己的 RunThread 驱动，这里不参与。
            // Task.Delay 之后续体在调用方线程（Entry 的主线程）上恢复。
            while (true)
            {
                await Task.Delay(10);

                if (!app.TryGetModule<WindowModule>(out var w) || !w.Inited)
                    continue;

                if (!(w.Window?.Exists ?? false))
                    break;
            }

            app.Dispose();
        }

        /// <summary>
        /// 装配后的自检：确认「按组取模块」「按接口取服务」两条路都通。
        /// <para>
        /// 这几条断言的价值在于：<c>Group</c> 机制出错时不会抛异常，
        /// 只会在后续某处变成 NullReferenceException —— 那时已经很难回溯到装配阶段了。
        /// 所以在这里主动检查一次。
        /// </para>
        /// </summary>
        private void VerifyModules()
        {
            // 按组取：SDL3GPUModule 注册时用的键是 typeof(GPUModule)
            if (!app.TryGetModule<GPUModule>(out var gpuModule) || !gpuModule.Inited)
            {
                Log.Error("[verify] GPUModule group lookup failed -- Group mechanism broken.");
                return;
            }

            Log.Info(
                $"[verify] GPU group hit: {gpuModule.GetType().Name}, "
                    + $"Device={gpuModule.Device?.Name ?? "<null>"}, "
                    + $"Swapchain={(gpuModule.MainSwapchain != null ? "ok" : "<null>")}"
            );

            // 按具体类型取：走 TryGetModule 的「扫一遍真实类型」回退分支
            if (!app.TryGetModule<SDL3GPUModule>(out var concrete))
                Log.Error("[verify] concrete-type lookup SDL3GPUModule failed -- fallback broken.");
            else if (!ReferenceEquals(concrete, gpuModule))
                Log.Error("[verify] group lookup and concrete lookup returned different instances.");

            // 窗口组同理
            if (app.TryGetModule<WindowModule>(out var windowModule))
                Log.Info(
                    $"[verify] window group hit: {windowModule.GetType().Name}, "
                        + $"Exists={windowModule.Window?.Exists ?? false}"
                );

            // 渲染器组
            if (app.TryGetModule<RendererModule>(out var renderer))
                Log.Info(
                    $"[verify] renderer group hit: {renderer.GetType().Name}, "
                        + $"Pipeline={(renderer.Pipeline != null ? "ok" : "<null>")}, "
                        + $"WhiteTexture={(renderer.WhiteTexture != null ? "ok" : "<null>")}"
                );

            // 线程：渲染器的 tick 应该已挂到 GPUModule 的渲染线程上
            if (!app.TryGetModule<TriangleTestModule>(out var triangle))
            {
                Log.Error("[verify] TriangleTestModule is not mounted.");
            }
            else if (triangle.RenderThread == null)
            {
                Log.Error("[verify] TriangleTestModule has no render thread -- GPUModule not ready?");
            }
            else
            {
                Log.Info(
                    $"[verify] render thread running: id={triangle.RenderThread.ThreadId}, "
                        + $"Interval={triangle.RenderThread.Interval.TotalMilliseconds:0.##}ms"
                );
            }
        }
    }
}
