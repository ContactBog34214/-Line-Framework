using Line.Framework.Graphics;

namespace Line.Framework.UI;

/// <summary>
/// 顶点写入器：<b>唯一允许的写入形状是三角形与四边形</b>。
/// <para>
/// 故意不提供 <c>AddVertex</c> / “追加任意集合” 这类入口。顶点数不是 3 的倍数时
/// 渲染器会把整批错位，而这类错误在运行时几乎无法回溯到来源控件
/// （旧 <c>UIDrawCollector.DrawVertex</c> 的 <c>% 3</c> 静默截断就是为此付出的代价）。
/// 把写入限定成形状确定的两种，畸形数据在类型层面就写不出来。
/// </para>
/// <para>
/// 两种实现：<see cref="ArenaWriter"/>（每帧共享的大缓冲，额外支持 Mark/Rewind）
/// 与 <see cref="VertexSink"/>（控件的整段重建缓冲，只能 Clear 后重写）。
/// 控件侧的 <c>BuildContent</c> 只拿本接口，因此碰不到 Mark/Rewind —— 控件不该
/// 关心自己在整棵树里的写入位置。
/// </para>
/// </summary>
public interface IVertexWriter
{
    /// <summary>
    /// 已写入的顶点数。
    /// </summary>
    int Count { get; }

    /// <summary>
    /// 写入一个三角形。顶点顺序为顺时针（左上原点的 UI 空间，Y 向下）。
    /// </summary>
    void Triangle(in Vertex v0, in Vertex v1, in Vertex v2);

    /// <summary>
    /// 写入一个四边形（拆成两个三角形：tl/tr/bl 与 tr/bl/br）。
    /// </summary>
    void Quad(in Vertex tl, in Vertex tr, in Vertex bl, in Vertex br);
}

/// <summary>
/// 带区间标记能力的写入器，只给 arena（每帧共享缓冲）用。
/// <para>
/// 契约：<see cref="Mark"/> 必须在写入之前调用并保存返回值；写入过程中抛异常、
/// 或整棵子树不可见时，调用方用 <see cref="Rewind"/> 把游标打回起点，
/// 上级与 GPU 完全感知不到这段被放弃的内容。
/// </para>
/// <para>
/// <b>禁止“先占位后填充”</b>：Mark 之后必须立刻写完自己那组三角形。
/// 若中途返回，占位的槽位会留下默认顶点（位置 0、alpha 0），
/// 一旦默认色被改成不透明就会在左上角多出一个三角形。
/// </para>
/// </summary>
public interface IArenaWriter : IVertexWriter
{
    /// <summary>
    /// 记录当前游标位置，用于稍后 <see cref="Rewind"/>。
    /// </summary>
    int Mark();

    /// <summary>
    /// 把游标打回 <paramref name="mark"/>，丢弃其后的全部顶点。
    /// </summary>
    void Rewind(int mark);
}
