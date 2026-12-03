namespace Line.Framework.Graphics
{
    /// <summary>
    /// 模板测试的单个面（正面或背面）的行为。
    /// <para>
    /// 模板测试有三条分支，各自指定一个改写操作：
    /// 模板测试失败 / 模板通过但深度失败 / 全部通过。
    /// </para>
    /// </summary>
    public struct StencilBehaviorDescription : IEquatable<StencilBehaviorDescription>
    {
        /// <summary>模板测试失败时对模板值的操作。</summary>
        public StencilOperation Fail { get; set; }

        /// <summary>模板测试与深度测试都通过时的操作。</summary>
        public StencilOperation Pass { get; set; }

        /// <summary>模板测试通过但深度测试失败时的操作。</summary>
        public StencilOperation DepthFail { get; set; }

        /// <summary>模板比较方式。</summary>
        public CompareFunction Comparison { get; set; }

        public readonly bool Equals(StencilBehaviorDescription other)
        {
            return other.Fail == Fail
                && other.Pass == Pass
                && other.DepthFail == DepthFail
                && other.Comparison == Comparison;
        }

        /// <inheritdoc/>
        public readonly override bool Equals(object obj) =>
            obj is StencilBehaviorDescription other && Equals(other);

        /// <inheritdoc/>
        public readonly override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Fail);
            hash.Add(Pass);
            hash.Add(DepthFail);
            hash.Add(Comparison);
            return hash.ToHashCode();
        }

        public static bool operator ==(StencilBehaviorDescription a, StencilBehaviorDescription b) =>
            a.Equals(b);

        public static bool operator !=(StencilBehaviorDescription a, StencilBehaviorDescription b) =>
            !a.Equals(b);
    }
}
