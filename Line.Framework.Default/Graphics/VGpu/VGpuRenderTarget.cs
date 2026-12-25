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
    private readonly ITexture[] ownedShells;

    internal VGpuRenderTarget(
        IRenderTarget inner,
        ITexture[] colorShells,
        ITexture depthShell,
        ITexture[] ownedShells,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    )
    {
        this.colorShells = colorShells;
        this.depthShell = depthShell;
        this.ownedShells = ownedShells;
        entry = new VGpuResourceEntry(VGpuResourceKind.RenderTarget, this, inner, table, rebuild);
    }

    /// <summary>本目标拥有（随目标一起释放）的纹理壳；没有则为 null。</summary>
    internal ITexture[] OwnedShells => ownedShells;

    /// <summary>颜色附件的壳（可能是调用方给的，也可能是自己建的）。</summary>
    internal ITexture[] ColorShells => colorShells;

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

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

        // 「释放目标即释放纹理」：按格式创建时纹理由本目标拥有。
        if (ownedShells is { Length: > 0 })
        {
            foreach (var t in ownedShells)
                t?.Dispose();
        }
    }
}
