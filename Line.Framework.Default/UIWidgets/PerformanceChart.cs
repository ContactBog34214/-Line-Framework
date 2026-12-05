using System.Numerics;
using Line.Framework.Resource;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 性能曲线：把最近 N 个采样按分类着色画成柱状图，可叠加刻度线与刻度文字。
/// <para>
/// <b>柱部分每帧都会变</b>（新采样进来），所以 <see cref="Update"/> 每次都让内容失效。
/// 但<b>刻度层（刻度线、边框、刻度文字）与采样无关</b> —— 它只依赖
/// <see cref="Mark"/> / <see cref="MarkColor"/> / <see cref="Multiple"/> / 字体 / 尺寸，
/// 所以整层缓存在 <see cref="_decorations"/> 里，配置不变就不重排、不重新格式化文字。
/// </para>
/// <para>
/// 写出顺序固定为「柱 → 刻度线与边框 → 刻度文字」：渲染器按 <c>IResourceSet</c>
/// 切批，纯色几何挨在一起才能合成一批，文字（每个字形各自一份资源集）统一放最后。
/// </para>
/// </summary>
public class PerformanceChart : UIWidget
{
    private readonly CircularBuffer<double> _buffer = new(256);
    private readonly UIText _label;

    /// <summary>刻度层顶点（局部空间）。与采样数据无关，配置不变就复用。</summary>
    private readonly VertexSink _decorations = new();
    private DecorKey _decorKey;
    private bool _decorValid;

    /// <summary>分类色为空时的兜底，避免每次重建都新建数组。</summary>
    private static readonly RgbaFloat[] DefaultColors = [new(1f, 1f, 1f, 1f)];

    public PerformanceChart(ResourceManager manager)
    {
        _label = new UIText(manager ?? throw new ArgumentNullException(nameof(manager)))
        {
            FontSize = 24,
        };
    }

    #region 数据

    /// <summary>推入一个采样。</summary>
    public void Update(double value)
    {
        _buffer.Add(value);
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
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        int num = Num.Value;
        if (num < 1 || size.X <= 0 || size.Y <= 0)
            return;

        // 可缩放控件：size 已经是缩放后的尺寸，像素量也要跟着乘，
        // 否则「柱宽按缩放后的 size 算、柱高按 1x 算」，比例会失真。
        float scale = RenderScale;
        if (!(scale > 0f) || float.IsNaN(scale))
            scale = 1f;

        bool enableMark = EnableMark.Value;
        bool enableBaseline = EnableBaseline.Value;
        var colors = Colors.Value ?? DefaultColors;
        var classifier = Classifier;

        double markSize = MarkSize.Value * scale;
        double multiple = Multiple * scale;
        var textOffset = MarkTextOffset * scale;
        float fontSize = MarkFontSize * scale;

        // 关掉刻度时柱铺满宽度；底线仍按 MarkSize 的粗细画（与旧行为一致）。
        double inset = enableMark ? markSize : 0;

        int count = (int)_buffer.Count;
        num = Math.Min(num, count);

        double width = (size.X - inset * 2) / Math.Max(num, 1);
        double bottom = Math.Max(size.Y - inset, 0);

        // ---- ① 柱：唯一每帧都变的部分 ----
        if (num > 0 && width > 0)
        {
            double x = inset;
            for (int i = count - num; i < count; i++)
            {
                double value = _buffer[i];
                double raw = multiple * value;

                // NaN/∞ 会让 Quad 的 size<=0 判据失效（NaN 比较恒 false），
                // 顶点一旦写进缓存，后面的矩阵变换与裁剪会整条被污染。
                if (double.IsFinite(raw))
                {
                    // 尖峰柱压到图表上限：否则几千像素高的四边形每帧都要在
                    // VertexClipper 里逐三角形裁剪一遍。
                    float h = (float)Math.Min(Math.Max(raw, 0), bottom);
                    if (h > 0f)
                        writer.Quad(
                            new Vector2((float)x, (float)bottom - h),
                            new Vector2((float)width, h),
                            ColorOf(value, colors, classifier)
                        );
                }

                // 非法样本也要占位，否则后面的柱会整体左移。
                x += width;
            }
        }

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
