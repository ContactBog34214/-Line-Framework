using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 着色器壳。</summary>
public sealed class VGpuShader : IShader, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuShader(
        IShader inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null,
        Action prewarm = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.Shader, this, inner, table, rebuild, prewarm);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private IShader Inner => (IShader)entry.Resolve();

    public string Name => Inner.Name;
    public string EntryPoint => Inner.EntryPoint;
    public ShaderStage Stage => Inner.Stage;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
