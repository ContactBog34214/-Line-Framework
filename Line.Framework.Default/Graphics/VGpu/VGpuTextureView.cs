using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 纹理视图壳。</summary>
public sealed class VGpuTextureView : ITextureView, IVGpuResource
{
    private readonly VGpuResourceEntry entry;
    private readonly ITexture targetShell;

    internal VGpuTextureView(
        ITextureView inner,
        ITexture targetShell,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    )
    {
        this.targetShell = targetShell;
        entry = new VGpuResourceEntry(VGpuResourceKind.TextureView, this, inner, table, rebuild);
    }

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private ITextureView Inner => (ITextureView)entry.Resolve();

    public string Name => Inner.Name;

    public ITexture TargetTexture => targetShell ?? Inner.TargetTexture;

    public uint BaseMipLevel => Inner.BaseMipLevel;
    public uint MipLevels => Inner.MipLevels;
    public uint BaseArrayLayer => Inner.BaseArrayLayer;
    public uint ArrayLayers => Inner.ArrayLayers;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
