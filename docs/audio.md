# 音频系统重构

状态：**主体已完成并收尾**（2026-12-19，分支 `ref.重构音频系统`，共 26 个提交）。
本文档同时是设计定稿与实现说明：§1–§4 是架构与语义约定，§5 是实施分期（全部打勾），
§6 是已知未做项，§7 是文件清单与旧→新迁移对照。

背景：替换旧的 `Line.Framework.Default/ResourceManager/Audio.cs`（ManagedBass/BASS，741 行），
改为「以 `IAudioSystem` 为根的节点树」抽象：核心不依赖任何原生库，默认后端改用 miniaudio
（MIT-0，随 Default 默认赠送），第三方也可以只依赖核心抽象自己写后端包。

## 1. 总览

音频系统的格局对齐图形层（`IGraphicsDevice` / `VeldridDevice` / `SDL3Device` / `VirtualGPUDevice`）：
**每个 `IAudioSystem` 实现就是一个独立的根**，多个实例（多后端、多系统）可共存，核心层不持有任何静态状态。

```
IAudioSystem（根：相当于 IGraphicsDevice）
 ├─ IAudioDevice     打开的硬件设备（初始化参数、状态、设备级音量）
 ├─ IAudioOutput     混音输出端：一棵混音树的根（设备数组、根增益、电平表）
 │   └─ IAudioGroup  总线节点（可嵌套父子，相对增益继承，可挂插件）
 │       └─ IAudioGroup …
 │       └─ IAudio   播放实例（必须绑在一个 Group 上才出声）
 ├─ IAudioChannel    音频数据（数据源，不含播放状态）
 └─ IAudioPlugin     效果器（挂在 Group 或 Audio 上）
```

- `IAudioChannel` 是**数据**，由 `IAudioSystem` 创建，可被多个 `IAudio` 复用（每个 `IAudio` 各自开播放流）。
- `IAudio` 是**播放实例**，由 `IAudioChannel` 创建，**从创建起全程绑定一个 `IAudioOutput`**。
- `IAudioGroup` 创建时归属某个 `IAudioOutput`，`Output` 只读；改父只能在同一个 Output 内。
- 这套「树」的语义全部属于核心契约，**不依赖具体后端**；后端只负责设备 I/O、解码与（若愿意）混音。

## 2. 语义约定

### 2.1 音量继承（相对增益）

- 音量属性是 `DynamicValue<double>`：`IVolume { DynamicValue<double> Volume { get; } }` /
  `IVariableVolume : IVolume { new DynamicValue<double> Volume { get; set; } }`。
  写法：`node.Volume = 1.0d;`（隐式转换为新的 DynamicValue）、`node.Volume.SetValue(0.5d);`、
  或绑定动态值 `node.Volume = new DynamicValue<double>(() => expr);`；数值读取走 `node.Volume.Value`。
  0..1 在读取时钳位（NaN 视作 1）。
- `IAudioGroup.Volume` 默认 1.0 = 1.0 透传（相对继承），`0` = 静音；
  `EffectiveVolume(node) = EffectiveVolume(parent) * node.Volume`（每次读取时沿父链现算，支持 lambda 绑定）。
- `IAudioOutput.Volume` 是树根增益；`IAudioDevice.Volume` 在根增益之后按设备叠加；
  `IAudioInput.Volume` 是采集音量（输入插件之后、电平/入环缓冲之前）；`IAudio.Volume` 是实例自身音量。

### 2.2 输出路由

- Output 由设备数组定义：`system.CreateOutput(IAudioDevice[] devices)`，数组长度 1 为单输出。
- Output 支持多输出（同一份混音扇出到多个设备）；后端可在 `Capabilities` 声明不支持——
  传入 `length > 1` 且不支持时创建失败（抛 `NotSupportedException`）。
- 多输出要求所有设备同声道数/同采样率，否则创建失败（电平数组与混音格式才能统一）。
- Audio 创建时钉死 Output：`channel.CreateAudio(output, group = null)`；
  `group` 非空时必须属于同一 Output，否则抛异常；`Audio.Output` 只读；`Audio.Group` 可在同 Output 内改绑或置 null（静音）。
- Output.Dispose 只拆自己的树，不释放 Device（Device 由创建者显式 Dispose）。

### 2.3 电平（dB）

- 范围 `[MinDb, 0]`，`MinDb` 默认 `-120f`，可在 `IAudioSystem` 上调整，所有表统一跟随。
- **始终是处理链末端的最终输出电平**：音量、插件、静音都会反映在数值上。
  - `IAudio.LevelsDb`：该音频自身最终输出（经自身插件与自身音量，进父 Group 之前），**不叠加父级音量**。
  - `IAudioOutput.LevelsDb`：设备最终混音输出。
  - 数组长度 = 该节点/输出格式的声道数。
