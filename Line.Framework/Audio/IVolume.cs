using Line.Framework.Types;

namespace Line.Framework.Audio;

/// <summary>音量（线性增益，0..1）。只读视角。</summary>
public interface IVolume
{
    /// <summary>
    /// 音量（0 = 静音，1 = 原始）。用 <see cref="DynamicValue{T}"/>：既可以是固定值
    /// （<c>Volume = 1.0d;</c>），也可以绑定动态值 / lambda（<c>Volume = () => ...;</c>）；
    /// 数值读取走 <c>Volume.Value</c>。
    /// </summary>
    DynamicValue<double> Volume { get; }
}

/// <summary>
/// 可变音量：属性可整体替换（固定值、另一个 <see cref="DynamicValue{T}"/> 或 lambda 均可），
/// 例如 <c>node.Volume = 1.0d;</c> 或 <c>node.Volume.SetValue(0.5d);</c>。
/// <para>音量在 0..1 之间；越界/NaN 在读取时钳位。</para>
/// </summary>
public interface IVariableVolume : IVolume
{
    /// <summary>音量（0 = 静音，1 = 原始）。</summary>
    new DynamicValue<double> Volume { get; set; }
}
