using System.Collections.Generic;
using Line.Framework.Resource.Graphic;

namespace Line.Framework.UI.Text;

/// <summary>整形后的一个字形。</summary>
public readonly struct ShapedGlyph
{
    /// <summary>字体内部的 glyph id（HarfBuzz 与 Skia 使用同一套 OpenType glyph id）。</summary>
    public readonly int GlyphId;

    /// <summary>该字形对应的文本起始位置（相对本次 Shape 的 start，UTF-16 单元）。</summary>
    public readonly int Cluster;

    /// <summary>水平前进量（构建空间，已含 kerning）。</summary>
    public readonly float Advance;

    /// <summary>整形偏移（构建空间，屏幕坐标 y 向下）。</summary>
    public readonly float OffsetX;

    public readonly float OffsetY;

    public ShapedGlyph(int glyphId, int cluster, float advance, float offsetX, float offsetY)
    {
        GlyphId = glyphId;
        Cluster = cluster;
        Advance = advance;
        OffsetX = offsetX;
        OffsetY = offsetY;
    }
}

/// <summary>
/// 排版器需要的字体契约。具体实现（Skia + HarfBuzz）在默认后端，
/// Core 只依赖这里的整形/度量/字形纹理接口。
/// </summary>
public readonly struct GlyphBounds
{
    public readonly float BearingX;
    public readonly float BearingY;
    public readonly float Width;
    public readonly float Height;
    public readonly bool IsEmpty;

    public GlyphBounds(
        float bearingX,
        float bearingY,
        float width,
        float height,
        bool isEmpty = false
    )
    {
        BearingX = bearingX;
        BearingY = bearingY;
        Width = width;
        Height = height;
        IsEmpty = isEmpty;
    }
}

public interface ITextFont
{
    /// <summary>空格宽度（em 比例）。</summary>
    float SpaceWidth { get; }

    float GetAscender(float pixelSize);

    float GetDescender(float pixelSize);

    float GetLineHeight(float pixelSize);

    /// <summary>字体是否有该码位的字形。</summary>
    bool HasGlyph(int codepoint);

    /// <summary>字体是否包含彩色字形表（CBDT/COLR/sbix/SVG）。</summary>
    bool HasColorGlyphs { get; }

    /// <summary>
    /// 取字形在指定字号下的度量（不创建纹理）。
    /// <para>排版器用它先做视口剔除，避免为屏幕外的字形上传纹理。</para>
    /// </summary>
    GlyphBounds GetGlyphBounds(int glyphId, float pixelSize);

    /// <summary>
    /// 对 <paramref name="text"/> 的 [start, start+length) 做整形。
    /// <para>输出按绘制顺序排列；返回的字形坐标以本次整形段的起点为原点。</para>
    /// </summary>
    void Shape(string text, int start, int length, float pixelSize, List<ShapedGlyph> glyphs);

    /// <summary>
    /// 带方向的整形：<paramref name="rightToLeft"/> 为真时按从右到左排版（字形按视觉顺序输出、
    /// advance 仍为正、沿左→右累加）。默认实现忽略方向、转发到无方向重载，兼容旧实现。
    /// </summary>
    void Shape(
        string text,
        int start,
        int length,
        float pixelSize,
        bool rightToLeft,
        List<ShapedGlyph> glyphs
    ) => Shape(text, start, length, pixelSize, glyphs);

    /// <summary>取字形纹理；没有可绘制位图时返回 <c>null</c>。</summary>
    FontTexture GetGlyphTexture(int glyphId, float pixelSize);
}
