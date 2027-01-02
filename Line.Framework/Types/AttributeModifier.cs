using TedToolkit.Annotations.Const;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Types;

/// <summary>
/// 修饰方式。
/// </summary>
public enum AttributeModifierKind
{
    /// <summary>加法：<c>value += v</c>。</summary>
    Add = 0,

    /// <summary>乘法：<c>value *= v</c>，作用于此刻的整个累计结果。</summary>
    Mul = 1,

    /// <summary>
    /// 重置：<c>value = v</c>，丢弃此前全部累计结果。
    /// <para>
    /// 语义是「从这里重新开始算」，不是「覆盖掉所有其它修饰」——
    /// 排在它之后的 Add / Mul 仍然照常作用在它给定的值上。
    /// 这是本类型与「优先级最高的修饰胜出」那种模型的关键区别。
    /// </para>
    /// </summary>
    Reset = 2,
}

/// <summary>
/// 单条修饰。
/// <para>
/// <b>Order 是唯一的排序依据</b>，由 ID 前缀解析而来（<c>"2.5xxx"</c> → 2.5）。
/// 数值小者先执行，所以 1 是主要层级、数字越大越次要。
/// </para>
/// <para>
/// <b>零值安全</b>：<c>default(AttributeModifier)</c> 是 <see cref="AttributeModifierKind.Add"/> + 0，
/// 即「什么也不改」，可以安全地当作「没有这条修饰」。
/// </para>
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public readonly struct AttributeModifier
{
    public AttributeModifierKind Kind { get; }

    /// <summary>
    /// 修饰值。<see cref="AttributeModifierKind.Mul"/> 下是**倍率**（2 表示翻倍，1 表示不变），
    /// 直接乘在此刻的整个累计结果上。其余两种是原样的数值。
    /// </summary>
    public double Value { get; }

    /// <summary>排序键（升序执行）。</summary>
    public double Order { get; }

    /// <summary>
    /// 完整 ID，同时用作字典键 —— 同一个 ID 再次设置是**替换**而不是追加。
    /// </summary>
    public string Id { get; }

    public AttributeModifier(
        string id,
        AttributeModifierKind kind,
        double value,
        double order
    )
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Kind = kind;

        // 不允许用 NaN/Inf 表达「不生效」：它们会在乘法链里毒化整条结果。
        // 真要「不生效」请 RemoveID，或者给 Add 0。
        if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    Boxer.Box(value),
                    "Modifier value must be finite."
                );

        Value = value;
        Order = order;
    }

    public override string ToString() => $"{Id}:{Kind}({Value:0.######})@{Order:0.###}";
}

