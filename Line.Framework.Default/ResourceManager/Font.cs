using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.UI.Text;
using SkiaSharp;
using HBBuffer = HarfBuzzSharp.Buffer;
using HBFont = HarfBuzzSharp.Font;

namespace Line.Framework.Resource.Graphic;

/// <summary>
/// 字体资源：HarfBuzz 负责整形，Skia 负责字形光栅化。
/// <para>
/// HarfBuzz 给出 glyph id / 位置 / cluster，Skia 按 glyph id 渲染。
/// 两边最终都使用 OpenType glyph id，因此可以一一对应。
/// </para>
/// </summary>
public sealed class Font : ITextFont, IDisposable
{
    private static readonly Tag[] ColorTables =
    [
        new Tag('C', 'B', 'D', 'T'),
        new Tag('C', 'B', 'L', 'C'),
        new Tag('C', 'O', 'L', 'R'),
        new Tag('s', 'b', 'i', 'x'),
        new Tag('S', 'V', 'G', ' '),
    ];

    private readonly IGraphicsDevice dev;
    private readonly IResourceLayout layout;
    private readonly RFont.DataPool pool;

    private readonly SKData skData;
    private readonly Blob blob;
    private readonly Face face;
    private readonly HBFont hbFont;
    private readonly HBBuffer hbBuffer = new();
    private readonly SKTypeface typeface;
    private readonly int unitsPerEm;
    private readonly bool hasColorTables;

    private readonly object gate = new();
    private readonly ConcurrentDictionary<(int GlyphId, int Size), FontTexture> textureCache = [];
    private readonly ConcurrentDictionary<(int GlyphId, int Size), GlyphBounds> boundsCache = [];
    private readonly ConcurrentDictionary<int, SKFontMetrics> metricCache = [];

    private float spaceWidth = 0.25f;
    private bool disposed;

    internal Font(
        IGraphicsDevice device,
        Stream stream,
        RFont.DataPool dataPool,
        IResourceLayout resourceLayout
    )
    {
        dev = device;
        layout = resourceLayout;
        pool = dataPool;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] data = ms.ToArray();

