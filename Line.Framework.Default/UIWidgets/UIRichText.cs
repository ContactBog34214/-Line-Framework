using System.Numerics;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.UI.Text;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 富文本控件：用 <see cref="RichTextParser"/> 的标记（&lt;b&gt;/&lt;i&gt;/&lt;color&gt;/&lt;size&gt;/&lt;font&gt;/&lt;br&gt;）
/// 排版并绘制多段不同样式的文字。
/// <para>
/// 排版：按字素簇切分，按 <see cref="LineBreak"/> 的断行机会换行；宽度与绘制使用同一套
/// 「同样式 run 整形」逻辑（含双向级别的 run 切分与 L2 重排），所以换行/对齐与实际字形一致。
/// 粗体/斜体是合成效果（粗体双绘偏移、斜体切变），颜色/字号/字体按 span 生效。
/// </para>
/// </summary>
public sealed class UIRichText : UIWidget
{
    private readonly List<string> _fontId = [];
    private readonly Dictionary<string, Font> _fontCache = [];
    private readonly HashSet<string> _reportedIds = [];
    private IResourceProvider cacheProvider;
    private bool _reportedNoFont;

    private DynamicValue<string> _text = new(string.Empty);
    private DynamicValue<RgbaFloat> _color = new(new RgbaFloat(1f, 1f, 1f, 1f));
    private DynamicValue<float> _fontSize = new(16f);

    public UIRichText(ResourceManager manager = null)
    {
        ResourceProvider = manager;
        foreach (var s in new[] { "Default", "Main", "default" })
            _fontId.Add(s);
    }

    public IResourceProvider ResourceProvider { get; set; }

    /// <summary>带标记的文本内容。</summary>
    public DynamicValue<string> Text
    {
        get => _text;
        set => _text = value ?? new DynamicValue<string>(string.Empty);
    }

    /// <summary>基色（span 未指定颜色时使用）。</summary>
    public DynamicValue<RgbaFloat> color
    {
        get => _color;
        set => _color = value ?? new DynamicValue<RgbaFloat>(new RgbaFloat(1f, 1f, 1f, 1f));
    }

    /// <summary>基准字号（<c>&lt;size&gt;</c> 是相对它的倍率）。</summary>
    public DynamicValue<float> FontSize
    {
        get => _fontSize;
        set => _fontSize = value ?? new DynamicValue<float>(16f);
    }

    /// <summary>字体资源 id 回退链（可为空：全部靠 &lt;font&gt; 标签指定）。</summary>
    public List<string> FontId
    {
        get => _fontId;
        set
        {
            _fontId.Clear();
            if (value != null)
                _fontId.AddRange(value);
            _fontCache.Clear();
        }
    }

    public bool AutoBreakLine { get; set; } = true;

    public float LineSpacing { get; set; } = 1.2f;

    public float LetterSpacing { get; set; } = 1f;

    public Alignment XAlignment { get; set; } = Alignment.Left;

    public Alignment YAlignment { get; set; } = Alignment.Left;

    /// <summary>去掉标记后的纯文本。</summary>
    public string PlainText => RichTextParser.ToPlainText(_text.Value ?? string.Empty);

    /// <inheritdoc/>
    public override bool CanScale => true;

    #region 字体

    private IResourceProvider ResolveProvider()
    {
        IResourceProvider provider = ResourceProvider;
        if (provider == null && !TryGetContextCapability(out provider))
            provider = null;
        if (!ReferenceEquals(provider, cacheProvider))
        {
            cacheProvider = provider;
            _fontCache.Clear();
        }
        return provider;
    }

    private Font TryGetFont(string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        if (_fontCache.TryGetValue(id, out var cached))
            return cached;

        var provider = ResolveProvider();
        if (provider == null)
            return null;
        try
        {
            var f = provider.GetResource<Font>(id).GetAwaiter().GetResult();
            if (f != null)
                _fontCache[id] = f;
            return f;
        }
        catch (Exception ex)
        {
            if (_reportedIds.Add(id))
                Log.Error($"[UIRichText] failed to get font '{id}': {ex.Message}");
            return null;
        }
    }

    private Font FirstFont()
    {
        foreach (var id in _fontId)
        {
            var f = TryGetFont(id);
            if (f != null)
                return f;
        }
        return null;
    }

