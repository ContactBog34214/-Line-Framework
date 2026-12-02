using System.Numerics;

namespace Line.Framework.UI;

/// <summary>
/// 布局管线的上下文。
/// <para>
/// 所有布局项共享同一个实例、就地读写。<see cref="Views"/> 是<b>本次布局的工作列表</b>：
/// 筛选项可以直接从中移除元素，后续布局项与顶点阶段都看不见被移除的项 ——
/// 这就是“筛掉”与“改控件本身”解耦的地方（不要动 <c>Container.Children</c>，
/// 否则 view 缓存会跟着抖）。
/// </para>
/// <para>
/// 列表顺序<b>就是绘制顺序</b>（越靠后越在上）。要换次序就在管线里重排这个列表，
/// 系统没有 ZIndex。
/// </para>
/// </summary>
public sealed class LayoutContext
{
    /// <summary>正在布局的容器。</summary>
    public UIContainer Container { get; internal set; }

    /// <summary>容器自身尺寸，用于解析 <c>Coord2.scale</c>（父尺寸百分比）。</summary>
    public Vector2 ContainerSize { get; internal set; }

    /// <summary>本次布局要处理的 view 工作列表（顺序 = 绘制顺序）。</summary>
    public List<UIView> Views { get; internal set; }

    /// <summary>布局版本号，便于诊断“这次布局是哪一帧算的”。</summary>
    public int LayoutVersion { get; internal set; }

    /// <summary>容器内可用区域（默认铺满，已预留缩进 / padding 这类用法）。</summary>
    public UIRect ContentRect { get; internal set; }
}
