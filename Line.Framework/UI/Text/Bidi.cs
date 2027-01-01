using System.Buffers;
using System.Globalization;
using System.Text;

namespace Line.Framework.UI.Text;

/// <summary>段落方向（双向文本）。</summary>
public enum ParagraphDirection
{
    /// <summary>按段落中第一个强字符自动判断；没有强字符时按从左到右。</summary>
    Auto,

    /// <summary>强制从左到右。</summary>
    LeftToRight,

    /// <summary>强制从右到左。</summary>
    RightToLeft,
}

/// <summary>
/// 简化版 Unicode 双向算法（UAX #9）：给出每个字符的嵌入级别，供排版器把一行切成
/// 方向一致的 run 并按视觉顺序重排。
/// <para>
/// 支持：强/弱/中性类型分类、数字类型（EN/AN）、NSM 继承、括号/标点按中性处理、
/// 隐式级别（I1/I2）与尾部空白复位（L1）；<b>不</b>处理显式嵌入/覆盖控制符
/// （LRE/RLE/LRO/RLO/PDF/LRI/RLI/FSI/PDI）—— 把它们当 BN 忽略。对绝大多数
/// 中/英/阿拉伯/希伯来混排文本足够；需要完整 UAX #9 时替换本类即可。
/// </para>
/// </summary>
public static class Bidi
{
    private enum BidiType : byte
    {
        L,
        R,
        AL,
        EN,
        AN,
        ES,
        ET,
        CS,
        NSM,
        BN,
        S,
        WS,
        ON,
    }

