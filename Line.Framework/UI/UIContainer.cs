using System.Numerics;
using Line.Framework.IO;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// 容器：唯一能拥有子节点、唯一能跑布局管线、唯一能请求顶点合并的控件。
/// <para>
/// <b>职责边界</b>：把子控件映射成 <see cref="UIView"/>（每控件一个，缓存放在本容器内）；
/// 跑 <see cref="LayoutPipeline"/> 决定每个 view 的 <see cref="UIView.Rect"/>；
/// 按 <see cref="Children"/> 的顺序把自己与子容器的内容写进共享 arena，
/// 并把自己那段区间上报给上级。
/// </para>
/// <para>
/// <b>没有 ZIndex</b>：顺序就是 <see cref="Children"/> 的顺序，越靠后越在上。
/// 容器的自身内容总是画在子项之前 —— 这个顺序只有一次机会。
/// </para>
/// </summary>
public class UIContainer : UIWidget
{
    private readonly List<UIWidget> _children = [];
    private readonly Dictionary<UIWidget, UIView> _views = [];

    /// <summary>本帧的绘制顺序（布局管线可重排 / 筛除，但不影响 <see cref="_children"/>）。</summary>
    private readonly List<UIView> _ordered = [];

    private readonly LayoutContext _layoutContext = new();
    private readonly UIView _selfView;

    private int _layoutVersion;
    private int _preparedFrame = -1;
    private Vector2 _preparedSize;

    /// <summary>
    /// 上一次跑布局时使用的容器尺寸。
    /// <para>
    /// 必须「记住上次尺寸后比较」：根容器的尺寸不来自 <c>Size</c> 属性，
    /// 而是 <see cref="Compose"/> 每帧从交换链传进来的 —— <c>Size</c> 的
    /// <c>DynamicValue</c> 永远不会变，窗口被拖动/平铺改变大小时一个事件都不会发。
    /// 漏掉这条的症状是「只有最初那点大小的背景」。
    /// </para>
    /// </summary>
    private Vector2 _layoutSize = new(float.NaN, float.NaN);

    public UIContainer()
    {
        LayoutPipeline = new Pipeline<LayoutContext>();
        LayoutPipeline.OnUpdate += _ => LayoutDirty = true;

        // 容器默认「只有子项可命中」：面板本身不是可点区域。
        // 让它顺手吃掉点击会挡住更下层的兄弟节点。需要可点的容器显式设成 All。
        TouchMode = TouchMode.Children;

        // 容器自身尺寸变化会改变子项百分比（Coord2.scale）的解析结果，必须重排。
        LayoutParametersChanged += _ => LayoutDirty = true;

        // 容器自身的“内容槽位”：Rect 恒为 (0,0,本容器尺寸)。父容器已经把
        // 位移 / 旋转烤进传入的变换矩阵，这里不再重复应用。
        _selfView = new UIView { Widget = this };
    }

    #region 子节点

    /// <summary>子控件（顺序 = 绘制顺序）。</summary>
    /// <remarks>
    /// 对外只读：增删必须走 <see cref="AddChild"/> / <see cref="InsertChild"/> /
    /// <see cref="RemoveChild"/>，否则会漏掉 <c>ParentContainer</c> 回指、事件订阅与脏标记。
    /// <para>只在构造期可赋值（<c>init</c>），支持 <c>new UIContainer { Children = [a, b] }</c>。</para>
    /// </remarks>
    public IReadOnlyList<UIWidget> Children
    {
        get => _children;
        init
        {
            if (value == null)
                return;

            // Children = Children 这种自赋值必须直接返回：
            // 先 ClearChildren 会把 value 指向的同一个 List 清空。
            if (ReferenceEquals(value, _children))
                return;

            ClearChildren();
            for (int i = 0; i < value.Count; i++)
                AddChild(value[i]);
        }
    }

    /// <summary>布局管线。任何增删或环节更新都会把 <see cref="LayoutDirty"/> 置真。</summary>
    public Pipeline<LayoutContext> LayoutPipeline { get; }

    /// <summary>
    /// 布局结果是否失效。为真时下一次 <see cref="Compose"/> 会重跑管线。
    /// <para>
    /// 锚点 / 旋转 / 不透明度<b>不</b>触发 —— 它们只是每帧的变换。
    /// </para>
    /// </summary>
    public bool LayoutDirty { get; protected internal set; } = true;

