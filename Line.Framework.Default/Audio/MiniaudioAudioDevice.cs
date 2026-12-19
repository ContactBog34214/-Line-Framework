using System.Diagnostics;
using System.Runtime.InteropServices;
using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 输出设备：打开原生设备，回调里从所属 Output 拉取混音结果。
/// <para>
/// 设备丢失处理：收到 miniaudio 的 stopped / interruption 通知后切到
/// <see cref="AudioDeviceState.Lost"/>，由系统的静音时钟继续推进播放位置；
/// 后台线程定期尝试重启（必要时重开）设备，成功即切回 Active 并发出
/// <see cref="IAudioDevice.Recovered"/>，逻辑位置已由静音时钟对齐。
/// </para>
/// </summary>
public sealed class MiniaudioAudioDevice : VirtualAudioDevice
{
    private static readonly MiniaudioNative.DataCallback dataCallback = OnNativeData;
    private static readonly MiniaudioNative.NotifyCallback notifyCallback = OnNativeNotify;

    private readonly IntPtr context;
    private IntPtr nativeDevice;
    private GCHandle selfHandle;
    private volatile bool closing;

    private readonly int deviceIndex;
    private readonly int requestChannels;
    private readonly int requestSampleRate;

    private Thread recoveryThread;

    internal MiniaudioAudioDevice(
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
        requestSampleRate = info?.SampleRate is > 0 ? info.SampleRate : 0;

        selfHandle = GCHandle.Alloc(this);
        IntPtr handle = OpenNative();
        if (handle == IntPtr.Zero)
        {
            selfHandle.Free();
            throw new InvalidOperationException(
                $"miniaudio 打开设备失败：{resolvedId}（后端可能不支持该设备或设备不可用）。"
            );
        }
        nativeDevice = handle;

        // 打开设备可能回填实际声道数/采样率（构造时已给默认值，这里以原生为准）。
        if (openChannels > 0)
            Channels = openChannels;
        if (openSampleRate > 0)
            SampleRate = openSampleRate;
    }

    private int openChannels;
    private int openSampleRate;

    private IntPtr OpenNative()
    {
        IntPtr handle = MiniaudioNative.lf_ma_device_open(
            context,
            deviceIndex,
            0, // 输出设备
            requestChannels,
            requestSampleRate,
            dataCallback,
            notifyCallback,
            GCHandle.ToIntPtr(selfHandle),
            out openChannels,
            out openSampleRate
        );
        return handle;
    }

    /// <summary>
    /// 启动设备（必须在释放系统锁之后调用）。
    /// <para>
    /// miniaudio 的 <c>ma_device_start</c> 在 PulseAudio 等后端会等主循环跑起来，
    /// 而主循环可能立即触发数据回调 —— 回调又要拿系统锁；若还握着锁调用就死锁。
    /// </para>
    /// </summary>
    internal void Start()
    {
        if (closing || nativeDevice == IntPtr.Zero)
            return;
        if (MiniaudioNative.lf_ma_device_start(nativeDevice) != 0)
            throw new InvalidOperationException("miniaudio 启动设备失败。");
    }

    private static void OnNativeData(IntPtr userdata, IntPtr output, int frameCount)
    {
        if (userdata == IntPtr.Zero || output == IntPtr.Zero)
            return;
        if (GCHandle.FromIntPtr(userdata).Target is MiniaudioAudioDevice device)
            device.RenderNative(output, frameCount);
    }

    private static void OnNativeNotify(IntPtr userdata, int type)
    {
        if (userdata == IntPtr.Zero)
            return;
        if (GCHandle.FromIntPtr(userdata).Target is MiniaudioAudioDevice device)
            device.HandleNotification(type);
    }

    private void HandleNotification(int type)
    {
        if (closing)
            return;

        switch (type)
        {
            case MiniaudioNative.NotifyStopped:
            case MiniaudioNative.NotifyInterruptionBegan:
                OnLostDetected();
                break;
            case MiniaudioNative.NotifyRerouted:
                // 后端自动改道（设备被切到别的输出）：保持 Active，不做处理。
                break;
        }
    }