    /// <summary>根据段落方向（或 Auto 取首个强字符）判断段落基础方向是否为 RTL。</summary>
    public static bool ResolveParagraphIsRtl(string text, ParagraphDirection direction = ParagraphDirection.Auto)
    {
        if (direction == ParagraphDirection.LeftToRight)
            return false;
        if (direction == ParagraphDirection.RightToLeft)
            return true;
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var rune in text.EnumerateRunes())
        {
            var t = Classify(rune.Value);
            if (t == BidiType.L)
                return false;
            if (t is BidiType.R or BidiType.AL)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 计算每个 UTF-16 字符位置的嵌入级别（0 = LTR 基础层，奇数 = RTL）。
    /// 返回数组长度等于 <paramref name="text"/>.Length。
    /// </summary>
    public static int[] ComputeLevels(string text, ParagraphDirection direction = ParagraphDirection.Auto)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        bool rtlBase = ResolveParagraphIsRtl(text, direction);
        int baseLevel = rtlBase ? 1 : 0;

        int len = text.Length;
        BidiType[] types = new BidiType[len];
        int[] levels = new int[len];

        // ---- 逐码位分类（代理对低位沿用高位类型）----
        int i = 0;
        while (i < len)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) != OperationStatus.Done || consumed <= 0)
            {
                types[i] = BidiType.ON;
                levels[i] = baseLevel;
                i++;
                continue;
            }
            var t = Classify(rune.Value);
            for (int k = 0; k < consumed; k++)
                types[i + k] = t;
            i += consumed;
        }

        // ---- W1: NSM 继承前一个类型（段首视为段落方向）----
        BidiType prev = rtlBase ? BidiType.R : BidiType.L;
        for (i = 0; i < len; i++)
        {
            if (types[i] == BidiType.NSM)
                types[i] = prev;
            else if (types[i] != BidiType.BN)
                prev = types[i];
        }

        // ---- 简化处理：按 rune 级别做弱类型规则 ----
        List<int> runeStarts = [];
        for (i = 0; i < len; )
        {
            runeStarts.Add(i);
            Rune.DecodeFromUtf16(text.AsSpan(i), out _, out int c);
            i += Math.Max(1, c);
        }
        int n = runeStarts.Count;

        BidiType[] rt = new BidiType[n];
        for (int r = 0; r < n; r++)
            rt[r] = types[runeStarts[r]];

        // W2: EN → AN（前一个强类型为 AL）
        BidiType lastStrong = rtlBase ? BidiType.R : BidiType.L;
        for (int r = 0; r < n; r++)
        {
            if (rt[r] is BidiType.L or BidiType.R or BidiType.AL)
                lastStrong = rt[r];
            else if (rt[r] == BidiType.EN && lastStrong == BidiType.AL)
                rt[r] = BidiType.AN;
        }

        // W3: AL → R
        for (int r = 0; r < n; r++)
            if (rt[r] == BidiType.AL)
                rt[r] = BidiType.R;

        // W4: ES/CS 夹在数字之间
        for (int r = 1; r < n - 1; r++)
        {
            if (rt[r] == BidiType.ES && rt[r - 1] == BidiType.EN && rt[r + 1] == BidiType.EN)
                rt[r] = BidiType.EN;
            else if (rt[r] == BidiType.CS && rt[r - 1] == BidiType.EN && rt[r + 1] == BidiType.EN)
                rt[r] = BidiType.EN;
            else if (rt[r] == BidiType.CS && rt[r - 1] == BidiType.AN && rt[r + 1] == BidiType.AN)
                rt[r] = BidiType.AN;
        }

        // W5: ET 相邻 EN → EN
        for (int r = 0; r < n; r++)
        {
            if (rt[r] != BidiType.ET)
                continue;
            int l = r;
            while (l > 0 && rt[l - 1] == BidiType.ET)
                l--;
            int hi = r;
            while (hi + 1 < n && rt[hi + 1] == BidiType.ET)
                hi++;
            bool adjacentEn = (l > 0 && rt[l - 1] == BidiType.EN) || (hi + 1 < n && rt[hi + 1] == BidiType.EN);
            if (adjacentEn)
                for (int k = l; k <= hi; k++)
                    rt[k] = BidiType.EN;
            r = hi;
        }

        // W6: 剩余 ES/ET/CS → ON
        for (int r = 0; r < n; r++)
            if (rt[r] is BidiType.ES or BidiType.ET or BidiType.CS)
                rt[r] = BidiType.ON;

        // W7: EN → L（前一个强类型为 L）
        lastStrong = rtlBase ? BidiType.R : BidiType.L;
        for (int r = 0; r < n; r++)
        {
            if (rt[r] is BidiType.L or BidiType.R)
                lastStrong = rt[r];
            else if (rt[r] == BidiType.EN && lastStrong == BidiType.L)
                rt[r] = BidiType.L;
        }

        // ---- N1/N2: 中性类型 ----
        BidiType embedding = rtlBase ? BidiType.R : BidiType.L;
        bool IsNeutral(BidiType t) => t is BidiType.ON or BidiType.WS or BidiType.S or BidiType.BN or BidiType.NSM;
        for (int r = 0; r < n; r++)
        {
            if (!IsNeutral(rt[r]))
                continue;
            int hi = r;
            while (hi + 1 < n && IsNeutral(rt[hi + 1]))
                hi++;
            BidiType before = r > 0 ? StrongOf(rt[r - 1]) : embedding;
            BidiType after = hi + 1 < n ? StrongOf(rt[hi + 1]) : embedding;
            BidiType resolved = before == after && before != BidiType.ON ? before : embedding;
            for (int k = r; k <= hi; k++)
                rt[k] = resolved;
            r = hi;
        }

        // ---- I1/I2 ----
        int level = baseLevel;
        for (int r = 0; r < n; r++)
        {
            int lv = level;
            if ((level & 1) == 0)
            {
                if (rt[r] == BidiType.R)
                    lv += 1;
                else if (rt[r] is BidiType.EN or BidiType.AN)
                    lv += 2;
            }
            else
            {
                if (rt[r] is BidiType.L or BidiType.EN or BidiType.AN)
                    lv += 1;
            }

            int start = runeStarts[r];
            int end = r + 1 < n ? runeStarts[r + 1] : len;
            for (int k = start; k < end; k++)
                levels[k] = lv;
        }

        // ---- L1: 行尾空白/格式字符复位到段落级别 ----
        for (i = len - 1; i >= 0; i--)
        {
            if (types[i] is BidiType.WS or BidiType.BN or BidiType.S)
                levels[i] = baseLevel;
            else
                break;
        }

        return levels;
    }

    private static BidiType StrongOf(BidiType t) => t switch
    {
        BidiType.L => BidiType.L,
        BidiType.R or BidiType.AL => BidiType.R,
        BidiType.EN or BidiType.AN => BidiType.R, // 数字算弱，遇到中性区间时按 R 处理（与 UAX#9 近似）
        _ => BidiType.ON,
    };

    private static BidiType Classify(int cp)
    {
        // 显式嵌入/覆盖/隔离控制符与 LRM/RLM/ALM、行/段分隔符：按 BN 忽略
        // （本期不实现 UAX#9 显式嵌入规则，统一当作 BN 不污染强字符与中性解析）。
        if (cp is 0x200E or 0x200F or 0x061C
            || (cp >= 0x202A && cp <= 0x202E)
            || (cp >= 0x2066 && cp <= 0x2069)
            || (cp >= 0x2028 && cp <= 0x2029))
            return BidiType.BN;

        // 数字要先于阿拉伯字母判断：阿拉伯-印度数字落在阿拉伯区块里，按 UAX#9 归 AN。
        if (cp >= '0' && cp <= '9')
            return BidiType.EN;
        if ((cp >= 0x0660 && cp <= 0x0669) || (cp >= 0x06F0 && cp <= 0x06F9))
            return BidiType.AN;

        // 组合附加符（NSM）必须先于区块强字符判断：阿拉伯/希伯来变音符号也落在这些区块里。
        var cat = Rune.GetUnicodeCategory(new Rune(cp));
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return BidiType.NSM;

        // 阿拉伯/希伯来区块里的标点（逗号、问号、分号、maqaf 等）不是强字符
        if (
            cp is 0x060C or 0x061B or 0x061F or 0x066A or 0x066B or 0x066C or 0x066D
                or 0x06D4 or 0x05BE or 0x05C0 or 0x05C3 or 0x05C6
        )
            return BidiType.ON;

        // 强类型（收窄到字母范围）
        if (IsHebrew(cp))
            return BidiType.R;
        if (IsArabic(cp))
            return BidiType.AL;

        // 空白/分隔/格式
        if (cp == '\t')
            return BidiType.S;
        if (cp == ' ' || (cp >= 0x2000 && cp <= 0x200A) || cp == 0x00A0 || cp == 0x202F || cp == 0x205F || cp == 0x3000)
            return BidiType.WS;

        // 弱类型
        if (cp is '+' or '-')
            return BidiType.ES;
        if (cp is '#' or '$' or '%' or 0x00A2 or 0x00A3 or 0x00A4 or 0x00A5 or 0x20AC or 0x00B0)
            return BidiType.ET;
        if (cp is ',' or '.' or ':' or '/')
            return BidiType.CS;

        // 拉丁/大多数其他字母 → L
        if (cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter)
            return BidiType.L;

        return BidiType.ON;
    }

    private static bool IsHebrew(int cp) =>
        (cp >= 0x05D0 && cp <= 0x05EA) // 希伯来字母
        || (cp >= 0x05EF && cp <= 0x05F4) // 意第绪语连字等
        || (cp >= 0xFB1D && cp <= 0xFB4F); // 希伯来表象

    private static bool IsArabic(int cp) =>
        (cp >= 0x0620 && cp <= 0x063F) // 阿拉伯字母
        || (cp >= 0x0641 && cp <= 0x064A)
        || (cp >= 0x066E && cp <= 0x066F)
        || (cp >= 0x0671 && cp <= 0x06D3)
        || cp == 0x06D5
        || (cp >= 0x06E5 && cp <= 0x06E6)
        || (cp >= 0x06EE && cp <= 0x06EF)
        || (cp >= 0x06FA && cp <= 0x06FC)
        || cp == 0x06FF
        || (cp >= 0x0750 && cp <= 0x077F)
        || (cp >= 0x08A0 && cp <= 0x08FF)
        || (cp >= 0xFB50 && cp <= 0xFDFF) // 阿拉伯表象 A
        || (cp >= 0xFE70 && cp <= 0xFEFF) // 阿拉伯表象 B
        || (cp >= 0x1EE00 && cp <= 0x1EEFF);
}
