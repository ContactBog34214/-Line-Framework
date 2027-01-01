# 2027 H1 路线图实施方案

状态：**进行中**（2026-12-27 起）。范围与顺序来自记忆图谱里的「Line.Framework 2027 H1 路线图」，
本文档给出每个条目的设计、接口、验收点与风险。标签：C = `Line.Framework`（Core）、
D = `Line.Framework.Default`、3C/3D = DepthScope（本期无条目）。

已完成的路线图条目：**4) D Audio｜内置 miniaudio 多平台原生库**（PR #132/#133，10 平台原生库 +
iOS xcframework + 托管侧平台化后端，已于 2026-12-26 发版）。

明确的非目标（不变）：不做控件库、不做动画变换系统、不做配置管理层、不做「按清单创建实例」层。

---

## 1) D Audio｜Miniaudio 流式缓冲自动卸载

### 问题

不可定位的流式 Channel（输入回环、实时 PCM）走 `PcmStreamBuffer` 的增量缓冲：
历史帧全部保留在 `float[]` 里，`Position` / `GetSample` 依赖从 0 开始的绝对时间轴，
长时间运行内存线性增长（2ch/48k ≈ 384 KB/s）。

### 设计

`PcmStreamBuffer` 引入**窗口基址**：

- **窗口视图**：把 `BaseFrame`（绝对帧号，64 位 `long`，`data[0]` 对应它）、`BufferedFrames`
  （已从流读入的总帧数，即绝对上界，`long`）和窗口数组**封装成一个不可变视图对象**
  （`WindowView(long BaseFrame, long BufferedFrames, float[] Data, ...)`），用原子引用交换一次性
  发布；读端（音频线程 `GetSample`/`EnsureFrame`）只读一次视图引用并据此访问——不会出现
  「新 `BaseFrame` 配旧数组」的错位。**统一命名**：绝对上界一律叫 `BufferedFrames`（不再使用
  `TotalFrames`），窗口基址一律叫 `BaseFrame`。
- 读取窗口：`[BaseFrame, BufferedFrames]`。
- `GetSample(frame, ch)`：`frame < BaseFrame` 或 `>= BufferedFrames` 返回 0（已被卸载的历史帧）。
- `EnsureFrame(frame)`：`frame < BaseFrame` 直接返回 `false`（不再尝试补读历史）。
- `TrimBefore(long frame)`：**不原地搬移正被读取的数组**——按 `[frame, BufferedFrames]` 构造
  新的活动窗口数组并原子替换窗口引用（读端经原子读取当前视图访问，切换瞬间旧视图仍完整可用；
  音频线程不会读到错位帧/越界）；数组在空闲时按 2 倍/1/4 规则收缩。`Reset()` 归零基址。

`IPcmChannelSource` 增加：

- `long BaseFrame { get; }` —— 当前窗口基址（可定位/全量载入的 Channel 恒为 0；
  与 64 位帧号一致，长时间运行的流式 Channel 不会溢出）。
- 不再定义 `ReportPosition` 方法：每个 `VirtualAudio` 自己持有原子位置字段
  （`Volatile.Write` 发布），由音频线程在混音步后写入；Channel 只维护「存活 Audio 引用列表」
  （`RegisterAudio`/`UnregisterAudio`，仅逻辑线程增删）。后台卸载线程遍历引用列表读各 Audio
  的原子位置算出 `trim = min(存活 Audio 位置) - MarginFrames`；音频线程不做 min/trim。

`VirtualAudioChannel` / `MiniaudioChannel`（非可定位、非 `allowSeek` 的流式模式）：

- 音频线程混音后只写 `VirtualAudio` 自己的位置原子字段（`VirtualAudio.PositionFrames`，O(1)，
  **音频线程不做 min/trim 计算、不搬数组、不 Trim**）；`trim` 计算与真正的
  `buffer.TrimBefore(trim)`（构造新窗口数组并原子替换）全部由后台卸载线程完成（可定位 Channel 是 no-op）。
- 每个 `Audio` 实例记录自己当前的最小需要帧（`VirtualAudio.PositionFrames` 向下取整，独立原子字段），
  `VirtualAudioChannel`/`MiniaudioChannel` 维护存活 Audio 引用列表；**后台卸载线程**计算
  `trim = min(存活 Audio 位置) - MarginFrames`（`MarginFrames = 1s` 采样帧，给插值/微小回退留余量）
  并执行 Trim；音频线程不参与 min/trim 计算（详见下方并发约定）。
  **并发约定（无锁：位置写在 `VirtualAudio.PositionFrames` 原子字段上）**：
  - 每个 Audio 实例的位置是**自己的原子字段**（`Volatile.Write` 发布）；音频线程混音后
    只写自己这个字段（O(1)、不复制表、不做 min 计算、不在音频线程分配），**不计算 trim**。
  - Channel 维护「存活 Audio 引用列表」：逻辑线程 CreateAudio 成功后 `RegisterAudio(audio)`、
    Audio Dispose 时 `UnregisterAudio(audio)`（**只有逻辑线程增删列表**，用 CAS/短锁保证
    与并发更新不丢失条目）；`IPcmChannelSource` 相应增加
    `void RegisterAudio(VirtualAudio audio)` / `void UnregisterAudio(VirtualAudio audio)` 契约。
  - `min(存活 Audio 位置)` 与 `trim` 全由后台卸载线程计算：它通过原子交换拿到的**不可变
    Audio 引用数组快照**遍历（增删时构造新数组原子替换，后台遍历期间不受 Register/Unregister
    影响、也不会漏读），读取各 Audio 的原子位置字段算出 `trim = min - MarginFrames`；
    音频线程从不等待、不复制表、不做 min。
  - `TrimBefore` 与音频线程读取的并发协议：Trim **不原地搬移正在被读的数组**，而是构造新的
    窗口数组/视图后原子替换（音频线程通过原子读取当前窗口引用访问 `GetSample`/`EnsureFrame`，
    切换瞬间旧视图仍完整可用），避免后台搬移/`Resize` 时音频线程读到错位帧或越界。
