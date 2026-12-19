using System.Runtime.InteropServices;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 原生封装（liblf_audio.so）的 P/Invoke 声明。
/// <para>原生侧只暴露扁平的指针/标量接口，避免跨边界传 miniaudio 结构体。</para>
/// </summary>
internal static class MiniaudioNative
{
    private const string Lib = "lf_audio";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DataCallback(IntPtr userdata, IntPtr output, int frameCount);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_context_create_backend(int backend);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_context_backend_name(IntPtr context);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_context_destroy(IntPtr context);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_count(IntPtr context);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_info(
        IntPtr context,
        int index,
        byte[] name,
        int nameLen,
        out int isDefault
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_device_open(
        IntPtr context,
        int deviceIndex,
        int channels,
        int sampleRate,
        DataCallback callback,
        IntPtr userdata,
        out int outChannels,
        out int outSampleRate
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_start(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_device_stop(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_device_close(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_decode_file(
        string path,
        out IntPtr data,
        out int channels,
        out int sampleRate,
        out long frames
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_decode_memory(
        IntPtr data,
        int len,
        out IntPtr samples,
        out int channels,
        out int sampleRate,
        out long frames
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_free(IntPtr ptr);
}
