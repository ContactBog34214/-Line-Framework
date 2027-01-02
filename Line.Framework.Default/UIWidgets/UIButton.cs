using System.Numerics;
using Line.Framework.Default.IO.Input;
using Line.Framework.IO;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 按钮：按下 / 松开 / 点击 三个事件。
/// <para>
/// <b>不再自己找根节点</b>：全局输入由容器通过 <see cref="UIWidget.OnInputRootChanged"/>
/// 注入；命中判定交给 view 的 <c>HitTestScreen</c>（与焦点系统共用同一套几何）。
/// </para>
/// </summary>
public class UIButton : UIBox
{
    private readonly System.Diagnostics.Stopwatch _clickWatch = new();
    private readonly List<ICursor> _pressing = [];
    private UIMouseHandler _mouseHandler;
    private UITouchHandler _touchHandler;

    /// <summary>按下时触发。</summary>
    public event EventHandler<UIButton, ICursor> WhenPress;

    /// <summary>松开时触发。</summary>
    public event EventHandler<UIButton, ICursor> WhenRelease;

    /// <summary>按下并快速松开时触发。</summary>
    public event EventHandler<UIButton, ICursor> WhenClick;

    /// <summary>判定“点击”的最大按下时长（毫秒）。</summary>
    public int ClickMaximumTime { get; set; } = 200;

    /// <summary>是否处于按下状态。</summary>
    public bool Clicking { get; private set; }

    /// <summary>禁用时不响应输入。</summary>
    public bool Enabled { get; set; } = true;

    /// <inheritdoc/>
    protected override void OnInputRootChanged(IInputRoot root)
    {
        // 控件自己挂自己的处理器；挂到树上（获得输入根）时创建一次。
        if (_mouseHandler != null)
            return;

        var ui = Input.GetOrCreateUIManager();
        _mouseHandler = new UIMouseHandler(ui);
        ui.Manager.RegisterHandler(_mouseHandler);
        _mouseHandler.CursorDown += HandleCursorDown;
        _mouseHandler.CursorUp += HandleCursorUp;

        // 触摸是独立事件流：只挂鼠标处理器时，触摸点按不会触发按钮。
        _touchHandler = new UITouchHandler(ui);
        ui.Manager.RegisterHandler(_touchHandler);
        _touchHandler.CursorDown += HandleCursorDown;
        _touchHandler.CursorUp += HandleCursorUp;
    }

    private void HandleCursorDown(ICursor cursor)
    {
        // 必须判「最上层是不是我」：被上层控件（例如盖在上面的输入框）挡住时不能响应点击。
        // 本控件的处理器（UIMouseHandler/UITouchHandler）给的是<b>局部坐标</b>：
        // 用 IsTopmostAtLocal 在一次加锁里完成「局部→全局 + 命中判定」，避免两次加锁之间布局变了。
        if (!Enabled || !IsTopmostAtLocal(cursor.Position))
            return;

        _pressing.Add(cursor);
        UpdateState(cursor);
    }

    private void HandleCursorUp(ICursor cursor)
    {
        if (cursor != null && _pressing.Remove(cursor))
            UpdateState(cursor);
        else if (_pressing.Count == 0 && Clicking)
            UpdateState(cursor);
    }

    private void UpdateState(ICursor cursor)
    {
        bool nowClicking = _pressing.Count != 0;
        if (Clicking == nowClicking)
            return;

        Clicking = nowClicking;

        if (Clicking)
        {
            WhenPress?.Invoke(this, cursor);
            _clickWatch.Reset();
            _clickWatch.Start();
        }
        else
        {
            WhenRelease?.Invoke(this, cursor);
            _clickWatch.Stop();

            // 用 TotalMilliseconds 而不是 Milliseconds：后者是“秒内余数”，
            // 按住 1.5 秒会得到 500，被误判成一次点击。
            if (_clickWatch.Elapsed.TotalMilliseconds <= ClickMaximumTime)
                WhenClick?.Invoke(this, cursor);
        }

        // 按下态影响外观，让内容重建。
        InvalidateContent();
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        // 用 null 退订：nullable 已关闭，这里不需要 null-forgiving。
        OnInputRootChanged(null);
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