- 没有存活 Audio 时保持**有界**：流式 Channel 暂停/丢弃继续读入的新帧（窗口上限 ≤ 1s），
  直到新 Audio 创建才恢复读取（否则没有 min 驱动 Trim，缓冲会无界增长）；
  新 Audio 从当前 `BaseFrame` 开始播放（卸载掉的历史帧不可回放，与「流式 Channel 只能定位到已缓冲位置」一致）。
- 新 Audio 的初始位置 = 当前 `BaseFrame`（`VirtualAudio` 构造时读 `channel.BaseFrame`；
  `Play(restart: true)` 仍走 `BaseFrame` 而不是 0，可定位 Channel 的 BaseFrame 恒 0）。
- `Position` 对非可定位流：语义仍为绝对源时间轴；允许读取的窗口是 `[BaseFrame, BufferedFrames]`，
  定位到已被卸载的位置抛 `NotSupportedException`。
- `Stop()` 与 `Play(restart: true)` 也复位到 `BaseFrame`（而不是 0）；非可定位流停止/从头
  播放都从当前保留窗口起点开始，避免落到已卸载的历史帧上。

### 验收

- 虚拟输入回环串进播放，长时间推进（模拟分钟级）后 `PcmStreamBuffer` 活动帧数保持有界
  （约 1 秒 + 混音块），不再线性增长。
- 可定位（文件/字节/PcmFloatStream）行为完全不变（BaseFrame 恒 0、可 seek/loop）。
- 单 Audio 暂停时该 Audio 位置之前的帧不卸载（不会吃掉它需要的帧）。
- 多 Audio 复用同一流式 Channel 时以最小位置为准。
- 保留量有界的暂停/停止策略：暂停/停止的实例仍保留自己的位置（保证恢复时不错位），
  但若它长期停在旧位置而同一流上其它实例持续推进，窗口会被该位置钉住而增长。
  需要严格有界时由调用方结束/释放暂停实例（释放后从存活表移除，不再参与最小位置）；
  被卸载的历史帧不可回放，恢复/重新播放从当前 `BaseFrame` 开始。

---

## 2) C Audio｜混响 / 压缩 / EQ 等音频插件

在 `Line.Framework/Audio/Plugins/`（纯托管、跨后端、实现 `IPcmAudioPlugin`）：

- `ReverbPlugin`（Schroeder 经典结构）：每声道 4 个并行梳状滤波器（带阻尼低通）+
  2 个串联全通滤波器；参数 `RoomSize`（0~0.98，作为反馈系数使用；上限封顶在 1 以下，
  保证阻尼低通在低频接近单位增益时尾音仍会衰减、不会自激叠加到削波；0 = 无尾音旁路湿声）、
  `Damping`（0~1）、`Mix`（0~1 干湿比）；延迟线长度按采样率缩放（基准 44.1k）。`Reset()` 清状态；
  实现 `IAudioTailPlugin`，源播完后继续排空尾音。
- `CompressorPlugin`：阈值 `ThresholdDb`（默认 -18）、压缩比 `Ratio`（1~20）、
  启动 `AttackMs`、释放 `ReleaseMs`、补偿增益 `MakeupDb`、软拐点 `KneeDb`；
  每声道独立包络跟随（峰值检波），增益约简量 `GainReductionDb` 只读供 UI 显示
  （音频线程写、UI 线程读：用 `Volatile.Write/Read`/原子字段发布，避免撕裂/旧值）；
  内部 64-bit 计算防炸，输出硬限幅到 [-1, 1] 可选（`LimitOutput`）。
- `EqPlugin`：多段双二阶滤波器（Direct Form II Transposed），默认三段：
  LowShelf（低架，可调 `LowGainDb`，频率 `LowFreq`）、Peak（`MidGainDb`/`MidFreq`/`MidQ`）、
  HighShelf（`HighGainDb`/`HighFreq`）。也提供 `AddBand(EqBandType, freq, gainDb, q)`
  任意段数；参数变更时由**写侧一次性算好整套新系数**并随不可变参数对象原子发布
  （`Volatile.Write` 引用），音频线程只读已发布的系数集，不在 `Process` 里重算/分配。
- 所有插件共用：`Enabled` 旁路、线程安全：**参数用不可变参数对象 + 原子引用交换发布**
  （写入侧构造新的只读参数对象，用 `Volatile.Write` 一次替换引用；音频线程每块开头
  `Volatile.Read` 取一次引用并整块使用这份不可变对象），因此不会读到跨字段的半更新组合
  （逐字段读 volatile 不是原子操作，不能依赖）；更新在下一个块生效。构造即用、`Dispose` 走 `AudioPlugin` 基类。

### 验收

- 用 `SoftwareAudioSystem` + 1kHz 正弦测：EQ 低/中/高增益改变对应频段幅度、压缩器把
  0dBFS 输入压到 -18dB 附近并给出 `GainReductionDb`、混响延长尾音（能量衰减变慢）。
- 插件可挂 Audio/Group（既有语义），多次 `Process` 不分配托管内存。

---

## 3) D Video｜视频解码

### Core 抽象（`Line.Framework/Video/`，零原生依赖）

- `VideoInfo`：`Width`、`Height`、`FrameRate`（double）、`Duration`（TimeSpan，未知为负）、
  `FrameCount`（long，未知为 -1）、`PixelFormat`（RGBA32）。
- `VideoFrame`：`byte[] Pixels`（交错 RGBA，一行 `Width*4` 字节）、`Width`、`Height`、
  `TimeSpan Time`、`long Index`；`CopyTo(Span<byte>)`。
