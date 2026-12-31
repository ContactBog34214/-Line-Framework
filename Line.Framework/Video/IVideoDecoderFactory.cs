namespace Line.Framework.Video;

/// <summary>视频解码器工厂：按源内容/文件名创建解码器。</summary>
public interface IVideoDecoderFactory
{
    /// <summary>是否认为该文件路径可解码（通常看扩展名或探测文件头）。</summary>
    bool CanDecode(string path);

    /// <summary>是否认为该流可解码。</summary>
    bool CanDecode(Stream stream);

    /// <summary>打开文件路径。</summary>
    IVideoDecoder Open(string path);

    /// <summary>打开可读流（实现可以缓存在内存/临时文件里；流由调用方管理）。</summary>
    IVideoDecoder Open(Stream stream);
}
