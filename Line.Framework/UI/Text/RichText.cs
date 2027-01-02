using System.Globalization;
using System.Text;
using Line.Framework.Types;

namespace Line.Framework.UI.Text;

/// <summary>富文本样式（span 级覆盖；null 表示继承控件默认）。</summary>
public struct RichTextStyle
{
    /// <summary>粗体标记（&lt;b&gt;）。字体实现可据此选择粗体变体或合成。</summary>
    public bool Bold;

    /// <summary>斜体标记（&lt;i&gt;）。</summary>
    public bool Italic;

    /// <summary>颜色覆盖（&lt;color=#RRGGBB[AA]&gt;）；null 表示继承控件颜色。</summary>
    public RgbaFloat? Color;

    /// <summary>字号倍率（&lt;size=1.5&gt;，相对控件字号，1 = 不变）。</summary>
    public float FontScale;

    /// <summary>字体资源 id 覆盖（&lt;font=id&gt;）；null 表示用控件字体链。</summary>
    public string FontId;

    public static RichTextStyle Default => new() { FontScale = 1f };
}

/// <summary>解析后的一段同一样式文本。</summary>
public sealed class RichTextSpan
{
    public RichTextSpan(string text, RichTextStyle style)
    {
        Text = text;
        Style = style;
    }

    /// <summary>该段的纯文本（不含标记）。</summary>
    public string Text { get; }

    public RichTextStyle Style { get; }
}

/// <summary>
/// 富文本标记解析器。
/// <para>
/// 支持的标记：
/// <list type="bullet">
/// <item><c>&lt;b&gt;…&lt;/b&gt;</c> 粗体、<c>&lt;i&gt;…&lt;/i&gt;</c> 斜体</item>
/// <item><c>&lt;color=#RRGGBB&gt;…&lt;/color&gt;</c> 或 <c>#RRGGBBAA</c></item>
/// <item><c>&lt;size=1.5&gt;…&lt;/size&gt;</c> 字号倍率（相对控件字号）</item>
/// <item><c>&lt;font=id&gt;…&lt;/font&gt;</c> 字体资源 id</item>
/// <item><c>&lt;br/&gt;</c> / <c>&lt;br&gt;</c> 换行</item>
/// <item><c>&lt;&lt;</c> 与 <c>&gt;&gt;</c> 转义字面量尖括号</item>
/// </list>
/// 未知标签按原文保留；未闭合标签在段尾按其开启时的作用域结束；嵌套按栈处理。
/// </para>
/// </summary>
public static class RichTextParser
{
    /// <summary>把带标记的字符串解析成样式段（相邻同样式段会合并）。</summary>
    public static List<RichTextSpan> Parse(string source)
    {
        List<RichTextSpan> spans = [];
        if (string.IsNullOrEmpty(source))
            return spans;

        Stack<(string Tag, RichTextStyle Before)> stack = new();
        var style = RichTextStyle.Default;
        var text = new StringBuilder();

        void Flush()
        {
            if (text.Length == 0)
                return;
            string piece = text.ToString();
            text.Clear();
            if (spans.Count > 0 && StylesEqual(spans[^1].Style, style))
            {
                // 合并相邻同样式段
                spans[^1] = new RichTextSpan(spans[^1].Text + piece, style);
            }
            else
            {
                spans.Add(new RichTextSpan(piece, style));
            }
        }

        int i = 0;
        int len = source.Length;
        while (i < len)
        {
            char ch = source[i];
            if (ch == '<')
            {
                if (i + 1 < len && source[i + 1] == '<')
                {
                    text.Append('<');
                    i += 2;
                    continue;
                }

                int close = source.IndexOf('>', i + 1);
                if (close < 0)
                {
                    // 没有闭合尖括号：剩余部分按字面文本
                    text.Append(source, i, len - i);
                    break;
                }

                string tagContent = source.Substring(i + 1, close - i - 1).Trim();
                if (
                    tagContent.Equals("br", StringComparison.OrdinalIgnoreCase)
                    || tagContent.Equals("br/", StringComparison.OrdinalIgnoreCase)
                )
                {
                    // <br/> 换行：作为当前样式里的一段 "\n" 写入
                    text.Append('\n');
                    Flush();
                    i = close + 1;
                    continue;
                }
                if (TryHandleTag(tagContent, ref style, stack, Flush))
                {
                    i = close + 1;
                    continue;
                }

                // 未知标签：按原文保留
                text.Append(source, i, close - i + 1);
                i = close + 1;
                continue;
            }

            if (ch == '>')
            {
                if (i + 1 < len && source[i + 1] == '>')
                {
                    text.Append('>');
                    i += 2;
                    continue;
                }
                text.Append('>');
                i++;
                continue;
            }

            text.Append(ch);
            i++;
        }

        Flush();
        return spans;
    }