- `IVideoDecoder : IDisposable`：`VideoInfo Info`、`VideoFrame ReadFrame()`（返回 null = 读完）、
  `bool Seek(TimeSpan position)`、`void Reset()`（不放 `Ended` 事件：`ReadFrame()` 返回 null 即表示读完）。
- `IVideoDecoderFactory`：`bool CanDecode(string path)` / `IVideoDecoder Open(string path)` 与
  `bool CanDecode(Stream)` / `IVideoDecoder Open(Stream)`（路径与流两套，`VideoDecoders.Open` 都经工厂探测）。
  **流所有权**：传入的 `Stream` 始终归调用方所有——`Open(Stream)` 与解码器**不关闭、不释放**该流；
  解码器只读取它（不可定位流被内部复制到临时文件/缓冲后会推进原流到末尾）。
  为不可定位流创建的内部可定位缓冲/临时文件由**返回的解码器持有，在其 `Dispose` 时释放/删除**；
  `FfmpegVideoDecoder` 只在拿到不可定位流时落**一次**临时文件（`Open(Stream)` 已缓冲的则直接复用
  文件路径），不重复复制。
  `VideoDecoders` 静态注册表（Core 提供 `Register` / `Open(string path)` / `Open(Stream)`，
  Default 模块初始化时注册 FFmpeg 工厂）。

### Default 实现（`Line.Framework.Default/Video/`）

`FfmpegVideoDecoder`：不引入 P/Invoke 绑定，而是**调用 `ffmpeg` 子进程**产出 `rawvideo rgba`
（`-i <path> -f rawvideo -pix_fmt rgba -vsync 0 -`），逐帧读 `Width*Height*4` 字节：

- 打开时先 `ffprobe`（`-v quiet -print_format json -show_streams -show_format`）取宽高/帧率/时长；
  没有 ffprobe 时退回 `ffmpeg -i` 解析（stderr 解析）。找不到 ffmpeg 抛
  `NotSupportedException`（明确提示安装 FFmpeg）。
- 流输入（`Stream`）：先落临时文件（`Path.GetTempFileName()`，`Dispose` 删除），
  临时文件路径按 `VideoDecoders.Open(string path)` 打开；**打开失败路径（ffprobe/ffmpeg 探测
  或启动抛异常）必须用 try/catch 删除已创建的临时文件**（对象未构造完成时 Dispose 不会执行）。
- **工厂探测契约**：`VideoDecoders.Open(Stream)` 依次问各工厂的 `CanDecode(Stream)`，
  因此 `CanDecode` **不得消费流**（只能读可回退的头部并在返回前恢复 `Position`，
  或只检查 `CanSeek`/长度）；**`VideoDecoders.Open(Stream)` 内部处理不可定位流**：
  探测前先把不可定位流一次性复制到可定位缓冲（或直接抛 `NotSupportedException` 明确拒绝），
  不把"先缓冲"的责任推给调用方，避免多工厂探测把流读过头导致后续拿到截断数据。
- `Seek`：重新启动子进程带 `-ss <seconds>`（粗定位）；记下 `-ss` 起点偏移并加到每帧的
  `VideoFrame.Time`（与 `Index`）上，使 Seek 后首帧时间≈目标位置（不是从 0 重新开始）。
- **帧时间限制**：rawvideo 管道只传 RGBA 字节、不解多路时间戳，`VideoFrame.Time` 按帧率/
  帧序号重建，因此只对恒定帧率（CFR）输入准确；VFR 或带时间戳间隙的视频按名义帧率近似，
  不保证逐帧 PTS（后续若要支持 VFR 需在 ffmpeg 侧用 `-vf showinfo`/mkv 等带时间戳的封装）。
- 子进程 stdout 逐帧读取；**stderr 必须同时异步排空**（`RedirectStandardError` + 后台读取泵，
  每个子进程绑定自己的泵并在 Dispose/结束时收尾），否则 stderr 管道写满会让 ffmpeg 阻塞、
  进而卡住 stdout 读取（死锁）。结束时 stdout 读不满一帧即视为 EOF。
  **子进程释放顺序**：Dispose / Seek 重启子进程前，必须先 `Kill` 旧进程 →
  `WaitForExit` → 关闭并等待 stdout/stderr 读取泵结束（避免僵尸进程/未回收管道）。
  **临时输入文件**只由 `Dispose` 删除：`Seek` 重启子进程仍要读同一个临时文件，
  不能删除；Windows 上必须先等旧进程退出（释放文件句柄）再删，否则删除会失败。
- 同时提供 `VideoModule`（`Line.Framework.Default/App/Modules/Video/VideoModule.cs`？）
  —— 按现有模块结构提供 `IVideoDecoderFactory` 的注册与 `Video` 资源类型（`TVideo/RVideo`
  可选；先提供 `VideoDecoder` 工厂 + `VideoResource` 包装，模块注册 `Video` 类型供资源管理器加载）。

### 验收

- 本机用 ffmpeg 生成测试 mp4（lavfi testsrc），`FfmpegVideoDecoder` 读出正确宽高/帧数，
  帧像素首帧非空、时间递增；`Seek(0.5s)` 后读帧时间接近目标；读完 `ReadFrame()==null`。
- 无 ffmpeg 环境：`VideoDecoders.Open` 抛带提示的 `NotSupportedException`，
  不崩溃、不影响框架其它功能。

---

## 4) D Audio｜内置 miniaudio 多平台原生库 —— 已完成

见 `docs/native-build.md` §11；收尾只需同步文档开头的「未实施」旧状态（顺手做）。

---

## 5) D Text｜复杂文本（shaping）

现状：HarfBuzz 整形 + Skia 光栅化已落地（PR #113），但只有**词/字级别的逐字素断行**
（任意位置可断）与**单方向左→右**输出：缺 bidi（双向文本）、缺 UAX #14 断行机会、
整形时未显式传方向/脚本（HarfBuzz `GuessSegmentProperties` 按全段猜，混合方向段会错）。

