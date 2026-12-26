using System.Collections.Concurrent;
using System.Numerics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.UI.Text;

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
/// 整形与字形纹理由 Default 的 <see cref="Font"/>（HarfBuzz + Skia）同步完成：
/// 在 <c>BuildContent</c> 里直接取值不会死锁。字体资源没加载好时置
/// <c>ContentIncomplete</c>，下一帧再来。
/// </para>
/// </summary>
public sealed class UIText : UIWidget, ITextFontProvider
{
    private readonly ConcurrentDictionary<string, Font> _charCache = new();

    /// <summary>断行/对齐/度量都在 Core 的排版器里，控件只负责提供字体与写顶点。</summary>
    private readonly ITextLayout _layout;

    private readonly TextLayoutResult _layoutResult = new();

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

    /// <param name="manager">
    /// 资源管理器（显式覆盖）；<c>null</c>（默认）= 从所属容器的 Context 取
    /// <see cref="IResourceProvider"/>（由 <c>ResourceModule</c> 挂到 UI 根）。
    /// </param>
    /// <param name="layout">
    /// 排版器；null 使用 Core 的 <see cref="DefaultTextLayout"/>。
    /// 新后端/无头校验可注入自己的实现。
    /// </param>
    public UIText(ResourceManager manager = null, ITextLayout layout = null)
    {
        ResourceProvider = manager;
        _layout = layout ?? new DefaultTextLayout();
        _text.OnChange += HandleTextChanged;
    }

    /// <summary>
    /// 显式指定的资源提供者（构造注入 / 宿主设置）；为 <c>null</c> 时从 Context 取。
    /// <para>
    /// 宿主控件（<see cref="PerformanceChart"/>）内嵌的 <see cref="UIText"/> 没挂在容器上
    /// （<c>ParentContainer</c> 为 null），拿不到 Context，需要由宿主把解析到的提供者转交给它。
    /// </para>
    /// <para>
    /// 换提供者（引用变了）会让本控件的内容缓存失效：已排好的字形顶点属于旧提供者，
    /// 不重排的话换完还是显旧字。
    /// </para>
    /// </summary>
    public IResourceProvider ResourceProvider
    {
        get => resourceProvider;
        set
        {
            if (ReferenceEquals(resourceProvider, value))
                return;
            resourceProvider = value;
            InvalidateContent();
        }
    }

    private IResourceProvider resourceProvider;

    /// <summary>当前使用的排版器（诊断/替换用）。</summary>
    public ITextLayout Layout => _layout;

    ITextFont ITextFontProvider.FirstFont => FirstLoadedFont();

    ITextFont ITextFontProvider.SelectFont(string text, int start, int length) =>
        SelectFont(text, start, length);

    private static TextAlignment ToCore(Alignment alignment) =>
        alignment switch
        {
            Alignment.Center => TextAlignment.Center,
            Alignment.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };

    /// <summary>
    /// 用当前配置构造排版输入。所有尺寸都应是<b>构建空间</b>。
    /// </summary>
    private TextLayoutOptions BuildOptions(Vector2 size, Vector2 offset) =>
        new()
        {
            Fonts = this,
            Text = _text.Value ?? "",
            Size = size,
            Offset = offset,
            FontSize = BuildFontSize,
            LineSpacing = LineSpacing,
            LetterSpacing = LetterSpacing,
            AutoBreakLine = AutoBreakLine,
            XAlignment = ToCore(XAlignment),
            YAlignment = ToCore(YAlignment),
        };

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
        DisplaySize = new DynamicValue<float?>(BuildFontSize * MathF.Max(scale, 0.01f));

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

    /// <summary>
    /// 上次解析到的资源提供者。用于检测「换了提供者」并清掉旧的字形缓存
    /// （缓存里的 <see cref="Font"/> 属于旧提供者，旧提供者被释放后就失效了）。
    /// </summary>
    private IResourceProvider cacheProvider;

    /// <summary>
    /// 解析当前资源提供者：显式提供者优先，否则从所属容器的 Context 取
    /// （取不到时 <see cref="ContextCapabilities"/> 已记过警告，返回 null）。
    /// </summary>
    private IResourceProvider ResolveProvider()
    {
        IResourceProvider provider = ResourceProvider;
        if (provider == null && !TryGetContextCapability(out provider))
            provider = null;

        if (!ReferenceEquals(provider, cacheProvider))
        {
            cacheProvider = provider;
            _charCache.Clear();
        }

        return provider;
    }

