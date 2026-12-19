namespace Line.Framework.Audio;

/// <summary>
/// 编码音频文件格式（用于解码时的格式提示；miniaudio 后端内置支持 WAV / FLAC / MP3）。
/// <para>数值与 miniaudio 的 <c>ma_encoding_format</c> 对应。</para>
/// </summary>
public enum AudioFileFormat
{
    /// <summary>RIFF WAV（PCM / float / ADPCM 等）。</summary>
    Wav = 1,

    /// <summary>FLAC。</summary>
    Flac = 2,

    /// <summary>MP3。</summary>
    Mp3 = 3,
}
