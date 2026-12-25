using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>VGPU 缓冲壳。</summary>
public sealed class VGpuBuffer : IDeviceBuffer, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuBuffer(
        IDeviceBuffer inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.Buffer, this, inner, table, rebuild);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private IDeviceBuffer Inner => (IDeviceBuffer)entry.Resolve();

    public string Name => Inner.Name;
    public ulong SizeInBytes => Inner.SizeInBytes;
    public BufferUsage Usage => Inner.Usage;

    public void Update(ulong offset, ReadOnlySpan<byte> source)
    {
        Inner.Update(offset, source);

        // 切换窗口内：这次更新同样要补到新设备上（见 VGpuTexture.Update）。
        if (entry.Owner is { IsSwitching: true })
        {
            var copy = source.ToArray();
            entry.ApplyPendingOp(h => ((IDeviceBuffer)h).Update(offset, copy));
        }
    }

    public void Read(ulong offset, Span<byte> destination) => Inner.Read(offset, destination);

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
