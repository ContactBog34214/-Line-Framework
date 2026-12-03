using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// 控件在某个容器里的“呈现槽位”。
/// <para>
/// view 与控件是<b>一对一</b>的：控件只能挂在一个容器下（<c>ParentContainer</c> 单值），
/// 所以不需要全局池，缓存就放在容器里的字典。
/// </para>
/// <para>
/// <b>字段分两区</b>：<b>Slot</b>（<see cref="Rect"/> / <see cref="Matrix"/> /
/// <see cref="FinalOpacity"/>）由容器写，每帧重算；<b>Visual</b>（<see cref="Anchor"/> /
/// <see cref="Rotation"/> / <see cref="LocalOpacity"/>）从控件复原，管线不应改动。
/// </para>
/// <para>
/// 刻意<b>不</b>做“先把所有字段清零再让管线填”：清零会让漏写的字段变成 0（画面莫名消失），
/// 而“从控件复原后再由管线覆盖”会让漏写表现为“原位”——后者才是可诊断的。
/// </para>
/// </summary>
public sealed class UIView
{
    /// <summary>对应的控件。</summary>
    public UIWidget Widget { get; internal set; }

    /// <summary>最近一次被访问的帧号；用于回收孤儿 view。</summary>
    public int Stamp { get; internal set; } = -1;

    #region Slot（容器写）

    /// <summary>在父容器坐标系里的矩形。</summary>
    public UIRect Rect { get; set; }

    /// <summary>局部 → 屏幕的完整变换（含全部祖先）。</summary>
    public Matrix3x2 Matrix { get; internal set; } = Matrix3x2.Identity;

    /// <summary>含全部祖先的最终不透明度（0..1）。</summary>
    public float FinalOpacity { get; internal set; } = 1f;

    /// <summary>
    /// 是否存在裁剪。<c>false</c> 表示不受限（相当于“无限大矩形”）。
    /// <para>
    /// 不用“空矩形表示不裁剪”：空矩形表示“被完全裁掉”，两者语义相反，
    /// 混用一定会出现“什么都没画”的沉默故障。
    /// </para>
    /// </summary>
    public bool HasClip { get; internal set; }

    /// <summary>祖先与本级裁剪的交集；仅 <see cref="HasClip"/> 为真时有意义。</summary>
    public UIRect ClipRect { get; internal set; }

    #endregion

    #region Visual（从控件复原）

    /// <summary>未解析的位置参数（含百分比）。</summary>
    public Coord2 SourcePosition;

    /// <summary>未解析的尺寸参数（含百分比）。</summary>
    public Coord2 SourceSize;

    /// <summary>锚点（0..1），旋转支点。</summary>
    public Vector2 Anchor;

    /// <summary>原点对齐（0..1）：<c>SourcePosition</c> 指向自身矩形里的这一点。</summary>
    public Vector2 Origin;

    /// <summary>旋转角（度）。</summary>
    public float Rotation;

    /// <summary>控件自身不透明度（未乘祖先）。</summary>
    public float LocalOpacity = 1f;

    /// <summary>是否绘制与参与命中（筛选项可改它）。</summary>
    public bool Visible = true;

    #endregion

    #region 交互状态（view 独占）

    /// <summary>光标是否悬停在本 view 上。</summary>
    public bool Hover;

    /// <summary>是否被按下。</summary>
    public bool Pressed;

    #endregion

    /// <summary>内容缓存（局部空间顶点）。</summary>
    public ContentCache Cache { get; } = new();

    /// <summary>
    /// 上一帧实际写进 arena 的顶点数（诊断用）。
    /// <para>0 表示这一帧什么都没画：可能是不可见、尺寸为 0、被裁掉、内容构建失败。</para>
    /// </summary>
    public int LastWrittenVertices { get; private set; }

    /// <summary>从控件复原 Visual 部分，并消费控件的 <c>Refresh</c>。</summary>
    public void SyncFromWidget()
    {
        SourcePosition = Widget.Position.Value;
        SourceSize = Widget.Size.Value;
        Anchor = Widget.Anchor.Value;
        Origin = Widget.Origin.Value;
        Rotation = Widget.Rotation.Value;
        LocalOpacity = Math.Clamp(Widget.Opacity.Value, 0f, 1f);
        Visible = Widget.Visible.Value;

        if (Widget.Refresh)
        {
            Widget.Refresh = false;
            Cache.Invalidate();
        }
    }

