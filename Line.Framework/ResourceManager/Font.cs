using System.Collections.Concurrent;
using System.Drawing;
using Line.Framework.Graphics;

namespace Line.Framework.Resource.Graphic;

internal sealed class FontBackend : IDisposable
{
    private readonly IGraphicsDevice _gd;
    private LunarLabsFonts.Font _font;
    private readonly object _lock = new();
    private bool _disposed;

    public FontBackend(Stream fontStream, IGraphicsDevice graphicsDevice)
    {
        _gd = graphicsDevice ?? throw new ArgumentNullException(nameof(graphicsDevice));

        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var ms = new MemoryStream();
        fontStream.CopyTo(ms);

        long copyMs = clock.ElapsedMilliseconds;

        _font = new LunarLabsFonts.Font(ms.ToArray(), null);

        // 拆分「拷贝字节」与「解析 TTF」两段：前者是纯 IO，后者进解析器。
        // 这个日志配合 RFont.Load 的总耗时，能直接指出慢在哪一层。
        Log.Debug(
            $"[FontBackend] constructed: copy {copyMs}ms + parse "
                + $"{clock.ElapsedMilliseconds - copyMs}ms, "
                + $"data {ms.Length / 1024}KB"
        );
    }

    public float GetGlyphAdvance(char c, float pixelSize)
    {
        pixelSize = MathF.Max(pixelSize, 1f);

        ThrowIfDisposed();

        float scale = _font.ScaleInPixels(pixelSize);

        _font.GetCodepointHMetrics(c, out int advanceWidth, out _);

        return advanceWidth * scale;
    }

    public bool HasGlyph(char c)
    {
        ThrowIfDisposed();

        return _font.HasGlyph(c);
    }

    public FontMetrics GetFontMetrics(float pixelSize)
    {
        pixelSize = MathF.Max(pixelSize, 1f);

        ThrowIfDisposed();

        float scale = _font.ScaleInPixels(pixelSize);

        _font.GetFontVMetrics(out int ascent, out int descent, out int lineGap);

        return new FontMetrics
        {
            Scale = scale,

            Ascender = ascent * scale,

            Descender = descent * scale,

            LineHeight = (ascent - descent + lineGap) * scale,
        };
    }

    public GlyphBuildResult BuildGlyph(char c, float pixelSize)
    {
        pixelSize = MathF.Max(pixelSize, 1f);

        float scale;

        lock (_lock)
        {
            ThrowIfDisposed();

            scale = _font.ScaleInPixels(pixelSize);
        }

        var bitmap = _font
            .RenderGlyph(c, scale, Color.White, Color.Transparent)
            .GetAwaiter()
            .GetResult();

        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new GlyphBuildResult { Scale = scale };
        }

        var metrics = _font.GetGlyphMetrics(c, scale, scale, 0, 0).GetAwaiter().GetResult();

        _font.GetCodepointHMetrics(c, out int advanceWidth, out _);

        return new GlyphBuildResult
        {
            Width = (uint)bitmap.Width,
            Height = (uint)bitmap.Height,

            Pixels = bitmap.Pixels,

            Advance = advanceWidth * scale,

            BearingX = metrics.Bounds.X,

            BearingY = metrics.Bounds.Y,

            Scale = scale,
        };
    }

    public ITexture CreateTexture(GlyphBuildResult glyph)
    {
        if (glyph.Width == 0 || glyph.Height == 0)
        {
            return CreateEmptyTexture();
        }

        ThrowIfDisposed();

        ITexture texture = _gd.ResourceFactory.CreateTexture(
            new()
            {
                Width = glyph.Width,
                Height = glyph.Height,
                ArrayLayers = 1,
                MipLevels = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
            }
        );

        texture.Update(glyph.Pixels, 0, 0, 0, (int)glyph.Width, (int)glyph.Height, 1, 0, 0);

        return texture;
    }

    private ITexture CreateEmptyTexture()
    {
        var texture = _gd.ResourceFactory.CreateTexture(
            new()
            {
                Width = 1,
                Height = 1,
                ArrayLayers = 1,
                MipLevels = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
            }
        );

        byte[] data = [0, 0, 0, 0];

        texture.Update(data, 0, 0, 0, 1, 1, 1, 0, 0);

        return texture;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed || _font == null)
            throw new ObjectDisposedException(nameof(FontBackend));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _font = null;
            _disposed = true;
        }
    }
}

internal readonly struct FontMetrics
{
    public float Scale { get; init; }

    public float Ascender { get; init; }

    public float Descender { get; init; }

    public float LineHeight { get; init; }
}

internal sealed class GlyphBuildResult
{
    public uint Width { get; init; }

    public uint Height { get; init; }

    public byte[] Pixels { get; init; }

    public float Advance { get; init; }

