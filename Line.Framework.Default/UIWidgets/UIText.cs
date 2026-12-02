using System.Collections.Concurrent;
using System.Numerics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>文本对齐方式。</summary>
public enum Alignment
{
    Left,
    Center,
    Right,
}

/// <summary>
/// 文本控件（新体系）。
/// <para>
/// 它同时充当<b>文本排版器</b>：<see cref="EmitInto"/> 允许别的控件（输入框、图表标签）
/// 借用同一套排版逻辑往自己的写入器里画字，而不必把它挂成子节点 ——
/// 新体系的 <see cref="UI.UIWidget"/> 没有 children，硬拆成容器反而要处理绘制顺序。
/// </para>
/// <para>
/// 字形纹理用 <see cref="Font.GetFontTexture"/> 取，它内部是<b>同步</b>的
/// （返回 <c>Task.FromResult</c>，没有真正的 await），所以在 <c>BuildContent</c> 里
/// 直接取值不会死锁。字体资源本身没加载好时置 <c>ContentIncomplete</c>，下一帧再来。
/// </para>
/// </summary>
public sealed class UIText : UIWidget
{
    private readonly ResourceManager _rm;
    private readonly ConcurrentDictionary<char, Font> _charCache = new();

    /// <summary>诊断日志去重（每实例只报一次，避免 1kHz 刷屏）。</summary>
    private bool _reportedNoFont;
    private bool _reportedNoGlyph;

    private DynamicValue<string> _text = new("");
    private DynamicValue<float> _fontSize = 48;

    public UIText(ResourceManager manager)
    {
        _rm = manager ?? throw new ArgumentNullException(nameof(manager));
        _text.OnChange += HandleTextChanged;
    }

    #region 属性

    private List<string> _fontId = [];

    /// <summary>
    /// 字体回退链：按顺序找第一个“已加载且含该字形”的字体。
    /// <para>赋值会清空字符→字体缓存并让内容失效。</para>
    /// </summary>
    public List<string> FontId
    {
        get => _fontId;
        set
        {
            _fontId = value ?? [];
            _charCache.Clear();
            InvalidateContent();
        }
    }

    /// <summary>字号（支持浮点）。改动会让内容失效。</summary>
    public DynamicValue<float> FontSize
    {
        get => _fontSize;
        set
        {
            _fontSize = value ?? new(48f);
            InvalidateContent();
        }
    }

    /// <summary>文本内容。</summary>
    public DynamicValue<string> Text
    {
        get => _text;
        set
        {
            if (ReferenceEquals(_text, value))
                return;

            _text.OnChange -= HandleTextChanged;
            _text = value ?? new("");
            _text.OnChange += HandleTextChanged;
            InvalidateContent();
        }
    }

    private void HandleTextChanged(string value) => InvalidateContent();

    /// <summary>文本颜色。</summary>
    /// <remarks>
    /// 必须写 <c>1f</c>：<see cref="RgbaFloat"/> 的 <c>(int,int,int,int)</c> 重载会被
    /// 整数字面量优先选中（内部除以 255），<c>new RgbaFloat(1,1,1,1)</c> 得到的是全透明。
    /// </remarks>
    public DynamicValue<RgbaFloat> color { get; set; } = new(new RgbaFloat(1f, 1f, 1f, 1f));

    /// <summary>是否按控件宽度自动换行。</summary>
    public bool AutoBreakLine { get; set; }

    /// <summary>相邻行 baseline 间距相对默认行高的缩放。1 = 默认行距。</summary>
    public float LineSpacing { get; set; } = 0.7f;

    /// <summary>字符前进量缩放。</summary>
    public float LetterSpacing { get; set; } = 1f;

    /// <summary>水平对齐。</summary>
    public Alignment XAlignment { get; set; } = Alignment.Left;

    /// <summary>垂直对齐。</summary>
    public Alignment YAlignment { get; set; } = Alignment.Left;

    private Vector2 _offset = Vector2.Zero;

    /// <summary>
    /// 额外偏移（局部空间）。
    /// <para>
    /// <b>改动会让内容缓存失效</b>：偏移是在 <see cref="BuildContent"/> 里烘焙进顶点的，
    /// 不是绘制期参数。传进控件的宿主（例如 <see cref="UIInput"/> 用它做滚动）
    /// 每帧可能改它，所以这条不能漏 —— 漏了的表现是「滚动完全不生效」。
    /// </para>
    /// </summary>
    public Vector2 Offset
    {
        get => _offset;
        set
        {
            if (_offset == value)
                return;
            _offset = value;
            InvalidateContent();
        }
    }