/// <summary>
/// 带修饰符集合的数值属性。
/// <para>
/// 求值顺序：<b>按 <see cref="AttributeModifier.Order"/> 升序</b>逐条累加。
/// 排序使用 LINQ <c>OrderBy</c>（**稳定排序**），因此 Order 相同的两条修饰
/// 保持加入顺序 —— 这样才能做到「同一组修饰重复合并，结果逐位相同」。
/// 换用 <c>List.Sort</c>（不稳定）会破坏这条性质。
/// </para>
/// <para>
/// <b>内部一律 double 累加</b>，取整只发生在 <see cref="IntValue"/> 这个输出投影上。
/// 中间过程取整会让 <c>0.5 + 0.5</c> 每步 floor 成 0 而不是 1。
/// </para>
/// <para>
/// <b>线程安全</b>：读写由一把私有锁保护。
/// </para>
/// </summary>
public sealed class NumericAttribute
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, AttributeModifier> modifiers = new(StringComparer.Ordinal);

    /// <summary>缓存了排序结果的视图。集合变动时置 dirty 后重建。</summary>
    private AttributeModifier[] sorted = [];

    private double cached;
    private bool dirty = true;
    private double baseValue;

    public NumericAttribute(double baseValue = 0)
    {
        this.baseValue = baseValue;
    }

    /// <summary>未修饰的基准值。</summary>
    public double BaseValue
    {
        get
        {
            lock (_lock)
                return baseValue;
        }
        set
        {
            lock (_lock)
            {
                if (baseValue.Equals(value))
                    return;

                baseValue = value;
                dirty = true;
            }
        }
    }

    /// <summary>当前修饰条数。</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return modifiers.Count;
        }
    }

    /// <summary>修饰后的最终值（惰性重算）。</summary>
    public double Value
    {
        get
        {
            lock (_lock)
            {
                if (!dirty)
                    return cached;

                cached = Evaluate();
                dirty = false;
                return cached;
            }
        }
    }

    /// <summary>
    /// 取整投影：<see cref="Math.Floor"/>（向负无穷），不是 <c>(int)</c> 的向零截断 ——
    /// 偏移类属性可能为负，两种取整在负数上差一。
    /// </summary>
    public int IntValue => (int)Math.Floor(Value);

    /// <summary>
    /// 设置（或替换）某个 ID 的修饰。同 ID 重复设置是替换，不是追加。
    /// </summary>
    /// <param name="id">形如 <c>1.xxx</c>；前缀决定排序层级，无法解析时排到最末。</param>
    public void SetID(string id, AttributeModifierKind kind, double value)
    {
        if (string.IsNullOrEmpty(id))
            throw new ArgumentNullException(nameof(id));

        double order = ParseOrder(id);
        lock (_lock)
        {
            modifiers[id] = new AttributeModifier(id, kind, value, order);
            dirty = true;
        }
    }

    /// <summary>移除某个 ID；不存在时返回 false。</summary>
    public bool RemoveID(string id)
    {
        if (id == null)
            return false;
        lock (_lock)
        {
            if (!modifiers.Remove(id))
                return false;

            dirty = true;
            return true;
        }
    }

    /// <summary>清空全部修饰。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (modifiers.Count == 0)
                return;

            modifiers.Clear();
            dirty = true;
        }
    }

    /// <summary>手动让缓存失效（例如外部持有并在别处改了值）。</summary>
    public void Invalidate()
    {
        lock (_lock)
            dirty = true;
    }

    /// <summary>
    /// 解析 ID 的排序键：点号之前的部分按 double 解析。
    /// <para>
    /// <b>任何可解析的数值都合法</b>：<c>0.xxx</c>、<c>7.xxx</c>、<c>10.xxx</c>、<c>-1.xxx</c>
    /// 都按数值落位，不再有「必须单字符」的定宽约束（那是字符串 ordinal 排序时代的产物）。
    /// </para>
    /// <para>
    /// 无法解析（含 <c>N.xxx</c>、没有点号、前缀为空）时返回
    /// <see cref="double.MaxValue"/>，即排到最末 —— 与「N 表示最次层级」一致，
    /// 且不抛异常（解析层不做 fail-fast）。
    /// </para>
    /// </summary>
    public static double ParseOrder(string id)
    {
        if (string.IsNullOrEmpty(id))
            return double.MaxValue;

        int dot = id.IndexOf('.');
        if (dot <= 0)
            return double.MaxValue;

        if (
            double.TryParse(
                id.AsSpan(0, dot),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double order
            )
            && !double.IsNaN(order)
            && !double.IsInfinity(order)
        )
            return order;

        return double.MaxValue;
    }

    private double Evaluate()
    {
        // 只有集合变动时才重排；求值本身是纯累加。
        if (sorted.Length != modifiers.Count)
            sorted = new AttributeModifier[modifiers.Count];

        if (modifiers.Count == 0)
            return BaseValue;

        int i = 0;
        foreach (var m in modifiers.Values)
            sorted[i++] = m;

        // OrderBy 是稳定排序：Order 相同的两条保持加入顺序，结果可复现。
        // 换成 Array.Sort 会因为不稳定而在同序项上产生不确定结果。
        var ordered = sorted.OrderBy(static m => m.Order);

        double v = BaseValue;
        foreach (var m in ordered)
        {
            v = m.Kind switch
            {
                AttributeModifierKind.Add => v + m.Value,
                AttributeModifierKind.Mul => v * m.Value,
                AttributeModifierKind.Reset => m.Value,
                _ => v,
            };

            // 每一步都钳制：乘法链极易在中间就冲到 Inf，
            // 一旦放它流进判定窗口，表现为「所有音符都 miss」，极难回溯。
            v = Clamp(v, m.Id);
        }

        return v;
    }

    private static double Clamp(double v, string id)
    {
        if (double.IsNaN(v))
        {
            Log.Warning($"[AttributeModifier] {id} produced NaN; treated as 0.");
            return 0;
        }

        if (double.IsPositiveInfinity(v))
        {
            Log.Warning($"[AttributeModifier] {id} overflowed to +Inf; clamped to double.MaxValue.");
            return double.MaxValue;
        }

        if (double.IsNegativeInfinity(v))
        {
            Log.Warning($"[AttributeModifier] {id} overflowed to -Inf; clamped to double.MinValue.");
            return double.MinValue;
        }

        return v;
    }

    public override string ToString()
    {
        lock (_lock)
        {
            double v = dirty ? (cached = Evaluate()) : cached;
            if (dirty)
                dirty = false;
            return $"{v:0.######} (base {baseValue:0.######}, {modifiers.Count} mods)";
        }
    }
}
