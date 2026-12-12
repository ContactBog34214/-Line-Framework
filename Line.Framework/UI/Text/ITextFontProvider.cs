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

    /// <summary>
    /// 为指定字素簇选择字体；找不到时返回 <c>null</c>。
    /// <para>
    /// 必须看整个 cluster：`©️`、`1️⃣` 这类序列的彩色呈现只存在于后面的 emoji 字体里，
    /// 只按 base codepoint 选会把它们锁死在前面的文字字体。
    /// </para>
    /// </summary>
    ITextFont SelectFont(string text, int start, int length);
}
