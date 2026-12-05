using System.Diagnostics;

namespace Line.Framework.Default.App.Modules.Graphics
{
    /// <summary>
    /// 渲染线程：GPU 设备所属的线程。
    /// <para>
    /// 它没有任何特殊形态 —— <see cref="Do"/> 就是「画一帧」，和别的线程一样
    /// 由 <see cref="Application.OnProcess"/> 按 <see cref="AppThread.Interval"/> 定拍。
    /// </para>
    /// <para>
    /// <b>它声明了 <see cref="AppThread.RequiresOwnThread"/></b>：GPU 设备与
    /// 交换链绑定在「创建设备的那条线程」上，换线程调 GPU 是未定义行为。
    /// 所以两种模式下它都在自己的线程上执行 ——
    /// </para>
    /// <list type="bullet">
    /// <item><b>多线程模式</b>：应用循环到点投递一帧，发起后不等，各跑各的。</item>
    /// <item><b>单线程模式</b>：应用循环投递并<b>等这一帧画完</b>，再轮到下一条线程，
    ///       串行顺序成立而线程归属不变。</item>
    /// </list>
    /// <para>
    /// <b>由 <see cref="GPUModule"/> 创建并拥有</b>，注册给
    /// <see cref="Application"/> 只是为了「统一停止」：模块自己知道怎么起、
    /// 怎么停，Application 不需要理解渲染。
    /// </para>
    /// </summary>
    public sealed class RenderWorkerThread : AppThread
    {
        /// <summary>
        /// GPU 设备与交换链绑定在创建设备的那条线程上 —— 换线程调 GPU
        /// 是未定义行为，所以它要求在自己的线程上执行。
        /// </summary>
        public override bool RequiresOwnThread => true;

        /// <summary>
        /// 渲染是固定节拍的活：一旦某帧多花了时间，就把它从下一帧的等待里扣掉，
        /// 让帧率稳定在 <see cref="AppThread.Interval"/> 对应的目标上。
        /// </summary>
        public override bool CompensateExtraTime => true;

        /// <summary>
        /// 每轮的主体工作。由渲染模块通过 <see cref="SetTick"/> 注入。
        /// <para>
        /// 用回调而不是继承：线程不该知道「渲染什么」，
        /// 否则每加一种渲染器都要派生一个新线程。
        /// </para>
        /// </summary>
        private Func<CancellationToken, Task> tick;

        /// <summary>是否已经启动过（防重复 Start 造成重复注册）。</summary>
        private bool started;

        /// <summary>
        /// 创建渲染线程。
        /// <para>
        /// <b><see cref="System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"/></b>
        /// 是必需的：<see cref="AppThread.Priority"/> 声明为 <c>required</c>，
        /// 而正常写法要求调用方在对象初始化器里给值。渲染线程的优先级是固定的
        /// （100，低于窗口事件泵），没必要让每个调用方重复写一遍，
        /// 因此在这里一次性设好并声明「这个构造器已经满足了 required 成员」。
        /// </para>
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public RenderWorkerThread()
        {
            Priority = 100;
            Interval = TimeSpan.FromMilliseconds(1);
        }

        /// <summary>
        /// 设置每轮要做的事。<b>必须在开始派发之前调用。</b>
        /// </summary>
        public void SetTick(Func<CancellationToken, Task> onTick) => tick = onTick;

        /// <summary>
        /// 注册并<b>启动线程</b>，等它就绪（<see cref="AppThread.ThreadId"/> 可用）。
        /// <para>
        /// 这里是唯一「注册期就建线程」的地方：GPU 模块随后要在这条线程上
        /// 创建设备，所以不能等第一次派发才懒创建。
        /// </para>
        /// <para>
        /// 「就绪」= 线程已经跑起来了，<b>不是</b>「已经画过一帧」——此刻设备还
        /// 不存在，<see cref="Do"/> 什么也做不了。所以等 <see cref="AppThread.StartWorker"/>。
        /// </para>
        /// </summary>
        /// <param name="app">
        /// 所属应用。<b>必须显式传入</b>：本方法在模块的 <c>Init</c> 里调用，
        /// 那时 <see cref="AppThread.TargetApplication"/> 还是 null（它由
        /// <see cref="Application.RegisterThreads"/> 赋值）。
        /// </param>
        public void Start(Application app)
        {
            if (app == null)
                throw new ArgumentNullException(
                    nameof(app),
                    "RenderWorkerThread.Start needs the Application; TargetApplication is "
                        + "not set until RegisterThreads runs."
                );

            if (started)
                throw new InvalidOperationException(
                    $"{Name} has already been started; create a new instance instead."
                );

            started = true;
            app.RegisterThreads([this]);

            if (!StartWorker(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException(
                    $"{Name} did not become ready within 5s (thread failed to start)."
                );
        }

        protected internal override void OnStart() { }

        /// <summary>
        /// <b>一轮 = 一帧</b>。定拍由 <see cref="Application.OnProcess"/> 负责
        /// （多线程模式下发起后不等，单线程模式下等这一帧画完）。
        /// </summary>
        protected internal override Task Do(CancellationToken token)
        {
            // 阻塞等待这一帧画完，不要 await：GPU 调用必须留在同一线程上。
            tick?.Invoke(token).GetAwaiter().GetResult();
            return Task.CompletedTask;
        }

        protected override void OnDispose() { }
    }
}
