using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    public abstract class AppModule : IName, IRecyclable
    {
        protected internal Application TargetApplication { get; internal set; }
        public string Name
        {
            get => this.GetType().Name;
        }

        public virtual bool Inited { get; internal set; }

        /// <summary>
        /// 模块分组（注册键）。
        /// <para>
        /// <b>同一时刻一个组只能有一个模块</b> —— 类比 gdm / greetd 都以 greeter 身份注册：
        /// 实现不同，对外身份相同，消费方按组取用，不知道也不用知道具体是哪个后端。
        /// </para>
        /// <para>
        /// 返回 <c>null</c> 表示「以自身类型为组」，即不分组（默认）。
        /// 派生模块（如 <c>SDL3GPUModule</c>）应覆盖成基类类型（<c>typeof(GPUModule)</c>）。
        /// </para>
        /// <para>
        /// 反例：不要在这里返回「接口」类型 —— 模块本身是 <see cref="AppModule"/>，
        /// 组只用来表达「谁占了这个位」，接口归属请走 Application 的服务表。
        /// </para>
        /// </summary>
        public virtual Type Group => null;

        /// <summary>
        /// 拆除前的钩子：<b>停掉自己正在跑的活，但不要释放任何资源。</b>
        /// <para>
        /// 为什么需要它：模块按逆序释放，先释放的（资源、渲染器）会销毁
        /// GPU 资源，而后释放的模块可能还在跑 —— 例如渲染 tick 仍在
        /// <c>BuildFrame</c> 里读刚被释放的纹理，表现就是「关闭时画面缺纹理」，
        /// 紧接着一次野指针访问就是 139。
        /// </para>
        /// <para>
        /// 所以拆除分两步：<b>先让所有模块停手</b>（本方法），
        /// 再依次释放（<see cref="OnDispose"/>）。
        /// </para>
        /// <para>
        /// 默认空实现。会自己起线程 / 定时器的模块应当覆盖它。
        /// </para>
        /// </summary>
        protected internal virtual void OnShutdown() { }

        internal void Dispose()
        {
            OnDispose();
            Inited = false;
            TargetApplication = null;
        }

        internal readonly Lock _addLock = new();

        protected abstract void OnDispose();

        internal void MInit()
        {
            if (Inited)
                return;
            Init();
            Inited = true;
        }

        protected abstract void Init();

        public void Reset()
        {
            if (TargetApplication != null)
                throw new InvalidOperationException();
            Inited = false;
        }
    }
}
