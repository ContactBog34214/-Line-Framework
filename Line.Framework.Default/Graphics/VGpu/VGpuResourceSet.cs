using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 资源集壳。</summary>
public sealed class VGpuResourceSet : IResourceSet, IVGpuResource
{
    private readonly VGpuResourceEntry entry;
    private readonly IResourceLayout layoutShell;

    internal VGpuResourceSet(
        IResourceSet inner,
        IResourceLayout layoutShell,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    )
    {
        this.layoutShell = layoutShell;
        entry = new VGpuResourceEntry(VGpuResourceKind.ResourceSet, this, inner, table, rebuild);
    }

    VGpuResourceEntry IVGpuResource.Entry => entry;

    private IResourceSet Inner => (IResourceSet)entry.Resolve();

    public string Name => Inner.Name;

    public IResourceLayout Layout => layoutShell ?? Inner.Layout;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
