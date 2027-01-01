using System.Buffers;
using Line.Framework.Types;

namespace Line.Framework.Graphics.Filters;

/// <summary>灰度：按权重混合 RGB（默认 Rec.709）。</summary>
public sealed class GrayscaleFilter : PixelFilter
{
    public float WeightR { get; set; } = 0.2126f;
    public float WeightG { get; set; } = 0.7152f;
    public float WeightB { get; set; } = 0.0722f;

    public override void Apply(ref PixelMaterial material)
    {
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            float g = p[i] * WeightR + p[i + 1] * WeightG + p[i + 2] * WeightB;
            p[i] = g;
            p[i + 1] = g;
            p[i + 2] = g;
        }
    }
}

/// <summary>反相：每个颜色通道 1 - c（alpha 不变）。</summary>
public sealed class InvertFilter : PixelFilter
{
    public override void Apply(ref PixelMaterial material)
    {
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = 1f - Math.Clamp(p[i], 0f, 1f);
            p[i + 1] = 1f - Math.Clamp(p[i + 1], 0f, 1f);
            p[i + 2] = 1f - Math.Clamp(p[i + 2], 0f, 1f);
        }
    }
}

/// <summary>亮度：每个 RGB 通道加固定偏移（-1~1）。</summary>
public sealed class BrightnessFilter : PixelFilter
{
    public float Offset { get; set; }

    public BrightnessFilter(float offset = 0.1f) => Offset = Math.Clamp(offset, -1f, 1f);

    public override void Apply(ref PixelMaterial material)
    {
        float o = Offset;
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = Math.Clamp(p[i] + o, 0f, 1f);
            p[i + 1] = Math.Clamp(p[i + 1] + o, 0f, 1f);
            p[i + 2] = Math.Clamp(p[i + 2] + o, 0f, 1f);
        }
    }
}

/// <summary>对比度：以 0.5 为中心缩放（1 = 不变，&gt;1 增大）。</summary>
public sealed class ContrastFilter : PixelFilter
{
    public float Factor { get; set; } = 1f;

    public ContrastFilter(float factor = 1.2f) => Factor = MathF.Max(0f, factor);

    public override void Apply(ref PixelMaterial material)
    {
        float f = Factor;
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = Math.Clamp((p[i] - 0.5f) * f + 0.5f, 0f, 1f);
            p[i + 1] = Math.Clamp((p[i + 1] - 0.5f) * f + 0.5f, 0f, 1f);
            p[i + 2] = Math.Clamp((p[i + 2] - 0.5f) * f + 0.5f, 0f, 1f);
        }
    }
}

/// <summary>饱和度：0 = 灰度，1 = 不变，&gt;1 更鲜艳。</summary>
public sealed class SaturationFilter : PixelFilter
{
    public float Factor { get; set; } = 1f;

    public SaturationFilter(float factor = 1.5f) => Factor = MathF.Max(0f, factor);

    public override void Apply(ref PixelMaterial material)
    {
        float f = Factor;
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            float r = p[i],
                g = p[i + 1],
                b = p[i + 2];
            float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            p[i] = Math.Clamp(l + (r - l) * f, 0f, 1f);
            p[i + 1] = Math.Clamp(l + (g - l) * f, 0f, 1f);
            p[i + 2] = Math.Clamp(l + (b - l) * f, 0f, 1f);
        }
    }
}

/// <summary>怀旧棕褐色。</summary>
public sealed class SepiaFilter : PixelFilter
{
    public override void Apply(ref PixelMaterial material)
    {
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            float r = p[i],
                g = p[i + 1],
                b = p[i + 2];
            p[i] = Math.Clamp(0.393f * r + 0.769f * g + 0.189f * b, 0f, 1f);
            p[i + 1] = Math.Clamp(0.349f * r + 0.686f * g + 0.168f * b, 0f, 1f);
            p[i + 2] = Math.Clamp(0.272f * r + 0.534f * g + 0.131f * b, 0f, 1f);
        }
    }
}

/// <summary>着色：RGB 乘以给定颜色（乘 alpha 混合强度 0~1）。</summary>
public sealed class TintFilter : PixelFilter
{
    public RgbaFloat Tint { get; set; }
    public float Amount { get; set; } = 1f;

    public TintFilter(RgbaFloat tint, float amount = 1f)
    {
        Tint = tint;
        Amount = Math.Clamp(amount, 0f, 1f);
    }

    public override void Apply(ref PixelMaterial material)
    {
        float a = Amount;
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = Math.Clamp(p[i] * (1f - a + a * Tint.R), 0f, 1f);
            p[i + 1] = Math.Clamp(p[i + 1] * (1f - a + a * Tint.G), 0f, 1f);
            p[i + 2] = Math.Clamp(p[i + 2] * (1f - a + a * Tint.B), 0f, 1f);
        }
    }
}

