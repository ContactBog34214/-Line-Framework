using System.Buffers;
using System.Collections.Concurrent;
using Line.Framework.Types;

namespace Line.Framework.Default.App
{
    public class Application : IDisposable, IName
    {
        protected readonly ConcurrentDictionary<Type, AppModule> appModules = [];
        public string Name { get; set; } = "";
        public AppModule[] AppModules
        {
            get => [.. appModules.Values];
            init => AddModules(value);
        }

        public Application()
        {
            RunningTask = RunThread();
        }

        public void AddModules(AppModule[] modules)
        {
            foreach (var m in modules)
            {
                if (m.TargetApplication == this)
                    continue;
                lock (m._addLock)
                {
                    m.TargetApplication ??= this;
                }
                if (m.TargetApplication != this)
                    throw new InvalidOperationException(
                        $"{nameof(m)} already binded an application."
                    );
                try
                {
                    m.MInit();
                    appModules.TryAdd(m.GetType(), m);
                }
                catch
                {
                    m.TargetApplication = null;
                    throw;
                }
            }
        }

        public bool TryGetModule(Type moduleType, out AppModule module)
        {
            return appModules.TryGetValue(moduleType, out module);
        }

        public void RemoveModule(Type moduleType)
        {
            if (!appModules.TryGetValue(moduleType, out var m))
                return;
            m.Dispose();
            appModules.TryRemove(moduleType, out _);
        }

        public void Dispose()
        {
            cancellationToken.Cancel();
            foreach (var i in appModules.Keys)
                RemoveModule(i);
            foreach (var i in _Threads.Values)
            foreach (var t in i.threads)
                UnRegisterThread(t);
            RunningTask?.GetAwaiter().GetResult();
        }

        protected readonly Lock threadBagLock = new();

        protected readonly ConcurrentDictionary<
            TimeSpan,
            (Lock l, List<AppThread> threads)
        > _Threads = [];

        public DynamicValue<double> ProcessingFrequencyMultiplier
        {
            get;
            set
            {
                value?.OnChange -= OnMultiplierChanged;
                field = value;
                field?.OnChange += OnMultiplierChanged;
                if (field != null)
                    stopwatch.Speed = field;
            }
        } = 1;
        protected readonly Stopwatch stopwatch = new();

        private void OnMultiplierChanged(double newValue)
        {
            stopwatch.Speed = newValue;
        }

        public void RegisterThreads(AppThread[] threads)
        {
            foreach (var t in threads)
            {
                if (t.TargetApplication == this)
                    continue;
                lock (t._addLock)
                {
                    t.TargetApplication ??= this;
                }
                if (t.TargetApplication != this)
                    throw new InvalidOperationException(
                        $"{nameof(t)} already binded an application"
                    );

                var nowInterval = t.Interval;
                (Lock, List<AppThread>) bag = new();
                lock (threadBagLock)
                {
                    if (!_Threads.TryGetValue(nowInterval, out bag))
                        bag = new(new(), []);
                    _Threads.TryAdd(nowInterval, bag);
                }

                t.OnStart();
                t._IntervalInBag = nowInterval;
                lock (bag.Item1)
                    bag.Item2.Add(t);
            }
        }

        public void UnRegisterThread(AppThread thread)
        {
            if (!_Threads.TryGetValue(thread._IntervalInBag, out var bag))
                return;
            if (!bag.threads.Contains(thread))
                return;
            thread.Dispose();
            lock (bag.l)
            {
                bag.threads.Remove(thread);
                lock (threadBagLock)
                    if (bag.threads.Count == 0)
                        _Threads.TryRemove(thread._IntervalInBag, out _);
            }
        }

        public bool MultiThread { get; set; } = true;

        public TimeSpan DefaultInterval { get; set; } = TimeSpan.FromMilliseconds(10);

        private readonly ConcurrentQueue<AppThread> pendingThreads = [];
        private readonly List<AppThread> needUpdateTimeSpanGroup = [];
        protected readonly CancellationTokenSource cancellationToken = new();

