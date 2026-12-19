using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 音频系统（Default 自带后端）。
/// <para>
/// 薄后端：设备 I/O 与解码走 miniaudio，混音树 / 相对增益 / dB / 插件复用核心的
/// <see cref="VirtualAudioSystem"/>（由设备回调驱动渲染，无静音混音线程）。
/// </para>
/// <para>
/// <b>进程级引擎共享</b>：miniaudio 的 context 是进程级资源，用静态引用计数管理——
/// 第一个系统创建时初始化，最后一个释放时销毁。
/// </para>
/// <para>能力：<see cref="AudioCapabilities.DspPlugins"/>；不支持多输出与 tempo。</para>
/// </summary>
public sealed class MiniaudioAudioSystem : VirtualAudioSystem
{
    private static readonly object engineGate = new();
    private static IntPtr sharedContext;
    private static int engineRefCount;

    private readonly IntPtr context;
    private bool disposed;

    public MiniaudioAudioSystem()
        : base(autoClock: false)
    {
        lock (engineGate)
        {
            if (engineRefCount == 0)
            {
                IntPtr ctx = MiniaudioNative.lf_ma_context_create();
                if (ctx == IntPtr.Zero)
                    throw new InvalidOperationException("miniaudio 上下文初始化失败。");
                sharedContext = ctx;
            }
            engineRefCount++;
            context = sharedContext;
        }
    }

    public override AudioCapabilities Capabilities => AudioCapabilities.DspPlugins;

    /// <summary>miniaudio 实际选中的后端名（"PulseAudio" / "ALSA" / "JACK" …）。</summary>
    public string BackendName
    {
        get
        {
            IntPtr ptr = MiniaudioNative.lf_ma_context_backend_name(context);
            return ptr == IntPtr.Zero ? "none" : Marshal.PtrToStringUTF8(ptr) ?? "none";
        }
    }

    public override IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        int count = MiniaudioNative.lf_ma_device_count(context);
        List<AudioDeviceInfo> result = new(Math.Max(0, count));
        byte[] nameBuf = new byte[256];
        for (int i = 0; i < count; i++)
        {
            if (MiniaudioNative.lf_ma_device_info(context, i, nameBuf, nameBuf.Length, out int isDefault) == 0)
                continue;
            int len = Array.IndexOf(nameBuf, (byte)0);
            if (len < 0)
                len = nameBuf.Length;
            result.Add(
                new AudioDeviceInfo
                {
                    Id = i,
                    Name = Encoding.UTF8.GetString(nameBuf, 0, len),
                    IsDefault = isDefault != 0,
                    IsEnabled = true,
                }
            );
        }
        return result;
    }

    public override IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null)
    {
        MiniaudioAudioDevice device;
        lock (Sync)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MiniaudioAudioSystem));

            device = new MiniaudioAudioDevice(this, context, info);
            devices.Add(device);
        }

        // 启动放在锁外：miniaudio 启动时可能立刻触发数据回调，而回调要拿系统锁。
        try
        {
            device.Start();
        }
        catch
        {
            device.Dispose();
            throw;
        }
        return device;
    }

    public override IAudioChannel CreateChannel(string path)
    {
        var decoded = MiniaudioDecoder.DecodeFile(path);
        return RegisterChannel(decoded.Samples, decoded.Channels, decoded.SampleRate);
    }

    public override IAudioChannel CreateChannel(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var decoded = MiniaudioDecoder.DecodeMemory(ms.ToArray());
        return RegisterChannel(decoded.Samples, decoded.Channels, decoded.SampleRate);
    }

    public override void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        base.Dispose();

        lock (engineGate)
        {
            if (engineRefCount > 0)
                engineRefCount--;
            if (engineRefCount == 0 && sharedContext != IntPtr.Zero)
            {
                MiniaudioNative.lf_ma_context_destroy(sharedContext);
                sharedContext = IntPtr.Zero;
            }
        }
    }
}