### 设计（全部在 Core 的 `Line.Framework/UI/Text/`，Default 只补 HarfBuzz 方向）

- **双向文本（UAX #9 简化实现）** `Bidi.cs`：
  - 字符分类（L/R/AL/EN/AN/ES/ET/CS/NSM/BN/B/S/WS/ON）、段落级 base direction 推断
    （首个强字符，缺省 LTR）、弱类型（W1–W7）、中性类型（N1/N2，括号对简化为 ON）、
    隐式级别（I1/I2）、行尾复位（L1）与重排（L2）；不含显式嵌入/覆盖控制符。
  - 输出每字符的 bidi level；`ParagraphDirection` 选项（自动/LTR/RTL）。
  - 在 `DefaultTextLayout` 中**先按显式换行拆段落、对每个段落用首个强字符解析段落基础方向**
    （Auto 时；整段各行共用同一个基础方向，不按行各自猜），对每行解析级别并切出 level 相同的 run，
    按视觉顺序（L2）重排，run 内以 RTL/LTR 方向调用
    `ITextFont.Shape`（HarfBuzz 显式设置 Direction）。
- **UAX #14 断行机会（简化）** `LineBreak.cs`：按 Unicode 行类近似表（空格、连字符、
  CJK 表意字、标点、数字等）给出可断点；优先在断点处断行，超长单词再逐字素硬断；
  禁则（行首闭合标点、行尾开始标点）用简表处理。
- `ITextFont` 增加带方向的整形重载：
  `void Shape(string text, int start, int length, float pixelSize, bool rightToLeft, List<ShapedGlyph> glyphs)`；
  接口给默认实现（DIM）转发旧签名，Default 的 `Font` 实现为 `hbBuffer.Direction = rightToLeft ? RTL : LTR`，
  并显式设 `Script`（按文本脚本猜测，HarfBuzz `GuessSegmentProperties` 之后覆盖方向即可）。
  **脚本边界（已知限制）**：排版器目前只按「样式 + bidi 级别」切 run，`Shape` 内部用
  `GuessSegmentProperties` 按 run 内首个非通用脚本猜脚本；同一 LTR run 内混排多种脚本
  （如拉丁 + 天城文）时，后者可能缺少脚本专属 shaping。后续可在切 run 时额外按
  Unicode script 边界切分（本期未做）。
- `TextLayoutOptions` 增加 `ParagraphDirection`（枚举 `Auto`/`LeftToRight`/`RightToLeft`）。
- `ITextLayout.IndexPosition` / `Wrap` 在 bidi/断行变化下仍正确（测试覆盖 RTL/阿拉伯文/中文标点）。

### 验收

- 混排「hello مرحبا 123」：视觉顺序正确，阿拉伯文字母连写（HarfBuzz 负责），
  `IndexPosition` 与视觉位置单调一致（LTR 部分）。
- 纯中文长句在标点处优先断行、行首不出现 `，。！？`；超长英文单词能硬断不溢出。
- 现有 LTR 文本行为、`Wrap` 结果与旧版一致（除新增断行机会外）。

---

## 6) D Text｜富文本

### 设计

- **Core 解析器** `Line.Framework/UI/Text/RichText.cs`：
  - 标记语法：`<b>…</b>` 粗体、`<i>…</i>` 斜体、`<color=#RRGGBBAA>…</color>`（也支持
    `#RGB`/命名色？先支持 `#RRGGBB` 与 `#RRGGBBAA`）、`<size=数字>…</size>`（相对缩放倍率或
    px？用相对 `FontScale`，更利于缩放）、`<font=id>…</font>`（字体资源 id）、
    `<br/>` 换行；`<<` 与 `>>` 转义尖括号；未知标签按文本保留。
  - 输出 `List<RichTextSpan>`：`Text`、`Bold`、`Italic`、`Color`（`RgbaFloat?`）、
    `FontScale`（float，默认 1）、`FontId`（string，null=控件默认链）。
  - 栈式解析，未闭合标签容忍；解析 O(n)。
- **Default 控件** `UIRichText : UIWidget`（`Line.Framework.Default/UIWidgets/UIRichText.cs`）：
  - 属性沿用 `UIText` 风格：`Text`（DynamicValue<string>）、`FontId`、`FontSize`、`LineSpacing`、
    `LetterSpacing`、`XAlignment`/`YAlignment`、`color`（基色，span 的颜色覆盖它）、
    `AutoBreakLine`、`CanScale = true`、`AutoSize`? 暂不做自动尺寸。
  - 排版：按 span 切行（段内按 font/scale 选择字体，Bold/Italic 通过字体链/合成
    —— 若字体 id 含 Bold/Italic 变体？不强制，先作为样式标记透传并允许字体实现用
    `ITextFont` 的变体；若字体不支持则退化为同字形、颜色/字号仍生效）。
  - 整行文本先做一次 bidi 级别计算，再按「样式 + bidi 级别」切 run 整形，最后对整行做 L2 重排
    （不同样式的 RTL/LTR 片段也能正确相对排序）；测量与绘制共用同一套
    `BuildVisualRuns` 结果，换行/对齐与实际字形宽度一致；粗体双绘偏移、斜体切变合成。
    逐字形调用 `Font.GetGlyphTexture` 写 quad，复用 `UIText` 的颜色/颜色字形处理。
  - 与 `UIText` 一致的 `ContentIncomplete`（字体未就绪重试）与重建缓存（靠 `Refresh`）。
  - 提供 `PlainText`（去标签后的文本）、`RichTextSpans` 供测试/外部使用。

### 验收

- 解析器测试：嵌套、属性、转义、未闭合、未知标签。
- 控件：多颜色/多字号混排能构建顶点（用字体资源 + 无头渲染测试或顶点写入器假实现检查）。
- 与 `UIText` 相同字体的纯文本渲染结果一致（基线/断行/字距）。

