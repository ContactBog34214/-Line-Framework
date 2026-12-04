using System.Numerics;
using Line.Framework.Resource;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 性能曲线：把最近 N 个采样按分类着色画成柱状图，可叠加刻度线与刻度文字。
/// <para>
/// <b>内容每帧都会变</b>（新采样进来），所以 <see cref="Update"/> 每次都让内容失效 ——
/// 这个控件没法靠缓存省事，也不该假装能。
/// </para>
/// </summary>
public class PerformanceChart : UIWidget
{
    private readonly CircularBuffer<double> _buffer = new(256);
    private readonly UIText _label;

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

    /// <summary>每个单位采样对应多少像素高度。</summary>
    public double Multiple { get; set; } = 20;

    /// <inheritdoc/>
    /// <remarks>柱状图与刻度线都按尺寸现算，放大时重画更清晰。</remarks>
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

    /// <summary>刻度线粗细。</summary>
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

    /// <summary>刻度文字字号。</summary>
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

    /// <summary>刻度文字偏移。</summary>
    public Vector2 MarkTextOffset { get; set; } = new(10, 0);

    #endregion

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        int num = Num.Value;
        if (num < 1 || size.X <= 0 || size.Y <= 0)
            return;

        double markSize = EnableMark.Value ? MarkSize.Value : 0;
        var colors = Colors.Value ?? [new RgbaFloat(255, 255, 255, 255)];

        RgbaFloat ColorOf(double value)
        {
            short idx = Classifier?.Invoke(value) ?? 0;
            if (idx >= 0 && idx < colors.Length)
                return colors[idx];
            return colors.Length > 0 ? colors[^1] : new RgbaFloat(1f, 1f, 1f, 1f);
        }

        int count = (int)_buffer.Count;
        num = Math.Min(num, count);

        double width = (size.X - markSize * 2) / Math.Max(num, 1);
        double x = markSize;
        double bottom = size.Y - markSize;

        for (int i = count - num; i < count; i++)
        {
            if (i < 0)
                continue;

            double value = _buffer[i];
            float h = (float)(Multiple * value);

            writer.Quad(
                new Vector2((float)x, (float)bottom - h),
                new Vector2((float)width, h),
                ColorOf(value)
            );

            x += width;
        }

        if (!EnableMark.Value)
        {
            // 关掉刻度时仍然铺一条底线，否则图表贴着窗口边缘完全看不出边界。
            if (EnableBaseline.Value)
                writer.Quad(
                    new Vector2(0, size.Y - (float)MarkSize.Value),
                    new Vector2(size.X, (float)MarkSize.Value),
                    MarkColor.Value
                );
            return;
        }

        DrawMarks(writer, size, markSize, colors);
    }

    private void DrawMarks(IVertexWriter writer, Vector2 size, double markSize, RgbaFloat[] colors)
    {
        var selColor = MarkColor.Value;

        void Line(double yFromBottom, RgbaFloat color) =>
            writer.Quad(
                new Vector2(0, size.Y - (float)markSize - (float)yFromBottom),
                new Vector2(size.X, (float)markSize),
                color
            );

        Line(0, selColor);

        var marks = Mark.Value ?? [];

        foreach (var mark in marks)
        {
            double h = mark * Multiple;

            // 刻度线颜色跟随分类，便于一眼看出阈值区间。
            short idx = Classifier?.Invoke(mark) ?? -1;
            var color = idx >= 0 && idx < colors.Length ? colors[idx] : selColor;

            Line(h, color);

            // 刻度文字：借用文本控件直接往同一个写入器里画，不需要嵌套收集器。
            // Y 用「基线 - 柱高 - 字号」：原来写成 size.Y - h - size.Y 等于 -h，
            // 文字跑到矩形上方，被 EmitInto 的视口判据全部剔除（现象是刻度值全都不显示）。
            _label.Text = MarkPrefix?.Invoke(mark) ?? mark.ToString();
            _label.color = color;
            _label.EmitInto(
                writer,
                size,
                new Vector2((float)markSize, size.Y - (float)h - MarkFontSize) + MarkTextOffset
            );
        }

        if (marks.Length == 0)
            return;

        double totalHeight = marks.Max() * Multiple;

        Line(totalHeight, selColor);

        // 左右两根竖向标尺 + 顶部横线，构成一个完整边框。
        // 早先只留了右边那根，所以左边的白框“消失”了。
        writer.Quad(
            new Vector2(0, size.Y - (float)totalHeight),
            new Vector2((float)markSize, (float)totalHeight),
            selColor
        );

        writer.Quad(
            new Vector2(size.X - (float)markSize, size.Y - (float)totalHeight),
            new Vector2((float)markSize, (float)totalHeight),
            selColor
        );
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _label.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
