namespace Line.Framework.Audio;

/// <summary>音量（线性增益，0..1）。只读视角。</summary>
public interface IVolume
{
    /// <summary>音量（0 = 静音，1 = 原始）。</summary>
    double Volume { get; }
}

/// <summary>
/// 可变音量：属性直接读写，例如 <c>node.Volume = 1.0d;</c>。
/// <para>音量在 0..1 之间；越界/NaN 由实现钳位。</para>
/// </summary>
public interface IVariableVolume : IVolume
{
    /// <summary>音量（0 = 静音，1 = 原始）。</summary>
    new double Volume { get; set; }
}
