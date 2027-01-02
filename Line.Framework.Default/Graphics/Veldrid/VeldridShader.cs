using Line.Framework.Graphics;
using Veldrid;
using Veldrid.SPIRV;
using TedToolkit.Annotations.Documentations;
using TedToolkit.Assertions;

namespace Line.Framework.Default.Graphics.Veldrid;

public sealed class VeldridShader : IShader
{
    internal readonly Shader shader;

    public string Name => shader.Name;

    public string EntryPoint => shader.EntryPoint;
    public ShaderStage Stage { get; }

    public void Dispose()
    {
        shader?.Dispose();
    }

    internal VeldridShader(Shader _s)
    {
        shader = _s;
        Stage = VeldridConverter.ConvertShaderStage(_s.Stage);
    }

    internal static ShaderStages GetStages(ShaderStage stage)
    {
        switch (stage)
        {
            case ShaderStage.Vertex:
                return ShaderStages.Vertex;
            case ShaderStage.Fragment:
                return ShaderStages.Fragment;
            default:
                throw new NotSupportedException();
        }
    }

    internal static ShaderStage GetStages(ShaderStages stage)
    {
        switch (stage)
        {
            case ShaderStages.Vertex:
                return ShaderStage.Vertex;
            case ShaderStages.Fragment:
                return ShaderStage.Fragment;
            default:
                throw new NotSupportedException();
        }
    }
}

public static partial class VeldridConverter
{
    //ShaderDescription
    public static global::Veldrid.ShaderDescription ConvertShaderDescription(
        ShaderCreateInfo createInfo
    )
    {
        return new()
        {
            EntryPoint = createInfo.EntryPoint,
            Stage = VeldridShader.GetStages(createInfo.Stage),
            ShaderBytes = createInfo.Bytes,
        };
    }

    public static ShaderCreateInfo ConvertShaderDescription(global::Veldrid.ShaderDescription des)
    {
        return new()
        {
            EntryPoint = des.EntryPoint,
            Stage = VeldridShader.GetStages(des.Stage),
            Bytes = des.ShaderBytes,
        };
    }

    //ShaderStage
    public static global::Veldrid.ShaderStages ConvertShaderStage(ShaderStage stage)
    {
        return stage switch
        {
            ShaderStage.Vertex => global::Veldrid.ShaderStages.Vertex,

            ShaderStage.Fragment => global::Veldrid.ShaderStages.Fragment,

            _ => throw new NotSupportedException($"Unsupported shader stage: {stage}"),
        };
    }

    public static ShaderStage ConvertShaderStage(global::Veldrid.ShaderStages stage)
    {
        return stage switch
        {
            global::Veldrid.ShaderStages.Vertex => ShaderStage.Vertex,

            global::Veldrid.ShaderStages.Fragment => ShaderStage.Fragment,

            _ => throw new NotSupportedException($"Unsupported Veldrid shader stage: {stage}"),
        };
    }

    /// <exception cref="ArgumentException"><paramref name="stages"/> 为空或包含不支持阶段。</exception>
    public static global::Veldrid.ShaderStages ConvertShaderStages(
        [BeNonEmptyFlagsPrecondition(exceptionType: typeof(ArgumentException))] ShaderStage stages
    )
    {
        stages.Must().BeNonEmptyFlags();
        const ShaderStage Known = ShaderStage.Vertex | ShaderStage.Fragment;
        if ((stages & ~Known) != 0)
            throw new ArgumentOutOfRangeException(
                nameof(stages),
                stages,
                "Contains stages unsupported by this framework."
            );
        global::Veldrid.ShaderStages result = global::Veldrid.ShaderStages.None;
        if ((stages & ShaderStage.Vertex) != 0)
            result |= global::Veldrid.ShaderStages.Vertex;
        if ((stages & ShaderStage.Fragment) != 0)
            result |= global::Veldrid.ShaderStages.Fragment;
        return result;
    }