- 静音/无信号钳到 `MinDb`，不返回 `-∞`。

### 2.4 设备丢失与恢复

- `IAudioDevice.State`：`Active` / `Lost`。
- 丢失期间保持全部状态（树、播放位置、音量、循环、插件）；不能保持时**用无声时钟模拟继续推进**，
  该播完的照常触发结束；重新拿到设备后按逻辑位置恢复。
- 事件：`Lost` / `Recovered`；由后端检测（设备变更/拔出），核心契约只规定行为语义。

### 2.5 生命周期与释放

统一规则：**释放父 = 级联释放子；普通子不级联释放父**。

- `System.Dispose` → 全部 Device / Output / Channel / Input（插件由开发者自己 Dispose，不随系统）。
- `Output.Dispose` → 树内 Group、Audio、插件挂载全部释放；不碰 Device。
- `VirtualAudioSystem`（套壳）Dispose → 只释放通过它创建、登记在它名下的 Device / Output / Channel / Input，
  不影响父系统；父系统释放前会先触发 `Disposing` 让套壳先释放（见 §4.2）。
- `Group.Dispose` → 子树 Group、其下 Audio、插件挂载全部释放，并把自己从父 Children 中移除。
- `Audio.Dispose` → 不级联。
- 释放对象后对它的调用按 `IDisposable` 惯例报错。

### 2.6 Audio 的自动清理与弱集合（实现侧优化，不进契约）

- `Group.Audios` 是**弱引用集合**；正在播放/循环的 `IAudio` 由后端自己钉住（在播即有根），
  播完/停止后放根，若调用方再无强引用则由 GC 回收。
- 具体实现可以在 Group 里维护 `ConcurrentDictionary<WeakReference<IAudio>, 待销毁的非托管数据>`，
  周期性清理已死弱引用（释放动作不能放在 GC finalizer 线程直接调后端 API，应封送到安全线程）。
- 核心契约只要求显式 `Dispose` 的语义；该优化做不做由后端决定。

### 2.7 Channel 生命周期与数据源

- `IAudioChannel` = 一段 **PCM 流**（`Stream`）+ 数据格式描述（`Format`：`AudioFormat` 枚举含
  UInt8 / Int16 / Int24 / Int32 / Float32 / Float64，默认 `Float32`（交错、样本 [-1,1]），
  混音管线内部一律按 float 处理）+ 声道数 / 采样率。由 `IAudioSystem` 创建，**不自动清理**，需要显式 `Dispose()`。
- 两种实现：
  - **`MiniaudioChannel`**（miniaudio 后端，直接实现 `IAudioChannel` + 混音数据源协议
    `IPcmChannelSource`，不继承 `VirtualAudioChannel`）：`CreateChannel(Stream pcm, …)` /
    `CreateChannel(byte[] pcm, …)` 返回，只包装调用方给出的指定格式 PCM 流；
  - **文件 Channel**（`MiniaudioFileChannel : MiniaudioChannel`，miniaudio 后端）：`CreateChannel(Stream)` /
    `CreateChannel(byte[])`（契约 `IAudioSystem` 只按 Stream / byte[] 创建）；文件路径是 miniaudio 后端自带的便捷方法
    `MiniaudioAudioSystem.CreateChannel(string path)`。内部持有一个 `MiniaudioDecodeStream`
    （miniaudio 增量解码会话 + 不断增长的 `MemoryStream`）：**随着播放（读取）逐渐把解码出的 float32
    PCM 写进内存流**，不会在创建时整段解码；支持定位/循环（往前 seek 按需解码追赶、已缓冲范围直接跳），
    长度取解码器报告的总帧数。`MiniaudioDecodeStream` 暴露 `DecodedBytes` 可观察解码进度。
    可空属性 `DecodeFormat`（`AudioFormat?`，null = 默认 Float32）用于指定解码输出的 PCM 样本格式
    （miniaudio 解码时直接转换；只能在开始解码之前设置，设置后重开解码器并更新 `Format`）。
  - **虚拟后端的普通 Channel**（`VirtualAudioChannel`）：`SoftwareAudioSystem.CreateChannel(Stream pcm, …)` 返回，
    只负责**指定格式的 PCM 流**（流式；所有权交给 Channel）；WAV 解码也用这一类（`PcmFloatStream` 承载 float[]）。
  - 混音层通过公开的 `IPcmChannelSource`（内部数据源协议）读取 Channel，`PcmStreamBuffer` 是可复用的增量缓冲助手。
