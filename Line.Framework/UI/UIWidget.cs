using System.Numerics;
using Line.Framework.IO;
using Line.Framework.Types;

namespace Line.Framework.UI;

/// <summary>
/// 控件（新体系）。
/// <para>
/// <b>本类没有 <c>Children</c>。</b>子节点只属于 <see cref="UIContainer"/> ——
/// 旧体系把 <c>Children</c> 挂在 <c>UINode</c> 上，于是任何控件都能塞子节点，
/// 而渲染路径又只认特定几种控件，结果是“塞进去了但不显示”这类沉默故障。
/// </para>
/// <para>
/// <b>本类没有绝对坐标。</b><see cref="Position"/> / <see cref="Size"/> 只是
/// “交给布局管线的原始参数”，真正的矩形由父容器写进 <see cref="UIView"/>。
/// 控件在屏幕上出现在哪、被谁画，对控件自身都是不可见的。
/// </para>
/// <para>
/// <b>本类没有绘制逻辑。</b>控件只实现 <see cref="BuildContent"/>，产出
/// “局部空间（左上原点、尺寸等于传入 size）、未乘祖先透明度”的顶点。
/// 锚点、旋转、平移、透明度累乘、裁剪全部由 view 在每帧完成 ——
/// 这样滚动与淡入淡出都不会让内容缓存失效。
/// </para>
/// </summary>
public abstract class UIWidget : IDisposable
{
    private string _name;

