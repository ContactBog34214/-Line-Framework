using System.Numerics;
using Line.Framework.Default.IO.Input;
using Line.Framework.Default.Types;
using Line.Framework.IO;
using Line.Framework.Resource;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.UI.Text;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 多行文本输入框：<b>容器</b>，子项按绘制顺序挂三层。
/// <code>
/// UIInput (UIContainer, 自带 UIClipItem)
/// |-- _selection  UIBox   选区底纹
/// |-- _text       UIText  正文 / 提示
/// `-- _caretBox   UIBox   光标
/// </code>
/// <para>
/// <b>为什么是容器而不是在 BuildContent 里按顺序写三段</b>：容器自身的
/// <c>BuildContent</c> 永远画在子项<b>之前</b>，所以“选区在文字下、光标在文字上”
/// 这种夹心顺序用自绘表达不了。拆成子项之后顺序由 <c>Children</c> 决定。
/// </para>
/// <para>
/// <b>代价</b>：几何状态从一份变成了多份槽位。所以三者统一由
/// <see cref="OnComposing"/> 从同一组（<see cref="_caretIndex"/> / <see cref="_anchor"/> /
/// <see cref="Offset"/>）推导，不允许各自为政。
/// </para>
/// <para>
/// <b>手势</b>：按下到抬起位移小于 <see cref="ClickSlop"/> 视为点击
/// （聚焦 + 落光标）；未聚焦时的拖动平移视图，松开后按速度做惯性减速；
/// 已聚焦时鼠标拖动直接拖选，触摸则要长按 <see cref="LongPressMilliseconds"/>
/// 后才进入拖选，否则同样拖动视图。
/// </para>
/// </summary>
public class UIInput : UIContainer
{
    private readonly UIBox _selection;
    private readonly UIText _text;
    private readonly UIBox _caretBox;

    /// <summary>
    /// 选区按行拆成多个矩形（一个 UIBox 只能铺一块）。第 0 行恒为
    /// <see cref="_selection"/>，跨行时按需追加、<b>插在文字之前</b>。
    /// </summary>
    private readonly List<UIBox> _selectionRows;

    private readonly List<(Vector2 position, Vector2 size)> _pendingRects = [];

    /// <param name="manager">
    /// 资源管理器（显式覆盖，转交给内部的 <see cref="UIText"/>）；
    /// <c>null</c>（默认）= 从所属容器的 Context 取。
    /// </param>
    public UIInput(ResourceManager manager = null)
    {
        // 三层子项都不参与命中：点击由输入框自己处理（见 OnCursorDown），
        // 让子项吃掉点击只会把事件绕一圈又回来。
        _selection = new UIBox { Name = "Selection", TouchMode = TouchMode.None };
        _text = new UIText(manager)
        {
            Name = "Text",
            TouchMode = TouchMode.None,
            AutoBreakLine = false,

            // 行距必须 1：字形框高度约等于行高，用 0.7 会让相邻行的字形贴在一起，
            // 而选区高度取 min(行高, 行距) 又会比字形矮 30%，视觉上像“文字偏下”。
            LineSpacing = 1f,
            UseOffset = true,
        };
        _caretBox = new UIBox { Name = "Caret", TouchMode = TouchMode.None };

        // 默认配色只能在构造器里设：CursorColor / SelectionColor 是转发给子项的
        // 属性，不能带初始化器 —— 属性初始化器先于构造器体执行，那时子项还是 null。
        _caretBox.color = new RgbaFloat(1f, 1f, 1f, 1f);
        _selection.color = new RgbaFloat(0.3f, 0.6f, 1f, 0.35f);

        _selectionRows = [_selection];

        Children = [_selection, _text, _caretBox];

        // 默认裁剪到自身范围：滚出可视区的文字与光标不该画到框外。
        new UIClipItem(this);

        TouchMode = TouchMode.All;
    }

    #region 外观

    /// <summary>字体回退链。</summary>
    public List<string> FontId
    {
        get => _text.FontId;
        set
        {
            _text.FontId = value;
            Invalidate();
        }
    }

    /// <summary>字号。</summary>
    public float FontSize
    {
        get => _text.FontSize.Value;
        set
        {
            _text.FontSize = value;
            Invalidate();
        }
    }

    /// <summary>
    /// 文本颜色。
    /// <para>
    /// 注意字面量必须带 <c>f</c>：<see cref="RgbaFloat"/> 同时有
    /// <c>(float,float,float,float)</c> 与 <c>(int,int,int,int)</c> 两个构造器，
    /// 整数字面量对 <c>int</c> 是恒等转换、会被优先选中（内部除以 255），
    /// <c>new RgbaFloat(1, 1, 1, 1)</c> 得到的是 alpha 约 0.0039，也就是全透明。
    /// </para>
    /// </summary>
    public RgbaFloat TextColor { get; set; } = new(1f, 1f, 1f, 1f);

    /// <summary>提示文字颜色。</summary>
    public RgbaFloat HintColor { get; set; } = new(0.7f, 0.7f, 0.7f, 0.5f);

    /// <summary>光标颜色。</summary>
    public RgbaFloat CursorColor
    {
        get => _caretBox.color;
        set
        {
            _caretBox.color = value;
            Invalidate();
        }
    }

    /// <summary>选区颜色（同步到所有选区行）。</summary>
    public RgbaFloat SelectionColor
    {
        get => _selection.color;
        set
        {
            _selection.color = value;
            Invalidate();
        }
    }

    /// <summary>光标宽度。</summary>
    public float CursorWidth { get; set; } = 2f;

    /// <summary>文本为空时显示的提示。</summary>
    public string Hint { get; set; } = "Type something...";

    /// <summary>背景色（alpha 为 0 时不画）。</summary>
    public RgbaFloat BackgroundColor { get; set; } = new(0f, 0f, 0f, 0f);

    #endregion

    #region 状态

    private string _textValue = "";

    /// <summary>文本内容。</summary>
    public string Text
    {
        get => _textValue;
        set
        {
            var v = value ?? "";
            if (_textValue == v)
                return;

            _textValue = v;
            ClampCursor();

            // 内容变了，旧的列偏好可能落在不存在的列上。
            _desiredColumnX = -1f;

            ScrollToCaret();
            Invalidate();
        }
    }

    /// <summary>选区（两端已排序，<c>StartPosition &lt;= EndPosition</c>）。</summary>
    public record Cursor(int StartPosition, int EndPosition);

    /// <summary>选区锚点：按下鼠标、或开始按住 Shift 时的固定端。</summary>
    private int _anchor;

