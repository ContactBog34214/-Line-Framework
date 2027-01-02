using Line.Framework.Graphics;
using TedToolkit.Annotations.Const;

namespace Line.Framework.Default.Graphics.Veldrid;

public sealed class VeldridTexture : ITexture
{
    private readonly global::Veldrid.GraphicsDevice dev;
    internal readonly global::Veldrid.Texture texture;
    public uint Width => texture.Width;

    public uint Height => texture.Height;

    public uint ArrayLayers => texture.ArrayLayers;

    public uint MipLevels => texture.MipLevels;

    public uint Depth => texture.Depth;

    public TextureType Type { get; }

    public PixelFormat Format { get; }

    public SampleCount SampleCount { get; }

    public TextureUsage Usage { get; }

    public string Name => texture.Name;

    /// <summary>
    /// 是否拥有底层纹理。
    /// <para>
    /// 交换链的纹理（含其深度附件）由驱动轮转，<b>绝不能由本对象释放</b>。
    /// 这类「只包装、不拥有」的实例必须传 <paramref name="owns"/>=false，
    /// 否则调用方一旦 Dispose 就会破坏交换链。
    /// </para>
    /// </summary>
    private readonly bool owns;

    internal VeldridTexture(
        global::Veldrid.Texture source,
        global::Veldrid.GraphicsDevice gd,
        bool owns = true
    )
    {
        dev = gd;
        texture = source;
        this.owns = owns;
        Type = VeldridConverter.ConvertTextureType(source.Type);
        Format = VeldridConverter.ConvertPixelFormat(source.Format);
        SampleCount = VeldridConverter.ConvertSampleCount(source.SampleCount);
        Usage = VeldridConverter.ConvertTextureUsage(source.Usage);
    }

    public void Dispose()
    {
        if (owns)
            texture?.Dispose();
    }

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
        // 目标区域的上界必须按「该 mip 层」的尺寸算，不是基础层。
        // 用基础层尺寸校验 mip1 的数据会判定为「长度不足」（mip1 只有 1/4 大）。
        uint mipW = MipmapGenerator.GetMipDimension(Width, mipLevel);
        uint mipH = MipmapGenerator.GetMipDimension(Height, mipLevel);
        uint mipD = MipmapGenerator.GetMipDimension(Depth, mipLevel);

        if (!width.HasValue)
            width = (int)mipW - x;
        if (!height.HasValue)
            height = (int)mipH - y;
        if (!depth.HasValue)
            depth = (int)mipD - z;
        (int w, int h, int d) textureSize = new(width.Value, height.Value, depth.Value);
        (int x, int y, int z) pos = new(x, y, z);
        (int x, int y, int z) r = new(
            pos.x + textureSize.w,
            pos.y + textureSize.h,
            pos.z + textureSize.d
        );
        if (x < 0 || y < 0 || z < 0)
            throw new ArgumentOutOfRangeException(
                "Position",
                $"{(x < 0 ? x.ToString() : "OK")},{(y < 0 ? y.ToString() : "OK")},{(z < 0 ? z.ToString() : "OK")}"
            );
        if (r.x > mipW || r.y > mipH || r.z > mipD)
            throw new ArgumentOutOfRangeException(
                "TextureSize",
                $"{(r.x > mipW ? r.x.ToString() : "OK")},{(r.y > mipH ? r.y.ToString() : "OK")},"
                    + $"{(r.z > mipD ? r.z.ToString() : "OK")} exceeds mip{mipLevel} "
                    + $"{mipW}x{mipH}x{mipD}"
            );
        if (textureSize.w <= 0 || textureSize.h <= 0 || textureSize.d <= 0)
            throw new ArgumentOutOfRangeException(
                "TextureSize",
                $"{(textureSize.w <= 0 ? textureSize.w.ToString() : "OK")},{(textureSize.h <= 0 ? textureSize.h.ToString() : "OK")},{(textureSize.d <= 0 ? textureSize.d.ToString() : "OK")}"
            );

