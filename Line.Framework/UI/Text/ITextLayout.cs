using System.Numerics;

namespace Line.Framework.UI.Text;

/// <summary>
/// 文本排版器：断行、对齐、行距、视口剔除，全部是纯 CPU 逻辑。
/// <para>
/// 实现位于 Core（<see cref="DefaultTextLayout"/>），通过
/// <see cref="ITextFontProvider"/> 取字体度量与字形纹理 ——
/// 不依赖任何具体图形/窗口后端，Browser、无头校验、编辑器都可以复用。
/// </para>
/// </summary>
public interface ITextLayout
{
    /// <summary>排版并输出字形位置；结果复用传入的 <paramref name="result"/>。</summary>
    void Layout(in TextLayoutOptions options, TextLayoutResult result);

    /// <summary>按可用宽度（构建空间）断行。</summary>
    string Wrap(string source, float availableWidth, in TextLayoutOptions options);

    /// <summary>测量文本尺寸（构建空间，未乘显示缩放）。</summary>
    Vector2 Measure(string text, in TextLayoutOptions options);

    /// <summary>第 <paramref name="index"/> 个字符之前的插入点（构建空间）。</summary>
    Vector2 IndexPosition(string text, int index, in TextLayoutOptions options);

    /// <summary>单行框高度 ascender - descender（构建空间）。</summary>
    float LineBoxHeight(in TextLayoutOptions options);

    /// <summary>相邻 baseline 前进量（构建空间）。</summary>
    float LineStep(in TextLayoutOptions options);

    /// <summary>字形相对基线最多向上超出多少（构建空间，正值表示高于基线）。</summary>
    float AscentOvershoot(string line, in TextLayoutOptions options);
}