    /// <summary>
    /// 活动端（也就是光标位置）。选区 = <c>[min(_anchor,_caretIndex), max(...))</c>。
    /// <para>
    /// 用 anchor/caret 而不是“排序后的两端 + 一个猜测活动端的布尔”：
    /// 后者在选区方向反转时必须靠比较大小推断活动端，一旦条件写错
    /// （例如 Shift+Left 从行首继续往左），选区就会跳变。
    /// </para>
    /// </summary>
    private int _caretIndex;

    /// <summary>光标与选区（写入时自动钳到合法范围）。</summary>
    public Cursor InputPosition
    {
        get => new(Math.Min(_anchor, _caretIndex), Math.Max(_anchor, _caretIndex));
        set
        {
            _anchor = TextGrapheme.Snap(_textValue, value.StartPosition);
            _caretIndex = TextGrapheme.Snap(_textValue, value.EndPosition);
            ScrollToCaret();
            Invalidate();
        }
    }

    /// <summary>活动端是否在选区右侧（只读，由两端决定）。</summary>
    public bool IsLeftMain => _caretIndex >= _anchor;

    /// <summary>是否允许 Ctrl+V 粘贴。</summary>
    public bool AllowPaste { get; set; } = true;

    /// <summary>是否允许 Ctrl+C / Ctrl+X 复制与剪切。</summary>
    public bool AllowCopy { get; set; } = true;

    /// <summary>是否允许回车换行。</summary>
    public bool LineBreaks { get; set; } = true;

    /// <summary>禁用时不响应输入。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 单行输入（<see cref="LineBreaks"/> = false）时按下回车的回调（例如「提交」）。
    /// 多行模式下回车是换行，不会触发它。
    /// </summary>
    public event EventHandler<UIInput> WhenSubmit;

    // 横向 / 纵向滚动各自带惯性；读取时按真实经过时间推进。
    private readonly InertialValue _offsetX = new() { Friction = 6.0 };
    private readonly InertialValue _offsetY = new() { Friction = 6.0 };

    /// <summary>
    /// 滚动偏移。读取时惯性会先推进到当前时刻。
    /// <para>赋值会立即落到目标位置并停止该方向的惯性（用于 <c>ScrollToCaret</c> 等）。</para>
    /// </summary>
    public Vector2 Offset
    {
        get => new((float)_offsetX.Value, (float)_offsetY.Value);
        set
        {
            _offsetX.Velocity = 0.0;
            _offsetY.Velocity = 0.0;
            _offsetX.Value = value.X;
            _offsetY.Value = value.Y;
        }
    }

    /// <summary>滚轮滚动速率（一格滚轮对应的总位移，像素）。</summary>
    public float ScrollRate { get; set; } = 40f;

    /// <summary>是否允许滚轮滚动。</summary>
    public bool CanScrollByCursor { get; set; } = true;

    /// <summary>当前获得焦点的输入框（宿主据此开关文本输入）。</summary>
    public static UIInput FocusedInput { get; private set; }

    /// <summary>是否获得焦点。</summary>
    public bool Focused => ReferenceEquals(FocusedInput, this);

    /// <summary>让内容重建（供上层做光标闪烁）。</summary>
    public void Invalidate() => InvalidateContent();

    /// <summary>
    /// 文本内容在控件局部空间的绘制原点。
    /// <para>
    /// <b>唯一真相</b>：选区、文字、光标、命中判定全部由它推导。
    /// 任何一处单独加偏移，都会立刻表现为“选区和文字错位”。
    /// </para>
    /// <para>
    /// Y 上额外加 <see cref="_textShiftY"/>：<c>UIText</c> 把基线定在字体的
    /// <c>ascender</c>，而 CJK 字形的实际顶端会超出那条线（<c>BearingY</c> 比声明的
    /// ascent 更高），于是首行字形跑到 <c>y &lt; 0</c>。输入框自带裁剪，
    /// 超出部分会被切掉 —— 看起来就是“文字被削了顶”。
    /// 这个位移量按实际字形度量算，不是拍脑袋的 padding。
    /// </para>
    /// </summary>
    private Vector2 TextOrigin
    {
        get
        {
            var offset = Offset;

            // 亚像素滚动会让字形每帧落在不同的子像素位置，纹理被反复重采样，
            // 密集笔画（例如“第”）会表现为抖动 / 闪烁。
            // 把文本原点的显示空间坐标吸到整像素：行内相对位置不变，
            // 所以不会出现逐字跳动，只是整层以 1px 步进移动。
            return new Vector2(MathF.Round(-offset.X), MathF.Round(_textShiftY - offset.Y));
        }
    }

    /// <summary>
    /// 把首行字形顶端推到 <c>y = 0</c> 所需的竖直位移（通常为 0 或小正数）。
    /// <para>随文本/字号变化，在 <see cref="OnComposing"/> 里按需重算。</para>
    /// </summary>
    private float _textShiftY;

    private string _shiftCacheText;
    private float _shiftCacheFontSize = float.NaN;
    private float _shiftCacheScale = float.NaN;

    private void UpdateTextShift()
    {
        // 只在文本 / 字号 / 缩放变化时重算（要建字形纹理，别每帧来一次）。
        // 缩放也算 —— 度量结果全部随它变化。
        if (
            ReferenceEquals(_shiftCacheText, _textValue)
            && _shiftCacheFontSize == FontSize
            && _shiftCacheScale == _text.RenderScale
        )
            return;

        _shiftCacheText = _textValue;
        _shiftCacheFontSize = FontSize;
        _shiftCacheScale = _text.RenderScale;

        string firstLine = FirstLine(_textValue);
        float overshoot = _text.GetAscentOvershoot(firstLine);
        float ascender = _text.GetAscender();

        // overshoot 是“字形高出基线多少”，ascender 是“基线离框顶多少”。
        // 超出量 = overshoot - ascender；为负说明字形本来就在框内，不用动。
        float shift = overshoot - ascender;

        // 夹一下：极端字体不该把整段文字推出框外。
        _textShiftY = Math.Clamp(shift, 0f, MathF.Max(0f, _text.GetLineBoxHeight()));
    }

    private static string FirstLine(string s)
    {
        if (string.IsNullOrEmpty(s))
            return s ?? "";

        int nl = s.IndexOf('\n');
        return nl < 0 ? s : s[..nl];
    }

    private (int start, int end) Selection =>
        (Math.Min(_anchor, _caretIndex), Math.Max(_anchor, _caretIndex));

    private bool HasSelection => _anchor != _caretIndex;

    #endregion

    #region 滚动限位

    private Vector2 _contentSizeCache;
    private string _contentCacheText;
    private float _contentCacheFontSize = float.NaN;
    private float _contentCacheScale = float.NaN;