    private void OnLostDetected()
    {
        var sys = (MiniaudioAudioSystem)System;
        if (closing || IsDisposed || IsLost)
            return;

        // 回调来自 miniaudio 线程：这里只改状态 + 启动静音时钟/探测线程，
        // 不在回调线程里碰 stop/close/start。
        MarkLost();
        sys.BeginLostClock(this);
        StartRecoveryProbe();
        Log.Warning($"[miniaudio] 设备丢失：{Info.Id}，进入静音时钟模拟");
    }

    private void StartRecoveryProbe()
    {
        if (recoveryThread != null && recoveryThread.IsAlive)
            return;

        recoveryThread = new Thread(RecoveryLoop)
        {
            IsBackground = true,
            Name = "MiniaudioAudioDevice.Recovery",
        };
        recoveryThread.Start();
    }

    /// <summary>后台探测：定期尝试重启原生设备；失败则重开，成功即恢复。</summary>
    private void RecoveryLoop()
    {
        var sys = (MiniaudioAudioSystem)System;
        while (!closing && !IsDisposed)
        {
            Thread.Sleep(500);
            if (closing || IsDisposed)
                return;

            bool ok = TryRecover();
            if (!ok)
                continue;

            sys.EndLostClock(this);
            MarkRecovered();
            Log.Info($"[miniaudio] 设备恢复：{Info.Id}");
            return;
        }
    }

    private bool TryRecover()
    {
        IntPtr handle = nativeDevice;
        if (handle == IntPtr.Zero)
            return false;

        // 已停的设备再 start；成功后数据回调会继续渲染。
        if (MiniaudioNative.lf_ma_device_start(handle) == 0)
            return true;

        // start 失败（例如设备被拔出后需重新打开）：重开一次再启动。
        IntPtr reopened;
        lock (System.SyncRoot)
        {
            if (closing || IsDisposed || nativeDevice == IntPtr.Zero)
                return false;
            MiniaudioNative.lf_ma_device_close(nativeDevice);
            nativeDevice = IntPtr.Zero;
            reopened = OpenNative();
            nativeDevice = reopened;
            if (reopened != IntPtr.Zero)
            {
                if (openChannels > 0)
                    Channels = openChannels;
                if (openSampleRate > 0)
                    SampleRate = openSampleRate;
            }
        }

        if (reopened == IntPtr.Zero)
            return false;

        return MiniaudioNative.lf_ma_device_start(reopened) == 0;
    }

    private unsafe void RenderNative(IntPtr output, int frameCount)
    {
        if (closing || IsLost)
            return;

        var sys = System;
        lock (sys.SyncRoot)
        {
            if (closing || IsDisposed || IsLost || nativeDevice == IntPtr.Zero)
                return;

            int needed = frameCount * Channels;
            if (needed <= 0)
                return;

            Span<float> span = new((void*)output, needed);
            var outObj = sys.FindOutputForDevice(this);
            if (outObj != null)
                outObj.RenderFor(this, span, frameCount);
            else
                span.Clear();
        }
    }

    /// <summary>
    /// 模拟丢失（测试/调试用）：停掉原生设备再走与真实丢失相同的流程
    /// （切 Lost、启动静音时钟与恢复探测）。
    /// </summary>
    public override void SimulateLost()
    {
        if (closing || IsDisposed || IsLost)
            return;
        IntPtr handle = nativeDevice;
        if (handle != IntPtr.Zero)
            MiniaudioNative.lf_ma_device_stop(handle);
        OnLostDetected();
    }

    public override void Dispose()
    {
        var sys = (MiniaudioAudioSystem)System;
        IntPtr handle;
        GCHandle handleRef;

        // 先置关闭标记并摘出原生句柄，再在锁外 stop/close：
        // 回调也要拿系统锁，握着锁等 miniaudio 停设备会与回调互等。
        lock (sys.SyncRoot)
        {
            closing = true;
            handle = nativeDevice;
            nativeDevice = IntPtr.Zero;
            handleRef = selfHandle;
            selfHandle = default;
        }

        sys.EndLostClock(this);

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