    private Font PickFont(RichTextSpan span, string cluster)
    {
        if (!string.IsNullOrEmpty(span.Style.FontId))
        {
            var f = TryGetFont(span.Style.FontId);
            if (f != null)
                return f;
        }

        int cp = cluster.Length > 0 ? char.ConvertToUtf32(cluster, 0) : 0;
        Font fallback = null;
        foreach (var id in _fontId)
        {
            var candidate = TryGetFont(id);
            if (candidate == null)
                continue;
            if (candidate.HasGlyph(cp))
                return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }

    #endregion

    #region 整形与绘制

    private struct Token
    {
        public Font Font;
        public float Size;
        public RgbaFloat Color;
        public bool Bold;
        public bool Italic;
        public string Text;
        public int FirstCp;
        public int LastCp;
        public bool Newline;
    }

    private sealed class VisualRun
    {
        public Font Font;
        public float Size;
        public RgbaFloat Color;
        public bool Bold;
        public bool Italic;
        public List<ShapedGlyph> Glyphs;
        public float Width;
    }

    private sealed class Line
    {
        public List<Token> Tokens = [];
        public float Width;
        public float Ascent;
        public float Height;
    }

    private static bool SameStyle(in Token a, in Token b) =>
        ReferenceEquals(a.Font, b.Font)
        && a.Size == b.Size
        && a.Color.Equals(b.Color)
        && a.Bold == b.Bold
        && a.Italic == b.Italic;

    /// <summary>
    /// 把一行 token 按「样式」分组，每组内按 bidi 级别切 subrun 整形并 L2 重排，
    /// 返回视觉顺序的 run 列表。测量与绘制共用它，保证换行/对齐与实际字形一致。
    /// </summary>
    private List<VisualRun> BuildVisualRuns(List<Token> tokens)
    {
        List<VisualRun> result = [];
        int index = 0;
        while (index < tokens.Count)
        {
            var first = tokens[index];
            int groupStart = index;
            index++;
            while (index < tokens.Count && SameStyle(tokens[index], first))
                index++;

            // 组内文本与每个 token 的起始偏移
            StringBuilder sb = new();
            List<int> offsets = new(index - groupStart);
            for (int k = groupStart; k < index; k++)
            {
                offsets.Add(sb.Length);
                sb.Append(tokens[k].Text);
            }
            string text = sb.ToString();
            if (text.Length == 0)
                continue;

            int[] levels = Bidi.ComputeLevels(text, ParagraphDirection.Auto);

            // 按 bidi 级别切 subrun
            List<VisualRun> subruns = [];
            int t = groupStart;
            while (t < index)
            {
                int lvl = levels[Math.Clamp(offsets[t - groupStart], 0, levels.Length - 1)];
                int startChar = offsets[t - groupStart];
                int endToken = t + 1;
                while (
                    endToken < index
                    && levels[Math.Clamp(offsets[endToken - groupStart], 0, levels.Length - 1)] == lvl
                )
                    endToken++;
                int endChar = endToken < index ? offsets[endToken - groupStart] : text.Length;
                int len = endChar - startChar;
                if (len > 0)
                {
                    var glyphs = new List<ShapedGlyph>(len);
                    first.Font.Shape(text, startChar, len, first.Size, (lvl & 1) == 1, glyphs);
                    float width = 0f;
                    foreach (var g in glyphs)
                        width += g.Advance * LetterSpacing;
                    subruns.Add(
                        new VisualRun
                        {
                            Font = first.Font,
                            Size = first.Size,
                            Color = first.Color,
                            Bold = first.Bold,
                            Italic = first.Italic,
                            Glyphs = glyphs,
                            Width = width,
                        }
                    );
                }
                t = endToken;
            }

            // L2 重排（按 subrun 的级别）
            int subCount = subruns.Count;
            if (subCount > 1)
            {
                int subLevel = 0;
                int[] subLevels = new int[subCount];
                int r = 0;
                t = groupStart;
                while (t < index)
                {
                    int lvl = levels[Math.Clamp(offsets[t - groupStart], 0, levels.Length - 1)];
                    int startChar = offsets[t - groupStart];
                    int endToken = t + 1;
                    while (
                        endToken < index
                        && levels[Math.Clamp(offsets[endToken - groupStart], 0, levels.Length - 1)] == lvl
                    )
                        endToken++;
                    if (endToken < index ? offsets[endToken - groupStart] > startChar : text.Length > startChar)
                        subLevels[r++] = lvl;
                    t = endToken;
                }

                int maxLevel = 0,
                    minOdd = int.MaxValue;
                for (int i = 0; i < subCount; i++)
                {
                    maxLevel = Math.Max(maxLevel, subLevels[i]);
                    if ((subLevels[i] & 1) == 1)
                        minOdd = Math.Min(minOdd, subLevels[i]);
                }
                int[] order = new int[subCount];
                for (int i = 0; i < subCount; i++)
                    order[i] = i;
                for (int lvl = maxLevel; lvl >= 1 && lvl >= minOdd; lvl--)
                {
                    int i = 0;
                    while (i < subCount)
                    {
                        if (subLevels[order[i]] < lvl)
                        {
                            i++;
                            continue;
                        }
                        int j = i;
                        while (j + 1 < subCount && subLevels[order[j + 1]] >= lvl)
                            j++;
                        for (int a = i, b = j; a < b; a++, b--)
                            (order[a], order[b]) = (order[b], order[a]);
                        i = j + 1;
                    }
                }
                for (int i = 0; i < subCount; i++)
                    result.Add(subruns[order[i]]);
            }
            else
            {
                result.AddRange(subruns);
            }
        }
        return result;
    }

    private float MeasureTokens(List<Token> tokens)
    {
        float width = 0f;
        foreach (var run in BuildVisualRuns(tokens))
            width += run.Width;
        return width;
    }

    private static bool SameColor(in RgbaFloat a, in RgbaFloat b) =>
        a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;

    private void DrawGlyph(
        IVertexWriter writer,
        Vector2 position,
        Vector2 size,
        RgbaFloat color,
        IResourceSet resourceSet,
        bool bold,
        bool italic
    )
    {
        if (!italic)
        {
            writer.Quad(position, size, color, resourceSet);
            if (bold)
            {
                float dx = MathF.Max(0.5f, size.Y * 0.04f);
                writer.Quad(position + new Vector2(dx, 0f), size, color, resourceSet);
            }
            return;
        }

        // 合成斜体：对字形四边形做切变（顶部相对底部右移）
        float slant = size.Y * 0.2f;
        int passes = bold ? 2 : 1;
        float boldDx = MathF.Max(0.5f, size.Y * 0.04f);
        for (int p = 0; p < passes; p++)
        {
            Vector2 o = p == 0 ? position : position + new Vector2(boldDx, 0f);
            var tl = new Vertex(
                new Vector2(o.X + slant, o.Y),
                color,
                new Vector2(0f, 0f),
                resourceSet
            );
            var tr = new Vertex(
                new Vector2(o.X + size.X + slant, o.Y),
                color,
                new Vector2(1f, 0f),
                resourceSet
            );
            var bl = new Vertex(
                new Vector2(o.X, o.Y + size.Y),
                color,
                new Vector2(0f, 1f),
                resourceSet
            );
            var br = new Vertex(
                new Vector2(o.X + size.X, o.Y + size.Y),
                color,
                new Vector2(1f, 1f),
                resourceSet
            );
            writer.Quad(tl, tr, bl, br);
        }
    }

    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        if (_fontId.Count == 0 && string.IsNullOrEmpty(_text.Value))
            return;

        var first = FirstFont();
        if (first == null)
        {
            ContentIncomplete = true;
            if (!_reportedNoFont)
            {
                _reportedNoFont = true;
                Log.Debug(
                    $"[UIRichText] '{Name}' has no usable font (ids=[{string.Join(",", _fontId)}]); will retry every frame.",
                    foldKey: "UIRichText.NoFont"
                );
            }
            return;
        }
        _reportedNoFont = false;

        float scale = MathF.Max(RenderScale, 0.01f);
        float baseSize = MathF.Max(_fontSize.Value, 1f) * scale;
        var baseColor = _color.Value;
        string source = _text.Value ?? string.Empty;
        var spans = RichTextParser.Parse(source);

        // ---- 1) 切成字素簇 token ----
        List<Token> tokens = [];
        foreach (var span in spans)
        {
            float spanSize = baseSize * MathF.Max(span.Style.FontScale, 0.01f);
            var spanColor = span.Style.Color ?? baseColor;
            string text = span.Text;
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '\n')
                {
                    tokens.Add(new Token { Newline = true });
                    i++;
                    continue;
                }
                int next = TextGrapheme.Next(text, i);
                if (next <= i)
                    next = i + 1;
                string cluster = text.Substring(i, next - i);
                var font = PickFont(span, cluster);
                if (font == null)
                {
                    i = next;
                    continue;
                }
                int firstCp = char.ConvertToUtf32(cluster, 0);
                int lastCp = char.ConvertToUtf32(
                    cluster,
                    cluster.Length - (char.IsLowSurrogate(cluster[^1]) ? 2 : 1)
                );
                tokens.Add(
                    new Token
                    {
                        Font = font,
                        Size = spanSize,
                        Color = spanColor,
                        Bold = span.Style.Bold,
                        Italic = span.Style.Italic,
                        Text = cluster,
                        FirstCp = firstCp,
                        LastCp = lastCp,
                    }
                );
                i = next;
            }
        }

        // ---- 2) 断行（用与实际绘制相同的整形逻辑测量宽度）----
        List<Line> lines = [];
        Line current = new();

        void FinishLine()
        {
            float ascent = 0f;
            float height = 0f;
            foreach (var t in current.Tokens)
            {
                ascent = MathF.Max(ascent, t.Font.GetAscender(t.Size));
                height = MathF.Max(height, t.Font.GetLineHeight(t.Size));
            }
            current.Ascent = ascent;
            current.Height = height > 0 ? height : baseSize * LineSpacing;
            current.Width = MeasureTokens(current.Tokens);
            lines.Add(current);
            current = new Line();
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Newline)
            {
                FinishLine();
                continue;
            }

            bool overflow = false;
            if (AutoBreakLine && current.Tokens.Count > 0)
            {
                var prospective = new List<Token>(current.Tokens.Count + 1);
                prospective.AddRange(current.Tokens);
                prospective.Add(t);
                overflow = MeasureTokens(prospective) > size.X;
            }
            if (overflow)
            {
                // 行尾空格挂上一行
                if (LineBreak.IsSpace(t.FirstCp))
                {
                    current.Tokens.Add(t);
                    FinishLine();
                    continue;
                }

                int breakAt = -1;
                for (int k = current.Tokens.Count - 1; k >= 1; k--)
                {
                    if (LineBreak.IsBreakAllowed(current.Tokens[k - 1].LastCp, current.Tokens[k].FirstCp))
                    {
                        breakAt = k;
                        break;
                    }
                }

                if (breakAt > 0)
                {
                    List<Token> carry = current.Tokens.GetRange(
                        breakAt,
                        current.Tokens.Count - breakAt
                    );
                    current.Tokens.RemoveRange(breakAt, current.Tokens.Count - breakAt);
                    FinishLine();
                    current.Tokens.AddRange(carry);
                }
                else
                {
                    FinishLine();
                }
            }

            current.Tokens.Add(t);
        }
        if (current.Tokens.Count > 0 || lines.Count == 0)
            FinishLine();

        // ---- 3) 垂直位置 ----
        float totalHeight = 0f;
        for (int i = 0; i < lines.Count; i++)
            totalHeight += lines[i].Height * LineSpacing;

        float y = YAlignment switch
        {
            Alignment.Center => (size.Y - totalHeight) / 2f,
            Alignment.Right => size.Y - totalHeight,
            _ => 0f,
        };

        bool resourceMissing = false;
        bool anyGlyph = false;

        foreach (var line in lines)
        {
            float x = XAlignment switch
            {
                Alignment.Center => (size.X - line.Width) / 2f,
                Alignment.Right => size.X - line.Width,
                _ => 0f,
            };
            float baseline = y + line.Ascent * LineSpacing;

            foreach (var run in BuildVisualRuns(line.Tokens))
            {
                float runX = 0f;
                foreach (var glyph in run.Glyphs)
                {
                    float advance = glyph.Advance * LetterSpacing;
                    var bounds = run.Font.GetGlyphBounds(glyph.GlyphId, run.Size);
                    if (!bounds.IsEmpty)
                    {
                        var texture = run.Font.GetGlyphTexture(glyph.GlyphId, run.Size);
                        if (texture == null || texture.ResourceSet == null)
                        {
                            resourceMissing = true;
                        }
                        else
                        {
                            float glyphScale = run.Size / MathF.Max(texture.FontSize, 1f);
                            var position = new Vector2(
                                MathF.Round(x + runX + texture.BearingX * glyphScale),
                                MathF.Round(baseline + glyph.OffsetY + texture.BearingY * glyphScale)
                            );
                            var glyphSize = new Vector2(
                                texture.Width * glyphScale,
                                texture.Height * glyphScale
                            );
                            var col = texture.IsColor
                                ? new RgbaFloat(1f, 1f, 1f, run.Color.A)
                                : run.Color;
                            DrawGlyph(
                                writer,
                                position,
                                glyphSize,
                                col,
                                texture.ResourceSet,
                                run.Bold,
                                run.Italic
                            );
                            anyGlyph = true;
                        }
                    }
                    runX += advance;
                }
                x += run.Width;
            }

            y += line.Height * LineSpacing;
        }

        if (!anyGlyph && !string.IsNullOrWhiteSpace(source) && resourceMissing)
            ContentIncomplete = true;
    }

    #endregion
}