    /// <summary>
    /// 文本内容的完整尺寸（不夹到可视区，<b>显示空间</b>）。
    /// <para>
    /// 缓存键是 <c>(Text, FontSize, RenderScale)</c>：度量要遍历字符取字体度量，
    /// 每帧算一次在 1kHz 下会成为可观开销。文本用引用比较 ——
    /// <see cref="Text"/> 的 setter 只在值真的变化时才换实例。
    /// </para>
    /// <para>
    /// <b>必须带 RenderScale</b>：尺寸是随缩放变化的（字号跟着放大），
    /// 漏了它会导致缩放变化后滚动范围仍按旧倍数算。
    /// </para>
    /// </summary>
    private Vector2 ContentSize()
    {
        if (
            ReferenceEquals(_contentCacheText, _textValue)
            && _contentCacheFontSize == FontSize
            && _contentCacheScale == _text.RenderScale
        )
            return _contentSizeCache;

        // 字体没就绪时度量恒为 0，不能把这份假结果缓存下来。
        if (!_text.HasUsableFont)
            return Vector2.Zero;

        _contentCacheText = _textValue;
        _contentCacheFontSize = FontSize;
        _contentCacheScale = _text.RenderScale;
        _contentSizeCache = _text.GetTextSize(_textValue);
        return _contentSizeCache;
    }

    /// <summary>
    /// 把 <see cref="Offset"/> 夹进合法范围。
    /// <para>
    /// 规则：左上到 0 就到头（内容不会露出容器左上方的空白）；
    /// 右下最多滚到「内容末尾对齐容器右下角」。
    /// 内容比可视区小时两轴都只能停在 0 —— 否则能把一行短文本拖出视野。
    /// </para>
    /// <para>
    /// X 方向额外留 <see cref="CursorWidth"/>：光标画在插入点左边缘往右，
    /// 不留这一条的话「光标停在行尾」时会有一半被裁掉。
    /// </para>
    /// </summary>
    /// <summary>
    /// 光标在<b>显示空间</b>的宽度（= <see cref="CursorWidth"/> × 累积缩放）。
    /// <para>
    /// 这个类里有三种空间：布局空间（SetSlot 写的东西）、显示空间（所有
    /// <c>_text.Get…()</c> 度量与 <c>view.Rect</c>）、UI/屏幕空间（指针）。
    /// <b>同一个量只能用同一套</b> —— 之前光标宽度一半按显示空间用（裁剪余量、
    /// 滚动限位），一半按 UI 空间写（SetSlot），于是 Scale≠1 时彼此差一个倍数。
    /// </para>
    /// </summary>
    private float CaretDisplayWidth => CursorWidth * MathF.Max(_text.RenderScale, 0.01f);

    private void ClampOffset()
    {
        var view = ParentContainer?.FindView(this);
        if (view == null)
            return;

        var viewSize = view.Rect.Size;
        if (viewSize.X <= 0 || viewSize.Y <= 0)
            return;

        var content = ContentSize();

        float maxX = MathF.Max(0f, content.X - viewSize.X + CaretDisplayWidth);
        float maxY = MathF.Max(0f, content.Y - viewSize.Y);

        // 把范围交给惯性值本身：越界会被夹住，朝外的速度清零，
        // 反向惯性不受影响（不会因为撞到一边把整段滑动都停掉）。
        _offsetX.MinValue = 0;
        _offsetY.MinValue = 0;
        _offsetX.MaxValue = maxX;
        _offsetY.MaxValue = maxY;
    }

    /// <summary>内容是否还有可滚动的空间（供上层做滚动条 / 阴影提示）。</summary>
    public bool CanScroll(bool horizontal)
    {
        var view = ParentContainer?.FindView(this);
        if (view == null)
            return false;

        var viewSize = view.Rect.Size;
        var content = ContentSize();

        return horizontal
            ? content.X - viewSize.X + CaretDisplayWidth > 0f
            : content.Y - viewSize.Y > 0f;
    }

    #endregion

    #region 焦点

    /// <inheritdoc/>
    public override void WhenFocus(Vector2[] positions)
    {
        if (!Enabled || Focused)
            return;

        FocusedInput = this;
        Invalidate();
    }

    /// <inheritdoc/>
    public override void WhenFocusLost()
    {
        if (!Focused)
            return;

        FocusedInput = null;
        _pressing = false;
        _dragMode = DragMode.None;
        StopInertia();
        Invalidate();
    }

    #endregion

    #region 输入订阅

    private IInputRoot _root;
    private bool _uiInputReady;
    private bool _pressing;

    /// <summary>当前手势的意图。</summary>
    private enum DragMode
    {
        /// <summary>没有按下。</summary>
        None,

        /// <summary>已按下，但还不足以判定点击 / 拖动 / 长按拖选。</summary>
        Pending,

        /// <summary>拖动视图（滚动内容）。</summary>
        Pan,

        /// <summary>拖动选区。</summary>
        Select,
    }

    /// <summary>按下到抬起的总位移小于此值（UI 像素）视为点击。</summary>
    public float ClickSlop { get; set; } = 6f;

    /// <summary>触摸长按多久后拖动进入拖选（毫秒）。</summary>
    public double LongPressMilliseconds { get; set; } = 450;

    /// <summary>长按判定允许的最大位移（UI 像素），超过则改为拖动视图。</summary>
    public float LongPressSlop { get; set; } = 10f;

    /// <summary>惯性滚动的速度衰减系数（每秒的指数衰减率，越大停得越快）。</summary>
    public float PanFriction
    {
        get => (float)_offsetX.Friction;
        set
        {
            _offsetX.Friction = value;
            _offsetY.Friction = value;
        }
    }

    private DragMode _dragMode;
    private Vector2 _downScreen;
    private Vector2 _lastDragPoint;
    private long _downTimestamp;
    private long _lastMoveTimestamp;
    private float _gestureMove;
    private bool _gestureWasFocused;
    private bool _gestureIsTouch;

    /// <summary>本次手势是否还有机会升级为触摸长按拖选（移动过大即取消）。</summary>
    private bool _longPressPossible;

    /// <summary>拖动过程中的实时速度估计，松手时交给 <see cref="InertialValue"/>。</summary>
    private Vector2 _panVelocity;

    private static long NowTicks => System.Diagnostics.Stopwatch.GetTimestamp();

    private static float ElapsedMs(long since) =>
        (NowTicks - since) * 1000f / System.Diagnostics.Stopwatch.Frequency;

    /// <inheritdoc/>
    protected override void OnInputRootChanged(IInputRoot root)
    {
        // 旧门面只保留“读状态 / 剪贴板”的用途；事件改由本级 UI 输入管理器提供。
        _root = root;
        EnsureUIManager();
    }

