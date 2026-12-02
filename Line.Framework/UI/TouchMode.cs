namespace Line.Framework.UI;

/// <summary>
/// 命中模式：决定一个控件在命中测试中能“吃掉”哪些结果。
/// <para>
/// 与形状判定（<see cref="UIWidget.HitTest"/>）正交：形状回答“打没打中我”，
/// 本枚举回答“打中之后算不算数”。两者都要成立，控件才会被返回。
/// </para>
/// </summary>
public enum TouchMode
{
    /// <summary>
    /// 完全不可命中：既不响应自身，也不影响子项。
    /// <para>用于纯装饰层（背景、光晕），避免它吞掉下层控件的点击。</para>
    /// </summary>
    None = 0,

    /// <summary>
    /// 只有命中子控件时才算命中；子项全部未命中时本次点击<b>穿透</b>到更下层的兄弟。
    /// <para>这是 <see cref="UIContainer"/> 的默认值：面板本身不是可点区域。</para>
    /// <para>叶子控件设成此值没有意义（没有子项可命中），等价于 <see cref="None"/>。</para>
    /// </summary>
    Children = 1,

    /// <summary>子控件与自身都可被命中（叶子控件的默认值）。</summary>
    All = 2,
}
