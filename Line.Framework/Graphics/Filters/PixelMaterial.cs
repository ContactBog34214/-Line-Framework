using Line.Framework.Types;

namespace Line.Framework.Graphics.Filters;

/// <summary>
/// 核心的像素材质：交错 RGBA（float，0..1）缓冲，可被滤镜<b>原地</b>修改。
/// <para>滤镜管线（<see cref="FilterContainer"/>）与预设滤镜（<c>*Filter</c>）都在这种材质上工作；
/// 与具体图形后端无关（CPU 端处理）。</para>
/// </summary>
public sealed class PixelMaterial
{
    /// <summary>像素宽度。</summary>
    public int Width { get; }

    /// <summary>像素高度。</summary>
    public int Height { get; }

    /// <summary>交错 RGBA 数据，长度 = Width * Height * 4（0..1 线性值）。</summary>
    public float[] Pixels { get; }

    public PixelMaterial(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new float[RequiredLength(width, height)];
    }

    /// <summary>
    /// 用给定像素数组构造材质。<b>会拷贝传入数组</b>（不共享引用），
    /// 之后调用方修改原数组不会影响材质。
    /// </summary>
    public PixelMaterial(int width, int height, float[] pixels)
    {
        int required = RequiredLength(width, height);
        if (pixels == null)
            throw new ArgumentNullException(nameof(pixels));
        if (pixels.Length != required)
            throw new ArgumentException($"像素数组长度必须等于 Width * Height * 4（需要 {required}，实际 {pixels.Length}）。", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = (float[])pixels.Clone();
    }

    /// <summary>校验尺寸并返回所需的像素数据长度（checked，防止 int 溢出）。</summary>
    private static int RequiredLength(int width, int height)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height));
        long count;
        try
        {
            count = checked((long)width * height * 4);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "尺寸过大，Width * Height * 4 超出可表示范围。");
        }
        if (count > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(width), "尺寸过大，像素数据长度超出数组上限。");
        return (int)count;
    }

    /// <summary>校验像素坐标范围。</summary>
    private void ValidateCoordinates(int x, int y)
    {
        if ((uint)x >= (uint)Width)
            throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException(nameof(y));
    }

    /// <summary>像素总数（Width * Height）。</summary>
    public int PixelCount => Width * Height;

    /// <summary>复制一份材质（共享尺寸，像素数据独立）。</summary>
    public PixelMaterial Clone()
    {
        var clone = new PixelMaterial(Width, Height);
        Array.Copy(Pixels, clone.Pixels, Pixels.Length);
        return clone;
    }

    /// <summary>用同一颜色填满。</summary>
    public void Clear(RgbaFloat color)
    {
        for (int i = 0; i < Pixels.Length; i += 4)
        {
            Pixels[i] = color.R;
            Pixels[i + 1] = color.G;
            Pixels[i + 2] = color.B;
            Pixels[i + 3] = color.A;
        }
    }

    public RgbaFloat GetPixel(int x, int y)
    {
        ValidateCoordinates(x, y);
        int i = (y * Width + x) * 4;
        return new RgbaFloat(Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
    }

    public void SetPixel(int x, int y, RgbaFloat color)
    {
        ValidateCoordinates(x, y);
        int i = (y * Width + x) * 4;
        Pixels[i] = color.R;
        Pixels[i + 1] = color.G;
        Pixels[i + 2] = color.B;
        Pixels[i + 3] = color.A;
    }

    /// <summary>从交错 RGBA8 字节缓冲填充（sRGB 直接当 0..1 用，不做色彩空间转换）。</summary>
    public void LoadRgba32(ReadOnlySpan<byte> rgba)
    {
        int n = Pixels.Length;
        if (rgba.Length < n)
            throw new ArgumentException("RGBA8 数据长度不足。", nameof(rgba));
        for (int i = 0; i < n; i++)
            Pixels[i] = rgba[i] / 255f;
    }

    /// <summary>导出为交错 RGBA8 字节（钳到 0..255）。</summary>
    public void SaveRgba32(Span<byte> destination)
    {
        int n = Pixels.Length;
        if (destination.Length < n)
            throw new ArgumentException("目标缓冲太小。", nameof(destination));
        for (int i = 0; i < n; i++)
        {
            // 先对浮点值钳制再转整数：超范围/NaN/Infinity 直接转 int 会变成 int.MinValue 等异常值
            float v = Pixels[i] * 255f;
            if (!(v > 0f))
                v = 0f;
            else if (v > 255f)
                v = 255f;
            destination[i] = (byte)MathF.Round(v);
        }
    }

    public byte[] ToRgba32()
    {
        byte[] result = new byte[Pixels.Length];
        SaveRgba32(result);
        return result;
    }

    public static PixelMaterial FromRgba32(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var m = new PixelMaterial(width, height);
        m.LoadRgba32(rgba);
        return m;
    }
}
