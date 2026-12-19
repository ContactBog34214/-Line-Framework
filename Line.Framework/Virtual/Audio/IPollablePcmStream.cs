namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 可轮询的 PCM 字节流：在普通 <see cref="Stream"/> 语义之外，把「暂时没数据（欠载）」
/// 与「数据源真正结束」区分开。
/// <para>
/// <b>为什么需要它</b>：普通 <see cref="Stream.Read"/> 返回 0 会被当成 EOF；而输入采集流
/// 在混音回调里被读取时经常出现「这一下还没采到帧」的欠载情况——如果此时阻塞等待
/// （或误判成结束），会卡住混音线程（它持有混音锁），连带阻塞读电平/位置的其他线程。
/// </para>
/// </summary>
public interface IPollablePcmStream
{
    /// <summary>
    /// 非阻塞读取当前可用数据。返回读到的字节数；0 表示<b>暂时</b>没有数据
    ///（不是结束，见 <see cref="IsEnded"/>）。
    /// </summary>
    int PollRead(Span<byte> destination);

    /// <summary>数据源是否已经真正结束（不会再有数据到来；缓冲里的已读完后为 true）。</summary>
    bool IsEnded { get; }
}
