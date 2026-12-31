using System.Numerics;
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
/// 排版在控件内部完成：按字素簇测量、按 <see cref="LineBreak"/> 的断行机会换行，
/// 同一行内连续同字体同字号的文本合并成一次 HarfBuzz 整形（保证阿拉伯文等连写正确）。
/// 字体解析走资源提供者（显式 <see cref="ResourceProvider"/> 或所属容器的
/// <see cref="IResourceProvider"/> 能力），与 <see cref="UIText"/> 相同。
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

    /// <summary>上一个被 `<br>` 生成了换行之后，去掉标记的纯文本。</summary>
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

    #region 排版与绘制

    private struct Token
    {
        public Font Font;
        public float Size;
        public RgbaFloat Color;
        public string Text;
        public float Advance;
        public int FirstCp;
        public int LastCp;
        public bool Newline;
    }

    private sealed class Line
    {
        public List<Token> Tokens = [];
        public float Width;
        public float Ascent;
        public float Height;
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
                var shaped = new List<ShapedGlyph>(4);
                font.Shape(cluster, 0, cluster.Length, spanSize, shaped);
                float advance = 0f;
                foreach (var g in shaped)
                    advance += g.Advance * LetterSpacing;

                int firstCp = char.ConvertToUtf32(cluster, 0);
                int lastCp = char.ConvertToUtf32(cluster, cluster.Length - (char.IsLowSurrogate(cluster[^1]) ? 2 : 1));
                tokens.Add(
                    new Token
                    {
                        Font = font,
                        Size = spanSize,
                        Color = spanColor,
                        Text = cluster,
                        Advance = advance,
                        FirstCp = firstCp,
                        LastCp = lastCp,
                    }
                );
                i = next;
            }
        }

        // ---- 2) 断行 ----
        List<Line> lines = [];
        Line current = new();
        float currentWidth = 0f;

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
            current.Width = currentWidth;
            lines.Add(current);
            current = new Line();
            currentWidth = 0f;
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Newline)
            {
                FinishLine();
                continue;
            }

            bool overflow = currentWidth > 0f && currentWidth + t.Advance > size.X;
            if (overflow && AutoBreakLine)
            {
                // 行尾空格挂上一行
                if (LineBreak.IsSpace(t.FirstCp))
                {
                    current.Tokens.Add(t);
                    currentWidth += t.Advance;
                    FinishLine();
                    continue;
                }

                // 找当前行最后一个断行机会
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
                    List<Token> carry = current.Tokens.GetRange(breakAt, current.Tokens.Count - breakAt);
                    current.Tokens.RemoveRange(breakAt, current.Tokens.Count - breakAt);
                    FinishLine();
                    current.Tokens.AddRange(carry);
                    currentWidth = 0f;
                    foreach (var c in carry)
                        currentWidth += c.Advance;
                }
                else
                {
                    FinishLine();
                }
            }

            current.Tokens.Add(t);
            currentWidth += t.Advance;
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

            // 同一行里连续同字体同字号的 token 合并成一次整形（保证连写）
            int index = 0;
            while (index < line.Tokens.Count)
            {
                var font = line.Tokens[index].Font;
                float tokenSize = line.Tokens[index].Size;
                var tokenColor = line.Tokens[index].Color;
                int end = index;
                var sb = new System.Text.StringBuilder();
                while (
                    end < line.Tokens.Count
                    && ReferenceEquals(line.Tokens[end].Font, font)
                    && line.Tokens[end].Size == tokenSize
                )
                {
                    sb.Append(line.Tokens[end].Text);
                    end++;
                }

                string runText = sb.ToString();
                bool rtl = Bidi.ResolveParagraphIsRtl(runText, ParagraphDirection.Auto);
                var glyphs = new List<ShapedGlyph>(runText.Length);
                font.Shape(runText, 0, runText.Length, tokenSize, rtl, glyphs);

                float runX = 0f;
                foreach (var glyph in glyphs)
                {
                    float advance = glyph.Advance * LetterSpacing;
                    var bounds = font.GetGlyphBounds(glyph.GlyphId, tokenSize);
                    if (!bounds.IsEmpty)
                    {
                        var texture = font.GetGlyphTexture(glyph.GlyphId, tokenSize);
                        if (texture == null)
                        {
                            resourceMissing = true;
                        }
                        else if (texture.ResourceSet == null)
                        {
                            resourceMissing = true;
                        }
                        else
                        {
                            float glyphScale = tokenSize / MathF.Max(texture.FontSize, 1f);
                            var position = new Vector2(
                                MathF.Round(x + runX + texture.BearingX * glyphScale),
                                MathF.Round(baseline + glyph.OffsetY + texture.BearingY * glyphScale)
                            );
                            var glyphSize = new Vector2(
                                texture.Width * glyphScale,
                                texture.Height * glyphScale
                            );
                            var col = texture.IsColor
                                ? new RgbaFloat(1f, 1f, 1f, tokenColor.A)
                                : tokenColor;
                            writer.Quad(position, glyphSize, col, texture.ResourceSet);
                            anyGlyph = true;
                        }
                    }
                    runX += advance;
                }

                index = end;
            }

            y += line.Height * LineSpacing;
        }

        if (!anyGlyph && !string.IsNullOrWhiteSpace(source) && resourceMissing)
            ContentIncomplete = true;
    }

    #endregion
}
