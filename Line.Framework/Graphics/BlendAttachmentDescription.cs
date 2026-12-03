namespace Line.Framework.Graphics
{
    /// <summary>
    /// 单个颜色附件的混合设置。
    /// <para>
    /// 颜色与 alpha 两条通道分别有各自的因子与运算，因此可以做出
    /// 「RGB 相加、alpha 覆盖」这类组合。UI 渲染通常用 <see cref="AlphaBlend"/>。
    /// </para>
    /// </summary>
    public struct BlendAttachmentDescription : IEquatable<BlendAttachmentDescription>
    {
        /// <summary>是否启用混合；false 时颜色直接覆盖目标。</summary>
        public bool BlendEnabled { get; set; }

        /// <summary>源颜色的混合因子。</summary>
        public BlendFactor SourceColorFactor { get; set; }

        /// <summary>目标颜色的混合因子。</summary>
        public BlendFactor DestinationColorFactor { get; set; }

        /// <summary>
        /// 颜色写入掩码；null 表示由后端取默认值（全部通道）。
        /// </summary>
        public ColorWriteMask? ColorWriteMask { get; set; }

        /// <summary>源 alpha 的混合因子。</summary>
        public BlendFactor SourceAlphaFactor { get; set; }

        /// <summary>目标 alpha 的混合因子。</summary>
        public BlendFactor DestinationAlphaFactor { get; set; }

        /// <summary>颜色通道的混合运算。</summary>
        public BlendOperation ColorFunction { get; set; }

        /// <summary>alpha 通道的混合运算。</summary>
        public BlendOperation AlphaFunction { get; set; }

        /// <summary>不透明覆盖：源 ×1 + 目标 ×0，即直接盖住目标。</summary>
        public static readonly BlendAttachmentDescription OverrideBlend = new()
        {
            BlendEnabled = true,
            SourceColorFactor = BlendFactor.One,
            DestinationColorFactor = BlendFactor.Zero,
            ColorFunction = BlendOperation.Add,
            SourceAlphaFactor = BlendFactor.One,
            DestinationAlphaFactor = BlendFactor.Zero,
            AlphaFunction = BlendOperation.Add,
        };

        /// <summary>
        /// 标准 alpha 混合：源 × 源 alpha + 目标 ×(1 − 源 alpha)。
        /// 本框架 UI 渲染使用的就是这一种。
        /// </summary>
        public static readonly BlendAttachmentDescription AlphaBlend = new()
        {
            BlendEnabled = true,
            SourceColorFactor = BlendFactor.SourceAlpha,
            DestinationColorFactor = BlendFactor.InverseSourceAlpha,
            ColorFunction = BlendOperation.Add,
            SourceAlphaFactor = BlendFactor.SourceAlpha,
            DestinationAlphaFactor = BlendFactor.InverseSourceAlpha,
            AlphaFunction = BlendOperation.Add,
        };

        /// <summary>相加混合：源 × 源 alpha + 目标 ×1，用于发光 / 光晕等叠加效果。</summary>
        public static readonly BlendAttachmentDescription AdditiveBlend = new()
        {
            BlendEnabled = true,
            SourceColorFactor = BlendFactor.SourceAlpha,
            DestinationColorFactor = BlendFactor.One,
            ColorFunction = BlendOperation.Add,
            SourceAlphaFactor = BlendFactor.SourceAlpha,
            DestinationAlphaFactor = BlendFactor.One,
            AlphaFunction = BlendOperation.Add,
        };

        /// <summary>关闭混合（源直接覆盖，alpha 通道也直接写入）。</summary>
        public static readonly BlendAttachmentDescription Disabled = new()
        {
            BlendEnabled = false,
            SourceColorFactor = BlendFactor.One,
            DestinationColorFactor = BlendFactor.Zero,
            ColorFunction = BlendOperation.Add,
            SourceAlphaFactor = BlendFactor.One,
            DestinationAlphaFactor = BlendFactor.Zero,
            AlphaFunction = BlendOperation.Add,
        };

        /// <inheritdoc/>
        /// <remarks>
        /// <b>六个因子与两个运算必须全部参与比较</b>。原先这里漏掉了
        /// <see cref="SourceColorFactor"/> 与 <see cref="SourceAlphaFactor"/> ——
        /// 两份只有源因子不同的混合设置会被判成相等，去重 / 缓存就会复用错管线，
        /// 表现为「某个图层的混合方式不对」，且完全查不到原因。
        /// </remarks>
        public readonly bool Equals(BlendAttachmentDescription other)
        {
            return other.AlphaFunction == AlphaFunction
                && other.BlendEnabled == BlendEnabled
                && other.ColorFunction == ColorFunction
                && other.ColorWriteMask == ColorWriteMask
                && other.DestinationAlphaFactor == DestinationAlphaFactor
                && other.DestinationColorFactor == DestinationColorFactor
                && other.SourceAlphaFactor == SourceAlphaFactor
                && other.SourceColorFactor == SourceColorFactor;
        }

        /// <inheritdoc/>
        public readonly override bool Equals(object obj) =>
            obj is BlendAttachmentDescription other && Equals(other);

        /// <inheritdoc/>
        public readonly override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(AlphaFunction);
            hash.Add(BlendEnabled);
            hash.Add(ColorFunction);
            hash.Add(ColorWriteMask);
            hash.Add(DestinationAlphaFactor);
            hash.Add(DestinationColorFactor);
            hash.Add(SourceAlphaFactor);
            hash.Add(SourceColorFactor);
            return hash.ToHashCode();
        }

        public static bool operator ==(BlendAttachmentDescription a, BlendAttachmentDescription b) =>
            a.Equals(b);

        public static bool operator !=(BlendAttachmentDescription a, BlendAttachmentDescription b) =>
            !a.Equals(b);
    }
}
