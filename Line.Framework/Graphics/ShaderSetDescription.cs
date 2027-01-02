using TedToolkit.Annotations.Const;

namespace Line.Framework.Graphics;

/// <summary>
/// 着色器集合 + 顶点输入布局，构成管线的可编程部分。
/// <para>
/// <see cref="Shaders"/> 里的顺序不重要（后端按 <see cref="IShader.Stage"/> 归位），
/// 但必须同时包含顶点与片元两个阶段，否则管线创建会失败。
/// </para>
/// </summary>
public struct ShaderSetDescription : IEquatable<ShaderSetDescription>
{
    /// <summary>
    /// 顶点缓冲布局，下标即 <see cref="ICommandList.SetVertexBuffer"/> 的槽位。
    /// 不使用顶点缓冲时传空数组而不是 null。
    /// </summary>
    public VertexLayoutDescription[] VertexLayouts { get; set; }

    /// <summary>着色器阶段对象，必须同时包含顶点与片元。</summary>
    public IShader[] Shaders { get; set; }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="Shaders"/> 按<b>引用</b>比较：着色器对象是已编译的 GPU 资源，
    /// “内容相同”没有意义，“是不是同一个”才有。
    /// <para>
    /// <see cref="VertexLayouts"/> 的<b>顺序有意义</b>（下标即槽位），顺序比较。
    /// </para>
    /// </remarks>
    [Const]
    public readonly bool Equals(ShaderSetDescription other) =>
        GraphicsEquality.ArraysEqual(other.VertexLayouts, VertexLayouts)
        && GraphicsEquality.ArraysEqual(other.Shaders, Shaders);

    /// <inheritdoc/>
    [Const]
    public readonly override bool Equals(object obj) =>
        obj is ShaderSetDescription other && Equals(other);

    /// <inheritdoc/>
    public readonly override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GraphicsEquality.ArrayHash(VertexLayouts));
        hash.Add(GraphicsEquality.ArrayHash(Shaders));
        return hash.ToHashCode();
    }

    public static bool operator ==(ShaderSetDescription a, ShaderSetDescription b) => a.Equals(b);

    public static bool operator !=(ShaderSetDescription a, ShaderSetDescription b) => !a.Equals(b);
}
