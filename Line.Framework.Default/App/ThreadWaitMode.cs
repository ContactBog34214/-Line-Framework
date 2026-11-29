namespace Line.Framework.Default.App
{
    /// <summary>
    /// 线程等待（休眠）策略。
    /// <para>
    /// 决定「离目标时刻还有多久就停止睡眠、开始自旋」。自旋能提高节拍精度，
    /// 代价是自旋期间占满一个核。
    /// </para>
    /// <para>
    /// 三档的差别只在<b>这个阈值</b>上，其余逻辑（粗睡 + 自旋）完全相同。
    /// </para>
    /// </summary>
    public enum ThreadWaitMode
    {
        /// <summary>
        /// 即时：进入 7ms 就开始自旋。
        /// <para>
        /// 适合「延迟比 CPU 更值钱」的场景 —— 交互式应用、音游、
        /// 需要亚毫秒输入响应的东西。代价是每个等待中的线程都可能吃掉一个核。
        /// </para>
        /// </summary>
        Immediate,

        /// <summary>
        /// 标准：2ms 内才自旋（默认）。
        /// <para>
        /// 折中档：既覆盖了 Linux 定时器粒度（通常 1~4ms）带来的抖动，
        /// 又不会让线程长时间空转。
        /// </para>
        /// </summary>
        Standard,

        /// <summary>
        /// 节能：从不自旋，全程 <see cref="System.Threading.Thread.Sleep(TimeSpan)"/>。
        /// <para>
        /// 精度受内核定时器粒度限制（实测会在 1~2ms 之间跳），
        /// 但 CPU 占用最低。适合后台服务、省电场景。
        /// </para>
        /// </summary>
        PowerSaving,
    }
}