- **时长**：`Length` 落在 Channel 上——可定位数据（文件/字节/可定位流）返回实际 `TimeSpan`；
  不可定位且尚未读完的流返回**负值**（miniaudio 后端约定 `-1s`，`AudioMath.UnknownLength`），
  流读完后返回实际时长。`IAudio.Length` 直接取 `Channel.Length`。
  `AudioMath.IsLengthKnown(length)` 判断是否可知。
- 普通 Channel：可定位流在创建时读入全部 PCM（解码结果走 `PcmFloatStream` 零拷贝）；不可定位流按需增量读取，
  `Read` 返回 0 视为流结束；非对齐字节分片通过内部尾字节缓冲拼帧。文件 Channel 用 `allowSeek` +
  `knownLengthFrames` 构造：顺序解码流也可定位（内部缓冲从 0 起增长），长度由解码器给出。
- `Dispose()` 后进入「待释放」态：若仍有存活的 Audio 用着它，则**保活**到最后一个
  Audio 被 Dispose 时才真正释放底层数据（并释放流）；此期间 `CreateAudio` 抛 `ObjectDisposedException`。
- 无存活 Audio 时立即释放。

### 2.8 插件（IAudioPlugin）

- 插件是独立对象（核心提供 `AudioPlugin` 基类和 `IPcmAudioPlugin` PCM 形态），不经 `IAudioSystem` 创建；
  可挂到 `IAudioGroup` 或 `IAudio`（链序即挂载顺序）。
- **不自动 Dispose**，由开发者控制释放时机；`Dispose` 时自动从所有挂载点摘除（System 侧记录挂载关系，
  不是引用计数）。
- 参数 `DynamicValue<...>`；`Enabled` 支持旁路。
- 可移植形态：核心定义 PCM 处理接口（`IPcmAudioPlugin`，在混音回调里 in-place 处理浮点帧，带声道数/采样率），
  与后端无关——薄后端方案下的混音层直接调用它。
- 核心自带基础 DSP（`Line.Framework/Audio/Plugins/`）：`GainPlugin`（增益）、`PanPlugin`（等功率声像）、
  `LowPassPlugin` / `HighPassPlugin`（一阶 RC，6dB/oct，每声道独立状态）、`DelayPlugin`（延迟线 + 反馈 + 干湿比）。
- `SpeedPlugin`（变速插件，重采样实现、**变调**）：挂在 `IAudio` 上把该实例播放速率 × Speed，
  挂在 `IAudioGroup` 上让整棵子树速率 × Speed（可嵌套叠乘，由软件混音层折算进重采样读取速率，
  所以对文件/流都无爆音、无缓冲）；不实现 `IPcmAudioPlugin`（不是样本级处理），对输入无效。
- 输入录制/输出录制：`IAudio.OutputWriter`（设为流后，实例最终输出——经插件与自身音量后、
  源声道数/源采样率、交错 float32——会在渲染时同时写入该流，null 停止；写入发生在混音线程）。
  配合 `WavWriterStream`（接收 float32 PCM，写出 32-bit float WAV，Dispose 时回填长度）即可落盘。
- 后端原生效果（如某个库自带的混响）也可实现 `IAudioPlugin` 作为逃生口，但不承诺跨后端；
  能力位里声明。
- tempo（变速不变调）不是普通 DSP，标为能力（`Capabilities`），本轮默认不支持。

### 2.9 Speed / Pitch

- `Speed`：播放速率倍率（>0，1 = 正常）；`Pitch`：音高偏移（半音）。
- 两者按重采样实现（读样本速率 = Speed × 2^(Pitch/12)），速度变化自然带变调；
  改了播放时长，但 `Length` 仍返回源时长。
- 变速不变调（tempo）是单独的能力位 `AudioCapabilities.Tempo`，本轮不支持。

### 2.10 DynamicValue 的使用范围

- 用：`Audio.Speed/Pitch/Loop`、插件参数。
- 音量不用 DynamicValue：`IAudioDevice` / `IAudioOutput` / `IAudioGroup` / `IAudioAudio` / `IAudioInput` 实现 `IVariableVolume`（double 属性）。
- 不用：`State`、`Position`、`Length`、`LevelsDb`（只读/高频，直接读或轮询）。

### 2.11 音频输入（采集）

- `IAudioSystem.GetInputDevices()` 枚举输入设备（标识同样是 `后端:设备名`，与输出设备列表分开）；
  `CreateInput(AudioDeviceCreateInfo info = null)` 打开输入。
- `IAudioInput`：`Start()` / `Stop()` 控制是否接收帧；数据是交错 float32；
  `FramesAvailable` + `Read(Span<float>)` 拉取（有界环形缓冲 `InputRingBuffer`，满时丢最旧）；
  `LevelsDb` 为输入插件后的每声道峰值 dB；`AddPlugin/RemovePlugin` 同输出侧——输入能挂同一套
  `IPcmAudioPlugin` 效果器（`GainPlugin` / `PanPlugin` / `LowPassPlugin` / `HighPassPlugin` / `DelayPlugin` 等，
  插件在 `PushFrames` 里对捕获帧做就地处理）。注意有状态插件实例不要跨节点共用，每个节点各建一个。