---

## 7) C Input｜手柄 / Joystick / MIDI / Tablet / Pen 的事件类型

现状：`TouchEvent`、`PenEvent`、`KeyboardEvent`、`Mouse*Event`、`TextInputEvent` 已有
（`IO/Events/`）；缺手柄、Joystick、MIDI。Tablet = 数位板/笔，`PenEvent` 已覆盖
（`PenId`/`Phase`/`Pressure`/`Tilt`/`IsEraser`），补 `TabletEvent` 别名不必要，
文档里注明「数位板/触控笔由 PenEvent 承载」。

**已知限制（压力/倾斜）**：SDL3 把压力与倾角放在独立的 `PenAxis` 事件流里，
当前 `SDL3EventConverter.ToPenEvent` 把 `Pressure` 固定为 1、`Tilt` 固定为 0（未做
`PenAxis` 状态合并），所以硬件压力/倾角暂不可用；PenEvent 只有位置/阶段/橡皮擦信息。
（若要拿到真实压力/倾角，需在转换器里按 `PenId` 缓存 `PenAxis` 值并在下一次
PenMotion/PenDown 时合入。）

新增（`Line.Framework/IO/Events/DeviceEvents.cs` 或 `PeripheralEvents.cs`，全部是 `IWindowEvent`）：

- `GamepadEvent`：
  - `GamepadEventType`：`Button` / `Axis` / `Connected` / `Disconnected`，统一用单个
    `GamepadEventType Type` 字段表示事件种类（不拆成多个布尔/独立字段）。
  - 字段：`int DeviceId`、`GamepadButton Button`、`bool IsDown`、`GamepadAxis Axis`、`float AxisValue`
    （-1..1）、`GamepadEventType Type`（Button/Axis/Connected/Disconnected）与设备名 `DeviceName`。
  - 枚举 `GamepadButton`：South/East/West/North/Back/Guide/Start/LeftStick/RightStick/
    LeftShoulder/RightShoulder/DpadUp/Down/Left/Right/Misc1..6/Paddle1..4/Touchpad/Misc 等
    （对齐 SDL3 GamepadButton 语义，值由核心定义，后端映射）。
  - 枚举 `GamepadAxis`：LeftX/LeftY/RightX/RightY/LeftTrigger/RightTrigger。
- `JoystickEvent`：`int DeviceId`、`JoystickEventType`（Button/Axis/Hat/Connected/Disconnected）、
  `int ButtonIndex`、`bool IsDown`、`int AxisIndex`、`float AxisValue`、`int HatIndex`、
  `HatDirection Direction`（枚举 U/R/D/L/RightUp…/Centered）、`string Name`。
- `MidiEvent`：`MidiMessageType`（NoteOff/NoteOn/PolyPressure/ControlChange/ProgramChange/
  ChannelPressure/PitchBend/Sysex/Raw）、`int Channel`（0~15）、`int Data1`、`int Data2`、
  `int Value`（PitchBend 合并 14 位）、`ReadOnlyMemory<byte> Data`（原始消息字节；
  **生命周期**：每条消息的 Raw/Data 都是解析时复制出的独立数组，不引用解析器内部缓冲或
  输入 `ReadOnlySpan` 的切片，后续 `Feed` 不会覆盖已分发事件的数据）；
  解析器放 Core 的 `Line.Framework/IO/MidiMessage.cs`，供任意后端复用。
  **实现采用有状态流式解析器** `MidiStreamParser`（不是静态 `Parse` 方法；本文档统一用
  这个类型名）。接口契约：
  - `List<MidiMessage> Feed(ReadOnlySpan<byte> bytes)` —— 喂入一段原始字节，返回**本次**
    解析出的完整消息列表（不完整消息留在实例内部缓冲，等后续 `Feed` 续上）；
  - `static MidiEvent ToEvent(IWindow window, TimeSpan time, int deviceId, string name, MidiMessage message)`
    —— 把一条解析结果转成可分发的事件；
  - `void Reset()` —— 清空解析状态。
  实例内部保存 running status、SysEx 累积与未完成消息字节，跨多次 `Feed` 调用保持状态
  （设备按轮询分块读到一半消息时能继续解析）；需要跨读取保持状态时一律使用同一个实例。
- `DeviceDescriptor`（Core，通用外设信息）：`int Id`、`string Name`、`DeviceType`（Gamepad/
  Joystick/Midi/Pen/Touch）、`bool IsConnected`。

### 验收

- 事件类字段齐全、可构造、属于 `IWindowEvent`；`MidiStreamParser` 单测覆盖
  NoteOn/NoteOff/CC/ProgramChange/PitchBend/SysEx 与 running status/实时字节。

---

## 8) D Input｜外设事件的具体实现

- **SDL3 事件转换** `SDL3EventConverter`：`SDL.EventType.GamepadAxisMotion/GamepadButtonDown/Up/
  GamepadAdded/Removed、JoystickAxisMotion/JoystickButtonDown/Up/JoystickHatMotion/
  JoystickAdded/Removed` → 新的 `GamepadEvent`/`JoystickEvent`。
  `SDL3EventConverter` 已经接收 `SDL.Event evt`，字段名按 SDL3-CS 的 XML 核对。
- **InputManager 状态**（`Line.Framework/IO/`）：
  - `IInputRoot` / `InputManager` 增加手柄/摇杆查询：`GamepadState`（按钮、轴、连接状态）、
    `JoystickState`、`IReadOnlyList<DeviceDescriptor> Gamepads/Joysticks/MidiDevices`。
  - Core 定义轻量 `GamepadState`/`JoystickState` 快照类；状态表由窗口事件线程更新，查询可能来自
    逻辑/UI 线程——**用不可变快照 + 原子引用交换发布**，查询拿到的是某个一致时刻的只读快照，
    不会读到正在修改中的数组/字典。
  - 新增 `bool InputManager.TryDispatch(IWindowEvent evt)`：把事件**入队到窗口事件队列**（与 SDL 事件
    同一队列，由事件循环线程串行消费，处理器/订阅者都在该线程执行）；队列有界，窗口关闭/停止后
    返回 `false` 表示未投递；可在任意线程调用（`MidiInputDevice` 的后台线程用它投递 MIDI 事件）。
