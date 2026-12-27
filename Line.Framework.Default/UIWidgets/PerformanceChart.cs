using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 性能曲线：把最近 N 个采样按分类着色画成柱状图，可叠加刻度线与刻度文字。
/// <para>
/// <b>柱由 GPU 程序化绘制</b>：CPU 只把可见采样压成 4 字节写进材质 UBO
/// （高 16 位 RGB565、低 16 位归一化柱高，容量 1024），材质 pass 用一个
/// 覆盖全画布的 marker quad + 片元着色器按高度直接画柱。每帧不再生成 N 个
/// 四边形；同一像素覆盖多根亚像素柱时取最大值，尖峰不会因为采样不足而丢失。
/// </para>
/// <para>
/// <b>渲染在离屏材质上</b>（<see cref="ShaderContainer"/>）：主 pass 只合成
/// 一个 quad。材质交换链按环形顺序轮转（<c>materialBufferCount</c>），
/// 已经完成的上一张可以直接呈现，不会为了等当前帧而卡住合成。
/// </para>
/// <para>
/// <b>刻度层（刻度线、边框、刻度文字）与采样无关</b> —— 只依赖
/// <see cref="Mark"/> / <see cref="MarkColor"/> / <see cref="Multiple"/> / 字体 / 尺寸，
/// 仍用顶点四边形拼出来并缓存在 <see cref="_decorations"/> 里，配置不变就不重排、
/// 不重新格式化文字。着色器靠负的顶点色区分「柱画布」与这些普通 UI 几何。
/// </para>
/// </summary>
public class PerformanceChart : ShaderContainer
{
    /// <summary>
    /// 材质 UBO 里能容纳的最大采样数。
    /// <para>
    /// 每个采样压缩成 4 字节（高 16 位 RGB565，低 16 位归一化柱高），
    /// 1024 个正好 4096 字节。这个上限是被 <b>SDL3 的 uniform push</b> 卡住的：
    /// <c>SDL_PushGPUFragmentUniformData</c> 每个槽位实际只能可靠接收约 4KB
    /// （SDL 文档未写明，实测超出部分被静默截断）。Veldrid 没有这个限制，
    /// 但为了两个后端行为一致统一按 4KB 设计。
    /// </para>
    /// </summary>
    private const int MaxVisibleSamples = 1024;

    private const int UniformByteCount = MaxVisibleSamples * sizeof(uint);

    private readonly CircularBuffer<double> _buffer = new(256);
    private readonly UIText _label;

    /// <summary>标签的资源提供者是否来自构造注入（显式）；否则每帧从 Context 重新解析。</summary>
    private readonly bool labelHasExplicitProvider;

    /// <summary>
    /// UBO 内容：每个 uint = (RGB565 &lt;&lt; 16) | height16。std140 里按
    /// <c>uvec4[256]</c> 排列，C# 直接按 uint 顺序写即可。
    /// </summary>
    private readonly uint[] _uniformUints = new uint[MaxVisibleSamples];

    /// <summary>柱画布 marker quad 的参数（经顶点色传给着色器，不占 UBO 空间）。</summary>
    private RgbaFloat _barQuadColor = new(-1f, 0f, 0f, 1f);
    private Vector2 _barUvMin = Vector2.Zero;
    private Vector2 _barUvMax = Vector2.One;

    private long _samplesVersion;
    private long _uploadedSamplesVersion = -1;
    private RgbaFloat[] _uploadedColors;
    private Func<double, short> _uploadedClassifier;
    private int _uploadedVisible = -1;
    private float _uploadedHeightScale = float.NaN;
    private float _uploadedBarsPerPixel = float.NaN;
    private bool _reportedCapacityClamp;

    /// <summary>刻度层顶点（局部空间）。与采样数据无关，配置不变就复用。</summary>
    private readonly VertexSink _decorations = new();
    private DecorKey _decorKey;
    private bool _decorValid;

    /// <summary>分类色为空时的兜底，避免每次重建都新建数组。</summary>
    private static readonly RgbaFloat[] DefaultColors = [new(1f, 1f, 1f, 1f)];

