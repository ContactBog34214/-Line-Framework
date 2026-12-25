using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 管线壳。</summary>
public sealed class VGpuPipeline : IPipeline, IVGpuResource
{
    private readonly VGpuResourceEntry entry;
    private readonly IResourceLayout[] layoutShells;

    internal VGpuPipeline(
        IPipeline inner,
        IResourceLayout[] layoutShells,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    )
    {
        this.layoutShells = layoutShells;
        entry = new VGpuResourceEntry(VGpuResourceKind.Pipeline, this, inner, table, rebuild);
    }

    VGpuResourceEntry IVGpuResource.Entry => entry;

    private IPipeline Inner => (IPipeline)entry.Resolve();

    public string Name => Inner.Name;
    public PipelineType Type => Inner.Type;
    public OutputFormatDescription Outputs => Inner.Outputs;

    public IResourceLayout[] ResourceLayouts =>
        layoutShells is { Length: > 0 } ? layoutShells : Inner.ResourceLayouts;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
