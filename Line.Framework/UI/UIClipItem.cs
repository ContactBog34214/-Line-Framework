using System.Numerics;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// 裁剪管线项：把所有子项的绘制区域裁到指定矩形内。
/// <para>
/// 放进容器的 <see cref="UIContainer.LayoutPipeline"/> 即可生效。它只写
/// <see cref="UIView.HasClip"/> / <see cref="UIView.ClipRect"/> —— 绘制、命中测试、
/// 顶点裁剪三处都读这一对字段，因此裁剪范围在三个环节里天然一致
/// （不会出现「画的时候裁了、点的时候没裁」）。
/// </para>
/// <para>
/// <b>参数是 <see cref="DynamicValue{T}"/></b>：裁剪区可以做动画（例如展开 / 收起、
/// 跟随滚动），而且 <c>Scale</c> 部分是容器尺寸的百分比，窗口缩放时会自动跟随。
/// </para>
/// <para>
/// <b>自动绑定</b>：构造时传入 <see cref="UIContainer"/>，它会
/// ①把自己加进该容器的管线；②订阅参数变化以把容器标脏。
/// 这样「创建即生效」，不需要调用方记得 <c>Add</c> 与 <c>Invalidate</c>。
/// </para>
/// </summary>
public sealed class UIClipItem : PipelineItem<LayoutContext>
{
    /// <summary>绑定的容器（构造时传入，用于把参数变化转成布局脏标记）。</summary>
    public UIContainer Container { get; }

    /// <summary>是否启用裁剪。<c>false</c> 时不改动任何 view。</summary>
    public DynamicValue<bool> Enabled { get; set; } = new(true, false);

    /// <summary>
    /// 裁剪矩形的位置（容器空间）。<c>offset</c> 绝对值，<c>scale</c> 为容器尺寸的百分比。
    /// </summary>
    public DynamicValue<Coord2> Position { get; set; } = new(new Coord2());

    /// <summary>
    /// 裁剪矩形的尺寸（容器空间）。语义同 <see cref="Position"/>。
    /// <para>默认 <c>scale = (1,1)</c>，即铺满容器。</para>
    /// </summary>
    public DynamicValue<Coord2> Size { get; set; } = new(new Coord2(Vector2.Zero, Vector2.One));

    /// <summary>
    /// 构造并<b>自动绑定</b>到容器：加进管线，并订阅参数变化。
    /// </summary>
    /// <param name="container">要裁剪其子项的容器</param>
    public UIClipItem(UIContainer container)
    {
        Container = container ?? throw new ArgumentNullException(nameof(container));

        // 先挂监听再加进管线：Add 会触发一次 OnUpdate，此时已有订阅者才不会被吞掉。
        Subscribe(Enabled);
        Subscribe(Position);
        Subscribe(Size);

        container.LayoutPipeline.Add(this);
    }

    private void Subscribe<T>(DynamicValue<T> value)
    {
        if (value != null)
            value.OnChange += _ => Container.LayoutDirty = true;
    }

    /// <inheritdoc/>
    public override bool Do(LayoutContext ctx)
    {
        if (!Enabled.Value)
            return true;

        var size = ctx.ContainerSize;
        Vector2 pos = Position.Value.Offset + Position.Value.Scale * size;
        Vector2 dim = Size.Value.Offset + Size.Value.Scale * size;

        // 上面算出来的是<b>布局空间</b>（未缩放）的矩形，而 ClipRect 的每个消费者
        // —— 绘制裁剪（UIView.BuildScreenClipPolygon，用父变换）、命中
        // （ClipRect.Contains(父空间点)）—— 拿到的都是<b>显示器空间</b>的坐标
        // （view.Rect 已乘过缩放）。所以这里必须乘上同一个累积缩放，
        // 否则 Scale<1 时裁剪框比实际画面大一圈，滚出可视区的行照样能被点中。
        float scale = Container?.LayoutScale ?? 1f;
        var clip = new UIRect(pos * scale, dim * scale);

        foreach (var view in ctx.Views)
        {
            // 与已有的裁剪求交：多个 UIClipItem 叠加时取交集，语义与嵌套容器一致。
            view.ClipRect = view.HasClip ? view.ClipRect.Intersect(clip) : clip;
            view.HasClip = true;
        }

        // 容器自身命中（TouchMode.All）也要受裁剪约束
        if (ctx.Container != null)
        {
            ctx.Container.SelfClipRect = ctx.Container.SelfHasClip
                ? ctx.Container.SelfClipRect.Intersect(clip)
                : clip;
            ctx.Container.SelfHasClip = true;
        }

        return true;
    }
}