    /// <summary>
    /// 把未解析的位置 / 尺寸参数按容器尺寸解析成矩形（“忠于原位”）。
    /// <para>
    /// 解析顺序是<b>先尺寸、后位置</b> —— 位置要减掉 <c>Origin * 自身尺寸</c>。
    /// </para>
    /// </summary>
    public void ResetRect(Vector2 containerSize)
    {
        Vector2 size = SourceSize.Offset + SourceSize.Scale * containerSize;
        Vector2 pos = SourcePosition.Offset + SourcePosition.Scale * containerSize - Origin * size;
        Rect = new UIRect(pos, size);
    }

    /// <summary>计算本 view 的局部 → 屏幕变换，并写入最终不透明度。</summary>
    public void UpdateTransform(in Matrix3x2 parentTransform, float parentOpacity)
    {
        Vector2 pivot = Rect.Size * Anchor;

        // p' = R(p - anchor*size) + anchor*size + position
        Matrix3x2 own =
            Matrix3x2.CreateTranslation(-pivot)
            * Matrix3x2.CreateRotation(Rotation * (MathF.PI / 180f))
            * Matrix3x2.CreateTranslation(pivot + Rect.Position);

        Matrix = own * parentTransform;
        FinalOpacity = Math.Clamp(parentOpacity * LocalOpacity, 0f, 1f);
    }

    /// <summary>
    /// 把父空间的裁剪矩形换算成<b>屏幕空间</b>的凸多边形。
    /// <para>
    /// <b>必须用父容器变换</b>（<paramref name="parentTransform"/>），
    /// 不能用 <see cref="Matrix"/>：<c>ClipRect</c> 在父空间，而
    /// <see cref="Matrix"/> 是「局部 → 屏幕」，用它变换父空间矩形会多乘一次
    /// 本 view 自己的变换 —— 裁剪区整体偏移，看起来就像“完全没裁”。
    /// </para>
    /// <para>未开启裁剪、或矩形为空时返回 <c>null</c>。</para>
    /// </summary>
    private Vector2[]? BuildScreenClipPolygon(in Matrix3x2 parentTransform)
    {
        if (!HasClip || ClipRect.IsEmpty)
            return null;

        var r = ClipRect;
        return
        [
            Vector2.Transform(new Vector2(r.Position.X, r.Position.Y), parentTransform),
            Vector2.Transform(new Vector2(r.Right, r.Position.Y), parentTransform),
            Vector2.Transform(new Vector2(r.Right, r.Bottom), parentTransform),
            Vector2.Transform(new Vector2(r.Position.X, r.Bottom), parentTransform),
        ];
    }

    /// <summary>裁剪用的工作缓冲，整帧复用（见 <see cref="VertexClipper"/> 的说明）。</summary>
    private static readonly VertexClipper SharedClipper = new();

    /// <summary>把父容器坐标系的点换算到本 view 的局部坐标。</summary>
    public Vector2 ToLocal(Vector2 containerPoint) =>
        Rect.ToLocal(containerPoint, Rotation, Anchor);

    /// <summary>局部坐标是否落在本 view 的矩形内（半开区间，AABB 快速判定）。</summary>
    public bool ContainsLocal(Vector2 local) =>
        local.X >= 0f && local.Y >= 0f && local.X < Rect.Size.X && local.Y < Rect.Size.Y;

    /// <summary>
    /// 把<b>父容器坐标系</b>的点交给控件做形状判定（含裁剪）。
    /// <para>供容器的命中测试使用（它逐级向下走，手里拿的正是父空间坐标）。</para>
    /// </summary>
    public bool WidgetHitTest(Vector2 parentPoint)
    {
        if (Widget == null || !Visible || Rect.IsEmpty)
            return false;

        if (HasClip && !ClipRect.Contains(parentPoint))
            return false;

        return Widget.HitTest(ToLocal(parentPoint), Rect.Size);
    }

