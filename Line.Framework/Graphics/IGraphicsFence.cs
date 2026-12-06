namespace Line.Framework.Graphics;

/// <summary>
/// GPU 提交完成的同步点。
/// <para>
/// 它对应「某一次具体提交」，而不是整个设备：等待它只保证那次提交之前的
/// 命令完成，不会像 <see cref="IGraphicsDevice.WaitForIdle"/> 那样把整条
/// 管线打空。延迟释放资源时应当等覆盖它最后一次使用的 fence，而不是
/// 每帧让设备空闲。
/// </para>
/// <para>
/// 同一个队列上的提交是有序的，因此「等待较晚提交的 fence」同时意味着
/// 更早的提交都已完成 —— 不需要为每个资源单独建 fence。
/// </para>
/// </summary>
public interface IGraphicsFence : IDisposable
{
    /// <summary>是否已经完成（非阻塞查询）。</summary>
    bool IsSignaled { get; }

    /// <summary>阻塞直到该次提交完成。</summary>
    void Wait();
}

/// <summary>
/// 可选能力：设备支持「提交命令并取得完成 fence」。
/// <para>
/// 不是所有后端都能把 fence 与提交解耦（SDL3 的 fence 是提交时取得的），
/// 所以用独立接口表达，而不是塞进 <see cref="IGraphicsDevice"/>。
/// 不支持时调用方应退回 <see cref="IGraphicsDevice.DisposeWhenIdle"/>
/// 或 <see cref="IGraphicsDevice.WaitForIdle"/>。
/// </para>
/// </summary>
public interface IGraphicsDeviceFences
{
    /// <summary>
    /// 提交命令列表，并返回与这次提交关联的 fence。
    /// <para>
    /// 返回 <c>null</c> 表示本次提交无法取得 fence（后端限制或提交失败）；
    /// 命令本身是否提交成功不由返回值表达，调用方不应据此重试提交。
    /// </para>
    /// </summary>
    /// <param name="commandList">已录制完成的命令列表。</param>
    IGraphicsFence SubmitCommandsAndAcquireFence(ICommandList commandList);
}
