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
            system?.Dispose();
            system = null;
        }
    }
}
