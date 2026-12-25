using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 的提交 fence 包装：给后端 fence 套一层「设备代次」。
/// <para>
/// fence 属于某一次提交、不能跨设备迁移，因此切换后旧设备上的 fence 一律视为已完成
/// （切换前已经 <c>WaitForIdle</c> 排空过，所以这是事实而不是猜测）：
/// 之后对它的 <see cref="IsSignaled"/> / <see cref="Wait"/> 直接返回，<see cref="Dispose"/>
/// 不再碰已经销毁的旧后端对象。
/// </para>
/// <para>
/// <b>退役时顺手释放后端 fence</b>：切换时旧设备还活着（还没 Dispose），此时把它们
/// 逐个释放掉 —— 否则这些 SDL3 GPUFence 会留到 <c>SDL_DestroyGPUDevice</c> 才被处理，
/// 而带着未释放的 fence 销毁设备会让 SDL3 崩在原生层（139）。
/// </para>
/// </summary>
internal sealed class VGpuFence : IGraphicsFence
{
    private readonly FenceEpoch epoch;
    private IGraphicsFence inner;

    internal VGpuFence(IGraphicsFence inner, FenceEpoch epoch)
    {
        this.inner = inner;
        this.epoch = epoch;
        epoch.Track(this);
    }

    public bool IsSignaled
    {
        get
        {
            if (epoch.Retired)
                return true;

            var f = Volatile.Read(ref inner);
            return f == null || f.IsSignaled;
        }
    }

    public void Wait()
    {
        if (epoch.Retired)
            return;

        Volatile.Read(ref inner)?.Wait();
    }

    public void Dispose()
    {
        epoch.Untrack(this);

        var f = Interlocked.Exchange(ref inner, null);
        if (f == null || epoch.Retired)
            return;

        f.Dispose();
    }

    /// <summary>设备代次退役时调用：释放后端 fence（旧设备此刻仍然活着）。</summary>
    internal void ReleaseInner()
    {
        var f = Interlocked.Exchange(ref inner, null);
        if (f == null)
            return;

        try
        {
            f.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"[VGpuFence] backend fence dispose failed on retire: {ex.Message}");
        }
    }

    /// <summary>一个设备代次：切换提交时把旧代标记退役并释放其 fence。</summary>
    internal sealed class FenceEpoch
    {
        private readonly Lock gate = new();
        private readonly List<VGpuFence> live = [];
        private int retired;

        public bool Retired => Volatile.Read(ref retired) != 0;

        internal void Track(VGpuFence fence)
        {
            lock (gate)
            {
                if (retired == 0)
                {
                    live.Add(fence);
                    return;
                }
            }

            // 已经退役：新 fence 不该出现（提交发生在旧设备上），直接放掉。
            fence.ReleaseInner();
        }

        internal void Untrack(VGpuFence fence)
        {
            lock (gate)
                live.Remove(fence);
        }

        /// <summary>退役：之后所有 fence 视为已完成，并把后端 fence 逐个释放（旧设备须仍存活）。</summary>
        internal void Retire()
        {
            VGpuFence[] snapshot;

            lock (gate)
            {
                if (Interlocked.Exchange(ref retired, 1) != 0)
                    return;

                snapshot = [.. live];
                live.Clear();
            }

            foreach (var fence in snapshot)
                fence.ReleaseInner();
        }
    }
}