        ulong size = Format.GetByteSize(
            (uint)textureSize.w,
            (uint)textureSize.h,
            (uint)textureSize.d
        );
        if (size != (ulong)source.Length)
            throw new ArgumentException(
                $"Data length {source.Length} does not match {textureSize.w}x{textureSize.h}"
                    + $" @ {Format.GetBytesPerPixel()}B/texel = {size} bytes.",
                nameof(source)
            );
        dev.UpdateTexture(
            texture,
            source,
            (uint)x,
            (uint)y,
            (uint)z,
            (uint)textureSize.w,
            (uint)textureSize.h,
            (uint)textureSize.d,
            mipLevel,
            arrayLayer
        );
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
    )
    {
        // 区域归一化与校验与 Update 完全一致（互为逆操作）。
        uint mipW = MipmapGenerator.GetMipDimension(Width, mipLevel);
        uint mipH = MipmapGenerator.GetMipDimension(Height, mipLevel);
        uint mipD = MipmapGenerator.GetMipDimension(Depth, mipLevel);

        if (!width.HasValue)
            width = (int)mipW - x;
        if (!height.HasValue)
            height = (int)mipH - y;
        if (!depth.HasValue)
            depth = (int)mipD - z;
        (int w, int h, int d) size = new(width.Value, height.Value, depth.Value);

        if (x < 0 || y < 0 || z < 0)
            throw new ArgumentOutOfRangeException(
                "Position",
                $"{(x < 0 ? x.ToString() : "OK")},{(y < 0 ? y.ToString() : "OK")},{(z < 0 ? z.ToString() : "OK")}"
            );
        if (x + size.w > mipW || y + size.h > mipH || z + size.d > mipD)
            throw new ArgumentOutOfRangeException(
                "TextureSize",
                $"{x + size.w},{y + size.h},{z + size.d} exceeds mip{mipLevel} "
                    + $"{mipW}x{mipH}x{mipD}"
            );
        if (size.w <= 0 || size.h <= 0 || size.d <= 0)
            throw new ArgumentOutOfRangeException(
                "TextureSize",
                $"{size.w},{size.h},{size.d} must be positive."
            );

        ulong expected = Format.GetByteSize((uint)size.w, (uint)size.h, (uint)size.d);
        if (expected != (ulong)destination.Length)
            throw new ArgumentException(
                $"Destination length {destination.Length} does not match "
                    + $"{size.w}x{size.h}x{size.d} @ {Format.GetBytesPerPixel()}B/texel = {expected} bytes.",
                nameof(destination)
            );

        // Veldrid 的 Map 只能用在 Staging 资源上，且 Staging 不能与其他用途共存，
        // 因此先建一张同格式的 staging 纹理，把子区域拷过去再逐行读出。
        // 这也是为什么读回对调用方必须是阻塞的：拉一次拷贝命令并等到它完成。
        var stagingDesc = new global::Veldrid.TextureDescription(
            (uint)size.w,
            (uint)size.h,
            (uint)size.d,
            1,
            1,
            texture.Format,
            global::Veldrid.TextureUsage.Staging,
            texture.Type
        );
        using var staging = dev.ResourceFactory.CreateTexture(stagingDesc);
        using var cmd = dev.ResourceFactory.CreateCommandList();
        cmd.Begin();
        cmd.CopyTexture(
            texture,
            (uint)x,
            (uint)y,
            (uint)z,
            mipLevel,
            arrayLayer,
            staging,
            0,
            0,
            0,
            0,
            0,
            (uint)size.w,
            (uint)size.h,
            (uint)size.d,
            1
        );
        cmd.End();
        dev.SubmitCommands(cmd);
        // Read 的契约就是「包含此前提交到本设备的工作」，直接打空管线。
        dev.WaitForIdle();

        var mapped = dev.Map(staging, global::Veldrid.MapMode.Read);
        try
        {
            int bpp = Format.GetBytesPerPixel();
            int rowBytes = size.w * bpp;
            ulong rowPitch = mapped.RowPitch;
            // 2D 纹理的 DepthPitch 可能为 0；staging 的高度是区域高度 size.h。
            ulong depthPitch =
                mapped.DepthPitch != 0 ? mapped.DepthPitch : rowPitch * (ulong)size.h;

            unsafe
            {
                byte* srcBase = (byte*)mapped.Data;
                fixed (byte* dstBase = destination)
                {
                    for (int zz = 0; zz < size.d; zz++)
                    {
                        // 拷贝已经把区域摆到了 staging 的 (0,0,0)，
                        // 不能再叠加源偏移 x/y/z，否则会跳过行、甚至读越界。
                        byte* srcSlice = srcBase + (ulong)zz * depthPitch;
                        byte* dstSlice = dstBase + (ulong)zz * (ulong)size.h * (ulong)rowBytes;
                        for (int yy = 0; yy < size.h; yy++)
                        {
                            System.Buffer.MemoryCopy(
                                srcSlice + (ulong)yy * rowPitch,
                                dstSlice + (ulong)yy * (ulong)rowBytes,
                                rowBytes,
                                rowBytes
                            );
                        }
                    }
                }
            }
        }
        finally
        {
            dev.Unmap(staging);
        }
    }
}

