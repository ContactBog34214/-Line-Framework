namespace Line.Framework.Types;

/// <summary>
/// 动态值（线程安全）。
/// <para>
/// 状态由一把私有锁保护；<see cref="OnChange"/> 回调在释放锁之后调用，
/// 因此回调里可以安全地再访问本对象或其它框架对象，不会引入跨对象锁顺序死锁。
/// </para>
/// </summary>
/// <typeparam name="T"></typeparam>
public class DynamicValue<T>
{
    private readonly Lock _lock = new();
    private Func<T> fc = () => default;
    private Action<T> onChange;

    public T Value
    {
        get
        {
            bool lambda;
            Func<T> reader;
            T stored;
            lock (_lock)
            {
                lambda = usingLambda;
                reader = fc;
                stored = val;
            }

            return lambda ? (reader != null ? reader() : default) : stored;
        }
    }

    private T val = default;
    private bool usingLambda = false;

    /// <summary>
    /// 当前是否是<b>动态（lambda）</b>形式：读一次就会重新求值。
    /// <para>给「同一个 DynamicValue 既可能是个标量、也可能是绑到别处的时钟」这类场景用
    /// （例如 <c>IVideo.Position</c>：标量 = 定位到该时间，lambda = 跟随外部时钟）。</para>
    /// </summary>
    public bool IsDynamic
    {
        get
        {
            lock (_lock)
                return usingLambda;
        }
    }

    public DynamicValue(T value, bool readOnly = false)
    {
        SetValue(value);
        ReadOnly = readOnly;
    }

    public DynamicValue(T value, Action<T> WhenUpdate, bool readOnly = false)
    {
        SetValue(value);
        ReadOnly = readOnly;
        OnChange += WhenUpdate;
    }

    public DynamicValue(Func<T> lambda, bool readOnly = false)
    {
        SetValueAsLambda(lambda);
        ReadOnly = readOnly;
    }

    public DynamicValue(Func<T> lambda, Action<T> WhenUpdate, bool readOnly = false)
    {
        SetValueAsLambda(lambda);
        ReadOnly = readOnly;
        OnChange += WhenUpdate;
    }

    public DynamicValue(bool readOnly = false)
    {
        SetValue(default);
        ReadOnly = readOnly;
    }

    public DynamicValue(Action<T> WhenUpdate, bool readOnly = false)
    {
        SetValue(default);
        ReadOnly = readOnly;
        OnChange += WhenUpdate;
    }

    /// <summary>
    /// 设置动态值
    /// </summary>
    /// <param name="值"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public void SetValue(T value)
    {
        Action<T> handler;
        lock (_lock)
        {
            if (ReadOnly)
                throw new InvalidOperationException("This DynamicValue is read-only");
            val = value;
            usingLambda = false;
            handler = onChange;
        }

        handler?.Invoke(value);
    }

    /// <summary>
    /// 设置动态值为Lambda表达式
    /// </summary>
    /// <param name="Lambda表达式"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public void SetValueAsLambda(Func<T> Lambda)
    {
        Action<T> handler;
        T current;
        lock (_lock)
        {
            if (ReadOnly)
                throw new InvalidOperationException("This DynamicValue is read-only");
            usingLambda = true;
            fc = Lambda ?? default;
            // 求值放到锁外，避免用户 lambda 在持有内部锁时回调框架。
            handler = onChange;
            current = val;
        }

        // 求值可能执行用户代码：放到锁外；没有订阅者时不求值。
        if (handler != null)
        {
            current = Lambda == null ? default : Lambda();
            handler.Invoke(current);
        }
    }

    /// <summary>
    /// 克隆动态值
    /// </summary>
    /// <returns>克隆后的动态值</returns>
    public DynamicValue<T> Clone()
    {
        bool readOnly = ReadOnly;
        return Clone(readOnly);
    }

    /// <summary>
    /// 克隆动态值
    /// </summary>
    /// <param name="只读"></param>
    /// <returns>克隆后的动态值</returns>
    public DynamicValue<T> Clone(bool readOnly)
    {
        bool lambda;
        Func<T> reader;
        T stored;
        lock (_lock)
        {
            lambda = usingLambda;
            reader = fc;
            stored = val;
        }

        // 构造/求值可能在 lambda 里读取其它 DynamicValue：必须放到源锁外。
        return lambda ? new(reader, readOnly) : new(stored, readOnly);
    }

    /// <summary>
    /// 启用只读
    /// </summary>
    public bool ReadOnly { get; init; } = false;

    public static implicit operator T(DynamicValue<T> link) => link.Value;

    public static implicit operator DynamicValue<T>(T value) => new DynamicValue<T>(value);

    public static implicit operator DynamicValue<T>(Func<T> lambda) => new DynamicValue<T>(lambda);

    public event Action<T> OnChange
    {
        add
        {
            lock (_lock)
                onChange += value;
        }
        remove
        {
            lock (_lock)
                onChange -= value;
        }
    }
}