        public TimeSpan OnProcess()
        {
            if (stopwatch.IsPaused)
                stopwatch.Start();
            TimeSpan time = stopwatch.Elapsed;
            pendingThreads.Clear();
            Parallel.ForEach(
                _Threads.Values,
                (i) =>
                {
                    foreach (var t in i.threads.OrderBy(c => -c.Priority))
                    {
                        if (t.Doing != null && (t.Doing.IsCompleted || t.Doing.IsCanceled))
                        {
                            try
                            {
                                t.Doing.GetAwaiter().GetResult();
                            }
                            catch (Exception ex)
                            {
                                Log.Error($"[{t.GetType().Name}]{ex}");
                            }
                            try
                            {
                                t.Done(time - t.LastDidTime);
                            }
                            catch (Exception ex)
                            {
                                Log.Error($"[{t.GetType().Name}]{ex}");
                            }
                            t.Doing = null;
                        }
                        if (t._disposed)
                            continue;
                        var dt = time - (t?.LastDidTime ?? TimeSpan.FromTicks(0));
                        if (t.Interval <= dt)
                            pendingThreads.Enqueue(t);
                        var next = t?.LastDidTime ?? TimeSpan.FromTicks(0) + t.Interval;
                        t._nextTime = next;

                        if (t.Depends.Length != t.DependCounterNums.Length)
                            t.DependCounterNums = [.. t.Depends.Select(c => c.DoneCounter)];
                    }
                }
            );

            needUpdateTimeSpanGroup.Clear();
            TimeSpan allowSleep = default;
            foreach (var i in pendingThreads.OrderBy(c => c._nextTime))
            {
                if (i.Interval != i._IntervalInBag)
                    needUpdateTimeSpanGroup.Add(i);
                int idx = 0;
                foreach (var d in i.Depends)
                {
                    if (d.DoneCounter == i.DependCounterNums[idx])
                        goto ct;
                    idx++;
                }
                goto nx;
                ct:
                continue;
                nx:
                ;
                if (i.Doing != null && MultiThread)
                    continue;
                i.tokenSource.TryReset();
                if (MultiThread)
                {
                    i.Doing = i.Do(i.tokenSource.Token);
                }
                else
                {
                    try
                    {
                        if (i.Doing == null)
                            i.Do(i.tokenSource.Token).GetAwaiter().GetResult();
                        else
                        {
                            i.Doing.GetAwaiter().GetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[{i.GetType().Name}]{ex}");
                    }
                    i.Doing = null;
                    try
                    {
                        i.Done(stopwatch.Elapsed - i.LastDidTime);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[{i.GetType().Name}]{ex}");
                    }
                }
                i.DoneCounter++;
                i.LastDidTime = stopwatch.Elapsed;
                TimeSpan nt = i.LastDidTime + i.Interval;
                if (allowSleep == default || allowSleep > nt)
                    allowSleep = nt;
            }
            foreach (var i in needUpdateTimeSpanGroup)
            {
                var n = i.Interval;
                if (i._IntervalInBag == n)
                    continue;
                if (!_Threads.TryGetValue(i._IntervalInBag, out var bag))
                    continue;
                lock (bag.l)
                {
                    bag.threads.Remove(i);
                    if (bag.threads.Count == 0)
                        lock (threadBagLock)
                            _Threads.TryRemove(i._IntervalInBag, out _);
                }
                lock (threadBagLock)
                {
                    if (!_Threads.TryGetValue(n, out bag))
                        bag = new(new(), []);
                    _Threads.TryAdd(n, bag);
                }
                lock (bag.l)
                    bag.threads.Add(i);
                i._IntervalInBag = i.Interval;
            }
            if (allowSleep == default)
                allowSleep = DefaultInterval;
            return allowSleep;
        }

        protected virtual async Task RunThread()
        {
            while (!cancellationToken.Token.IsCancellationRequested)
            {
                TimeSpan st = DefaultInterval;
                try
                {
                    st = OnProcess();
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }
                if (st >= TimeSpan.FromMicroseconds(0))
                    st = TimeSpan.FromMilliseconds(10);
                try
                {
                    await Task.Delay(st, cancellationToken.Token);
                }
                catch (TaskCanceledException) { }
            }
        }

        protected Task RunningTask;
    }
}