        // 不能把托管 byte[] / Stream 直接交给 HarfBuzz：GC 压缩会移动数组，
        // HarfBuzz 持有的原始指针随即悬空（表现为下一次 cmap 查找段错误）。
        // 用 Duplicate 复制到 HarfBuzz 自己的内存。
        IntPtr fontPtr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, fontPtr, data.Length);
            blob = new Blob(fontPtr, data.Length, MemoryMode.Duplicate);
        }
        finally
        {
            Marshal.FreeHGlobal(fontPtr);
        }

        face = new Face(blob, 0);
        hbFont = new HBFont(face);
        unitsPerEm = Math.Max(1, face.UnitsPerEm);

        skData = SKData.CreateCopy(data);
        typeface = SKTypeface.FromData(skData);
        FamilyName = typeface.FamilyName ?? string.Empty;

        hasColorTables = face.Tables.Any(t => ColorTables.Contains(t));

        lock (gate)
        {
            hbFont.SetScale(unitsPerEm, unitsPerEm);
            if (hbFont.TryGetNominalGlyph(' ', out uint spaceGlyph))
            {
                float advance = hbFont.GetHorizontalGlyphAdvance(spaceGlyph);
                if (advance > 0 && float.IsFinite(advance))
                    spaceWidth = advance / unitsPerEm;
            }
        }
    }

    /// <summary>字体家族名（用于 UI 的 FontId 解析）。</summary>
    public string FamilyName { get; }

    public List<char> NullChar => pool.NullChar;

    public float SpaceWidth
    {
        get => spaceWidth;
        set => spaceWidth = value;
    }

    public float GetAscender(float pixelSize) => -Metrics(pixelSize).Ascent;

    public float GetDescender(float pixelSize) => -Metrics(pixelSize).Descent;

    public float GetLineHeight(float pixelSize)
    {
        var m = Metrics(pixelSize);
        return m.Descent - m.Ascent + m.Leading;
    }

    private SKFontMetrics Metrics(float pixelSize)
    {
        int size = Math.Max(1, (int)MathF.Ceiling(pixelSize));
        return metricCache.GetOrAdd(
            size,
            s =>
            {
                using var font = new SKFont(typeface, s);
                return font.Metrics;
            }
        );
    }

    public bool HasGlyph(int codepoint)
    {
        lock (gate)
        {
            bool ok = hbFont.TryGetNominalGlyph((uint)codepoint, out uint glyph) && glyph != 0;
            return ok;
        }
    }

    public bool HasColorGlyphs => hasColorTables;

    /// <summary>
    /// 无方向整形重载：保留旧的自动方向行为（由 HarfBuzz GuessSegmentProperties 猜测），
    /// 旧调用方（如 Wrap 的宽度估算）处理 RTL 文本时不会退化成按 LTR 整形。
    /// 双向排版请使用带 <c>rightToLeft</c> 的重载显式指定方向。
    /// </summary>
    public void Shape(string text, int start, int length, float pixelSize, List<ShapedGlyph> glyphs) =>
        ShapeCore(text, start, length, pixelSize, null, glyphs);

    public void Shape(
        string text,
        int start,
        int length,
        float pixelSize,
        bool rightToLeft,
        List<ShapedGlyph> glyphs
    ) => ShapeCore(text, start, length, pixelSize, rightToLeft, glyphs);

    private void ShapeCore(
        string text,
        int start,
        int length,
        float pixelSize,
        bool? rightToLeft,
        List<ShapedGlyph> glyphs
    )
    {
        glyphs.Clear();
        if (string.IsNullOrEmpty(text) || length <= 0 || start < 0 || start >= text.Length)
            return;

        length = Math.Min(length, text.Length - start);
        float scale = MathF.Max(pixelSize, 1f);
        int hbScale = Math.Max(1, (int)MathF.Round(scale * 64f));

        lock (gate)
        {
            hbBuffer.ClearContents();
            hbBuffer.AddUtf16(text, start, length);
            hbBuffer.GuessSegmentProperties();
            // 显式方向：双向文本的每个 run 由排版器按 bidi 级别指定方向，
            // 不能只靠 GuessSegmentProperties（它按整段猜，混排时会把 run 猜反）。
            // 无方向重载（rightToLeft == null）保持旧行为：沿用 GuessSegmentProperties 的自动方向。
            if (rightToLeft.HasValue)
                hbBuffer.Direction = rightToLeft.Value ? Direction.RightToLeft : Direction.LeftToRight;
            hbFont.SetScale(hbScale, hbScale);
            hbFont.Shape(hbBuffer);

            var infos = hbBuffer.GlyphInfos;
            var positions = hbBuffer.GlyphPositions;

            for (int i = 0; i < infos.Length; i++)
            {
                var info = infos[i];
                var pos = positions[i];

                glyphs.Add(
                    new ShapedGlyph(
                        (int)info.Codepoint,
                        (int)info.Cluster,
                        pos.XAdvance / 64f,
                        pos.XOffset / 64f,
                        // HarfBuzz 的 y 轴向上，UI 的 y 轴向下。
                        -pos.YOffset / 64f
                    )
                );
            }
        }
    }

    public GlyphBounds GetGlyphBounds(int glyphId, float pixelSize)
    {
        int rasterSize = Math.Max(1, (int)MathF.Ceiling(pixelSize));
        var key = (glyphId, rasterSize);

        if (boundsCache.TryGetValue(key, out var cached))
            return cached;

        if (!TryGetGlyphRect(glyphId, rasterSize, out var rect))
        {
            var empty = new GlyphBounds(0, 0, 0, 0, true);
            boundsCache.TryAdd(key, empty);
            return empty;
        }

        float scale = pixelSize / rasterSize;
        var bounds = new GlyphBounds(
            rect.Left * scale,
            rect.Top * scale,
            rect.Width * scale,
            rect.Height * scale
        );

        boundsCache.TryAdd(key, bounds);
        return bounds;
    }

    private bool TryGetGlyphRect(int glyphId, int rasterSize, out SKRect rect)
    {
        rect = default;

        if (glyphId <= 0 || glyphId > ushort.MaxValue)
            return false;

        using var skFont = new SKFont(typeface, rasterSize)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
            EmbeddedBitmaps = true,
        };

        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };

        ushort glyph = (ushort)glyphId;
        SKRect[] bounds;
        try
        {
            skFont.GetGlyphWidths(new ReadOnlySpan<ushort>(in glyph), out bounds, paint);
        }
        catch
        {
            return false;
        }

        if (bounds == null || bounds.Length == 0)
            return false;

        rect = bounds[0];
        return rect.Width > 0 && rect.Height > 0;
    }

    public FontTexture GetGlyphTexture(int glyphId, float pixelSize)
    {
        int rasterSize = Math.Max(1, (int)MathF.Ceiling(pixelSize));
        var key = (glyphId, rasterSize);

        if (textureCache.TryGetValue(key, out var cached))
            return cached;

        lock (gate)
        {
            if (textureCache.TryGetValue(key, out cached))
                return cached;

            var built = BuildGlyphTexture(glyphId, rasterSize, pixelSize);
            if (!textureCache.TryAdd(key, built))
            {
                built.Dispose();
                return textureCache[key];
            }

            return built;
        }
    }

    private FontTexture BuildGlyphTexture(int glyphId, int rasterSize, float requestedSize)
    {
        if (glyphId <= 0 || glyphId > ushort.MaxValue)
            return EmptyGlyph(rasterSize, requestedSize);

        if (!TryGetGlyphRect(glyphId, rasterSize, out var rect))
            return EmptyGlyph(rasterSize, requestedSize);

        using var skFont = new SKFont(typeface, rasterSize)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
            EmbeddedBitmaps = true,
        };

        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };

        ushort glyph = (ushort)glyphId;
        int width = Math.Max(0, (int)MathF.Ceiling(rect.Width));
        int height = Math.Max(0, (int)MathF.Ceiling(rect.Height));

        if (width == 0 || height == 0)
            return EmptyGlyph(rasterSize, requestedSize, rect.Left, rect.Top);

        using var surface = SKSurface.Create(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul)
        );

        if (surface == null)
            return EmptyGlyph(rasterSize, requestedSize, rect.Left, rect.Top);

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using (var builder = new SKTextBlobBuilder())
        {
            var run = builder.AllocatePositionedRun(skFont, 1);
            run.Glyphs[0] = glyph;
            run.Positions[0] = new SKPoint(-rect.Left, -rect.Top);

            using var textBlob = builder.Build();
            canvas.DrawText(textBlob, 0, 0, paint);
        }

        using var image = surface.Snapshot();
        using var pixmap = image.PeekPixels();
        if (pixmap == null)
            return EmptyGlyph(rasterSize, requestedSize, rect.Left, rect.Top);

        byte[] pixels = CopyPixels(pixmap, width, height);

        // 有彩色表（CBDT/COLR/sbix/SVG）的字体按彩色字形处理。
        // 不能只按 RGB 是否有色差判断：黑白 emoji（旗帜、符号）会漏判。
        bool isColor = hasColorTables && HasColorPixels(pixels, width, height);

        var texture = CreateTexture(pixels, width, height);
        var resourceSet = dev.ResourceFactory.CreateResourceSet(
            new() { Layout = layout, Texture = texture }
        );

        return new FontTexture
        {
            Texture = texture,
            ResourceSet = resourceSet,
            Width = (uint)width,
            Height = (uint)height,
            BearingX = rect.Left,
            BearingY = rect.Top,
            FontSize = rasterSize,
            RequestedSize = requestedSize,
            Scale = 1f,
            IsColor = isColor,
        };
    }

    private static byte[] CopyPixels(SKPixmap pixmap, int width, int height)
    {
        var source = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;
        int needed = width * 4;

        var result = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int src = y * rowBytes;
            int dst = y * needed;
            source.Slice(src, needed).CopyTo(result.AsSpan(dst, needed));
        }

        return result;
    }

    private static bool HasColorPixels(byte[] pixels, int width, int height)
    {
        // 单色字形是用白色 paint 渲染的：RGB 恒为 255，只有 alpha 变化。
        // 彩色字形（含黑/白 emoji）会出现非白色像素或色差。
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int p = i * 4;
            if (pixels[p + 3] == 0)
                continue;

            byte r = pixels[p];
            byte g = pixels[p + 1];
            byte b = pixels[p + 2];

            if (r != g || g != b || r != 255 || g != 255 || b != 255)
                return true;
        }

        return false;
    }

    private FontTexture EmptyGlyph(
        int rasterSize,
        float requestedSize,
        float bearingX = 0,
        float bearingY = 0
    ) =>
        new()
        {
            Texture = null,
            ResourceSet = null,
            Width = 0,
            Height = 0,
            BearingX = bearingX,
            BearingY = bearingY,
            FontSize = rasterSize,
            RequestedSize = requestedSize,
            Scale = 1f,
        };

    private ITexture CreateTexture(byte[] pixels, int width, int height)
    {
        ITexture texture = dev.ResourceFactory.CreateTexture(
            new()
            {
                Width = (uint)width,
                Height = (uint)height,
                ArrayLayers = 1,
                MipLevels = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
            }
        );

        texture.Update(pixels, 0, 0, 0, width, height, 1, 0, 0);
        return texture;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;

        foreach (var item in textureCache)
            item.Value?.Dispose();
        textureCache.Clear();

        hbBuffer.Dispose();
        hbFont.Dispose();
        face.Dispose();
        blob.Dispose();
        typeface.Dispose();
        skData.Dispose();
    }
}