- `OpenStream()` 把输入暴露成 float32 PCM 字节流，可直接
  `system.CreateChannel(input.OpenStream(), AudioFormat.Float32, input.ChannelCount, input.SampleRate)`
  ——流长度未知（-1s），输入停止/释放后流结束（Read 返回 0）。
- 虚拟实现 `VirtualAudioInput`：按真实时钟产出静音/测试音帧（`ToneFrequency`/`ToneAmplitude`），
  miniaudio 实现 `MiniaudioAudioInput` 在其上接 capture 回调（`PushFrames`）+ 设备丢失恢复探测。
- 能力位：`AudioCapabilities.Capture` / `Loopback`。

### 2.12 线程与事件

- 后端回调（解码/播放结束/设备变化）来自后端自己的线程，`OnEnded`、设备事件等必须经
  System 提供的事件封送入口转到逻辑线程（类似 `ResourceManager.Dispatcher`）。
- 音频处理热路径读增益应读缓存标量，不要读穿 DynamicValue 事件链。
- `LevelsDb` 属性每帧返回新数组会有分配，提供 `GetLevels(Span<float>)` 填充重载。

## 3. 接口清单（职责级）

| 接口 | 成员 |
|---|---|
| `IAudioSystem : IDisposable` | 设备枚举、`CreateDevice(id, channels, sampleRate, …)`、`CreateChannel(Stream/byte[])` 与 PCM 流重载、`CreateOutput(IAudioDevice[])`、`Capabilities`、`MinDb`、事件封送（文件路径创建是 miniaudio 后端的自有方法） |
| `IAudioDevice : IVariableVolume` | 实际生效 id/声道数/采样率、`State`(Active/Lost)、`Volume`(DynamicValue<double>)、`Lost`/`Recovered`、`Dispose` |
| `IAudioOutput : IVariableVolume` | `Devices`(只读)、`Volume`(根增益)、`CreateGroup(parent?)`、`LevelsDb`、`GetLevels(Span<float>)`、`Dispose`（级联树，不碰 Device） |
| `IAudioGroup : IVariableVolume` | `Output`(只读)、`Parent`（同 Output 内可改）、`Children`、`Volume`(DynamicValue<double>，相对继承)、`EffectiveVolume`、`Audios`（弱集合）、`LevelsDb`、`AddPlugin/RemovePlugin`、`Dispose` |
| `IAudioChannel` | `Stream`、`Format`、`ChannelCount`、`SampleRate`、`Length`（未知为负值）、`CreateAudio(output, group = null)`、`Dispose`（待释放语义） |
| `IAudio` | `Channel`、`Output`(只读)、`Group`（同 Output 内可改绑）、`State`、`Position`、`Length`、`Volume/Speed/Pitch/Loop`、`LevelsDb`、`Play/Pause/Stop/Seek`、`OnEnded`、`AddPlugin/RemovePlugin`、`Dispose` |
| `IAudioPlugin` | `Enabled`、参数、PCM 处理回调（可移植形态）、`Dispose`（自动摘除） |
| `IAudioInput` | `Info`、`ChannelCount`、`SampleRate`、`State`、`IsRunning`、`FramesAvailable`、`Start/Stop`、`Read(Span<float>)`、`LevelsDb`、`OpenStream()`（PCM 流，可交给 `CreateChannel`）、`AddPlugin/RemovePlugin`、`Lost/Recovered`、`Dispose` |

`CreateDevice` 参数（DeviceID、声道数、采样率等）`-1` 表示后端自动决定。

## 4. 后端实现

### 4.1 默认后端：miniaudio

- 选型理由：MIT-0/public domain，可商用无费用；单文件 C；自带解码器；可跨平台（PulseAudio/ALSA/JACK 等）；
  可接 PipeWire（pulse 兼容）。BASS/ManagedBass 彻底移除。