- **MIDI**：SDL3 没有 MIDI，Default 提供 `MidiInputManager`：
  - 零依赖输入源：不做 ALSA seq ioctl（`/dev/snd/seq` 需要 ioctl）；提供
    `Line.Framework.Default/IO/Input/MidiInputDevice.cs`，以「文件/命名管道/任意 `Stream`」为
    输入源轮询原始 MIDI 字节并调用 Core 的 `MidiStreamParser.Feed` + `ToEvent` 产出 `MidiEvent`
    （契约见 §7）；提供 `OpenStream(Stream)` 公开入口，便于测试与第三方接入。
  - **轮询生命周期**：`Start()` 启动一个后台读取线程循环 `stream.Read`（不是定时器）。
    `Stop()`/`Dispose()` 顺序：置停止标志 → 等待线程退出（约 300ms）→ 超时调用 `CancelRead`
    取消阻塞的 `Read` 再等一会儿 → 仍阻塞时**且仅当 `OwnsStream=true`** 关闭自有流以打断
    `Read` → 等线程退出 → 最后做流/句柄的最终释放（`OwnsStream=false` 绝不关闭外部流）。
    `CancelRead` 是设备公开属性/可选构造参数：`Action? CancelRead { get; init; }`（由调用方提供，
    作用：关闭管道写端 / 设置设备读超时 / 触发 CTS 等，**必须能真正中断阻塞的 `Read`**）。
    每次读出字节后先检查停止标志，再通过 `InputManager.TryDispatch` 把 `MidiEvent` **投递到窗口事件
    队列**（与 SDL 事件同一队列，由事件循环线程串行处理，后台读取线程不直接触碰 UI），停止后不再投递旧消息；线程未退出时再次 `Start`
    会显式抛 `InvalidOperationException`（不静默失效）；`OwnsStream=false` 且流可能阻塞
    （非可定位/非内存流）又未提供 `CancelRead` 时构造/`OpenStream` 抛 `InvalidOperationException`
    （不允许创建无法中断的读取线程）；可定位/内存流读取不阻塞，不受此限。
    若 `CancelRead` 存在但未能在超时内真正打断 `Read`，`Stop` 在有限等待（约 1.3s）后返回并记录
    「读取线程未能退出」告警（不无限阻塞调用方）；该线程是后台线程，流释放后自然结束。非阻塞流 `Read` 返回 0 视为「暂无数据」：可定位流仅在
    未到末尾时、或 `ZeroReadMeansNoData=true`、或不可定位设备节点 `FileStream`（Length==0）时
    短暂让出后继续轮询；普通文件到达末尾仍是 EOF 正常退出。
- **WindowModule / InputModule 接线**：SDLK 设备事件经 `RawEvent` 流自动到达；
  `InputModule` 在 `SDL3Device` 初始化时启用 Gamepad/Joystick 子系统；
  事件转换器把连接/断开映射成相应事件并更新设备表。
  **设备生命周期**：`SDL3DeviceTracker` 在收到 Added 事件时调用 `SDL_OpenGamepad`/
  `SDL_OpenJoystick` 打开句柄并登记，Removed/模块释放时关闭句柄并清空对应状态
  （不打开句柄就不会有后续 Button/Axis 事件与设备状态）。
- **测试**：用合成的 `SDL.Event`（或直接调用转换器辅助方法）验证映射；
  对 `GamepadState` 的按键/轴更新做单元测试。

### 验收

- 有手柄时 SDL3 事件能转换为 `GamepadEvent`（无设备时不影响既有流程）；
- `MidiStreamParser` + `MidiInputDevice` 通过内存流喂入字节产出对应 `MidiEvent`；
- `InputManager` 设备表/状态更新正确，断开后状态清空。

---

## 9) D Audio｜变调插件（抵消变速变调）

### 设计

`PitchPlugin : AudioPlugin, IPcmAudioPlugin`（`Line.Framework/Audio/Plugins/PitchPlugin.cs`）：

- 语义：**保持时长、改变音高**（相对原音高 `Semitones` 半音偏移，范围 -12..+12 或 ±24）。
  与 `SpeedPlugin` 叠加时：`Speed` 改变速率（带变调），`PitchPlugin` 负责把音高拉回或额外偏移
  —— 用户可把 `PitchPlugin.Semitones` 设为 `-12 * log2(rate)` 抵消变速变调（插件本身不读取
  Speed，纯粹做音高偏移，文档给出抵消公式；`Tempo` 能力位保持未实现）。
- 实现：两阶段流式移调器（WSOLA 时间伸缩 + 线性重采样）：
  - 环形输入/伸缩缓冲；分析帧长按采样率定（约 30ms）、50% 重叠 Hann 窗；ratio = 2^(semitones/12)；
  - 阶段 1（WSOLA 时间伸缩）：按步长 `hop / ratio` 读取输入，**保持音高**、把时长伸缩
    ratio 倍（ratio>1 拉长、ratio<1 压缩）；在上一帧延续位置附近做归一化互相关搜索
    （覆盖伸缩偏移）选最相似分析位置并重叠相加；
  - 阶段 2（重采样）：对伸缩后的时间轴以步长 `ratio` 线性插值读取，恢复原时长、音高 × ratio；
    两阶段合成后即「时长不变、音高变」；
  - 支持多声道（以第一声道做相似度搜索，所有声道用同一位置）；
  - 参数仅暴露 `Semitones`（±24 半音）、`Mix`（干湿混合 0..1，默认 1=全变调；0=原声）与 `Enabled`；
    超限配置（`Semitones` 超出 ±24 被钳制；采样率 > 192kHz 或声道数 > 8 时**显式抛
    `ArgumentOutOfRangeException`**，不静默截断/越界写入）；
  - `Process` 无托管分配（预分配环形数组）；`Reset()` 清状态；有约一个分析帧量级的算法延迟。
