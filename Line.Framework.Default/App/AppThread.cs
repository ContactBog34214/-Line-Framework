using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    public abstract class AppThread : IName
    {
        public Application TargetApplication { get; internal set; }
        public string Name
        {
            get => this.GetType().Name;
        }
        public virtual required int Priority { get; set; }
        public virtual TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(2);
        internal TimeSpan _IntervalInBag;
        public virtual AppThread[] Depends { get; } = [];
        internal int[] DependCounterNums = [];
        protected internal abstract void OnStart();
        protected internal abstract Task Do(CancellationToken token);
        public virtual event Action<TimeSpan> OnDone;
        internal Task Doing;
        internal TimeSpan LastDidTime;
        internal int DoneCounter = int.MinValue;
        internal readonly CancellationTokenSource tokenSource = new();
        internal bool _disposed = false;
        private readonly Lock _disposeLock = new();
        internal readonly Lock _addLock = new();
        internal TimeSpan _nextTime = new();

        internal void Done(TimeSpan span)
        {
            OnDone?.Invoke(span);
        }

        internal void Dispose()
        {
            if (_disposed)
                return;
            lock (_disposeLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                try
                {
                    tokenSource?.Cancel();
                    Doing?.Wait(3000);
                    if (!(Doing?.IsCompleted ?? true))
                        throw new OperationCanceledException($"Time out");
                    OnDispose();
                    GC.SuppressFinalize(this);
                }
                catch
                {
                    _disposed = false;
                    throw;
                }
            }
        }

        protected abstract void OnDispose();
    }
}