    /// <summary>追加一个子控件（已挂在别的容器下时会先摘下）。</summary>
    public void AddChild(UIWidget child) => InsertChild(_children.Count, child);

    /// <summary>插入一个子控件。</summary>
    public void InsertChild(int index, UIWidget child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (ReferenceEquals(child, this))
            throw new ArgumentException("A container cannot be added to itself.", nameof(child));

        // 环形挂载会让 Compose 无限递归（栈溢出，且没有可诊断的异常信息）。
        for (var p = ParentContainer; p != null; p = p.ParentContainer)
            if (ReferenceEquals(p, child))
                throw new ArgumentException(
                    "Adding this child would create a cycle in the container tree.",
                    nameof(child)
                );

        child.ParentContainer?.RemoveChild(child);

        index = Math.Clamp(index, 0, _children.Count);
        _children.Insert(index, child);
        child.ParentContainer = this;
        child.LayoutParametersChanged += HandleChildLayoutChanged;

        // 新挂载的控件必然要重建一次内容（尺寸未知、缓存可能是上一个容器的）。
        child.Refresh = true;

        LayoutDirty = true;
        _preparedFrame = -1;

        // 输入管理器是挂在根上的，新来的子控件要补发一次。
        child.OnInputRootChanged(Input.Root);
        child.OnAttached();
    }

    /// <summary>移除一个子控件（不释放，可挂到别处）。</summary>
    public bool RemoveChild(UIWidget child)
    {
        ArgumentNullException.ThrowIfNull(child);

        int index = _children.IndexOf(child);
        if (index < 0)
            return false;

        child.LayoutParametersChanged -= HandleChildLayoutChanged;
        _children.RemoveAt(index);
        child.ParentContainer = null;

        if (_views.Remove(child, out var view))
        {
            view.Widget = null;
            _ordered.Remove(view);
        }

        child.OnInputRootChanged(null);
        child.OnDetached();

        LayoutDirty = true;
        _preparedFrame = -1;
        return true;
    }

    /// <summary>清空子控件。</summary>
    public void ClearChildren()
    {
        for (int i = _children.Count - 1; i >= 0; i--)
            RemoveChild(_children[i]);
    }

    /// <summary>取子控件对应的 view；不存在（未挂载到本容器）时返回 <c>null</c>。</summary>
    public UIView FindView(UIWidget child) =>
        child != null && _views.TryGetValue(child, out var view) ? view : null;

    /// <summary>
    /// 把整棵子树的“这一帧实际画了多少”导成文本（诊断用）。
    /// <para>
    /// 每个节点一行：<c>名字[类型] rect=(x,y,w,h) verts=N vis=… cache=…</c>。
    /// 查“某控件不显示”时，先看 <c>verts</c>：
    /// 为 0 说明问题在布局/缓存，非 0 说明几何对了、问题在纹理或混合。
    /// </para>
    /// </summary>
    public string Describe(int depth = 0)
    {
        var sb = new System.Text.StringBuilder();
        DescribeSelf(sb, depth);
        DescribeChildren(sb, depth);
        return sb.ToString();
    }

    private void DescribeSelf(System.Text.StringBuilder sb, int depth)
    {
        sb.Append(new string(' ', depth * 2))
            .Append('"').Append(Name ?? GetType().Name).Append('"')
            .Append('[').Append(GetType().Name).Append(']')
            .Append(" self=").Append(_selfView.LastWrittenVertices)
            .Append('\n');
    }

