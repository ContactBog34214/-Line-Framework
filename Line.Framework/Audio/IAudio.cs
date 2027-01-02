using Line.Framework.Types;
using TedToolkit.Annotations.Lifetime;

namespace Line.Framework.Audio;

/// <summary>
/// 播放实例：一个 <see cref="IAudioChannel"/> 的一次播放。
/// <para>
/// 必须绑定一个 <see cref="IAudioGroup"/> 才出声（<see cref="Group"/> 为 null 时静音）。
/// 从创建起全程绑定同一个 <see cref="IAudioOutput"/>。
/// </para>
/// </summary>
public interface IAudio : IDisposable, IVariableVolume
{
    /// <summary>音频数据。</summary>
    [return: Borrow]
    IAudioChannel Channel { get; }

    /// <summary>所属输出端（只读，全程不变）。</summary>
    [return: Borrow]
    IAudioOutput Output { get; }

    /// <summary>
    /// 绑定的 Group；null = 未绑定/静音。只能绑到属于同一 <see cref="Output"/> 的 Group。
    /// </summary>
    IAudioGroup Group { get; set; }

    /// <summary>播放状态。</summary>
    PlayState State { get; }

    /// <summary>当前播放位置（可 seek）。</summary>
    TimeSpan Position { get; set; }

    /// <summary>
    /// 总时长，直接取 <see cref="Channel"/> 的 <see cref="IAudioChannel.Length"/>：
    /// 长度未知的流返回负值（miniaudio 后端为 -1 秒）。
    /// （受 Speed/Pitch 影响的是播放速率，不改 Length。）
    /// </summary>
    TimeSpan Length { get; }

    /// <summary>播放速率倍率（&gt;0，1 = 正常；重采样实现，速度变化自然带变调）。</summary>
    DynamicValue<float> Speed { get; }

    /// <summary>音高偏移（半音；重采样实现，正数变高）。</summary>
    DynamicValue<float> Pitch { get; }

    /// <summary>是否循环播放。</summary>
    DynamicValue<bool> Loop { get; }

    /// <summary>源声道数。</summary>
    int ChannelCount { get; }

    /// <summary>自身最终输出的每声道电平（dB，经自身插件与自身音量，不含父级音量）。</summary>
    IReadOnlyList<float> LevelsDb { get; }

    /// <summary>把每声道电平（dB）填进 <paramref name="destination"/>。</summary>
    void GetLevels(Span<float> destination);

    /// <summary>
    /// 读取实例<b>当前时刻</b>的瞬时电平（dB，多声道按均方根能量；静音返回系统 MinDb）。
    /// <para>
    /// <paramref name="includeEffects"/> 为 <c>false</c>（默认）时<b>不含</b>自身插件与自身音量
    /// （即素材原始电平）；为 <c>true</c> 时含插件与自身音量（与 <see cref="LevelsDb"/> 的
    /// 处理阶段一致，但取瞬时窗口而非峰值）。
    /// </para>
    /// </summary>
    float GetInstantDb(bool includeEffects = false);

    /// <summary>
    /// 读取实例在指定频率上的电平（dB；单频点 Goertzel，满幅正弦 ≈ 0 dB）。
    /// <para>
    /// 基于最近约 2048 帧窗口；多声道取各声道中的最大值；频率超出 (0, 采样率/2) 返回系统 MinDb。
    /// <paramref name="includeEffects"/> 语义同 <see cref="GetInstantDb"/>。
    /// </para>
    /// </summary>
    float GetFrequencyDb(float frequencyHz, bool includeEffects = false);

    /// <summary>播放；<paramref name="restart"/> 为真时从头开始。</summary>
    void Play(bool restart = false);

    /// <summary>暂停（保留位置）。</summary>
    void Pause();

    /// <summary>停止并回到开头。</summary>
    void Stop();

    /// <summary>自然播完（非循环到达末尾）时触发，已封送到逻辑线程。</summary>
    event Action<IAudio> Ended;

    /// <summary>已挂插件（链序）。</summary>
    [return: Borrow]
    IReadOnlyList<IAudioPlugin> Plugins { get; }

    /// <summary>挂一个插件（同一插件重复挂抛 <see cref="InvalidOperationException"/>）。</summary>
    void AddPlugin(IAudioPlugin plugin);

    /// <summary>摘除插件。</summary>
    bool RemovePlugin(IAudioPlugin plugin);

    /// <summary>
    /// 输出录制：设为一个流后，本实例的最终输出（经插件与自身音量之后；源声道数/源采样率、
    /// 交错 float32 PCM）会在被渲染的同时写入该流；设为 null 停止。
    /// <para>
    /// 写入发生在混音线程（持有系统锁）——调用方提供的流需要能同步写，且不要写得太慢
    /// （建议 FileStream 带缓冲，或包一层 <see cref="WavWriterStream"/> 产出 WAV）。
    /// </para>
    /// </summary>
    Stream OutputWriter { get; set; }
}