    public float BearingX { get; init; }

    public float BearingY { get; init; }

    public float Scale { get; init; }
}

// ---------- 以下类保持不变（已正确适配）----------
public sealed class RFont : IResource
{
    Font font;
    DataPool pool = new();
    IResourceLayout Layout;
    byte[] _fontData;
    IGraphicsDevice dev;
    bool _disposed = false;

    public RFont(IGraphicsDevice gd, IResourceLayout rl, Stream stream)
    {
        dev = gd;
        Layout = rl;

        using (var ms = new MemoryStream())
        {
            stream.CopyTo(ms);
            _fontData = ms.ToArray();
        }
    }

    internal class DataPool
    {
        public uint size = 24;

        public List<char> NullChar = [' ', '\n', '\r', '\t'];

        public float SpaceWidth = 0.25f;
    }

    public bool IsLoaded => font != null;

    /// <summary>
    /// <b>字体永远不参与自动回收</b>（恒为 <c>false</c>）。
    /// <para>
    /// 理由：重载代价是「重新解析整个 TTF + 重建全部已用字形纹理」，
    /// CJK 字体几十秒级；而留在显存里的只有几 MB。自动回收在这里
    /// 是纯亏 —— 之前那个「取一次字体跑 111 秒」就是它造成的。
    /// </para>
    /// <para>
    /// <c>protected set</c> 保留是为了让派生/后续实现能按需放开，
    /// 但默认值不给改的理由：改了就得自己承担重解析的代价。
    /// </para>
    /// </summary>
    public bool CanBeFree { get; protected set; } = false;

    public object GetHandle() => font;

    private CancellationTokenSource tokenSource = new();

    public async Task Load()
    {
        if (IsLoaded)
            return;

        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var ms = new MemoryStream(_fontData);

        tokenSource?.TryReset();

        font = new Font(dev, ms, pool, Layout, tokenSource.Token);

        // 正常情况下这是「解析 TTF 索引」的耗时：应该十几到几百毫秒。
        // 若这里报出几十秒，说明问题在解析器本身（例如 SVG 表遍历失控），
        // 而不是「资源被反复释放」。
        Log.Debug(
            $"[RFont] font parsed: {clock.Elapsed.TotalMilliseconds:0.#}ms, "
                + $"data {_fontData.Length / 1024}KB"
        );
    }

    public async Task Release()
    {
        if (!IsLoaded)
            return;

        if (tokenSource != null)
            await tokenSource.CancelAsync();

        font?.Dispose();
        font = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Release().GetAwaiter().GetResult();

        _disposed = true;

        tokenSource?.Dispose();
    }
}

public sealed class TFont : ResourceType
{
    IGraphicsDevice gd;
    IResourceLayout rl;

    public override async Task<IResource> Create(Stream stream)
    {
        return new RFont(gd, rl, stream);
    }

    public TFont(IGraphicsDevice dev, IResourceLayout l)
    {
        gd = dev;
        rl = l;
    }
}

public sealed class Font : IDisposable
{
    private readonly FontBackend backend;
    private readonly RFont.DataPool p;

    private readonly IGraphicsDevice Dev;
    private readonly IResourceLayout Layout;

    private readonly ConcurrentDictionary<(char Char, int Size), FontTexture> TextureCache = new();

    private bool _disposed;

    public List<char> NullChar => p.NullChar;

    public float SpaceWidth
    {
        get => p.SpaceWidth;
        set => p.SpaceWidth = value;
    }

    internal Font(
        IGraphicsDevice dev,
        Stream stream,
        RFont.DataPool pool,
        IResourceLayout layout,
        CancellationToken token
    )
    {
        Dev = dev;
        Layout = layout;
        p = pool;

        backend = new FontBackend(stream, dev);

        // <b>不再起 BuildThread</b>。原来那套是「请求入队 → 后台线程轮询构建 →
        // 调用方每 2ms 轮询等结果」，有三个问题：
        //   1. 后台线程在做 <c>CreateTexture</c> / <c>CreateResourceSet</c> ——
        //      那是 GPU 调用，SDL3 要求与渲染同线程，属于静默写坏堆的那类错误；
        //   2. 每个字形至少要等一轮 2ms 轮询，一屏文字就是几十次；
        //   3. 释放字体时要 Join 线程，加载时又要新建线程，反复抖动。
        // 现在改为「缺哪个字形就在调用方线程上同步建」——调用方（合成阶段）
        // 本来就在应用线程上，GPU 调用合法，且没有轮询延迟。
        _ = token;
    }

    private static int GetRasterSize(float size)
    {
        return Math.Max(1, (int)MathF.Ceiling(size));
    }

    public float GetAscender(float pixelSize)
    {
        return backend.GetFontMetrics(pixelSize).Ascender;
    }

