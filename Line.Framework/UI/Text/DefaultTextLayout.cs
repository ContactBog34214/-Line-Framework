using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Line.Framework.Resource.Graphic;

namespace Line.Framework.UI.Text;

/// <summary>
/// 默认排版实现：按字素簇整形（HarfBuzz）后定位字形。
/// <para>
/// Core 只依赖 <see cref="ITextFont"/>；具体字体解析/整形/光栅化在默认后端。
/// emoji 代理对、组合附加符、ZWJ 序列都在这里作为一个 cluster 处理。
/// </para>
/// </summary>
public sealed class DefaultTextLayout : ITextLayout
{
    private static ITextFont First(in TextLayoutOptions options) => options.Fonts?.FirstFont;

    private static int SnapIndex(string text, int index) => TextGrapheme.Snap(text, index);

    private struct ShapedRun
    {
        public int RunStart;
        public int RunEnd;
        public int Level;
        public ITextFont Font;
        public List<ShapedGlyph> Glyphs;
        public float Width;
    }

    /// <summary>
    /// 对一行做整形（按双向级别切 run、同 run 内按字体切段、按视觉顺序重排），
    /// 返回行宽（构建空间）。
    /// </summary>
    /// <summary>
    /// 解析段落级基础方向：Auto 时由段落首个强字符决定；之后的每一行都用同一个基础方向
    /// （UAX#9 的基础方向是段落级的，不能按行各自猜，否则纯数字/中性字符行会被判错）。
    /// </summary>
    /// <summary>把 \r\n 与单独的 \r 统一成 \n（硬换行），后续按 '\n' 统一处理。</summary>
    private static string NormalizeNewlines(string text) =>
        string.IsNullOrEmpty(text) || (!text.Contains('\r')) ? text
        : text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static ParagraphDirection ResolveParagraphBase(string text, ParagraphDirection configured)
    {
        if (configured != ParagraphDirection.Auto)
            return configured;
        return Bidi.ResolveParagraphIsRtl(text ?? string.Empty, ParagraphDirection.Auto)
            ? ParagraphDirection.RightToLeft
            : ParagraphDirection.LeftToRight;
    }

    private static float ShapeLine(
        string line,
        in TextLayoutOptions options,
        Action<ITextFont, ShapedGlyph, float> onGlyph = null,
        ParagraphDirection? baseDirection = null
    )
    {
        if (string.IsNullOrEmpty(line))
            return 0f;

        float fs = options.FontSize;
        float letterSpacing = options.LetterSpacing;
        int[] levels = Bidi.ComputeLevels(line, baseDirection ?? options.Direction);
        var clusters = TextGrapheme.Split(line);

        // 1) 按「同字体 + 同 bidi 级别」切逻辑 run
        var runs = new List<ShapedRun>(Math.Max(4, clusters.Count));
        int runStart = -1;
        int runEnd = -1;
        int runLevel = 0;
        ITextFont runFont = null;

        void Flush(int end)
        {
            if (runFont == null || runEnd <= runStart)
                return;
            var glyphs = new List<ShapedGlyph>(Math.Max(8, end - runStart));
            bool rtl = (runLevel & 1) == 1;
            runFont.Shape(line, runStart, runEnd - runStart, fs, rtl, glyphs);
            float runWidth = 0f;
            for (int i = 0; i < glyphs.Count; i++)
                runWidth += glyphs[i].Advance * letterSpacing;
            runs.Add(
                new ShapedRun
                {
                    RunStart = runStart,
                    RunEnd = runEnd,
                    Level = runLevel,
                    Font = runFont,
                    Glyphs = glyphs,
                    Width = runWidth,
                }
            );
        }

        foreach (var cluster in clusters)
        {
            if (cluster.Length <= 0)
                continue;
            var font = options.Fonts.SelectFont(line, cluster.Start, cluster.Length);
            int level = levels[Math.Clamp(cluster.Start, 0, levels.Length - 1)];
            int end = cluster.Start + cluster.Length;
            if (runFont != null && ReferenceEquals(font, runFont) && level == runLevel)
            {
                runEnd = end;
                continue;
            }
            if (runFont != null)
                Flush(runEnd);
            runFont = font;
            runStart = cluster.Start;
            runEnd = end;
            runLevel = level;
        }
        if (runFont != null)
            Flush(runEnd);

        if (runs.Count == 0)
            return 0f;

        // 2) L2 重排：按级别从高到低反转所有 >= 该级别的连续 run
        int maxLevel = 0;
        int minOdd = int.MaxValue;
        for (int i = 0; i < runs.Count; i++)
        {
            int lv = runs[i].Level;
            if (lv > maxLevel)
                maxLevel = lv;
            if ((lv & 1) == 1 && lv < minOdd)
                minOdd = lv;
        }
        var order = new int[runs.Count];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;
        for (int lvl = maxLevel; lvl >= 1 && lvl >= minOdd; lvl--)
        {
            int i = 0;
            while (i < order.Length)
            {
                if (runs[order[i]].Level < lvl)
                {
                    i++;
                    continue;
                }
                int j = i;
                while (j + 1 < order.Length && runs[order[j + 1]].Level >= lvl)
                    j++;
                for (int a = i, b = j; a < b; a++, b--)
                    (order[a], order[b]) = (order[b], order[a]);
                i = j + 1;
            }
        }

        // 3) 按视觉顺序累加位置
        float width = 0f;
        foreach (int idx in order)
        {
            var run = runs[idx];
            float runX = 0f;
            foreach (var glyph in run.Glyphs)
            {
                float advance = glyph.Advance * letterSpacing;
                onGlyph?.Invoke(run.Font, glyph, width + runX + glyph.OffsetX);
                runX += advance;
            }
            width += run.Width;
        }
        return width;
    }