    private bool _useOffset = true;

    /// <summary>为 true 时按 <see cref="Offset"/> 平移，否则从 (0,0) 开始。</summary>
    public bool UseOffset
    {
        get => _useOffset;
        set
        {
            if (_useOffset == value)
                return;
            _useOffset = value;
            InvalidateContent();
        }
    }

    private float RequestedFontSize => MathF.Max(_fontSize.Value, 1f);

    #endregion

    #region 字体选择

    /// <summary>
    /// 字体链里是否已有可用的字体（用于借用本控件排版的宿主判断“能否开始画”）。
    /// <para>
    /// 宿主（<see cref="UIInput"/>、<see cref="PerformanceChart"/>）拿不到
    /// <c>ContentIncomplete</c>（它属于各自控件的内部状态），所以提供一个只读探针：
    /// 字体没就绪时宿主应当整帧放弃并重试，而不是把空结果缓存下来。
    /// </para>
    /// </summary>
    public bool HasUsableFont => FirstLoadedFont() != null;

    /// <summary>
    /// 取第一个可用的字体。
    /// <para>
    /// <b>不能用 <c>ResourceIsLoaded</c> 当门禁</b>：<c>ResourceManager.Create</c> 只登记流，
    /// 真正的解析/上传是 <c>GetResource</c> 触发的 —— 先查 IsLoaded 会永远返回 false，
    /// 表现为“字体加载了但文字永远不出现”。这里直接取，取不到再返回 null。
    /// </para>
    /// <para>
    /// 同步取值是安全的：调用点都在渲染线程（<c>BuildContent</c>），
    /// 而字体装载里的 GPU 调用同样要求设备线程，不存在跨线程等待。
    /// </para>
    /// </summary>
    private Font FirstLoadedFont()
    {
        foreach (var id in _fontId)
        {
            if (string.IsNullOrEmpty(id))
                continue;

            var f = TryGetFont(id);
            if (f != null)
                return f;
        }

        return null;
    }

    private Font TryGetFont(string id)
    {
        try
        {
            return _rm.GetResource<Font>(id).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // 单个字体出错不该让整段文字消失，也不该每帧刷屏。
            if (_reportedIds.Add(id))
                Log.Error($"[UIText] failed to get font '{id}': {ex.Message}");
            return null;
        }
    }

    /// <summary>已报过错的字体 id（避免 1kHz 刷屏）。</summary>
    private readonly HashSet<string> _reportedIds = [];

    private Font SelectFont(char c)
    {
        if (_charCache.TryGetValue(c, out var cached))
            return cached;

        foreach (var id in _fontId)
        {
            if (string.IsNullOrEmpty(id))
                continue;

            var candidate = TryGetFont(id);
            if (candidate == null || !candidate.HasGlyph(c))
                continue;

            _charCache.TryAdd(c, candidate);
            return candidate;
        }

        return null;
    }

    private float AdvanceOf(Font font, char c, float fontSize) =>
        (c == ' ' ? font.SpaceWidth * fontSize : font.GetGlyphAdvance(c, fontSize)) * LetterSpacing;

    #endregion

    #region 度量

    /// <summary>单行文本框高度（ascender - descender）。</summary>
    public float GetLineBoxHeight()
    {
        var font = FirstLoadedFont();
        if (font == null)
            return 0;

        float fs = RequestedFontSize;
        return font.GetAscender(fs) - font.GetDescender(fs);
    }

    /// <summary>基线到字体声明顶端（ascender）的距离。</summary>
    public float GetAscender()
    {
        var font = FirstLoadedFont();
        return font == null ? 0f : font.GetAscender(RequestedFontSize);
    }

