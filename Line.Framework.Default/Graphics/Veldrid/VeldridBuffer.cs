using Line.Framework.Graphics;
using Veldrid;
using BufferUsage = Line.Framework.Graphics.BufferUsage;

namespace Line.Framework.Default.Graphics.Veldrid;

public sealed class VeldridBuffer : IDeviceBuffer
{
    private readonly global::Veldrid.GraphicsDevice dev;
    internal readonly DeviceBuffer buffer;
    public ulong SizeInBytes => buffer.SizeInBytes;

    public BufferUsage Usage { get; }

    public string Name => buffer.Name;

    internal VeldridBuffer(DeviceBuffer bf, BufferUsage usage, global::Veldrid.GraphicsDevice gd)
    {
        buffer = bf;
        Usage = usage;
        dev = gd;
    }

    public void Dispose()
    {
        buffer?.Dispose();
    }

    public void Update(ulong offset, ReadOnlySpan<byte> source)
    {
        ulong end = offset + (ulong)source.Length;
        if (end > SizeInBytes)
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                $"Update range [{offset}, {end}) exceeds buffer size ({SizeInBytes})."
            );
        dev.UpdateBuffer(buffer, (uint)offset, source);
    }

    public void Read(ulong offset, Span<byte> destination)
    {
        if (destination.Length == 0)
            return;

        ulong end = offset + (ulong)destination.Length;
        if (end > SizeInBytes)
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                $"Read range [{offset}, {end}) exceeds buffer size ({SizeInBytes})."
            );

        // Veldrid 的 Map 只能用在 Staging 资源上，先划一段 staging 拷过去再读。
        //
        // <b>Vulkan 的 vkCmdCopyBuffer 要求 offset 与 size 都是 4 字节的倍数</b>：
        // 调用方给的区间可能是任意字节对齐的（例如读一个 byte 切片），
        // 所以向 staging 拷一个「按 4 对齐、包含目标区间」的整段，
        // 再从 staging 里剪出请求的那一段。
        ulong alignedStart = offset & ~3UL;
        ulong alignedEnd = (end + 3UL) & ~3UL;
        if (alignedEnd > SizeInBytes)
            alignedEnd = (SizeInBytes + 3UL) & ~3UL;
        uint copySize = (uint)(alignedEnd - alignedStart);
        uint lead = (uint)(offset - alignedStart);

        var stagingDesc = new global::Veldrid.BufferDescription(
            copySize,
            global::Veldrid.BufferUsage.Staging
        );
        using var staging = dev.ResourceFactory.CreateBuffer(stagingDesc);
        using var cmd = dev.ResourceFactory.CreateCommandList();
        cmd.Begin();
        cmd.CopyBuffer(buffer, (uint)alignedStart, staging, 0, copySize);
        cmd.End();
        dev.SubmitCommands(cmd);
        dev.WaitForIdle();

        var mapped = dev.Map(staging, global::Veldrid.MapMode.Read);
        try
        {
            unsafe
            {
                byte* src = (byte*)mapped.Data + lead;
                fixed (byte* dst = destination)
                {
                    System.Buffer.MemoryCopy(src, dst, destination.Length, destination.Length);
                }
            }
        }
        finally
        {
            dev.Unmap(staging);
        }
    }
}

public partial class VeldridConverter
{
    public static global::Veldrid.BufferUsage ConvertBufferUsage(BufferUsage usage)
    {
        global::Veldrid.BufferUsage result = 0;

        if ((usage & BufferUsage.Vertex) != 0)
            result |= global::Veldrid.BufferUsage.VertexBuffer;

        if ((usage & BufferUsage.Index) != 0)
            result |= global::Veldrid.BufferUsage.IndexBuffer;

        if ((usage & BufferUsage.Indirect) != 0)
            result |= global::Veldrid.BufferUsage.IndirectBuffer;

        if ((usage & BufferUsage.StorageWrite) != 0)
            result |= global::Veldrid.BufferUsage.StructuredBufferReadWrite;
        else if ((usage & BufferUsage.StorageRead) != 0)
            result |= global::Veldrid.BufferUsage.StructuredBufferReadOnly;

        // 必须映射：UniformBuffer 布局元素在绑定时会校验这个标志，
        // 缺了就是「缓冲创建成功、CreateResourceSet 报错」。
        if ((usage & BufferUsage.Uniform) != 0)
            result |= global::Veldrid.BufferUsage.UniformBuffer;

        if ((usage & BufferUsage.Dynamic) != 0)
            result |= global::Veldrid.BufferUsage.Dynamic;

        return result;
    }

    public static BufferUsage ConvertBufferUsage(global::Veldrid.BufferUsage usage)
    {
        BufferUsage result = 0;

        if ((usage & global::Veldrid.BufferUsage.VertexBuffer) != 0)
            result |= BufferUsage.Vertex;

        if ((usage & global::Veldrid.BufferUsage.IndexBuffer) != 0)
            result |= BufferUsage.Index;

        if ((usage & global::Veldrid.BufferUsage.IndirectBuffer) != 0)
            result |= BufferUsage.Indirect;

        if ((usage & global::Veldrid.BufferUsage.StructuredBufferReadWrite) != 0)
        {
            result |= BufferUsage.StorageRead;
            result |= BufferUsage.StorageWrite;
        }
        else if ((usage & global::Veldrid.BufferUsage.StructuredBufferReadOnly) != 0)
        {
            result |= BufferUsage.StorageRead;
        }

        if ((usage & global::Veldrid.BufferUsage.UniformBuffer) != 0)
            result |= BufferUsage.Uniform;

        if ((usage & global::Veldrid.BufferUsage.Dynamic) != 0)
            result |= BufferUsage.Dynamic;

        return result;
    }
}

public partial class VeldridResourceFactory
{
    public IDeviceBuffer CreateBuffer(BufferCreateInfo createInfo)
    {
        if (createInfo.SizeInBytes > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(createInfo));
        var buffer = dev.ResourceFactory.CreateBuffer(
            new()
            {
                SizeInBytes = (uint)createInfo.SizeInBytes,
                StructureByteStride = createInfo.StructureByteStride,
                Usage = VeldridConverter.ConvertBufferUsage(createInfo.Usage),
            }
        );
        try
        {
            return new VeldridBuffer(buffer, createInfo.Usage, dev);
        }
        catch
        {
            buffer?.Dispose();
            throw;
        }
    }
}
