using Line.Framework.Types;

namespace Line.Framework.Graphics;

/// <summary>
/// 纹理：GPU 侧的像素数据容器。
/// <para>
/// 用途必须在创建时如实声明（见 <see cref="TextureUsage"/>），
/// 否则后续绑定时会被后端拒绝。
/// </para>
/// <para>
/// <see cref="Update"/> 支持局部更新，但每次调用都会产生一次上传 ——
/// 大纹理的首帧填充应尽量合并成一次调用。
/// </para>
/// </summary>
public interface ITexture : IDisposable, IName
{
    /// <summary>宽度（纹素）。</summary>
    uint Width { get; }

    /// <summary>高度（纹素）。一维纹理为 1。</summary>
    uint Height { get; }

    /// <summary>数组层数。非数组纹理为 1。</summary>
    uint ArrayLayers { get; }

    /// <summary>mip 层数。</summary>
    uint MipLevels { get; }

    /// <summary>深度（三维纹理用）。非三维纹理为 1。</summary>
    uint Depth { get; }

    /// <summary>维度与排布形式。</summary>
    TextureType Type { get; }

    /// <summary>像素格式。</summary>
    PixelFormat Format { get; }

    /// <summary>多重采样数。</summary>
    SampleCount SampleCount { get; }

    /// <summary>用途标志。</summary>
    TextureUsage Usage { get; }

    /// <summary>
    /// 上传像素数据到指定区域。
    /// <para>
    /// <b>width / height / depth 的默认值按 <paramref name="mipLevel"/> 计算</b>，
    /// 即该层的实际尺寸（<c>max(1, 基础尺寸 >> mipLevel)</c>），
    /// 不是 mip0 的尺寸。所以上传 mip 1 时留空即可，数据长度按该层算。
    /// </para>
    /// <para>
    /// <b>注意</b>：源数据必须是<b>紧密排列</b>的，没有 rowPitch 参数 ——
    /// 从一张大缓冲里上传子矩形时，需要先在 CPU 端拷成紧凑排布。
    /// </para>
    /// <para>
    /// <b>源数据的生命周期</b>：<paramref name="source"/> 只在<b>本次调用期间</b>需要有效。
    /// 实现在返回前会先把数据拷进自己的暂存/传输缓冲（不在返回后引用它），
    /// 所以调用方可以在 <c>Update</c> 一返回就复用或释放这块内存
    /// （例如视频帧的缓冲池）。
    /// </para>
    /// </summary>
    /// <param name="source">
    /// 源数据；长度必须恰好等于该区域的字节数
    /// （由 <see cref="PixelFormat"/> 与区域尺寸算出），不匹配会抛异常。
    /// </param>
    /// <param name="x">目标区域左上角 X。</param>
    /// <param name="y">目标区域左上角 Y。</param>
    /// <param name="z">目标区域起始深度（三维纹理用）。</param>
    /// <param name="width">区域宽度；null 表示从 x 到该 mip 层右边界。</param>
    /// <param name="height">区域高度；null 表示从 y 到该 mip 层下边界。</param>
    /// <param name="depth">区域深度；null 表示从 z 到该层末尾。</param>
    /// <param name="mipLevel">目标 mip 层。</param>
    /// <param name="arrayLayer">目标数组层。</param>
    void Update(
        ReadOnlySpan<byte> source,
        int x = 0,
        int y = 0,
        int z = 0,
        int? width = null,
        int? height = null,
        int? depth = null,
        uint mipLevel = 0,
        uint arrayLayer = 0
    );

    /// <summary>
    /// 读回纹理数据到 CPU 内存。与 <see cref="Update"/> 互为逆操作。
    /// <para>
    /// <b>区域语义与 <see cref="Update"/> 完全一致</b>：参数默认值（null = 到该 mip 层
    /// 边界）、mip/数组层编号、长度校验规则都相同。区别只在方向。
    /// </para>
    /// <para>
    /// <b>紧密排列</b>：写入 <paramref name="destination"/> 的数据没有 rowPitch，
    /// 按像素顺序排列，长度必须恰好等于该区域的字节数（由 <see cref="PixelFormat"/> 与
    /// 区域尺寸算出）。后端若有行对齐填充（staging 常见 256 字节对齐），须自行逐行拷出。
    /// </para>
    /// <para>
    /// <b>同步</b>：阻塞调用，返回时数据已写入 <paramref name="destination"/>，
    /// 且已包含此前提交到本设备的工作。因此很贵、会打断管线 ——
    /// 只应用于迁移、截图、校验等不使用每帧路径的场合。
    /// </para>
    /// </summary>
    /// <param name="destination">
    /// 目标缓冲；长度必须恰好等于该区域的字节数，不匹配会抛异常。
    /// </param>
    /// <param name="x">源区域左上角 X。</param>
    /// <param name="y">源区域左上角 Y。</param>
    /// <param name="z">源区域起始深度（三维纹理用）。</param>
    /// <param name="width">区域宽度；null 表示从 x 到该 mip 层右边界。</param>
    /// <param name="height">区域高度；null 表示从 y 到该 mip 层下边界。</param>
    /// <param name="depth">区域深度；null 表示从 z 到该层末尾。</param>
    /// <param name="mipLevel">源 mip 层。</param>
    /// <param name="arrayLayer">源数组层。</param>
    void Read(
        Span<byte> destination,
        int x = 0,
        int y = 0,
        int z = 0,
        int? width = null,
        int? height = null,
        int? depth = null,
        uint mipLevel = 0,
        uint arrayLayer = 0
    );
}
