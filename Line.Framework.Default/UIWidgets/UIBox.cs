using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 纯色（可选贴图）矩形。
/// <para>
/// 新体系里所有控件都是“局部空间 + 尺寸入参”，所以这里不再需要
/// <c>GetSizeOnScreen()</c> —— 尺寸由父容器通过 view 传进来。
/// </para>
/// <para>
/// ⚠️ 覆写基类的 <c>protected internal</c> 成员时只能写 <c>protected</c>：
/// 这是在另一个程序集里，<c>internal</c> 那一半不可见（CS0507）。
/// 框架侧在 Line.Framework 内部仍能以 <c>protected internal</c> 的身份调用。
/// </para>
/// </summary>
public class UIBox : UIWidget
{
    private RgbaFloat _color = new(0f, 0f, 0f, 1f);

    /// <summary>填充色。改动会让内容缓存失效。</summary>
    public RgbaFloat color
    {
        get => _color;
        set
        {
            if (_color.R == value.R && _color.G == value.G && _color.B == value.B && _color.A == value.A)
                return;

            _color = value;
            InvalidateContent();
        }
    }

    private IResourceSet _texture;

    /// <summary>
    /// 可选纹理；为 <c>null</c> 时用渲染器的白纹理（纯色）。
    /// <para>
    /// 资源集是在 <see cref="BuildContent"/> 里烘进顶点缓存的，换纹理必须
    /// 让缓存失效 —— 否则画面会一直用旧纹理，直到别的原因触发重建。
    /// </para>
    /// </summary>
    public IResourceSet Texture
    {
        get => _texture;
        set
        {
            if (ReferenceEquals(_texture, value))
                return;

            _texture = value;
            InvalidateContent();
        }
    }

    /// <inheritdoc/>
    /// <remarks>矩形是按尺寸现画的，放大时重画就是矢量效果，不会糊。</remarks>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        // size 有 0 分量时 writer 自己会跳过，这里不必再判断。
        writer.Quad(Vector2.Zero, size, _color, Texture);
    }
}
