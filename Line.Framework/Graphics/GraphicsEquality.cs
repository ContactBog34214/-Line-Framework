using System.Collections.Generic;
using TedToolkit.Annotations.Const;

namespace Line.Framework.Graphics;

/// <summary>
/// <c>Description</c> / <c>CreateInfo</c> 系列结构体的相等比较辅助。
/// <para>
/// 这些结构体普遍含有数组与接口引用，逐字段手写比较时最容易出两类错：
/// ① 漏掉某个字段（比较永远返回 true，缓存/去重就会误命中）；
/// ② 对 null 数组直接取 <c>Length</c>（NRE）。
/// 这里把这两种情况收在一处。
/// </para>
/// </summary>
internal static class GraphicsEquality
{
    /// <summary>
    /// 逐元素比较两个数组。
    /// <para>
    /// 用 <see cref="EqualityComparer{T}.Default"/> 而不是 <c>T : IEquatable&lt;T&gt;</c> 约束：
    /// 这样<b>元素是接口或类引用时自动退化为引用比较</b>
    /// （<c>IShader</c> / <c>ITexture</c> / <c>IResourceLayout</c> 这类 GPU 对象
    /// 本来就应该按“是不是同一个对象”来比），
    /// 元素是值类型时又走它们各自的 <c>Equals</c>。一套逻辑覆盖两种语义。
    /// </para>
    /// <para>同引用或同为 <c>null</c> 时视为相等。</para>
    /// </summary>
    public static bool ArraysEqual<T>([Const(ConstDepth.DEPTH1_OR_GREATER)] T[] a, [Const(ConstDepth.DEPTH1_OR_GREATER)] T[] b)
    {
        if (ReferenceEquals(a, b))
            return true;

        if (a is null || b is null)
            return false;

        if (a.Length != b.Length)
            return false;

        var cmp = EqualityComparer<T>.Default;
        for (int i = 0; i < a.Length; i++)
            if (!cmp.Equals(a[i], b[i]))
                return false;

        return true;
    }

    /// <summary>
    /// 数组的哈希值。
    /// <para>
    /// <b>必须与 <see cref="ArraysEqual{T}"/> 保持一致</b>：
    /// 两者语义不一致（例如 Equals 逐元素、GetHashCode 只看长度）
    /// 会让 <c>Dictionary</c> / <c>HashSet</c> 出现“找到了但比较不相等”的诡异行为。
    /// </para>
    /// </summary>
    public static int ArrayHash<T>([Const(ConstDepth.DEPTH1_OR_GREATER)] T[] values)
    {
        if (values is null)
            return 0;

        var cmp = EqualityComparer<T>.Default;
        var hash = new HashCode();
        hash.Add(values.Length);

        foreach (var v in values)
            hash.Add(v is null ? 0 : cmp.GetHashCode(v));

        return hash.ToHashCode();
    }

    /// <summary>可空结构体的相等比较（<c>a</c> 与 <c>b</c> 都为 null 时相等）。</summary>
    public static bool NullableEquals<T>(T? a, T? b)
        where T : struct, IEquatable<T> =>
        a.HasValue == b.HasValue && (!a.HasValue || a.Value.Equals(b.Value));

    /// <summary>可空结构体的哈希值。</summary>
    public static int NullableHash<T>(T? value)
        where T : struct, IEquatable<T> => value?.GetHashCode() ?? 0;

    /// <summary>两个引用是否指向同一对象（含同为 null）。</summary>
    public static bool RefEquals<T>(T a, T b)
        where T : class => ReferenceEquals(a, b);

    /// <summary>引用的哈希值（null 记 0）。</summary>
    public static int RefHash<T>(T value)
        where T : class => value?.GetHashCode() ?? 0;
}
