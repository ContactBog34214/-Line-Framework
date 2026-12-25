namespace Line.Framework.Default.App
{
    /// <summary>
    /// 精确等待工具。
    /// <para>
    /// 单独抽出来是因为两处都要用：<see cref="Application"/> 的调度循环，
    /// 以及 <see cref="AppThread.HibernateUntil"/>（线程侧按需精确等待）。放在
    /// 任一方的 <c>protected</c> 里，另一方就只能复制一份。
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
            };        /// <summary>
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
        /// <param name="wakeup">
        /// 可选的提前唤醒信号：置位就立即返回（即使还没到 <paramref name="target"/>）。
        /// 调用方负责在本次等待前 <see cref="ManualResetEventSlim.Reset"/>。
        /// </param>
        /// <returns><c>true</c> 表示已到达目标（或被提前唤醒）；<c>false</c> 表示被取消。</returns>
        public static bool Until(
            System.Diagnostics.Stopwatch clock,
            TimeSpan target,
            TimeSpan spinThreshold,
            CancellationToken token,
            ManualResetEventSlim wakeup = null
        )
        {
            // 不自旋：直接睡到点，全程不碰 CPU。
            if (spinThreshold <= TimeSpan.Zero)
            {
                while (true)
                {
                    if (token.IsCancellationRequested)
                        return false;

                    if (wakeup != null && wakeup.IsSet)
                        return true;

                    var remaining = target - clock.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        return true;

                    try
                    {
                        // 不足 1ms 的部分没法用 Sleep 表达（Sleep 只有整毫秒）——
                        // 请求 0 会直接返回、请求 1 又会过冲，所以让出去后立刻重判。
                        int ms = (int)remaining.TotalMilliseconds;
                        if (wakeup != null)
                        {
                            if (wakeup.Wait(ms > 0 ? ms : 0))
                                return true;
                        }
                        else
                        {
                            Thread.Sleep(ms > 0 ? ms : 0);
                        }
                    }
                    catch (ThreadInterruptedException)
                    {
                        return false;
                    }
                }
            }

            // 自旋用的 pause 次数，逐次加大以减少循环开销（上限 64：
            // 一次 pause 是几十纳秒量级，64 次也才几微秒，不会越过目标）。
            int pause = 1;

            while (true)
            {
                if (token.IsCancellationRequested)
                    return false;

                if (wakeup != null && wakeup.IsSet)
                    return true;

                var remaining = target - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return true;

                // 差得还多：先睡一段，留给自旋一个阈值余量。
                //
                // <b>必须向下取整到整毫秒</b>。Thread.Sleep 只接受整毫秒，
                // 传 1.4ms 实际会睡 ≥2ms（.NET 会向上取整）——
                // 于是「本想留 2ms 自旋余量」变成「醒来已经过冲」。表现是
                // 目标 0.2ms 却稳定跑在 1.0~1.1ms，而且越靠近目标越准不了。
                if (remaining > spinThreshold)
                {
                    int ms = (int)(remaining - spinThreshold).TotalMilliseconds;

                    if (ms >= 1)
                    {
                        try
                        {
                            if (wakeup != null)
                            {
                                if (wakeup.Wait(ms))
                                    return true;
                            }
                            else
                            {
                                Thread.Sleep(ms);
                            }
                        }
                        catch (ThreadInterruptedException)
                        {
                            return false;
                        }
                        continue;
                    }

                    // 剩下的不足 1ms，睡不了 —— 直接落到下面的自旋。
                }

                // 进入自旋区。<b>只做纯暂停，绝不礼让</b>。
                //
                // 这里曾经用 `SpinWait.SpinOnce()`，那是为「锁竞争」设计的序列：
                // 前约 10 次 Thread.SpinWait，之后每次 Thread.Sleep(0)（放弃时间片），
                // 并且每 20 次插一次 Thread.Sleep(1)。
                //
                // 在毫秒以下量级的节拍上那个 Sleep(1) 是致命的：Linux 上它
                // 至少睡 1ms（还要加 hrtimer slack），于是
                //   - 目标 0.2ms → 实测 ~1.1ms（撞上 Sleep(1)）
                //   - 目标 1.04ms → 实测也是 ~1.1ms
                // 表现为「图表一条平线、永远到不了 0.2」，而且跟目标值无关。
                //
                // Thread.SpinWait 走的是 CPU 的 pause 指令：占住时间片不放弃，
                // 因此能真正踩到亚毫秒。代价是这段时间一个核在空转 ——
                // 这正是自旋区本来就要付的账，只是过去还被礼让拖慢了。
                while (clock.Elapsed < target)
                {
                    if (token.IsCancellationRequested)
                        return false;

                    if (wakeup != null && wakeup.IsSet)
                        return true;

                    Thread.SpinWait(pause);
                    if (pause < 64)
                        pause++;
                }
                return true;
            }
        }
    }
}
