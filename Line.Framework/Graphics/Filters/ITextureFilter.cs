namespace Line.Framework.Graphics.Filters;

/// <summary>
/// 纹理滤镜：输入一张纹理，输出一张纹理（<b>GPU 端</b>，在渲染线程上调用）。
/// <para>
/// 与具体效果无关的抽象：滤镜自己管着色器 / 管线 / 离屏目标，调用方（例如 UI 的
/// <c>FilterContainer</c>）只负责把上一级的纹理喂进来、拿结果。
/// </para>
/// <para>
/// <b>版本</b>：参数改了就把 <see cref="Version"/> +1 —— 管线据此判断「从这一级开始要重算」，
/// 前面的级继续复用缓存输出。
/// </para>
/// </summary>
public interface ITextureFilter : IDisposable
{
    /// <summary>滤镜名（调试/显示）。</summary>
    string Name { get; }

    /// <summary>是否启用（禁用的滤镜在管线里直通：不跑 GPU 也不占输出纹理）。</summary>
    bool Enabled { get; set; }

    /// <summary>参数版本：参数改动时 +1。</summary>
    long Version { get; }

    /// <summary>
    /// 处理 <paramref name="input"/>，返回结果纹理。
    /// <para>
    /// 实现应尽量复用自己上一张输出纹理（只在输入尺寸变化时重建），并保证返回的纹理
    /// 在下次 <see cref="Apply"/> 之前有效。
    /// </para>
    /// </summary>
    ITexture Apply(IGraphicsDevice device, ITexture input);
}
