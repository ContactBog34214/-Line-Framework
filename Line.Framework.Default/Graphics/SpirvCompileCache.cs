using System.Collections.Concurrent;
using Line.Framework.Graphics;
using Veldrid.SPIRV;

namespace Line.Framework.Default.Graphics;

/// <summary>
/// GLSL → SPIR-V 编译缓存（按 阶段 + 处理后的源码 缓存）。
/// <para>
/// glslang 编译一个着色器要 100ms 上下 —— 这放进帧里就是一次肉眼可见的卡顿。
/// 迁移时着色器本来要「旧后端→新后端」重建一遍，同一份源码会被反复编译；
/// 这里按「阶段 + 源码」缓存结果，并配合 <see cref="VGpu.VGraphicsDevice.Switch"/>
/// 里的后台预编译（<see cref="VGpu.VGpuResourceEntry.Prewarm"/>）把编译挪到迁移开始之前，
/// 让迁移分片里只剩一次字典查找。
/// </para>
/// </summary>
internal static class SpirvCompileCache
{
    private static readonly ConcurrentDictionary<string, byte[]> cache = new();

    /// <summary>取编译结果；没有就现场编译并缓存。</summary>
    internal static byte[] CompileOrGet(ShaderStage stage, string source)
    {
        var key = ((int)stage).ToString() + "\n" + source;

        if (cache.TryGetValue(key, out var existing))
            return existing;

        var compiled = Compile(stage, source);
        return cache.GetOrAdd(key, compiled);
    }

    /// <summary>实际调用 glslang（不经缓存；只在 <see cref="CompileOrGet"/> 未命中时用）。</summary>
    internal static byte[] Compile(ShaderStage stage, string source)
    {
        var vkStage =
            stage == ShaderStage.Vertex
                ? global::Veldrid.ShaderStages.Vertex
                : global::Veldrid.ShaderStages.Fragment;

        return SpirvCompilation
            .CompileGlslToSpirv(source, fileName: null, vkStage, GlslCompileOptions.Default)
            .SpirvBytes;
    }
}