- 缓冲预分配：构造/首次处理时按**最大支持规格**（如 192kHz、8 声道）一次性预分配环形缓冲；
  采样率/声道数变化时只按新规格重置索引与状态、**原地复用同一批缓冲**，不重新分配；
  稳态 `Process` 零分配。

### 验收

- 用 `SoftwareAudioSystem`：把 440Hz 正弦以 Speed=2 播放，再挂 `PitchPlugin(Semitones=-12)`，
  输出主频回到 ~440Hz 且时长与 Speed=2 一致（DFT/过零率验证）。
- 单独 `PitchPlugin(Semitones=+12)`：440Hz → ~880Hz，时长不变。
- 无分配（稳态）与长时间运行无漂移。

---

## 10) C Audio｜实例某一时刻的 dB 与某一频率的 dB

### 设计

`IAudio` 增加：

- `float GetInstantDb(bool includeEffects = false)` —— 实例**当前时刻**的瞬时电平（dB）。
  - 默认（`false`）：**不含**自身插件与自身音量（原始输入电平，即「素材的电平」）；
  - `true`：含自身插件 + 自身音量（处理后的电平）。
  - 度量约定：**RMS（均方根，dBFS）**——各声道窗口内样本平方和的均方根，与 `LevelsDb`
    的峰值检波**不是同一度量**（`includeEffects=true` 不会与 `LevelsDb` 数值相等，
    同一正弦下 RMS 比峰值低约 3 dB），文档/测试都按 RMS 预期。
  - 静音或窗口无数：返回系统 `MinDb`（低于 MinDb 钳到 MinDb）。
  - 实现：`VirtualAudio` 在 `MixInto` 里把每块原始样本与处理后样本（按声道）**追加写入固定
    大小（`SpectrumWindowFrames` = 2048 帧）的环形窗口**（经三缓冲快照发布，见下），
    读取时取窗口内最近 `SpectrumWindowFrames` 帧做 RMS；停止时清空分析窗口（静音）。
- `float GetFrequencyDb(float frequencyHz, bool includeEffects = false)` —— 实例在给定频率
  （Hz）上的 dB（单频点 DFT/Goertzel）：
  - 以最近 N 帧（默认 2048）**每声道分别做 Goertzel，取各声道幅度最大值**（不提供 `channel`
    参数；与 `GetInstantDb` 的「各声道合并 RMS」不同，这里是单频点幅度取最大）
    加 Hann 窗做 Goertzel，幅度归一化到满幅正弦 = 0dB（除以 N/2 与窗增益），
    下限钳到 `MinDb`。
  - 频率 ≤ 0 或 ≥ 采样率/2（真实 Nyquist 频率）直接返回 `MinDb`（不抛）。
  - 默认不含插件/增益；`includeEffects=true` 用处理后缓冲。
- 线程安全：采用**无锁快照读取（三缓冲 + 读端占用协议，零分配）**——三份缓冲各有占用标记：
  读取端用 **CAS 认领**当前已发布的缓冲：先读发布索引 P，对槽 P 的占用位做 `CAS(0→1)`，再复核
  发布索引仍为 P（若已被写端换走则释放占用位置试），随后在锁外做 RMS/Goertzel 计算，算完清占用。
  写端每块**只能选择「不是当前已发布索引、且未被占用」的槽位**写入：每个槽维护自己的环形写指针
  与帧号版本；写端只需为**目标槽补齐自该槽上次快照以来的新增帧**（按帧号区间从当前主环形窗口
  拷贝增量，通常只有一个块大小 × 声道，而不是整窗 2048 帧复制；8 声道也只有 ~32KB 以内的增量），
  追加进目标槽后更新其版本并原子发布新索引；**每个槽同时保存原始样本与处理后样本两份窗口**
  （同一索引发布、同一占用位保护，`includeEffects=false/true` 都读同一快照槽）；
  若没有可用槽位（读端占用/发布态占用），
  写端跳过本块发布（保留上一次已发布的完整快照，窗口仍连续），绝不原地覆盖已发布或已被认领的
  缓冲。三份缓冲保证
  「写端正在写的一份、已发布供读的一份、读端可能还在用的一份」互不重叠；全程不持锁、
  不阻塞混音/音频线程。**多读者约定**：读取端之间用一把读取互斥锁串行化（读操作不在音频线程上、
  耗时短），保证任一时刻最多一个读者占用槽位，因此每槽一个占用标记就够、无需引用计数。
  缓冲只保留最近 `SpectrumWindowFrames`（常量 2048）。
- 记录最近样本的缓冲只在播放时更新；**停止与暂停都清空分析窗口**（暂停期间
  `GetInstantDb`/`GetFrequencyDb` 返回 `MinDb`/静音，与停止一致）。

### 验收

- 正弦 1kHz（峰值幅度 0.5）测 `GetInstantDb()` 约 **-9 dBFS**（RMS 度量：0.5/√2 ≈ -9 dBFS），
  `GetFrequencyDb(1000)` 约 **-6 dB**（单频点幅度归一化到满幅正弦 = 0dB，0.5 幅度 ≈ -6 dB）；
  邻近频率（如 2kHz）显著更低（< -40dB 相对）；`includeEffects` 在挂 GainPlugin(0.5)
  后两者都差 6dB；静音返回 MinDb。
- 多声道与 `MinDb` 钳制正确。

---

## 11) C Graphics｜FilterContainer

> 路线图：一条管线，泛型 `GraphicsFilter`，Filter 结构是输入材质并原地更改，附带默认预设滤镜（标签 C）。

