using Line.Framework.Graphics;

namespace Line.Framework.Default.Graphics.VGpu;

/// <summary>
/// 「拆壳」工具：把调用方传进来的资源参数还原成后端对象。
/// <para>
/// 调用方拿到的一切资源都是壳；后端只认自己的对象。凡是把资源传给后端的地方
/// （创建资源时引用别的资源、命令列表绑定）都必须先过这里。
/// </para>
/// <para>
/// 传进来的如果不是壳（例如本来就是后端对象），原样返回 —— 兼容直接混用。
/// </para>
/// </summary>
internal static class VGpuUnwrap
{
    internal static T Res<T>(T resource)
        where T : class
    {
        if (resource is null)
            return null;

        if (resource is IVGpuResource handled)
        {
            // 迁移重建期间：依赖要解析到「它在目标设备上的对象」而不是当前（旧）句柄。
            return VGraphicsDevice.InMigrationRebuild
                ? (T)handled.Entry.ResolvePending()
                : (T)handled.Entry.Resolve();
        }

        return resource;
    }

    internal static ResourceBinding Binding(ResourceBinding binding)
    {
        if (binding.Texture is not null)
            return ResourceBinding.FromTextureSampler(
                Res(binding.Texture),
                Res(binding.Sampler)
            );

        if (binding.Buffer is not null)
            return ResourceBinding.FromBuffer(Res(binding.Buffer));

        return binding;
    }
}