    private void DescribeChildren(System.Text.StringBuilder sb, int depth)
    {
        string indent = new(' ', depth * 2 + 2);

        foreach (var view in _ordered)
        {
            var w = view.Widget;
            if (w == null)
                continue;

            var r = view.Rect;

            sb.Append(indent)
                .Append("- \"")
                .Append(w.Name ?? w.GetType().Name)
                .Append("\" [").Append(w.GetType().Name).Append(']')
                .Append(" rect=(").Append(r.Position.X.ToString("0.#"))
                .Append(',').Append(r.Position.Y.ToString("0.#"))
                .Append(',').Append(r.Size.X.ToString("0.#"))
                .Append(',').Append(r.Size.Y.ToString("0.#")).Append(')')
                .Append(" verts=").Append(view.LastWrittenVertices)
                .Append(" vis=").Append(view.Visible)
                .Append(" op=").Append(view.FinalOpacity.ToString("0.##"))
                .Append(" cache=").Append(view.Cache.HasContent ? "ok" : "MISS")
                .Append('\n');

            if (w is UIContainer child)
            {
                child.DescribeSelf(sb, depth + 2);
                child.DescribeChildren(sb, depth + 2);
            }
        }
    }

    private void HandleChildLayoutChanged(UIWidget child) => LayoutDirty = true;

    #endregion

    #region 布局

    /// <summary>
    /// 同步子控件 → view（取新的位置/尺寸参数、消费 <c>Refresh</c>、记帧戳）。
    /// </summary>
    /// <remarks>
    /// 用帧戳而不是“先全部移出池、走完管线再加回”：后者只要有一个环节抛异常，
    /// 整池就会作废并在下一帧全部重建。
    /// <para>
    /// 这里<b>不</b>调 <see cref="UIView.ResetRect"/>：矩形是布局管线的产物，
    /// 每帧重置会把上一帧的布局结果（列偏移、网格位置…）全部抹掉，
    /// 表现为“只有第一帧是排好的”。重置只在真正要跑管线时发生。
    /// </para>
    /// </remarks>
    private void PrepareViews(int frame, Vector2 containerSize)
    {
        if (_preparedFrame == frame)
            return;

        _preparedFrame = frame;
        _preparedSize = containerSize;
        _ordered.Clear();

        foreach (var child in _children)
        {
            if (!_views.TryGetValue(child, out var view))
            {
                view = new UIView { Widget = child };
                _views[child] = view;
                child.Refresh = true;
            }

            view.Stamp = frame;
            view.SyncFromWidget();
            _ordered.Add(view);
        }

        // 回收孤儿：子控件已被摘掉、但 view 还留在池里的情况。
        // 只有被访问过才会走到这里，所以“本帧没被访问”不会误伤。
        List<UIWidget>? dead = null;
        foreach (var kv in _views)
            if (kv.Value.Stamp != frame)
                (dead ??= []).Add(kv.Key);

        if (dead != null)
            foreach (var w in dead)
                _views.Remove(w);
    }

    private void RunLayoutIfDirty()
    {
        var size = _selfView.Rect.Size;

        // 尺寸变化也是脏：子项的 Coord2.scale 是“父尺寸的百分比”，
        // 只有在跑布局时才会被解析成像素。
        if (!LayoutDirty && _layoutSize == size)
            return;

        // 唯一重置矩形的地方：把参数复原成“忠于原位”作为管线起点。
        // 裁剪也一并复位 —— 它同样是「布局产物」，由 UIClipItem 每轮重新写入。
        // 不复位的话，上一次布局留下的裁剪会一直在（改参数后裁掉的内容不再回来）。
        foreach (var view in _ordered)
        {
            view.ResetRect(size);
            view.HasClip = false;
        }

        _layoutContext.Container = this;
        _layoutContext.ContainerSize = size;
        _layoutContext.ContentRect = new UIRect(Vector2.Zero, size);
        _layoutContext.Views = _ordered;
        _layoutContext.LayoutVersion = ++_layoutVersion;

        LayoutPipeline.Run(_layoutContext);
        LayoutDirty = false;
        _layoutSize = size;
    }

    #endregion

    #region 合成

    /// <summary>
    /// 每帧合成之前调用，派生容器可在这里写子项的布局参数。
    /// <para>
    /// 时机在「同步 widget 参数到 view」<b>之前</b>，因此在这里改
    /// <c>child.Position</c> / <c>child.Size</c> 会立刻参与本帧布局。
    /// 典型用途：把自己的内部状态（光标位置、滚动偏移）映射成子控件槽位。
    /// </para>
    /// <para>
    /// 只在真的变化时才写：每次赋值都会触发 <c>LayoutParametersChanged</c>
    /// 并把容器标脏，无差别回写等于每帧重排。
    /// </para>
    /// </summary>
    protected virtual void OnComposing(Vector2 size) { }

