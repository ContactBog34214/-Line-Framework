using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 渲染目标壳。
/// <para>
/// 由已有纹理创建时，<see cref="ColorTextures"/> / <see cref="DepthTexture"/>
/// 返回调用方当初给的那几个壳；按格式创建（纹理由目标自己拥有）时，
/// 直接转发后端返回的纹理。
/// </para>
/// </summary>
public sealed class VGpuRenderTarget : IRenderTarget, IVGpuResource
{
    private readonly VGpuResourceEntry entry;
    private readonly ITexture[] colorShells;
    private readonly ITexture depthShell;

    internal VGpuRenderTarget(
        IRenderTarget inner,
        ITexture[] colorShells,
        ITexture depthShell,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object> rebuild = null
    )
    {
        this.colorShells = colorShells;
        this.depthShell = depthShell;
        entry = new VGpuResourceEntry(VGpuResourceKind.RenderTarget, this, inner, table, rebuild);
    }

    VGpuResourceEntry IVGpuResource.Entry => entry;

    private IRenderTarget Inner => (IRenderTarget)entry.Resolve();

    public string Name => Inner.Name;
    public uint Width => Inner.Width;
    public uint Height => Inner.Height;
    public OutputFormatDescription OutputFormat => Inner.OutputFormat;

    public IReadOnlyList<ITexture> ColorTextures =>
        colorShells is { Length: > 0 } ? colorShells : Inner.ColorTextures;

    public ITexture DepthTexture => depthShell ?? Inner.DepthTexture;

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