    private Font TryGetFont(string id)
    {
        var provider = ResolveProvider();
        if (provider == null)
            return null;

        try
        {
            return provider.GetResource<Font>(id).GetAwaiter().GetResult();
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

    private Font SelectFont(string text, int start, int length)
    {
        if (length <= 0)
            return null;

        string cluster = text.Substring(start, length);

        if (_charCache.TryGetValue(cluster, out var cached))
            return cached;

        bool emojiPresentation = IsEmojiPresentation(cluster);

        int codepoint;
        try
        {
            codepoint = char.ConvertToUtf32(cluster, 0);
        }
        catch (ArgumentException)
        {
            return null;
        }

        Font fallback = null;

        foreach (var id in _fontId)
        {
            if (string.IsNullOrEmpty(id))
                continue;

            var candidate = TryGetFont(id);
            if (candidate == null)
                continue;

            // 彩色呈现的序列（©️、1️⃣、ZWJ/国旗/肤色）必须优先交给
            // 带彩色表的字体，即使前面的文字字体也有 base 字形。
            if (emojiPresentation && candidate.HasColorGlyphs)
            {
                _charCache.TryAdd(cluster, candidate);
                return candidate;
            }

            if (fallback == null && candidate.HasGlyph(codepoint))
                fallback = candidate;
        }

        // 没有彩色字体时退回能画 base 字形的字体（单色 emoji 字体等）。
        if (fallback != null)
            _charCache.TryAdd(cluster, fallback);

        return fallback;
    }

    private static bool IsEmojiPresentation(string cluster)
    {
        bool emojiBase = false;

        foreach (var rune in cluster.EnumerateRunes())
        {
            int v = rune.Value;

            // VS16 / ZWJ / keycap / 肤色 / 国旗：明确是彩色序列。
            if (
                v == 0xFE0F
                || v == 0x200D
                || v == 0x20E3
                || (v >= 0x1F3FB && v <= 0x1F3FF)
                || (v >= 0x1F1E6 && v <= 0x1F1FF)
            )
                return true;

            if (v >= 0x1F000 && v <= 0x1FAFF)
                emojiBase = true;
            else if (v >= 0x2600 && v <= 0x27BF)
                emojiBase = true;
        }

        return emojiBase;
    }

    #endregion

    #region 度量

    // 说明：本区所有 <c>Build*</c> 私有方法返回「构建空间」的值（按 FontSize 排版）；
    // 公开方法把它们乘上 DisplayScale，返回「显示空间」的值 ——
    // 也就是调用方真正看到、能用来做布局与命中判定的尺寸。

    /// <summary>构建空间的单行框高度（ascender - descender）。</summary>
    private float BuildLineBoxHeight() =>
        _layout.LineBoxHeight(BuildOptions(Vector2.Zero, Vector2.Zero));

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
    public float GetAscentOvershoot(string line) =>
        _layout.AscentOvershoot(line, BuildOptions(Vector2.Zero, Vector2.Zero)) * DisplayScale;

    /// <summary>构建空间的行距。</summary>
    private float BuildLineStep() => _layout.LineStep(BuildOptions(Vector2.Zero, Vector2.Zero));

    /// <summary>行与行之间的 baseline 前进量（显示空间）。</summary>
    public float GetLineStep() => BuildLineStep() * DisplayScale;

    /// <summary>构建空间的文本尺寸。</summary>
    private Vector2 BuildTextSize(string s) =>
        _layout.Measure(s ?? "", BuildOptions(Vector2.Zero, Vector2.Zero));

    /// <summary>
    /// 测量一段文本（显示空间；不读自身 Size，因此不会与布局形成循环依赖）。
    /// </summary>
    public Vector2 GetTextSize(string s) => BuildTextSize(s) * DisplayScale;

    /// <summary>第 <paramref name="index"/> 个字符之前的插入点位置（显示空间）。</summary>
    public Vector2 GetWhereIndexCharIs(string text, int index) =>
        _layout.IndexPosition(text, index, BuildOptions(Vector2.Zero, Vector2.Zero)) * DisplayScale;

    /// <summary>
    /// 按控件宽度自动换行（只用字体度量，不建字形纹理）。
    /// </summary>
    /// <param name="source">原文</param>
    /// <param name="availableWidth">可用宽度（<b>显示空间</b>）</param>
    public string BreakLines(string source, float availableWidth)
    {
        // 断行在构建空间判定：把显示空间的可用宽度换算回去。
        // 缩放是等比的，所以换行位置不随 DisplaySize 变化 —— 动画时不会跳行。
        float buildWidth = availableWidth / MathF.Max(DisplayScale, 1e-4f);
        return _layout.Wrap(source ?? "", buildWidth, BuildOptions(Vector2.Zero, Vector2.Zero));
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
        // 断行、对齐、行距、视口剔除都在 Core 的 ITextLayout 里；
        // 这里只负责把显示空间尺寸换算成构建空间、调用排版器、写顶点。
        float displayScale = DisplayScale;
        float safeScale = MathF.Max(displayScale, 1e-4f);

        var buildSize = size / safeScale;
        var buildOffset = offset / safeScale;

        _layout.Layout(BuildOptions(buildSize, buildOffset), _layoutResult);

        if (!_layoutResult.Complete)
        {
            // 字体/字形资源还没就绪、这次排不出字形：
            // 必须让缓存失效重试，否则这一帧的空结果会被永久记住。
            // （单纯被视口剔除不算不完整，见 TextLayoutResult.Complete 的说明。）
            ContentIncomplete = true;
            if (!_reportedNoGlyph)
            {
                _reportedNoGlyph = true;
                Log.Debug(
                    $"[UIText] '{Name}' produced no glyphs for text (len={_layoutResult.WrappedText.Length}); will retry every frame.",
                    foldKey: "UIText.NoGlyph"
                );
            }

            return false;
        }

        var col = color.Value;

        // 彩色字形（emoji / COLR）自带 RGB，顶点色只能保留 alpha；
        // 否则文字颜色会把它们乘成单色。
        var colorGlyphCol = new RgbaFloat(1f, 1f, 1f, col.A);

        foreach (var glyph in _layoutResult.Glyphs)
        {
            // 唯一一处换算到显示空间：位置与尺寸一起乘。
            //
            // 位置吸附到整数像素：HarfBuzz 的 advance 是小数，字形落在半像素上时
            // 线性采样会把笔画拆到相邻两像素，表现为某个字明显发灰、发虚。
            var position = glyph.Position * displayScale;
            position = new Vector2(MathF.Round(position.X), MathF.Round(position.Y));

            writer.Quad(
                position,
                glyph.Size * displayScale,
                glyph.Glyph.IsColor ? colorGlyphCol : col,
                glyph.Glyph.ResourceSet
            );
        }

        _reportedNoGlyph = false;
        return true;
    }

    #endregion
}
