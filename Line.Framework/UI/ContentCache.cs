using System.Numerics;
using Line.Framework.Graphics;

namespace Line.Framework.UI;

/// <summary>
/// 单个控件的内容缓存：<b>局部空间的顶点 + 失效键</b>。
/// <para>
/// 命中条件是 <c>(ContentVersion, size)</c> 两个都相同。两个都要比：
/// 只比版本号就会在“控件被复用到不同大小的槽位”时沿用旧尺寸的几何
/// （列表项换到别的行高、按钮换了文字后尺寸变化都属于这一类）；
/// 只比尺寸则内容变化永远不重建。
/// </para>
/// <para>
/// <b>构建失败必须整体作废</b>：<see cref="BeginBuild"/> 后没有 <see cref="Commit"/>
/// 就进入下一次构建（或调用 <see cref="Invalidate"/>），缓存保持“无效”，
/// 绝不会留下半张画面。这也是为什么这里要拆成 Begin/Commit 两段，
/// 而不是“构建函数返回成功就认为有效”。
/// </para>
/// <para>
/// 缓存里存的是<b>未做变换</b>的顶点：不含锚点偏移、不含旋转、不含平移、
/// 顶点色的 alpha 也不含祖先透明度。变换在每帧写入 arena 时做。
/// </para>
/// </summary>
public sealed class ContentCache
{
    private readonly Lock _gate = FrameworkSync.Gate;
    private readonly VertexSink _sink = new();

    /// <summary>构建这份缓存时控件的 <c>ContentVersion</c>；-1 表示尚未成功构建。</summary>
    private long _version = -1;

    private Vector2 _size;
    private bool _building;
    private long _pendingVersion = -1;

    /// <summary>缓存是否可用（已成功构建过一次）。</summary>
    public bool HasContent
    {
        get
        {
            lock (_gate)
                return _version >= 0 && !_building;
        }
    }

    /// <summary>这份缓存对应的内容版本。</summary>
    public long Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    /// <summary>这份缓存对应的构建尺寸。</summary>
    public Vector2 Size
    {
        get
        {
            lock (_gate)
                return _size;
        }
    }

    /// <summary>已缓存的顶点快照（局部空间，线程安全）。</summary>
    public ReadOnlySpan<Vertex> Span
    {
        get
        {
            lock (_gate)
                return _sink.Span;
        }
    }

    /// <summary>内部读取（调用方需持有 <see cref="FrameworkSync.Gate"/> 且不跨帧保存 span）。</summary>
    internal ReadOnlySpan<Vertex> SpanUnsafe => _sink.SpanRaw;

    /// <summary>
    /// 缓存是否命中。
    /// </summary>
    /// <param name="version">控件当前的 <c>ContentVersion</c></param>
    /// <param name="size">本次要用的尺寸</param>
    public bool IsValid(long version, Vector2 size)
    {
        lock (_gate)
            return !_building && _version == version && _size == size;
    }

    /// <summary>
    /// 开始重建：清空旧内容并进入“构建中”状态。
    /// <para>
    /// 构建期间 <see cref="IsValid"/> 恒为 <c>false</c> —— 即使构建过程中有人来问，
    /// 也不会拿到一份半成品。单线程下这条只是保险，但它让“控件在 BuildContent
    /// 里顺手读了自己的缓存”这类循环用法不会静默出错。
    /// </para>
    /// </summary>
    public VertexSink BeginBuild(long version, Vector2 size)
    {
        lock (_gate)
        {
            _building = true;
            _version = -1;
            _size = size;
            _sink.Clear();

            // 版本号先记下，Commit 时才真正生效；构建失败时它保持 -1。
            _pendingVersion = version;
            return _sink;
        }
    }

    /// <summary>
    /// 构建成功，提交。
    /// </summary>
    public void Commit()
    {
        lock (_gate)
        {
            if (!_building)
                return;

            _version = _pendingVersion;
            _building = false;
            _pendingVersion = -1;
        }
    }

    /// <summary>
    /// 放弃本次构建（异常路径调用），缓存保持无效，下次必然重建。
    /// </summary>
    public void Abort()
    {
        lock (_gate)
        {
            _building = false;
            _version = -1;
            _pendingVersion = -1;
            _sink.Clear();
        }
    }

    /// <summary>
    /// 显式失效（容器改尺寸、控件被复用等外部原因）。
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            if (!_building)
                _version = -1;
        }
    }
}