    /// <summary>去掉所有标记后的纯文本。</summary>
    public static string ToPlainText(string source)
    {
        var spans = Parse(source);
        if (spans.Count == 0)
            return string.Empty;
        StringBuilder sb = new();
        foreach (var span in spans)
            sb.Append(span.Text);
        return sb.ToString();
    }

    private static bool StylesEqual(in RichTextStyle a, in RichTextStyle b) =>
        a.Bold == b.Bold
        && a.Italic == b.Italic
        && Nullable.Equals(a.Color, b.Color)
        && a.FontScale.Equals(b.FontScale)
        && a.FontId == b.FontId;

    private static bool TryHandleTag(
        string tag,
        ref RichTextStyle style,
        Stack<(string Tag, RichTextStyle Before)> stack,
        Action flush
    )
    {
        if (tag.Length == 0)
            return false;

        if (tag[0] == '/')
        {
            string close = tag[1..].Trim().ToLowerInvariant();
            if (close is not ("b" or "i" or "color" or "size" or "font"))
                return false;

            flush();
            // 容忍未闭合/乱序：弹出最近的同名标签；找不到就忽略。
            if (stack.Count == 0)
                return true;
            // 常见情况：闭合的正好是栈顶，直接弹出，不做整栈拷贝。
            if (stack.Peek().Tag == close)
            {
                style = stack.Pop().Before;
                return true;
            }
            var items = stack.ToArray(); // 顶部在 [0]
            int match = -1;
            for (int k = 0; k < items.Length; k++)
            {
                if (items[k].Tag == close)
                {
                    match = k;
                    break;
                }
            }
            if (match < 0)
                return true;

            // 弹出到匹配项（含），恢复它开启前的样式；中间未闭合的标签一并丢弃。
            RichTextStyle restore = items[match].Before;
            for (int k = 0; k <= match; k++)
                stack.Pop();
            style = restore;
            return true;
        }

        int eq = tag.IndexOf('=');
        string name = (eq >= 0 ? tag[..eq] : tag).Trim().ToLowerInvariant();
        string value = eq >= 0 ? tag[(eq + 1)..].Trim() : null;

        switch (name)
        {
            case "b":
                flush();
                stack.Push(("b", style));
                style.Bold = true;
                return true;
            case "i":
                flush();
                stack.Push(("i", style));
                style.Italic = true;
                return true;
            case "color" when value != null:
            {
                if (!TryParseColor(value, out var color))
                    return false;
                flush();
                stack.Push(("color", style));
                style.Color = color;
                return true;
            }
            case "size" when value != null:
            {
                if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
                    return false;
                // 拒绝 NaN/Infinity：Math.Clamp 不会拦截 NaN，会把非法字号传给排版/纹理缩放
                if (!float.IsFinite(scale))
                    return false;
                flush();
                stack.Push(("size", style));
                style.FontScale = Math.Clamp(scale, 0.1f, 8f);
                return true;
            }
            case "font" when value != null:
            {
                flush();
                stack.Push(("font", style));
                style.FontId = value;
                return true;
            }
            default:
                return false;
        }
    }

    private static bool TryParseColor(string value, out RgbaFloat color)
    {
        color = default;
        if (value.StartsWith('#'))
            value = value[1..];
        if (value.Length == 3)
        {
            // #RGB 缩写
            string expanded = string.Create(6, value, static (span, v) =>
            {
                span[0] = v[0];
                span[1] = v[0];
                span[2] = v[1];
                span[3] = v[1];
                span[4] = v[2];
                span[5] = v[2];
            });
            value = expanded;
        }
        if (value.Length is not (6 or 8))
            return false;
        if (!uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return false;

        if (value.Length == 6)
        {
            color = new RgbaFloat(
                ((rgb >> 16) & 0xFF) / 255f,
                ((rgb >> 8) & 0xFF) / 255f,
                (rgb & 0xFF) / 255f,
                1f
            );
        }
        else
        {
            color = new RgbaFloat(
                ((rgb >> 24) & 0xFF) / 255f,
                ((rgb >> 16) & 0xFF) / 255f,
                ((rgb >> 8) & 0xFF) / 255f,
                (rgb & 0xFF) / 255f
            );
        }
        return true;
    }
}
