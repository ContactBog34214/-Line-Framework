using System.Numerics;
using Line.Framework.Types;

namespace Line.Framework.Graphics;

/// <summary>
/// 交给渲染器的顶点。
/// <para>
/// <b>它是纯数据的清单项</b>，不持有对象池、不做生命周期管理 ——
/// 合成阶段负责把透明度、剪切等全部烘焙进 <see cref="Color"/> 与几何，
/// 渲染器只做「像素坐标 → NDC」和「按资源集分批提交」两件事。
/// </para>
/// <para>
/// <b>坐标系</b>：<see cref="Position"/> 是屏幕像素坐标，<b>左上角为原点 (0,0)</b>，
/// 向右 X 增大、向下 Y 增大。渲染器负责换算到 NDC（Y 轴要翻转）。
/// </para>
/// <para>
/// <b>UV 是已归一化的原始 0..1 区间</b>，不含图集缩放 / 偏移 ——
/// 图集折算属于合成阶段的事，进到渲染器时已经是最终采样坐标。
/// </para>
/// <para>
/// <b>字段是可变的</b>：合成阶段会就地做位置变换
/// （<c>v.Position -= anchor * size</c> 之类），
/// 这是本类型故意不用 <c>readonly struct</c> 的原因。
/// </para>
/// <para>
/// ⚠️ <b>不能整体 memcpy 上 GPU</b>：<see cref="ResourceSet"/> 是托管引用，
/// 直接按字节上传会把指针写进显存。渲染器需要另建一个纯数值的 GPU 顶点结构
/// （Position / Color / UV 共 32 字节），把 <see cref="ResourceSet"/> 放在
/// 平行数组里用于分批。
/// </para>
/// </summary>
public struct Vertex
{
    /// <summary>位置（屏幕像素坐标，左上原点，Y 向下）。</summary>
    public Vector2 Position { get; set; }

    /// <summary>顶点色（已含合成阶段的透明度）。</summary>
    public RgbaFloat Color { get; set; }

    /// <summary>纹理坐标，已归一化到 0..1。</summary>
    public Vector2 UV { get; set; }

    /// <summary>
    /// 要绑定的资源集；<c>null</c> 时用渲染器的默认（白纹理）资源集，
    /// 也就是「无贴图、只上色」的纯色顶点。
    /// </summary>
    public IResourceSet ResourceSet { get; set; }

    public Vertex(Vector2 position, RgbaFloat color, Vector2 uv, IResourceSet resourceSet = null)
    {
        Position = position;
        Color = color;
        UV = uv;
        ResourceSet = resourceSet;
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"({Position.X:0.##},{Position.Y:0.##}) uv({UV.X:0.##},{UV.Y:0.##}) {Color}";
}
