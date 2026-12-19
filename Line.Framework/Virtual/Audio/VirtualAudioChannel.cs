using Line.Framework.Audio;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频数据：WAV 解码后以交错浮点 PCM 常驻内存。
/// <para>
/// 释放语义：<see cref="Dispose"/> 后进入待释放态，已有 Audio 仍可用，
/// 最后一个 Audio 释放时才丢弃 PCM 数据。
/// </para>
/// </summary>
public sealed class VirtualAudioChannel : IAudioChannel
{
    private readonly VirtualAudioSystem system;
    private float[] samples;
    private int liveAudios;
    private bool released;

    public int ChannelCount { get; }

    public int SampleRate { get; }

    public TimeSpan Length =>
        TimeSpan.FromSeconds((double)TotalFrames / SampleRate);

    public bool IsDisposeRequested { get; private set; }

    /// <summary>总帧数（以源采样率计）。</summary>
    internal int TotalFrames => ChannelCount <= 0 ? 0 : samples?.Length / ChannelCount ?? 0;

    /// <summary>解码后的 PCM；真正释放后为 null。</summary>
    internal float[] Samples => samples;

    internal VirtualAudioSystem System => system;

    internal VirtualAudioChannel(VirtualAudioSystem system, float[] samples, int channels, int sampleRate)
    {
        this.system = system;
        this.samples = samples;
        ChannelCount = channels;
        SampleRate = sampleRate;
    }

    public IAudio CreateAudio(IAudioOutput output, IAudioGroup group = null)
    {
        if (output is not VirtualAudioOutput vOutput || vOutput.System != system)
            throw new ArgumentException("Output 必须属于同一音频系统。", nameof(output));
        if (vOutput.IsDisposed)
            throw new ObjectDisposedException(nameof(IAudioOutput));
        if (group != null)
        {
            if (group is not VirtualAudioGroup vGroup || vGroup.Output != output)
                throw new ArgumentException("Group 必须属于同一个 Output。", nameof(group));
            if (vGroup.IsDisposed)
                throw new ObjectDisposedException(nameof(IAudioGroup));
        }

        lock (system.Sync)
        {
            if (IsDisposeRequested || released)
                throw new ObjectDisposedException(nameof(IAudioChannel));

            VirtualAudio audio = new(system, this, vOutput, (VirtualAudioGroup)group);
            liveAudios++;
            if (group != null)
                ((VirtualAudioGroup)group).AddAudio(audio);
            return audio;
        }
    }

    public void Dispose()
    {
        lock (system.Sync)
        {
            if (IsDisposeRequested)
                return;
            IsDisposeRequested = true;
            if (liveAudios <= 0)
                ReleaseData();
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>由 Audi 释放时回调；最后一个存活 Audio 释放后若已请求释放则真正回收数据。</summary>
    internal void OnAudioDisposed()
    {
        lock (system.Sync)
        {
            if (liveAudios > 0)
                liveAudios--;
            if (liveAudios <= 0 && IsDisposeRequested)
                ReleaseData();
        }
    }

    private void ReleaseData()
    {
        if (released)
            return;
        released = true;
        samples = null;
        system.RemoveChannel(this);
    }
}
