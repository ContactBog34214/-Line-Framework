using System.Numerics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

/// <summary>
/// 贴图控件：先铺一层背景色，再叠一张按资源 ID 取的纹理。
/// <para>
/// <b>资源未就绪时不缓存</b>（置 <c>ContentIncomplete</c>）——
/// 否则第一次“还没加载完”的空画面会被永久记住，表现为“图片永远不出现”。
/// </para>
/// </summary>
public class UIImage : UIWidget
{
    /// <summary>
    /// 显式指定的资源提供者（构造注入）；<c>null</c> 时从所属容器的 Context 取
    /// <see cref="IResourceProvider"/>（由 <c>ResourceModule</c> 挂到 UI 根）。
    /// </summary>
    private readonly IResourceProvider _providerOverride;

    /// <param name="manager">资源管理器；<c>null</c>（默认）= 从 Context 取。</param>
    public UIImage(ResourceManager manager = null)
    {
        _providerOverride = manager;
    }

    private string _textureId = "";

    /// <summary>
    /// 当前纹理的引用租约。
    /// <para>
    /// 顶点缓存里保存的是 <c>IResourceSet</c> 本身，内容不重建时不会再调用
    /// <c>GetResource</c>。若没有这个租约，自动回收会在长期显示后把纹理释放掉，
    /// 而缓存顶点还在采样它 —— 表现为图片突然消失 / 闪烁。
    /// </para>
    /// </summary>
    private IResourceLease _lease;

    /// <summary>当前租约是从哪个提供者拿的（提供者变了要重拿，否则新提供者的纹理没被 pin）。</summary>
    private IResourceProvider _leaseProvider;

    /// <summary>诊断日志去重（每实例只报一次）。</summary>
    private bool _reportedNoHandle;
    private bool _reportedError;
    private bool _reportedDrawn;

    /// <summary>资源 ID。改动会让内容失效。</summary>
    public string TextureId
    {
        get => _textureId;
        set
        {
            if (_textureId == value)
                return;
            _textureId = value ?? "";
            InvalidateContent();
        }
    }

    /// <summary>背景色（铺满整个控件）。</summary>
    /// <remarks>
    /// ⚠️ 字面量一律带 <c>f</c>。<see cref="RgbaFloat"/> 同时有 <c>(float,float,float,float)</c>
    /// 与 <c>(int,int,int,int)</c> 两个构造器，而整数字面量对 <c>int</c> 是恒等转换，
    /// 重载决议会<b>静默选 int 版</b>（内部除以 255）——
    /// <c>new RgbaFloat(1,1,1,1)</c> 实际得到 alpha ≈ 0.0039，也就是“完全透明”。
    /// </remarks>
    public DynamicValue<RgbaFloat> BackgroundColor { get; set; } =
        new(new RgbaFloat(0f, 0f, 0f, 0f));

    /// <summary>纹理着色（会与纹理采样相乘）。</summary>
    /// <remarks>同上：必须写 <c>1f</c>，写 <c>1</c> 会得到近乎全透明。</remarks>
    public DynamicValue<RgbaFloat> Color { get; set; } = new(new RgbaFloat(1f, 1f, 1f, 1f));

    /// <inheritdoc/>
    /// <remarks>
    /// 重画 = 把纹理铺到更大的矩形上，采样在更高分辨率下进行；拉伸路径虽然结果接近，
    /// 但会和父级非等比缩放叠加，容易出现模糊。选 <c>true</c> 与 <see cref="UIBox"/> 保持一致。
    /// </remarks>
    public override bool CanScale => true;