- 原生库：`Audio/Native/lf_audio_native.c`（扁平的 C 薄封装，
  只暴露指针/标量接口，避免跨 P/Invoke 传 miniaudio 大结构体）——仓库里只有这份 9KB 的 C；
  上游单头文件 `miniaudio.h`（v0.11.22，约 4MB）**不入库**：`scripts/build-miniaudio.sh` 首次构建时
  按固定上游 tag（`mackron/miniaudio@0.11.22`）拉取并校验 SHA-256，缓存在 `Audio/Native/miniaudio.h`（gitignore）。

  **预编译库收集在 `nativeLibs/<rid>/native/`（入仓，当前 8 个平台）**：Linux `liblf_audio.so`
  （linux-x64 / linux-arm64）、Windows `lf_audio.dll`（win-x64 / win-x86 / win-arm64）、
  Android `liblf_audio.so`（android-arm64 / android-arm / android-x64）。逐格式与生成方式见 `docs/native-build.md`。
  **macOS（osx-x64 / osx-arm64）与 iOS 尚未收录**（需要 macOS + Xcode 环境，方案见 `docs/native-build.md` §11）。
  - `dotnet pack` 时 nativeLibs 全部作为 `runtimes/<rid>/native/` 进 NuGet 包；
  - 本地开发（未指定 RuntimeIdentifier）：nativeLibs 里有宿主那一份就直接用（免编译）；没有（例如 macOS）
    才由 `Line.Framework.Default.csproj` 的 `BuildMiniaudioNative` 目标在 **BeforeBuild** 按宿主 OS 调脚本编译，
    产物随输出复制（Link 到输出根目录，不入包）；
  - 重新生成某个目标：`scripts/build-miniaudio.sh --target <rid>`（宿主构建不带参数就是）。
  宿主编译产物与缓存的头文件被 gitignore，不入库。
- C# 侧：`MiniaudioNative`（P/Invoke）、`MiniaudioDecodeStream`（增量解码会话：按需解一块并追加进
  `MemoryStream`，对应 `CreateChannel(Stream/byte[])` 返回的 `MiniaudioFileChannel`；文件路径用
  `MiniaudioAudioSystem.CreateChannel(string path)`）、
  `MiniaudioChannel`（普通 PCM 流 Channel，直接实现 `IAudioChannel` + `IPcmChannelSource`）、
  `MiniaudioAudioSystem`（继承 `SoftwareAudioSystem`，设备回调驱动渲染）、
  `MiniaudioAudioDevice`（打开原生 `ma_device`，f32 交错输出，`RenderNative` → `Output.RenderFor`）、
  `MiniaudioAudioInput`（capture 设备 + 回调推帧）。
- 多后端：每个后端一个 `ma_context`（`lf_ma_context_create_backend(int)`）；`MiniaudioAudioSystem()`
  按默认顺序 PulseAudio → ALSA → JACK 探测可用后端（可用构造参数 `IEnumerable<MiniaudioBackend>` 或环境变量
  `LF_AUDIO_BACKEND` 指定），`BackendName` 给出实际启用的组合。设备标识为 `后端:设备名`
  （`PulseAudio:Default`、`PulseAudio:Built-in Audio Analog Stereo`、`ALSA:Default` 等）。
- 进程级共享状态由实现方管理：每个后端的 `ma_context` 静态引用计数共享，第一个用到它的系统创建时初始化，
  最后一个释放时销毁。
- 设备丢失/恢复：`ma_device` 的 notificationCallback 收到 stopped / interruption 后切 `Lost`，
  系统启动「静音时钟」按真实时间对丢失设备所属 Output 做静音混音（播放位置与 Ended 照常推进）；
  后台线程每 500ms 尝试 `ma_device_start`（失败则重开设备），成功后切回 `Active` 并发出 `Recovered`
  （逻辑位置已由静音时钟对齐）。`SimulateLost()` 会真的停掉原生设备，便于测试。
- 能力：`DspPlugins | Capture | Loopback | MultiOutput`；不支持 `Tempo`。
- 多输出（`CreateOutput(dev1, dev2, …)`，要求同声道数/同采样率）：设备 0 作为时钟主设备触发混音，
  其余设备的回调从各自的跟随队列取同一份混音结果（不重复推进混音状态，带轻微队列缓冲吸收抖动）。
- 资源接入：`ResourceManager/Audio.cs` 的 `TAudio : ResourceType` 产出 `RAudio : IResource`
  （包装 `IAudioChannel`，`CanBeFree = true`，Load 时解码）；`"Audio"` 类型由 `AudioModule` 注册
  （`ResourceModule` 不再注册它）。
- 后端「厚/薄」由实现者决定；本项目倾向**薄后端**（框架风格是「小件拼大件」，不像 osu.framework 全自带）：
  后端只做设备 I/O + 解码，混音树/插件/dB/多输出在核心混音层用 PCM 实现。
  `Capabilities` 如实声明能力；tempo 本轮标不支持。

### 4.2 SoftwareAudioSystem 与 VirtualAudioSystem 套壳

- 软件混音引擎类：`SoftwareAudioSystem : IAudioSystem, IAudioSystemLifetime`（核心自带纯托管实现）；
  `MiniaudioAudioSystem` 继承它，只换设备 I/O 与解码。
