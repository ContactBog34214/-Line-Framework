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

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private IResourceSet Inner => (IResourceSet)entry.Resolve();

    public string Name => Inner.Name;

    public IResourceLayout Layout => layoutShell ?? Inner.Layout;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
