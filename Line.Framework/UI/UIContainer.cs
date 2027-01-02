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

    /// <summary>命中查询触发的布局重建是否正在进行（防 OnComposing 重入）。</summary>
    private bool _layoutQueryInProgress;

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

    /// <summary>
    /// 上一次跑布局时使用的缩放倍数。
    /// <para>
    /// 缩放折进了每个 view 的 Rect（<c>offset × Scale</c>），所以它和尺寸一样
    /// 属于“布局输入”—— 变化必须重跑管线。
    /// </para>
    /// </summary>
    private float _layoutScale = float.NaN;

    /// <summary>
    /// 本次布局要用的「祖先累积缩放」，由 <see cref="Compose"/> 在调
    /// <see cref="RunLayoutIfDirty"/> 之前写入。
    /// <para>
    /// 单独一个字段而不是参数，是因为 <see cref="EnsurePrepared"/>（焦点路径）
    /// 也要用同一个值 —— 焦点用的矩形必须与绘制完全一致。
    /// </para>
    /// </summary>
    private float _pendingOffsetScale = 1f;

    /// <summary>
    /// 祖先链累积的输入坐标缩放（<b>不含</b>本层 <see cref="UIWidget.Scale"/>）。
    /// <para>
    /// 只在输入根传播时写入。<see cref="OnInputRootChanged"/> 要从这里重新算出
    /// 每个子项的累计倍数 —— 单靠一个 <c>root</c> 参数无法知道深度。
    /// </para>
    /// </summary>
    private float _inheritedInputScale = 1f;

    /// <summary>
    /// 本容器的<b>布局空间尺寸</b>（未缩放），由 <see cref="Compose"/> 写入。
    /// <para>
    /// 与 <c>_selfView.Rect.Size</c> 的区别：后者是屏幕上实际占的大小（已缩放）。
    /// 布局必须用未缩放的那个，否则子项的 <c>Coord2.scale</c> 百分比会被放大。
    /// </para>
    /// </summary>
    private Vector2 _selfViewLayoutSize;

    public UIContainer()
    {
        Context = new UIContext(this);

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
        get
        {
            lock (FrameworkSync.Gate)
                return _children.ToArray();
        }
        init
        {
            lock (FrameworkSync.Gate)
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
    }

    /// <summary>内部遍历用（调用方需持有 <see cref="FrameworkSync.Gate"/>）。</summary>
    internal List<UIWidget> ChildrenRaw => _children;

    /// <summary>
    /// 本容器独有的上下文（<see cref="UIContext"/>）。
    /// <para>
    /// 用来统一「一个根下的属性」：<c>Context.Set&lt;IWindow&gt;(window)</c> 之后，
    /// 本容器与它的所有后代都能 <c>Context.Get&lt;IWindow&gt;()</c> 取到；
    /// 本容器没有的会沿父容器链往上问，直到根容器。
    /// </para>
    /// </summary>
    public UIContext Context { get; }

    /// <summary>布局管线。任何增删或环节更新都会把 <see cref="LayoutDirty"/> 置真。</summary>
    public Pipeline<LayoutContext> LayoutPipeline { get; }

    /// <summary>
    /// 布局结果是否失效。为真时下一次 <see cref="Compose"/> 会重跑管线。
    /// <para>
    /// 锚点 / 旋转 / 不透明度<b>不</b>触发 —— 它们只是每帧的变换。
    /// </para>
    /// </summary>
    private bool _layoutDirty = true;

    public bool LayoutDirty
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _layoutDirty;
        }
        protected internal set
        {
            lock (FrameworkSync.Gate)
                _layoutDirty = value;
        }
    }

    private DynamicValue<float> _scale = new(1f, false);

    /// <summary>
    /// 子项的缩放倍数，默认 1。
    /// <para>
    /// <b>只作用在矩形与原点的偏移上</b>（<c>offset × Scale</c>），不影响
    /// <see cref="UIWidget.Size"/> 里的百分比部分 —— 百分比是“父尺寸的占比”，
    /// 已经被父尺寸表达过一次，再乘一次会重复放大。
    /// </para>
    /// <para>
    /// 应用时机是布局管线的固定最后一步：管线全部在未缩放空间里跑完，
    /// 再把每个 view 的 <c>offset</c> 乘上缩放。所以管线内部的常量
    /// （间距、内边距、对齐）不会因为缩放而失真。
    /// </para>
    /// <para>
    /// 会触发重跑布局：缩放折进了 view 的 <see cref="UIView.Rect"/>，
    /// 与“位置/尺寸改变”同级。想逐帧动画缩放也可以，代价是每帧重排。
    /// </para>
    /// </summary>
    public DynamicValue<float> Scale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _scale;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(_scale, value))
                    return;

                if (_scale != null)
                    _scale.OnChange -= HandleScaleChanged;

                _scale = value ?? new(1f, false);
                _scale.OnChange += HandleScaleChanged;

                InvalidateContent();
            }
        }
    }

    private void HandleScaleChanged(float value)
    {
        // 缩放折进了每个 view 的 Rect（offset 部分），所以它<b>是</b>布局输入，
        // 变化必须重跑管线 —— 与“位置/尺寸改变”同级。
        lock (FrameworkSync.Gate)
            LayoutDirty = true;
    }

    /// <summary>
    /// 当前生效的缩放倍数，非法值（&lt;=0 / NaN）按 1 处理。
    /// </summary>
    protected float EffectiveScale
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                float s = _scale.Value;
                return s > 0f && !float.IsNaN(s) ? s : 1f;
            }
        }
    }

    /// <summary>
    /// 子项 <see cref="UIWidget.Position"/> 的 <c>offset</c> 所在空间相对 UI 空间的倍数
    /// （祖先累积 × <see cref="EffectiveScale"/>）。
    /// <para>
    /// 布局管线全部在<b>未缩放空间</b>里跑（见 <c>RunLayoutIfDirty</c>），只在最后一步
    /// 把每个 view 的 offset 乘上这个倍数。所以用「绝对屏幕坐标」定位直接子项时，
    /// 必须先把坐标除以它，再写进 <c>Position</c>；直接写指针坐标会被再缩一次，
    /// 表现为 Scale=0.8 时光标只能走到右下角 80% 的位置。
    /// </para>
    /// <para>
    /// <b>命中测试不需要它</b>：<see cref="UIView.Rect"/> 已经是乘过缩放的结果，
    /// 与指针坐标同空间（这正是两套「scale」容易搞混的地方）。
    /// </para>
    /// </summary>
    public float LayoutScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _pendingOffsetScale * EffectiveScale;
        }
    }

    /// <summary>
    /// UI 空间（指针 / 屏幕）坐标 → 本容器子项 <c>Position.offset</c> 所在的布局空间。
    /// <para>
    /// <b>只处理缩放，不处理平移</b>：适用于「用绝对屏幕坐标定位、且父级没有偏移/旋转」
    /// 的直接子项，例如自绘光标、触摸点。父级有平移或旋转时请改用 view 的逆矩阵
    /// （见 <see cref="UIWidgetInput"/>）。
    /// </para>
    /// </summary>
    public Vector2 ToLayout(Vector2 uiPoint)
    {
        lock (FrameworkSync.Gate)
        {
            float s = LayoutScale;
            return s > 0f ? uiPoint / s : uiPoint;
        }
    }

    /// <summary>
    /// 容器自身「按缩放重画」没有意义（它不是图形，而子项各有各的
    /// <see cref="UIWidget.CanScale"/>）—— 恒为 <c>false</c>，整棵子树走拉伸路径。
    /// </summary>
    public override bool CanScale => true;

    /// <summary>追加一个子控件（已挂在别的容器下时会先摘下）。</summary>
    public void AddChild(UIWidget child)
    {
        lock (FrameworkSync.Gate)
            InsertChild(_children.Count, child);
    }

    /// <summary>插入一个子控件。</summary>
    public void InsertChild(int index, UIWidget child)
    {
        ArgumentNullException.ThrowIfNull(child);
        lock (FrameworkSync.Gate)
        {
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
            // 走整棵子树的传播而不是只回调直接子控件：它可能已经带着自己的
            // 子控件，内部的输入订阅也必须一起补上。
            PropagateInputToChild(child, Input.Root);
            child.OnAttached();
        }
    }

    /// <summary>移除一个子控件（不释放，可挂到别处）。</summary>
    public bool RemoveChild(UIWidget child)
    {
        ArgumentNullException.ThrowIfNull(child);
        lock (FrameworkSync.Gate)
        {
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

            child.Input.Root = null;
            child.Input.DetachUIManager();
            child.OnInputRootChanged(null);
            child.OnDetached();

            LayoutDirty = true;
            _preparedFrame = -1;
            return true;
        }
    }

    /// <summary>清空子控件。</summary>
    public void ClearChildren()
    {
        lock (FrameworkSync.Gate)
        {
            for (int i = _children.Count - 1; i >= 0; i--)
                RemoveChild(_children[i]);
        }
    }

    /// <summary>
    /// 让整棵子树的内容缓存失效：本容器与所有后代控件下一帧重建内容。
    /// <para>
    /// 给「环境变了但控件自身属性没变」的场景用 —— 典型是 Context 里的资源提供者被替换：
    /// 控件已缓存的顶点可能还引用旧提供者的资源，必须重画。
    /// </para>
    /// <para>
    /// 只走真正的父链（<c>_children</c>）：挂在别的根下的独立子树（嵌套窗口 / ScopeScreen）
    /// 需要由各自的持有者自行失效。
    /// </para>
    /// </summary>
    public void InvalidateContentSubtree()
    {
        lock (FrameworkSync.Gate)
        {
            Refresh = true;

            foreach (var child in _children)
            {
                if (child is UIContainer container)
                    container.InvalidateContentSubtree();
                else
                    child.Refresh = true;
            }
        }
    }

    /// <summary>取子控件对应的 view；不存在（未挂载到本容器）时返回 <c>null</c>。</summary>
    public UIView FindView(UIWidget child)
    {
        lock (FrameworkSync.Gate)
            return child != null && _views.TryGetValue(child, out var view) ? view : null;
    }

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
        lock (FrameworkSync.Gate)
        {
            var sb = new System.Text.StringBuilder();
            DescribeSelf(sb, depth);
            DescribeChildren(sb, depth);
            return sb.ToString();
        }
    }

    private void DescribeSelf(System.Text.StringBuilder sb, int depth)
    {
        sb.Append(new string(' ', depth * 2))
            .Append('"')
            .Append(Name ?? GetType().Name)
            .Append('"')
            .Append('[')
            .Append(GetType().Name)
            .Append(']')
            .Append(" self=")
            .Append(_selfView.LastWrittenVertices)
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
                .Append("\" [")
                .Append(w.GetType().Name)
                .Append(']')
                .Append(" rect=(")
                .Append(r.Position.X.ToString("0.#"))
                .Append(',')
                .Append(r.Position.Y.ToString("0.#"))
                .Append(',')
                .Append(r.Size.X.ToString("0.#"))
                .Append(',')
                .Append(r.Size.Y.ToString("0.#"))
                .Append(')')
                .Append(" verts=")
                .Append(view.LastWrittenVertices)
                .Append(" vis=")
                .Append(view.Visible)
                .Append(" op=")
                .Append(view.FinalOpacity.ToString("0.##"))
                .Append(" cache=")
                .Append(view.Cache.HasContent ? "ok" : "MISS")
                .Append('\n');

            if (w is UIContainer child)
            {
                child.DescribeSelf(sb, depth + 2);
                child.DescribeChildren(sb, depth + 2);
            }
        }
    }

    private void HandleChildLayoutChanged(UIWidget child)
    {
        lock (FrameworkSync.Gate)
            LayoutDirty = true;
    }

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
    private void PrepareViews(int frame, Vector2 containerSize, bool force = false)
    {
        lock (FrameworkSync.Gate)
        {
            if (!force && _preparedFrame == frame)
                return;

            _preparedFrame = frame;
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

                // DynamicValue 的 lambda 每帧求值，但结果变化<b>不会</b>触发 OnChange，
                // 所以 LayoutDirty 可能仍是 false。这里比较解析后的值，把“动画式”
                // 的位置 / 尺寸 / 原点 / 可见性变化也当作布局输入。
                // 少了这一步，用 lambda 驱动的控件会停在第一次布局的矩形上。
                Coord2 previousPosition = view.SourcePosition;
                Coord2 previousSize = view.SourceSize;
                Vector2 previousOrigin = view.Origin;
                bool previousVisible = view.Visible;

                view.SyncFromWidget();

                if (
                    !view.SourcePosition.Equals(previousPosition)
                    || !view.SourceSize.Equals(previousSize)
                    || view.Origin != previousOrigin
                    || view.Visible != previousVisible
                )
                    LayoutDirty = true;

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
    }

    private void RunLayoutIfDirty()
    {
        lock (FrameworkSync.Gate)
        {
            // 用<b>布局空间尺寸</b>（未缩放），不能用 _selfView.Rect.Size ——
            // 后者的 offset 已被缩放，拿它当容器尺寸会让子项的百分比参数被放大。
            var size = _selfViewLayoutSize;
    
            // offsetScale = 祖先累积 × 本层 Scale。
            //
            // 累积（而不是只用本层值）是必须的：子容器的子项也是用绝对 offset 描述的，
            // 不做累积的话，外层缩小一半后，子容器内部的内容会按原尺寸画出来并溢出。
            float offsetScale = _pendingOffsetScale * EffectiveScale;
    
            // 尺寸或缩放变化都要重跑：缩放折进了每个 view 的 Rect（offset 部分），
            // 所以它<b>是</b>布局的一部分。
            if (!LayoutDirty && _layoutSize == size && _layoutScale == offsetScale)
                return;
    
            // 唯一重置矩形的地方：把参数复原成“忠于原位”作为管线起点。
            //
            // offsetScale 只乘 offset，不影响 Coord2.scale（父尺寸百分比）——
            // 于是「居中 + 固定尺寸」的控件会原地缩小，而不是整体挪到左上角。
            //
            // 裁剪也一并复位 —— 它同样是「布局产物」，由 UIClipItem 每轮重新写入。
            foreach (var view in _ordered)
            {
                view.ResetRect(size, offsetScale);
                view.HasClip = false;
            }
    
            SelfHasClip = false;
            SelfClipRect = default;
    
            _layoutContext.Container = this;
            _layoutContext.ContainerSize = size;
            _layoutContext.ContentRect = new UIRect(Vector2.Zero, size);
            _layoutContext.Views = _ordered;
            _layoutContext.LayoutVersion = ++_layoutVersion;
    
            LayoutPipeline.Run(_layoutContext);
    
            LayoutDirty = false;
            _layoutSize = size;
            _layoutScale = offsetScale;
    
        }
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
    /// <paramref name="scale"/> 是<b>本容器内所有子项共用的缩放倍数</b>
    /// （祖先累积 × 本层）。若要按子控件的尺寸做度量（例如文本行高、光标位置），
    /// <b>必须</b>用这个倍数 —— 子控件是按它绘制的，用 1 去算必然错位。
    /// </para>
    /// <para>
    /// 只在真的变化时才写：每次赋值都会触发 <c>LayoutParametersChanged</c>
    /// 并把容器标脏，无差别回写等于每帧重排。
    /// </para>
    /// </summary>
    /// <param name="size">本容器的布局尺寸（未缩放）</param>
    /// <param name="scale">子项的缩放倍数（祖先累积 × 本层）</param>
    protected virtual void OnComposing(Vector2 size, float scale) { }

    /// <summary>
    /// 轮询整棵子树的 <see cref="UIWidget.PollContentDirty"/>（含自己）。
    /// 「内容不变就不重画子树」的容器在判定脏之前调它，给异步内容的子项一个把自己标脏的机会。
    /// </summary>
    protected internal void PollSubtreeContentDirty()
    {
        PollContentDirty();
        foreach (var child in Children)
        {
            child.PollContentDirty();
            if (child is UIContainer childContainer)
                childContainer.PollSubtreeContentDirty();
        }
    }

    /// <summary>
    /// 把本容器的全部内容写进 arena，返回自己占用的顶点区间。
    /// </summary>
    /// <param name="arena">共享顶点缓冲（渲染线程独占）</param>
    /// <param name="transform">本容器局部的变换（父容器已把位移/旋转烤进来）</param>
    /// <param name="size">
    /// 本容器的<b>布局空间尺寸</b>（未缩放）。
    /// <para>
    /// 容器在它里面排子项，再按 <see cref="Scale"/> 把子项的 offset 缩放。
    /// 传已缩放的尺寸会让整棵子树被缩放两次。
    /// </para>
    /// </param>
    /// <param name="opacity">父链累乘后的不透明度</param>
    /// <param name="frame">帧号（view 回收用）</param>
    /// <param name="inheritedScale">
    /// 祖先链累积下来的缩放倍数（<b>不含</b>本容器的 <see cref="Scale"/>）。
    /// <para>
    /// 本容器会乘上自己的 <see cref="Scale"/> 再传给子项，于是嵌套容器的缩放
    /// 是<b>累乘</b>的：外层 2 倍 + 内层 1.5 倍 → 最内层按 3 倍重画，文字依然清晰。
    /// </para>
    /// </param>
    /// <param name="inheritedClip">
    /// 祖级裁剪区的交集，已换算到<b>屏幕 UI 空间</b>
    /// （与 <paramref name="transform"/> 的输出同空间）。
    /// 普通容器会把它继续下传给子容器与叶子控件（叶子在
    /// <see cref="UIView.WriteVertices"/> 里做几何裁剪）；
    /// <c>ShaderContainer</c> 这类离屏容器则自己消费它。
    /// </param>
    public virtual (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f,
        UIClipRegion inheritedClip = default
    )
    {
        ArgumentNullException.ThrowIfNull(arena);

        lock (FrameworkSync.Gate)
        {
            int start = arena.Mark();
            try
            {
                if (!Visible.Value)
                {
                    arena.Rewind(start);
                    return (start, 0);
                }

                ComposeContent(
                    arena,
                    transform,
                    size,
                    opacity,
                    frame,
                    inheritedScale,
                    inheritedClip: inheritedClip
                );
            }
            catch (Exception ex)
            {
                // 整体回滚：不留半截数据，上级与 GPU 完全感知不到这段被放弃的内容。
                arena.Rewind(start);
                Log.Error($"[UI] Compose failed on container '{Name ?? GetType().Name}': {ex}");
            }

            return (start, arena.Count - start);
        }
    }

    /// <summary>
    /// 把本容器的自身内容与整棵子树写进 <paramref name="arena"/>。
    /// <para>
    /// 这是 <see cref="Compose"/> 去掉“可见性 / 异常回滚”之后的实体，供派生容器
    /// 换一个写入目标或换一套变换时复用 —— 最典型的是
    /// <c>ShaderContainer</c>：它先把子树合成到自己的临时缓冲（局部空间、单位变换），
    /// 再渲染成材质，最后只往父级 arena 写一个采样该材质的 quad。
    /// </para>
    /// <para>
    /// <b>不负责 Mark/Rewind</b>：调用方要自己保证异常时回滚自己写入的那一段。
    /// 这也是它不捕获异常的原因 —— 回滚点只有调用方知道。
    /// </para>
    /// </summary>
    /// <param name="arena">写入目标</param>
    /// <param name="transform">本容器局部的变换（父容器已把位移/旋转烤进来）</param>
    /// <param name="size">本容器的布局空间尺寸（未缩放）</param>
    /// <param name="opacity">父链累乘后的不透明度</param>
    /// <param name="frame">帧号（view 回收用）</param>
    /// <param name="inheritedScale">祖先链累积的缩放倍数（不含本层 Scale）</param>
    /// <param name="forcedOpacity">
    /// 非 null 时用它替换“opacity × 本层 Opacity”作为整段内容的最终不透明度。
    /// <para>
    /// 给离屏容器用：内容应按<b>不透明</b>渲染（传 1），组透明度留在合成 quad 时
    /// 再乘。否则每次淡入淡出都会让离屏材质整张重建。
    /// </para>
    /// </param>
    /// <param name="inheritedClip">
    /// 祖级裁剪区（屏幕 UI 空间）。与子容器自己的裁剪求交后继续下传，
    /// 因此裁剪可以穿过多层容器，并且多层裁剪取交集。
    /// </param>
    protected void ComposeContent(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f,
        float? forcedOpacity = null,
        UIClipRegion inheritedClip = default
    )
    {
        lock (FrameworkSync.Gate)
        {
            // 派生容器在这里写子项的布局参数（Position / Size / Visible）。
            //
            // 必须是「同步 view 参数之前的最后一个时机」：PrepareViews 会把
            // widget 的参数抄进 view，RunLayoutIfDirty 再用 view 的参数算矩形。
            // 放到 BuildContent 里就晚了一帧（BuildContent 在布局之后执行），
            // 表现为「打字时光标落后一帧」。
            //
            // 两个字段先写：它们不碰 view，但决定本帧的缩放倍数。
            // 这样 <see cref="LayoutScale"/> 在 OnComposing 里就已经是本帧的值，
            // 派生容器用它做度量时不会读到上一帧的遗留（首帧也不会是默认的 1）。
            _pendingOffsetScale = inheritedScale;
            _selfViewLayoutSize = size;

            // 传 LayoutScale 而不是 inheritedScale * EffectiveScale 的另一份表达式：
            // 派生容器与 RunLayoutIfDirty 必须用<b>同一个</b>数，否则
            // 「内容按 A 度量、矩形按 B 摆放」，光标/选区就会整体错位。
            OnComposing(size, LayoutScale);

            PrepareViews(frame, size);

            // ---- 自身内容 ----
            // size 是本容器的<b>布局空间尺寸</b>（未缩放）。
            // 自身背景要覆盖屏幕上的实际范围 = size × 累积缩放。
            // 累积缩放在上面已经写进 _pendingOffsetScale 了，这里直接复用。
            float selfScale = LayoutScale;
            _selfView.ContentScale = selfScale;
            _selfView.Rect = new UIRect(Vector2.Zero, size * selfScale);

            RunLayoutIfDirty();

            if (Refresh)
            {
                Refresh = false;
                _selfView.Cache.Invalidate();
            }

            _selfView.Matrix = transform;
            _selfView.FinalOpacity =
                forcedOpacity ?? Math.Clamp(opacity * Math.Clamp(Opacity.Value, 0f, 1f), 0f, 1f);
            _selfView.Visible = true;

            // 容器自身的内容也要受祖级裁剪约束（否则背景色/边框会盖出裁剪边界）。
            _selfView.WriteVertices(arena, transform, inheritedClip);

            float childOpacity = _selfView.FinalOpacity;

            // 子项的内容缩放 = 祖先累积 × 本层 Scale（用于文字重新光栅化）。
            // 几何缩放已经在 ResetRect 里折进 Rect 了，这里不再重复。
            // 用 LayoutScale 而不是再写一遍 inheritedScale * EffectiveScale：
            // 两处必须是同一个数，否则「按 A 重建字形、按 B 摆矩形」。
            float childContentScale = LayoutScale;

            foreach (var view in _ordered)
            {
                if (view.Widget == null)
                    continue;

                view.ContentScale = childContentScale;
                view.UpdateTransform(transform, childOpacity);

                if (!view.Visible)
                    continue;

                // ClipRect 是本容器局部空间的矩形，用本容器的变换换算成
                // 屏幕空间；再与祖级裁剪区求交 —— 多层裁剪因此是交集关系，
                // 而不是“最近一层覆盖掉更外层”。叶子和容器共用同一份结果。
                UIClipRegion childClip = inheritedClip;

                if (view.HasClip)
                {
                    var localClip = UIClipQuad.FromRect(view.ClipRect, transform);

                    if (!localClip.IsValid)
                    {
                        // 空裁剪矩形（尺寸 0 / 已被求交为空）：这是“全裁”，
                        // 不能当成无裁剪继续向下传。
                        childClip = UIClipRegion.Empty;
                    }
                    else
                    {
                        childClip = inheritedClip.HasClip
                            ? inheritedClip.Intersect(localClip)
                            : UIClipRegion.FromQuad(localClip);
                    }
                }

                if (view.Widget is UIContainer container)
                {
                    // 传<b>布局空间尺寸</b>（LayoutSize，未缩放）：
                    // 子容器内部再用自己的 offsetScale 缩放它的子项。
                    // 传 Rect.Size（已缩放）会让整棵子树被缩放两次。
                    container.Compose(
                        arena,
                        view.Matrix,
                        view.LayoutSize,
                        view.FinalOpacity,
                        frame,
                        childContentScale,
                        childClip
                    );
                }
                else
                {
                    // 叶子现在也继承祖级裁剪：childClip 已经是屏幕空间的多边形。
                    view.WriteVertices(arena, transform, childClip);
                }
            }
        }
    }

    #endregion

    #region 输入

    /// <summary>
    /// 把全局输入管理器与坐标换算倍数向下传播给整棵子树（含自身）。
    /// <para>由持有输入的一侧（UIModule / 根容器）调用一次即可。</para>
    /// </summary>
    /// <param name="root">全局输入管理器</param>
    /// <param name="coordinateScale">
    /// <b>祖先</b>累积的缩放倍数（不含本层）。首层调用传 <c>0</c> 或负值，
    /// 表示“没有祖先”。递归时由上一次调用传入累积值。
    /// </param>
    public void PropagateRootInput(IInputRoot root, float coordinateScale = 0f)
    {
        lock (FrameworkSync.Gate)
        {
            // coordinateScale 表示「祖先累积的缩放」，首层调用时没有祖先，所以是 1。
            //
            // ⚠️ 不要在这里用 EffectiveScale 当默认值：那会让本容器自身和子项都
            // 多算一次自己的 Scale（子项拿到 S×S），表现为「鼠标位置偏得越来越远」。
            _inheritedInputScale = coordinateScale > 0f ? coordinateScale : 1f;

            // 本容器内的坐标已经被「祖先 × 本层」缩放过了，折算倍率就是它。
            Input.Root = root;
            Input.CoordinateScale = _inheritedInputScale * EffectiveScale;

            // 只回调自己，子树由 OnInputRootChanged 继续下传。
            OnInputRootChanged(root);
        }
    }

    /// <summary>
    /// 输入根变化时向整棵子树传播。
    /// <para>
    /// <see cref="InsertChild"/> 只回调被挂载的那个控件；若它已经带着子控件，
    /// 不继续下传会让内部控件一直用旧的（或已被摘下的）输入根 ——
    /// 表现为「后挂上的面板点不动、摘下的面板还在响应」。
    /// </para>
    /// </summary>
    protected internal override void OnInputRootChanged(IInputRoot root)
    {
        lock (FrameworkSync.Gate)
        {
            // 子项共用的累计倍数 = 祖先累积 × 本层 Scale。
            float childScale = _inheritedInputScale * EffectiveScale;

            foreach (var child in _children)
                PropagateInputToChild(child, root, childScale);
        }
    }

    /// <summary>
    /// 给一个子控件（连同它的子树）注入输入根与坐标倍数。
    /// </summary>
    /// <param name="childScale">
    /// 子控件共用的累计倍数（<b>不含</b>子容器自己的 Scale）。
    /// </param>
    private static void PropagateInputToChild(UIWidget child, IInputRoot root, float childScale)
    {
        lock (FrameworkSync.Gate)
        {
            child.Input.Root = root;
            child.Input.ReparentUIManager();

            if (child is UIContainer container)
            {
                // 容器自己消费输入时按「祖先 × 本层」折算；它的子项随后由
                // 它自己的 OnInputRootChanged 以同一个值继续传下去。
                container._inheritedInputScale = childScale;
                container.Input.CoordinateScale = childScale * container.EffectiveScale;
            }
            else
            {
                child.Input.CoordinateScale = childScale;
            }

            child.OnInputRootChanged(root);
        }
    }

    private void PropagateInputToChild(UIWidget child, IInputRoot root)
    {
        lock (FrameworkSync.Gate)
            PropagateInputToChild(child, root, _inheritedInputScale * EffectiveScale);
    }

    #endregion

    #region 命中测试

    private readonly List<Func<Vector2, UIWidget, bool>> hitTestFilters = [];

    /// <summary>
    /// 命中检测的追加条件（检测流程）：<c>+= lambda</c> 添加、<c>-= lambda</c> 删除。
    /// <para>
    /// 每个候选命中在返回前依次调用这些回调；任一返回 <c>false</c> 就把这次候选作废，
    /// HitTest 当作没命中、继续找下一个候选（兄弟 / 更下层），不会返回被否决的控件。
    /// </para>
    /// <para>
    /// 回调参数：<c>point</c> 是<b>本容器坐标系</b>下的待测点，<c>widget</c> 是候选控件
    /// （可能是嵌套容器里的子控件，也可能是本容器自身）。嵌套容器自己的过滤器收到的
    /// 是它自己坐标系下的点。
    /// </para>
    /// </summary>
    public event Func<Vector2, UIWidget, bool> HitTestFilter
    {
        add
        {
            lock (FrameworkSync.Gate)
            {
                if (value != null)
                    hitTestFilters.Add(value);
            }
        }
        remove
        {
            lock (FrameworkSync.Gate)
            {
                if (value != null)
                    hitTestFilters.Remove(value);
            }
        }
    }

    /// <summary>本容器自身是否被裁剪（<see cref="UIClipItem"/> 写入；自身命中也要受裁剪约束）。</summary>
    internal bool SelfHasClip
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _selfHasClip;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _selfHasClip = value;
        }
    }

    private bool _selfHasClip;

    /// <summary>本容器自身的裁剪矩形（本容器空间）。</summary>
    internal UIRect SelfClipRect
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _selfClipRect;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _selfClipRect = value;
        }
    }

    private UIRect _selfClipRect;

    /// <summary>依次执行本容器的命中过滤器：全部通过才返回 true。</summary>
    private bool PassesHitTest(Vector2 point, UIWidget widget)
    {
        lock (FrameworkSync.Gate)
        {
            for (int i = 0; i < hitTestFilters.Count; i++)
            {
                if (!hitTestFilters[i](point, widget))
                    return false;
            }
            return true;
        }
    }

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
    /// <para>
    /// 在根上调用时，若布局已标脏会先按需重建整棵布局树，因此命中结果
    /// 对应当前控件参数，而不是上一帧的旧矩形。<b>必须在渲染线程调用</b>：
    /// 重建会执行 <see cref="OnComposing"/>、可能同步加载字体/字形。
    /// </para>
    /// </summary>
    public virtual UIWidget HitTest(Vector2 point, out UIView hitView, bool includeSelf = true)
    {
        lock (FrameworkSync.Gate)
            return HitTestCore(point, out hitView, includeSelf, rebuild: true);
    }

    /// <summary>
    /// 与 <see cref="HitTest"/> 相同，但<b>不触发布局重建</b>（只用已有的 view 矩形）。
    /// <para>
    /// 给「事件驱动的控件」用（<c>UIButton</c>/<c>UIInput</c> 在自己的输入回调里判断
    /// 「我是不是被遮住了」）：那些回调不一定在渲染线程上，而
    /// <see cref="EnsureLayoutForQuery"/> 会跑 <c>OnComposing</c>、可能同步加载字体，不能乱调。
    /// </para>
    /// <para>代价：布局刚变过、这一帧还没重建时，矩形是上一帧的（最多差一帧）。</para>
    /// </summary>
    public UIWidget HitTestSnapshot(Vector2 point, out UIView hitView)
    {
        lock (FrameworkSync.Gate)
            return HitTestCore(point, out hitView, includeSelf: true, rebuild: false);
    }

    private UIWidget HitTestCore(Vector2 point, out UIView hitView, bool includeSelf, bool rebuild)
    {
        // 根上的命中查询先按需重建布局：否则读到的会是上一帧的 view 矩形。
        // 子树递归调用时 FocusRoot != this，不会重复构建。
        if (rebuild && ReferenceEquals(FocusRoot, this))
            EnsureLayoutForQuery();

        for (int i = _ordered.Count - 1; i >= 0; i--)
        {
            var view = _ordered[i];
            var widget = view.Widget;

            if (!view.Visible || widget == null || view.HitRect.IsEmpty)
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
                    if (!PassesHitTest(point, inner))
                        continue;
                    hitView = innerView;
                    return inner;
                }

                // 子项都没命中：只有 All 才让容器自身吃掉这次点击
                if (container.TouchMode != TouchMode.All)
                    continue;

                if (!container.HitTest(local, view.HitRect.Size))
                    continue;

                if (!PassesHitTest(point, container))
                    continue;

                hitView = view;
                return container;
            }

            // 叶子：None 不命中；Children 没有子项可命中，等价于不命中。
            if (widget.TouchMode != TouchMode.All)
                continue;

            if (!widget.HitTest(local, view.HitRect.Size))
                continue;

            if (!PassesHitTest(point, widget))
                continue;

            hitView = view;
            return widget;
        }

        hitView = null;

        // 自身：默认 Children，所以面板本身不会顺手吃掉点击。
        if (!includeSelf || TouchMode != TouchMode.All)
            return null;

        // 自身命中同样受裁剪约束（在裁剪框外不算点到自己）
        if (SelfHasClip && !SelfClipRect.Contains(point))
            return null;

        if (!HitTest(point, _selfView.Rect.Size))
            return null;

        if (!PassesHitTest(point, this))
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
    public IReadOnlyList<UIWidget> Focus
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _focusUnion.ToArray();
        }
    }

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
        lock (FrameworkSync.Gate)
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
    }

    /// <summary>焦点作用的根源容器（单层焦点：子容器一律委托到它）。</summary>
    public UIContainer FocusRoot
    {
        get
        {
            lock (FrameworkSync.Gate)
                return ParentContainer?.FocusRoot ?? this;
        }
    }

    /// <summary>整体替换常焦点名单。</summary>
    public void SetPersistentFocus(IEnumerable<UIWidget> widgets)
    {
        lock (FrameworkSync.Gate)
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
    }

    /// <summary>追加一个常焦点控件。</summary>
    public void AddPersistentFocus(UIWidget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        lock (FrameworkSync.Gate)
        {
            var root = FocusRoot;
            if (!ReferenceEquals(root, this))
            {
                root.AddPersistentFocus(widget);
                return;
            }

            if (_persistentFocus.Add(widget))
                ApplyFocusDiff();
        }
    }

    /// <summary>移除一个常焦点控件。</summary>
    public void RemovePersistentFocus(UIWidget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        lock (FrameworkSync.Gate)
        {
            var root = FocusRoot;
            if (!ReferenceEquals(root, this))
            {
                root.RemovePersistentFocus(widget);
                return;
            }

            if (_persistentFocus.Remove(widget))
                ApplyFocusDiff();
        }
    }

    /// <summary>
    /// 重算位置焦点：每个点命中哪个控件，就给谁派发一次
    /// <see cref="UIWidget.WhenFocus(Vector2[])"/>。
    /// </summary>
    /// <param name="positions">UI 空间（屏幕）坐标</param>
    /// <param name="forceLayout">先强制跑一次布局再算命中，用于“刚创建/刚改尺寸还没画过”。</param>
    public void SetFocusPosition(IEnumerable<Vector2> positions, bool forceLayout = false)
    {
        lock (FrameworkSync.Gate)
        {
            var root = FocusRoot;
            if (!ReferenceEquals(root, this))
            {
                root.SetFocusPosition(positions, forceLayout);
                return;
            }

            if (forceLayout)
                EnsureLayoutForQuery();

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
    }

    /// <summary>清空位置焦点（常焦点不受影响）。</summary>
    public void ClearFocusPosition()
    {
        lock (FrameworkSync.Gate)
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
    }

    /// <summary>
    /// 按需把整棵子树的布局构建到<b>当前控件参数</b>的状态。
    /// <para>
    /// 渲染路径本来就会在 <see cref="Compose"/> 里重建脏布局；命中测试等
    /// 只读查询以前会读到上一帧的布局，现在在根上调用本方法即可得到
    /// 与“立刻渲染一帧”一致的布局结果。
    /// </para>
    /// <para>
    /// <b>必须在渲染线程调用</b>：会执行 <see cref="OnComposing"/>（输入框会
    /// 同步取字体/字形），并写 view 的布局状态。
    /// </para>
    /// </summary>
    public void EnsureLayout()
    {
        lock (FrameworkSync.Gate)
        {
            if (ParentContainer != null)
            {
                ParentContainer.FocusRoot.EnsureLayout();
                return;
            }

            EnsureLayoutForQuery();
        }
    }

    private void EnsureLayoutForQuery()
    {
        lock (FrameworkSync.Gate)
        {
            // OnComposing 理论上可能再次触发命中查询（自定义容器）。此时布局
            // 正在重建，重入只会读到半成品，直接复用当前状态。
            if (_layoutQueryInProgress)
                return;

            // 从未 Compose 过：没有可用的容器尺寸，构不出有意义的布局。
            if (_selfViewLayoutSize.X <= 0f || _selfViewLayoutSize.Y <= 0f)
                return;

            // 焦点/命中可能在任何一帧 Compose 之前被问到。此时 _pendingOffsetScale
            // 还是初始值 1 —— 但祖先可能已经缩放过（例如外层容器 Scale=0.5），
            // 用 1 会让命中矩形比实际绘制的小一圈。
            //
            // 优先用上一次真实布局用过的倍数（_layoutScale），它就是“屏幕上
            // 现在这个矩形是怎么摆出来的”那个值；退回到 Input.CoordinateScale
            // 只在还没跑过任何一次布局时才有意义。
            float inheritedScale;
            if (!float.IsNaN(_layoutScale))
                inheritedScale = _layoutScale / MathF.Max(EffectiveScale, 1e-6f);
            else if (Input.CoordinateScale > 0f)
                inheritedScale = Input.CoordinateScale / MathF.Max(EffectiveScale, 1e-6f);
            else
                inheritedScale = 1f;

            _layoutQueryInProgress = true;
            try
            {
                EnsureTreeForQuery(_selfViewLayoutSize, inheritedScale);
            }
            finally
            {
                _layoutQueryInProgress = false;
            }
        }
    }

    /// <summary>
    /// 递归把本子树与所有子容器的布局刷新到当前状态（不写任何一个顶点）。
    /// </summary>
    private void EnsureTreeForQuery(Vector2 size, float inheritedScale)
    {
        lock (FrameworkSync.Gate)
        {
            // 与 ComposeContent 的顺序保持一致：OnComposing → PrepareViews →
            // 自身矩形 → RunLayoutIfDirty → 子容器递归。
            _pendingOffsetScale = inheritedScale;
            _selfViewLayoutSize = size;

            OnComposing(size, LayoutScale);

            // 强制重新同步一次 widget 参数：DynamicValue 的 lambda 可能在两次
            // Compose 之间变化而不会触发 OnChange。查询用固定帧号，
            // 与渲染帧（>=0）不冲突。
            PrepareViews(int.MinValue, size, force: true);

            float selfScale = LayoutScale;
            _selfView.ContentScale = selfScale;
            _selfView.Rect = new UIRect(Vector2.Zero, size * selfScale);

            RunLayoutIfDirty();

            foreach (var view in _ordered)
            {
                if (view.Widget is UIContainer child && view.Visible)
                    child.EnsureTreeForQuery(view.LayoutSize, LayoutScale);
            }
        }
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
        lock (FrameworkSync.Gate)
            ApplyFocusDiffCore();
    }

    private void ApplyFocusDiffCore()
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
        lock (FrameworkSync.Gate)
        {
            ClearChildren();
            base.Dispose();
        }
    }
}