### 设计（`Line.Framework/Graphics/Filters/`，纯 CPU、零后端依赖）

- 材质：`PixelMaterial`（核心的「材质」= 可被滤镜原地修改的像素缓冲）：
  - `int Width`、`int Height`、`float[] Pixels`（交错 RGBA，长度 `Width*Height*4`，线性 0..1）；
  - 构造 `PixelMaterial(int width, int height)`、`PixelMaterial(int width, int height, RgbaFloat[]/float[])`、
    `Clone()`、`Clear(RgbaFloat)`、`GetPixel/SetPixel`、`ToRgba32(Span<byte>)` / `FromRgba32`。
- 滤镜契约：
  - `public delegate void GraphicsFilterDelegate<TMaterial>(ref TMaterial material);`
  - `public readonly struct GraphicsFilter<TMaterial>`：包装 `GraphicsFilterDelegate<TMaterial>`，
    `Apply(ref TMaterial material)`，从委托隐式转换（委托与结构体名字不同，避免同名冲突）；
    它**本身没有 Enabled 字段**——容器项就是它；「启用/禁用」由 `IPixelFilter` 包装委托内部检查
    `filter.Enabled`（泛型容器里的自定义委托自己去判断，容器不额外建模 Enabled）；
  - `public interface IGraphicsFilter`：`string Name { get; }`、`bool Enabled { get; }`、
    `void Apply(IGraphicsMaterial material)`（可选，方便异构管线）；`IGraphicsMaterial` 抽象
    `Width/Height/Pixels`。
  - `IPixelFilter` 定义：`string Name { get; }`、`bool Enabled { get; set; }`、
    `void Apply(ref PixelMaterial material)`，并提供抽象基类 `PixelFilter`（含可变 `Enabled` 默认 true）；
    `FilterContainer` 的 `Add(IPixelFilter)` 包装成 `GraphicsFilter<PixelMaterial>` 委托，委托内部检查
    `Enabled` 决定是否执行（泛型容器里的自定义委托自己判断启用状态）。
  - 预设滤镜都是**类**（继承 `PixelFilter`，含可变 `Enabled`）且同时提供泛型 `GraphicsFilter` 便捷构造：
    - `GrayscaleFilter(WeightR/G/B)`、`InvertFilter`、`BrightnessFilter(Offset)`、
      `ContrastFilter(Factor)`、`SaturationFilter(Factor)`、`SepiaFilter`、`TintFilter(RgbaFloat)`、
      `GammaFilter(Gamma)`、`ThresholdFilter(Level)`、`BoxBlurFilter(Radius)`（可分离）、
      `SharpenFilter(Amount)`、`VignetteFilter(Strength)`、`ChannelMixerFilter`（3×3 + offset）。
- 容器：`FilterContainer<TMaterial>`（泛型）+ 默认 `FilterContainer`（操作 `PixelMaterial`）：
  - 有序管线 `Add` / `Insert` / `Remove` / `Clear`、`Count`、`this[int]`；
  - `Apply(ref TMaterial material)`：按顺序执行所有启用滤镜（**原地修改**，不分配）；
  - 泛型容器**不提供**值传递的 `Apply(TMaterial)` 重载（值类型会拿到拷贝、无法回写）；
    `PixelMaterial` 容器（引用类型）另提供 `Apply(PixelMaterial)` 与返回新材质的 `ApplyCopy(PixelMaterial)`；
  - 支持把一条管线接另一条（`AddRange`）。
- 备注：GPU 着色器容器（`ShaderContainer`）与 UI 材质在 Default；Core 的 FilterContainer 是
  与后端无关的滤镜管线，Default 可以把它用在 `UIImage`/纹理读回（后续接入点）。

### 验收

- 预置滤镜各自作用于已知像素得到预期值（灰度公式、反相 1-p、亮度/对比度钳制、
  模糊核归一化、阈值二值化）；管线顺序敏感（先灰度后色调 vs 反之）。
- 大图（1920×1080）应用若干滤镜的**稳态不产生新的托管堆分配**：需要临时缓冲的滤镜
  （盒式模糊/锐化等）从 `ArrayPool<float>.Shared` 租借并在 `finally` 归还（不是 `new` 数组、
  也不用实例字段缓存以免并发调用互相踩踏），池化复用后不产生 GC 压力。

---

## 12) C Localization｜指定语言获取结果

### 设计（`Line.Framework/Localization.cs`）

- `string GetForLanguage(string languageId, string key, params string[] args)`：
  按指定语言取，只查该语言、不回落当前语言链；不存在时返回 `key`。
  （`params string[]` 的签名就是 `(string, string, string[])`，只保留这一个重载，
  调用写 `GetForLanguage(lang, key)` / `GetForLanguage(lang, key, arg0, arg1)`。）
- `bool TryGetForLanguage(string languageId, string key, out string value, string[] args = null)`：
  成功返回 true 并带出结果；语言/键缺失返回 false（`value` 为 key）。
- 语义：格式失败与现有实现一致（日志 + 返回 key）；参数为 null 视为空数组。
- 文档注释补全。

### 验收

- 装载 en/zh 两种语言，当前语言 zh：`Get` 走 zh，`GetForLanguage("en", key, args)` 必走 en；
  `GetForLanguage("fr", key)` 返回 key；带格式参数与坏格式不崩。
- 并发读写安全（沿用 `_lock`）。

---

## 实施顺序与提交

按路线图顺序：1 → 2 → 3 → 5 → 6 → 7 → 8 → 9 → 10 → 11 → 12。
每项完成后 `dotnet build` 全解决方案通过，并在合适处补自测（临时控制台或仓库内验证脚本，
不引入新测试工程——测试基建不在本期路线图里）。文档同步：`readme.md` 路线图更新、
`docs/audio.md` §6 对应条目划掉/更新。
