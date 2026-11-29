namespace Line.Framework.Default.App
{
    /// <summary>
    /// 精确等待工具。
    /// <para>
    /// 单独抽出来是因为两条路径都要用：<see cref="AppThread"/> 的独占循环，
    /// 以及 <see cref="Application"/> 自己的调度循环。放在任一方的
    /// <c>protected</c> 里，另一方就只能复制一份。
    /// </para>
    /// </summary>
    public static class ThreadWaiter
    {
        /// <summary>
        /// 档位 → 自旋阈值。
        /// <para>
        /// 数值集中在这里：改档位语义只需动这一处。
        /// </para>
        /// </summary>
        public static TimeSpan SpinThresholdOf(ThreadWaitMode mode) =>
            mode switch
            {
                // 即时：进入 7ms 就开始自旋，等 10ms 量级的节拍也能踩准。
                ThreadWaitMode.Immediate => TimeSpan.FromMilliseconds(7),
                // 标准：2ms —— 覆盖 Linux 定时器粒度（通常 1~4ms）带来的抖动。
                ThreadWaitMode.Standard => TimeSpan.FromMilliseconds(2),
                // 节能：从不自旋。
                _ => TimeSpan.Zero,
            };

        /// <summary>
        /// 精确等待到 <paramref name="target"/>。
        /// <para>
        /// <b>为什么不能只用 <c>Thread.Sleep</c></b>：Linux 上它受系统定时器
        /// 粒度限制（常见 1ms 或 4ms），请求 1.04ms 会被舍入，导致节拍在
        /// 1ms / 2ms 之间反复跳。对渲染无所谓，但对「每轮耗时」这类要拿来
        /// 画柱状图的量，会直接表现成锯齿。
        /// </para>
        /// <para>
        /// 做法是<b>粗睡 + 自旋</b>：先睡到距离目标 <paramref name="spinThreshold"/>
        /// 以内，剩下的用 <see cref="System.Threading.SpinWait"/> 补齐。
        /// 自旋期间占满一个核 —— 所以阈值大小就是「精度换 CPU」的旋钮。
        /// </para>
        /// </summary>
        /// <param name="clock">计时基准。</param>
        /// <param name="target">目标时刻（相对于 <paramref name="clock"/>）。</param>
        /// <param name="spinThreshold">进入自旋的距离；<see cref="TimeSpan.Zero"/> 表示不自旋。</param>
        /// <param name="token">取消令牌；自旋中也会检查。</param>
        /// <returns><c>true</c> 表示已到达目标；<c>false</c> 表示被取消。</returns>
        public static bool Until(
            System.Diagnostics.Stopwatch clock,
            TimeSpan target,
            TimeSpan spinThreshold,
            CancellationToken token
        )
        {
            // 不自旋：直接睡到点，全程不碰 CPU。
            if (spinThreshold <= TimeSpan.Zero)
            {
                while (true)
                {
                    if (token.IsCancellationRequested)
                        return false;

                    var remaining = target - clock.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        return true;

                    try
                    {
                        Thread.Sleep(remaining);
                    }
                    catch (ThreadInterruptedException)
                    {
                        return false;
                    }
                }
            }

            while (true)
            {
                if (token.IsCancellationRequested)
                    return false;

                var remaining = target - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return true;

                // 差得还多：先让出 CPU 睡一段，留出阈值余量。
                if (remaining > spinThreshold)
                {
                    var sleep = remaining - spinThreshold;
                    try
                    {
                        Thread.Sleep(sleep);
                    }
                    catch (ThreadInterruptedException)
                    {
                        return false;
                    }
                    continue;
                }

                // 进入自旋区：SpinWait 会在适当时机自己 yield，
                // 既比裸 while 省电，又比 Sleep 精确。
                SpinWait sw = default;
                while (clock.Elapsed < target)
                {
                    if (token.IsCancellationRequested)
                        return false;

                    sw.SpinOnce();
                }
                return true;
            }
        }
    }
}