    /// <summary>
    /// 把本容器的全部内容写进 arena，返回自己占用的顶点区间。
    /// </summary>
    /// <param name="arena">共享顶点缓冲（渲染线程独占）</param>
    /// <param name="transform">本容器局部的变换（父容器已把位移/旋转烤进来）</param>
    /// <param name="size">本容器尺寸（解析子项百分比用）</param>
    /// <param name="opacity">父链累乘后的不透明度</param>
    /// <param name="frame">帧号（view 回收用）</param>
    public (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame
    )
    {
        ArgumentNullException.ThrowIfNull(arena);

        int start = arena.Mark();
        try
        {
            if (!Visible.Value)
            {
                arena.Rewind(start);
                return (start, 0);
            }

            // 派生容器在这里写子项的布局参数（Position / Size / Visible）。
            //
            // 必须是「同步 view 参数之前的最后一个时机」：PrepareViews 会把
            // widget 的参数抄进 view，RunLayoutIfDirty 再用 view 的参数算矩形。
            // 放到 BuildContent 里就晚了一帧（BuildContent 在布局之后执行），
            // 表现为「打字时光标落后一帧」。
            OnComposing(size);

            PrepareViews(frame, size);

            _selfView.Rect = new UIRect(Vector2.Zero, size);
            RunLayoutIfDirty();

            if (Refresh)
            {
                Refresh = false;
                _selfView.Cache.Invalidate();
            }

            _selfView.Matrix = transform;
            _selfView.FinalOpacity = Math.Clamp(opacity * Math.Clamp(Opacity.Value, 0f, 1f), 0f, 1f);
            _selfView.Visible = true;

            // 自身内容的裁剪矩形（如果有）同样在「父空间」，所以传的也是 transform。
            _selfView.WriteVertices(arena, transform);

            float childOpacity = _selfView.FinalOpacity;

            foreach (var view in _ordered)
            {
                if (view.Widget == null)
                    continue;

                view.UpdateTransform(transform, childOpacity);

                if (!view.Visible)
                    continue;

                if (view.Widget is UIContainer container)
                {
                    // 子容器自己负责合并它那段；本容器只是把它接在后面。
                    container.Compose(arena, view.Matrix, view.Rect.Size, view.FinalOpacity, frame);
                }
                else
                {
                    // 叶子的裁剪矩形在本容器空间里，父变换就是 transform。
                    view.WriteVertices(arena, transform);
                }
            }
        }
        catch (Exception ex)
        {
            // 整体回滚：不留半截数据，上级与 GPU 完全感知不到这段被放弃的内容。
            arena.Rewind(start);
            Log.Error($"[UI] Compose failed on container '{Name ?? GetType().Name}': {ex}");
        }

        return (start, arena.Count - start);
    }

    #endregion

    #region 输入

    /// <summary>
    /// 把全局输入管理器向下传播给整棵子树（含自身）。
    /// <para>由持有输入的一侧（UIModule / 根容器）调用一次即可。</para>
    /// </summary>
    public void PropagateRootInput(InputManager root)
    {
        Input.Root = root;
        OnInputRootChanged(root);

        foreach (var child in _children)
        {
            child.Input.Root = root;
            child.OnInputRootChanged(root);

            if (child is UIContainer container)
                container.PropagateRootInput(root);
        }
    }

    #endregion

    #region 命中测试

