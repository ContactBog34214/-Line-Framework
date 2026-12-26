using System.Collections.Concurrent;

namespace Line.Framework.UI;

/// <summary>
/// 「Context 能力」的统一取用入口：控件从 <see cref="UIContext"/> 取由环境（模块）设置的服务
/// —— 资源管理器（<see cref="Line.Framework.Resource.IResourceProvider"/>）、主题清单等。
/// <para>
/// 找不到时<b>不抛异常</b>：只记一次警告（每种能力只警告一次），返回 <c>false</c>；
/// 由调用方（控件）决定后续行为 —— 通常是置 <c>ContentIncomplete</c> 并这一帧不渲染，
/// 等 Context 之后补上就自动恢复。
/// </para>
/// </summary>
public static class ContextCapabilities
{
    private static readonly ConcurrentDictionary<Type, byte> warned = new();

    /// <summary>
    /// 从 <paramref name="context"/> 取能力 <typeparamref name="T"/>；
    /// 取不到时记一次警告（每种能力全局只警告一次）并返回 <c>false</c>。
    /// </summary>
    /// <param name="context">查找起点（沿父容器链 / 回退链向上找）。</param>
    /// <param name="value">找到时带出能力对象；找不到时为 <c>default</c>。</param>
    /// <param name="consumer">报告里显示的消费方名字（通常是控件名），仅用于第一条警告。</param>
    public static bool TryGet<T>(UIContext context, out T value, string consumer = null)
    {
        if (context != null && context.TryGet<T>(out value))
            return true;

        value = default;
        WarnOnce<T>(consumer);
        return false;
    }

    /// <summary>
    /// 记录一次「缺少能力」警告。<b>每种能力全局只记一次</b>（之后的缺失直接静默），
    /// 避免一屏控件逐帧刷屏。
    /// </summary>
    public static void WarnOnce<T>(string consumer = null)
    {
        if (!warned.TryAdd(typeof(T), 0))
            return;

        string who = string.IsNullOrEmpty(consumer) ? "(unknown)" : consumer;
        Log.Warning(
            $"[Context] {who}: no {typeof(T).Name} found in Context; resource-dependent content "
                + "will not render until one is provided (set it on the root container's Context, "
                + "e.g. UIModule / ResourceModule puts IResourceProvider there).",
            foldKey: $"Context.Missing.{typeof(T).FullName}"
        );
    }
}
