using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Rectangle = System.Drawing.RectangleF;

namespace Line.Framework.UI;

public class UIDrawCollector
{
    /// <summary>
    /// 已提交顶点
    /// </summary>
    public virtual List<DrawCommand> Verts { get; } = [];

    /// <summary>
    /// 清除顶点
    /// </summary>
    public virtual void Clear()
    {
        Verts.Clear();
    }

    /// <summary>
    /// 绘制矩形
    /// </summary>
    /// <param name="矩形"></param>
    /// <param name="颜色"></param>
    /// <param name="源UI控件"></param>
    public virtual void DrawRect(Rectangle rect, RgbaFloat color, UIWidget source)
    {
        var tl = new Vertex(new(rect.X, rect.Y), color, new(0, 0));
        var tr = new Vertex(new(rect.X + rect.Width, rect.Y), color, new(1, 0));
        var bl = new Vertex(new(rect.X, rect.Y + rect.Height), color, new(0, 1));
        var br = new Vertex(
            new(rect.X + rect.Width, rect.Y + rect.Height),
            color,
            new(1, 1)
        );
        DrawVertex([tl, tr, bl], source);
        DrawVertex([tr, bl, br], source);
    }

    /// <summary>
    /// 绘制带材质矩形
    /// </summary>
    /// <param name="矩形"></param>
    /// <param name="材质资产设定"></param>
    /// <param name="材质"></param>
    /// <param name="颜色"></param>
    /// <param name="源UI控件"></param>
    public virtual void DrawTexture(
        Rectangle rect,
        IResourceSet textureResourceSet,
        ITexture texture,
        RgbaFloat color,
        UIWidget source
    )
    {
        var tl = new Vertex(new(rect.X, rect.Y), color, new(0, 0), textureResourceSet);
        var tr = new Vertex(
            new(rect.X + rect.Width, rect.Y),
            color,
            new(1, 0),
            textureResourceSet
        );
        var bl = new Vertex(
            new(rect.X, rect.Y + rect.Height),
            color,
            new(0, 1),
            textureResourceSet
        );
        var br = new Vertex(
            new(rect.X + rect.Width, rect.Y + rect.Height),
            color,
            new(1, 1),
            textureResourceSet
        );
        DrawVertex([tl, tr, bl], source);
        DrawVertex([tr, bl, br], source);
    }

    private readonly Object vertLock = new();

    /// <summary>
    /// 绘制顶点
    /// </summary>
    /// <param name="顶点数组"></param>
    /// <param name="源UI控件"></param>
    public virtual void DrawVertex(IEnumerable<Vertex> v, UIWidget source)
    {
        int count = v.Count();
        if (count % 3 != 0)
        {
            var t = v.ToList();
            bool two = count % 3 == 2;
            t.RemoveAt(t.Count - 1);
            if (two)
                t.RemoveAt(t.Count - 1);
            v = [.. t];
        }
        lock (vertLock)
        {
            Verts.Add(
                new()
                {
                    Vert = v,
                    Z = source.Index,
                    Source = source,
                }
            );
        }
    }
}

public struct DrawCommand
{
    public IEnumerable<Vertex> Vert { get; set; }
    public float Z { get; set; }
    public UIWidget Source { get; set; }
}