    /// <summary>
    /// 在<b>本容器坐标系</b>里做命中测试，返回最上层的被命中控件。
    /// <para>
    /// 判定分两层，顺序固定：<b>形状</b>（<see cref="UIWidget.HitTest"/>，局部坐标）
    /// 与<b>是否吃掉</b>（<see cref="TouchMode"/>）。
    /// </para>
    /// <para>
    /// 子项全部未命中时<b>继续向前找兄弟</b>（逆绘制顺序，最上层优先），
    /// 而不是就地返回 null —— 否则上层一个透明面板就会让下层完全点不到。
    /// </para>
    /// </summary>
    public virtual UIWidget HitTest(Vector2 point, out UIView hitView, bool includeSelf = true)
    {
        for (int i = _ordered.Count - 1; i >= 0; i--)
        {
            var view = _ordered[i];
            var widget = view.Widget;

            if (!view.Visible || widget == null || view.Rect.IsEmpty)
                continue;

            // 裁剪：与绘制同一判定，否则“滚出可视区的列表项仍能被点中”。
            if (view.HasClip && !view.ClipRect.Contains(point))
                continue;

            Vector2 local = view.ToLocal(point);

            if (widget is UIContainer container)
            {
                // None：整棵子树都不参与命中（纯装饰层）。
                if (container.TouchMode == TouchMode.None)
                    continue;

                var inner = container.HitTest(local, out var innerView);
                if (inner != null)
                {
                    hitView = innerView;
                    return inner;
                }

                // 子项都没命中：只有 All 才让容器自身吃掉这次点击
                if (container.TouchMode != TouchMode.All)
                    continue;

                if (!container.HitTest(local, view.Rect.Size))
                    continue;

                hitView = view;
                return container;
            }

            // 叶子：None 不命中；Children 没有子项可命中，等价于不命中。
            if (widget.TouchMode != TouchMode.All)
                continue;

            if (!widget.HitTest(local, view.Rect.Size))
                continue;

            hitView = view;
            return widget;
        }

        hitView = null;

        // 自身：默认 Children，所以面板本身不会顺手吃掉点击。
        if (!includeSelf || TouchMode != TouchMode.All)
            return null;

        if (!HitTest(point, _selfView.Rect.Size))
            return null;

        hitView = _selfView;
        return this;
    }

    /// <summary>
    /// 取屏幕坐标 <paramref name="point"/> 处最上层的控件；没有命中时返回 <c>null</c>。
    /// <para>
    /// 这是<b>查询</b>接口：不改变焦点、不派发任何回调，纯几何判定。
    /// 做悬停效果、拖拽命中、调试探针都该用它，而不是去读 <see cref="Focus"/>。
    /// </para>
    /// </summary>
    public UIWidget GetWidgetAt(Vector2 point) => HitTest(point, out _);

    /// <summary>同上，并带回被命中的 view。</summary>
    public UIWidget GetWidgetAt(Vector2 point, out UIView view) => HitTest(point, out view);

    #endregion

    #region 焦点

    private readonly HashSet<UIWidget> _persistentFocus = [];
    private readonly Dictionary<UIWidget, List<Vector2>> _positionFocus = [];
    private readonly List<UIWidget> _focusUnion = [];
    private readonly List<UIWidget> _previousFocus = [];

    /// <summary>
    /// 当前<b>输入焦点</b>（常焦点 ∪ 位置焦点，无重复）。
    /// <para>
    /// <b>它不是“指针下面是谁”</b>。指针悬停请用 <see cref="GetWidgetAt"/>；
    /// 本属性只在用户<b>点击</b>时变化（见 <see cref="FocusAt"/>）。
    /// </para>
    /// <para><b>只读</b>：写入走 <see cref="FocusAt"/> / <see cref="SetPersistentFocus"/> /
    /// <see cref="AddPersistentFocus"/> / <see cref="RemovePersistentFocus"/>。</para>
    /// </summary>
    public IReadOnlyList<UIWidget> Focus => _focusUnion;

    /// <summary>
    /// 把输入焦点交给 <paramref name="point"/> 处命中的控件；没命中则清空焦点。
    /// <para>
    /// 这是“点击”该走的路：命中者收到 <see cref="UIWidget.WhenFocus(Vector2[])"/>
    /// （并带上点击位置），上一个焦点收到 <see cref="UIWidget.WhenFocusLost"/>。
    /// </para>
    /// <para>
    /// ⚠️ 必须在<b>渲染线程</b>上调用（会读布局快照）；跨线程请通过 UIModule 转投。
    /// </para>
    /// </summary>
    public void FocusAt(Vector2 point)
    {
        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.FocusAt(point);
            return;
        }

        var hit = HitTest(point, out _);

        _positionFocus.Clear();
        if (hit != null)
            _positionFocus[hit] = [point];

