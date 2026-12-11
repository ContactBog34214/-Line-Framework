namespace Line.Framework.UI.Text;

/// <summary>
/// 文本对齐方式。
/// <para>
/// 定义在 Core，供 <see cref="ITextLayout"/> 与任何后端共用；
/// <c>Line.Framework.Default</c> 里的旧 <c>Alignment</c> 保持原样以兼容外部代码，
/// 由 <c>UIText</c> 在边界处转换成这里的新枚举。
/// </para>
/// </summary>
public enum TextAlignment
{
    Left,
    Center,
    Right,
}
