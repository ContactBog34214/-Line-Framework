using Line.Framework.Types;
using TedToolkit.Annotations.Const;

namespace Line.Framework.Graphics;

/// <summary>
/// 整条管线的混合状态：每个颜色附件一份设置。
/// <para>
/// 抽象层目前只渲染到单个颜色目标，因此用 <see cref="SingleAlphaBlend"/> 这类
/// 单元素预置即可。若 <see cref="AttachmentStates"/> 的元素数少于附件数，
/// 后端会用第一项兜底。
/// </para>
/// </summary>
public struct BlendStateDescription : IEquatable<BlendStateDescription>
{
    /// <summary>
    /// 混合常量，供 <see cref="BlendFactor.BlendConstant"/> /
    /// <see cref="BlendFactor.InverseBlendConstant"/> 使用。
    /// </summary>
    public RgbaFloat BlendFactor { get; set; }

    /// <summary>各颜色附件的混合设置，顺序与附件的 index 对应。</summary>
    public BlendAttachmentDescription[] AttachmentStates { get; set; }

    /// <summary>
    /// alpha-to-coverage：把片元 alpha 转成多重采样的覆盖率。
    /// 与 MSAA 配合才能生效，且 SDL3 后端暂未暴露该开关。
    /// </summary>
    public bool AlphaToCoverageEnabled { get; set; }

    /// <summary>单附件：不透明覆盖。</summary>
    public static readonly BlendStateDescription SingleOverrideBlend = new()
    {
        AttachmentStates = [BlendAttachmentDescription.OverrideBlend],
    };

    /// <summary>单附件：标准 alpha 混合（UI 渲染默认）。</summary>
    public static readonly BlendStateDescription SingleAlphaBlend = new()
    {
        AttachmentStates = [BlendAttachmentDescription.AlphaBlend],
    };

    /// <summary>单附件：相加混合。</summary>
    public static readonly BlendStateDescription SingleAdditiveBlend = new()
    {
        AttachmentStates = [BlendAttachmentDescription.AdditiveBlend],
    };

    /// <summary>单附件：关闭混合。</summary>
    public static readonly BlendStateDescription SingleDisabled = new()
    {
        AttachmentStates = [BlendAttachmentDescription.Disabled],
    };

    /// <inheritdoc/>
    /// <remarks>
    /// 用 <see cref="GraphicsEquality.ArraysEqual{T}"/> 而不是直接取 <c>.Length</c>：
    /// <see cref="AttachmentStates"/> 允许为 null（表示“用后端默认”），
    /// 旧实现在这种情况下直接 NRE。
    /// </remarks>
    [Const]
    public readonly bool Equals(BlendStateDescription other)
    {
        return other.AlphaToCoverageEnabled == AlphaToCoverageEnabled
            && other.BlendFactor.R == BlendFactor.R
            && other.BlendFactor.G == BlendFactor.G
            && other.BlendFactor.B == BlendFactor.B
            && other.BlendFactor.A == BlendFactor.A
            && GraphicsEquality.ArraysEqual(other.AttachmentStates, AttachmentStates);
    }

    /// <inheritdoc/>
    [Const]
    public readonly override bool Equals(object obj) =>
        obj is BlendStateDescription other && Equals(other);

    /// <inheritdoc/>
    public readonly override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AlphaToCoverageEnabled);
        hash.Add(BlendFactor.R);
        hash.Add(BlendFactor.G);
        hash.Add(BlendFactor.B);
        hash.Add(BlendFactor.A);
        hash.Add(GraphicsEquality.ArrayHash(AttachmentStates));
        return hash.ToHashCode();
    }

    public static bool operator ==(BlendStateDescription a, BlendStateDescription b) => a.Equals(b);

    public static bool operator !=(BlendStateDescription a, BlendStateDescription b) => !a.Equals(b);
}
