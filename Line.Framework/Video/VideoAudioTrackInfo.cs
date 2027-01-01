using TedToolkit.Annotations.Const;

namespace Line.Framework.Video;

/// <summary>
/// 一条音轨的信息（视频可以有多条音轨：不同语言/不同混音）。
/// <para>不可变值对象；<see cref="Index"/> 就是 <c>IVideoChannel.OpenAudioStream(int, ...)</c> 的那个序号。</para>
/// </summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public sealed class VideoAudioTrackInfo
{
    /// <summary>第几条音轨（从 0 开始）。</summary>
    public int Index { get; init; }

    /// <summary>编码名（如 <c>aac</c> / <c>opus</c>）；未知为 null。</summary>
    public string Codec { get; init; }

    /// <summary>语言标签（如 <c>chi</c> / <c>eng</c>）；未知为 null。</summary>
    public string Language { get; init; }

    /// <summary>标题（如 <c>国语</c> / <c>Commentary</c>）；未知为 null。</summary>
    public string Title { get; init; }

    /// <summary>声道数。</summary>
    public int Channels { get; init; }

    /// <summary>采样率（Hz）。</summary>
    public int SampleRate { get; init; }

    /// <summary>码率（bps）；未知为 0。</summary>
    public long Bitrate { get; init; }

    /// <summary>容器里是否标记为默认音轨。</summary>
    public bool IsDefault { get; init; }

    public override string ToString()
    {
        string extra = string.Join(
            "/",
            new[] { Language, Title, Codec }.Where(s => !string.IsNullOrEmpty(s))
        );
        return $"{Index}{(extra.Length > 0 ? ": " + extra : "")} ({Channels}ch/{SampleRate}Hz)";
    }
}
