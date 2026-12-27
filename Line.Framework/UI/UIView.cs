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
    private UIWidget _widget;

    public UIWidget Widget
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _widget;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                _widget = value;
        }
    }

    private int stamp = -1;

    /// <summary>最近一次被访问的帧号；用于回收孤儿 view。</summary>
    public int Stamp
    {
        get
        {
            lock (FrameworkSync.Gate)
                return stamp;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                stamp = value;
        }
    }

    #region Slot（容器写）

    /// <summary>在父容器坐标系里的矩形。</summary>
    private UIRect rect;

    public UIRect Rect
    {
        get
        {
            lock (FrameworkSync.Gate)
                return rect;
        }
        set
        {
            lock (FrameworkSync.Gate)
                rect = value;
        }
    }

    /// <summary>局部 → 屏幕的完整变换（含全部祖先）。</summary>
    private Matrix3x2 matrix = Matrix3x2.Identity;

    public Matrix3x2 Matrix
    {
        get
        {
            lock (FrameworkSync.Gate)
                return matrix;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                matrix = value;
        }
    }

    /// <summary>含全部祖先的最终不透明度（0..1）。</summary>
    private float finalOpacity = 1f;

    public float FinalOpacity
    {
        get
        {
            lock (FrameworkSync.Gate)
                return finalOpacity;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                finalOpacity = value;
        }
    }

    /// <summary>
    /// 是否存在裁剪。<c>false</c> 表示不受限（相当于“无限大矩形”）。
    /// <para>
    /// 不用“空矩形表示不裁剪”：空矩形表示“被完全裁掉”，两者语义相反，
    /// 混用一定会出现“什么都没画”的沉默故障。
    /// </para>
    /// </summary>
    private bool hasClip;

    public bool HasClip
    {
        get
        {
            lock (FrameworkSync.Gate)
                return hasClip;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                hasClip = value;
        }
    }

    /// <summary>祖先与本级裁剪的交集；仅 <see cref="HasClip"/> 为真时有意义。</summary>
    private UIRect clipRect;

    public UIRect ClipRect
    {
        get
        {
            lock (FrameworkSync.Gate)
                return clipRect;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                clipRect = value;
        }
    }

    #endregion

    #region Visual（从控件复原）

    /// <summary>未解析的位置参数（含百分比）。</summary>
    private Coord2 sourcePosition;

    public Coord2 SourcePosition
    {
        get
        {
            lock (FrameworkSync.Gate)
                return sourcePosition;
        }
        set
        {
            lock (FrameworkSync.Gate)
                sourcePosition = value;
        }
    }

    /// <summary>未解析的尺寸参数（含百分比）。</summary>
    private Coord2 sourceSize;

    public Coord2 SourceSize
    {
        get
        {
            lock (FrameworkSync.Gate)
                return sourceSize;
        }
        set
        {
            lock (FrameworkSync.Gate)
                sourceSize = value;
        }
    }

    /// <summary>锚点（0..1），旋转支点。</summary>
    private Vector2 anchor;

    public Vector2 Anchor
    {
        get
        {
            lock (FrameworkSync.Gate)
                return anchor;
        }
        set
        {
            lock (FrameworkSync.Gate)
                anchor = value;
        }
    }

    /// <summary>原点对齐（0..1）：<c>SourcePosition</c> 指向自身矩形里的这一点。</summary>
    private Vector2 origin;

    public Vector2 Origin
    {
        get
        {
            lock (FrameworkSync.Gate)
                return origin;
        }
        set
        {
            lock (FrameworkSync.Gate)
                origin = value;
        }
    }

    /// <summary>旋转角（度）。</summary>
    private float rotation;

    public float Rotation
    {
        get
        {
            lock (FrameworkSync.Gate)
                return rotation;
        }
        set
        {
            lock (FrameworkSync.Gate)
                rotation = value;
        }
    }

    /// <summary>控件自身不透明度（未乘祖先）。</summary>
    private float localOpacity = 1f;

    public float LocalOpacity
    {
        get
        {
            lock (FrameworkSync.Gate)
                return localOpacity;
        }
        set
        {
            lock (FrameworkSync.Gate)
                localOpacity = value;
        }
    }

    /// <summary>是否绘制与参与命中（筛选项可改它）。</summary>
    private bool visible = true;

    public bool Visible
    {
        get
        {
            lock (FrameworkSync.Gate)
                return visible;
        }
        set
        {
            lock (FrameworkSync.Gate)
                visible = value;
        }
    }

    /// <summary>
    /// 缩放倍数，<b>只用于内容构建</b>（让文字按比例放大字号）。
    /// <para>
    /// 几何缩放已经由 <see cref="ResetRect"/> 在解析 <c>offset</c> 时完成，
    /// 所以 <see cref="Rect"/> 就是最终矩形，绘制与命中都直接用它。
    /// </para>
    /// <para>
    /// <b>含祖先累积</b>：嵌套容器的内层文字也要按总倍数重新光栅化，
    /// 否则深层文字会是被拉伸的糊图。
    /// </para>
    /// </summary>
    private float contentScale = 1f;

    public float ContentScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return contentScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
                contentScale = value;
        }
    }

    /// <summary>
    /// 实际占据的矩形 —— <b>就是 <see cref="Rect"/> 本身</b>。
    /// <para>
    /// 保留这个属性名是为了让命中测试的代码读起来更清楚（“命中用的范围”），
    /// 数值上与 <see cref="Rect"/> 完全一致：缩放已在解析阶段折进矩形了。
    /// </para>
    /// </summary>
    public UIRect HitRect
    {
        get
        {
            lock (FrameworkSync.Gate)
                return Rect;
        }
    }

    /// <summary>
    /// 内容构建时使用的尺寸。
    /// <para>
    /// 几何（<see cref="Rect"/>）已包含缩放 —— 容器在 <see cref="ResetRect"/>
    /// 时就把 offset 乘上了缩放倍数，所以这里直接返回 <see cref="Rect"/>.Size。
    /// </para>
    /// </summary>
    public Vector2 RenderSize
    {
        get
        {
            lock (FrameworkSync.Gate)
                return Rect.Size;
        }
    }

    #endregion

    #region 交互状态（view 独占）

    /// <summary>光标是否悬停在本 view 上。</summary>
    private bool hover;

    public bool Hover
    {
        get
        {
            lock (FrameworkSync.Gate)
                return hover;
        }
        set
        {
            lock (FrameworkSync.Gate)
                hover = value;
        }
    }

    /// <summary>是否被按下。</summary>
    private bool pressed;

    public bool Pressed
    {
        get
        {
            lock (FrameworkSync.Gate)
                return pressed;
        }
        set
        {
            lock (FrameworkSync.Gate)
                pressed = value;
        }
    }

    #endregion

    /// <summary>内容缓存（局部空间顶点）。</summary>
    public ContentCache Cache { get; } = new();

    /// <summary>
    /// 上一帧实际写进 arena 的顶点数（诊断用）。
    /// <para>0 表示这一帧什么都没画：可能是不可见、尺寸为 0、被裁掉、内容构建失败。</para>
    /// </summary>
    private int lastWrittenVertices;

    public int LastWrittenVertices
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lastWrittenVertices;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                lastWrittenVertices = value;
        }
    }

    /// <summary>从控件复原 Visual 部分，并消费控件的 <c>Refresh</c>。</summary>
    public void SyncFromWidget()
    {
        lock (FrameworkSync.Gate)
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
    }

    /// <summary>
    /// 把未解析的位置 / 尺寸参数按容器尺寸解析成矩形（“忠于原位”）。
    /// </summary>
    /// <param name="containerSize">容器尺寸（<b>布局空间</b>，未缩放）</param>
    /// <param name="offsetScale">
    /// 缩放倍数（来自父容器的累积 <c>Scale</c>）。
    /// <para>
    /// <b>整个矩形都乘它</b>，包括 <c>Coord2.scale</c> 部分。原因：
    /// </para>
    /// <para>
    /// 如果只乘 offset，矩形的三个项会落在两种空间里
    /// （<c>offset×S</c> 在缩放空间、<c>scale×容器尺寸</c> 在未缩放空间），
    /// 相减得到的 <see cref="Rect"/> 坐标没有一致语义 —— 表现为
    /// 「用百分比铺满的子项比父容器小一圈」「点击位置对不上」。
    /// </para>
    /// <para>
    /// 全乘之后，<see cref="Rect"/> 完全处在「缩放空间」（= 屏幕空间），
    /// 而 <see cref="LayoutSize"/> 保留未缩放值供内部排版使用。
    /// 「整体沿一个方向拉大」的问题由根容器的布局尺寸除 <c>S</c> 解决
    /// （见 <c>UIRendererModule</c>），而不是靠混用两种空间。
    /// </para>
    /// </param>
    public void ResetRect(Vector2 containerSize, float offsetScale = 1f)
    {
        lock (FrameworkSync.Gate)
        {
            // 布局空间（未缩放）下的裸矩形。容器的子项在这个空间里排版，
            // 百分比（Coord2.scale）的基准就是它。
            Vector2 rawSize = SourceSize.Offset + SourceSize.Scale * containerSize;
            Vector2 rawPos =
                SourcePosition.Offset + SourcePosition.Scale * containerSize - Origin * rawSize;

            LayoutSize = rawSize;
            Rect = new UIRect(rawPos * offsetScale, rawSize * offsetScale);
        }
    }

    /// <summary>
    /// 布局空间尺寸（<b>未缩放</b>）。
    /// <para>
    /// 与 <see cref="Rect"/>.Size 的关系：<c>Rect.Size</c> 的 offset 部分被乘了
    /// 缩放倍数，本属性没有。容器往下传给子容器时必须用它，否则子项会被缩放两次。
    /// </para>
    /// </summary>
    public Vector2 LayoutSize { get; private set; }

    /// <summary>计算本 view 的局部 → 屏幕变换，并写入最终不透明度。</summary>
    /// <remarks>
    /// 两条路径：
    /// <list type="bullet">
    /// <item><b>可缩放</b>：几何本身就按 <see cref="HitRect"/> 算好了，矩阵不含 S ——
    ///       顶点即最终位置，内容按大尺寸重画，清晰。</item>
    /// <item><b>不可缩放</b>：几何仍是 <see cref="Rect"/>，在矩阵里补一个 S 把整个
    ///       内容（含子树）拉到目标大小。用矩阵而不是逐顶点乘，是为了让
    ///       <see cref="Matrix"/> 始终等于真实变换 —— 命中测试与输入换算都靠它。</item>
    /// </list>
    /// <para>
    /// <b>容器是例外</b>：它 <see cref="UIWidget.CanScale"/> 为 <c>false</c>，
    /// 但缩放已经通过 <c>inheritedScale</c> 分发给了它的子项 —— 若这里再乘一次 S，
    /// 整棵子树会被缩放两遍。所以容器也走「几何已缩放」那条路，矩阵不含 S。
    /// </para>
    /// </remarks>
    public void UpdateTransform(in Matrix3x2 parentTransform, float parentOpacity)
    {
        lock (FrameworkSync.Gate)
        {
            // Rect 已经是最终几何（缩放折在 offset 里），所以这里不再有任何缩放分支。
            Vector2 pivot = Rect.Size * Anchor;

            // p' = R(p - anchor*size) + anchor*size + position
            Matrix3x2 own =
                Matrix3x2.CreateTranslation(-pivot)
                * Matrix3x2.CreateRotation(Rotation * (MathF.PI / 180f))
                * Matrix3x2.CreateTranslation(pivot + Rect.Position);

            Matrix = own * parentTransform;
            FinalOpacity = Math.Clamp(parentOpacity * LocalOpacity, 0f, 1f);
        }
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

    /// <summary>把父容器坐标系的点换算到本 view 的局部坐标（<b>显示空间</b>）。</summary>
    /// <remarks>
    /// 用 <see cref="HitRect"/> 而不是 <see cref="Rect"/>：缩放后控件实际占的是
    /// 缩放后的范围，用原始矩形换算会让命中点整体偏移（表现为“看着在这儿、点不着”）。
    /// <para>
    /// 返回的局部坐标范围是 <c>0..HitRect.Size</c>（已含缩放），
    /// 所以形状判定必须传 <see cref="HitRect"/>.Size —— 两处用同一个基准。
    /// </para>
    /// </remarks>
    public Vector2 ToLocal(Vector2 containerPoint)
    {
        lock (FrameworkSync.Gate)
            return HitRect.ToLocal(containerPoint, Rotation, Anchor);
    }

    /// <summary>局部坐标（显示空间）是否落在本 view 内。</summary>
    public bool ContainsLocal(Vector2 local)
    {
        lock (FrameworkSync.Gate)
        {
            var s = HitRect.Size;
            return local.X >= 0f && local.Y >= 0f && local.X < s.X && local.Y < s.Y;
        }
    }

    /// <summary>
    /// 把<b>父容器坐标系</b>的点交给控件做形状判定（含裁剪）。
    /// <para>供容器的命中测试使用（它逐级向下走，手里拿的正是父空间坐标）。</para>
    /// </summary>
    public bool WidgetHitTest(Vector2 parentPoint)
    {
        lock (FrameworkSync.Gate)
            return WidgetHitTestCore(parentPoint);
    }

    private bool WidgetHitTestCore(Vector2 parentPoint)
    {
        if (Widget == null || !Visible || HitRect.IsEmpty)
            return false;

        if (HasClip && !ClipRect.Contains(parentPoint))
            return false;

        // 形状判定用显示空间尺寸：控件在屏幕上就是这么大。
        return Widget.HitTest(ToLocal(parentPoint), HitRect.Size);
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
        lock (FrameworkSync.Gate)
            return HitTestScreenCore(screenPoint);
    }

    private bool HitTestScreenCore(Vector2 screenPoint)
    {
        if (Widget == null || !Visible || HitRect.IsEmpty)
            return false;

        if (!Matrix3x2.Invert(Matrix, out var inverse))
            return false;

        return Widget.HitTest(Vector2.Transform(screenPoint, inverse), HitRect.Size);
    }

    /// <summary>确保内容缓存可用（必要时调 <see cref="UIWidget.BuildContent"/> 重建）。</summary>
    public bool EnsureContent()
    {
        lock (FrameworkSync.Gate)
            return EnsureContentCore();
    }

    private bool EnsureContentCore()
    {
        // 缓存键用「构建尺寸」：可缩放控件是缩放后的大小（换个 scale 就重建，
        // 于是重画出来仍然清晰）；不可缩放控件是原始大小（跨 scale 复用，只靠矩阵拉伸）。
        Vector2 size = RenderSize;

        if (Cache.IsValid(Widget.ContentVersion, size))
            return Cache.HasContent;

        Widget.ResetContentIncomplete();

        // 把缩放交给控件：可缩放控件据此把字号等乘进去，重画出正确尺寸。
        // 用 ContentScale（累积值）—— 深层嵌套的文字也要按总倍数光栅化。
        float previousScale = Widget.RenderScale;
        Widget.RenderScale = Widget.CanScale ? ContentScale : 1f;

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
        finally
        {
            // 一律复位：RenderScale 只在 BuildContent 期间有效，
            // 布局阶段若读到残留值会按错误尺寸算。
            Widget.RenderScale = previousScale;
        }
    }

    /// <summary>把缓存里的局部顶点变换后写入 arena。</summary>
    /// <param name="arena">写入目标</param>
    /// <param name="parentTransform">
    /// 父容器的变换。裁剪矩形在父空间，需要它才能换算到屏幕空间。
    /// </param>
    /// <param name="inheritedClip">
    /// 祖级裁剪区（屏幕空间，已包含本 view 的直接父级裁剪）。非空时优先使用，
    /// 本方法不再自己换算 <see cref="ClipRect"/>。
    /// </param>
    public void WriteVertices(
        IArenaWriter arena,
        in Matrix3x2 parentTransform,
        UIClipRegion inheritedClip = default
    )
    {
        lock (FrameworkSync.Gate)
            WriteVerticesCore(arena, parentTransform, inheritedClip);
    }

    private void WriteVerticesCore(
        IArenaWriter arena,
        in Matrix3x2 parentTransform,
        UIClipRegion inheritedClip
    )
    {
        LastWrittenVertices = 0;

        if (!Visible || FinalOpacity <= 0f || HitRect.IsEmpty)
            return;

        // 被完全裁掉：一个顶点都不写，比“写完之后回滚”便宜。
        if (inheritedClip.IsEmpty)
            return;

        if (!inheritedClip.HasClip && HasClip && ClipRect.IsEmpty)
            return;

        if (!EnsureContent())
            return;

        var src = Cache.SpanUnsafe;
        if (src.Length == 0)
            return;

        if (src.Length % 3 != 0)
            Log.Error(
                $"[UI] Widget '{Widget.Name ?? Widget.GetType().Name}' produced {src.Length} vertices, not a multiple of 3."
            );

        int limit = src.Length - src.Length % 3;
        var m = Matrix;
        float opacity = FinalOpacity;

        // 部分裁剪：优先使用父容器算好的继承裁剪区（已含本级裁剪），
        // 否则退回自己的 ClipRect。完全不裁剪时走零开销直通路径。
        Vector2[] clipPolygon = null;
        ReadOnlySpan<Vector2> clipSpan = default;

        if (inheritedClip.HasClip)
        {
            clipSpan = inheritedClip.Points;
        }
        else
        {
            clipPolygon = BuildScreenClipPolygon(parentTransform);
            if (clipPolygon != null)
                clipSpan = clipPolygon;
        }

        if (clipSpan.Length >= 3)
        {
            int written = 0;

            for (int i = 0; i + 2 < limit; i += 3)
            {
                var a = Transform(src[i], m, opacity);
                var b = Transform(src[i + 1], m, opacity);
                var c = Transform(src[i + 2], m, opacity);
                written += SharedClipper.ClipAndEmit(clipSpan, a, b, c, arena);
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
