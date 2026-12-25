namespace Line.Framework.UI;

/// <summary>
/// 容器的上下文：挂在 <see cref="UIContainer"/> 上的「按类型取放的对象表」。
/// <para>
/// 类似 <c>Application</c> 的模块表（<c>TryGetModule&lt;T&gt;</c>），但作用域是
/// <b>以容器为根的子树</b>：<see cref="Set{T}"/> 的值在本容器与其所有后代里可见，
/// 查找不到时沿 <see cref="UIContainer.ParentContainer"/> 往上问，直到根容器。
/// </para>
/// <para>
/// <b>调用以方法为单位</b>：<see cref="Get{T}"/> / <see cref="TryGet{T}"/> /
/// <see cref="Set{T}"/> / <see cref="Remove{T}"/>，类型本身就是键（不建字符串键）。
/// </para>
/// <para>
/// <b>只读查找、就地覆盖</b>：<see cref="Set{T}"/> 只写本容器自己的表；
/// <see cref="Remove{T}"/> 也只删本容器自己设的那一项，不会动到父容器的值。
/// 因此子容器可以覆盖一个类型，再 <see cref="Remove{T}"/> 掉就回到了「继承」父容器的值。
/// </para>
/// <para>
/// <b>线程</b>：不做加锁。与 UI 树一样属于 UI 线程（渲染线程 / 输入线程）的数据，
/// 跨线程设置请用宿主线程切换手段。
/// </para>
/// </summary>
public sealed class UIContext
{
    private readonly Dictionary<Type, object> values = new();

    /// <summary>本上下文所属的容器（查找的起点）。</summary>
    public UIContainer Owner { get; }

    internal UIContext(UIContainer owner)
    {
        Owner = owner;
    }

    /// <summary>
    /// 取一个上下文值：本容器没有就沿父容器链往上找，直到根容器。
    /// </summary>
    /// <exception cref="InvalidOperationException">整条链上都没设过 <typeparamref name="T"/>。</exception>
    public T Get<T>()
    {
        if (TryGet<T>(out var value))
            return value;

        throw new InvalidOperationException(
            $"UIContext: no value for {typeof(T).Name} found on '{Owner.Name ?? "(container)"}' "
                + "or any ancestor container."
        );
    }

    /// <summary>
    /// 尝试取一个上下文值：本容器没有就沿父容器链往上找，直到根容器。
    /// </summary>
    /// <returns>是否找到（找到时 <paramref name="value"/> 非默认）。</returns>
    public bool TryGet<T>(out T value)
    {
        var key = typeof(T);

        for (var c = Owner; c != null; c = c.ParentContainer)
        {
            if (c.Context.values.TryGetValue(key, out var found))
            {
                value = (T)found;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// 在本容器的上下文里设置一个值（覆盖同类型的旧值）。
    /// <para>只写本容器，不影响父容器；后代查找时优先命中这里。</para>
    /// </summary>
    public void Set<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        values[typeof(T)] = value;
    }

    /// <summary>
    /// 移除本容器上下文里设过的 <typeparamref name="T"/>。
    /// <para>只删本容器自己的那项，不动父容器；之后查找会继续往上问。</para>
    /// </summary>
    /// <returns>本容器上是否确实删掉了一项。</returns>
    public bool Remove<T>()
    {
        return values.Remove(typeof(T));
    }
}