public sealed class RFont : IResource
{
    private Font font;
    private readonly DataPool pool = new();
    private readonly IResourceLayout layout;
    private readonly byte[] fontData;
    private readonly IGraphicsDevice dev;
    private bool disposed;

    public RFont(IGraphicsDevice gd, IResourceLayout rl, Stream stream)
    {
        dev = gd;
        layout = rl;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        fontData = ms.ToArray();
    }

    internal sealed class DataPool
    {
        public uint size = 24;

        public List<char> NullChar = [' ', '\n', '\r', '\t'];

        public float SpaceWidth = 0.25f;
    }

    public bool IsLoaded => font != null;

    /// <summary>字体永远不参与自动回收：重解析代价远高于常驻显存。</summary>
    public bool CanBeFree { get; private set; } = false;

    public object GetHandle() => font;

    public Task Load()
    {
        if (IsLoaded)
            return Task.CompletedTask;

        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var ms = new MemoryStream(fontData);
        font = new Font(dev, ms, pool, layout);

        Log.Debug(
            $"[RFont] font parsed: {clock.Elapsed.TotalMilliseconds:0.#}ms, "
                + $"data {fontData.Length / 1024}KB"
        );

        return Task.CompletedTask;
    }

    public Task Release()
    {
        if (!IsLoaded)
            return Task.CompletedTask;

        font?.Dispose();
        font = null;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        Release().GetAwaiter().GetResult();
        disposed = true;
    }
}

public sealed class TFont : ResourceType
{
    private readonly IGraphicsDevice gd;
    private readonly IResourceLayout rl;

    public TFont(IGraphicsDevice dev, IResourceLayout l)
    {
        gd = dev;
        rl = l;
    }

    public override Task<IResource> Create(Stream stream) =>
        Task.FromResult<IResource>(new RFont(gd, rl, stream));
}
