using Line.Framework.Video;

namespace Line.Framework.Graphics;

/// <summary>
/// 视频帧 → 纹理的桥接扩展。
/// <para>
/// <b>依赖方向：视频核心不认识图形</b>（<c>Line.Framework.Video</c> 里没有
/// <see cref="IGraphicsDevice"/>/<see cref="ITexture"/>）；所以转换放在图形这一侧，
/// 以扩展方法的形式提供。
/// </para>
/// </summary>
public static class VideoGraphicsExtensions
{
    /// <summary>
    /// 视频像素格式 → 图形层的纹理格式（都按 UNorm 解释）。
    /// <para>图形层的 <see cref="PixelFormat"/> 没有 24 位 RGB/BGR，这两种会抛
    /// <see cref="NotSupportedException"/>（要上纹理请用 32 位格式的解码输出）。</para>
    /// </summary>
    public static PixelFormat ToPixelFormat(this VideoPixelFormat format) =>
        format switch
        {
            VideoPixelFormat.Rgba8 => PixelFormat.R8G8B8A8UNorm,
            VideoPixelFormat.Bgra8 => PixelFormat.B8G8R8A8UNorm,
            _ => throw new NotSupportedException($"图形层不支持该像素格式对应的纹理：{format}"),
        };

    /// <summary>
    /// 把一帧上传到调用方给的纹理（不校验尺寸；尺寸不符时由后端拒绝或裁剪）。
    /// </summary>
    public static void UpdateTexture(this IVideoFrame frame, ITexture texture)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(texture);
        texture.Update(frame.Pixels.Span);
    }

    /// <summary>
    /// 帧 → 纹理（快速转换）：<paramref name="reuse"/> 尺寸与格式都匹配时直接更新它
    /// （不重建纹理、不产生资源垃圾），否则新建一张返回。
    /// <para>
    /// GPU 资源要在设备线程上创建；本方法不做线程封送（由调用方保证，例如放在控件的
    /// <c>BuildContent</c> 里）。
    /// </para>
    /// </summary>
    public static ITexture ToTexture(this IVideoFrame frame, IGraphicsDevice device, ITexture reuse = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(device);

        var format = frame.PixelFormat.ToPixelFormat();
        if (reuse != null)
        {
            if (reuse.Width == (uint)frame.Width && reuse.Height == (uint)frame.Height && reuse.Format == format)
            {
                frame.UpdateTexture(reuse);
                return reuse;
            }
        }

        var texture = device.ResourceFactory.CreateTexture(
            new TextureCreateInfo
            {
                Width = (uint)frame.Width,
                Height = (uint)frame.Height,
                Format = format,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                ArrayLayers = 1,
            }
        );
        try
        {
            frame.UpdateTexture(texture);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }
}