    /// <summary>
    /// 用<b>屏幕坐标</b>判定是否落在本控件身上。
    /// <para>
    /// 与 <see cref="WidgetHitTest"/> 只差输入：输入层手里只有绝对坐标，
    /// 所以直接反解完整变换矩阵。两者最终都调同一个 <see cref="UIWidget.HitTest"/>。
    /// </para>
    /// <para>裁剪判定暂不参与（<c>ClipRect</c> 是父空间矩形，这里已越过父空间）。</para>
    /// </summary>
    public bool HitTestScreen(Vector2 screenPoint)
    {
        if (Widget == null || !Visible || Rect.IsEmpty)
            return false;

        if (!Matrix3x2.Invert(Matrix, out var inverse))
            return false;

        return Widget.HitTest(Vector2.Transform(screenPoint, inverse), Rect.Size);
    }

    /// <summary>确保内容缓存可用（必要时调 <see cref="UIWidget.BuildContent"/> 重建）。</summary>
    public bool EnsureContent()
    {
        Vector2 size = Rect.Size;

        if (Cache.IsValid(Widget.ContentVersion, size))
            return Cache.HasContent;

        Widget.ResetContentIncomplete();
        var sink = Cache.BeginBuild(Widget.ContentVersion, size);
        try
        {
            Widget.BuildContent(sink, size);

            // 资源没就绪：不缓存，下一帧重来。否则一次空构建会被永久记住。
            if (Widget.IsContentIncomplete)
            {
                Cache.Abort();
                Widget.Refresh = true;
                return false;
            }

            Cache.Commit();
            return true;
        }
        catch (Exception ex)
        {
            Cache.Abort();
            Log.Error(
                $"[UI] BuildContent failed on widget '{Widget.Name ?? Widget.GetType().Name}': {ex}"
            );
            return false;
        }
    }

    /// <summary>把缓存里的局部顶点变换后写入 arena。</summary>
    /// <param name="arena">写入目标</param>
    /// <param name="parentTransform">
    /// 父容器的变换。裁剪矩形在父空间，需要它才能换算到屏幕空间。
    /// </param>
    public void WriteVertices(IArenaWriter arena, in Matrix3x2 parentTransform)
    {
        LastWrittenVertices = 0;

        if (!Visible || FinalOpacity <= 0f || Rect.IsEmpty)
            return;

        // 被完全裁掉：一个顶点都不写，比“写完之后回滚”便宜。
        if (HasClip && ClipRect.IsEmpty)
            return;

        if (!EnsureContent())
            return;

        var src = Cache.Span;
        if (src.Length == 0)
            return;

        if (src.Length % 3 != 0)
            Log.Error(
                $"[UI] Widget '{Widget.Name ?? Widget.GetType().Name}' produced {src.Length} vertices, not a multiple of 3."
            );

        int limit = src.Length - src.Length % 3;
        var m = Matrix;
        float opacity = FinalOpacity;

        // 部分裁剪：把裁剪矩形换算到屏幕空间后，逐三角形做几何裁剪。
        // 完全不裁剪时（绝大多数控件）走下面那条零开销的直通路径。
        var clipPolygon = BuildScreenClipPolygon(parentTransform);

        if (clipPolygon != null)
        {
            int polygonCount = clipPolygon.Length;
            int written = 0;

            for (int i = 0; i + 2 < limit; i += 3)
            {
                var a = Transform(src[i], m, opacity);
                var b = Transform(src[i + 1], m, opacity);
                var c = Transform(src[i + 2], m, opacity);
                written += SharedClipper.ClipAndEmit(clipPolygon, polygonCount, a, b, c, arena);
            }

            // 裁剪后的顶点数可能变多或变少，记录实际写出的量。
            LastWrittenVertices = written;
            return;
        }

        for (int i = 0; i + 2 < limit; i += 3)
        {
            var a = Transform(src[i], m, opacity);
            var b = Transform(src[i + 1], m, opacity);
            var c = Transform(src[i + 2], m, opacity);
            arena.Triangle(a, b, c);
        }

        LastWrittenVertices = limit;
    }

    private static Vertex Transform(in Vertex v, in Matrix3x2 m, float opacity)
    {
        Vector2 p = Vector2.Transform(v.Position, m);
        var color = v.Color;

        // 透明度在这一步才乘：缓存里的 alpha 是控件自身的，
        // 这样淡入淡出不会让内容缓存失效。
        color.A *= opacity;

        return new Vertex(p, color, v.UV, v.ResourceSet);
    }
}
