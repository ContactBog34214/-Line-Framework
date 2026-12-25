namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// 所有 VGPU 资源壳共有的内部入口：拿到自己的条目。
/// <para>
/// 壳本身只持有 <see cref="VGpuResourceEntry"/>，后端对象与迁移状态都放在条目里。
/// 外部调用方不应该看到这个接口 —— 壳对外只暴露它实现的那套 <c>IGraphics</c> 接口。
/// </para>
/// </summary>
internal interface IVGpuResource
{
    VGpuResourceEntry Entry { get; }
}