/// <summary>Gamma 校正：c → c^(1/gamma)。</summary>
public sealed class GammaFilter : PixelFilter
{
    private float _gamma = 1f;

    /// <summary>Gamma 值，必须为正数（非正或非有限值构造/赋值时回退到 1）。</summary>
    public float Gamma
    {
        get => _gamma;
        set => _gamma = float.IsFinite(value) && value > 0f ? value : 1f;
    }

    public GammaFilter(float gamma = 2.2f) => Gamma = gamma;

    public override void Apply(ref PixelMaterial material)
    {
        float g = Gamma;
        float inv = 1f / (g > 0f && float.IsFinite(g) ? g : 1f);
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = MathF.Pow(Math.Clamp(p[i], 0f, 1f), inv);
            p[i + 1] = MathF.Pow(Math.Clamp(p[i + 1], 0f, 1f), inv);
            p[i + 2] = MathF.Pow(Math.Clamp(p[i + 2], 0f, 1f), inv);
        }
    }
}

/// <summary>阈值二值化：亮度高于阈值取高色，否则取低色（保留 alpha）。</summary>
public sealed class ThresholdFilter : PixelFilter
{
    public float Level { get; set; } = 0.5f;
    public RgbaFloat High { get; set; } = new(1f, 1f, 1f, 1f);
    public RgbaFloat Low { get; set; } = new(0f, 0f, 0f, 1f);

    public ThresholdFilter(float level = 0.5f) => Level = Math.Clamp(level, 0f, 1f);

    public override void Apply(ref PixelMaterial material)
    {
        float lv = Level;
        var p = material.Pixels;
        var hi = High;
        var lo = Low;
        for (int i = 0; i < p.Length; i += 4)
        {
            float l = 0.2126f * p[i] + 0.7152f * p[i + 1] + 0.0722f * p[i + 2];
            var c = l >= lv ? hi : lo;
            p[i] = c.R;
            p[i + 1] = c.G;
            p[i + 2] = c.B;
        }
    }
}

/// <summary>可分离盒式模糊（半径像素，边界钳制）。</summary>
public sealed class BoxBlurFilter : PixelFilter
{
    /// <summary>半径上限（防止极端值导致每像素数十亿次采样/整数回绕）。</summary>
    public const int MaxRadius = 1024;

    private int _radius = 1;

    /// <summary>模糊半径（像素，1~<see cref="MaxRadius"/>）。</summary>
    public int Radius
    {
        get => _radius;
        set => _radius = Math.Clamp(value, 1, MaxRadius);
    }

    public BoxBlurFilter(int radius = 1) => Radius = radius;

    public override void Apply(ref PixelMaterial material)
    {
        int w = material.Width,
            h = material.Height;
        // 半径超过图像尺寸后边缘钳制使结果不再变化，直接限制到图像尺寸以内
        int r = Math.Clamp(Radius, 1, Math.Max(1, Math.Max(w, h)));
        float[] src = material.Pixels;
        int len = src.Length;
        // 临时缓冲用共享池租借（调用结束归还），避免每帧 Apply 都分配 8~16MB 托管数组；
        // 不用实例字段缓存（同一滤镜实例可能被并发调用）。
        float[] tmp = ArrayPool<float>.Shared.Rent(len);
        try
        {
            int div = r * 2 + 1;

            // 横向：滑动窗口（O(w*h)，边界钳制），不是每像素重扫 2r+1 次
            for (int y = 0; y < h; y++)
            {
                int row = y * w * 4;
                float rr = 0,
                    gg = 0,
                    bb = 0,
                    aa = 0;
                for (int k = -r; k <= r; k++)
                {
                    int xx = k < 0 ? 0 : (k >= w ? w - 1 : k);
                    int i = row + xx * 4;
                    rr += src[i];
                    gg += src[i + 1];
                    bb += src[i + 2];
                    aa += src[i + 3];
                }
                int o = row;
                tmp[o] = rr / div;
                tmp[o + 1] = gg / div;
                tmp[o + 2] = bb / div;
                tmp[o + 3] = aa / div;
                for (int x = 1; x < w; x++)
                {
                    int addX = x + r;
                    if (addX >= w)
                        addX = w - 1;
                    int subX = x - 1 - r;
                    if (subX < 0)
                        subX = 0;
                    int ia = row + addX * 4;
                    int isub = row + subX * 4;
                    rr += src[ia] - src[isub];
                    gg += src[ia + 1] - src[isub + 1];
                    bb += src[ia + 2] - src[isub + 2];
                    aa += src[ia + 3] - src[isub + 3];
                    o = row + x * 4;
                    tmp[o] = rr / div;
                    tmp[o + 1] = gg / div;
                    tmp[o + 2] = bb / div;
                    tmp[o + 3] = aa / div;
                }
            }

            // 纵向：同样滑动窗口，结果直接写回 src（读的是 tmp，不冲突）
            for (int x = 0; x < w; x++)
            {
                float rr = 0,
                    gg = 0,
                    bb = 0,
                    aa = 0;
                for (int k = -r; k <= r; k++)
                {
                    int yy = k < 0 ? 0 : (k >= h ? h - 1 : k);
                    int i = (yy * w + x) * 4;
                    rr += tmp[i];
                    gg += tmp[i + 1];
                    bb += tmp[i + 2];
                    aa += tmp[i + 3];
                }
                int o = x * 4;
                src[o] = rr / div;
                src[o + 1] = gg / div;
                src[o + 2] = bb / div;
                src[o + 3] = aa / div;
                for (int y = 1; y < h; y++)
                {
                    int addY = y + r;
                    if (addY >= h)
                        addY = h - 1;
                    int subY = y - 1 - r;
                    if (subY < 0)
                        subY = 0;
                    int ia = (addY * w + x) * 4;
                    int isub = (subY * w + x) * 4;
                    rr += tmp[ia] - tmp[isub];
                    gg += tmp[ia + 1] - tmp[isub + 1];
                    bb += tmp[ia + 2] - tmp[isub + 2];
                    aa += tmp[ia + 3] - tmp[isub + 3];
                    o = (y * w + x) * 4;
                    src[o] = rr / div;
                    src[o + 1] = gg / div;
                    src[o + 2] = bb / div;
                    src[o + 3] = aa / div;
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmp);
        }
    }
}

/// <summary>锐化：中心 + 四邻域拉普拉斯（3×3，<see cref="Amount"/> 控制强度）。</summary>
public sealed class SharpenFilter : PixelFilter
{
    public float Amount { get; set; } = 1f;

