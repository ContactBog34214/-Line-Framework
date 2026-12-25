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
/// </summary>
internal sealed class VGpuFence : IGraphicsFence
{
    private readonly FenceEpoch epoch;
    private IGraphicsFence inner;

    internal VGpuFence(IGraphicsFence inner, FenceEpoch epoch)
    {
        this.inner = inner;
        this.epoch = epoch;
    }

    /// <summary>一个设备代次：切换提交时把旧代标记退役。</summary>
    internal sealed class FenceEpoch
    {
        private int retired;

        public bool Retired => Volatile.Read(ref retired) != 0;

        internal void Retire() => Volatile.Write(ref retired, 1);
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
        var f = Interlocked.Exchange(ref inner, null);
        if (f == null || epoch.Retired)
            return;

        f.Dispose();
    }
}
