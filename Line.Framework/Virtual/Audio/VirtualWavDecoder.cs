using System.Buffers.Binary;

namespace Line.Framework.Virtual.Audio;

/// <summary>
/// 虚拟音频套件的 WAV 解码（PCM 8/16/24/32 与 IEEE float32）。
/// <para>虚拟套件不依赖原生解码库，只支持未压缩 WAV；其余格式由真实后端负责。</para>
/// </summary>
internal static class VirtualWavDecoder
{
    internal sealed class DecodedAudio
    {
        public float[] Samples;
        public int Channels;
        public int SampleRate;
    }

    public static DecodedAudio Decode(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Decode(ms.ToArray());
    }

    public static DecodedAudio Decode(byte[] bytes)
    {
        if (bytes.Length < 12
            || !IsText(bytes, 0, "RIFF")
            || !IsText(bytes, 8, "WAVE"))
            throw new NotSupportedException("虚拟音频套件仅支持 WAV 流。");

        int format = 0, channels = 0, sampleRate = 0, bits = 0;
        int dataOffset = -1, dataSize = 0;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            int body = pos + 8;
            if (IsText(bytes, pos, "fmt "))
            {
                if (body + 16 > bytes.Length)
                    break;
                format = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 2, 2));
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(body + 4, 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 14, 2));
            }
            else if (IsText(bytes, pos, "data"))
            {
                dataOffset = body;
                dataSize = (int)Math.Min(size, bytes.Length - body);
                break;
            }

            // 块按偶数字节对齐
            pos = body + (int)size + ((int)size & 1);
        }

        if (dataOffset < 0)
            throw new NotSupportedException("WAV 缺少 data 块。");
        if (channels <= 0 || sampleRate <= 0 || bits <= 0)
            throw new NotSupportedException("WAV 缺少有效的 fmt 块。");

        int bytesPerSample = bits / 8;
        int blockAlign = bytesPerSample * channels;
        if (blockAlign <= 0)
            throw new NotSupportedException("WAV 格式无效。");

        int frames = dataSize / blockAlign;
        float[] samples = new float[frames * channels];
        int dataEnd = dataOffset + dataSize;

        for (int f = 0; f < frames; f++)
        {
            int frameBase = dataOffset + f * blockAlign;
            for (int c = 0; c < channels; c++)
            {
                int o = frameBase + c * bytesPerSample;
                if (o + bytesPerSample > dataEnd)
                    break;

                float v;
                if (format == 3 && bits == 32)
                {
                    v = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(o, 4));
                }
                else if (format == 1)
                {
                    switch (bits)
                    {
                        case 8:
                            v = (bytes[o] - 128) / 128f;
                            break;
                        case 16:
                            v = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(o, 2)) / 32768f;
                            break;
                        case 24:
                            int s24 = (bytes[o] | (bytes[o + 1] << 8) | (bytes[o + 2] << 16));
                            if ((s24 & 0x800000) != 0)
                                s24 |= unchecked((int)0xFF000000);
                            v = s24 / 8388608f;
                            break;
                        case 32:
                            v = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(o, 4)) / 2147483648f;
                            break;
                        default:
                            throw new NotSupportedException($"不支持的 WAV 位深：{bits}。");
                    }
                }
                else
                {
                    throw new NotSupportedException($"不支持的 WAV 编码：format={format}, bits={bits}。");
                }

                samples[f * channels + c] = v;
            }
        }

        return new DecodedAudio { Samples = samples, Channels = channels, SampleRate = sampleRate };
    }

    private static bool IsText(byte[] bytes, int offset, string text)
    {
        if (offset + text.Length > bytes.Length)
            return false;
        for (int i = 0; i < text.Length; i++)
            if (bytes[offset + i] != text[i])
                return false;
        return true;
    }
}