- `VirtualAudioSystem : IAudioSystem, IAudioSystemLifetime`（`Line.Framework.Virtual.Audio`）是**套壳**，
  对照 `VirtualGPUDevice`：包装一个父 `IAudioSystem`，通过它创建的 Device / Output / Channel / Input 都记在
  自己名下（`TrackedCount` / `Owns`），`Dispose` 逆序释放自己名下的对象并**不影响父系统**；
  后端能力、设备枚举、`MinDb`、`Post` 全部转发父系统（对象仍属于父后端，`IAudioOutput.System` 等返回父系统）。
  父系统实现 `IAudioSystemLifetime` 时会在回收自己对象<b>之前</b>触发 `Disposing`，套壳订阅后自动先释放
  （否则构造时告警）；套壳可再套套壳，最内层先释放。嵌套时内层创建的对象同时登记在内层与外层名下。

### 4.3 VirtualAudioKit（核心自带的纯托管实现）

- 放在核心 `Line.Framework/Virtual/` 下，命名空间 `Line.Framework.Virtual.Audio`；
  虚拟 GPU 设备一并从 `Line.Framework/Graphics/Virtual/` 迁来（`Line.Framework.Virtual.Graphics`），
  GPU / Audio 的虚拟实现统一归口到 `Line.Framework.Virtual`。
- 引擎类 `SoftwareAudioSystem` + `VirtualAudioOutput/Group/Audio/Channel/Device/Input`、
  `VirtualWavDecoder`（仅 WAV）、`PcmFloatStream`、`PcmStreamBuffer`、`InputRingBuffer`：
  纯托管、不依赖原生库：软件混音 + 静音时钟 + 虚拟设备/输入（输入可按真实时钟产静音/测试音），
  完整实现核心语义（相对增益继承、级联释放、待释放态、dB、插件 PCM 回调、多输出、丢设备模拟）。
- 作用：无头/测试环境可用；验证核心抽象与语义；也是**薄后端的参考实现**——
  `MiniaudioAudioSystem` 直接继承 `SoftwareAudioSystem`，只替换设备 I/O 与解码。
- 第三方可不依赖 Default，直接基于 `Line.Framework` 的抽象写自己的后端包。

### 4.3 文件布局

- 核心：`Line.Framework/Audio/`（抽象类型、枚举、事件参数）、
  `Line.Framework/Virtual/`（`Graphics/`、`Audio/` 两个虚拟实现目录，命名空间 `Line.Framework.Virtual` 下）。
- Default：`Line.Framework.Default/Audio/`（miniaudio 后端，**随 Default 默认赠送**）、
  `Line.Framework.Default/ResourceManager/Audio.cs`（`TAudio : ResourceType`，产出 `IAudioChannel`）。
- 模块（后续）：`Line.Framework.Default/App/Modules/Audio/AudioModule.cs`（照 `InputModule` 的写法）。
- 旧 `Line.Framework.Default/ResourceManager/Audio.cs` 的 ManagedBass 内容与 `ManagedBass*` 包引用删除。
- 旧分支 `ref.重构音频系统`（2026-09-24）废弃，不基于它开发。

## 5. 实施分期（全部完成）

1. ✅ 核心抽象（`Line.Framework/Audio/`）+ 纯托管实现（`Line.Framework/Virtual/Audio/`，
   `VirtualGPUDevice` 等已迁到 `Line.Framework/Virtual/Graphics/`）：接口、软件混音、WAV 解码、
   相对增益继承、dB、插件挂载、级联释放、待释放态、设备丢失模拟。
2. ✅ Default miniaudio 后端：miniaudio v0.11.22 单头文件 + C 薄封装 `lf_audio_native.c` +
   `scripts/build-miniaudio.sh`；`MiniaudioAudioSystem/Device/Decoder`；混音层复用 `SoftwareAudioSystem`
   （设备回调驱动）；`TAudio/RAudio` + `AudioModule`；移除 ManagedBass / ManagedBass.Fx 依赖。
3. ✅ 播放控制完整化：Play/Pause/Stop/Seek/Loop/Ended、Speed/Pitch（重采样，含 NaN 兜底）、
   设备丢失检测与恢复（miniaudio 通知回调 + 静音时钟 + 500ms 恢复探测）、多后端选择
   （PulseAudio/ALSA/JACK，`LF_AUDIO_BACKEND`）与 `后端:设备名` 设备标识（`PulseAudio:Default` …）。
4. ✅ 插件：核心 PCM DSP 挂载点 + 基础插件（`GainPlugin` / `PanPlugin` / `LowPassPlugin` /
   `HighPassPlugin` / `DelayPlugin`），`SpeedPlugin`（变速变调插件，挂在 Audio / Group），
   插件 Dispose 自动摘除；输入也能挂同一套 `IPcmAudioPlugin`。
