using System.Collections.Generic;
using System.Numerics;
using Line.Framework.Resource.Graphic;
using TedToolkit.Annotations.Const;

namespace Line.Framework.UI.Text;

/// <summary>一个已定位的字形（构建空间坐标与尺寸）。</summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public readonly struct TextGlyphPlacement
{
    public readonly ITextFont Font;
    public readonly int GlyphId;
    public readonly FontTexture Glyph;
    public readonly Vector2 Position;
    public readonly Vector2 Size;

    public TextGlyphPlacement(
        ITextFont font,
        int glyphId,
        FontTexture glyph,
        Vector2 position,
        Vector2 size
    )
    {
        Font = font;
        GlyphId = glyphId;
        Glyph = glyph;
        Position = position;
        Size = size;
    }
}

/// <summary>
/// 一次排版的输出。控件只需要遍历 <see cref="Glyphs"/> 写四边形，
/// 不再关心断行、对齐、行距与视口剔除。
/// </summary>
public sealed class TextLayoutResult
{
    /// <summary>断行后的文本（保留 <c>\n</c>）。</summary>
    public string WrappedText = string.Empty;

    /// <summary>需要绘制的字形（已按可视区域剔除）。</summary>
    public readonly List<TextGlyphPlacement> Glyphs = [];

    /// <summary>整块文本尺寸（构建空间）。</summary>
    public Vector2 BlockSize;

    /// <summary>行数（断行后）。</summary>
    public int LineCount;

    /// <summary>是否有可用字体。</summary>
    public bool HasFont;

    /// <summary>是否有至少一个字形被写出。</summary>
    public bool AnyGlyphDrawn;

    /// <summary>
    /// 本次排版是否完整。字体/字形资源未就绪时为 <c>false</c>，
    /// 调用方不得缓存这一帧的内容。
    /// <para>
    /// 注意：<b>全部字形被视口剔除</b>（容器太小 / 文字在可视区外）不是“不完整”，
    /// 那是合法空结果，应当允许缓存（尺寸变化时自然会重建）。
    /// </para>
    /// </summary>
    public bool Complete;

    /// <summary>复用前清空。</summary>
    public void Reset()
    {
        WrappedText = string.Empty;
        Glyphs.Clear();
        BlockSize = Vector2.Zero;
        LineCount = 0;
        HasFont = false;
        AnyGlyphDrawn = false;
        Complete = true;
    }
}
