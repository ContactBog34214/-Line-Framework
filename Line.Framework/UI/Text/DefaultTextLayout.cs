using System;
using System.Numerics;
using System.Text;
using Line.Framework.Resource.Graphic;

namespace Line.Framework.UI.Text;

/// <summary>
/// 默认排版实现：行为与原先写在 <c>UIText</c> 里的逻辑一致，
/// 只是把“取字形 / 写顶点”的边界拆开 —— 这里只产出字形位置，
/// 具体后端负责把 <see cref="TextGlyphPlacement.Glyph"/> 写成四边形。
/// </summary>
public sealed class DefaultTextLayout : ITextLayout
{
    private static float AdvanceOf(Font font, char c, float fontSize, float letterSpacing) =>
        (c == ' ' ? font.SpaceWidth * fontSize : font.GetGlyphAdvance(c, fontSize))
        * letterSpacing;

    private static Font First(in TextLayoutOptions options) => options.Fonts?.FirstFont;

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
        float current = 0f;
        int lineCount = 1;

        foreach (char c in text)
        {
            if (c == '\n')
            {
                maxWidth = MathF.Max(maxWidth, current);
                current = 0f;
                lineCount++;
                continue;
            }

            var font = options.Fonts.SelectFont(c);
            if (font == null)
                continue;

            current += AdvanceOf(font, c, fs, options.LetterSpacing);
        }

        maxWidth = MathF.Max(maxWidth, current);

        float height =
            first.GetAscender(fs)
            - first.GetDescender(fs)
            + (lineCount - 1) * first.GetLineHeight(fs) * options.LineSpacing;

        return new Vector2(maxWidth, height);
    }

    public Vector2 IndexPosition(string text, int index, in TextLayoutOptions options)
    {
        if (string.IsNullOrEmpty(text))
            return Vector2.Zero;

        index = Math.Clamp(index, 0, text.Length);

        string before = text[..index];
        string[] lines = before.Split('\n');
        string currentLine = lines.Length > 0 ? lines[^1] : "";

        float x = Measure(currentLine, options).X;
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

        foreach (char c in source)
        {
            if (c == '\n')
            {
                sb.Append('\n');
                current = 0f;
                continue;
            }

            var font = options.Fonts.SelectFont(c);
            if (font == null)
            {
                // 字体还没就绪时不要猜，原样保留。
                sb.Append(c);
                continue;
            }

            float advance = AdvanceOf(font, c, fs, options.LetterSpacing);

            if (current > 0f && current + advance > availableWidth)
            {
                sb.Append('\n');
                current = 0f;
            }

            sb.Append(c);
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

        foreach (char c in line)
        {
            if (c == ' ' || c == '\n')
                continue;

            var font = options.Fonts.SelectFont(c);
            if (font == null)
                continue;

            var glyph = font.GetFontTexture(c, fs).GetAwaiter().GetResult();
            if (glyph == null || glyph.Width == 0)
                continue;

            float scale = fs / MathF.Max(glyph.FontSize, 1f);
            float bearing = glyph.BearingY * scale;

            if (bearing < minBearingY)
                minBearingY = bearing;
        }

        return -minBearingY;
    }

    public void Layout(in TextLayoutOptions options, TextLayoutResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        result.Reset();

        var first = First(options);
        if (first == null)
        {
            // 字体没就绪：空结果且不完整，调用方必须重试。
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
        ResetLineX(lines[0], ref baseline, options);

        int lineIndex = 0;
        bool skipLine = false;
        bool anyGlyphDrawn = false;

        foreach (char c in text)
        {
            if (c == '\n')
            {
                lineIndex++;
                if (lineIndex >= lines.Length)
                    break;

                baseline.Y += lineStep;
                ResetLineX(lines[lineIndex], ref baseline, options);
                skipLine = false;
                continue;
            }

            if (skipLine)
                continue;

            // 整行已在控件上方之外：用 lineStep 而不是 descender 做下界，
            // 否则刚滚出一点点、底部仍可见的行会被提前整行剔除。
            if (baseline.Y + options.Offset.Y + lineStep < 0f)
                continue;

            if (c == ' ')
            {
                var spaceFont = options.Fonts.SelectFont(c);
                baseline.X +=
                    spaceFont != null
                        ? spaceFont.SpaceWidth * fs * options.LetterSpacing
                        : fs * 0.25f * options.LetterSpacing;
                continue;
            }

            var font = options.Fonts.SelectFont(c);
            if (font == null)
                continue;

            var glyph = font.GetFontTexture(c, fs).GetAwaiter().GetResult();
            if (glyph == null)
            {
                // 字形建不出来（资源正在释放等）：推进光标，别把后面的字挤在一起。
                baseline.X += font.GetGlyphAdvance(c, fs) * options.LetterSpacing;
                continue;
            }

            // glyph 的 bitmap 按 ceil(buildFontSize) 光栅化，这里换算到构建字号。
            float glyphScale = fs / MathF.Max(glyph.FontSize, 1f);

            var buildPos =
                new Vector2(
                    baseline.X + glyph.BearingX * glyphScale,
                    baseline.Y + glyph.BearingY * glyphScale
                ) + options.Offset;

            var buildGlyphSize = new Vector2(glyph.Width * glyphScale, glyph.Height * glyphScale);

            bool draw = true;
            if (buildPos.X > options.Size.X)
            {
                draw = false;
                skipLine = true;
            }
            if (buildPos.X + buildGlyphSize.X < 0f)
                draw = false;
            if (buildPos.Y + buildGlyphSize.Y < 0f)
                draw = false;
            if (buildPos.Y > options.Size.Y)
                draw = false;

            if (draw && glyph.ResourceSet != null)
            {
                result.Glyphs.Add(
                    new TextGlyphPlacement(font, c, glyph, buildPos, buildGlyphSize)
                );
                anyGlyphDrawn = true;
            }

            baseline.X += glyph.Advance * glyphScale * options.LetterSpacing;
        }

        result.AnyGlyphDrawn = anyGlyphDrawn;

        // 有文字却一个字形都没画出来（字体句柄为空 / 纹理未就绪）：
        // 调用方不能缓存这次空结果。
        result.Complete = anyGlyphDrawn || string.IsNullOrWhiteSpace(text);
    }

    private void ResetLineX(string line, ref Vector2 baseline, in TextLayoutOptions options)
    {
        if (options.XAlignment == TextAlignment.Left)
        {
            baseline.X = 0f;
            return;
        }

        float width = Measure(line, options).X;
        baseline.X =
            options.XAlignment == TextAlignment.Center
                ? (options.Size.X - width) / 2f
                : options.Size.X - width;
    }
}
