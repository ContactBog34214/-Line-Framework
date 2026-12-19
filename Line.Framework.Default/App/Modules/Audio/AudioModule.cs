using Line.Framework.Audio;
using Line.Framework.Default.Audio;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Resource.Audio;

namespace Line.Framework.Default.App.Modules.Audio
{
    /// <summary>
    /// 音频模块：持有 <see cref="IAudioSystem"/>，并在存在 <see cref="ResourceModule"/> 时
    /// 向资源管理器注册 "Audio" 资源类型。
    /// <para>
    /// 默认使用 <see cref="MiniaudioAudioSystem"/>；可通过 <see cref="CreateSystem"/>
    /// 换成自定义后端（如 VirtualAudioKit 或第三方实现）。
    /// </para>
    /// </summary>
    public sealed class AudioModule : AppModule
    {
        public override Type Group => typeof(AudioModule);

        private IAudioSystem system;

        /// <summary>本模块的音频系统。</summary>
        public IAudioSystem System => system;

        /// <summary>自定义音频系统工厂；为 null 时用内置的 miniaudio 后端。</summary>
        public Func<IAudioSystem> CreateSystem { get; init; }

        protected override void Init()
        {
            system = CreateSystem?.Invoke() ?? new MiniaudioAudioSystem();
            TryRegisterResourceType();
        }

        /// <summary>
        /// 把 "Audio" 资源类型注册到 <see cref="ResourceModule"/>（幂等）。
        /// <para>
        /// 两个模块谁先 Init 都可能：<see cref="Init"/> 里调一次，
        /// <see cref="ResourceModule"/> 晚 Init 时也会反过来调本方法（见它的 Init）。
        /// </para>
        /// </summary>
        internal void TryRegisterResourceType()
        {
            if (system == null || TargetApplication == null)
                return;

            if (
                TargetApplication.TryGetModule<ResourceModule>(out var res)
                && res.Resource != null
            )
            {
                res.Resource.AddType("Audio", new TAudio(system));
            }
        }

        protected override void OnDispose()
        {
            if (
                TargetApplication != null
                && TargetApplication.TryGetModule<ResourceModule>(out var res)
                && res.Resource != null
            )
            {
                res.Resource.DisposeType("Audio");
            }

            system?.Dispose();
            system = null;
        }
    }
}
