using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 资源布局壳。</summary>
public sealed class VGpuResourceLayout : IResourceLayout, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuResourceLayout(
        IResourceLayout inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.ResourceLayout, this, inner, table, rebuild);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    private IResourceLayout Inner => (IResourceLayout)entry.Resolve();

    public string Name => Inner.Name;

    public ReadOnlySpan<ResourceLayoutElement> Elements => Inner.Elements;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