    private static float MeasureLine(
        string line,
        in TextLayoutOptions options,
        ParagraphDirection? baseDirection = null
    ) => ShapeLine(line, options, baseDirection: baseDirection);

    public float LineBoxHeight(in TextLayoutOptions options)
    {
        var font = First(options);
        if (font == null)
            return 0f;

        float fs = options.FontSize;
        return font.GetAscender(fs) - font.GetDescender(fs);
    }

    public float LineStep(in TextLayoutOptions options)
    {
        var font = First(options);
        if (font == null)
            return 0f;

        return font.GetLineHeight(options.FontSize) * options.LineSpacing;
    }

    public Vector2 Measure(string text, in TextLayoutOptions options)
    {
        var first = First(options);
        if (first == null)
            return Vector2.Zero;

        float fs = options.FontSize;

        if (string.IsNullOrEmpty(text))
            return new Vector2(0, first.GetAscender(fs) - first.GetDescender(fs));

        text = NormalizeNewlines(text);
        float maxWidth = 0f;
        int lineCount = 1;

        int lineStart = 0;
        var measureOptions = options;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n')
                continue;

            // 行宽测量也按所在段落解析基础方向（与 Layout 一致），不能按行各自猜
            int paraStart = lineStart;
            int paraEnd = i;
            for (int k = lineStart - 1; k >= 0; k--)
                if (text[k] == '\n') { paraStart = k + 1; break; }
            for (int k = i; k < text.Length; k++)
                if (text[k] == '\n') { paraEnd = k; break; }
            measureOptions.Direction = ResolveParagraphBase(
                paraStart >= 0 && paraEnd >= paraStart ? text[paraStart..paraEnd] : "",
                options.Direction
            );
            maxWidth = MathF.Max(maxWidth, MeasureLine(text[lineStart..i], measureOptions));
            if (i != text.Length)
                lineCount++;

            lineStart = i + 1;
        }

        float height =
            first.GetAscender(fs)
            - first.GetDescender(fs)
            + (lineCount - 1) * first.GetLineHeight(fs) * options.LineSpacing;

