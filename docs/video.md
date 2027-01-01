# 视频系统（设计 + 实现说明）

状态：**已实现**（2027-01-02，基于 PR #146 的分层重构）。
对齐 `docs/audio.md` 的三层：**后端 → Channel（数据源）→ 实例**，并把性能优化一起做掉。

## 1. 总览与依赖方向

```
IVideoBackend（根：相当于 IAudioSystem；默认实现 FfmpegVideoBackend）
 └─ IVideoChannel   视频数据源（元数据 + 帧数据 + 解码后的音频轨）
     └─ IVideo      播放实例（时间轴 + 当前帧 + 预取 + 播放控制）
```

依赖方向（硬约定）：

- **Video 认识 Audio**：`Line.Framework.Video` 可以引用 `Line.Framework.Audio`（`AudioFormat` 等）。
- **Audio 不认识 Video**：`Line.Framework.Audio` 里不出现任何视频类型。
- **Video 不认识 Graphics**：视频核心不引用 `IGraphicsDevice`/`ITexture`；
  「帧 → 纹理」是扩展方法（`Line.Framework/Graphics/VideoGraphicsExtensions.cs`）。

```
backend ── FromFile / FromEncodedStream / FromEncodedData / CreateChannel(raw, format) ──► channel
channel ── CreateVideo(options) ──► IVideo ── Current / GetFrame(t) ──► IVideoFrame
channel/video ── CreateAudioChannel(IAudioSystem) ──► IAudioChannel（音频系统，不用再解码）
IVideoFrame  ── ToTexture(device[, reuse]) / UpdateTexture(tex) ──► ITexture
```

## 2. 核心类型（`Line.Framework/Video/`）

| 文件 | 内容 |
|---|---|
| `VideoPixelFormat.cs` | 像素格式枚举（Rgba8/Bgra8/Rgb24/Bgr24）+ 每像素字节数 |
| `VideoFormat.cs` | 不可变帧格式：宽/高/像素格式/帧率 + `FrameBytes`/`FrameDuration`/`TimeToIndex` |
| `VideoInfo.cs` | 元数据：Format、Duration、FrameCount、Bitrate、Container、HasAudio/AudioChannels/AudioSampleRate |
| `IVideoFrame.cs` | 一帧（不可变视图）：Pixels、Format、Width/Height/PixelFormat/FrameRate、Bitrate、FrameBytes、Position、Index |
| `IVideoBackend.cs` | 后端：`CreateChannel(rawFrames, format)` / `FromEncodedStream` / `FromEncodedData` / `FromFile` |
| `IVideoChannel.cs` / `IVideoAudioTrack.cs` | 通道：Info/Format/Duration/FrameCount + **音轨数组**（`AudioTracks`，每条 `IVideoAudioTrack` 自带 `Info`（`VideoAudioTrackInfo`：语言/标题/编码/声道/采样率/码率/默认）+ `Format` + `OpenStream(start)`）+ `CreateVideo(options)` |
| `IVideo.cs` | 实例：`Position`（`DynamicValue<TimeSpan>`，可绑外部时钟）、State、Loop、Speed、`Current`、Version、`UseCurrent`、`GetFrame(time)`、Play/Pause/Stop/Reset、PrefetchBehind/Ahead |
| `VideoInstanceOptions.cs` | Loop / AutoPlay / PrefetchBehind(1) / PrefetchAhead(2) / ForwardSeekReuseThreshold(2s) / Speed |
| `VideoInstanceBase.cs` | 实例公共实现（时间轴、预取窗口、帧池、后台线程、命令投递） |
| `VideoFramePool.cs` | 帧缓冲池 + 引用计数帧（`FrameBuffer`/`PooledVideoFrame`） |
| `VideoAudioExtensions.cs` | 视频 → 音频桥（`CreateAudioChannel(this IVideoChannel/IVideo, IAudioSystem)`） |
| `Graphics/VideoGraphicsExtensions.cs` | 帧 → 纹理桥（`ToTexture` / `UpdateTexture` / `ToPixelFormat`） |

### 2.1 生命周期（TedToolkit 注解）

- `[Const(ConstDepth.DEPTH0_OR_GREATER)]`：`IVideoFrame` / `VideoFormat` / `VideoInfo` /
  `VideoPixelFormatInfo`（不可变数据）。