    /// <summary>材质 pass 的直通顶点着色器：位置已是 NDC，原样输出颜色与 UV。</summary>
    private const string DefaultVertexShaderSource =
        @"
#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 2) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0, 1);
    fsin_Color = Color;
    fsin_UV = UV;
}";

    /// <summary>
    /// 材质 pass 片元着色器：柱由采样值直接算出，其余几何走普通采样。
    /// <para>
    /// 负顶点色（r &lt; 0）是覆盖整块画布的 marker quad；它的
    /// <c>g / a</c> 分量分别携带采样数和一个像素覆盖的柱数。
    /// 刻度线、边框、文字都是正常颜色，仍按材质纹理 × 顶点色绘制。
    /// </para>
    /// <para>
    /// UBO 只有 4KB（1024 个 uint）：高 16 位 RGB565、低 16 位归一化柱高。
    /// 参数放在顶点色里，是为了把全部空间留给采样数据 ——
    /// SDL3 的 uniform push 每个槽位可靠上限约 4096 字节。
    /// </para>
    /// </summary>
    private const string DefaultFragmentShaderSource =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec2 fsin_UV;

layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

// 1024 个紧凑采样：uvec4 每项 4 个 uint，共 256 项 = 4096 字节。
layout(set = 1, binding = 0, std140) uniform Material
{
    uvec4 Samples[256];
} m;