        return new Vector2(maxWidth, height);
    }

    public Vector2 IndexPosition(string text, int index, in TextLayoutOptions options)
    {
        if (string.IsNullOrEmpty(text) || First(options) == null)
            return Vector2.Zero;

        // 把 \r\n / \r 规范化成 \n，并把 index 映射到规范化后的坐标
        if (text.Contains('\r'))
        {
            var normBuilder = new System.Text.StringBuilder(text.Length);
            int mapped = index;
            for (int k = 0; k < text.Length; k++)
            {
                char ch = text[k];
                if (ch == '\r')
                {
                    if (k + 1 < text.Length && text[k + 1] == '\n')
                    {
                        // \r\n 合并成一个 \n：若 index 落在 \n 之后，坐标 -1
                        if (k + 1 < index)
                            mapped--;
                        k++;
                    }
                    normBuilder.Append('\n');
                }
                else
                    normBuilder.Append(ch);
            }
            string normText = normBuilder.ToString();
            text = normText;
            index = Math.Clamp(mapped, 0, text.Length);
        }
        index = SnapIndex(text, index);

        string before = text[..index];
        string[] lines = before.Split('\n');
        // 必须用「插入点所在的完整行」（行首到下一个 \n 或文本末尾）参与 L2 重排：
        // 只拿插入点之前的前缀当整行，RTL/双向行的视觉位置会算错。
        int lineStartInBefore = before.LastIndexOf('\n') + 1;
        int lineEnd = text.IndexOf('\n', index);
        if (lineEnd < 0)
            lineEnd = text.Length;
        string currentLine = text[lineStartInBefore..lineEnd];
        int caretInLine = Math.Clamp(index - lineStartInBefore, 0, currentLine.Length);

        // 与 Layout 对齐：基础方向按「插入点所在段落」（显式换行分隔）解析，而不是按当前行各自猜
        int paraStart = lineStartInBefore;
        int paraEnd = text.Length;
        for (int k = lineStartInBefore - 1; k >= 0; k--)
            if (before[k] == '\n') { paraStart = k + 1; break; }
        for (int k = index; k < text.Length; k++)
            if (text[k] == '\n') { paraEnd = k; break; }
        string paragraph = text[Math.Min(paraStart, text.Length)..Math.Min(paraEnd, text.Length)];
        ParagraphDirection paraDir = ResolveParagraphBase(paragraph, options.Direction);
        float x = CaretX(currentLine, caretInLine, options, paraDir);
        float y = Math.Max(lines.Length - 1, 0) * LineStep(options);
        return new Vector2(x, y);
    }

    /// <summary>
    /// 把行内逻辑 UTF-16 位置映射到视觉 x（按双向级别重排字素簇，
    /// 插入点贴着前一个字素簇：LTR 在右侧、RTL 在左侧）。
    /// </summary>
    private static float CaretX(
        string line,
        int caret,
        in TextLayoutOptions options,
        ParagraphDirection? baseDirection = null
    )
    {
        if (line.Length == 0)
            return 0f;

        int[] levels = Bidi.ComputeLevels(line, baseDirection ?? options.Direction);
        var clusters = TextGrapheme.Split(line);
        int count = clusters.Count;
        if (count == 0)
            return 0f;

        float[] widths = new float[count];
        int[] clusterLevels = new int[count];
        var clusterIndexAt = new Dictionary<int, int>(count);
        for (int i = 0; i < count; i++)
        {
            var c = clusters[i];
            clusterLevels[i] = levels[Math.Clamp(c.Start, 0, levels.Length - 1)];
            clusterIndexAt[c.Start] = i;
        }

        // 插入点宽度必须与实际绘制一致：绘制是按「同字体 + 同级别」的 run 整体整形的
        // （含 kerning/连字/上下文替换），所以这里同样按 run 整形，再把每个字形的
        // advance 归到它所属的簇上（HarfBuzz 的 Cluster 是相对整条 text 的绝对 UTF-16 偏移）。
        {
            float fontSize = options.FontSize;
            float letterSpacing = options.LetterSpacing;
            int runStart = -1;
            int runEnd = -1;
            int runLevel = 0;
            ITextFont runFont = null;
            var runGlyphs = new List<ShapedGlyph>(16);

            void FlushRun()
            {
                if (runFont == null || runEnd <= runStart)
                    return;
                runGlyphs.Clear();
                runFont.Shape(line, runStart, runEnd - runStart, fontSize, (runLevel & 1) == 1, runGlyphs);
                // 把 run 的每个簇宽度归零后，按字形 Cluster 累加 advance
                int firstIdx = clusterIndexAt[runStart];
                int endIdx = clusterIndexAt.TryGetValue(runEnd, out var e) ? e : count;
                for (int ci = firstIdx; ci < endIdx; ci++)
                    widths[ci] = 0f;
                foreach (var g in runGlyphs)
                {
                    int absStart = g.Cluster;
                    // 找到不大于 absStart 的最近簇（组合簇的字形 Cluster 可能指向簇内）
                    int ci = clusterIndexAt.TryGetValue(absStart, out var idx) ? idx : -1;
                    if (ci < 0)
                    {
                        ci = firstIdx;
                        for (int k = firstIdx; k < endIdx; k++)
                        {
                            if (clusters[k].Start <= absStart)
                                ci = k;
                            else
                                break;
                        }
                    }
                    widths[ci] += g.Advance * letterSpacing;
                }
            }

            foreach (var c in clusters)
            {
                if (c.Length <= 0)
                    continue;
                var font = options.Fonts.SelectFont(line, c.Start, c.Length);
                int level = levels[Math.Clamp(c.Start, 0, levels.Length - 1)];
                int end = c.Start + c.Length;
                if (runFont != null && ReferenceEquals(font, runFont) && level == runLevel)
                {
                    runEnd = end;
                    continue;
                }
                if (runFont != null)
                    FlushRun();
                runFont = font;
                runStart = c.Start;
                runEnd = end;
                runLevel = level;
            }
            if (runFont != null)
                FlushRun();
        }

        // 视觉顺序（L2）
        int maxLevel = 0,
            minOdd = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            maxLevel = Math.Max(maxLevel, clusterLevels[i]);
            if ((clusterLevels[i] & 1) == 1)
                minOdd = Math.Min(minOdd, clusterLevels[i]);
        }
        int[] order = new int[count];
        for (int i = 0; i < count; i++)
            order[i] = i;
        for (int lvl = maxLevel; lvl >= 1 && lvl >= minOdd; lvl--)
        {
            int i = 0;
            while (i < count)
            {
                if (clusterLevels[order[i]] < lvl)
                {
                    i++;
                    continue;
                }
                int j = i;
                while (j + 1 < count && clusterLevels[order[j + 1]] >= lvl)
                    j++;
                for (int a = i, b = j; a < b; a++, b--)
                    (order[a], order[b]) = (order[b], order[a]);
                i = j + 1;
            }
        }

        float[] xLeft = new float[count];
        float total = 0f;
        for (int v = 0; v < count; v++)
        {
            int ci = order[v];
            xLeft[ci] = total;
            total += widths[ci];
        }

        if (caret <= 0)
        {
            // 行首：RTL 基础方向时插入点在右边
            bool rtlBase = Bidi.ResolveParagraphIsRtl(line, baseDirection ?? options.Direction);
            return rtlBase ? total : 0f;
        }

        // 找到「紧挨插入点之前」的字素簇（caret 落在簇内部时按该簇起点算）
        int prev = -1;
        for (int i = 0; i < count; i++)
        {
            var c = clusters[i];
            if (c.Start + c.Length <= caret)
                prev = i;
            else if (c.Start >= caret)
                break;
        }
        if (prev < 0)
            return Bidi.ResolveParagraphIsRtl(line, baseDirection ?? options.Direction) ? total : 0f;

        return (clusterLevels[prev] & 1) == 0
            ? xLeft[prev] + widths[prev]
            : xLeft[prev];
    }

    private static int FirstCodepoint(string s, int start, int length)
    {
        if (length <= 0)
            return -1;
        Rune.DecodeFromUtf16(s.AsSpan(start, length), out var rune, out _);
        return rune.Value;
    }

    private static int LastCodepoint(string s, int start, int length)
    {
        if (length <= 0)
            return -1;
        Rune.DecodeLastFromUtf16(s.AsSpan(start, length), out var rune, out _);
        return rune.Value;
    }

    private static float ClusterAdvance(string source, GraphemeSpan cluster, in TextLayoutOptions options)
    {
        var font = options.Fonts.SelectFont(source, cluster.Start, cluster.Length);
        if (font == null)
            return 0f;
        var glyphs = new List<ShapedGlyph>(4);
        // 双向方向只影响字形排列，不影响单字素簇的总前进量（这里只用来量宽）。
        font.Shape(source, cluster.Start, cluster.Length, options.FontSize, glyphs);
        float advance = 0f;
        foreach (var glyph in glyphs)
            advance += glyph.Advance * options.LetterSpacing;
        return advance;
    }

    public string Wrap(string source, float availableWidth, in TextLayoutOptions options)
    {
        if (!options.AutoBreakLine || string.IsNullOrEmpty(source) || availableWidth <= 0f)
            return source;
        source = NormalizeNewlines(source);

        var first = First(options);
        if (first == null)
            return source;

        var clusters = TextGrapheme.Split(source);
        int count = clusters.Count;
        if (count == 0)
            return source;

        float[] widths = new float[count];
        int[] firstCp = new int[count];
        int[] lastCp = new int[count];
        bool[] isNewline = new bool[count];
        for (int i = 0; i < count; i++)
        {
            var c = clusters[i];
            string element = source.Substring(c.Start, c.Length);
            if (element is "\n" or "\r\n" or "\r")
            {
                isNewline[i] = true;
                continue;
            }
            widths[i] = ClusterAdvance(source, c, options);
            firstCp[i] = FirstCodepoint(source, c.Start, c.Length);
            lastCp[i] = LastCodepoint(source, c.Start, c.Length);
        }

        var sb = new StringBuilder(source.Length + 16);

        void AppendRange(int from, int to)
        {
            for (int i = from; i < to; i++)
                sb.Append(source, clusters[i].Start, clusters[i].Length);
        }

        int lineStart = 0;
        float current = 0f;
        int lastBreak = -1;

        for (int k = 0; k < count; k++)
        {
            if (isNewline[k])
            {
                AppendRange(lineStart, k);
                AppendRange(k, k + 1);
                lineStart = k + 1;
                current = 0f;
                lastBreak = -1;
                continue;
            }

            float w = widths[k];
            if (current > 0f && current + w > availableWidth && LineBreak.IsSpace(firstCp[k]))
            {
                // 行尾空格：挂在上一行行尾后立即断行，不要把它挤到下一行开头。
                // 但空格本身是文本末尾、或后面紧跟显式换行时，不再额外插换行（否则多出一个空行）。
                AppendRange(lineStart, k + 1);
                if (k + 1 < count && !isNewline[k + 1])
                    sb.Append('\n');
                lineStart = k + 1;
                current = 0f;
                lastBreak = -1;
                continue;
            }
            if (current > 0f && current + w > availableWidth)
            {
                // 有断行机会就断在最后一个机会处（把溢出前的那部分留在上一行），
                // 没有就硬断（超长单词/无空格长串）。
                int breakAt = lastBreak > lineStart ? lastBreak : k;
                AppendRange(lineStart, breakAt);
                sb.Append('\n');
                lineStart = breakAt;
                current = 0f;
                lastBreak = -1;
                for (int j = lineStart; j < k; j++)
                    current += widths[j];
                for (int j = lineStart + 1; j <= k; j++)
                {
                    if (!isNewline[j] && !isNewline[j - 1] && LineBreak.IsBreakAllowed(lastCp[j - 1], firstCp[j]))
                        lastBreak = j;
                }
            }

            current += w;
            if (
                k + 1 < count
                && !isNewline[k]
                && !isNewline[k + 1]
                && LineBreak.IsBreakAllowed(lastCp[k], firstCp[k + 1])
            )
                lastBreak = k + 1;
        }

        AppendRange(lineStart, count);
        return sb.ToString();
    }

    public float AscentOvershoot(string line, in TextLayoutOptions options)
    {
        if (string.IsNullOrEmpty(line))
            return 0f;

        var first = First(options);
        if (first == null)
            return 0f;

        float fs = options.FontSize;
        float minBearingY = 0f;

        ShapeLine(
            line,
            options,
            onGlyph: (font, glyph, x) =>
            {
                var bounds = font.GetGlyphBounds(glyph.GlyphId, fs);
                if (bounds.IsEmpty)
                    return;

                if (bounds.BearingY < minBearingY)
                    minBearingY = bounds.BearingY;
            }
        );

        return -minBearingY;
    }

    public void Layout(in TextLayoutOptions options, TextLayoutResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        result.Reset();

        var first = First(options);
        if (first == null)
        {
            result.HasFont = false;
            result.Complete = false;
            return;
        }

        result.HasFont = true;

        // 按显式换行拆成段落：每个段落独立解析基础方向（UAX#9 的基础方向是段落级的），
        // 再按该方向断行；自动断行插入的换行沿用所在段落的方向。
        string rawText = NormalizeNewlines(options.Text ?? "");
        var wrappedLines = new List<(string Line, ParagraphDirection Dir)>();
        {
            string[] paragraphs = rawText.Split('\n');
            var paraOptions = options;
            foreach (var para in paragraphs)
            {
                ParagraphDirection dir = ResolveParagraphBase(para, options.Direction);
                paraOptions.Direction = dir;
                string wrappedPara = Wrap(para, options.Size.X, paraOptions);
                foreach (var l in wrappedPara.Split('\n'))
                    wrappedLines.Add((l, dir));
            }
        }
        if (wrappedLines.Count == 0)
            wrappedLines.Add(("", ResolveParagraphBase("", options.Direction)));
        var joined = new System.Text.StringBuilder(rawText.Length + 16);
        for (int k = 0; k < wrappedLines.Count; k++)
        {
            if (k > 0)
                joined.Append('\n');
            joined.Append(wrappedLines[k].Line);
        }
        string text = joined.ToString();
        result.WrappedText = text;
        result.LineCount = wrappedLines.Count;

        float fs = options.FontSize;
        float ascender = first.GetAscender(fs);
        float descender = first.GetDescender(fs);
        float lineStep = first.GetLineHeight(fs) * options.LineSpacing;
        float blockHeight = ascender - descender + (wrappedLines.Count - 1) * lineStep;

        // 块宽按 wrappedLines 记录的段落方向逐行测量（与绘制同一基准方向）；
        // 不能对已自动换行的 text 再调 Measure（会按行重猜段落方向）。
        float blockWidth = 0f;
        var blockOptions = options;
        foreach (var wl in wrappedLines)
        {
            blockOptions.Direction = wl.Dir;
            blockWidth = MathF.Max(blockWidth, MeasureLine(wl.Line, blockOptions));
        }
        result.BlockSize = new Vector2(blockWidth, blockHeight);

        float baselineY =
            options.YAlignment == TextAlignment.Center
                ? (options.Size.Y - blockHeight) / 2f + ascender
            : options.YAlignment == TextAlignment.Right
                ? options.Size.Y + descender - (wrappedLines.Count - 1) * lineStep
            : ascender;

        var baseline = new Vector2(0, baselineY);

        // 供字形回调使用（不能从 in 参数在 lambda 里直接捕获）。
        Vector2 layoutSize = options.Size;
        Vector2 layoutOffset = options.Offset;
        bool anyGlyphDrawn = false;

        // 是否有字形因「资源没就绪」（纹理/ResourceSet 为 null）而画不出来。
        // 只有这种才算「不完整」；被视口剔除是合法结果（容器太小/文字跑出可视区），
        // 不能当成「重试到资源好」——否则一旦放不下就会永久标脏、缓存永远用不了。
        bool resourceMissing = false;

        var layoutOptions = options;
        for (int lineIndex = 0; lineIndex < wrappedLines.Count; lineIndex++)
        {
            string line = wrappedLines[lineIndex].Line;
            layoutOptions.Direction = wrappedLines[lineIndex].Dir;

            // 对齐宽度剔除行尾可断行空白（空格断行时留在上一行行尾悬挂，不应让整行左偏）
            int alignEnd = line.Length;
            while (alignEnd > 0)
            {
                Rune.DecodeLastFromUtf16(line.AsSpan(0, alignEnd), out var lastRune, out int consumed);
                if (consumed <= 0 || !LineBreak.IsSpace(lastRune.Value))
                    break;
                alignEnd -= consumed;
            }
            string lineForAlign = alignEnd == line.Length ? line : line[..alignEnd];
            float lineWidth = MeasureLine(lineForAlign, layoutOptions);
            baseline.X =
                options.XAlignment == TextAlignment.Left ? 0f
                : options.XAlignment == TextAlignment.Center ? (options.Size.X - lineWidth) / 2f
                : options.Size.X - lineWidth;

            // 整行已在控件上方之外：用 lineStep 而不是 descender 做下界。
            bool skipLine = baseline.Y + options.Offset.Y + lineStep < 0f;

            if (!skipLine && line.Length > 0)
            {
                float lineOriginX = baseline.X;

                float lineY = baseline.Y;

                ShapeLine(
                    lineForAlign,
                    layoutOptions,
                    onGlyph: (font, glyph, x) =>
                    {
                        // 先用不建纹理的字形度量做剔除：长行里屏幕外的字形
                        // 不应该被光栅化并永久留在字体缓存里。
                        var bounds = font.GetGlyphBounds(glyph.GlyphId, fs);
                        if (bounds.IsEmpty)
                            return;

                        var approxPos =
                            new Vector2(
                                lineOriginX + x + bounds.BearingX,
                                lineY + glyph.OffsetY + bounds.BearingY
                            ) + layoutOffset;

                        if (approxPos.X > layoutSize.X)
                            return;
                        if (approxPos.X + bounds.Width < 0f)
                            return;
                        if (approxPos.Y + bounds.Height < 0f)
                            return;
                        if (approxPos.Y > layoutSize.Y)
                            return;

                        var texture = font.GetGlyphTexture(glyph.GlyphId, fs);
                        if (texture == null)
                        {
                            resourceMissing = true;
                            return;
                        }

                        float glyphScale = fs / MathF.Max(texture.FontSize, 1f);

                        var buildPos =
                            new Vector2(
                                lineOriginX + x + texture.BearingX * glyphScale,
                                lineY + glyph.OffsetY + texture.BearingY * glyphScale
                            ) + layoutOffset;

                        var buildGlyphSize = new Vector2(
                            texture.Width * glyphScale,
                            texture.Height * glyphScale
                        );

                        if (texture.ResourceSet == null)
                        {
                            resourceMissing = true;
                            return;
                        }

                        result.Glyphs.Add(
                            new TextGlyphPlacement(
                                font,
                                glyph.GlyphId,
                                texture,
                                buildPos,
                                buildGlyphSize
                            )
                        );
                        anyGlyphDrawn = true;
                    }
                );
            }

            baseline.Y += lineStep;
        }

        result.AnyGlyphDrawn = anyGlyphDrawn;

        // 有文字却一个字形都没画出来，**且**原因里含有资源缺失：调用方不能缓存这次空结果，
        // 否则会永远停在空画面。
        // 但如果只是全部字形被视口剔除（容器太小 / 文字在可视区之外），
        // 这是合法空结果 —— 缓存它是正确的：尺寸进了缓存键，变大时会自动重建。
        result.Complete =
            anyGlyphDrawn
            || string.IsNullOrWhiteSpace(text)
            || !resourceMissing;
    }
}
