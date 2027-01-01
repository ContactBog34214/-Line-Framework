using System.Text;

namespace Line.Framework.UI.Text;

/// <summary>
/// 简化版 Unicode 断行机会（UAX #14 近似）：判断两个相邻字素簇之间是否允许断行。
/// <para>
/// 覆盖常见规则：空格后可断、连字符/斜杠后可断、CJK 表意/假名/谚文字符之间可断；
/// 行首禁则（闭合标点不能开头）与行尾禁则（开始标点不能结尾）。不处理
/// 复杂语言（泰/老挝/高棉字典断词）与 UAX #14 全表。
/// </para>
/// </summary>
public static class LineBreak
{
    /// <summary>下一个字素簇之前是否允许断行。</summary>
    /// <param name="prevFirst">前一个字素簇的第一个码位（-1 表示行首）</param>
    /// <param name="prevLast">前一个字素簇的最后一个码位</param>
    /// <param name="nextFirst">后一个字素簇的第一个码位</param>
    public static bool IsBreakAllowed(int prevLast, int nextFirst)
    {
        if (prevLast < 0)
            return false;

        // 不换行空格（U+00A0 / U+202F）两侧不允许断行
        if (IsNoBreakSpace(prevLast) || IsNoBreakSpace(nextFirst))
            return false;

        // 禁则：行尾不能是开始标点，行首不能是闭合标点
        if (IsOpening(prevLast) || IsClosing(nextFirst))
            return false;

        if (IsSpace(prevLast))
            return true;

        if (IsCjk(prevLast) || IsCjk(nextFirst))
            return true;

        if (prevLast is '-' or '/' or 0x2010 or 0x2013 or 0x00AD)
            return true;

        return false;
    }

    /// <summary>判断一个码位是否属于需要「字内不断开」的字母数字类。</summary>
    public static bool IsWordChar(int cp)
    {
        // 孤立代理码元（0xD800~0xDFFF，容错路径可能传进来）不是合法的 Unicode 标量值，
        // 直接 new Rune(cp) 会抛异常，这里当作非单词字符处理。
        if (cp < 0 || (cp >= 0xD800 && cp <= 0xDFFF))
            return false;
        if (cp < 0)
            return false;
        if (IsSpace(cp) || IsCjk(cp) || IsClosing(cp) || IsOpening(cp))
            return false;
        var cat = Rune.GetUnicodeCategory(new Rune(cp));
        return cat is System.Globalization.UnicodeCategory.UppercaseLetter
            or System.Globalization.UnicodeCategory.LowercaseLetter
            or System.Globalization.UnicodeCategory.TitlecaseLetter
            or System.Globalization.UnicodeCategory.ModifierLetter
            or System.Globalization.UnicodeCategory.OtherLetter
            or System.Globalization.UnicodeCategory.DecimalDigitNumber
            or System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark
            or System.Globalization.UnicodeCategory.ConnectorPunctuation;
    }

    /// <summary>
    /// 可断行的空白（不含不换行空格 U+00A0 / U+202F —— 它们是不折行胶水）。
    /// </summary>
    public static bool IsSpace(int cp) =>
        cp is ' ' or '\t' or 0x205F or 0x3000 || (cp >= 0x2000 && cp <= 0x200A);

    /// <summary>不换行空格（不允许在此处断行）。</summary>
    public static bool IsNoBreakSpace(int cp) => cp is 0x00A0 or 0x202F;

    public static bool IsCjk(int cp) =>
        (cp >= 0x2E80 && cp <= 0x9FFF) // CJK 部首扩展、标点、假名、统一表意
        || (cp >= 0xAC00 && cp <= 0xD7AF) // 谚文音节
        || (cp >= 0xF900 && cp <= 0xFAFF) // 兼容表意
        || (cp >= 0xFF00 && cp <= 0xFFEF) // 全角形式
        || (cp >= 0x1100 && cp <= 0x11FF) // 谚文字母
        || (cp >= 0x20000 && cp <= 0x3FFFF); // 扩展 B 及以后

    public static bool IsOpening(int cp) =>
        cp
            is '('
                or '['
                or '{'
                or '<'
                or 0x00AB
                or 0x2039
                or 0x3008
                or 0x300A
                or 0x300C
                or 0x300E
                or 0x3010
                or 0x3014
                or 0x3016
                or 0x3018
                or 0x301A
                or 0xFF08
                or 0xFF3B
                or 0xFF5B
                or 0xFF5F
                or 0xFF62;

    public static bool IsClosing(int cp) =>
        cp
            is ')'
                or ']'
                or '}'
                or '>'
                or ','
                or '.'
                or ':'
                or ';'
                or '!'
                or '?'
                or '%'
                or 0x00BB
                or 0x203A
                or 0x3001 // 、
                or 0x3002 // 。
                or 0xFF0C // ，
                or 0xFF0E // ．
                or 0xFF1A // ：
                or 0xFF1B // ；
                or 0xFF01 // ！
                or 0xFF1F // ？
                or 0xFF09
                or 0xFF3D
                or 0xFF5D
                or 0x3009
                or 0x300B
                or 0x300D
                or 0x300F
                or 0x3011
                or 0x3015
                or 0x3017
                or 0x3019
                or 0x301B;
}