void main()
{
    // 刻度线 / 边框 / 文字：正常走材质采样。
    if (fsin_Color.r >= 0.0)
    {
        fsout_Color = texture(_texture, fsin_UV) * fsin_Color;
        return;
    }

    // marker quad 的顶点色：g = 采样数，a = 每像素覆盖的柱数。
    float num = fsin_Color.g;
    if (num < 0.5)
        discard;

    float u = fsin_UV.x;
    float v = fsin_UV.y;
    if (u < 0.0 || u >= 1.0 || v < 0.0 || v >= 1.0)
        discard;

    // 一个像素可能覆盖多根亚像素柱：取覆盖范围内的最大高度（尖峰不丢）。
    int start = clamp(int(floor(u * num)), 0, int(num) - 1);
    int span = int(ceil(max(fsin_Color.a, 1.0))) + 1;
    int limit = int(num);

    uint bestPacked = 0u;
    float bestHeight = -1.0;

    for (int k = 0; k < span; ++k)
    {
        int i = start + k;
        if (i >= limit)
            break;

        uint packed = m.Samples[i >> 2][i & 3];
        float h = float(packed & 0xFFFFu) / 65535.0;
        if (h > bestHeight)
        {
            bestHeight = h;
            bestPacked = packed;
        }
    }

    if (bestHeight <= 0.0)
        discard;

    // 柱从底部往上画。
    if ((1.0 - v) > bestHeight)
        discard;

    uint rgb = bestPacked >> 16;
    fsout_Color = vec4(
        float((rgb >> 11) & 31u) / 31.0,
        float((rgb >> 5) & 63u) / 63.0,
        float(rgb & 31u) / 31.0,
        1.0
    );
}";

    /// <param name="manager">
    /// 字体 / 字形资源（显式覆盖）；<c>null</c> = 从所属容器的 Context 取。
    /// </param>
    /// <param name="device">渲染线程所属设备（与主渲染器同一个）。</param>
    /// <param name="quadLayout">主渲染器采样纹理用的资源布局。</param>
    /// <param name="whiteResourceSet">主渲染器的白纹理资源集（纯色顶点兜底）。</param>
    /// <param name="vertexShaderSource">自定义顶点着色器；null 使用内置直通着色器。</param>
    /// <param name="fragmentShaderSource">自定义片元着色器；null 使用内置直通着色器。</param>
    /// <param name="uiSizeProvider">
    /// UI 空间尺寸提供者（通常是窗口尺寸）。传 null 时材质按容器尺寸分配，
    /// 尺寸变化才重建 —— 性能曲线通常不需要随窗口缩放，所以默认 null。
    /// </param>
    /// <param name="materialBufferCount">材质交换链槽位数；默认 2，内容晚一帧呈现。</param>
    /// <param name="immediateMode">true 时材质当帧生效（会等待 fence）。</param>
    public PerformanceChart(
        ResourceManager manager,
        IGraphicsDevice device,
        IResourceLayout quadLayout,
        IResourceSet whiteResourceSet,
        string vertexShaderSource = null,
        string fragmentShaderSource = null,
        Func<Vector2> uiSizeProvider = null,
        int materialBufferCount = 2,
        bool immediateMode = false
    )
        : base(
            device,
            quadLayout,
            whiteResourceSet,
            vertexShaderSource ?? DefaultVertexShaderSource,
            fragmentShaderSource ?? DefaultFragmentShaderSource,
            uiSizeProvider,
            materialUniformBytes: UniformByteCount,
            materialBufferCount,
            immediateMode
        )
    {
        if (manager != null)
            labelHasExplicitProvider = true;

        _label = new UIText(manager)
        {
            FontSize = 24,
        };
    }

    #region 数据

    /// <summary>推入一个采样。</summary>
    public void Update(double value)
    {
        _buffer.Add(value);
        _samplesVersion++;

        // 内容仍要失效：刻度层依赖 DynamicValue 配置，而材质重渲的
        // 判定也以内容版本为锚。柱本身不写顶点，只更新 UBO。
        InvalidateContent();
    }

    /// <summary>缓冲区容量。</summary>
    public long BufferSize
    {
        get => _buffer.Size;
        set
        {
            _buffer.Size = value;
            InvalidateContent();
        }
    }

    /// <summary>要显示的柱数（不足时用实际采样数）。</summary>
    public DynamicValue<int> Num { get; set; } = 10;

    /// <summary>按采样值分类，返回颜色索引。</summary>
    public Func<double, short> Classifier { get; set; } =
        v => v < 5 ? (short)0 : v < 20 ? (short)1 : (short)2;

    /// <summary>每个单位采样对应多少像素高度（构建时会乘累积缩放）。</summary>
    public double Multiple { get; set; } = 20;

    /// <inheritdoc/>
    /// <remarks>
    /// 柱状图与刻度层都按缩放后的尺寸重画。所有像素量（<see cref="Multiple"/>、
    /// 刻度粗细、文字偏移/字号）在 <see cref="BuildContent"/> 里统一乘 <see cref="UIWidget.RenderScale"/>，
    /// 保证放大后比例一致、文字按新字号重新光栅化。
    /// </remarks>
    public override bool CanScale => true;

    /// <summary>
    /// 分类颜色表。
    /// <para>
    /// 不能写成集合表达式：目标是 <see cref="DynamicValue{T}"/> 而不是数组，
    /// 集合表达式的“构造目标”必须是可构造类型。这里必须显式 new 出数组再隐式转换。
    /// </para>
    /// </summary>
    public DynamicValue<RgbaFloat[]> Colors { get; set; } =
        new RgbaFloat[]
        {
            new(0, 127, 0, 255),
            new(98, 127, 0, 255),
            new(127, 0, 0, 255),
        };

    #endregion

    #region 刻度

    /// <summary>刻度值（按 <see cref="Multiple"/> 换算成像素高度）。</summary>
    public DynamicValue<double[]> Mark { get; set; } = new double[] { 5, 20 };

    /// <summary>是否画刻度。</summary>
    public DynamicValue<bool> EnableMark { get; set; } = true;

    /// <summary>刻度线粗细（构建时会乘累积缩放）。</summary>
    public DynamicValue<double> MarkSize { get; set; } = 3;

    /// <summary>刻度线颜色（未按分类着色时）。</summary>
    public DynamicValue<RgbaFloat> MarkColor { get; set; } = new RgbaFloat(1f, 1f, 1f, 1f);

    /// <summary>刻度线粗细的那条底线是否画。</summary>
    public DynamicValue<bool> EnableBaseline { get; set; } = true;

    /// <summary>刻度文字用的字体链。</summary>
    public List<string> MarkFontId
    {
        get => _label.FontId;
        set
        {
            _label.FontId = value;
            InvalidateContent();
        }
    }

    /// <summary>刻度文字字号（构建时会乘累积缩放）。</summary>
    public float MarkFontSize
    {
        get => _label.FontSize.Value;
        set
        {
            _label.FontSize = value;
            InvalidateContent();
        }
    }

    /// <summary>刻度文字格式。</summary>
    public Func<double, string> MarkPrefix { get; set; } = v => $"{v}";

    /// <summary>刻度文字偏移（构建时会乘累积缩放）。</summary>
    public Vector2 MarkTextOffset { get; set; } = new(10, 0);

    #endregion

    /// <inheritdoc/>
    public override (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f,
        UIClipRegion inheritedClip = default
    )
    {
        lock (FrameworkSync.Gate)
        {
            // 在材质 pass 之前把采样写进 UBO。数据没变时不 SetUniforms，
            // 这样图表静止期间材质可以完全复用缓存。
            if (Visible.Value)
                SyncMaterialData(size, inheritedScale * EffectiveScale);

            return base.Compose(arena, transform, size, opacity, frame, inheritedScale, inheritedClip);
        }
    }

    /// <summary>
    /// 把当前可见采样写进材质 UBO（只写最后 <c>visible</c> 项）。
    /// <para>
    /// 每个 uint 为 <c>(RGB565 &lt;&lt; 16) | height16</c>，与着色器里的
    /// <c>uvec4 Samples[256]</c> 一一对应。采样数、每像素柱数等参数
    /// 不进 UBO，而是写进 marker quad 的顶点色 / UV。
    /// </para>
    /// </summary>
    private void SyncMaterialData(Vector2 size, float scale)
    {
        if (size.X <= 0f || size.Y <= 0f || !(scale > 0f) || float.IsNaN(scale))
            return;

        int buffered = (int)_buffer.Count;
        int requested = Math.Min(Num.Value, buffered);
        int visible = Math.Clamp(requested, 0, MaxVisibleSamples);

        if (requested > MaxVisibleSamples && !_reportedCapacityClamp)
        {
            _reportedCapacityClamp = true;
            Log.Warning(
                $"[PerformanceChart] visible samples {requested} exceed the material capacity "
                    + $"({MaxVisibleSamples}); only the newest {MaxVisibleSamples} are drawn."
            );
        }

        float pixelWidth = Math.Max(size.X * scale, 1e-4f);
        float pixelHeight = Math.Max(size.Y * scale, 1e-4f);

        float markSize = (float)(MarkSize.Value * scale);
        float insetPx = EnableMark.Value ? Math.Max(markSize, 0f) : 0f;
        float barWidth = Math.Max(pixelWidth - insetPx * 2f, 1e-4f);
        float barHeight = Math.Max(pixelHeight - insetPx * 2f, 1e-4f);

        // 每毫秒对应的柱高（归一化到柱绘制区），直接编码进 16 位。
        float heightScale = (float)(Multiple * scale) / barHeight;
        float insetU = insetPx / pixelWidth;
        float insetV = insetPx / pixelHeight;
        float barsPerPixel = visible / barWidth;

        // 绘制参数走 marker quad 的顶点色 / UV，不占 UBO 空间：
        // r &lt; 0 作标记，g = 采样数，a = 每像素覆盖的柱数。
        _barQuadColor = new RgbaFloat(-1f, visible, 0f, barsPerPixel);
        _barUvMin = new Vector2(insetU, insetV);
        _barUvMax = new Vector2(1f - insetU, 1f - insetV);

        var colors = Colors.Value ?? DefaultColors;
        var classifier = Classifier;

        bool changed =
            _samplesVersion != _uploadedSamplesVersion
            || !ReferenceEquals(colors, _uploadedColors)
            || !ReferenceEquals(classifier, _uploadedClassifier)
            || _uploadedVisible != visible
            || _uploadedHeightScale != heightScale
            || _uploadedBarsPerPixel != barsPerPixel;

        if (!changed)
            return;

        int first = buffered - visible;
        for (int i = 0; i < visible; i++)
        {
            double value = _buffer[first + i];

            float height = 0f;
            if (double.IsFinite(value) && value > 0.0)
            {
                double normalized = value * heightScale;
                height = (float)Math.Clamp(normalized, 0.0, 1.0);
            }

            // 高 16 位 RGB565，低 16 位归一化柱高。
            uint height16 = (uint)(height * 65535f + 0.5f);
            uint rgb565 = PackRgb565(ColorOf(value, colors, classifier));
            _uniformUints[i] = (rgb565 << 16) | height16;
        }

        _uploadedSamplesVersion = _samplesVersion;
        _uploadedColors = colors;
        _uploadedClassifier = classifier;
        _uploadedVisible = visible;
        _uploadedHeightScale = heightScale;
        _uploadedBarsPerPixel = barsPerPixel;

        SetUniforms(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(_uniformUints.AsSpan())
        );
    }

    /// <summary>把颜色压成 RGB565（着色器里再展开成 0..1）。</summary>
    private static uint PackRgb565(in RgbaFloat c)
    {
        uint r = (uint)(Math.Clamp(c.R, 0f, 1f) * 31f + 0.5f);
        uint g = (uint)(Math.Clamp(c.G, 0f, 1f) * 63f + 0.5f);
        uint b = (uint)(Math.Clamp(c.B, 0f, 1f) * 31f + 0.5f);
        return (r << 11) | (g << 5) | b;
    }

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        if (Num.Value < 1 || size.X <= 0 || size.Y <= 0)
            return;

        // 可缩放控件：size 已经是缩放后的尺寸，像素量也要跟着乘，
        // 否则「刻度粗细按缩放后的 size 算、文字按 1x 算」，比例会失真。
        float scale = RenderScale;
        if (!(scale > 0f) || float.IsNaN(scale))
            scale = 1f;

        bool enableMark = EnableMark.Value;

        // 内嵌的 _label 是个没挂在容器上的独立 UIText（ParentContainer 为 null），
        // 自己看不到本控件的 Context —— 在这里把解析到的资源提供者转交给它
        // （每帧重新解析，跟着 Context 的变化走；构造注入的显式覆盖则不覆盖）。
        // 取不到时 ContextCapabilities 已记过警告（每种能力一次），此时 provider 为 null，
        // 要把标签的旧提供者也清掉 —— 否则它会继续用上下文外的（甚至已释放的）资源管理器。
        //
        // 只在 enableMark 时解析：关掉刻度后 BuildDecorations 不会写标签，
        // 这时报「缺提供者」是误报（而警告每种能力全局只有一次，会占掉真正需要它的控件的名额）。
        if (!labelHasExplicitProvider && enableMark)
        {
            TryGetContextCapability(out IResourceProvider provider);
            if (!ReferenceEquals(_label.ResourceProvider, provider))
            {
                _label.ResourceProvider = provider;

                // 刻度顶点缓存里烘进了旧提供者的字形顶点，而 DecorKey 不含提供者身份：
                // 不把缓存作废的话，换完提供者还会接着用旧字形的顶点。
                _decorValid = false;
            }
        }

        bool enableBaseline = EnableBaseline.Value;
        var colors = Colors.Value ?? DefaultColors;
        var classifier = Classifier;

        double markSize = MarkSize.Value * scale;
        double multiple = Multiple * scale;
        var textOffset = MarkTextOffset * scale;
        float fontSize = MarkFontSize * scale;

        // 关掉刻度时柱铺满宽度；底线仍按 MarkSize 的粗细画（与旧行为一致）。
        double inset = enableMark ? markSize : 0;

        // ---- ① 柱：整块画布交给材质着色器 ----
        //
        // 这里只写一个覆盖全画布的 marker quad，柱本身由片元着色器按
        // UBO 里的采样值直接算 —— 每帧不再生成 N 个四边形。
        // 负的顶点色是给着色器的标记（普通 UI 顶点色不会出现负分量），
        // 着色器据此区分「柱画布」与「刻度 / 文字」：后者正常采样材质纹理。
        // 写入 rect 的 alpha 与祖先透明度无关（材质 pass 里 forcedOpacity=1），
        // 组透明度在合成 quad 时统一乘。
        // UV 范围同时承担“扣掉刻度内边距”的映射：柱着色器直接用
        // 插值后的 uv 作为柱绘制区的归一化坐标。
        writer.Quad(
            Vector2.Zero,
            size,
            _barQuadColor,
            null,
            _barUvMin,
            _barUvMax
        );

        // ---- ② 刻度层：配置不变就复用上次的顶点 ----
        if (
            TryGetDecorations(
                size,
                scale,
                markSize,
                multiple,
                textOffset,
                fontSize,
                enableMark,
                enableBaseline,
                MarkColor.Value,
                Mark.Value ?? Array.Empty<double>(),
                colors,
                classifier,
                MarkPrefix,
                _label.FontId
            )
        )
        {
            var cached = _decorations.Span;
            for (int i = 0; i + 2 < cached.Length; i += 3)
                writer.Triangle(cached[i], cached[i + 1], cached[i + 2]);
        }
        else
        {
            // 字体/字形还没就绪：这一帧不算完整，别让空刻度被缓存下来。
            ContentIncomplete = true;
        }
    }

    /// <summary>分类取色（柱与刻度线共用）。</summary>
    private static RgbaFloat ColorOf(
        double value,
        RgbaFloat[] colors,
        Func<double, short> classifier
    )
    {
        short idx = classifier?.Invoke(value) ?? 0;
        if (idx >= 0 && idx < colors.Length)
            return colors[idx];
        return colors.Length > 0 ? colors[^1] : new RgbaFloat(1f, 1f, 1f, 1f);
    }

    /// <summary>刻度线取色：没有分类时用 <paramref name="fallback"/>。</summary>
    private static RgbaFloat MarkColorOf(
        double mark,
        RgbaFloat fallback,
        RgbaFloat[] colors,
        Func<double, short> classifier
    )
    {
        short idx = classifier?.Invoke(mark) ?? -1;
        return idx >= 0 && idx < colors.Length ? colors[idx] : fallback;
    }

    /// <summary>
    /// 确保刻度层缓存可用。配置签名不变时直接命中，避免每帧重新
    /// <c>MarkPrefix</c> 格式化、写 <c>_label.Text</c>、再走一遍排版。
    /// </summary>
    private bool TryGetDecorations(
        Vector2 size,
        float scale,
        double markSize,
        double multiple,
        Vector2 textOffset,
        float fontSize,
        bool enableMark,
        bool enableBaseline,
        RgbaFloat markColor,
        double[] marks,
        RgbaFloat[] colors,
        Func<double, short> classifier,
        Func<double, string> prefix,
        List<string> fontIds
    )
    {
        if (
            _decorValid
            && _decorKey.Matches(
                size,
                scale,
                markSize,
                multiple,
                textOffset,
                fontSize,
                enableMark,
                enableBaseline,
                markColor,
                marks,
                colors,
                classifier,
                prefix,
                fontIds
            )
        )
            return true;

        _decorations.Clear();

        if (
            !BuildDecorations(
                size,
                scale,
                markSize,
                multiple,
                textOffset,
                fontSize,
                enableMark,
                enableBaseline,
                markColor,
                marks,
                colors,
                classifier,
                prefix
            )
        )
        {
            _decorValid = false;
            return false;
        }

        _decorKey = new DecorKey(
            size,
            scale,
            markSize,
            multiple,
            textOffset,
            fontSize,
            enableMark,
            enableBaseline,
            markColor,
            marks,
            colors,
            fontIds,
            classifier,
            prefix
        );
        _decorValid = true;
        return true;
    }

    /// <summary>
    /// 重建刻度层。先写完所有纯色几何（刻度线、边框），最后统一写文字 ——
    /// 文字每个字形各有一份 ResourceSet，放最后只按字形切批，不会把纯色批切碎。
    /// </summary>
    private bool BuildDecorations(
        Vector2 size,
        float scale,
        double markSize,
        double multiple,
        Vector2 textOffset,
        float fontSize,
        bool enableMark,
        bool enableBaseline,
        RgbaFloat markColor,
        double[] marks,
        RgbaFloat[] colors,
        Func<double, short> classifier,
        Func<double, string> prefix
    )
    {
        void Line(double fromBottom, RgbaFloat color) =>
            _decorations.Quad(
                new Vector2(0, size.Y - (float)markSize - (float)fromBottom),
                new Vector2(size.X, (float)markSize),
                color
            );

        if (!enableMark)
        {
            // 关掉刻度时仍然铺一条底线，否则图表贴着窗口边缘完全看不出边界。
            if (enableBaseline)
                _decorations.Quad(
                    new Vector2(0, size.Y - (float)markSize),
                    new Vector2(size.X, (float)markSize),
                    markColor
                );
            return true;
        }

        Line(0, markColor);

        double totalHeight = 0;
        foreach (var mark in marks)
        {
            double raw = mark * multiple;
            if (!double.IsFinite(raw))
                continue;

            totalHeight = Math.Max(totalHeight, raw);
            Line(raw, MarkColorOf(mark, markColor, colors, classifier));
        }

        if (marks.Length > 0)
        {
            Line(totalHeight, markColor);

            // 左右两根竖向标尺 + 顶部横线，构成一个完整边框。
            _decorations.Quad(
                new Vector2(0, size.Y - (float)totalHeight),
                new Vector2((float)markSize, (float)totalHeight),
                markColor
            );

            _decorations.Quad(
                new Vector2(size.X - (float)markSize, size.Y - (float)totalHeight),
                new Vector2((float)markSize, (float)totalHeight),
                markColor
            );
        }

        // ---- 文字最后写 ----
        bool complete = true;
        _label.RenderScale = scale;
        try
        {
            foreach (var mark in marks)
            {
                double raw = mark * multiple;
                if (!double.IsFinite(raw))
                    continue;

                var color = MarkColorOf(mark, markColor, colors, classifier);
                _label.Text = prefix?.Invoke(mark) ?? mark.ToString();
                _label.color = color;

                // Y 用「基线 - 柱高 - 字号」：注意柱高与字号已经乘过 scale，
                // 与传入的缩放后 size.Y 处在同一个空间。
                complete &= _label.EmitInto(
                    _decorations,
                    size,
                    new Vector2((float)markSize, size.Y - (float)raw - fontSize) + textOffset
                );
            }
        }
        finally
        {
            // RenderScale 只在构建期间有效，别把状态漏给下一次。
            _label.RenderScale = 1f;
        }

        return complete;
    }

    /// <summary>
    /// 刻度层缓存键。数组/列表在这里拷一份快照，比较的是“内容是否仍然一致”，
    /// 所以内联修改同一个数组、或每次返回新数组的 <c>DynamicValue</c> lambda 都能被识别；
    /// 委托按引用比较 —— 换了 <see cref="MarkPrefix"/> 会失效，闭包内部状态变化则不会。
    /// </summary>
    private readonly struct DecorKey
    {
        private readonly Vector2 _size;
        private readonly float _scale;
        private readonly double _markSize;
        private readonly double _multiple;
        private readonly Vector2 _textOffset;
        private readonly float _fontSize;
        private readonly bool _enableMark;
        private readonly bool _enableBaseline;
        private readonly RgbaFloat _markColor;
        private readonly double[] _marks;
        private readonly RgbaFloat[] _colors;
        private readonly string[] _fontIds;
        private readonly Func<double, short> _classifier;
        private readonly Func<double, string> _prefix;

        public DecorKey(
            Vector2 size,
            float scale,
            double markSize,
            double multiple,
            Vector2 textOffset,
            float fontSize,
            bool enableMark,
            bool enableBaseline,
            RgbaFloat markColor,
            double[] marks,
            RgbaFloat[] colors,
            List<string> fontIds,
            Func<double, short> classifier,
            Func<double, string> prefix
        )
        {
            _size = size;
            _scale = scale;
            _markSize = markSize;
            _multiple = multiple;
            _textOffset = textOffset;
            _fontSize = fontSize;
            _enableMark = enableMark;
            _enableBaseline = enableBaseline;
            _markColor = markColor;
            _marks = marks.ToArray();
            _colors = colors.ToArray();
            _fontIds = fontIds.ToArray();
            _classifier = classifier;
            _prefix = prefix;
        }

        public bool Matches(
            Vector2 size,
            float scale,
            double markSize,
            double multiple,
            Vector2 textOffset,
            float fontSize,
            bool enableMark,
            bool enableBaseline,
            RgbaFloat markColor,
            double[] marks,
            RgbaFloat[] colors,
            Func<double, short> classifier,
            Func<double, string> prefix,
            List<string> fontIds
        )
        {
            return _size == size
                && _scale == scale
                && _markSize == markSize
                && _multiple == multiple
                && _textOffset == textOffset
                && _fontSize == fontSize
                && _enableMark == enableMark
                && _enableBaseline == enableBaseline
                && _markColor.Equals(markColor)
                && ReferenceEquals(_classifier, classifier)
                && ReferenceEquals(_prefix, prefix)
                && new ReadOnlySpan<double>(_marks).SequenceEqual(marks)
                && new ReadOnlySpan<RgbaFloat>(_colors).SequenceEqual(colors)
                && FontIdsEqual(_fontIds, fontIds);
        }

        private static bool FontIdsEqual(string[] snapshot, List<string> current)
        {
            if (snapshot.Length != current.Count)
                return false;

            for (int i = 0; i < snapshot.Length; i++)
            {
                if (!string.Equals(snapshot[i], current[i], StringComparison.Ordinal))
                    return false;
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _label.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
