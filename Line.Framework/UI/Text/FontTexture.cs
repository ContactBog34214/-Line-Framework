using Line.Framework.Graphics;

namespace Line.Framework.Resource.Graphic;

/// <summary>一个字形位图及其构建尺寸下的 metrics。</summary>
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

    /// <summary>
    /// 位图自带颜色（彩色 emoji / COLR 等）。写顶点时不要再用文字颜色染它，
    /// 否则彩色字形会被乘成单色。
    /// </summary>
    public bool IsColor { get; set; }

    public void Dispose()
    {
        ResourceSet?.Dispose();
        Texture?.Dispose();

        ResourceSet = null;
        Texture = null;
    }
}
