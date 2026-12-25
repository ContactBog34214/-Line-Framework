using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 采样器壳。</summary>
public sealed class VGpuSampler : ISampler, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuSampler(ISampler inner, VGpuResourceTable table) =>
        entry = new VGpuResourceEntry(VGpuResourceKind.Sampler, this, inner, table);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    public string Name => ((ISampler)entry.Resolve()).Name;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
