using System.Numerics;

namespace Line.Framework.UI;

/// <summary>
/// 合成器：把<b>一个</b>根容器变成 arena 里的一段顶点区间。
/// <para>
/// <b>只请求根容器</b>：下级容器自己会把子树合并成连续的一段再交给上级，
/// 所以合成器不存在“遍历树”这件事。它也因此可以极薄 —— 不做布局、不做变换、
/// 不做分批，那些分别属于容器、view 与渲染模块。
/// </para>
/// <para>
/// 做成可替换的接口是为了调试合成器（线框、只画某棵子树、统计顶点数）不必改容器代码。
/// <b>实现不得持有跨 root 的状态</b>：同一实例可能被用于多个根，缓存字典会让两棵树互相串。
/// </para>
/// </summary>
public interface IUIContainerCompositor
{
    /// <summary>
    /// 把 <paramref name="root"/> 及其全部子树写进 <paramref name="arena"/>。
    /// </summary>
    /// <param name="root">根容器</param>
    /// <param name="arena">共享顶点缓冲（渲染线程独占，调用前应已清空）</param>
    /// <param name="size">根容器尺寸（UI 空间）</param>
    /// <param name="frame">帧号（view 回收用；同一帧内多次调用应传同一个值）</param>
    /// <returns>本次写入的区间 <c>(start, count)</c></returns>
    /// <remarks>
    /// 根容器之上没有祖先，所以实现里传给 <c>Compose</c> 的 <c>inheritedScale</c>
    /// 用默认的 1 —— 根自己的 <see cref="UIContainer.Scale"/> 会从这一层开始向下累乘。
    /// </remarks>
    (int start, int count) Composite(UIContainer root, IArenaWriter arena, Vector2 size, int frame);
}

/// <summary>
/// 默认合成器：直接把根容器合成到 arena，不做任何额外工作。
/// <para>根容器的变换是单位阵、不透明度是 1 —— 根之上没有父容器。</para>
/// </summary>
public sealed class DefaultUIContainerCompositor : IUIContainerCompositor
{
    /// <inheritdoc/>
    public (int start, int count) Composite(
        UIContainer root,
        IArenaWriter arena,
        Vector2 size,
        int frame
    )
    {
        ArgumentNullException.ThrowIfNull(root);

        // inheritedScale 留默认 1：根之上没有祖先。
        return root.Compose(arena, Matrix3x2.Identity, size, 1f, frame);
    }
}
