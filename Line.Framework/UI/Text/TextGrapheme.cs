using System.Globalization;
using System.Text;
using TedToolkit.Annotations.Const;

namespace Line.Framework.UI.Text;

/// <summary>一个字素簇（UTF-16 区间）与它的首个码位。</summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public readonly struct GraphemeSpan
{
    public readonly int Start;
    public readonly int Length;
    public readonly int Codepoint;

    public GraphemeSpan(int start, int length, int codepoint)
    {
        Start = start;
        Length = length;
        Codepoint = codepoint;
    }

    public int End => Start + Length;
}

/// <summary>
/// 常用 UAX #29 子集：组合符、变体选择符、肤色修饰符、ZWJ 序列、
/// 国旗（区域指示符对）、tag/keycap、CRLF。
/// <para>
/// 排版、光标移动、退格/删除共用这一份切分，保证“看到的一个字”
/// 与“编辑器认为的一个字”一致。
/// </para>
/// </summary>
public static class TextGrapheme
{
    private static bool IsExtend(Rune rune)
    {
        int v = rune.Value;

        if ((v >= 0xFE00 && v <= 0xFE0F) || (v >= 0xE0100 && v <= 0xE01EF))
            return true;
        if (v >= 0x1F3FB && v <= 0x1F3FF)
            return true;
        if (v >= 0xE0020 && v <= 0xE007F)
            return true;

        var cat = Rune.GetUnicodeCategory(rune);
        return cat
            is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;
    }

    private static bool IsRegionalIndicator(Rune rune) =>
        rune.Value >= 0x1F1E6 && rune.Value <= 0x1F1FF;

    /// <summary>把整段文本切成字素簇。</summary>
    public static List<GraphemeSpan> Split(string text)
    {
        var result = new List<GraphemeSpan>(text?.Length ?? 0);
        if (string.IsNullOrEmpty(text))
            return result;

        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            Rune.DecodeFromUtf16(text.AsSpan(i), out var first, out int consumed);
            i += consumed;

            // CRLF 是一个 cluster。
            if (first.Value == '\r' && i < text.Length && text[i] == '\n')
            {
                i++;
            }
            else if (IsRegionalIndicator(first))
            {
                if (i < text.Length)
                {
                    Rune.DecodeFromUtf16(text.AsSpan(i), out var next, out int nextLen);
                    if (IsRegionalIndicator(next))
                        i += nextLen;
                }
            }
            else
            {
                while (i < text.Length)
                {
                    Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int len);

                    if (IsExtend(rune))
                    {
                        i += len;
                        continue;
                    }

                    // ZWJ：吸收连接符和它后面的基字符（以及后续修饰符）。
                    if (rune.Value == 0x200D)
                    {
                        i += len;
                        if (i < text.Length)
                        {
                            Rune.DecodeFromUtf16(text.AsSpan(i), out _, out int baseLen);
                            i += baseLen;
                        }
                        continue;
                    }

                    break;
                }
            }

            result.Add(new GraphemeSpan(start, i - start, first.Value));
        }

        return result;
    }

    /// <summary>把任意 UTF-16 下标向下吸附到 cluster 起点。</summary>
    public static int Snap(string text, int index)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        index = Math.Clamp(index, 0, text.Length);
        if (index == 0 || index == text.Length)
            return index;

        foreach (var cluster in Split(text))
        {
            if (index < cluster.End)
                return index <= cluster.Start ? cluster.Start : cluster.Start;
        }

        return index;
    }

    /// <summary>下一个 cluster 边界；已在末尾时返回文本长度。</summary>
    public static int Next(string text, int index)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        index = Math.Clamp(index, 0, text.Length);
        if (index >= text.Length)
            return text.Length;

        foreach (var cluster in Split(text))
        {
            if (cluster.Start > index)
                return cluster.Start;
        }

        return text.Length;
    }

    /// <summary>上一个 cluster 边界；已在开头时返回 0。</summary>
    public static int Previous(string text, int index)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        index = Math.Clamp(index, 0, text.Length);
        if (index == 0)
            return 0;

        int previous = 0;
        foreach (var cluster in Split(text))
        {
            if (cluster.Start >= index)
                break;

            previous = cluster.Start;
        }

        return previous;
    }
}