    /// <summary>
    /// 一段文本的字形相对基线最多往上超出多少（正值表示高于基线）。
    /// <para>
    /// <b>为什么不能直接用 ascender</b>：<c>BearingY</c> 是字形位图框相对基线的偏移，
    /// 它可以超出字体在 hhea 里声明的 ascender 线 —— CJK 字体尤其明显
    /// （声明的 ascent 往往远小于实际字形高度）。
    /// 于是基线定在 <c>ascender</c> 时，字形顶端会跑到 <c>y &lt; 0</c>。
    /// 没有裁剪时看不出来（只是画到框外），一旦裁剪就会把首行切掉。
    /// </para>
    /// <para>需要建字形纹理（同步、有缓存），调用方可按需缓存结果。</para>
    /// </summary>
    public float GetAscentOvershoot(string line)
    {
        if (string.IsNullOrEmpty(line))
            return 0f;

        var first = FirstLoadedFont();
        if (first == null)
            return 0f;

        float fs = RequestedFontSize;
        float minBearingY = 0f;

        foreach (char c in line)
        {
            if (c == ' ' || c == '\n')
                continue;

            var font = SelectFont(c);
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

        // 字形顶端 = 基线 + BearingY；取负得到“高出基线多少”。
        return -minBearingY;
    }

    /// <summary>行与行之间的 baseline 前进量。</summary>
    public float GetLineStep()
    {
        var font = FirstLoadedFont();
        if (font == null)
            return 0;

        float fs = RequestedFontSize;
        return font.GetLineHeight(fs) * LineSpacing;
    }

    /// <summary>测量一段文本（不读自身 Size，因此不会与布局形成循环依赖）。</summary>
    public Vector2 GetTextSize(string s)
    {
        var first = FirstLoadedFont();
        if (first == null)
            return Vector2.Zero;

        float fs = RequestedFontSize;

        if (string.IsNullOrEmpty(s))
            return new Vector2(0, first.GetAscender(fs) - first.GetDescender(fs));

        float maxWidth = 0;
        float current = 0;
        int lineCount = 1;

        foreach (char c in s)
        {
            if (c == '\n')
            {
                maxWidth = MathF.Max(maxWidth, current);
                current = 0;
                lineCount++;
                continue;
            }

            var font = SelectFont(c);
            if (font == null)
                continue;

            current += AdvanceOf(font, c, fs);
        }

        maxWidth = MathF.Max(maxWidth, current);

        float height =
            first.GetAscender(fs)
            - first.GetDescender(fs)
            + (lineCount - 1) * first.GetLineHeight(fs) * LineSpacing;

        return new Vector2(maxWidth, height);
    }

    /// <summary>第 <paramref name="index"/> 个字符之前的插入点位置（局部空间）。</summary>
    public Vector2 GetWhereIndexCharIs(string text, int index)
    {
        if (string.IsNullOrEmpty(text))
            return Vector2.Zero;

        index = Math.Clamp(index, 0, text.Length);

        string before = text[..index];
        string[] lines = before.Split('\n');

        string currentLine = lines.Length > 0 ? lines[^1] : "";

        float x = GetTextSize(currentLine).X;
        float y = Math.Max(lines.Length - 1, 0) * GetLineStep();

        return new Vector2(x, y);
    }

    /// <summary>按控件宽度自动换行（只用字体度量，不建字形纹理）。</summary>
    public string BreakLines(string source, float availableWidth)
    {
        if (!AutoBreakLine || string.IsNullOrEmpty(source) || availableWidth <= 0)
            return source;

        var first = FirstLoadedFont();
        if (first == null)
            return source;

        float fs = RequestedFontSize;
        var sb = new System.Text.StringBuilder(source.Length + 16);
        float current = 0;

        foreach (char c in source)
        {
            if (c == '\n')
            {
                sb.Append('\n');
                current = 0;
                continue;
            }

            var font = SelectFont(c);
            if (font == null)
            {
                // 字体还没就绪时不要猜，原样保留。
                sb.Append(c);
                continue;
            }

            float advance = AdvanceOf(font, c, fs);

            if (current > 0 && current + advance > availableWidth)
            {
                sb.Append('\n');
                current = 0;
            }

            sb.Append(c);
            current += advance;
        }

        return sb.ToString();
    }

    #endregion

    #region 绘制

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size) =>
        EmitInto(writer, size, UseOffset ? Offset : Vector2.Zero);

