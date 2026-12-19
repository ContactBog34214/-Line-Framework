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
/// <para>
/// <b>自动格式</b>：<see cref="AudioDeviceCreateInfo.Channels"/>/<see cref="AudioDeviceCreateInfo.SampleRate"/>
/// 未指定（-1）时透传给 miniaudio（0 = 设备原生），再按协商到的实际格式初始化环缓冲/电平表。
/// </para>
/// </summary>
public sealed class MiniaudioAudioInput : VirtualAudioInput
{
    private static readonly MiniaudioNative.DataCallback dataCallback = OnNativeData;
    private static readonly MiniaudioNative.NotifyCallback notifyCallback = OnNativeNotify;

    private sealed class PendingOpen
    {
        public IntPtr Handle;
        public int SampleRate;
    }

    // 构造器初始化器里先开设备拿协商格式，再把结果带到 base(...) 后面参数 —— 用线程静态槽传值。
    [ThreadStatic]
    private static PendingOpen pendingOpen;

    private readonly IntPtr context;
    private readonly int deviceIndex;
    private readonly int requestChannels; // 0 = 自动
    private readonly int requestSampleRate; // 0 = 自动

    // 保护原生设备句柄：恢复线程与 Dispose 不能同时操作同一个 ma_device。
    private readonly object nativeGate = new();
    private readonly object recoveryGate = new();
    private IntPtr nativeDevice;
    private GCHandle selfHandle;
    private volatile bool closing;
    private Thread recoveryThread;

    private static AudioDeviceInfo MakeInfo(string id, string name, int deviceIndex) =>
        new()
        {
            Id = id,
            Name = name,
            IsDefault = deviceIndex < 0,
            IsEnabled = true,
        };

    /// <summary>在 base 构造之前先打开原生设备（userdata 先空，构造完再绑），返回协商到的声道数。</summary>
    private static int OpenInitial(
        IntPtr context,
        int deviceIndex,
        int channels,
        int sampleRate
    )
    {
        IntPtr handle = MiniaudioNative.lf_ma_device_open(
            context,
            deviceIndex,
            1, // 输入设备
            channels,
            sampleRate,
            dataCallback,
            notifyCallback,
            IntPtr.Zero,
            out int actualChannels,
            out int actualSampleRate
        );

        pendingOpen = new PendingOpen
        {
            Handle = handle,
            SampleRate = actualSampleRate > 0 ? actualSampleRate : 48000,
        };
        return actualChannels > 0 ? actualChannels : 2;
    }

    internal MiniaudioAudioInput(
        SoftwareAudioSystem system,
        IntPtr context,
        int deviceIndex,
        string resolvedId,
        string resolvedName,
        AudioDeviceCreateInfo info
    )
        : base(
            system,
            MakeInfo(resolvedId, resolvedName, deviceIndex),
            OpenInitial(
                context,
                deviceIndex,
                info?.Channels is > 0 ? info.Channels : 0,
                info?.SampleRate is > 0 ? info.SampleRate : 0
            ),
            pendingOpen?.SampleRate ?? 48000
        )
    {
        this.context = context;
        this.deviceIndex = deviceIndex;
        requestChannels = info?.Channels is > 0 ? info.Channels : 0;
        requestSampleRate = info?.SampleRate is > 0 ? info.SampleRate : 0;

        var opened = pendingOpen;
        pendingOpen = null;
        nativeDevice = opened?.Handle ?? IntPtr.Zero;

        if (nativeDevice == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"miniaudio 打开输入设备失败：{resolvedId}（后端可能不支持该设备或设备不可用）。"
            );
        }

        selfHandle = GCHandle.Alloc(this);
        // 打开时还不知道托管对象地址：先把回调 userdata 绑上，再启动设备。
        MiniaudioNative.lf_ma_device_set_userdata(nativeDevice, GCHandle.ToIntPtr(selfHandle));

        // 打开即启动硬件采集；是否真正接收帧由 Start()/Stop() 控制。
        if (MiniaudioNative.lf_ma_device_start(nativeDevice) != 0)
        {
            MiniaudioNative.lf_ma_device_close(nativeDevice);
            nativeDevice = IntPtr.Zero;
            selfHandle.Free();
            selfHandle = default;
            throw new InvalidOperationException("miniaudio 启动输入设备失败。");
        }
    }

    private IntPtr OpenNative(out int channels, out int sampleRate)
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
            out channels,
            out sampleRate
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
        if (closing || State == AudioDeviceState.Lost)
            return;
        MarkLost();

        lock (recoveryGate)
        {
            if (recoveryThread != null && recoveryThread.IsAlive)
                return;
            recoveryThread = new Thread(RecoveryLoop)
            {
                IsBackground = true,
                Name = "MiniaudioAudioInput.Recovery",
            };
            recoveryThread.Start();
        }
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
        // 与 Dispose 共用 nativeGate：保证 ma_device_start/close 不会和 ma_device_uninit 并发。
        lock (nativeGate)
        {
            if (closing || IsDisposed || nativeDevice == IntPtr.Zero)
                return false;

            if (MiniaudioNative.lf_ma_device_start(nativeDevice) == 0)
                return true;

            // 重启失败：重开一次再启动
            MiniaudioNative.lf_ma_device_close(nativeDevice);
            nativeDevice = IntPtr.Zero;

            IntPtr reopened = OpenNative(out int channels, out int sampleRate);
            if (reopened == IntPtr.Zero)
                return false;
            if (MiniaudioNative.lf_ma_device_start(reopened) != 0)
            {
                MiniaudioNative.lf_ma_device_close(reopened);
                return false;
            }

            nativeDevice = reopened;
            ApplyFormat(channels, sampleRate);
            return true;
        }
    }

    public override void Dispose()
    {
        IntPtr handle;
        GCHandle handleRef;

        // 在 nativeGate 内完成「摘句柄 + stop/close」，与恢复线程的 start/open 串行化。
        // 回调 PushNative 只拿 Gate（不碰 nativeGate），不会与这里互等。
        lock (nativeGate)
        {
            closing = true;
            handle = nativeDevice;
            nativeDevice = IntPtr.Zero;
            handleRef = selfHandle;
            selfHandle = default;

            if (handle != IntPtr.Zero)
            {
                MiniaudioNative.lf_ma_device_stop(handle);
                MiniaudioNative.lf_ma_device_close(handle);
            }
            if (handleRef.IsAllocated)
                handleRef.Free();
        }

        base.Dispose();
    }
}