- `[Owned]` / `[Borrow]`：
  - `IVideo.Current` → `[return: Borrow]` 借用帧（**不要** Dispose，窗口持引用）。
  - `IVideo.GetFrame(TimeSpan)` → `[return: Owned]` 自有帧（用完 Dispose / using，归还缓冲）。
  - `IVideo.UseCurrent(Action<IVideoFrame>)` / `UseCurrent<T>(Func<IVideoFrame,T>)`：
    回调期间给当前帧的缓冲额外 AddRef（窗口回收不走它），怕竞争时用这个而不是直接读 `Current`
    （控件 `VideoPlayer` 就是走这条）。窗口另外固定留 2 帧宽限（约 2 个帧周期）给借用视图。
- 实现里可变的部分（窗口、引用计数）标 `[Mutable]`。
- `.editorconfig`：`tedtoolkit_lifetime_mode = annotated_only`、`tedtoolkit_const_mode = annotated_only`，
  诊断（TAL*/TAC*）为 warning（既有代码库还没按所有权规则写；新视频代码零诊断）。

### 2.2 帧缓冲与预取

- **池 + 引用计数**：`FrameBuffer` 持有 `byte[]` 与引用计数，`PooledVideoFrame` 是它上面的
  视图（自有帧 owns=true / 借用视图 owns=false）。引用归零才还池 —— 不会有
  「解码线程覆写了读侧正在用的那一帧」。
- **预取窗口**（`VideoInstanceBase`，只在 worker 线程上动）：
  按 Index 升序的数组，容量 = 当前帧 + 之前 `PrefetchBehind` 帧 + 之后 `PrefetchAhead` 帧。
  播放推进、`current` 切换、旧帧淘汰都在这个窗口里完成。
- 解码器**直接解进池里的缓冲**（`TryDecodeFrame(byte[] destination, ...)`），没有二次拷贝。

### 2.3 定位（三类，从快到慢）

1. **命中窗口**：目标落在窗口覆盖范围内 → 直接换当前帧，不解码。
2. **向前小范围**（≤ `ForwardSeekReuseThreshold`，默认 2s）：丢帧前进，**不重启解码器**。
3. **其余**：`SeekCore(target)` 重启解码器（ffmpeg `-ss` + `-copyts`）。

实测（1920×1080 / h264 / 30fps / 4692s / 1192MB）：

| 操作 | 调用耗时（UI 线程） | 真正出结果 |
|---|---|---|
| 远端 seek（60s / 3600s） | 0ms | ~430-460ms |
| 小范围向前 +0.5s | 0ms | ~130ms（不重启解码器） |
| `GetFrame(600s)`（同步） | — | ~400ms |
| 播放 | — | ~26fps（源 30fps） |
| 音频轨 PCM（float32 2ch 48k） | — | 2.0s 音频约 90ms 解出 |

### 2.4 线程模型

- 解码器只被实例的后台 worker 线程访问；`Play/Pause/Stop/Position/Prefetch*` 只做
  「置标志 + Pulse」立即返回；`GetFrame` 是唯一阻塞 API（带 30s 超时）。
- 播放节拍与命令等待都用 `Monitor.Wait`，命令可立即唤醒。
- worker 异常时把状态归位为 `Stopped`（不会出现「线程死了但界面显示 Playing」）。

## 3. 默认后端（`Line.Framework.Default/Video/`）

| 文件 | 内容 |
|---|---|
| `FfmpegVideoBackend.cs` | `IVideoBackend` 实现（`Name = "FFmpeg"`） |
| `FfmpegVideoChannel.cs` | ffprobe 探测（视频+音频+容器+码率）→ `VideoInfo`；音频流；创建实例 |
| `FfmpegVideoInstance.cs` | ffmpeg 子进程解码（`-f rawvideo -pix_fmt rgba` + `showinfo` 取真实 PTS） |
| `FfmpegAudioStream.cs` | 音频轨 → float32 交错 PCM 只读流（`-f f32le -acodec pcm_f32le`） |
| `RawVideoChannel.cs` | 「原始帧流 + 格式」通道（不依赖 ffmpeg，可定位流支持随机取帧） |
| `FfmpegTools.cs` | ffmpeg/ffprobe 查找与一次性调用（同名工具全部集中在这里） |