    /// <summary>
    /// 把文本写进任意写入器（局部空间，原点为该控件左上角）。
    /// <para>
    /// 供 <see cref="UIInput"/> 之类借用排版能力，避免把文本控件挂成子节点 ——
    /// 那会引出“谁的顶点在前”这种只有绘制顺序才能回答的问题。
    /// </para>
    /// </summary>
    public void EmitInto(IVertexWriter writer, Vector2 size, Vector2 offset)
    {
        if (_fontId.Count == 0)
            return;

        var first = FirstLoadedFont();
        if (first == null)
        {
            // 不管“配置了但还没加载”还是“加载了但取不到句柄”，都必须重试：
            // 一旦把这次空构建缓存下来，文字就永远不会出现了。
            ContentIncomplete = true;
            if (!_reportedNoFont)
            {
                _reportedNoFont = true;
                Log.Debug(
                    $"[UIText] '{Name}' has no usable font (ids=[{string.Join(",", _fontId)}]); will retry every frame.",
                    foldKey: "UIText.NoFont"
                );
            }
            return;
        }

        _reportedNoFont = false;

        float fs = RequestedFontSize;

        string text = BreakLines(_text.Value ?? "", size.X);
        string[] lines = text.Split('\n');
        if (lines.Length == 0)
            lines = [""];

        float ascender = first.GetAscender(fs);
        float descender = first.GetDescender(fs);
        float lineStep = first.GetLineHeight(fs) * LineSpacing;
        float blockHeight = ascender - descender + (lines.Length - 1) * lineStep;

        float baselineY =
            YAlignment == Alignment.Center ? (size.Y - blockHeight) / 2f + ascender
            : YAlignment == Alignment.Right ? size.Y + descender - (lines.Length - 1) * lineStep
            : ascender;

        var baseline = new Vector2(0, baselineY);
        ResetLineX(lines[0], ref baseline, size);

        int lineIndex = 0;
        bool skipLine = false;
        bool anyGlyphDrawn = false;
        var col = color.Value;

        foreach (char c in text)
        {
            if (c == '\n')
            {
                lineIndex++;
                if (lineIndex >= lines.Length)
                    break;

                baseline.Y += lineStep;
                ResetLineX(lines[lineIndex], ref baseline, size);
                skipLine = false;
                continue;
            }

            if (skipLine)
                continue;

            // 整行已在控件上方之外
            if (baseline.Y + offset.Y + descender < 0)
                continue;

            if (c == ' ')
            {
                var spaceFont = SelectFont(c);
                baseline.X += spaceFont != null
                    ? spaceFont.SpaceWidth * fs * LetterSpacing
                    : fs * 0.25f * LetterSpacing;
                continue;
            }

            var font = SelectFont(c);
            if (font == null)
                continue;

            var glyph = font.GetFontTexture(c, fs).GetAwaiter().GetResult();
            if (glyph == null)
            {
                // 字形建不出来（资源正在释放等）：推进光标，别把后面的字挤在一起。
                baseline.X += font.GetGlyphAdvance(c, fs) * LetterSpacing;
                continue;
            }

            // glyph 的 bitmap 按 ceil(fontSize) 光栅化，这里换算到目标字号。
            float scale = fs / MathF.Max(glyph.FontSize, 1f);

            var position =
                new Vector2(
                    baseline.X + glyph.BearingX * scale,
                    baseline.Y + glyph.BearingY * scale
                ) + offset;

            var glyphSize = new Vector2(glyph.Width * scale, glyph.Height * scale);

            bool draw = true;
            if (position.X > size.X)
            {
                draw = false;
                skipLine = true;
            }
            if (position.X + glyphSize.X < 0)
                draw = false;
            if (position.Y + glyphSize.Y < 0)
                draw = false;
            if (position.Y > size.Y)
                draw = false;

            if (draw && glyph.ResourceSet != null)
            {
                writer.Quad(position, glyphSize, col, glyph.ResourceSet);
                anyGlyphDrawn = true;
            }

            baseline.X += glyph.Advance * scale * LetterSpacing;
        }

        // 有文字却一个字形都没画出来（字体句柄为空 / 纹理未就绪）：
        // 必须让缓存失效重试，否则这一帧的空结果会被永久记住。
        if (!anyGlyphDrawn && !string.IsNullOrWhiteSpace(text))
        {
            ContentIncomplete = true;
            if (!_reportedNoGlyph)
            {
                _reportedNoGlyph = true;
                Log.Debug(
                    $"[UIText] '{Name}' produced no glyphs for text (len={text.Length}); will retry every frame.",
                    foldKey: "UIText.NoGlyph"
                );
            }
        }
        else
        {
            _reportedNoGlyph = false;
        }
    }

    private void ResetLineX(string line, ref Vector2 baseline, Vector2 size)
    {
        if (XAlignment == Alignment.Left)
        {
            baseline.X = 0;
            return;
        }

        float width = GetTextSize(line).X;
        baseline.X = XAlignment == Alignment.Center ? (size.X - width) / 2f : size.X - width;
    }

    #endregion
}