5. ✅ `AudioModule` + `TAudio/RAudio` 接入；SimpleGame 演示（播放控制 / 后端切换器 /
   设备 ID 输入（逗号分隔多设备）/ 插件开关 / 采集电平表 + 回环 / 录制 / 折叠面板）。
6. ✅ 音频输入：`IAudioInput`、`InputRingBuffer`、`VirtualAudioInput`、`MiniaudioAudioInput`（capture）、
   `OpenStream()` 把输入串进 `CreateChannel` → 回环监听；`AudioCapabilities.Capture/Loopback`。
7. ✅ Channel 数据模型：`IAudioChannel` = PCM `Stream` + `AudioFormat`（u8/s16/s24/s32/f32/f64）；
   文件 Channel（`MiniaudioFileChannel : MiniaudioChannel`）渐进解码写 `MemoryStream`、可 seek/循环、
   `DecodeFormat` 可空属性；普通 PCM Channel 只包流；`Length` 未知时返回 `-1s`（`AudioMath.UnknownLength`）。
8. ✅ 低延迟与录制/多输出：miniaudio 设备 10ms × 2 段周期；`IPollablePcmStream` 让回环欠载不阻塞混音线程；
   `IAudio.OutputWriter` + `WavWriterStream`（float32 WAV）；miniaudio `MultiOutput`（设备 0 主时钟 + 跟随队列）。
9. ✅ 生命周期整理：托管引擎改名 `SoftwareAudioSystem`，`VirtualAudioSystem` 改为套壳
   （对照 `VirtualGPUDevice`），`IAudioSystemLifetime.Disposing`。

## 5. 实施分期

1. ✅ 核心抽象（`Line.Framework/Audio/`）+ `VirtualAudioKit`（`Line.Framework/Virtual/Audio/`，
   `VirtualGPUDevice` 等已迁到 `Line.Framework/Virtual/Graphics/`）：接口、纯托管混音、WAV 解码、
   音量继承、dB、插件挂载、dispose 级联、设备丢失模拟。
2. ✅ Default miniaudio 后端：C 薄封装 + `MiniaudioAudioSystem/Device/Decoder`；混音层复用
   `SoftwareAudioSystem`（设备回调驱动）；`TAudio/RAudio` + `AudioModule`；移除 ManagedBass 依赖。
3. ✅ 播放控制完整化：Play/Pause/Stop/Seek/Loop/OnEnded、Speed/Pitch（重采样）、
   设备丢失检测与恢复（miniaudio 通知回调 + 静音时钟 + 恢复探测）、多后端选择与 `后端:设备` 标识。
4. ✅ 插件：核心 PCM DSP 挂载点 + 基础插件（`GainPlugin` / `PanPlugin` / `LowPassPlugin` /
   `HighPassPlugin` / `DelayPlugin`）；能力位与原生逃生口。
5. ✅ `AudioModule` + `TAudio/RAudio` 接入、SimpleGame 演示（播放控制、后端切换器、插件开关）、
   readme roadmap 打勾。

## 6. 暂不做 / 已知未完成项

- **tempo（变速不变调）**：`AudioCapabilities.Tempo` 仍未实现，当前变速只有重采样（会变调）。
  需要时在混音层写 WSOLA/相位声码器或接第三方。
- **流式 Channel 的缓冲只增不减**：不可定位流 Channel（回环输入）的 `PcmStreamBuffer` 保留全部历史帧
  （`Position`/`GetSample` 依赖源时间轴），长时间回环内存线性增长（2ch/48k ≈ 384 KB/s），
  需要「已消费帧裁剪/环形」策略（与 `Position`/`Length` 语义耦合）。
- **设备热插拔枚举刷新**：`GetDevices/GetInputDevices` 是快照，新插设备不会自动出现；
  设备丢失恢复依赖 miniaudio 通知回调（已做）。
- **插件层**：缺混响/压缩限幅/淡入淡出/EQ；「同一插件实例挂多节点」未强制（有状态插件会串音，
  只在文档提示各节点各建一份）；没有原生效果逃生口示例。
- **录制格式**：`WavWriterStream` 只写 float32 WAV；`OutputWriter` 在混音线程同步写，慢流会拖音频回调。
- **SimpleGame 演示**：倍速/音高没有 UI；采集输入固定默认设备（没有输入设备选择/输入 ID 输入）；
  录制文件固定写临时目录（日志有路径/大小/时长）。
- **自动化测试工程**：目前靠临时控制台验证，未固化进仓库。
- **流程收尾**：分支 `ref.重构音频系统` 未 push / 未提 PR；`shell.nix` 被 `.git/info/exclude` 排除（本地文件）；
  早期 `stash@{0}`（`wip-simplegame-title-size`）还留着。