`VideoModule` 现在暴露 `Backend`（`IVideoBackend`）与 `VideoType`（`TVideo`，"Video" 资源类型，
与 `AudioModule` 双向补注册）。

## 4. 资源层 / 控件 / 示例

- `RVideo`：`GetHandle()` 返回 `IVideoChannel`（与 `RAudio` 返回 `IAudioChannel` 一致）。
- `TVideo(IVideoBackend)`：`Create(Stream)` / `Create(byte[])` / `CreateFromPath(path)`（不复制数据）。
- `VideoPlayer` 的**音轨与时间轴**：默认从 `UIContext` 取 `IAudioPlaybackContext`（AudioModule 挂上去的
  「音频环境」抽象：`System` / `Output` / `Group`；设备在**后台线程**上开，`Available` 只是纯读取，
  调用方按帧轮询 → 切设备不卡更新/渲染线程）；`OpenAudioStream(TimeSpan start)`
  按需从指定时间开 PCM 流（PCM 流不可定位，只有它的起点）。
  **多音轨**：`channel.AudioTracks` 是「每条音轨都带格式 + 能按时间开流」的数组（ffprobe 的
  `stream_tags` + `disposition`，`OpenStream` 内部是 `-map 0:a:N`）。控件的做法是**给每条音轨各建一个
  音频实例**，全部挂在同一个 `IAudioPlaybackContext.Group` 下，选中的那条音量 1、其余 0 ——
  `VideoPlayer.AudioTrack` 切轨只是改音量 + 换时钟源，**不重开音频流**（即时、无断音、不会抖动）。
  视频解码不需要效果器/插件，所以**时间轴整个交给时钟**：`IVideo.Position` 是
  `DynamicValue<TimeSpan>` —— 控件把它绑成 `() => 时钟.Now()`，时钟优先读「音频时间」
  （音频挂加速等插件时，它走多快画面就跟多快），音频出错自动退到单调计时器，
  音频恢复（换了上下文/后端）后自动重新绑回音频；`video.Position = 标量` 表示定位，
  `video.Position = new DynamicValue<TimeSpan>(() => …)` 表示改绑外部时钟。
- `VideoPlayer`（控件）：`VideoId` → 拿 `IVideoChannel` → `CreateVideo(...)`；
  `Video` 属性是当前 `IVideo`；`AutoPlay`/`Loop`/`PrefetchAhead`/`PrefetchBehind` 可配；
  每换一帧用 `frame.ToTexture(device, reuse)` 更新自建纹理；`OnComposing` 比较 `IVideo.Version`
  决定是否 `InvalidateContent()`。
- SimpleGame 面板：播放/停止/回开头/跳到 1.5s（`Video.Position = ...`）、状态条显示
  状态/位置/时长/帧率/尺寸/码率。

## 5. 与旧 API 的迁移

| 旧（PR #146） | 新 |
|---|---|
| `IVideoDecoder` / `IVideoDecoderFactory` / `VideoDecoders` | 删除；由 `IVideoBackend` 承担 |
| `VideoHandle`（播放状态 + 快照） | 删除；由 `IVideo` 承担 |
| `VideoFrame`（class） | `IVideoFrame`（借用/自有 + 缓冲池） |
| `VideoInfo` | 扩：像素格式 / 码率 / 容器 / 音频信息 |
| `RVideo` / `TVideo` | 保留名字；内部改为 `IVideoChannel` / `IVideoBackend` |
| `VideoPlayer.Handle` | `VideoPlayer.Video`（`IVideo`） |

## 6. 已知未做 / 后续可加

- `GetFrame` 目前会顺带把实例 `Position` 挪到目标时间（简化实现）；要「只读不改位置」需另外的取帧通道。
- 音频 PCM 流不可定位（`CanSeek = false`）：音频系统里对它的 `Position` 定位只能从头读；
  需要定位的话得让 `FfmpegAudioStream` 支持「重新拉起带 `-ss` 的子进程」。
- 没有关键帧索引预扫描（ffprobe `-skip_frame nokey`）：远跳靠 ffmpeg 的 `-ss` 自行处理。
- 没有硬件解码 / 直通 GPU（`-hwaccel`、零拷贝到纹理）。
- 预取窗口内做的是逐帧解码，没有 B 帧重排/丢帧策略。
