using Line.Framework.Resource.Graphic;

namespace Line.Framework.UI.Text;

/// <summary>
/// 排版器使用的字体解析入口。
/// <para>
/// 字体回退链、资源加载策略属于控件/宿主（<c>UIText</c> 有自己的字体 id 列表），
/// 排版器只负责“这个字符该用哪个字体”。
/// </para>
/// </summary>
public interface ITextFontProvider
{
    /// <summary>首选字体（用于行高 / ascender 等块级度量）；没有可用字体时为 <c>null</c>。</summary>
    ITextFont FirstFont { get; }

    /// <summary>为指定码位选择字体；找不到时返回 <c>null</c>。</summary>
    ITextFont SelectFont(int codepoint);
}
