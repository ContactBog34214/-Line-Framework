using Line.Framework.Graphics;
using TedToolkit.Annotations.Boxing;

namespace Line.Framework.Default.UIWidgets.Virtual;

/// <summary>
/// UI 内部的交换链：不连接任何原生窗口，后缓冲是一组离屏纹理。
/// <para>
/// <b>它是什么</b>：<see cref="UIWindow"/> 用它的 <see cref="RenderTarget"/> 渲染嵌套 Root，
/// <see cref="Swap"/> 把刚渲完的那一槽标记为“已发布”，UIWindow 的 quad 随即改采样它。
/// 于是“窗口”的呈现语义被压到 UI 内部，不需要经过 SDL3 / Veldrid 的原生交换链。
/// </para>
/// <para>
/// <b>BufferCount</b>：1..N，默认 2。N=1 时反复写同一张纹理 —— 在主渲染 pass 之前
/// 提交，同一条 GPU 队列保证“先写后采样”，因此是安全的；N&gt;1 只在嵌套渲染被挪到
/// 独立队列/线程时才有流水线收益，否则只是多占显存。
/// </para>
/// <para>
/// <b>线程</b>：创建、<see cref="Resize"/>、<see cref="Swap"/> 都应发生在渲染线程；
/// <see cref="Dispose"/> 对资源走 <c>DisposeWhenIdle</c>，可以从其他线程调用。
/// </para>
/// </summary>
public sealed class UISwapchain : ISwapchain
{
    private sealed class Slot
    {
        public IRenderTarget Target;
        public IResourceSet SampleSet;
    }

    private readonly IGraphicsDevice device;
    private readonly IResourceLayout sampleLayout;
    private readonly Slot[] slots;

    private int writeIndex;
    private int publishedIndex = -1;
    private bool disposed;

    /// <param name="device">渲染线程所属设备（通常是 UIWindow 的虚拟设备）。</param>
    /// <param name="sampleLayout">UIWindow 合成 quad 时用的纹理资源布局。</param>
    /// <param name="width">后缓冲宽度（像素 / UI 单位）。</param>
    /// <param name="height">后缓冲高度。</param>
    /// <param name="bufferCount">后缓冲数量，最低 1，默认 2。</param>
    /// <param name="name">诊断用名字。</param>
    public UISwapchain(
        IGraphicsDevice device,
        IResourceLayout sampleLayout,
        uint width,
        uint height,
        int bufferCount = 2,
        string name = null
    )
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.sampleLayout =
            sampleLayout ?? throw new ArgumentNullException(nameof(sampleLayout));

        if (width == 0 || height == 0)
            throw new ArgumentOutOfRangeException(
                nameof(width),
                $"UI swapchain size must be non-zero, got {width}x{height}."
            );
        if (bufferCount < 1)
            throw new ArgumentOutOfRangeException(
                nameof(bufferCount),
                Boxer.Box(bufferCount),
                "UI swapchain needs at least one back buffer."
            );

        Width = width;
        Height = height;
        Name = string.IsNullOrWhiteSpace(name) ? "UISwapchain" : name;
        slots = new Slot[bufferCount];

        for (int i = 0; i < slots.Length; i++)
            slots[i] = CreateSlot(width, height);
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>后缓冲宽度。</summary>
    public uint Width { get; private set; }

    /// <summary>后缓冲高度。</summary>
    public uint Height { get; private set; }

    /// <summary>后缓冲数量。</summary>
    public int BufferCount => slots.Length;

    /// <summary>
    /// 最近一次 <see cref="Swap"/> 发布出来的采样集；还没发布过时为 <c>null</c>。
    /// <para>UIWindow 用它画合成 quad。</para>
    /// </summary>
    public IResourceSet PublishedTexture =>
        publishedIndex >= 0 ? slots[publishedIndex].SampleSet : null;

    /// <summary>
    /// 当前写入槽位的渲染目标。嵌套渲染器每帧画到这里，然后调用 <see cref="Swap"/>。
    /// <para>
    /// 返回的实例在同一槽位内稳定，但不要跨 <see cref="Resize"/> 缓存。
    /// </para>
    /// </summary>
    public IRenderTarget RenderTarget => disposed ? null : slots[writeIndex].Target;

    /// <summary>
    /// 垂直同步开关。UI 交换链没有真正的 present，交给上层（嵌套窗口）按时间节流。
    /// </summary>
    public bool SyncToVerticalBlank { get; set; }

    /// <summary>有新内容被发布（UIWindow 应让合成 quad 失效）。</summary>
    public event Action Published;

    /// <summary>
    /// 重建全部后缓冲。尺寸没变时是空操作。
    /// <para>会发生 GPU 资源创建，必须在渲染线程调用。</para>
    /// </summary>
    public void Resize(int width, int height)
    {
        if (disposed)
            return;

        uint w = (uint)Math.Max(1, width);
        uint h = (uint)Math.Max(1, height);

        if (w == Width && h == Height)
            return;

        ReleaseSlots();

        Width = w;
        Height = h;

        for (int i = 0; i < slots.Length; i++)
            slots[i] = CreateSlot(w, h);

        // 旧内容已经不存在了：在重新 Swap 之前 UIWindow 不应再采样任何槽位。
        writeIndex = 0;
        publishedIndex = -1;
    }

    /// <summary>
    /// 发布当前写入槽位，并把写入游标推进到下一槽。
    /// <para>
    /// N=1 时就是把同一张纹理再标一次；主 pass 在后，队列顺序保证读到的就是刚写的内容。
    /// </para>
    /// </summary>
    public void Swap()
    {
        if (disposed || slots.Length == 0)
            return;

        publishedIndex = writeIndex;
        writeIndex = (writeIndex + 1) % slots.Length;

        Published?.Invoke();
    }

    private Slot CreateSlot(uint width, uint height)
    {
        var target = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = width,
                Height = height,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );

        var set = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = sampleLayout,
                Texture = target.ColorTextures[0],
            }
        );

        return new Slot { Target = target, SampleSet = set };
    }

    private void ReleaseSlots()
    {
        for (int i = slots.Length - 1; i >= 0; i--)
        {
            var slot = slots[i];
            if (slot == null)
                continue;

            if (slot.SampleSet != null)
                device.DisposeWhenIdle(slot.SampleSet);
            if (slot.Target != null)
                device.DisposeWhenIdle(slot.Target);

            slot.SampleSet = null;
            slot.Target = null;
            slots[i] = null;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        ReleaseSlots();
        Published = null;
    }
}
