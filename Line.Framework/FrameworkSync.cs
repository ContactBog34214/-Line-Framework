using System.Runtime.CompilerServices;


namespace Line.Framework;

/// <summary>
/// 框架内部共享的同步门。
/// <para>
/// UI 树与 DepthScope 场景树互有引用（<c>ScopeView</c> / <c>ScopeScreen</c>），
/// 共用一个可重入的门可以从根上消除锁顺序死锁；所有会访问跨对象结构的入口都走它。
/// 纯数据类型的独立同步（<c>DynamicValue</c>、集合等）使用自己的锁，且不会在持有
/// 自己的锁时回调外部代码。
/// </para>
/// </summary>
public static class FrameworkSync
{
    public static readonly Lock Gate = new();
}
