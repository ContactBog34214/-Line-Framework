using Line.Framework.Audio;

namespace Line.Framework.Resource.Audio
{
    /// <summary>
    /// 音频资源：包装一个按需创建的 <see cref="IAudioChannel"/>。
    /// <para>
    /// 重载代价是重新解码整段音频，所以允许自动回收（<see cref="CanBeFree"/> = true）；
    /// 释放时 Channel 进入待释放态，正在播放的 Audio 仍可保活到最后一个实例释放。
    /// </para>
    /// </summary>
    public sealed class RAudio : IResource
    {
        private readonly IAudioSystem system;
        private readonly byte[] data;
        private IAudioChannel channel;
        private bool disposed;

        public RAudio(IAudioSystem system, byte[] data)
        {
            this.system = system ?? throw new ArgumentNullException(nameof(system));
            this.data = data ?? throw new ArgumentNullException(nameof(data));
        }

        public bool IsLoaded => channel != null;

        public bool CanBeFree => true;

        public object GetHandle() => channel;

        public Task Load()
        {
            if (channel != null)
                return Task.CompletedTask;
            channel = system.CreateChannel(new MemoryStream(data));
            return Task.CompletedTask;
        }

        public Task Release()
        {
            channel?.Dispose();
            channel = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            Release().GetAwaiter().GetResult();
        }
    }

    /// <summary>音频资源构建器：把流数据装成 <see cref="RAudio"/>（解码延迟到 Load）。</summary>
    public sealed class TAudio : ResourceType
    {
        private readonly IAudioSystem system;

        public TAudio(IAudioSystem system)
        {
            this.system = system ?? throw new ArgumentNullException(nameof(system));
        }

        public override Task<IResource> Create(Stream stream)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return Task.FromResult<IResource>(new RAudio(system, ms.ToArray()));
        }
    }
}
