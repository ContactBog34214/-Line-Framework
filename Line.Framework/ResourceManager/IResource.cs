namespace Line.Framework.Resource;

public interface IResource : IDisposable
{
    bool IsLoaded { get; }

    /// <summary>
    /// 是否允许被自动释放。
    /// <para>
    /// <b>为 <c>false</c> 的资源永远不进自动回收</b>（
    /// <see cref="ResourceManager.ReleaseIdleResources"/> 会跳过它）。
    /// 用于「重载代价远大于占用的显存」的资源 —— 字体是最典型的：
    /// 释放后再用要重新解析整个 TTF 并重建全部已用字形纹理，
    /// CJK 字体是几十秒级，而省下的显存只有几 MB。
    /// </para>
    /// <para>
    /// <b>只约束自动回收</b>：显式 <see cref="Release"/>、以及
    /// <see cref="ResourceManager.Dispose"/> 时的整体释放不受影响 ——
    /// 否则关不掉、也退不出去。
    /// </para>
    /// <para>
    /// 接口里只声明 getter：C# 接口成员的 setter 不能带
    /// <c>protected</c>，实现类自己声明成
    /// <c>public bool CanBeFree { get; protected set; }</c> 即可
    ///（由资源类而非调用方决定，调用方不该能随手改）。
    /// </para>
    /// </summary>
    bool CanBeFree { get; }

    /// <summary>
    /// 取「使用句柄」。类型由资源类决定（纹理 → ResourceSetArg，字体 → Font），
    /// 不是资源对象本身 —— 需要对象请用 <see cref="ResourceManager.GetResourceObject"/>。
    /// </summary>
    object GetHandle();

    /// <summary>加载（或重载）资源。实现必须是同步完成的（内部零 await）。</summary>
    Task Load();

    /// <summary>释放底层资源，保留对象本身以便再次加载。</summary>
    Task Release();
}