        ApplyFocusDiff();
    }

    /// <summary>焦点作用的根源容器（单层焦点：子容器一律委托到它）。</summary>
    public UIContainer FocusRoot => ParentContainer?.FocusRoot ?? this;

    /// <summary>整体替换常焦点名单。</summary>
    public void SetPersistentFocus(IEnumerable<UIWidget> widgets)
    {
        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.SetPersistentFocus(widgets);
            return;
        }

        _persistentFocus.Clear();
        if (widgets != null)
            foreach (var w in widgets)
                if (w != null)
                    _persistentFocus.Add(w);

        ApplyFocusDiff();
    }

    /// <summary>追加一个常焦点控件。</summary>
    public void AddPersistentFocus(UIWidget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);

        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.AddPersistentFocus(widget);
            return;
        }

        if (_persistentFocus.Add(widget))
            ApplyFocusDiff();
    }

    /// <summary>移除一个常焦点控件。</summary>
    public void RemovePersistentFocus(UIWidget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);

        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.RemovePersistentFocus(widget);
            return;
        }

        if (_persistentFocus.Remove(widget))
            ApplyFocusDiff();
    }

    /// <summary>
    /// 重算位置焦点：每个点命中哪个控件，就给谁派发一次
    /// <see cref="UIWidget.WhenFocus(Vector2[])"/>。
    /// </summary>
    /// <param name="positions">UI 空间（屏幕）坐标</param>
    /// <param name="forceLayout">先强制跑一次布局再算命中，用于“刚创建/刚改尺寸还没画过”。</param>
    public void SetFocusPosition(IEnumerable<Vector2> positions, bool forceLayout = false)
    {
        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.SetFocusPosition(positions, forceLayout);
            return;
        }

        if (forceLayout)
        {
            EnsurePrepared();
            RunLayoutIfDirty();
        }

        _positionFocus.Clear();

        if (positions != null)
            foreach (var p in positions)
            {
                var hit = HitTest(p, out _);
                if (hit == null)
                    continue;

                if (!_positionFocus.TryGetValue(hit, out var list))
                    _positionFocus[hit] = list = [];

                list.Add(p);
            }

        ApplyFocusDiff();
    }

    /// <summary>清空位置焦点（常焦点不受影响）。</summary>
    public void ClearFocusPosition()
    {
        var root = FocusRoot;
        if (!ReferenceEquals(root, this))
        {
            root.ClearFocusPosition();
            return;
        }

        if (_positionFocus.Count == 0)
            return;

        _positionFocus.Clear();
        ApplyFocusDiff();
    }

    private void EnsurePrepared()
    {
        int frame = _preparedFrame < 0 ? 0 : _preparedFrame;
        PrepareViews(frame, _preparedSize);
        _selfView.Rect = new UIRect(Vector2.Zero, _preparedSize);
        RunLayoutIfDirty();
    }

    /// <summary>
    /// 基于<b>并集</b>做差异派发 —— 焦点系统唯一的正确做法。
    /// <para>
    /// 位置焦点每帧重算、常焦点持久；若两条线各自判断“失去就 WhenFocusLost”，
    /// 一个同时是两种焦点的控件会每帧 Lost → Focus → Lost 抖动。
    /// </para>
    /// </summary>
    private void ApplyFocusDiff()
    {
        _focusUnion.Clear();
        foreach (var w in _persistentFocus)
            _focusUnion.Add(w);

        foreach (var kv in _positionFocus)
            if (!_persistentFocus.Contains(kv.Key))
                _focusUnion.Add(kv.Key);

        foreach (var previous in _previousFocus)
            if (!_focusUnion.Contains(previous))
                previous.WhenFocusLost();

        foreach (var current in _focusUnion)
            if (!_previousFocus.Contains(current))
            {
                // 位置焦点优先：它带坐标，信息更具体。
                if (_positionFocus.TryGetValue(current, out var positions))
                    current.WhenFocus([.. positions]);
                else
                    current.WhenFocus();
            }

        _previousFocus.Clear();
        _previousFocus.AddRange(_focusUnion);
    }

    #endregion

    /// <summary>容器自身默认没有内容，派生类可覆盖。</summary>
    protected internal override void BuildContent(IVertexWriter writer, Vector2 size) { }

    /// <inheritdoc/>
    public override void Dispose()
    {
        ClearChildren();
        base.Dispose();
    }
}
