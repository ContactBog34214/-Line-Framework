using System.Runtime.InteropServices;
using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 输出设备：打开原生设备，回调里从所属 Output 拉取混音结果。
/// </summary>
public sealed class MiniaudioAudioDevice : VirtualAudioDevice
{
    private static readonly MiniaudioNative.DataCallback dataCallback = OnNativeData;

    private readonly IntPtr context;
    private IntPtr nativeDevice;
    private GCHandle selfHandle;

    internal MiniaudioAudioDevice(
        MiniaudioAudioSystem system,
        IntPtr context,
        AudioDeviceCreateInfo info
    )
        : base(
            system,
            new AudioDeviceInfo
            {
                Id = info?.DeviceId ?? -1,
                Name = "miniaudio",
                IsDefault = (info?.DeviceId ?? -1) < 0,
                IsEnabled = true,
            },
            info?.Channels is > 0 ? info.Channels : 2,
            info?.SampleRate is > 0 ? info.SampleRate : 48000
        )
    {
        this.context = context;

        int deviceIndex = info?.DeviceId ?? -1;
        if (deviceIndex < -1)
            deviceIndex = -1;
        int reqChannels = info?.Channels is > 0 ? info.Channels : 2;
        int reqSampleRate = info?.SampleRate is > 0 ? info.SampleRate : 0;

        selfHandle = GCHandle.Alloc(this);
        IntPtr handle = MiniaudioNative.lf_ma_device_open(
            context,
            deviceIndex,
            reqChannels,
            reqSampleRate,
            dataCallback,
            GCHandle.ToIntPtr(selfHandle),
            out int actualChannels,
            out int actualSampleRate
        );
        if (handle == IntPtr.Zero)
        {
            selfHandle.Free();
            throw new InvalidOperationException("miniaudio 打开设备失败。");
        }
        nativeDevice = handle;

        if (actualChannels > 0)
            Channels = actualChannels;
        if (actualSampleRate > 0)
            SampleRate = actualSampleRate;

        // 补全设备名与默认标记
        string name = "miniaudio";
        bool isDefault = deviceIndex < 0;
        foreach (var d in system.GetDevices())
        {
            if (d.Id == deviceIndex || (deviceIndex < 0 && d.IsDefault))
            {
                name = d.Name;
                isDefault = d.IsDefault;
                if (deviceIndex >= 0)
                    break;
            }
        }
        Info = new AudioDeviceInfo
        {
            Id = deviceIndex,
            Name = name,
            IsDefault = isDefault,
            IsEnabled = true,
        };

        if (MiniaudioNative.lf_ma_device_start(nativeDevice) != 0)
        {
            MiniaudioNative.lf_ma_device_close(nativeDevice);
            nativeDevice = IntPtr.Zero;
            selfHandle.Free();
            throw new InvalidOperationException("miniaudio 启动设备失败。");
        }
    }

    private static void OnNativeData(IntPtr userdata, IntPtr output, int frameCount)
    {
        if (userdata == IntPtr.Zero || output == IntPtr.Zero)
            return;
        if (GCHandle.FromIntPtr(userdata).Target is MiniaudioAudioDevice device)
            device.RenderNative(output, frameCount);
    }

    private unsafe void RenderNative(IntPtr output, int frameCount)
    {
        var sys = System;
        lock (sys.SyncRoot)
        {
            if (IsDisposed || nativeDevice == IntPtr.Zero)
                return;

            int needed = frameCount * Channels;
            if (needed <= 0)
                return;

            Span<float> span = new((void*)output, needed);
            var outObj = sys.FindOutputForDevice(this);
            if (outObj != null)
                outObj.Render(span, frameCount);
            else
                span.Clear();
        }
    }

    public override void Dispose()
    {
        var sys = System;
        lock (sys.SyncRoot)
        {
            if (nativeDevice != IntPtr.Zero)
            {
                MiniaudioNative.lf_ma_device_stop(nativeDevice);
                MiniaudioNative.lf_ma_device_close(nativeDevice);
                nativeDevice = IntPtr.Zero;
            }
            if (selfHandle.IsAllocated)
                selfHandle.Free();
        }
        base.Dispose();
    }
}
