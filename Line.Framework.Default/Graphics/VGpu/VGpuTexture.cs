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
    ) => Inner.Update(source, x, y, z, width, height, depth, mipLevel, arrayLayer);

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
