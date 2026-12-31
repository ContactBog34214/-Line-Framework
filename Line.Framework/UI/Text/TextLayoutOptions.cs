using System.Numerics;

namespace Line.Framework.UI.Text;

/// <summary>
/// 一次排版/度量的输入。
/// <para>
/// 所有尺寸都在<b>构建空间</b>（字号 = <see cref="FontSize"/>，未乘显示缩放）。
/// 调用方负责把显示空间尺寸换算成构建空间，并在写顶点时再乘回去。
/// </para>
/// </summary>
public struct TextLayoutOptions
{
    /// <summary>字体解析入口。</summary>
    public ITextFontProvider Fonts;

    /// <summary>原文（未断行）。</summary>
    public string Text;

    /// <summary>可用尺寸（构建空间）；<see cref="Layout"/> 用它做断行与视口剔除。</summary>
    public Vector2 Size;

    /// <summary>滚动偏移（构建空间）。</summary>
    public Vector2 Offset;

    /// <summary>构建字号。</summary>
    public float FontSize;

    /// <summary>行距系数。</summary>
    public float LineSpacing;

    /// <summary>字距系数。</summary>
    public float LetterSpacing;

    /// <summary>是否按 <see cref="Size"/>.X 自动断行。</summary>
    public bool AutoBreakLine;

    /// <summary>水平对齐。</summary>
    public TextAlignment XAlignment;

    /// <summary>垂直对齐。</summary>
    public TextAlignment YAlignment;

    /// <summary>段落基础方向（双向文本；默认按首个强字符自动判断）。</summary>
    public ParagraphDirection Direction;
}