    /// <inheritdoc/>
    protected override void BuildContent(IVertexWriter writer, Vector2 size)
    {
        if (string.IsNullOrEmpty(_textureId))
        {
            ReleaseLease();
            writer.Quad(Vector2.Zero, size, BackgroundColor.Value);
            return;
        }

        // 没有资源提供者：警告已由 ContextCapabilities 记过（每种能力只一次）。
        // 本帧不渲染，并置 ContentIncomplete 让下一帧重试 —— 之后 Context 补上就能恢复。
        // 旧提供者的租约要在这里放掉：已经没有缓存顶点在采样它了，
        // 不放就是白白 pin 住那张纹理（自动回收永远收不了）。
        if (!TryResolveProvider(out var provider))
        {
            ReleaseLease();
            ContentIncomplete = true;
            return;
        }

        // 内容缓存存活期间持有纹理租约，防止自动回收把仍在引用的
        // ResourceSet 释放掉。TextureId 变化时在下一轮构建里换租约。
        SyncLease(provider);

        writer.Quad(Vector2.Zero, size, BackgroundColor.Value);

        // 同 UIText：不能用 ResourceIsLoaded 当门禁（Create 只登记流，
        // 装载由 GetResource 触发）。直接取，取不到就下一帧重试。
        ResourceSetArg arg;
        try
        {
            arg = provider.GetResource<ResourceSetArg>(_textureId).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            if (!_reportedError)
            {
                _reportedError = true;
                Log.Error($"[UIImage] '{Name}' failed to get resource '{_textureId}': {ex.Message}");
            }
            ContentIncomplete = true;
            return;
        }

        var resourceSet = arg?.ResourceSet;
        if (resourceSet == null)
        {
            // 还没装载完 / 句柄尚未生成：重试。
            // 这条一旦漏掉，图片就永远是“第一帧那一张空图”。
            ContentIncomplete = true;
            if (!_reportedNoHandle)
            {
                _reportedNoHandle = true;
                Log.Debug(
                    $"[UIImage] '{Name}' resource '{_textureId}' has no ResourceSet yet; will retry.",
                    foldKey: "UIImage.NoHandle"
                );
            }
            return;
        }

        _reportedNoHandle = false;
        _reportedError = false;

        if (!_reportedDrawn)
        {
            _reportedDrawn = true;
            var tex = arg.Texture;
            Log.Debug(
                $"[UIImage] '{Name}' drew '{_textureId}': tex={tex?.Width}x{tex?.Height} "
                    + $"mips={tex?.MipLevels} fmt={tex?.Format} usage={tex?.Usage} "
                    + $"rs={resourceSet.GetType().Name} into {size.X}x{size.Y} "
                    + $"color=({Color.Value.R:0.##},{Color.Value.G:0.##},{Color.Value.B:0.##},{Color.Value.A:0.##}).",
                foldKey: "UIImage.Drawn"
            );
        }

        writer.Quad(Vector2.Zero, size, Color.Value, resourceSet);
    }

    /// <summary>
    /// 解析资源提供者：构造注入的覆盖优先，否则从 Context 取
    /// （取不到时 <see cref="ContextCapabilities"/> 已记过一次性警告）。
    /// </summary>
    private bool TryResolveProvider(out IResourceProvider provider)
    {
        if (_providerOverride != null)
        {
            provider = _providerOverride;
            return true;
        }

        return TryGetContextCapability(out provider);
    }

    /// <summary>
    /// 让租约与当前（提供者 + <see cref="TextureId"/>）保持一致。
    /// <para>
    /// 租约身份包含提供者：同一个 TextureId 换了一个提供者解析（换根 / Context 改了），
    /// 旧租约管的是旧提供者的资源，必须重新向新提供者拿。
    /// </para>
    /// </summary>
    private void SyncLease(IResourceProvider provider)
    {
        if (
            _lease != null
            && ReferenceEquals(_leaseProvider, provider)
            && string.Equals(_lease.Id, _textureId, StringComparison.Ordinal)
        )
            return;

        ReleaseLease();

        if (!string.IsNullOrEmpty(_textureId))
        {
            _lease = provider.AcquireLease(_textureId);
            _leaseProvider = provider;
        }
    }

    private void ReleaseLease()
    {
        _lease?.Dispose();
        _lease = null;
        _leaseProvider = null;
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        ReleaseLease();

        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