    /// <summary>
    /// 控件自己的输入管理器 + 处理器。
    /// <para>
    /// 输入框的几何计算以<b>UI 空间坐标</b>为前提（见 <see cref="ToLocal"/>），
    /// 所以这里挂的是普通设备处理器，不做局部坐标映射；
    /// 需要局部坐标的控件可以改挂 <c>UIMouseHandler</c>。
    /// </para>
    /// </summary>
    private void EnsureUIManager()
    {
        if (_uiInputReady)
            return;

        _uiInputReady = true;

        var ui = Input.GetOrCreateUIManager();

        var mouse = new MouseHandler();
        ui.Manager.RegisterHandler(mouse);
        mouse.CursorDown += OnCursorDown;
        mouse.CursorUp += OnCursorUp;
        mouse.CursorMove += OnCursorMove;
        mouse.MouseWheel += OnWheel;

        var keyboard = new KeyboardHandler();
        ui.Manager.RegisterHandler(keyboard);
        keyboard.KeyDown += OnKeyDown;
        keyboard.TextInput += OnTextInput;

        var touch = new TouchHandler();
        ui.Manager.RegisterHandler(touch);
        touch.CursorDown += OnCursorDown;
        touch.CursorUp += OnCursorUp;
        touch.CursorMove += OnCursorMove;
    }

    /// <summary>
    /// 全局输入管理器。
    /// <para>
    /// 优先用注入的那个；万一 <see cref="OnInputRootChanged"/> 还没被调用
    /// （挂载顺序问题），退回 <see cref="UIWidget.Input"/> 上注入的值，避免整个控件哑掉。
    /// </para>
    /// </summary>
    private IInputRoot RootInput => _root ?? Input.Root;