    /// <summary>名称（查找 / 调试用，不参与布局）。</summary>
    public string Name
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _name;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _name = value;
        }
    }

    /// <summary>
    /// 本控件的内容是否支持「按缩放重画」。
    /// <para>
    /// <b>几何永远会被正确缩放</b>（容器把缩放折进 view 的 <c>Rect</c>），
    /// 本属性只决定<b>内容</b>怎么处理：
    /// </para>
    /// <list type="bullet">
    /// <item><b><c>true</c></b>：<see cref="BuildContent"/> 收到的是缩放后的尺寸，
    ///       且 <see cref="RenderScale"/> 有效 —— 控件应当据此重新生成内容
    ///       （<c>UIText</c> 放大字号后重新光栅化，放大后依然清晰）。</item>
    /// <item><b><c>false</c></b>：内容按 <see cref="RenderScale"/> = 1 构建，
    ///       绘制时<b>被整体拉伸</b>到目标尺寸。位图类内容属于这一类 —— 拉伸会糊，
    ///       但成本更低。</item>
    /// </list>
    /// <para>
    /// 容器恒为 <c>false</c>：它自己不画“图形”，几何缩放由父容器折进
    /// <c>Rect</c> 完成，与内容无关。
    /// </para>
    /// </summary>
    public abstract bool CanScale { get; }

    /// <summary>
    /// 构建内容时使用的缩放倍数。
    /// <para>
    /// view 在调用 <see cref="BuildContent"/> 前写入、调用后复位为 1。
    /// 可缩放控件应当把它乘进“构建尺寸”里（例如 <c>UIText</c> 用它放大字号），
    /// 这样重画出来的内容本身就是缩放后的尺寸。
    /// </para>
    /// <para>
    /// <b>公开可写是刻意的</b>：容器型控件（<see cref="UIContainer"/> 的派生类）
    /// 需要在自己的 <c>OnComposing</c> 里按同一倍数度量内部子控件，
    /// 否则「子控件按 S 绘制、父控件按 1 计算位置」，坐标必然错位。
    /// 普通控件不要自己改它。
    /// </para>
    /// </summary>
    private float _renderScale = 1f;

    public float RenderScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _renderScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _renderScale = value;
        }
    }

    #region 布局参数

    private DynamicValue<Coord2> _position = new(new Coord2());
    private DynamicValue<Coord2> _size = new(new Coord2());
    private DynamicValue<Vector2> _origin = new(Vector2.Zero);
    private DynamicValue<bool> _visible = new(true, false);

    /// <summary>
    /// 位置：<c>offset</c> 是绝对值，<c>scale</c> 是“父容器尺寸的百分比”。
    /// <para>百分比只能由容器解析（只有它知道自己的尺寸），所以这里存的是原始参数。</para>
    /// </summary>
    public DynamicValue<Coord2> Position
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _position;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(_position, value))
                    return;
                _position.OnChange -= HandlePositionChanged;
                _position = value ?? new(new Coord2());
                _position.OnChange += HandlePositionChanged;
                NotifyLayoutChanged();
            }
        }
    }

    /// <summary>大小：语义同 <see cref="Position"/>（<c>scale</c> 为父容器尺寸的百分比）。</summary>
    public DynamicValue<Coord2> Size
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _size;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(_size, value))
                    return;
                _size.OnChange -= HandleSizeChanged;
                _size = value ?? new(new Coord2());
                _size.OnChange += HandleSizeChanged;
                NotifyLayoutChanged();
            }
        }
    }

    /// <summary>
    /// 是否可见。
    /// <para>不可见时既不绘制也不参与命中；占位与否由容器的筛选项决定。</para>
    /// </summary>
    public DynamicValue<bool> Visible
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _visible;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(_visible, value))
                    return;
                _visible.OnChange -= HandleVisibleChanged;
                _visible = value ?? new(true, false);
                _visible.OnChange += HandleVisibleChanged;
                NotifyLayoutChanged();
            }
        }
    }

    /// <summary>
    /// 锚点（0..1），<b>只是旋转支点</b>（对应 WPF 的 <c>RenderTransformOrigin</c>）。
    /// <para>不影响布局结果，改它不会让容器重跑布局。</para>
    /// </summary>
    private DynamicValue<Vector2> _anchor = new(Vector2.Zero);

    public DynamicValue<Vector2> Anchor
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _anchor;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _anchor = value;
        }
    }

    /// <summary>
    /// 原点的对齐方式（0..1）：<see cref="Position"/> 指向<b>自身矩形里这一点</b>。
    /// <para>
    /// <c>(0,0)</c>（默认）表示 Position 就是左上角；<c>(0.5,0.5)</c> 表示 Position 是中心，
    /// 于是「Position = 父中心、Origin = 0.5」就是居中。
    /// </para>
    /// <para>
    /// <b>只作用于“忠于原位”的默认解析</b>（<see cref="UIView.ResetRect"/>）。
    /// 布局项直接写 <c>Rect</c>，不读本属性 —— 否则每个布局项都得为不同 Origin 的项补偏移。
    /// </para>
    /// </summary>
    public DynamicValue<Vector2> Origin
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _origin;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(_origin, value))
                    return;
                _origin.OnChange -= HandleOriginChanged;
                _origin = value ?? new(Vector2.Zero);
                _origin.OnChange += HandleOriginChanged;
                NotifyLayoutChanged();
            }
        }
    }

    /// <summary>旋转角（度，顺时针为正）。只影响变换与命中，不影响布局。</summary>
    private DynamicValue<float> _rotation = 0;

    public DynamicValue<float> Rotation
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _rotation;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _rotation = value;
        }
    }

    /// <summary>自身不透明度。沿祖先链累乘后写入顶点色 alpha，由 view 负责。</summary>
    private DynamicValue<float> _opacity = 1;

    public DynamicValue<float> Opacity
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _opacity;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _opacity = value;
        }
    }

    /// <summary>命中模式（叶子默认自身与子项都可命中）。</summary>
    private TouchMode _touchMode = TouchMode.All;

    public TouchMode TouchMode
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _touchMode;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _touchMode = value;
        }
    }

    /// <summary>
    /// 布局参数（位置 / 大小 / 原点 / 可见性）发生变化。
    /// <para>
    /// 容器订阅它来置 <c>LayoutDirty</c>。锚点、旋转、不透明度刻意<b>不</b>触发：
    /// 它们只是每帧的变换参数，置脏会让滚动/淡入把整棵子树重排一遍。
    /// </para>
    /// </summary>
    private Action<UIWidget> layoutParametersChanged;

    public event Action<UIWidget> LayoutParametersChanged
    {
        add
        {
            lock (FrameworkSync.Gate)
                layoutParametersChanged += value;
        }
        remove
        {
            lock (FrameworkSync.Gate)
                layoutParametersChanged -= value;
        }
    }

    private void HandlePositionChanged(Coord2 value) => NotifyLayoutChanged();

    private void HandleSizeChanged(Coord2 value) => NotifyLayoutChanged();

    private void HandleOriginChanged(Vector2 value) => NotifyLayoutChanged();

    private void HandleVisibleChanged(bool value) => NotifyLayoutChanged();

    /// <summary>手动通知布局参数已变化。</summary>
    protected void NotifyLayoutChanged()
    {
        lock (FrameworkSync.Gate)
            layoutParametersChanged?.Invoke(this);
    }

    #endregion

    #region 命中

    /// <summary>
    /// 局部坐标下的形状判定：<paramref name="local"/> 是否落在本控件身上。
    /// <para>
    /// <b>参数是局部坐标</b>（原点在自己左上角，范围 <c>0..size</c>）——
    /// 控件不知道自己的绝对矩形、旋转、裁剪，那些都由 view 负责。
    /// </para>
    /// <para>
    /// 默认实现是「整个矩形」，与 <see cref="UIRect.Contains"/> 的半开区间一致。
    /// 覆写时（圆形、圆角、细长线条…）建议<b>先</b>用矩形做一次快速否决。
    /// </para>
    /// <para>
    /// 它只回答「几何上打没打中」，<b>不</b>回答「能不能吃掉这次点击」——
    /// 后者由 <see cref="TouchMode"/> 决定。
    /// </para>
    /// </summary>
    /// <param name="local">局部坐标</param>
    /// <param name="size">本控件当前尺寸（与 <see cref="BuildContent"/> 收到的一致）</param>
    protected internal virtual bool HitTest(Vector2 local, Vector2 size) =>
        local.X >= 0f && local.Y >= 0f && local.X < size.X && local.Y < size.Y;

    /// <summary>
    /// 把本控件的<b>局部坐标</b>换算成 UI 全局（屏幕）坐标（<see cref="IsTopmostAt"/> 要的就是这种）。
    /// <para>
    /// <c>UIMouseHandler</c>/<c>UITouchHandler</c> 给到控件的事件坐标是<b>局部</b>的，
    /// 而命中测试要的是全局坐标 —— 两者之间就用这个换算。
    /// </para>
    /// </summary>
    public Vector2 LocalToScreen(Vector2 local)
    {
        lock (FrameworkSync.Gate)
        {
            var view = ParentContainer?.FindView(this);
            return view != null ? Vector2.Transform(local, view.Matrix) : local;
        }
    }

    /// <summary>
    /// 用<b>本控件局部坐标</b>判「这个点处最上层的命中控件是不是自己」。
    /// <para>
    /// 局部 → 全局的换算和命中测试在<b>同一把锁</b>里完成：分两次加锁的话，
    /// 渲染线程可能正好在两次之间重建布局（控件挪了位置），两次读到的矩阵/矩形就不是同一版。
    /// </para>
    /// <para>只用已有布局快照，不触发布局重建；要拿 <see cref="FrameworkSync.Gate"/>（与
    /// <see cref="IsTopmostAt"/> 相同）。</para>
    /// </summary>
    public bool IsTopmostAtLocal(Vector2 localPoint)
    {
        lock (FrameworkSync.Gate)
        {
            var parent = ParentContainer;
            if (parent == null)
                return false;

            var view = parent.FindView(this);
            Vector2 screen = view != null ? Vector2.Transform(localPoint, view.Matrix) : localPoint;

            var root = parent.FocusRoot ?? parent;
            var hit = root.HitTestSnapshot(screen, out _);
            if (hit == null)
                return false;

            for (UIWidget w = hit; w != null; w = w.ParentContainer)
            {
                if (ReferenceEquals(w, this))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 屏幕坐标处的<b>最上层命中控件是不是自己</b>（被别的控件盖住时为 false）。
    /// <para>
    /// <see cref="HitTestLocal"/> 只回答「点在不在我的矩形里」，不看遮挡 ——
    /// 事件驱动的控件（按钮、输入框）如果只判它，被上层控件盖住时照样会响应点击。
    /// 这里走容器的命中测试（逆层次顺序 → 最上层优先），跟焦点系统同一套规则。
    /// </para>
    /// <para>
    /// 只用已有布局快照（<see cref="UIContainer.HitTestSnapshot"/>），<b>不触发布局重建</b>，
    /// 可以在输入回调线程上调用。
    /// </para>
    /// <para>
    /// <b>关于阻塞</b>：读 UI 状态要拿 <see cref="FrameworkSync.Gate"/>（和原来的
    /// <c>HitTestLocal</c> 一样）—— 渲染线程正在 Compose 时会短暂持有它。
    /// 这里能保证的是「不再由输入线程自己触发一次完整布局重建（含 OnComposing / 字体加载）」，
    /// 而不是「完全不等待渲染线程」；后者是这把全局锁的固有代价。
    /// </para>
    /// </summary>
    public bool IsTopmostAt(Vector2 screenPoint)
    {
        lock (FrameworkSync.Gate)
        {
            var parent = ParentContainer;
            if (parent == null)
                return false;

            var root = parent.FocusRoot ?? parent;
            var hit = root.HitTestSnapshot(screenPoint, out _);
            if (hit == null)
                return false;

            // 命中的是自己，或者是自己的子树里的控件 → 自己确实在最上层
            for (UIWidget w = hit; w != null; w = w.ParentContainer)
            {
                if (ReferenceEquals(w, this))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 用<b>本控件局部坐标</b>做命中判定。
    /// <para>输入处理器已经把坐标反解到局部空间时用这个，不要再绕回屏幕坐标。</para>
    /// </summary>
    public bool HitTestLocal(Vector2 local)
    {
        lock (FrameworkSync.Gate)
        {
            var view = ParentContainer?.FindView(this);
            return view != null && HitTest(local, view.HitRect.Size);
        }
    }

    #endregion

    #region 内容与脏标记

    /// <summary>
    /// 「该重画了没」的廉价轮询钩子（给「内容不变就不重画子树」的容器用，例如
    /// <c>FilterContainer</c> / <c>ShaderContainer</c>）：派生类在这里检查<b>异步源</b>
    /// （例如视频帧版本）有没有变，变了就 <see cref="InvalidateContent"/>。
    /// <para>
    /// 为什么需要它：这类容器判断「子树要不要重画」用的是子项的
    /// <see cref="ContentVersion"/>，可异步内容的变化发生在<b>子项自己的 OnComposing</b> 里 ——
    /// 而 OnComposing 只有在容器决定重画、去 Compose 子项时才会跑，于是成了死循环：
    /// 内容不变 → 不 Compose → 子项发现不了新帧 → 内容永远不变。
    /// 容器在判定前调这个钩子，把「轮询异步源」这一步挪到判定之前。
    /// </para>
    /// <para>不触发布局、不写顶点，可以在渲染线程上每帧调。</para>
    /// </summary>
    protected internal virtual void PollContentDirty() { }

    /// <summary>
    /// 内容版本号。任何使“已缓存顶点”失效的自身变化都应 +1
    /// （文本改了、颜色变了、进度值变了…）。
    /// </summary>
    private long _contentVersion;

    public long ContentVersion
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _contentVersion;
        }
    }

    /// <summary>
    /// “缓存不可信”标志。容器在改动了 view 尺寸、或控件被复用等外部原因时置位，
    /// view 在构建前读取并复位。
    /// <para>
    /// <b>语义不是“立刻重建”</b>：view 在同一帧内清标志并重建。
    /// </para>
    /// </summary>
    private bool _refresh;

    public bool Refresh
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _refresh;
        }
        protected internal set
        {
            lock (FrameworkSync.Gate)
                _refresh = value;
        }
    }

    private bool _contentIncomplete;

    /// <summary>
    /// 本次 <see cref="BuildContent"/> 是否“还没准备好”（字体未就绪、纹理未上传…）。
    /// <para>
    /// 置位的效果是<b>不缓存这一帧的结果</b>，下一帧重新构建。
    /// 必须这么做：否则一次“字体还没加载”的空构建会被永久缓存下来，
    /// 表现为“文字永远不显示，直到别的原因让它重建一次”。
    /// </para>
    /// </summary>
    protected bool ContentIncomplete
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _contentIncomplete;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _contentIncomplete = value;
        }
    }

    /// <summary>让内容缓存失效（版本号 +1）。</summary>
    protected void InvalidateContent()
    {
        lock (FrameworkSync.Gate)
            _contentVersion++;
    }

    /// <summary>view 在调用 <see cref="BuildContent"/> 前复位本标志。</summary>
    internal void ResetContentIncomplete()
    {
        lock (FrameworkSync.Gate)
            _contentIncomplete = false;
    }

    /// <summary>view 在调用 <see cref="BuildContent"/> 后读取本标志。</summary>
    internal bool IsContentIncomplete
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _contentIncomplete;
        }
    }

    #endregion

    #region 归属与输入

    /// <summary>所属容器（渲染归属）；为 <c>null</c> 表示尚未挂载。</summary>
    private UIContainer _parentContainer;

    public UIContainer ParentContainer
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _parentContainer;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                _parentContainer = value;
        }
    }

    /// <summary>
    /// 从所属容器的 <see cref="UIContainer.Context"/> 取环境能力（例如
    /// <see cref="Line.Framework.Resource.IResourceProvider"/> 资源管理器）。
    /// <para>
    /// 取不到时不抛异常：只记一次警告（每种能力全局一次），返回 <c>false</c>。
    /// 控件应据此选择行为 —— 通常是置 <c>ContentIncomplete</c> 并这一帧不渲染，
    /// 等 Context 之后补上就自动恢复。
    /// </para>
    /// </summary>
    protected bool TryGetContextCapability<T>(out T value) =>
        ContextCapabilities.TryGet(ParentContainer?.Context, out value, Name ?? GetType().Name);

    /// <summary>子输入管理器：读全局输入，给局部坐标。</summary>
    public UIWidgetInput Input { get; init; }

    /// <summary>挂载到容器后触发（此时 <see cref="ParentContainer"/> 已就绪）。</summary>
    protected internal virtual void OnAttached() { }

    /// <summary>从容器摘下后触发。</summary>
    protected internal virtual void OnDetached() { }

    /// <summary>
    /// 全局输入管理器被注入 / 清空时触发。
    /// <para>
    /// 需要订阅键鼠事件的控件（例如输入框）在这里订阅与退订，
    /// 而不是在构造期硬取 —— 构造时通常还不知道自己被挂在哪个根下面。
    /// </para>
    /// </summary>
    protected internal virtual void OnInputRootChanged(IInputRoot root) { }

    #endregion

    protected UIWidget()
    {
        _position.OnChange += HandlePositionChanged;
        _size.OnChange += HandleSizeChanged;
        _origin.OnChange += HandleOriginChanged;
        _visible.OnChange += HandleVisibleChanged;
        Input = new UIWidgetInput(this);
    }

    /// <summary>
    /// 产出本控件的内容（局部空间）。
    /// <para>
    /// 约定：
    /// <list type="bullet">
    /// <item>坐标原点在控件左上角，范围 <c>0..size</c>；</item>
    /// <item>顶点色 alpha 只含控件自身不透明度，<b>不要</b>乘祖先透明度；</item>
    /// <item>不要读 <c>Position</c> 或任何“屏幕上的大小”，用 <paramref name="size"/>；</item>
    /// <item>不要自己处理裁剪；超出边界是常态，由容器的裁剪负责；</item>
    /// <item>资源没就绪时置 <see cref="ContentIncomplete"/>，不要提交半成品。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 按 <c>IResourceSet</c> <b>分组连续</b>写出：交错写会让渲染器切出 A/B/A 三批，
    /// 完全失去合批收益。
    /// </para>
    /// </summary>
    protected internal abstract void BuildContent(IVertexWriter writer, Vector2 size);

    #region 焦点

    /// <summary>被“位置焦点”命中（光标 / 触摸点）。</summary>
    /// <param name="positions">本次命中的 UI 空间坐标，可能多于一个（多点触摸）</param>
    public virtual void WhenFocus(Vector2[] positions) { }

    /// <summary>被“常焦点”命中（持久焦点名单）。</summary>
    public virtual void WhenFocus() { }

    /// <summary>
    /// 失去全部焦点（位置焦点与常焦点都不再包含本控件）。
    /// <para>只会在<b>并集</b>意义上的失去时触发一次。</para>
    /// </summary>
    public virtual void WhenFocusLost() { }

    #endregion

    /// <summary>从所属容器摘下并释放。</summary>
    public virtual void Dispose()
    {
        lock (FrameworkSync.Gate)
        {
            ParentContainer?.RemoveChild(this);

            // 最后一步：告诉 GC 不必再走终结器。
            // 本类型目前没有终结器，这一行是「Dispose 收尾」的标准姿势 ——
            // 派生类一旦加上 ~Foo()，忘记调它就会让对象多活一轮 GC 并重复释放。
            GC.SuppressFinalize(this);
        }
    }
}