    public static ShaderStage ConvertShaderStages(global::Veldrid.ShaderStages stages)
    {
        const global::Veldrid.ShaderStages Unsupported =
            global::Veldrid.ShaderStages.Geometry
            | global::Veldrid.ShaderStages.TessellationControl
            | global::Veldrid.ShaderStages.TessellationEvaluation
            | global::Veldrid.ShaderStages.Compute;
        if ((stages & Unsupported) != 0)
            throw new NotSupportedException(
                $"ShaderStages contains unsupported stage(s): {stages & Unsupported}."
            );
        ShaderStage result = ShaderStage.None;
        if ((stages & global::Veldrid.ShaderStages.Vertex) != 0)
            result |= ShaderStage.Vertex;
        if ((stages & global::Veldrid.ShaderStages.Fragment) != 0)
            result |= ShaderStage.Fragment;
        return result;
    }

    //ShaderSet
    /// <summary>
    /// 着色器集合 + 顶点布局。
    /// <para>
    /// Veldrid 约定 <c>Shaders[0] = vertex</c>、<c>Shaders[1] = fragment</c>，
    /// 因此这里按 <see cref="IShader.Stage"/> 归位，而不是信任传入顺序 ——
    /// 顺序传反了不会报错，只会画出完全错误的结果。
    /// </para>
    /// </summary>
    public static global::Veldrid.ShaderSetDescription ConvertShaderSetDescription(
        Framework.Graphics.ShaderSetDescription des
    )
    {
        if (des.Shaders is not { Length: > 0 })
            throw new ArgumentException(
                "ShaderSetDescription.Shaders is empty. A graphics pipeline requires "
                    + "both a vertex and a fragment shader.",
                nameof(des)
            );

        global::Veldrid.Shader vertex = null;
        global::Veldrid.Shader fragment = null;

        foreach (var s in des.Shaders)
        {
            if (s is not VeldridShader vs)
                throw new ArgumentException(
                    $"Shader {s?.GetType().Name ?? "null"} is not a VeldridShader.",
                    nameof(des)
                );

            if (vs.shader is null)
                throw new ArgumentException(
                    "Shader wrapper holds a null underlying Veldrid.Shader.",
                    nameof(des)
                );

            switch (vs.Stage)
            {
                case ShaderStage.Vertex:
                    if (vertex is not null)
                        throw new ArgumentException(
                            "ShaderSetDescription declares more than one vertex shader.",
                            nameof(des)
                        );
                    vertex = vs.shader;
                    break;

                case ShaderStage.Fragment:
                    if (fragment is not null)
                        throw new ArgumentException(
                            "ShaderSetDescription declares more than one fragment shader.",
                            nameof(des)
                        );
                    fragment = vs.shader;
                    break;

                default:
                    throw new NotSupportedException($"Shader stage {vs.Stage} is not supported.");
            }
        }

        if (vertex is null || fragment is null)
            throw new ArgumentException(
                $"ShaderSetDescription must contain both stages "
                    + $"(vertex: {(vertex is null ? "missing" : "ok")}, "
                    + $"fragment: {(fragment is null ? "missing" : "ok")}).",
                nameof(des)
            );

        if (des.VertexLayouts is null)
            throw new ArgumentException(
                "ShaderSetDescription.VertexLayouts is null. "
                    + "Assign an empty array if the pipeline binds no vertex buffers.",
                nameof(des)
            );

        return new()
        {
            // 顺序固定：0 = vertex, 1 = fragment
            Shaders = [vertex, fragment],
            VertexLayouts = [.. des.VertexLayouts.Select(ConvertVertexLayoutDescription)],
        };
    }
}

