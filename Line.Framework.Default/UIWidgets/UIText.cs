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

    private DynamicValue<float?> _displaySize;

    /// <summary>
    /// 显示字号：文本<b>实际画出来</b>多大。
    /// <para>
    /// 与 <see cref="FontSize"/> 的分工：
    /// <list type="bullet">
    /// <item><see cref="FontSize"/> 是<b>构建</b>字号 —— 字形按它光栅化，排版按它计算；</item>
    /// <item>本属性是<b>显示</b>字号 —— 只把最终顶点等比缩放，不重新光栅化。</item>
    /// </list>
    /// 所以改本属性<b>不会产生新的字形纹理</b>，适合做平滑动画；
    /// 而改 <see cref="FontSize"/> 会按新尺寸重新光栅化（更清晰，但会新增缓存项）。
    /// </para>
    /// <para>为 <c>null</c>（默认）或不大于 0 时，显示字号等于 <see cref="FontSize"/>。</para>
    /// </summary>
    /// <remarks>
    /// 只影响绘制与度量，<b>不影响</b> <see cref="AutoBreakLine"/> 的断行结果 ——
    /// 断行在构建空间判定，缩放比例是等比的，所以换行位置不会跳。
    /// </remarks>
    public DynamicValue<float?> DisplaySize
    {
        get => _displaySize;
        set
        {
            if (ReferenceEquals(_displaySize, value))
                return;

            // 换实例要搬家：否则旧的 lambda / 值会继续被 OnChange 引用。
            if (_displaySize != null)
                _displaySize.OnChange -= HandleDisplaySizeChanged;

            _displaySize = value;

            if (_displaySize != null)
                _displaySize.OnChange += HandleDisplaySizeChanged;

            NotifyDisplaySizeChanged();
        }
    }

    private void HandleDisplaySizeChanged(float? value) => NotifyDisplaySizeChanged();

    private void NotifyDisplaySizeChanged() => InvalidateContent();

    /// <summary>
    /// 按缩放请求的字形栅格尺寸上限（像素，默认 256）。
    /// <para>
    /// 超过本上限后不再按更大的尺寸光栅化，只由 <see cref="DisplayScale"/> 放大顶点。
    /// 这样连续缩放（滚轮 / 动画）到很大倍数时不会每一步都同步重建巨幅字形纹理
    /// —— 代价是极大缩放时文字会被拉伸得偏软。
    /// </para>
    /// </summary>
    public static float MaxRasterFontSize { get; set; } = 256f;

    /// <summary>
    /// 显示 / 构建的比例。<c>1</c> 表示两者一致；只有栅格字号撞到
    /// <see cref="MaxRasterFontSize"/> 上限时才会大于 1。
    /// <para>
    /// 布局与度量都在「构建空间」里算，最后写顶点时统一乘这个比例 ——
    /// 所以它<b>不会重新光栅化字形</b>，也不会新建纹理缓存。
    /// </para>
    /// </summary>
    private float DisplayScale
    {
        get
        {
            var display = _displaySize?.Value;
            float baseSize = display is { } d && d > 0f ? d : _fontSize.Value;

            // 显示字号同样跟着容器缩放走：字号 × RenderScale。
            return baseSize * MathF.Max(RenderScale, 0.01f) / BuildFontSize;
        }
    }

    /// <summary>
    /// 构建字号：字形光栅化与排版的基准。
    /// <para>
    /// 等于 <see cref="FontSize"/> × <see cref="UIWidget.RenderScale"/>，
    /// 但夹到 <see cref="MaxRasterFontSize"/> 以内。未撞上限时与缩放严格一致，
    /// 文字尺寸不会因为上限逻辑产生偏差；撞上限后才由 <see cref="DisplayScale"/>
    /// 把顶点继续放大到请求的字号。
    /// </para>
    /// <para>
    /// <b>不要用它算“画出来多大”</b> —— 那要再乘 <see cref="DisplayScale"/>。
    /// </para>
    /// </summary>
    private float BuildFontSize =>
        MathF.Min(
            MathF.Max(_fontSize.Value, 1f) * MathF.Max(RenderScale, 0.01f),
            MathF.Max(MaxRasterFontSize, 1f)
        );

    /// <inheritdoc/>
    public override bool CanScale => true;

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

    private DynamicValue<float> _fontSize = 48;

    /// <summary>字号（支持浮点）。改动会让内容失效。</summary>
    /// <remarks>
    /// 这里订阅了 <c>OnChange</c>：<see cref="DynamicValue{T}"/> 可以是 lambda，
    /// 每帧取值不同 —— 不订阅的话「字号随动画变化」永远渲染不出来。
    /// </remarks>
    public DynamicValue<float> FontSize
    {
        get => _fontSize;
        set
        {
            if (ReferenceEquals(_fontSize, value))
                return;

            if (_fontSize != null)
                _fontSize.OnChange -= HandleFontSizeChanged;

            _fontSize = value ?? new(48f);
            _fontSize.OnChange += HandleFontSizeChanged;

            InvalidateContent();
        }
    }

    private void HandleFontSizeChanged(float value) => InvalidateContent();

    /// <summary>取消 <see cref="DisplaySize"/>，恢复「显示 = 构建」。</summary>
    public void ClearDisplaySize() => DisplaySize = null;

    /// <summary>
    /// 按倍数设置显示字号（相对当前的 <see cref="FontSize"/>）。
    /// <para>
    /// 注意这是<b>一次性快照</b>：它把 <c>FontSize × scale</c> 算成绝对值写进
    /// <see cref="DisplaySize"/>。之后改 <see cref="FontSize"/> 不会让倍数跟着变 ——
    /// 想要“始终是 1.5 倍”请每次改字号后重新调用，或直接用
    /// <c>DisplaySize = new(() =&gt; FontSize.Value * 1.5f)</c> 这种 lambda。
    /// </para>
    /// </summary>
    /// <param name="scale">倍数，例如 1.5f 表示放大 50%</param>
    public void SetDisplayScale(float scale) =>
        DisplaySize = new DynamicValue<float?>(
            BuildFontSize * MathF.Max(scale, 0.01f)
        );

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

    // 说明：本区所有 <c>Build*</c> 私有方法返回「构建空间」的值（按 FontSize 排版）；
    // 公开方法把它们乘上 DisplayScale，返回「显示空间」的值 ——
    // 也就是调用方真正看到、能用来做布局与命中判定的尺寸。

    /// <summary>构建空间的单行框高度（ascender - descender）。</summary>
    private float BuildLineBoxHeight()
    {
        var font = FirstLoadedFont();
        if (font == null)
            return 0;

        float fs = BuildFontSize;
        return font.GetAscender(fs) - font.GetDescender(fs);
    }

    /// <summary>单行文本框高度（显示空间）。</summary>
    public float GetLineBoxHeight() => BuildLineBoxHeight() * DisplayScale;

    /// <summary>基线到字体声明顶端（ascender）的距离（显示空间）。</summary>
    public float GetAscender()
    {
        var font = FirstLoadedFont();
        return font == null ? 0f : font.GetAscender(BuildFontSize) * DisplayScale;
    }

    /// <summary>
    /// 一段文本的字形相对基线最多往上超出多少（显示空间，正值表示高于基线）。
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

        float fs = BuildFontSize;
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

        // 字形顶端 = 基线 + BearingY；取负得到“高出基线多少”，再换算到显示空间。
        return -minBearingY * DisplayScale;
    }

    /// <summary>构建空间的行距。</summary>
    private float BuildLineStep()
    {
        var font = FirstLoadedFont();
        if (font == null)
            return 0;

        return font.GetLineHeight(BuildFontSize) * LineSpacing;
    }

    /// <summary>行与行之间的 baseline 前进量（显示空间）。</summary>
    public float GetLineStep() => BuildLineStep() * DisplayScale;

    /// <summary>构建空间的文本尺寸。</summary>
    private Vector2 BuildTextSize(string s)
    {
        var first = FirstLoadedFont();
        if (first == null)
            return Vector2.Zero;

        float fs = BuildFontSize;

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

    /// <summary>
    /// 测量一段文本（显示空间；不读自身 Size，因此不会与布局形成循环依赖）。
    /// </summary>
    public Vector2 GetTextSize(string s) => BuildTextSize(s) * DisplayScale;

    /// <summary>第 <paramref name="index"/> 个字符之前的插入点位置（显示空间）。</summary>
    public Vector2 GetWhereIndexCharIs(string text, int index)
    {
        if (string.IsNullOrEmpty(text))
            return Vector2.Zero;

        index = Math.Clamp(index, 0, text.Length);

        string before = text[..index];
        string[] lines = before.Split('\n');

        string currentLine = lines.Length > 0 ? lines[^1] : "";

        float x = BuildTextSize(currentLine).X * DisplayScale;
        float y = Math.Max(lines.Length - 1, 0) * BuildLineStep() * DisplayScale;

        return new Vector2(x, y);
    }

    /// <summary>
    /// 按控件宽度自动换行（只用字体度量，不建字形纹理）。
    /// </summary>
    /// <param name="source">原文</param>
    /// <param name="availableWidth">可用宽度（<b>显示空间</b>）</param>
    public string BreakLines(string source, float availableWidth)
    {
        if (!AutoBreakLine || string.IsNullOrEmpty(source) || availableWidth <= 0)
            return source;

        var first = FirstLoadedFont();
        if (first == null)
            return source;

        // 断行在构建空间判定：把显示空间的可用宽度换算回去。
        // 缩放是等比的，所以换行位置不随 DisplaySize 变化 —— 动画时不会跳行。
        float buildWidth = availableWidth / MathF.Max(DisplayScale, 1e-4f);

        float fs = BuildFontSize;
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

            if (current > 0 && current + advance > buildWidth)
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
    /// <returns>
    /// 本次是否“完整”：字体/字形还没就绪时返回 <c>false</c>。
    /// 借用方（例如 <see cref="PerformanceChart"/>）读不到本控件的
    /// <c>ContentIncomplete</c>，必须靠这个返回值把自己也标成不完整，
    /// 否则一次“字体没加载”的空构建会被永久缓存。
    /// </returns>
    public bool EmitInto(IVertexWriter writer, Vector2 size, Vector2 offset)
    {
        if (_fontId.Count == 0)
            return true;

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
            return false;
        }

        _reportedNoFont = false;

        // ---- 构建空间排版，最后统一缩放到显示空间 ----
        //
        // 全部计算都在「构建空间」里进行（字号 = BuildFontSize，尺寸 = buildSize），
        // 只在写出顶点时乘 displayScale。这样改 DisplaySize 不会重新光栅化，
        // 也不会让行距 / 断行结果跟着抖。
        float fs = BuildFontSize;
        float displayScale = DisplayScale;

        // 传入的 size / offset 是显示空间 → 换算回构建空间
        var buildSize = size / MathF.Max(displayScale, 1e-4f);
        var buildOffset = offset / MathF.Max(displayScale, 1e-4f);

        string text = BreakLines(_text.Value ?? "", size.X);
        string[] lines = text.Split('\n');
        if (lines.Length == 0)
            lines = [""];

        float ascender = first.GetAscender(fs);
        float descender = first.GetDescender(fs);
        float lineStep = first.GetLineHeight(fs) * LineSpacing;
        float blockHeight = ascender - descender + (lines.Length - 1) * lineStep;

        float baselineY =
            YAlignment == Alignment.Center ? (buildSize.Y - blockHeight) / 2f + ascender
            : YAlignment == Alignment.Right
                ? buildSize.Y + descender - (lines.Length - 1) * lineStep
            : ascender;

        var baseline = new Vector2(0, baselineY);
        ResetLineX(lines[0], ref baseline, buildSize);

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
                ResetLineX(lines[lineIndex], ref baseline, buildSize);
                skipLine = false;
                continue;
            }

            if (skipLine)
                continue;

            // 整行已在控件上方之外（构建空间判定）。
            //
            // 用 lineStep 而不是字体 descender 做下界：descender 只描述
            // 字体声明的下降部，实际字形（CJK、标点）的底边往往更靠下。
            // 用 descender 会把“刚滚出一点点、底部仍然可见”的一行提前剔除，
            // 表现为滚动时最上面一行突然整行消失。
            // lineStep 是下一行的基线，作为“本行最低可能触达”的保守下界。
            if (baseline.Y + buildOffset.Y + lineStep < 0)
                continue;

            if (c == ' ')
            {
                var spaceFont = SelectFont(c);
                baseline.X +=
                    spaceFont != null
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

            // glyph 的 bitmap 按 ceil(buildFontSize) 光栅化，这里换算到构建字号。
            float glyphScale = fs / MathF.Max(glyph.FontSize, 1f);

            var buildPos =
                new Vector2(
                    baseline.X + glyph.BearingX * glyphScale,
                    baseline.Y + glyph.BearingY * glyphScale
                ) + buildOffset;

            var buildGlyphSize = new Vector2(glyph.Width * glyphScale, glyph.Height * glyphScale);

            bool draw = true;
            if (buildPos.X > buildSize.X)
            {
                draw = false;
                skipLine = true;
            }
            if (buildPos.X + buildGlyphSize.X < 0)
                draw = false;
            if (buildPos.Y + buildGlyphSize.Y < 0)
                draw = false;
            if (buildPos.Y > buildSize.Y)
                draw = false;

            if (draw && glyph.ResourceSet != null)
            {
                // 唯一一处换算到显示空间：位置与尺寸一起乘。
                writer.Quad(
                    buildPos * displayScale,
                    buildGlyphSize * displayScale,
                    col,
                    glyph.ResourceSet
                );
                anyGlyphDrawn = true;
            }

            baseline.X += glyph.Advance * glyphScale * LetterSpacing;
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

            return false;
        }

        _reportedNoGlyph = false;
        return true;
    }

    /// <summary>按对齐方式设定一行的起始 X（<paramref name="size"/> 与结果是构建空间）。</summary>
    private void ResetLineX(string line, ref Vector2 baseline, Vector2 buildSize)
    {
        if (XAlignment == Alignment.Left)
        {
            baseline.X = 0;
            return;
        }

        float width = BuildTextSize(line).X;
        baseline.X =
            XAlignment == Alignment.Center ? (buildSize.X - width) / 2f : buildSize.X - width;
    }

    #endregion
}
