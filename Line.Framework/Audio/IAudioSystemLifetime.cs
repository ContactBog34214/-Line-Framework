namespace Line.Framework.Audio;

/// <summary>
/// 音频系统的生命周期通知（可选接口，对照图形层的 <c>IGraphicsDeviceLifetime</c>）。
/// <para>
/// <b>为什么是可选接口</b>：第三方后端未必实现它；「谁需要知道系统要没了」只有虚拟套壳
/// （<c>VirtualAudioSystem</c>）这类派生层，拆成窄接口避免破坏性变更。
/// </para>
/// <para>
/// <b>触发时机</b>：在系统开始回收自己的对象<b>之前</b>触发；订阅者（虚拟套壳）应在这里
/// 先释放自己名下的对象，避免父系统先销毁底层设备/通道后子对象再析构。
/// </para>
/// </summary>
public interface IAudioSystemLifetime
{
    /// <summary>系统即将释放。参数是被释放的系统本身。重复 Dispose 不重复触发。</summary>
    event Action<IAudioSystem> Disposing;
}