public sealed partial class VeldridResourceFactory
{
    public IShader CreateShader(ShaderCreateInfo createInfo)
    {
        var description = VeldridConverter.ConvertShaderDescription(createInfo);

        // Veldrid.SPIRV 只接受 SPIR-V 二进制。上游传 GLSL 源码时
        // （SDL3 路径自己会编）在这里补一次编译，
        // 让两个后端能吃完全相同的 ShaderCreateInfo。
        if (ShaderFormatSniffer.Detect(createInfo.Bytes) == ShaderFormatSniffer.Kind.Glsl)
        {
            // 校验：抽象层约定所有资源都在 set 0（Veldrid 的
            // ResourceBindingModel.Default 按 ResourceLayouts 下标分配 set。
            // set = 1 之类在多布局管线里是合法的（例如着色器容器把材质 UBO
            // 单独放一个布局），但若管线没有对应数量的布局，资源就会静默采样
            // 到 0。这里只做一条 Debug 提示，真正的约定是
            // 「set 编号 = 管线 ResourceLayouts 的下标」。
            WarnOnNonZeroSet(createInfo);

            description = new global::Veldrid.ShaderDescription(
                description.Stage,
                CompileGlslToSpirv(createInfo),
                description.EntryPoint
            );
        }

        // 用 Veldrid 核心的 CreateShader，而不是 Veldrid.SPIRV 的单参
        // CreateFromSpirv —— 后者是 compute 专用路径，传顶点/片元会失败。
        // Vulkan 后端直接接受 SPIR-V 字节；其他后端要交叉编译时另走
        // CreateFromSpirv(vertex, fragment) 成对重载。
        var shader = dev.ResourceFactory.CreateShader(description);
        try
        {
            return new VeldridShader(shader);
        }
        catch
        {
            shader?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 检查 GLSL 里是否出现非 0 的 <c>set = N</c>，出现则记一条 Debug。
    /// <para>
    /// 本框架的约定是「set 编号 = 管线 <c>ResourceLayouts</c> 的下标」：
    /// 只有一个布局时资源必须写在 set 0；用了多个布局（如 ShaderContainer
    /// 把材质 UBO 放第二个布局）时 set 1 是合法的。绑定失败不会导致编译
    /// 或创建失败，只会让资源采样到 0，所以这里提示调用方核对管线布局数量。
    /// SDL3 后端会按资源种类重写 set 编号，同一份 shader 在两边都成立。
    /// </para>
    /// </summary>
    private static void WarnOnNonZeroSet(ShaderCreateInfo createInfo)
    {
        if (!Line.Framework.Log.IsEnabled(Line.Framework.LogLevel.Debug))
            return;

        var span = createInfo.Bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        string source = System.Text.Encoding.UTF8.GetString(span);

        // 必须先剥掉注释再匹配，否则注释里写的示例（例如
        // 「绝不要手写 set = 2」）会被当成真实声明，产生误报。
        source = System.Text.RegularExpressions.Regex.Replace(
            source,
            @"//[^\n]*|/\*[\s\S]*?\*/",
            string.Empty
        );

        var m = System.Text.RegularExpressions.Regex.Match(source, @"\bset\s*=\s*([1-9]\d*)");

        if (!m.Success)
            return;

        Line.Framework.Log.Debug(
            $"[Veldrid] {createInfo.Stage} shader declares 'set = {m.Groups[1].Value}'; "
                + "this maps to ResourceLayouts "
                + $"[{m.Groups[1].Value}] — make sure the pipeline provides that many layouts "
                + "(otherwise the resource samples as zero)."
        );
    }

    /// <summary>
    /// GLSL 源码 → SPIR-V 字节码（glslang）。
    /// <para>
    /// 不做 y 轴注入：Veldrid 创建设备时已设
    /// <c>PreferStandardClipSpaceYDirection</c>，与 SDL3 的约定一致，
    /// 两边都是 y 向上，无需翻转。
    /// </para>
    /// </summary>
    internal static byte[] CompileGlslToSpirv(ShaderCreateInfo createInfo)
    {
        // 去掉可能存在的 BOM，glslang 不接受
        var span = createInfo.Bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        string source = System.Text.Encoding.UTF8.GetString(span);

        try
        {
            // 走共享缓存：同一份源码只编一次（切换迁移会在后台预编译，见 SpirvCompileCache）。
            return Line.Framework.Default.Graphics.SpirvCompileCache.CompileOrGet(
                createInfo.Stage,
                source
            );
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"GLSL -> SPIR-V compilation failed (stage = {createInfo.Stage}): {ex.Message}",
                ex
            );
        }
    }
}