    public float GetDescender(float pixelSize)
    {
        return backend.GetFontMetrics(pixelSize).Descender;
    }

    public float GetLineHeight(float pixelSize)
    {
        return backend.GetFontMetrics(pixelSize).LineHeight;
    }

    public float GetGlyphAdvance(char c, float pixelSize)
    {
        return backend.GetGlyphAdvance(c, pixelSize);
    }

    /// <summary>
    /// 确保某字形的纹理已就绪。<b>同步</b>构建，必须在应用线程上调用。
    /// </summary>
    public void CreateCharTexture(char c, float size)
    {
        if (_disposed)
            return;

        if (NullChar.Contains(c))
            return;

        int rasterSize = GetRasterSize(size);

        if (TextureCache.ContainsKey((c, rasterSize)))
            return;

        BuildGlyph(c, rasterSize);
    }

    public bool HasGlyph(char c) => backend.HasGlyph(c);

    public bool HasCache(char c, float size)
    {
        int rasterSize = GetRasterSize(size);

        return TextureCache.ContainsKey((c, rasterSize));
    }

    public Task<FontTexture> GetFontTexture(char c, float size)
    {
        size = MathF.Max(size, 1f);

        if (_disposed)
            return Task.FromResult<FontTexture>(null);

        if (NullChar.Contains(c))
        {
            uint width = c == ' ' ? (uint)MathF.Max(size * SpaceWidth, 1f) : 0;

            return Task.FromResult(
                new FontTexture
                {
                    Texture = null,
                    ResourceSet = null,

                    Width = width,
                    Height = (uint)MathF.Ceiling(size),

                    Advance = width,

                    BearingX = 0,
                    BearingY = 0,

                    FontSize = size,

                    Scale = 1f,
                }
            );
        }

        int rasterSize = GetRasterSize(size);

        var key = (c, rasterSize);

        if (TextureCache.TryGetValue(key, out var cached))
        {
            cached.RequestedSize = size;
            cached.Scale = size / rasterSize;

            return Task.FromResult(cached);
        }

        CreateCharTexture(c, size);

        // 同步构建完成后再查一次：CreateCharTexture 现在自己就把字形建好了。
        if (TextureCache.TryGetValue((c, rasterSize), out var built))
        {
            built.RequestedSize = size;
            built.Scale = size / rasterSize;
            return Task.FromResult(built);
        }

        return Task.FromResult<FontTexture>(null);
    }

    private void BuildGlyph(char c, int rasterSize)
    {
        var key = (c, rasterSize);

        if (TextureCache.ContainsKey(key))
            return;

        // 注意这里：
        // bitmap 真正以整数 rasterSize 生成。
        var glyph = backend.BuildGlyph(c, rasterSize);

        if (glyph == null)
            return;

        if (glyph.Width == 0 || glyph.Height == 0)
        {
            TextureCache.TryAdd(
                key,
                new FontTexture
                {
                    Texture = null,
                    ResourceSet = null,

                    Width = 0,
                    Height = 0,

                    Advance = 0,
                    BearingX = 0,
                    BearingY = 0,

                    FontSize = rasterSize,
                    RequestedSize = rasterSize,
                    Scale = 1f,
                }
            );

            return;
        }

        ITexture texture = backend.CreateTexture(glyph);

        IResourceSet resourceSet = Dev.ResourceFactory.CreateResourceSet(
            new() { Layout = Layout, Texture = texture }
        );

        var cache = new FontTexture
        {
            Texture = texture,
            ResourceSet = resourceSet,

            Width = glyph.Width,
            Height = glyph.Height,

            Advance = glyph.Advance,
            BearingX = glyph.BearingX,
            BearingY = glyph.BearingY,

            FontSize = rasterSize,
            RequestedSize = rasterSize,

            Scale = 1f,
        };

        if (!TextureCache.TryAdd(key, cache))
        {
            cache.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var item in TextureCache)
            item.Value?.Dispose();

        TextureCache.Clear();

        backend.Dispose();
    }
}

public sealed class FontTexture : IDisposable
{
    public ITexture Texture { get; set; }

    public IResourceSet ResourceSet { get; set; }

    // 原始 raster bitmap 尺寸
    public uint Width { get; set; }

    public uint Height { get; set; }

    // 原始 raster 尺寸下的 metrics
    public float Advance { get; set; }

    public float BearingX { get; set; }

    public float BearingY { get; set; }

    // 实际生成 bitmap 的字号
    public float FontSize { get; init; }

    // UIText 当前请求的字号
    public float RequestedSize { get; set; }

    // RequestedSize / FontSize
    public float Scale { get; set; }

    public void Dispose()
    {
        ResourceSet?.Dispose();
        Texture?.Dispose();

        ResourceSet = null;
        Texture = null;
    }
}
