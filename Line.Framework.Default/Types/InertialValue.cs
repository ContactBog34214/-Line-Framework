namespace Line.Framework.Default.Types;

/// <summary>
/// 带惯性（指数减速）的标量值。
/// <para>
/// <b>时间驱动</b>：每次读取 <see cref="Value"/> 时才按
/// <see cref="System.Diagnostics.Stopwatch"/> 的真实经过时间推进，
/// 不依赖调用频率。一帧读多次、或隔很久才读一次，结果都一致 ——
/// 使用固定步长积分的写法会在掉帧时明显变慢，这里不会。
/// </para>
/// <para>
/// <b>解析解而不是逐帧逼近</b>：速度按 <c>v(t) = v0·e^(-f·t)</c> 衰减，
/// 位移直接取积分 <c>v0·(1-e^(-f·t))/f</c>，因此任意调用间隔都精确。
/// </para>
/// <para>
/// <b>边界</b>：设置 <see cref="MinValue"/> / <see cref="MaxValue"/> 后，
/// 越界会被夹住，并把朝外的速度清零；反向速度不受影响。
/// </para>
/// <para>
/// 线程安全：读写都走同一把锁，可以从输入线程改速度、渲染线程读值。
/// </para>
/// </summary>
public sealed class InertialValue
{
    private readonly object gate = new();

    private double value;
    private double velocity;
    private double friction = 6.0;
    private double minimumVelocity = 2.0;
    private double minValue = double.NegativeInfinity;
    private double maxValue = double.PositiveInfinity;

    /// <summary>上一次推进时的秒数（Stopwatch 时间基准）。</summary>
    private double lastSeconds = Seconds();

    /// <summary>
    /// 当前值。<b>读取会先按经过时间推进</b>，所以任何时候拿到的都是最新值。
    /// <para>写入只改值，不动速度（需要停住请显式把 <see cref="Velocity"/> 设为 0）。</para>
    /// </summary>
    public double Value
    {
        get
        {
            lock (gate)
            {
                Advance(Seconds());
                return value;
            }
        }
        set
        {
            lock (gate)
            {
                Advance(Seconds());
                SetValueClamped(value);
            }
        }
    }

    /// <summary>
    /// 当前速度（单位/秒）。读取同样会先推进；写入会以当前时刻为新的积分起点，
    /// 因此“随时改速度”不会把之前的时间差补算进去。
    /// </summary>
    public double Velocity
    {
        get
        {
            lock (gate)
            {
                Advance(Seconds());
                return velocity;
            }
        }
        set
        {
            lock (gate)
            {
                Advance(Seconds());
                velocity = double.IsFinite(value) ? value : 0.0;
            }
        }
    }

    /// <summary>
    /// 减速系数（1/秒）：越大停得越快。0 表示不减速（匀速）。
    /// </summary>
    public double Friction
    {
        get
        {
            lock (gate)
                return friction;
        }
        set
        {
            lock (gate)
            {
                Advance(Seconds());
                friction = Math.Max(0.0, double.IsFinite(value) ? value : 0.0);
            }
        }
    }

    /// <summary>低于该速度直接归零，避免无限收敛的“尾巴”。单位：单位/秒。</summary>
    public double MinimumVelocity
    {
        get
        {
            lock (gate)
                return minimumVelocity;
        }
        set
        {
            lock (gate)
                minimumVelocity = Math.Max(0.0, double.IsFinite(value) ? value : 0.0);
        }
    }

    /// <summary>下界（默认 -∞）。</summary>
    public double MinValue
    {
        get
        {
            lock (gate)
                return minValue;
        }
        set
        {
            lock (gate)
            {
                Advance(Seconds());
                minValue = value;

                if (maxValue < minValue)
                    (minValue, maxValue) = (maxValue, minValue);

                SetValueClamped(this.value);
            }
        }
    }

    /// <summary>上界（默认 +∞）。</summary>
    public double MaxValue
    {
        get
        {
            lock (gate)
                return maxValue;
        }
        set
        {
            lock (gate)
            {
                Advance(Seconds());
                maxValue = value;

                if (maxValue < minValue)
                    (minValue, maxValue) = (maxValue, minValue);

                SetValueClamped(this.value);
            }
        }
    }

    /// <summary>当前是否仍在运动（读取会先推进）。</summary>
    public bool IsMoving
    {
        get
        {
            lock (gate)
            {
                Advance(Seconds());
                return Math.Abs(velocity) > minimumVelocity;
            }
        }
    }

    /// <summary>给速度叠加一个增量（例如滚轮刻度）。</summary>
    public void AddVelocity(double delta)
    {
        if (!double.IsFinite(delta) || delta == 0.0)
            return;

        lock (gate)
        {
            Advance(Seconds());
            velocity = double.IsFinite(velocity + delta) ? velocity + delta : 0.0;
        }
    }

    /// <summary>立即停止，不改变当前值。</summary>
    public void Stop()
    {
        lock (gate)
        {
            Advance(Seconds());
            velocity = 0.0;
        }
    }

    /// <summary>
    /// 按经过时间推进（调用方已持有锁）。
    /// </summary>
    private void Advance(double now)
    {
        double dt = now - lastSeconds;
        lastSeconds = now;

        if (dt <= 0.0 || velocity == 0.0)
            return;

        if (friction > 1e-6)
        {
            // v = v0·e^(-f t)，x = x0 + v0·(1 - e^(-f t)) / f
            double decay = Math.Exp(-friction * dt);
            value += velocity * (1.0 - decay) / friction;
            velocity *= decay;
        }
        else
        {
            value += velocity * dt;
        }

        SetValueClamped(value);

        if (Math.Abs(velocity) < minimumVelocity)
            velocity = 0.0;
    }

    /// <summary>钳位当前值；撞到边界时把朝外的速度清零（调用方已持有锁）。</summary>
    private void SetValueClamped(double candidate)
    {
        if (candidate < minValue)
        {
            value = minValue;
            if (velocity < 0.0)
                velocity = 0.0;
        }
        else if (candidate > maxValue)
        {
            value = maxValue;
            if (velocity > 0.0)
                velocity = 0.0;
        }
        else
        {
            value = candidate;
        }
    }

    private static double Seconds() =>
        System.Diagnostics.Stopwatch.GetTimestamp()
        / (double)System.Diagnostics.Stopwatch.Frequency;
}
