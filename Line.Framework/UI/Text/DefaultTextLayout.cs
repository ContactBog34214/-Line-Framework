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

    /// <summary>
    /// 对一行中的连续同字体文本做整形，返回行宽（构建空间）。
    /// </summary>
    private static float ShapeLine(
        string line,
        in TextLayoutOptions options,
        Action<ITextFont, ShapedGlyph, float> onGlyph = null
    )
    {
        if (string.IsNullOrEmpty(line))
            return 0f;

        float fs = options.FontSize;
        float letterSpacing = options.LetterSpacing;
        float width = 0f;
        var clusters = TextGrapheme.Split(line);
        var scratch = new List<ShapedGlyph>(Math.Max(8, line.Length));
        int runStart = 0;
        ITextFont runFont = null;

        void Flush(int end)
        {
            int length = end - runStart;
            if (runFont == null || length <= 0)
                return;

            runFont.Shape(line, runStart, length, fs, scratch);

            // HarfBuzz 的输出已经是视觉顺序：RTL 文本的 cluster 会反向，
            // 这里按左→右累加正好得到正确的视觉排列，不要再按 cluster 反转。
            float runX = 0f;
            foreach (var glyph in scratch)
            {
                float advance = glyph.Advance * letterSpacing;
                onGlyph?.Invoke(runFont, glyph, width + runX + glyph.OffsetX);
                runX += advance;
            }

            width += runX;
        }

        foreach (var cluster in clusters)
        {
            var font = options.Fonts.SelectFont(line, cluster.Start, cluster.Length);
            if (!ReferenceEquals(font, runFont))
            {
                Flush(cluster.Start);
                runFont = font;
                runStart = cluster.Start;
            }
        }

        Flush(line.Length);
        return width;
    }

    private static float MeasureLine(string line, in TextLayoutOptions options) =>
        ShapeLine(line, options);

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

        float maxWidth = 0f;
        int lineCount = 1;

        int lineStart = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n')
                continue;

            maxWidth = MathF.Max(maxWidth, MeasureLine(text[lineStart..i], options));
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

        index = SnapIndex(text, index);

        string before = text[..index];
        string[] lines = before.Split('\n');
        string currentLine = lines.Length > 0 ? lines[^1] : "";

        float x = MeasureLine(currentLine, options);
        float y = Math.Max(lines.Length - 1, 0) * LineStep(options);

        return new Vector2(x, y);
    }

    public string Wrap(string source, float availableWidth, in TextLayoutOptions options)
    {
        if (!options.AutoBreakLine || string.IsNullOrEmpty(source) || availableWidth <= 0f)
            return source;

        var first = First(options);
        if (first == null)
            return source;

        float fs = options.FontSize;
        var sb = new StringBuilder(source.Length + 16);
        float current = 0f;

        foreach (var cluster in TextGrapheme.Split(source))
        {
            string element = source.Substring(cluster.Start, cluster.Length);

            if (element is "\n" or "\r\n")
            {
                sb.Append(element);
                current = 0f;
                continue;
            }

            var font = options.Fonts.SelectFont(source, cluster.Start, cluster.Length);
            float advance = 0f;

            if (font != null)
            {
                var glyphs = new List<ShapedGlyph>(4);
                font.Shape(element, 0, element.Length, fs, glyphs);

                foreach (var glyph in glyphs)
                    advance += glyph.Advance * options.LetterSpacing;
            }

            if (current > 0f && current + advance > availableWidth)
            {
                sb.Append('\n');
                current = 0f;
            }

            sb.Append(element);
            current += advance;
        }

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

        string text = Wrap(options.Text ?? "", options.Size.X, options);
        result.WrappedText = text;

        string[] lines = text.Split('\n');
        if (lines.Length == 0)
            lines = [""];
        result.LineCount = lines.Length;

        float fs = options.FontSize;
        float ascender = first.GetAscender(fs);
        float descender = first.GetDescender(fs);
        float lineStep = first.GetLineHeight(fs) * options.LineSpacing;
        float blockHeight = ascender - descender + (lines.Length - 1) * lineStep;

        result.BlockSize = new Vector2(Measure(text, options).X, blockHeight);

        float baselineY =
            options.YAlignment == TextAlignment.Center
                ? (options.Size.Y - blockHeight) / 2f + ascender
            : options.YAlignment == TextAlignment.Right
                ? options.Size.Y + descender - (lines.Length - 1) * lineStep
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

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex];

            float lineWidth = MeasureLine(line, options);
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
                    line,
                    options,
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