public partial class VeldridResourceFactory
{
    public ITexture CreateTexture(TextureCreateInfo createInfo)
    {
        var texture = dev.ResourceFactory.CreateTexture(
            VeldridConverter.ConvertTextureDescription(createInfo)
        );
        try
        {
            return new VeldridTexture(texture, dev);
        }
        catch
        {
            texture?.Dispose();
            throw;
        }
    }
}

public partial class VeldridConverter
{
    public static global::Veldrid.TextureDescription ConvertTextureDescription(
        [Const(ConstDepth.DEPTH1_OR_GREATER)] TextureCreateInfo createInfo
    )
    {
        if (createInfo.Width == 0)
            throw new ArgumentException(
                "Texture width must be non-zero. TextureCreateInfo is a plain struct, "
                    + "so forgetting to set Width leaves it at 0.",
                nameof(createInfo)
            );

        // TextureCreateInfo 是纯 struct，未赋值的字段都是 0，
        // 而 Veldrid 要求 Width / Height / Depth / ArrayLayers / MipLevels 全部 >= 1
        // （否则抛 "Width, Height, and Depth must be non-zero"）。
        // 这里把「0 = 未指定」统一归一化为 1，调用方只需关心真正想改的字段。
        //
        // TextureType 同理：枚举从 Texture1D = 1 起、没有 0 值，
        // 未赋值时按最常见情形取 Texture2D。
        var type = createInfo.Type == 0 ? TextureType.Texture2D : createInfo.Type;

        return new()
        {
            ArrayLayers = createInfo.ArrayLayers == 0 ? 1u : createInfo.ArrayLayers,
            Depth = createInfo.Depth == 0 ? 1u : createInfo.Depth,
            Format = ConvertPixelFormat(createInfo.Format),
            Height = createInfo.Height == 0 ? 1u : createInfo.Height,
            MipLevels = createInfo.MipLevels == 0 ? 1u : createInfo.MipLevels,
            SampleCount = ConvertSampleCount(createInfo.SampleCount),
            Type = ConvertTextureType(type),
            Usage = ConvertTextureUsage(createInfo.Usage),
            Width = createInfo.Width,
        };
    }

    public static TextureCreateInfo ConvertTextureDescription(
        global::Veldrid.TextureDescription des
    )
    {
        return new()
        {
            ArrayLayers = des.ArrayLayers,
            Depth = des.Depth,
            Format = ConvertPixelFormat(des.Format),
            Height = des.Height,
            MipLevels = des.MipLevels,
            SampleCount = ConvertSampleCount(des.SampleCount),
            Type = ConvertTextureType(des.Type),
            Usage = ConvertTextureUsage(des.Usage),
            Width = des.Width,
        };
    }

