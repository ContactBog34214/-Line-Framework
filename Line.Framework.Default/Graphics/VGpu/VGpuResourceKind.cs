namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// VGPU 托管的资源种类（用于资源表查询与诊断）。
/// </summary>
public enum VGpuResourceKind
{
    Texture,
    Buffer,
    Sampler,
    Shader,
    TextureView,
    RenderTarget,
    Pipeline,
    ResourceLayout,
    ResourceSet,
    CommandList,
    Swapchain,
}
