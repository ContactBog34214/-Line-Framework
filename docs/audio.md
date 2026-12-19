# 音频系统重构规划

状态：已实施（第 1~5 期完成，见 §5）。
目标：替换 `Line.Framework.Default/ResourceManager/Audio.cs`（ManagedBass/BASS，741 行），
改为「以 `IAudioSystem` 为根的节点树」抽象，核心不依赖任何原生库，默认后端改用 miniaudio。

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

- `IAudioGroup.Volume` 类型 `DynamicValue<float?>`，`null` = 1.0 透传（相对继承），`0` = 静音。
- `EffectiveVolume(node) = EffectiveVolume(parent) * (node.Volume ?? 1.0f)`。
- 任一节点音量变化沿子树重算，把新的有效增益下发给后端/混音层（`OnChange` 负责下发）。
- `IAudioOutput.Volume` 是树根的增益；不再单设 `RootGroup`，Group 直接挂在 Output 下。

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

- `System.Dispose` → 全部 Device / Output / Channel / Plugin。
- `Output.Dispose` → 树内 Group、Audio、插件挂载全部释放；不碰 Device。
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
  - **文件 Channel**（`MiniaudioFileChannel : MiniaudioChannel`，miniaudio 后端）：`CreateChannel(string path)` /
    `CreateChannel(Stream)` / `CreateChannel(byte[])` 返回。内部持有一个 `MiniaudioDecodeStream`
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

- 用：`Group.Volume`、`Audio.Volume/Speed/Pitch/Loop`、`Output.Volume`、`Device.Volume`、插件参数。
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
| `IAudioSystem : IDisposable` | 设备枚举、`CreateDevice(id, channels, sampleRate, …)`、`CreateChannel(path/Stream/byte[])` 与 PCM 流重载、`CreateOutput(IAudioDevice[])`、插件挂载追踪、`Capabilities`、`MinDb`、事件封送 |
| `IAudioDevice` | 实际生效 id/声道数/采样率、`State`(Active/Lost)、`Volume`(DynamicValue)、`Lost`/`Recovered`、`Dispose` |
| `IAudioOutput` | `Devices`(只读)、`Volume`(根增益)、`CreateGroup(parent?)`、`LevelsDb`、`GetLevels(Span<float>)`、`Dispose`（级联树，不碰 Device） |
| `IAudioGroup` | `Output`(只读)、`Parent`（同 Output 内可改）、`Children`、`Volume`(DynamicValue<float?>)、`EffectiveVolume`、`Audios`（弱集合）、`LevelsDb`、`AddPlugin/RemovePlugin`、`Dispose` |
| `IAudioChannel` | `Stream`、`Format`、`ChannelCount`、`SampleRate`、`Length`（未知为负值）、`CreateAudio(output, group = null)`、`Dispose`（待释放语义） |
| `IAudio` | `Channel`、`Output`(只读)、`Group`（同 Output 内可改绑）、`State`、`Position`、`Length`、`Volume/Speed/Pitch/Loop`、`LevelsDb`、`Play/Pause/Stop/Seek`、`OnEnded`、`AddPlugin/RemovePlugin`、`Dispose` |
| `IAudioPlugin` | `Enabled`、参数、PCM 处理回调（可移植形态）、`Dispose`（自动摘除） |
| `IAudioInput` | `Info`、`ChannelCount`、`SampleRate`、`State`、`IsRunning`、`FramesAvailable`、`Start/Stop`、`Read(Span<float>)`、`LevelsDb`、`OpenStream()`（PCM 流，可交给 `CreateChannel`）、`AddPlugin/RemovePlugin`、`Lost/Recovered`、`Dispose` |

`CreateDevice` 参数（DeviceID、声道数、采样率等）`-1` 表示后端自动决定。

## 4. 后端实现

### 4.1 默认后端：miniaudio

- 选型理由：MIT-0/public domain，可商用无费用；单文件 C；自带解码器；可跨平台（PulseAudio/ALSA/JACK 等）；
  可接 PipeWire（pulse 兼容）。BASS/ManagedBass 彻底移除。
- 原生库：`Audio/Native/miniaudio.h`（v0.11.22 单头文件）+ `Audio/Native/lf_audio_native.c`（扁平的 C 薄封装，
  只暴露指针/标量接口，避免跨 P/Invoke 传 miniaudio 大结构体）；`scripts/build-miniaudio.sh` 编译出
  `liblf_audio.so`，`shell.nix` 首次进入时自动编译，csproj 以 Content 随输出传递复制（`.so` 不入库）。
- C# 侧：`MiniaudioNative`（P/Invoke）、`MiniaudioDecoder`（整段解码为交错浮点 PCM）、
  `MiniaudioAudioSystem`（继承 `SoftwareAudioSystem`，设备回调驱动渲染）、
  `MiniaudioAudioDevice`（打开原生 `ma_device`，f32 交错输出）。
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

### 4.2b VirtualAudioKit（核心自带的虚拟实现，先做）

- 放在核心 `Line.Framework/Virtual/` 下，命名空间 `Line.Framework.Virtual.Audio`；
  虚拟 GPU 设备一并从 `Line.Framework/Graphics/Virtual/` 迁来（`Line.Framework.Virtual.Graphics`），
  GPU / Audio 的虚拟实现统一归口到 `Line.Framework.Virtual`。
- `VirtualAudioKit` 是核心内置的纯托管音频实现（不依赖任何原生库）：软件混音 + 无声时钟 + 虚拟设备，
  完整实现核心语义（相对增益继承、级联释放、待释放态、dB、插件 PCM 回调、多输出、丢设备模拟）。
- 作用：无头/测试环境可用；验证核心抽象与语义；同时就是**薄后端的参考实现**——
  miniaudio 后端多半可直接复用它的混音层，只替换设备 I/O 与解码。
- 第三方也可不依赖 Default，直接基于 `Line.Framework` 的抽象写自己的后端包。

### 4.3 文件布局

- 核心：`Line.Framework/Audio/`（抽象类型、枚举、事件参数）、
  `Line.Framework/Virtual/`（`Graphics/`、`Audio/` 两个虚拟实现目录，命名空间 `Line.Framework.Virtual` 下）。
- Default：`Line.Framework.Default/Audio/`（miniaudio 后端，**随 Default 默认赠送**）、
  `Line.Framework.Default/ResourceManager/Audio.cs`（`TAudio : ResourceType`，产出 `IAudioChannel`）。
- 模块（后续）：`Line.Framework.Default/App/Modules/Audio/AudioModule.cs`（照 `InputModule` 的写法）。
- 旧 `Line.Framework.Default/ResourceManager/Audio.cs` 的 ManagedBass 内容与 `ManagedBass*` 包引用删除。
- 旧分支 `ref.重构音频系统`（2026-09-24）废弃，不基于它开发。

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

## 6. 暂不做 / 以后

- tempo（变速不变调）——能力位先标不支持，需要时在混音层做或接第三方。
- 总线分组之外的复杂发送路由（多输出扇出已在 Output 层提供）。
- 原生插件跨后端统一（以可移植 PCM 插件为主）。