    /// <summary>
    /// 抽象层纹理类型 → Veldrid 纹理类型。
    /// <para>
    /// <b>数组类型要降维映射</b>：<c>Veldrid.TextureType</c> 只有
    /// 1D / 2D / 3D 三个取值，没有数组类型 —— 数组层数由
    /// <see cref="TextureCreateInfo.ArrayLayers"/> 单独表达。
    /// 因此 <c>Texture2DArray</c> 要映射成 <c>Texture2D</c> 而不是抛异常，
    /// 否则同一份 TextureCreateInfo 在 SDL3 上能建、在 Veldrid 上建不了。
    /// </para>
    /// </summary>
    public static global::Veldrid.TextureType ConvertTextureType(TextureType type)
    {
        return type switch
        {
            // 一维（含一维数组）
            TextureType.Texture1D or TextureType.Texture1DArray =>
                global::Veldrid.TextureType.Texture1D,

            // 二维（含二维数组）
            TextureType.Texture2D or TextureType.Texture2DArray =>
                global::Veldrid.TextureType.Texture2D,

            TextureType.Texture3D => global::Veldrid.TextureType.Texture3D,

            // 立方体在 Veldrid 4.9 的 TextureType 里没有对应值，
            // 且球面寻址语义无法用普通 2D 表达，这里保持明确拒绝。
            _ => throw new NotSupportedException($"Unsupported texture type: {type}"),
        };
    }

    /// <summary>
    /// Veldrid 纹理类型 → 抽象层纹理类型。
    /// <para>
    /// 只有维度信息可还原；是否为数组要看实际的 <c>ArrayLayers</c>，
    /// 因此这里一律返回非数组类型（<see cref="TextureType.Texture2D"/> 等）。
    /// </para>
    /// </summary>
    public static TextureType ConvertTextureType(global::Veldrid.TextureType type)
    {
        return type switch
        {
            global::Veldrid.TextureType.Texture1D => TextureType.Texture1D,

            global::Veldrid.TextureType.Texture2D => TextureType.Texture2D,

            global::Veldrid.TextureType.Texture3D => TextureType.Texture3D,

            _ => throw new NotSupportedException($"Unsupported Veldrid texture type: {type}"),
        };
    }

    public static global::Veldrid.TextureUsage ConvertTextureUsage(TextureUsage usage)
    {
        global::Veldrid.TextureUsage result = 0;

        if ((usage & TextureUsage.Sampled) != 0)
            result |= global::Veldrid.TextureUsage.Sampled;

        if ((usage & TextureUsage.ColorTarget) != 0)
            result |= global::Veldrid.TextureUsage.RenderTarget;

        if ((usage & TextureUsage.DepthStencilTarget) != 0)
            result |= global::Veldrid.TextureUsage.DepthStencil;

        if ((usage & TextureUsage.StorageRead) != 0 || (usage & TextureUsage.StorageWrite) != 0)
            result |= global::Veldrid.TextureUsage.Storage;

        return result;
    }

    public static TextureUsage ConvertTextureUsage(global::Veldrid.TextureUsage usage)
    {
        TextureUsage result = 0;

        if ((usage & global::Veldrid.TextureUsage.Sampled) != 0)
            result |= TextureUsage.Sampled;

        if ((usage & global::Veldrid.TextureUsage.RenderTarget) != 0)
            result |= TextureUsage.ColorTarget;

        if ((usage & global::Veldrid.TextureUsage.DepthStencil) != 0)
            result |= TextureUsage.DepthStencilTarget;

        if ((usage & global::Veldrid.TextureUsage.Storage) != 0)
        {
            result |= TextureUsage.StorageRead;
            result |= TextureUsage.StorageWrite;
        }

        return result;
    }
}
