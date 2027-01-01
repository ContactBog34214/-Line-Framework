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
    private bool _fontPending;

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
            // 不阻塞渲染线程：资源尚未加载完成时返回 null，并置 _fontPending 让下一帧重试
            // （调用方会因 ContentIncomplete 触发重建；死锁/每帧卡顿风险都随之避免）。
            var task = provider.GetResource<Font>(id);
            if (!task.IsCompleted)
            {
                _fontPending = true;
                return null;
            }
            var f = task.Result;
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

    private Font PickFont(RichTextSpan span, string cluster)
    {
        if (!string.IsNullOrEmpty(span.Style.FontId))
        {
            var f = TryGetFont(span.Style.FontId);
            if (f != null)
                return f;
        }

        int cp = FirstCodePoint(cluster);
        bool emojiPresentation = IsEmojiPresentation(cluster);
        Font anyFallback = null;
        Font glyphFallback = null;
        foreach (var id in _fontId)
        {
            var candidate = TryGetFont(id);
            if (candidate == null)
                continue;
            // 彩色呈现的序列（©️、1️⃣、ZWJ/国旗/肤色）优先交给带彩色表的字体，
            // 即使前面的文字字体也有 base 字形。
            if (emojiPresentation && candidate.HasGlyph(cp) && candidate.HasColorGlyphs)
                return candidate;
            if (candidate.HasGlyph(cp))
            {
                if (!emojiPresentation)
                    return candidate;
                glyphFallback ??= candidate;
            }
            else
            {
                anyFallback ??= candidate;
            }
        }
        // 含字形的回退优先于仅"能拿到字体对象"的兜底：否则先出现的缺字字体会被锁定成回退，
        // 后面真正含字形的字体反而用不到（缺字方块）。
        return glyphFallback ?? anyFallback;
    }

    /// <summary>簇首码点（容错：孤立代理项按码元值返回，不抛异常）。</summary>
    private static int FirstCodePoint(string cluster)
    {
        if (string.IsNullOrEmpty(cluster))
            return 0;
        if (char.IsHighSurrogate(cluster[0]) && cluster.Length > 1 && char.IsLowSurrogate(cluster[1]))
            return char.ConvertToUtf32(cluster, 0);
        return cluster[0];
    }

    /// <summary>簇尾码点（容错：孤立代理项按码元值返回，不抛异常）。</summary>
    private static int LastCodePoint(string cluster)
    {
        if (string.IsNullOrEmpty(cluster))
            return 0;
        int last = cluster.Length - 1;
        if (char.IsLowSurrogate(cluster[last]) && last >= 1 && char.IsHighSurrogate(cluster[last - 1]))
            return char.ConvertToUtf32(cluster, last - 1);
        return cluster[last];
    }

    /// <summary>是否为彩色呈现的 emoji 序列（VS16 / ZWJ / keycap / 肤色 / 国旗 / emoji 基字形）。</summary>
    private static bool IsEmojiPresentation(string cluster)
    {
        bool emojiBase = false;
        foreach (var rune in cluster.EnumerateRunes())
        {
            int v = rune.Value;
            if (
                v == 0xFE0F
                || v == 0x200D
                || v == 0x20E3
                || (v >= 0x1F3FB && v <= 0x1F3FF)
                || (v >= 0x1F1E6 && v <= 0x1F1FF)
            )
                return true;
            if ((v >= 0x1F000 && v <= 0x1FAFF) || (v >= 0x2600 && v <= 0x27BF))
                emojiBase = true;
        }
        return emojiBase;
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
        public float ApproxWidth; // 单簇独立整形的宽度（断行估算用，避免每 token 重整行）
        public int Paragraph; // 所属段落序号（按换行切分，段落基础方向逐段解析）
    }

    private sealed class VisualRun
    {
        public Font Font;
        public float Size;
        public RgbaFloat Color;
        public bool Bold;
        public bool Italic;
        public int Level;
        public List<ShapedGlyph> Glyphs;
        public float Width;
    }

    private sealed class Line
    {
        public List<Token> Tokens = [];
        public List<Token> DrawTokens = []; // 绘制用：剔除行尾可断空格（避免 RTL 对齐偏移）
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
    /// 把一行 token 先对整行文本做一次 bidi 级别计算，再按「样式 + 级别」切 subrun 整形，
    /// 最后按整行做 L2 重排，返回视觉顺序的 run 列表。
    /// 测量与绘制共用它，保证换行/对齐/样式混排与双向（RTL/LTR）顺序与实际字形一致。
    /// </summary>
    private List<VisualRun> BuildVisualRuns(List<Token> tokens, ParagraphDirection paragraphDirection)
    {
        List<VisualRun> runs = [];
        if (tokens.Count == 0)
            return runs;

        // 整行拼文本与每个 token 的起始偏移（UTF-16 code unit 偏移）
        StringBuilder sb = new();
        List<int> offsets = new(tokens.Count);
        for (int k = 0; k < tokens.Count; k++)
        {
            offsets.Add(sb.Length);
            sb.Append(tokens[k].Text);
        }
        string lineText = sb.ToString();
        if (lineText.Length == 0)
            return runs;

        // 段落（整行）级别的 bidi 计算：不同样式的 RTL/LTR 片段也要相对重排。
        int[] levels = Bidi.ComputeLevels(lineText, paragraphDirection);
        int LevelAt(int tokenIndex) =>
            levels[Math.Clamp(offsets[tokenIndex], 0, levels.Length - 1)];

        int t = 0;
        while (t < tokens.Count)
        {
            var first = tokens[t];
            int lvl = LevelAt(t);
            int runEnd = t + 1;
            while (
                runEnd < tokens.Count
                && SameStyle(tokens[runEnd], first)
                && LevelAt(runEnd) == lvl
            )
                runEnd++;

            int startChar = offsets[t];
            int endChar = runEnd < tokens.Count ? offsets[runEnd] : lineText.Length;
            int len = endChar - startChar;
            if (len > 0)
            {
                var glyphs = new List<ShapedGlyph>(len);
                first.Font.Shape(lineText, startChar, len, first.Size, (lvl & 1) == 1, glyphs);
                float width = 0f;
                foreach (var g in glyphs)
                    width += g.Advance * LetterSpacing;
                runs.Add(
                    new VisualRun
                    {
                        Font = first.Font,
                        Size = first.Size,
                        Color = first.Color,
                        Bold = first.Bold,
                        Italic = first.Italic,
                        Level = lvl,
                        Glyphs = glyphs,
                        Width = width,
                    }
                );
            }
            t = runEnd;
        }

        // L2 重排（按整行 subrun 的级别）
        int subCount = runs.Count;
        if (subCount <= 1)
            return runs;

        int maxLevel = 0;
        int minOdd = int.MaxValue;
        for (int i = 0; i < subCount; i++)
        {
            maxLevel = Math.Max(maxLevel, runs[i].Level);
            if ((runs[i].Level & 1) == 1)
                minOdd = Math.Min(minOdd, runs[i].Level);
        }
        int[] order = new int[subCount];
        for (int i = 0; i < subCount; i++)
            order[i] = i;
        for (int lvl = maxLevel; lvl >= 1 && lvl >= minOdd; lvl--)
        {
            int i = 0;
            while (i < subCount)
            {
                if (runs[order[i]].Level < lvl)
                {
                    i++;
                    continue;
                }
                int j = i;
                while (j + 1 < subCount && runs[order[j + 1]].Level >= lvl)
                    j++;
                for (int a = i, b = j; a < b; a++, b--)
                    (order[a], order[b]) = (order[b], order[a]);
                i = j + 1;
            }
        }
        List<VisualRun> ordered = new(subCount);
        for (int i = 0; i < subCount; i++)
            ordered.Add(runs[order[i]]);
        return ordered;
    }

    private float MeasureTokens(List<Token> tokens, ParagraphDirection paragraphDirection)
    {
        float width = 0f;
        foreach (var run in BuildVisualRuns(tokens, paragraphDirection))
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

        _fontPending = false;

        float scale = MathF.Max(RenderScale, 0.01f);
        float baseSize = MathF.Max(_fontSize.Value, 1f) * scale;
        var baseColor = _color.Value;
        string source = _text.Value ?? string.Empty;
        var spans = RichTextParser.Parse(source);

        // 段落级基础方向：按显式换行分段，每段用「去掉标签后的纯文本」首个强字符独立解析
        // （原始 source 里的 <b>/<font> 标签字母会被当成强 L 字符，不能直接用来判断）。
        var paragraphTexts = new List<StringBuilder>();
        int curParagraph = 0;
        paragraphTexts.Add(new StringBuilder());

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
                if (text[i] == '\n' || text[i] == '\r')
                {
                    // \r\n 作为一个换行簇，单独的 \r 也按硬换行处理
                    tokens.Add(new Token { Newline = true, Paragraph = curParagraph });
                    i += (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') ? 2 : 1;
                    curParagraph++;
                    paragraphTexts.Add(new StringBuilder());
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
                int firstCp = FirstCodePoint(cluster);
                int lastCp = LastCodePoint(cluster);
                // 单簇宽度（独立整形一次，仅用于断行时的快速估算）
                float approxWidth = 0f;
                var single = new List<ShapedGlyph>(2);
                font.Shape(cluster, 0, cluster.Length, spanSize, false, single);
                foreach (var g in single)
                    approxWidth += g.Advance * LetterSpacing;

                paragraphTexts[curParagraph].Append(cluster);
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
                        ApproxWidth = approxWidth,
                        Paragraph = curParagraph,
                    }
                );
                i = next;
            }
        }


        // 每个段落独立解析基础方向（与 DefaultTextLayout 一致）
        var paragraphDirs = new ParagraphDirection[paragraphTexts.Count];
        for (int pi = 0; pi < paragraphTexts.Count; pi++)
        {
            paragraphDirs[pi] = Bidi.ResolveParagraphIsRtl(paragraphTexts[pi].ToString(), ParagraphDirection.Auto)
                ? ParagraphDirection.RightToLeft
                : ParagraphDirection.LeftToRight;
        }
        ParagraphDirection DirOf(List<Token> tokens) =>
            tokens.Count == 0 || tokens[0].Paragraph >= paragraphDirs.Length
                ? ParagraphDirection.LeftToRight
                : paragraphDirs[tokens[0].Paragraph];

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
            // 空行高度用字体的行高（与非空行同一基准），不要退化成字号
            float emptyLineHeight = baseSize;
            foreach (var fid in _fontId)
            {
                var f = TryGetFont(fid);
                if (f != null)
                {
                    emptyLineHeight = f.GetLineHeight(baseSize);
                    break;
                }
            }
            current.Height = height > 0 ? height : emptyLineHeight; // 总高/行推进处才乘 LineSpacing，这里不能重复乘
            // 行尾空格悬挂：不计入对齐宽度（否则居中/右对齐会整体左偏，甚至出现负 x）
            int endIdx = current.Tokens.Count;
            while (endIdx > 0 && !current.Tokens[endIdx - 1].Newline && LineBreak.IsSpace(current.Tokens[endIdx - 1].FirstCp))
                endIdx--;
            var widthTokens = endIdx == current.Tokens.Count ? current.Tokens : current.Tokens.GetRange(0, endIdx);
            current.DrawTokens = widthTokens;
            current.Width = MeasureTokens(widthTokens, DirOf(widthTokens));
            lines.Add(current);
            current = new Line();
        }

        // 当前行各 token 的单簇估算宽度和：只在接近行宽时做一次精确整形测量，
        // 避免每加入一个 token 就把整行重新整形一遍（长行/长单词的 O(n²) 开销）。
        float estWidth = 0f;

        bool endedWithNewline = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Newline)
            {
                FinishLine();
                estWidth = 0f;
                endedWithNewline = true;
                continue;
            }
            endedWithNewline = false;

            bool overflow = false;
            if (AutoBreakLine && size.X > 0f && current.Tokens.Count > 0 && estWidth + t.ApproxWidth > size.X * 0.85f)
            {
                var prospective = new List<Token>(current.Tokens.Count + 1);
                prospective.AddRange(current.Tokens);
                prospective.Add(t);
                overflow = MeasureTokens(prospective, DirOf(prospective)) > size.X;
            }
            if (overflow)
            {
                // 行尾空格挂上一行
                if (LineBreak.IsSpace(t.FirstCp))
                {
                    current.Tokens.Add(t);
                    // 后面紧跟显式换行时交给换行 token 结束该行，避免多出一个空行
                    if (i + 1 < tokens.Count && tokens[i + 1].Newline)
                        continue;
                    FinishLine();
                    estWidth = 0f;
                    continue;
                }

                // 优先使用「行内最后一个 token 与当前溢出 token 之间」的断行机会
                int breakAt = -1;
                if (LineBreak.IsBreakAllowed(current.Tokens[^1].LastCp, t.FirstCp))
                    breakAt = current.Tokens.Count;
                else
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
                    estWidth = 0f;
                    foreach (var c in carry)
                        estWidth += c.ApproxWidth;
                }
                else
                {
                    FinishLine();
                    estWidth = 0f;
                }
            }

            current.Tokens.Add(t);
            estWidth += t.ApproxWidth;
        }
        // 末尾换行要保留一个空行（"a\n" 是 2 行），与 DefaultTextLayout 的 Split('\n') 一致
        if (current.Tokens.Count > 0 || lines.Count == 0 || endedWithNewline)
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
            // 基线是从行顶往下偏移 ascent：不能再乘行高倍率（LineSpacing 只作用于行推进/总高）
            float baseline = y + line.Ascent;

            foreach (var run in BuildVisualRuns(line.DrawTokens, DirOf(line.DrawTokens)))
            {
                float runX = 0f;
                foreach (var glyph in run.Glyphs)
                {
                    float advance = glyph.Advance * LetterSpacing;
                    var bounds = run.Font.GetGlyphBounds(glyph.GlyphId, run.Size);
                    if (!bounds.IsEmpty)
                    {
                        var texture = run.Font.GetGlyphTexture(glyph.GlyphId, run.Size);
                        if (texture == null)
                        {
                            // 无位图（接口约定返回 null）：永久缺失，正常跳过，不触发整块重建
                        }
                        else if (texture.ResourceSet == null)
                        {
                            // 纹理已生成但 GPU 资源还没就绪：标记未完成，下帧重试
                            resourceMissing = true;
                        }
                        else
                        {
                            float glyphScale = run.Size / MathF.Max(texture.FontSize, 1f);
                            var position = new Vector2(
                                MathF.Round(x + runX + glyph.OffsetX + texture.BearingX * glyphScale),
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

        // _fontPending（字体任务未完成）或任一字形纹理暂缺时标记未完成，下一帧重试；
        // 部分字形画出、部分纹理缺失也要重试（之前只看 !anyGlyph 会永久缺字）。
        // 字体完全解析不到（无 pending）时不重试，避免每帧空转重建。
        if (_fontPending || resourceMissing)
            ContentIncomplete = true;
    }

    #endregion
}