    public SharpenFilter(float amount = 1f) => Amount = MathF.Max(0f, amount);

    public override void Apply(ref PixelMaterial material)
    {
        int w = material.Width,
            h = material.Height;
        float a = Amount;
        var src = material.Pixels;
        int len = src.Length;
        // 共享池租借输出缓冲（调用结束归还），避免每帧 Apply 分配整幅图像的托管数组
        var dst = ArrayPool<float>.Shared.Rent(len);
        try
        {
            Array.Copy(src, dst, len);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        float center = src[i + c];
                        float sum = 0f;
                        int cnt = 0;
                        if (x > 0) { sum += src[i - 4 + c]; cnt++; }
                        if (x < w - 1) { sum += src[i + 4 + c]; cnt++; }
                        if (y > 0) { sum += src[i - w * 4 + c]; cnt++; }
                        if (y < h - 1) { sum += src[i + w * 4 + c]; cnt++; }
                        float avg = cnt > 0 ? sum / cnt : center;
                        dst[i + c] = Math.Clamp(center + (center - avg) * a, 0f, 1f);
                    }
                }
            }
            Array.Copy(dst, src, len);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(dst);
        }
    }
}

/// <summary>暗角：离中心越远越暗（<see cref="Strength"/> 0~1）。</summary>
public sealed class VignetteFilter : PixelFilter
{
    public float Strength { get; set; } = 0.5f;
    public float Radius { get; set; } = 0.7f;

    public VignetteFilter(float strength = 0.5f, float radius = 0.7f)
    {
        Strength = Math.Clamp(strength, 0f, 1f);
        Radius = Math.Max(0.01f, radius);
    }

    public override void Apply(ref PixelMaterial material)
    {
        int w = material.Width,
            h = material.Height;
        float cx = w * 0.5f,
            cy = h * 0.5f;
        float maxDist = MathF.Sqrt(cx * cx + cy * cy);
        float s = Strength,
            r = Radius;
        var p = material.Pixels;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float dx = (x + 0.5f - cx) / maxDist;
                float dy = (y + 0.5f - cy) / maxDist;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                float t = Math.Clamp((d - r) / MathF.Max(1e-4f, 1f - r), 0f, 1f);
                float k = 1f - s * t * t;
                int i = (y * w + x) * 4;
                p[i] *= k;
                p[i + 1] *= k;
                p[i + 2] *= k;
            }
        }
    }
}

/// <summary>通道混合：3×3 矩阵 + 偏移（按行输出 R/G/B）。</summary>
public sealed class ChannelMixerFilter : PixelFilter
{
    public float[] Matrix { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    public float OffsetR { get; set; }
    public float OffsetG { get; set; }
    public float OffsetB { get; set; }

    public override void Apply(ref PixelMaterial material)
    {
        var m = Matrix;
        if (m == null || m.Length < 9)
            return;
        var p = material.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            float r = p[i],
                g = p[i + 1],
                b = p[i + 2];
            p[i] = Math.Clamp(m[0] * r + m[1] * g + m[2] * b + OffsetR, 0f, 1f);
            p[i + 1] = Math.Clamp(m[3] * r + m[4] * g + m[5] * b + OffsetG, 0f, 1f);
            p[i + 2] = Math.Clamp(m[6] * r + m[7] * g + m[8] * b + OffsetB, 0f, 1f);
        }
    }
}
