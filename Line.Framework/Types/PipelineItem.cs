namespace Line.Framework.Types;

/// <summary>
/// <see cref="IPipelineItem{T}"/> 的便利基类：把 <see cref="OnUpdate"/> 的触发
/// 收进一个受保护的 <see cref="NotifyUpdated"/>，并让 <see cref="Priority"/> 的
/// setter 自动触发一次。
/// <para>
/// 派生类在改动了会影响布局结果的字段后，必须调一次 <see cref="NotifyUpdated"/>。
/// 忘记调的代价不是报错，而是“改了参数画面不变” —— 因此推荐把可变参数都写成
/// <c>{ get =&gt; _x; set { _x = value; NotifyUpdated(); } }</c> 的形式，
/// 让触发点跟着赋值走，而不是靠调用方记得。
/// </para>
/// </summary>
/// <typeparam name="T">上下文类型（引用类型）</typeparam>
public abstract class PipelineItem<T> : IPipelineItem<T>
{
    private int _priority;

    /// <inheritdoc/>
    /// <remarks>
    /// 值未变化时不触发更新：容器经常在布局过程中回写同一个优先级，
    /// 无差别触发会让“管线变更”这个脏标记永远为真，布局每帧重跑。
    /// </remarks>
    public virtual int Priority
    {
        get => _priority;
        set
        {
            if (_priority == value)
                return;
            _priority = value;
            NotifyUpdated();
        }
    }

    /// <inheritdoc/>
    public event Action<IPipelineItem<T>> OnUpdate;

    /// <inheritdoc/>
    public abstract bool Do(T ctx);

    /// <summary>
    /// 通知管线本环节发生了变化（同时会上抛给订阅了管线 <c>OnUpdate</c> 的容器）。
    /// </summary>
    protected void NotifyUpdated() => OnUpdate?.Invoke(this);
}