    // 宿主可以只挂部分设备处理器；旧门面在缺处理器时会抛 NSE。
    // UIInput 把「没有这项能力」当成 false，而不是让整个拖拽中断。
    private static bool TryIsMouseButtonDown(IInputRoot root, MouseButton button)
    {
        try
        {
            return root.IsMouseButtonDown(button);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryIsTouchActive(IInputRoot root)
    {
        try
        {
            return root.IsTouchActive;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryIsKeyDown(IInputRoot root, KeyCode key)
    {
        try
        {
            return root.IsKeyDown(key);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryIsPointerTouch(IInputRoot root)
    {
        try
        {
            return root?.IsPointerTouch == true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>当前光标位置（屏幕空间；拿不到输入源时为 <c>null</c>）。</summary>
    private Vector2? CursorPoint
    {
        get
        {
            try
            {
                return RootInput?.CursorPosition;
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }
    }

    private bool HitScreen(Vector2 point) =>
        ParentContainer?.FindView(this)?.HitTestScreen(point) ?? false;

    private Vector2 ToLocal(Vector2 screenPoint)
    {
        var view = ParentContainer?.FindView(this);
        if (view == null)
            return default;

        return Matrix3x2.Invert(view.Matrix, out var inverse)
            ? Vector2.Transform(screenPoint, inverse)
            : default;
    }

    private void OnCursorDown(ICursor cursor)
    {
        // 用事件自带的坐标，而不是 RootInput.CursorPosition：
        // 触摸按下没有前置的 Move 事件，CursorPosition 还停在上一次鼠标位置，
        // 会命中失败（表现为触摸点得到焦点、但点不到控件、拖选也起不来）。
        Vector2 point = cursor?.Position ?? CursorPoint ?? default;

        if (!Enabled || !HitScreen(point))
            return;

        StopInertia();

        _pressing = true;
        _dragMode = DragMode.Pending;
        _desiredColumnX = -1f;

        _downScreen = point;
        _lastDragPoint = point;
        _gestureMove = 0f;
        _gestureWasFocused = Focused;

        // 嵌套窗口内部只收到鼠标事件，但事件本身带有“由触摸转换而来”的标记。
        _gestureIsTouch =
            cursor is not IMouse || (RootInput is { } root && TryIsPointerTouch(root));
        _longPressPossible = _gestureWasFocused && _gestureIsTouch;

        _downTimestamp = NowTicks;
        _lastMoveTimestamp = _downTimestamp;
        _panVelocity = Vector2.Zero;

        // 鼠标在已聚焦状态下的按下就是选区起点，拖动直接扩选；
        // 触摸要先长按，未聚焦时任何拖动都先当视图拖动。
        if (_gestureWasFocused && !_gestureIsTouch)
        {
            _dragMode = DragMode.Select;
            SetCaret(GetIndexOnCur(ToLocal(point)), extend: false);
        }
    }

    private void OnCursorUp(ICursor cursor)
    {
        if (!_pressing)
            return;

        _pressing = false;
        var mode = _dragMode;
        _dragMode = DragMode.None;

        Vector2 point = cursor?.Position ?? _downScreen;

        // 点击 = 按下到抬起的位移在阈值内。聚焦请求由父级在按下时发出，
        // 这里只负责把光标落到点击位置（清掉可能存在的选区）。
        if (mode == DragMode.Pending || (mode == DragMode.Pan && _gestureMove <= ClickSlop))
        {
            SetCaret(GetIndexOnCur(ToLocal(point)), extend: false);
            return;
        }

        if (mode == DragMode.Pan)
            StartInertia();
    }

    private void OnCursorMove(ICursor cursor)
    {
        if (!_pressing || _dragMode == DragMode.None)
            return;

        // 松开事件可能丢（窗口外松开、设备切换…），所以额外校对一次真实按键状态。
        // 只靠 Down/Up 配对时，一次丢失就会让控件永久停在“按下”态。
        // 触摸是独立事件流，不会写入鼠标按键状态 —— 有手指按着同样算拖拽继续，
        // 否则触摸拖选会在第一次移动时被误判为“已经松手”。
        if (
            RootInput is { } im
            && !TryIsMouseButtonDown(im, MouseButton.Left)
            && !TryIsTouchActive(im)
        )
        {
            _pressing = false;
            _dragMode = DragMode.None;
            StopInertia();
            return;
        }

        Vector2 point = cursor?.Position ?? CursorPoint ?? default;
        Vector2 delta = point - _lastDragPoint;
        _lastDragPoint = point;
        _gestureMove = MathF.Max(_gestureMove, Vector2.Distance(point, _downScreen));

        // ---- 手势意图判定 ----
        if (_dragMode == DragMode.Pending)
        {
            // 长按是否成立只看“按下后是否坚持了足够久”：
            // 移动要在达到时长之前就超过容差，才算放弃长按。
            // 先移动后到时长时，第一次移动的步长可能很大（采样间隔），
            // 不能再拿它来否决已经完成的长按。
            bool longPressed =
                _longPressPossible && ElapsedMs(_downTimestamp) >= LongPressMilliseconds;

            if (!longPressed && _gestureMove > LongPressSlop)
                _longPressPossible = false;

            if (longPressed)
            {
                // 触摸长按成功：从长按点开始拖选，本次移动直接扩选。
                _dragMode = DragMode.Select;
                SetCaret(GetIndexOnCur(ToLocal(_downScreen)), extend: false);
            }
            else if (_gestureMove > ClickSlop)
            {
                // 位移超过点击阈值：这是拖动。
                // 已聚焦的鼠标不会走到这里（按下即进入 Select）；
                // 其余情况（未聚焦的任何指针、已聚焦但未长按的触摸）都拖动视图。
                _dragMode = DragMode.Pan;
            }
            else
            {
                return;
            }
        }

        if (_dragMode == DragMode.Select)
        {
            SetCaret(GetIndexOnCur(ToLocal(point)), extend: true);
            return;
        }

        // ---- 拖动视图 ----
        if (delta == Vector2.Zero)
            return;

        // 拖动期间直接改值（速度由手势自己估计，松手才交给惯性）。
        _offsetX.Value -= delta.X;
        _offsetY.Value -= delta.Y;
        ClampOffset();

        long now = NowTicks;
        float seconds = MathF.Max(
            (now - _lastMoveTimestamp) * 1f / System.Diagnostics.Stopwatch.Frequency,
            1e-3f
        );
        _lastMoveTimestamp = now;

        // 速度做指数滑动平均：最后一帧的抖动不应主导整段惯性。
        Vector2 instant = delta / seconds;
        float blend = 1f - MathF.Exp(-18f * seconds);
        _panVelocity = Vector2.Lerp(_panVelocity, instant, Math.Clamp(blend, 0f, 1f));
    }

    /// <summary>松开时若还有速度，把估计速度交给惯性值。</summary>
    private void StartInertia()
    {
        if (!IsFinite(_panVelocity) || _panVelocity.LengthSquared() < 60f * 60f)
        {
            _panVelocity = Vector2.Zero;
            return;
        }

        // 拖动视图时 offset 与指针位移是<b>反向</b>的（上面 -= delta）；
        // 惯性是同一段运动的延续，速度必须用同一个符号，否则松手后
        // 内容会朝拖动的反方向弹回去。
        _offsetX.Velocity = -_panVelocity.X;
        _offsetY.Velocity = -_panVelocity.Y;
    }

    private void StopInertia()
    {
        _panVelocity = Vector2.Zero;
        _offsetX.Stop();
        _offsetY.Stop();
    }

    /// <summary>
    /// 每帧推进惯性（在渲染线程的 OnComposing 里调用）。
    /// <para>
    /// 实际积分发生在 <see cref="InertialValue.Value"/> 的 getter 里，
    /// 时间基准是 Stopwatch，与帧率无关；这里读一次只是为了在当前帧
    /// 就让它推进，后面的 TextOrigin / ClampOffset 拿到的是最新值。
    /// </para>
    /// </summary>
    private void UpdateInertia()
    {
        _ = _offsetX.Value;
        _ = _offsetY.Value;
    }

    private static bool IsFinite(Vector2 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y);

    private void OnWheel(IMouse mouse)
    {
        if (!CanScrollByCursor || !HitScreen(CursorPoint ?? default))
            return;

        var delta = mouse.WheelDelta;

        // 按住 Shift 交换滚动轴：竖滚当横滚、横滚当竖滚。
        // 很多鼠标只有竖直滚轮，这是横向查看长行的唯一手段（与终端 / 浏览器一致）。
        bool swapAxis =
            _root != null
            && (TryIsKeyDown(_root, KeyCode.LShift) || TryIsKeyDown(_root, KeyCode.RShift));

        if (swapAxis)
            delta = new Vector2(delta.Y, delta.X);

        // 滚轮也是惯性驱动：一格滚轮对应的“总位移”是 delta×ScrollRate，
        // 在指数减速下总位移 = v/k，因此冲量取位移 × 摩擦系数。
        // 连续滚轮会在这个速度上继续叠加，形成加速的滑行感。
        double impulse = Math.Max(0.0, PanFriction) * Math.Max(ScrollRate, 0f);
        _offsetX.AddVelocity(delta.X * impulse);
        _offsetY.AddVelocity(-delta.Y * impulse);

        // 滚轮是最容易越界的入口：先按当前内容尺寸夹一次，撞边界时
        // InertialValue 会把朝外的速度清零。
        ClampOffset();
        Invalidate();
    }

    /// <summary>移动活动端（光标）。</summary>
    /// <param name="index">目标字符索引（自动钳制）</param>
    /// <param name="extend">
    /// <c>true</c>：保留锚点，形成 / 延长选区（Shift 与拖拽）；
    /// <c>false</c>：锚点跟随，清空选区（普通移动）。
    /// </param>
    private void SetCaret(int index, bool extend)
    {
        // 光标只能停在字素簇边界：emoji/组合字整体移动、整体选中。
        _caretIndex = TextGrapheme.Snap(_textValue, index);
        if (!extend)
            _anchor = _caretIndex;

        ScrollToCaret();
        Invalidate();
    }

    private void OnTextInput(string text)
    {
        if (!Focused || !Enabled || string.IsNullOrEmpty(text))
            return;

        AddText(text);
    }

    /// <summary>
    /// 把当前选区写入系统剪切板；<paramref name="cut"/> 为真时同时删除选中内容。
    /// </summary>
    /// <returns>是否有内容被复制</returns>
    public bool CopySelection(bool cut = false)
    {
        var (s, e) = Selection;
        if (s == e || _root == null)
            return false;

        string selected = _textValue[s..e];
        if (!_root.SetClipBoardText(selected))
            return false;

        if (!cut)
            return true;

        _textValue = _textValue[..s] + _textValue[e..];
        _anchor = _caretIndex = s;
        ScrollToCaret();
        Invalidate();
        return true;
    }

    private void AddText(string t)
    {
        if (string.IsNullOrEmpty(t))
            return;

        // 文本变了，列偏好作废（否则 Up/Down 会跳到一个已经不存在的列）。
        _desiredColumnX = -1f;

        var (s, e) = Selection;

        string front = _textValue[..s];
        string back = _textValue[e..];

        int caret = front.Length + t.Length;
        _textValue = front + t + back;

        // 插入后选区塌陷到插入点之后。
        _anchor = _caretIndex = caret;

        ScrollToCaret();
        Invalidate();
    }

    private void DeleteSelectionOrBack()
    {
        // 文本可能被程序化替换过，光标/选区端点可能落在新 cluster 内部。
        ClampCursor();

        var (s, e) = Selection;

        if (s == e)
        {
            // 没有选区：退格删前一个字素簇（emoji 整个删掉，不会删半个）。
            if (s <= 0)
                return;
            s = TextGrapheme.Previous(_textValue, s);
        }

        _textValue = _textValue[..s] + _textValue[e..];
        _anchor = _caretIndex = s;
        ScrollToCaret();
        Invalidate();
    }

    private void OnKeyDown(KeyCode key)
    {
        if (!Focused || !Enabled || _root == null)
            return;

        ClampCursor();

        bool shift = TryIsKeyDown(_root, KeyCode.LShift) || TryIsKeyDown(_root, KeyCode.RShift);
        bool ctrl = TryIsKeyDown(_root, KeyCode.LCtrl) || TryIsKeyDown(_root, KeyCode.RCtrl);

        // 列偏好只在连续竖直移动之间保持；任何别的按键都清零，
        // 否则「用 Up 记住第 20 列 → 按 Left 移到第 18 列 → 再按 Up」会跳回第 20 列。
        if (key != KeyCode.Up && key != KeyCode.Down)
            _desiredColumnX = -1f;

        // 无 Shift 的方向键：有选区时先塌陷到对应一端（标准行为），
        // 没有选区时才移动一格。
        var (selStart, selEnd) = Selection;

        switch (key)
        {
            case KeyCode.Escape:
                WhenFocusLost();
                break;

            case KeyCode.Backspace:
                DeleteSelectionOrBack();
                break;

            case KeyCode.Delete:
            {
                ClampCursor();
                var (ds, de) = Selection;
                if (ds == de)
                {
                    if (de >= _textValue.Length)
                        break;
                    de = TextGrapheme.Next(_textValue, de);
                }

                _textValue = _textValue[..ds] + _textValue[de..];
                _anchor = _caretIndex = ds;
                ScrollToCaret();
                Invalidate();
                break;
            }

            case KeyCode.V when ctrl:
                if (AllowPaste)
                    AddText(_root.GetClipBoardText() ?? "");
                break;

            case KeyCode.C when ctrl:
                if (AllowCopy)
                    CopySelection(cut: false);
                break;

            case KeyCode.X when ctrl:
                if (AllowCopy)
                    CopySelection(cut: true);
                break;

            case KeyCode.A when ctrl:
                _anchor = 0;
                _caretIndex = _textValue.Length;
                ScrollToCaret();
                Invalidate();
                break;

            // 塌陷分支必须带 !shift。加上 Shift 时无条件塌陷会让光标每次都回到
            // 选区同一端，表现为「选中一个字之后再也走不动」。
            case KeyCode.Left:
            {
                int target =
                    !shift && HasSelection
                        ? selStart
                        : TextGrapheme.Previous(_textValue, _caretIndex);
                SetCaret(target, shift);
                break;
            }

            case KeyCode.Right:
            {
                int target =
                    !shift && HasSelection ? selEnd : TextGrapheme.Next(_textValue, _caretIndex);
                SetCaret(target, shift);
                break;
            }

            case KeyCode.Home:
                SetCaret(ctrl ? 0 : StartOfLine(_caretIndex), shift);
                break;

            case KeyCode.End:
                SetCaret(ctrl ? _textValue.Length : EndOfLine(_caretIndex), shift);
                break;

            // 竖直移动：按列保持，越界退化成文本首/尾。
            // 与 Left/Right 一样，带 Shift 就是扩选（SetCaret 的 extend 参数统一处理）。
            case KeyCode.Up:
            {
                int target = !shift && HasSelection ? selStart : MoveVertical(-1);
                SetCaret(target, shift);
                break;
            }

            case KeyCode.Down:
            {
                int target = !shift && HasSelection ? selEnd : MoveVertical(+1);
                SetCaret(target, shift);
                break;
            }

            case KeyCode.Return:
            case KeyCode.KpEnter:
                if (LineBreaks)
                    AddText("\n");
                else
                    WhenSubmit?.Invoke(this, this);
                break;
        }
    }

    #endregion

    #region 文本度量

    private void ClampCursor()
    {
        _anchor = TextGrapheme.Snap(_textValue, _anchor);
        _caretIndex = TextGrapheme.Snap(_textValue, _caretIndex);
    }

    private int StartOfLine(int index)
    {
        index = Math.Clamp(index, 0, _textValue.Length);
        int nl = _textValue.LastIndexOf('\n', Math.Max(0, index - 1));
        return nl < 0 ? 0 : nl + 1;
    }

    private int EndOfLine(int index)
    {
        index = Math.Clamp(index, 0, _textValue.Length);
        int nl = _textValue.IndexOf('\n', index);
        return nl < 0 ? _textValue.Length : nl;
    }

    /// <summary>行数（至少 1）。</summary>
    private int LineCount => 1 + _textValue.Count(c => c == '\n');

    /// <summary>第 <paramref name="lineIndex"/> 行首的字符索引。</summary>
    private int LineStart(int lineIndex)
    {
        if (lineIndex <= 0)
            return 0;

        int start = 0;
        for (int i = 0; i < lineIndex; i++)
        {
            int nl = _textValue.IndexOf('\n', start);
            if (nl < 0)
                return _textValue.Length;
            start = nl + 1;
        }

        return start;
    }

    /// <summary>字符索引所在的行号。</summary>
    private int LineOf(int index)
    {
        index = Math.Clamp(index, 0, _textValue.Length);

        int line = 0;
        for (int i = 0; i < index; i++)
            if (_textValue[i] == '\n')
                line++;

        return line;
    }

    /// <summary>
    /// 竖直移动的<b>列偏好</b>（文本空间 X）。<c>-1</c> 表示“未设置，用当前光标位置”。
    /// <para>
    /// 没有它的话，光标经过一行短文本后列会永久漂移：
    /// 长行第 20 列 → 短行只能停在行尾（第 3 列）→ 再往下就落到了第 3 列。
    /// 所有编辑器都记住“我原本想去第几列”。
    /// </para>
    /// <para>
    /// 重置时机：任何非 Up/Down 的按键、鼠标点击、文本内容变化。
    /// </para>
    /// </summary>
    private float _desiredColumnX = -1f;

    /// <summary>
    /// 竖直移动光标（Up / Down）。
    /// <para>
    /// <b>按列保持</b>：记住目标列的 X，换行后在新行里找同一个 X 的落点 ——
    /// 这是所有编辑器的标准行为。若新行比 X 短，就停在行尾，
    /// 但偏好列保留，继续往下仍会回到原列。
    /// </para>
    /// <para>
    /// 已在首行按 Up / 末行按 Down 时，退化为「移到文本开头 / 末尾」，
    /// 与 Windows / GTK 一致，避免“按了没反应”。
    /// </para>
    /// </summary>
    private int MoveVertical(int delta)
    {
        if (string.IsNullOrEmpty(_textValue))
            return 0;

        int line = LineOf(_caretIndex);
        int target = line + delta;

        // 越界时退化成文本首/尾
        if (target < 0)
            return 0;
        if (target >= LineCount)
            return _textValue.Length;

        // 优先用已记住的列偏好；没有就取当前光标的文本空间 X。
        float x =
            _desiredColumnX >= 0f
                ? _desiredColumnX
                : _text.GetWhereIndexCharIs(_textValue, _caretIndex).X;

        _desiredColumnX = x;

        float lineStep = MathF.Max(_text.GetLineStep(), 1f);

        // 给目标行的 baseline 位置：行判定以 baseline 为原点，
        // 所以直接用 ascender + target*lineStep 会精确落在该行。
        var probe = new Vector2(x, _text.GetAscender() + target * lineStep);
        return GetIndexOnTextPoint(probe);
    }

    /// <summary>局部坐标 → 字符索引。</summary>
    public int GetIndexOnCur(Vector2 local) =>
        GetIndexOnTextPoint(new Vector2(local.X + Offset.X, local.Y + Offset.Y - _textShiftY));

    /// <summary>
    /// <b>文本空间</b>坐标 → 字符索引。
    /// <para>
    /// 文本空间 = 「未滚动、未做竖直位移」的排版坐标：原点在第一行 baseline 的左侧，
    /// 每行高度 <c>lineStep</c>。命中测试与上下移动都用它，从而不必各自处理
    /// <c>Offset</c> 与 <c>_textShiftY</c>。
    /// </para>
    /// </summary>
    public int GetIndexOnTextPoint(Vector2 point)
    {
        if (string.IsNullOrEmpty(_textValue))
            return 0;

        float lineStep = MathF.Max(_text.GetLineStep(), 1f);

        // 行判定用「行中部」为分界，而不是行顶。
        //
        // 用 floor(y / lineStep) 时，一行的判定区间是 [0, lineStep)，
        // 而字形往往比行距更高（CJK 尤其明显：lineHeight ≈ fontSize 时，
        // 字形上下各溢出几像素）。于是「视觉上还在第一行的字」被判到第二行，
        // 表现为「点第一行文字却落到第二行」。
        //
        // 改成以第一行 baseline（= ascender）为原点、四舍五入到最近的行，
        // 边界落在两行文字的中间，与视觉一致。
        float ascender = _text.GetAscender();
        int line = (int)MathF.Round((point.Y - ascender) / lineStep);

        line = Math.Clamp(line, 0, LineCount - 1);

        int lineStart = LineStart(line);
        int lineEnd = EndOfLine(lineStart);
        float x = point.X;

        // 按「字素簇中点」决定落点：点在 emoji / 组合字的前半段落到它左边，
        // 后半段落到它右边；永远不会落进一个 cluster 内部。
        float prev = 0;
        foreach (var cluster in TextGrapheme.Split(_textValue))
        {
            if (cluster.Start < lineStart)
                continue;
            if (cluster.Start >= lineEnd)
                break;

            int end = Math.Min(cluster.End, lineEnd);
            float next = _text.GetTextSize(_textValue[lineStart..end]).X;
            if (x < (prev + next) * 0.5f)
                return cluster.Start;
            prev = next;
        }

        return lineEnd;
    }

    private void ScrollToCaret()
    {
        // 把光标所在行列滚动进可视区。尺寸未知时（还没布局）跳过。
        var view = ParentContainer?.FindView(this);
        if (view == null)
            return;

        var size = view.Rect.Size;
        if (size.X <= 0 || size.Y <= 0)
            return;

        float lineStep = MathF.Max(_text.GetLineStep(), 1f);
        var caret = _text.GetWhereIndexCharIs(_textValue, _caretIndex);

        // 光标在框内的实际 y = caret.Y + _textShiftY - Offset.Y
        //                    = caret.Y + TextOrigin.Y
        float top = caret.Y + TextOrigin.Y;
        float bottom = top + lineStep;
        if (top < 0)
            Offset = new Vector2(Offset.X, caret.Y + _textShiftY);
        else if (bottom > size.Y)
            Offset = new Vector2(Offset.X, caret.Y + _textShiftY + lineStep - size.Y);

        float x = caret.X - Offset.X;
        if (x < 0)
            Offset = new Vector2(caret.X, Offset.Y);
        else if (x > size.X)
            Offset = new Vector2(caret.X - size.X + CaretDisplayWidth, Offset.Y);

        // 按光标算出来的位置可能超出内容边界（例如光标在最后一行、
        // 而内容本身比可视区还矮），统一夹一次，避免滚出空白。
        ClampOffset();
    }

    #endregion

    #region 布局 / 绘制

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        // 容器自身只画背景：选区 / 文字 / 光标是子项，
        // 顺序由 Children 决定（选区在下、光标在上）。
        if (BackgroundColor.A > 0f)
            writer.Quad(Vector2.Zero, size, BackgroundColor);
    }

    /// <summary>
    /// 每帧把内部状态映射成子项槽位。
    /// <para>
    /// 这是“多份几何来自同一组状态”的落实点 —— 绝不能在任何别处单独改子项位置。
    /// 时机由 <see cref="UIContainer.OnComposing"/> 保证：早于本帧布局，
    /// 因此打字时光标不会落后一帧。
    /// </para>
    /// </summary>
    protected override void OnComposing(Vector2 size, float scale)
    {
        // 惯性滚动按帧推进：放最前面，后续所有度量/槽位都用更新后的 Offset。
        UpdateInertia();

        // 排版器的度量方法（GetTextSize / GetLineStep / GetWhereIndexCharIs …）
        // 全部乘 RenderScale，因此它们返回的是<b>显示空间</b>的值。
        // 而本方法的 size 参数是布局空间 —— 用它做度量基准会差一个倍数。
        _text.RenderScale = scale;
        Vector2 displaySize = size * scale;

        // 排版器还没有可用字体：让它整帧重试，别把空结果缓存下来。
        bool ready = _text.HasUsableFont;
        bool showHint = string.IsNullOrEmpty(_textValue);

        // ---- 文字 ----
        if (ready)
        {
            // 首行字形的实际高度可能超出字体声明的 ascender，
            // 先按真实度量算好竖直位移，后面文字 / 选区 / 光标全都用它。
            UpdateTextShift();

            // 容器尺寸可能刚变过（窗口缩放、布局调整），
            // 这时旧的 Offset 可能已经越界，先夹一次再用它算 TextOrigin。
            ClampOffset();

            var shown = showHint ? Hint : _textValue;
            if (!string.Equals(_text.Text.Value, shown, StringComparison.Ordinal))
                _text.Text = shown;

            var wantColor = showHint ? HintColor : TextColor;
            if (!SameColor(_text.color.Value, wantColor))
                _text.color = wantColor;

            if (_text.FontSize.Value != FontSize)
                _text.FontSize = FontSize;

            if (_text.Offset != TextOrigin)
                _text.Offset = TextOrigin;
        }

        // SetSlot 写的是<b>布局空间</b>的 Position/Size（子项 ResetRect 会再乘缩放），
        // 而上面所有度量结果都是显示空间 —— 所以这里统一除回去。
        //
        // 漏掉这一步的后果：光标/选区位置被乘两次缩放，越偏越远。
        float inv = scale > 1e-6f ? 1f / scale : 1f;

        SetSlot(_text, Vector2.Zero, size, visible: ready);

        // ---- 光标 ----
        // 光标不看 showHint：文本为空且聚焦时，占位提示会显示，
        // 但光标仍然要画 —— 否则「有没有焦点」完全不可分辨。
        bool showCaret = ready && Focused && Enabled;
        if (showCaret)
        {
            float lineHeight = _text.GetLineBoxHeight();
            float lineStep = MathF.Max(_text.GetLineStep(), 1f);
            float caretHeight = MathF.Min(lineHeight, lineStep);
            float inset = (lineHeight - caretHeight) * 0.5f;

            var caret = _text.GetWhereIndexCharIs(_textValue, _caretIndex);

            // 宽度按 <b>UI 空间</b>算，和字号一起随容器缩放（Scale=0.8 时 2 → 1.6）。
            // 之前这里直接写 CursorWidth，于是屏幕上恒为 2px：
            // 收缩后文字变小而光标条不变粗，看着就是「光标不跟着缩放」。
            // 想要「屏幕恒定粗细」的话，把 scale 换成 1f 即可。
            float caretWidth = CursorWidth * scale;

            SetSlot(
                _caretBox,
                new Vector2(caret.X + TextOrigin.X, caret.Y + inset + TextOrigin.Y) * inv,
                new Vector2(caretWidth, caretHeight) * inv,
                visible: true
            );
        }
        else
        {
            SetSlot(_caretBox, Vector2.Zero, Vector2.Zero, visible: false);
        }

        // ---- 选区 ----
        var (a, b) = Selection;
        bool showSelection = ready && Focused && a != b;

        if (showSelection)
        {
            float lineHeight = _text.GetLineBoxHeight();
            float lineStep = MathF.Max(_text.GetLineStep(), 1f);
            float blockHeight = MathF.Min(lineHeight, lineStep);
            float blockInset = (lineHeight - blockHeight) * 0.5f;

            SyncSelectionRows(a, b, lineStep, blockHeight, blockInset, inv);
        }
        else
        {
            foreach (var row in _selectionRows)
                SetSlot(row, Vector2.Zero, Vector2.Zero, visible: false);
        }
    }

    private void SyncSelectionRows(
        int a,
        int b,
        float lineStep,
        float blockHeight,
        float blockInset,
        float invScale
    )
    {
        _pendingRects.Clear();

        int lineStart = 0;
        int lineIndex = 0;

        while (lineStart <= _textValue.Length)
        {
            int lineEnd = EndOfLine(lineStart);

            int selStart = Math.Max(a, lineStart);
            int selEnd = Math.Min(b, lineEnd);

            if (selStart < selEnd)
            {
                float x0 = _text.GetTextSize(_textValue[lineStart..selStart]).X;
                float x1 = _text.GetTextSize(_textValue[lineStart..selEnd]).X;
                float y = lineIndex * lineStep + blockInset;

                _pendingRects.Add(
                    (
                        new Vector2(x0 + TextOrigin.X, y + TextOrigin.Y) * invScale,
                        new Vector2(MathF.Max(x1 - x0, 1f), blockHeight) * invScale
                    )
                );
            }

            if (lineEnd >= _textValue.Length)
                break;

            lineStart = lineEnd + 1;
            lineIndex++;
        }

        EnsureSelectionCapacity(_pendingRects.Count);

        for (int i = 0; i < _selectionRows.Count; i++)
        {
            var row = _selectionRows[i];

            // 颜色统一从 SelectionColor 同步，新建的行才不会停在默认色上。
            if (!SameColor(row.color, SelectionColor))
                row.color = SelectionColor;

            if (i < _pendingRects.Count)
            {
                var (pos, dim) = _pendingRects[i];
                SetSlot(row, pos, dim, visible: true);
            }
            else
            {
                SetSlot(row, Vector2.Zero, Vector2.Zero, visible: false);
            }
        }

        _pendingRects.Clear();
    }

    private void EnsureSelectionCapacity(int needed)
    {
        // 新增的行必须插在 _text 之前，才能保证“选区整体在文字下面”。
        // 当前子项布局恒为 [_selection, ...extra..., _text, _caretBox]，
        // 所以插入位置就是已有行数。
        while (_selectionRows.Count < needed)
        {
            var extra = new UIBox
            {
                Name = $"Selection{_selectionRows.Count}",
                color = SelectionColor,
                TouchMode = TouchMode.None,
            };

            InsertChild(_selectionRows.Count, extra);
            _selectionRows.Add(extra);
        }
    }

    /// <summary>只在值真的变化时才写槽位，避免每帧触发重排。</summary>
    private static void SetSlot(UIWidget w, Vector2 pos, Vector2 size, bool visible)
    {
        var curPos = w.Position.Value;
        if (curPos.Offset != pos || curPos.Scale != Vector2.Zero)
            w.Position = new Coord2(pos, Vector2.Zero);

        var curSize = w.Size.Value;
        if (curSize.Offset != size || curSize.Scale != Vector2.Zero)
            w.Size = new Coord2(size, Vector2.Zero);

        if (w.Visible.Value != visible)
            w.Visible = visible;
    }

    private static bool SameColor(in RgbaFloat a, in RgbaFloat b) =>
        a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;

    #endregion

    /// <inheritdoc/>
    public override void Dispose()
    {
        OnInputRootChanged(null);
        if (Focused)
            FocusedInput = null;

        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
