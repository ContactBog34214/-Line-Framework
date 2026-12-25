using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 命令列表壳：所有绑定/绘制调用都先拆壳，再转发给后端命令列表。
/// </summary>
public sealed class VGpuCommandList : ICommandList, IVGpuResource
{
    private readonly VGpuResourceEntry entry;

    internal VGpuCommandList(
        ICommandList inner,
        VGpuResourceTable table,
        Func<IGraphicsDevice, object, object> rebuild = null
    ) => entry = new VGpuResourceEntry(VGpuResourceKind.CommandList, this, inner, table, rebuild);

    VGpuResourceEntry IVGpuResource.Entry => entry;

    /// <summary>资源表里的唯一标识（配合 <see cref="VGpuResourceTable.TryGet{T}"/> 使用）。</summary>
    public long Id => entry.Id;

    private ICommandList Inner => (ICommandList)entry.Resolve();

    public string Name => Inner.Name;

    public bool Working
    {
        get => Inner.Working;
        set => Inner.Working = value;
    }

    public IDisposable Record() => Inner.Record();

    public void SetRenderTarget(IRenderTarget renderTarget) =>
        Inner.SetRenderTarget(VGpuUnwrap.Res(renderTarget));

    public void ClearColorTarget(uint index, RgbaFloat color) =>
        Inner.ClearColorTarget(index, color);

    public void ClearDepthTarget(float depth = 1f) => Inner.ClearDepthTarget(depth);

    public void SetPipeline(IPipeline pipeline) => Inner.SetPipeline(VGpuUnwrap.Res(pipeline));

    public void SetVertexBuffer(uint slot, IDeviceBuffer buffer) =>
        Inner.SetVertexBuffer(slot, VGpuUnwrap.Res(buffer));

    public void SetIndexBuffer(IDeviceBuffer buffer, IndexFormat format, int offset = 0) =>
        Inner.SetIndexBuffer(VGpuUnwrap.Res(buffer), format, offset);

    public void SetGraphicsResourceSet(uint slot, IResourceSet resourceSet) =>
        Inner.SetGraphicsResourceSet(slot, VGpuUnwrap.Res(resourceSet));

    public void Draw(uint vertexCount, uint instanceCount, uint vertexStart, uint instanceStart) =>
        Inner.Draw(vertexCount, instanceCount, vertexStart, instanceStart);

    public void DrawIndexed(
        uint indexCount,
        uint instanceCount,
        uint indexStart,
        int vertexOffset,
        uint instanceStart
    ) => Inner.DrawIndexed(indexCount, instanceCount, indexStart, vertexOffset, instanceStart);

    public void SetViewport(
        float x,
        float y,
        float width,
        float height,
        float minDepth = 0f,
        float maxDepth = 1f
    ) => Inner.SetViewport(x, y, width, height, minDepth, maxDepth);

    public void SetScissorRect(uint index, uint x, uint y, uint width, uint height) =>
        Inner.SetScissorRect(index, x, y, width, height);

    public void Dispose()
    {
        if (entry.Release() is IDisposable inner)
            inner.Dispose();
    }
}
