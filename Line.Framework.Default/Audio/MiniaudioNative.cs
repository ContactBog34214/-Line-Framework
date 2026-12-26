using System.Reflection;
using System.Runtime.InteropServices;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 原生封装（liblf_audio）的 P/Invoke 声明。
/// <para>原生侧只暴露扁平的指针/标量接口，避免跨边界传 miniaudio 结构体。</para>
/// </summary>
internal static class MiniaudioNative
{
    private const string Lib = "lf_audio";

    /// <summary>
    /// iOS / tvOS 上嵌入的 framework 在 <c>@rpath/lf_audio.framework/lf_audio</c>，
    /// <c>DllImport("lf_audio")</c> 不会自动找到它 —— 在这里注册解析器。
    /// <para>
    /// .NET 10 起 CoreCLR 不再把 <c>@rpath/…</c> 原样交给 dlopen（dotnet/runtime#129798），
    /// 必须给 <c>NativeLibrary.Load</c> 带上 <see cref="DllImportSearchPath.ApplicationDirectory"/> 才能加载。
    /// 静态链接时符号在 main program，也在这里兼容。
    /// </para>
    /// </summary>
    static MiniaudioNative()
    {
        if (OperatingSystem.IsIOS() || OperatingSystem.IsTvOS())
            NativeLibrary.SetDllImportResolver(typeof(MiniaudioNative).Assembly, ResolveIos);
    }

    private static IntPtr ResolveIos(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath
    )
    {
        if (!string.Equals(libraryName, Lib, StringComparison.Ordinal))
            return IntPtr.Zero;

        // App 包里嵌入的 lf_audio.framework（buildTransitive targets 的 NativeReference）
        if (
            NativeLibrary.TryLoad(
                "@rpath/lf_audio.framework/lf_audio",
                assembly,
                DllImportSearchPath.ApplicationDirectory,
                out IntPtr framework
            )
        )
            return framework;

        // 静态链接进 App 的情况：符号在 main program 里
        IntPtr main = NativeLibrary.GetMainProgramHandle();
        if (NativeLibrary.TryGetExport(main, "lf_ma_context_create_backend", out _))
            return main;

        // 返回 0 = 交给默认解析（拿不到时会抛 DllNotFoundException）
        return IntPtr.Zero;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DataCallback(IntPtr userdata, IntPtr output, int frameCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NotifyCallback(IntPtr userdata, int type);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_context_create_backend(int backend);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_context_backend_name(IntPtr context);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_context_destroy(IntPtr context);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_count(IntPtr context, int isCapture);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_info(
        IntPtr context,
        int isCapture,
        int index,
        byte[] name,
        int nameLen,
        out int isDefault
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_device_open(
        IntPtr context,
        int deviceIndex,
        int isCapture,
        int channels,
        int sampleRate,
        DataCallback callback,
        NotifyCallback notify,
        IntPtr userdata,
        out int outChannels,
        out int outSampleRate
    );

    /// <summary>通知类型（对应 ma_device_notification_type）。</summary>
    internal const int NotifyStarted = 0;
    internal const int NotifyStopped = 1;
    internal const int NotifyRerouted = 2;
    internal const int NotifyInterruptionBegan = 3;
    internal const int NotifyInterruptionEnded = 4;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_device_set_userdata(IntPtr device, IntPtr userdata);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_device_start(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_device_stop(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_device_close(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_decoder_open_file(
        string path,
        int format,
        out int channels,
        out int sampleRate,
        out long frames
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr lf_ma_decoder_open_memory(
        byte[] data,
        int len,
        int format,
        out int channels,
        out int sampleRate,
        out long frames
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int lf_ma_decoder_read(
        IntPtr decoder,
        byte[] buffer,
        int frameCount,
        out int framesRead
    );

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void lf_ma_decoder_close(IntPtr decoder);

}