- 复杂发送路由（多输出扇出已在 Output 层提供）、原生插件跨后端统一（以可移植 PCM 插件为主）。

## 7. 文件清单与迁移对照

**核心 `Line.Framework/Audio/`（抽象，零原生依赖）**
- 系统/设备：`IAudioSystem`、`IAudioSystemLifetime`、`IAudioDevice`、`AudioDeviceInfo`、
  `AudioDeviceCreateInfo`、`AudioDeviceState`、`AudioCapabilities`
- 混音树：`IAudioOutput`、`IAudioGroup`、`IAudio`、`IAudioChannel`、`PlayState`
- 插件：`IAudioPlugin`、`IPcmAudioPlugin`、`AudioPlugin`、`Plugins/{Gain,Pan,LowPass,HighPass,Delay,Speed}Plugin`
- 输入：`IAudioInput`
- 工具：`AudioFormat`（样本格式枚举 + `BytesPerSample`）、`AudioMath`（dB 换算、`UnknownLength`）、
  `WavWriterStream`

**虚拟/软件 `Line.Framework/Virtual/Audio/`（纯托管实现）**
- `SoftwareAudioSystem`（引擎，也实现 `IAudioSystemLifetime`）、`VirtualAudioOutput`、`VirtualAudioGroup`、
  `VirtualAudio`、`VirtualAudioChannel`、`VirtualAudioDevice`、`VirtualAudioInput`、`VirtualWavDecoder`
- 复用件：`VirtualAudioSystem`（**套壳**，对照 `VirtualGPUDevice`）、`IPcmChannelSource`、
  `PcmStreamBuffer`、`PcmFloatStream`、`InputRingBuffer`、`IPollablePcmStream`

**Default `Line.Framework.Default/`（miniaudio 默认后端）**
- `Audio/MiniaudioAudioSystem`、`MiniaudioAudioDevice`、`MiniaudioAudioInput`、`MiniaudioChannel`、
  `MiniaudioFileChannel`、`MiniaudioDecodeStream`、`MiniaudioNative`
- `Audio/Native/miniaudio.h` + `lf_audio_native.c` + `scripts/build-miniaudio.sh`（编译 `liblf_audio.so`）
- `App/Modules/Audio/AudioModule.cs`（默认 miniaudio，可注入工厂）；`ResourceManager/Audio.cs`（`TAudio`/`RAudio`）

**SimpleGame**：`BuildUI` 里的音频面板（左下角「音频测试」展开）、`AudioDemoSession` / `CreateAudioSession`、
`AutoLoadAssets` 支持 mp3/wav/ogg/flac → `"Audio"` 资源、`assets/Example.mp3`。

**旧 → 新对照**
| 旧（ManagedBass） | 新 |
|---|---|
| `TAudio : ResourceType`（混管资源 + 设备 + 主音量） | `AudioModule` 持有 `IAudioSystem`；`TAudio` 只产出 `RAudio : IResource`（包装 `IAudioChannel`） |
| `AudioResource`（资源+控制器合一） | `IAudioChannel`（数据）+ `IAudio.CreateAudio(output, group)`（播放实例） |
| `MasterVolume` / `Volume` | `IAudioOutput.Volume`（根）/ `IAudioGroup.Volume`（相对继承）/ `IAudio.Volume`（属性直接赋值） |
| `MasterSpeed` / `Speed` / `Pitch` | `IAudio.Speed` / `IAudio.Pitch` + `SpeedPlugin` |
| `TAudio.Device` / `DeviceIndex` / `ApplyDevice` | `IAudioDevice` + 系统 `CreateDevice`；多后端 `后端:设备名` |
| `BassManager`（静态全局初始化/弱引用表） | 每个 `IAudioSystem` 实例独立根 + 进程级 `ma_context` 静态引用计数（实现侧） |
| `GetAudioController(id)` | `ResourceManager.GetResource<IAudioChannel>(id)` + `channel.CreateAudio(...)` |

**构建/运行提示**
- `nix-shell --run 'dotnet build LineFramework.sln'`：构建 `Line.Framework.Default` 时会通过
  `BuildMiniaudioNative`（BeforeBuild）自动调 `scripts/build-miniaudio.sh` 编译原生库并随输出复制
  （也可手动跑 `scripts/build-miniaudio.sh`；产物被 gitignore，不入库）。
- 端到端演示：`nix-shell --run 'dotnet run --project SimpleGame.Desktop -- --sdl3gpu'`，左下角「音频测试」展开面板；
  后端可用 `--audio-alsa` 或环境变量 `LF_AUDIO_BACKEND=alsa` 切换。
