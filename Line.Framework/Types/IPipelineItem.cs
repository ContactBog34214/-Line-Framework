namespace Line.Framework.Types;

/// <summary>
/// 管线中的一环。
/// <para>
/// 管线处理的是<b>可变的上下文对象</b>（布局上下文、顶点上下文…），不是值：
/// <see cref="Run"/> 把同一个引用依次交给每一环，各环就地读写。因此这里刻意
/// <b>不用 <c>in</c> / <c>out</c></b> —— 用 <c>in T</c> 只挡住“换引用”却挡不住改字段，
/// 用 <c>out T</c> 则会逼每个“什么都不做”的环节也完整产出一份上下文（结构体时是纯复制，
/// 引用类型时是毫无意义的再赋值一次）。
/// </para>
/// <para>
/// <b>排序</b>：先按 <see cref="Priority"/> 升序，相同优先级再按加入管线的先后。
/// 第二段顺序由管线内部的自增序号保证，<b>不会</b>用列表下标 ——
/// 下标在 <see cref="Pipeline{T}.Remove"/> 之后会整体漂移，导致同优先级的执行顺序
/// 莫名其妙地变化，布局结果跟着跳。
/// </para>
/// </summary>
/// <typeparam name="T">上下文类型（引用类型）</typeparam>
public interface IPipelineItem<T>
{
    /// <summary>
    /// 执行次序，<b>小的先执行</b>。
    /// <para>
    /// 修改本属性会被视为一次更新：实现应触发 <see cref="OnUpdate"/>，
    /// 管线据此重新排序并向上传播变更。
    /// </para>
    /// </summary>
    int Priority { get; set; }

    /// <summary>
    /// 执行一环。
    /// </summary>
    /// <param name="ctx">上下文（就地修改）</param>
    /// <returns>
    /// <c>true</c> 继续执行后续环节；<c>false</c> 中断管线（后续环节本轮不执行）。
    /// <para>
    /// 中断用于“独占式”环节：例如筛完发现没有任何可见子项时，
    /// 后面的布局与顶点环节都没有跑的必要。
    /// </para>
    /// </returns>
    bool Do(T ctx);

    /// <summary>
    /// 本环节自身发生变化（参数被改、内部状态失效、优先级变化等）。
    /// <para>
    /// 管线订阅它，收到后作废排序快照并对外重新触发一次 <see cref="Pipeline{T}.OnUpdate"/>。
    /// 容器也订阅同一个事件来置脏 —— 所以<b>任何影响布局结果的字段变化都必须触发它</b>，
    /// 否则会表现为“改了参数但画面不变”，而且只在某些帧序下出现。
    /// </para>
    /// </summary>
    event Action<IPipelineItem<T>> OnUpdate;
}
