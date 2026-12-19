using System.Runtime.InteropServices;
using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 输入（采集）设备：打开原生 capture 设备，数据回调里把浮点帧喂进
/// <see cref="VirtualAudioInput"/> 的环缓冲（经输入插件、更新电平）。
/// <para>
/// 回调来自 miniaudio 线程，只拿输入自己的锁（不碰系统混音锁），因此不会和混音线程互等。
/// 收到 stopped / interruption 通知会切到 <see cref="AudioDeviceState.Lost"/>，后台探测恢复。
/// </para>
/// </summary>
public sealed class MiniaudioAudioInput : VirtualAudioInput
{
    private static readonly MiniaudioNative.DataCallback dataCallback = OnNativeData;
    private static readonly MiniaudioNative.NotifyCallback notifyCallback = OnNativeNotify;

    private readonly IntPtr context;
    private readonly int deviceIndex;
    private readonly int requestChannels;
    private readonly int requestSampleRate;

    private IntPtr nativeDevice;
    private GCHandle selfHandle;
    private volatile bool closing;
    private Thread recoveryThread;

    internal MiniaudioAudioInput(
        MiniaudioAudioSystem system,
        IntPtr context,
        int deviceIndex,
        string resolvedId,
        string resolvedName,
        AudioDeviceCreateInfo info
    )
        : base(
            system,
            new AudioDeviceInfo
            {
                Id = resolvedId,
                Name = resolvedName,
                IsDefault = deviceIndex < 0,
                IsEnabled = true,
            },
            info?.Channels is > 0 ? info.Channels : 2,
            info?.SampleRate is > 0 ? info.SampleRate : 48000
        )
    {
        this.context = context;
        this.deviceIndex = deviceIndex;
        requestChannels = info?.Channels is > 0 ? info.Channels : 2;
        requestSampleRate = info?.SampleRate is > 0 ? info.SampleRate : 48000;

        selfHandle = GCHandle.Alloc(this);
        nativeDevice = OpenNative();
        if (nativeDevice == IntPtr.Zero)
        {
            selfHandle.Free();
            throw new InvalidOperationException(
                $"miniaudio 打开输入设备失败：{resolvedId}（后端可能不支持该设备或设备不可用）。"
            );
        }

        // 打开即启动硬件采集；是否真正接收帧由 Start()/Stop() 控制。
        if (MiniaudioNative.lf_ma_device_start(nativeDevice) != 0)
        {
            MiniaudioNative.lf_ma_device_close(nativeDevice);
            nativeDevice = IntPtr.Zero;
            selfHandle.Free();
            throw new InvalidOperationException("miniaudio 启动输入设备失败。");
        }
    }

    private IntPtr OpenNative()
    {
        return MiniaudioNative.lf_ma_device_open(
            context,
            deviceIndex,
            1, // 输入设备
            requestChannels,
            requestSampleRate,
            dataCallback,
            notifyCallback,
            GCHandle.ToIntPtr(selfHandle),
            out _,
            out _
        );
    }

    protected override bool IsVirtualGenerator => false;

    private static void OnNativeData(IntPtr userdata, IntPtr input, int frameCount)
    {
        if (userdata == IntPtr.Zero || input == IntPtr.Zero)
            return;
        if (GCHandle.FromIntPtr(userdata).Target is MiniaudioAudioInput device)
            device.PushNative(input, frameCount);
    }

    private unsafe void PushNative(IntPtr data, int frameCount)
    {
        if (closing || frameCount <= 0)
            return;
        int samples = frameCount * ChannelCount;
        if (samples <= 0)
            return;
        ReadOnlySpan<float> span = new((void*)data, samples);
        PushFrames(span, frameCount);
    }

    private static void OnNativeNotify(IntPtr userdata, int type)
    {
        if (userdata == IntPtr.Zero)
            return;
        if (GCHandle.FromIntPtr(userdata).Target is MiniaudioAudioInput device)
            device.HandleNotification(type);
    }

    private void HandleNotification(int type)
    {
        if (closing)
            return;
        if (type == MiniaudioNative.NotifyStopped || type == MiniaudioNative.NotifyInterruptionBegan)
            OnLostDetected();
    }

    private void OnLostDetected()
    {
        if (closing || closing || State == AudioDeviceState.Lost)
            return;
        MarkLost();
        if (recoveryThread != null && recoveryThread.IsAlive)
            return;
        recoveryThread = new Thread(RecoveryLoop)
        {
            IsBackground = true,
            Name = "MiniaudioAudioInput.Recovery",
        };
        recoveryThread.Start();
    }

    private void RecoveryLoop()
    {
        while (!closing && !IsDisposed)
        {
            Thread.Sleep(500);
            if (closing || IsDisposed)
                return;
            if (TryRecover())
            {
                MarkRecovered();
                Log.Info($"[miniaudio] 输入设备恢复：{Info.Id}");
                return;
            }
        }
    }

    private bool TryRecover()
    {
        IntPtr handle = nativeDevice;
        if (handle == IntPtr.Zero)
            return false;
        if (MiniaudioNative.lf_ma_device_start(handle) == 0)
            return true;

        // 重启失败：重开一次再启动
        MiniaudioNative.lf_ma_device_close(handle);
        nativeDevice = IntPtr.Zero;
        IntPtr reopened = OpenNative();
        if (reopened == IntPtr.Zero)
            return false;
        if (MiniaudioNative.lf_ma_device_start(reopened) != 0)
        {
            MiniaudioNative.lf_ma_device_close(reopened);
            return false;
        }
        nativeDevice = reopened;
        return true;
    }

    public override void Dispose()
    {
        IntPtr handle;
        GCHandle handleRef;
        lock (Gate)
        {
            closing = true;
            handle = nativeDevice;
            nativeDevice = IntPtr.Zero;
            handleRef = selfHandle;
            selfHandle = default;
        }

        if (handle != IntPtr.Zero)
        {
            MiniaudioNative.lf_ma_device_stop(handle);
            MiniaudioNative.lf_ma_device_close(handle);
        }
        if (handleRef.IsAllocated)
            handleRef.Free();

        base.Dispose();
    }
}
