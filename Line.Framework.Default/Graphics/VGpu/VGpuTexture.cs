using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 纹理壳：只持有条目，所有成员都转发到条目当前解析出的后端纹理。
/// <para>
/// 壳的身份跨设备切换不变；调用方不需要（也不能）知道背后是哪张显卡的对象。
/// </para>
/// </summary>
public sealed class VGpuTexture : ITexture, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuTexture(
        ITexture inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.Texture, this, inner, table, rebuild);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private ITexture Inner => (ITexture)entry.Resolve();

    public string Name => Inner.Name;
    public uint Width => Inner.Width;
    public uint Height => Inner.Height;
    public uint ArrayLayers => Inner.ArrayLayers;
    public uint MipLevels => Inner.MipLevels;
    public uint Depth => Inner.Depth;
    public TextureType Type => Inner.Type;
    public PixelFormat Format => Inner.Format;
    public SampleCount SampleCount => Inner.SampleCount;
    public TextureUsage Usage => Inner.Usage;

    public void Update(
        ReadOnlySpan<byte> source,
        int x = 0,
        int y = 0,
        int z = 0,
        int? width = null,
        int? height = null,
        int? depth = null,
        uint mipLevel = 0,
        uint arrayLayer = 0
    )
    {
        // 旧设备（当前设备）照常更新 —— 切换窗口内渲染仍落在旧设备上。
        Inner.Update(source, x, y, z, width, height, depth, mipLevel, arrayLayer);

        // 切换窗口内：把这次更新也补到新设备上。资源还没迁完就排队（迁完立刻补放），
        // 已迁完则直接写新后端 —— 新设备的数据必须和交接时的旧设备一致。
        if (entry.Owner is { IsSwitching: true })
        {
            var copy = source.ToArray();
            entry.ApplyPendingOp(
                h => ((ITexture)h).Update(copy, x, y, z, width, height, depth, mipLevel, arrayLayer)
            );
        }
    }

    public void Read(
        Span<byte> destination,
        int x = 0,
        int y = 0,
        int z = 0,
        int? width = null,
        int? height = null,
        int? depth = null,
        uint mipLevel = 0,
        uint arrayLayer = 0
    ) => Inner.Read(destination, x, y, z, width, height, depth, mipLevel, arrayLayer);

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
