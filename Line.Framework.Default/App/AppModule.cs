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
