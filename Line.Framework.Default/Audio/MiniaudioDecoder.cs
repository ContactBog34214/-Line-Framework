using System.Runtime.InteropServices;

namespace Line.Framework.Default.Audio;

/// <summary>miniaudio 解码辅助：整段解码成交错浮点 PCM（源声道、源采样率）。</summary>
internal static class MiniaudioDecoder
{
    internal sealed class Decoded
    {
        public float[] Samples;
        public int Channels;
        public int SampleRate;
    }

    public static Decoded DecodeFile(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));

        int r = MiniaudioNative.lf_ma_decode_file(
            path,
            out IntPtr data,
            out int channels,
            out int sampleRate,
            out long frames
        );
        if (r != 0)
            throw new InvalidOperationException($"miniaudio 解码失败（错误码 {r}）：{path}");

        try
        {
            return CopyOut(data, channels, sampleRate, frames);
        }
        finally
        {
            if (data != IntPtr.Zero)
                MiniaudioNative.lf_ma_free(data);
        }
    }

    public static Decoded DecodeMemory(byte[] bytes)
    {
        if (bytes == null)
            throw new ArgumentNullException(nameof(bytes));
        if (bytes.Length == 0)
            return new Decoded { Samples = [], Channels = 1, SampleRate = 44100 };

        IntPtr mem = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            int r = MiniaudioNative.lf_ma_decode_memory(
                mem,
                bytes.Length,
                out IntPtr data,
                out int channels,
                out int sampleRate,
                out long frames
            );
            if (r != 0)
                throw new InvalidOperationException($"miniaudio 解码失败（错误码 {r}）");

            try
            {
                return CopyOut(data, channels, sampleRate, frames);
            }
            finally
            {
                if (data != IntPtr.Zero)
                    MiniaudioNative.lf_ma_free(data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private static Decoded CopyOut(IntPtr data, int channels, int sampleRate, long frames)
    {
        long count = frames * channels;
        if (count < 0 || count > int.MaxValue)
            throw new InvalidOperationException("音频数据过大，无法一次解码。");

        float[] samples = new float[(int)count];
        if (samples.Length > 0 && data != IntPtr.Zero)
            Marshal.Copy(data, samples, 0, samples.Length);

        return new Decoded
        {
            Samples = samples,
            Channels = Math.Max(1, channels),
            SampleRate = Math.Max(1, sampleRate),
        };
    }
}
