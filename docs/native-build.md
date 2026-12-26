# miniaudio 全平台原生库编译（研究 / 规划稿）

> 状态：研究稿（未实施）。对应路线图条目「D: 内置 miniaudio 多平台原生库（不再只有 Linux 产物）」。
> 现状基线：2026-12-26（PR #130 之后：`miniaudio.h` 构建时从上游 `0.11.22` 拉取 + SHA-256 校验，
> 仓库只留 9KB 的 `lf_audio_native.c` 薄封装；编译产物与缓存头文件均 gitignore）。

## 1. 现状盘点

| 项 | 现状 |
|---|---|
| 原生库构建 | `scripts/build-miniaudio.sh` 只按**宿主 OS** 编：Linux→`liblf_audio.so`、macOS→`liblf_audio.dylib`、Windows(MinGW)→`lf_audio.dll` |
| CI | `build.yml` / `publish.yml` 跑 ubuntu，只产出 `runtimes/linux-x64/native/liblf_audio.so` |
| 已发布 NuGet | 2026.1226.2 包内只有 `runtimes/linux-x64/native/liblf_audio.so` |
| 打包 (csproj) | `Content` 条目按宿主 `IsOSPlatform(...)` 条件加，在 Linux 上 pack 永远只有 linux |
| C 薄封装 | `lf_audio_native.c` 是纯 C（只含 stdlib/string），**无平台相关代码**；MinGW 默认导出全部符号，MSVC 需要 `__declspec(dllexport)` 或 `.def` |
| 托管侧后端枚举 | ⚠️ `MiniaudioBackend` 只有 Linux 三个：PulseAudio=7 / Alsa=8 / Jack=9；默认列表写死 `PulseAudio → Alsa → Jack`（`MiniaudioAudioSystem`） |
| P/Invoke 库名 | `DllImport("lf_audio")`，.NET 会自动探测 `liblf_audio.so` / `liblf_audio.dylib` / `lf_audio.dll` |

**关键结论**：就算原生库全平台齐了，托管层现在也只会去开 Linux 后端 —— 后端枚举、默认列表、
`LF_AUDIO_BACKEND` 解析、`DisplayName` 都得按平台补齐，否则 Windows/macOS/Android 上一个后端都开不起来。

## 2. 目标 RID 清单（NuGet `runtimes/<rid>/native/`）

| 平台 | RID | 产物 |
|---|---|---|
| Linux x64 | `linux-x64` | `liblf_audio.so` |
| Linux arm64 | `linux-arm64` | `liblf_audio.so` |
| Windows x64 | `win-x64` | `lf_audio.dll` |
| Windows arm64 | `win-arm64` | `lf_audio.dll`（可选） |
| macOS x64 + arm64 | `osx-x64` / `osx-arm64` | 同一个 universal `liblf_audio.dylib` 各放一份 |
| Android | `android-arm64` / `android-arm` / `android-x64` | `liblf_audio.so` |
| iOS | `ios-arm64` / `iossimulator-arm64` / `iossimulator-x64` | 静态库 `.a` 或 xcframework（打包方式特殊，见 §5） |

## 3. 逐平台编译要点

miniaudio 0.11.22 文档（`miniaudio.h` §2）给的各平台前提：

| 平台 | 工具链 | 命令要点 | 坑 |
|---|---|---|---|
| linux-x64 | gcc（现成） | `-O2 -fPIC -shared -std=c11 -lpthread -ldl -lm` | 无 |
| linux-arm64 | `gcc-aarch64-linux-gnu`（ubuntu runner 装包）或 arm64 runner | 同上交叉 | 32 位 ARM 需 `-latomic`；**glibc 版本要够老**（runner 的 glibc 新，老发行版用户加载会失败 → 用旧底包容器 / 静态链接） |
| win-x64 | windows runner + MSYS2（或 ubuntu + `x86_64-w64-mingw32-gcc`） | 脚本里现成的 mingw 分支：`-O2 -shared -lole32 -lwinmm -ldbghelp` | MinGW 默认全导出符号；换 MSVC 要给每个导出函数加 `__declspec(dllexport)` 或 `.def`；`-std=c11` 是 gcc 语法 |
| win-arm64 | llvm-mingw（`aarch64-w64-mingw32-gcc`） | 同 mingw | 可选，优先级低 |
| osx x64+arm64 | macOS runner | `clang -O2 -fPIC -dynamiclib -arch x86_64 -arch arm64 -std=c11 -lpthread -lm` → fat dylib | Apple **公证**：默认 miniaudio 运行时 `dlopen` 链接框架可能过不了公证；要合规就加 `-DMA_NO_RUNTIME_LINKING` 并链 `-framework CoreFoundation -framework CoreAudio -framework AudioToolbox`（老 iOS 可能要换 `-framework AudioUnit`） |
| android | ubuntu + Android NDK（r26/r27） | `clang --target=aarch64-linux-android21 -O2 -fPIC -shared`（armv7a / x86_64 同理） | AAudio 要 Android 8+（API 26），更老走 OpenSL ES（API 16+）；默认运行时 `dlopen`，无需 `-lOpenSLES`；个别设备 `dlopen` 失败才需 `MA_NO_RUNTIME_LINKING` + `-lOpenSLES`；产出要 strip |
| ios | macOS runner + Xcode | **必须按 Objective-C 编译**（`-x objective-c`）+ 链 framework；`-arch arm64 -miphoneos-version-min=…`；模拟器 `-arch arm64 -arch x86_64 -siPhoneSimulator` | 最麻烦的一块：静态库/xcframework 打包、`.NET iOS` 的 `NativeReference`、静态链接时 `DllImport("lf_audio")` 的解析 |

## 4. 托管侧要补的东西（不然白编）

`Line.Framework.Default/Audio/MiniaudioAudioSystem.cs`：

1. **`MiniaudioBackend` 枚举补全**（值与 `ma_backend` 一致，按优先级）：
   `WASAPI=0, DirectSound=1, WinMM=2, CoreAudio=3, sndio=4, audio4=5, oss=6, PulseAudio=7, Alsa=8, Jack=9, AAudio=10, OpenSl=11, WebAudio=12, Custom=13, Null=14`
2. **平台默认后端列表**：
   - Windows → `WASAPI → DirectSound → WinMM`
   - macOS / iOS → `CoreAudio`
   - Android → `AAudio → OpenSl`
   - Linux → `PulseAudio → Alsa → Jack`（现状）
3. `TryParseBackend` / `DisplayName` / `LF_AUDIO_BACKEND` 解析跟着扩。
4. `DetectLoopbackSource` 只认 PulseAudio（monitor）——其他平台先保持「无 Loopback 能力」，别假装有。
5. `DllImport("lf_audio")` 在 iOS 静态链接场景要验证（可能要 `__Internal` 或 framework 方式）。
6. Windows / macOS 上 `lf_audio` 的库名探测（`lf_audio.dll` / `liblf_audio.dylib`）应该天然通，需实测。

## 5. CI 与打包方案

### 5.1 编译：GitHub Actions 矩阵

- 一个 workflow（或并入 `build.yml`）：`matrix` 按目标（linux-x64/arm64、win-x64、osx-universal、android×3、ios）各跑一次 `build-miniaudio.sh <target>`；
- 每个 job 上传 artifact（`native-<rid>`）；
- 汇总 job 下载全部 artifact，按 `runtimes/<rid>/native/` 摆好，再 `dotnet pack`。

### 5.2 脚本改造

- `build-miniaudio.sh` 增加**目标参数**（`--target <rid>`），不再只看 `uname`；宿主默认值保持向后兼容；
- 加一个 `ensure_toolchain`/环境变量约定（如 `ANDROID_NDK_HOME`、`OSXCROSS` 不用）；
- 头文件仍是统一的 0.11.22（脚本已 pin），Android/iOS 共用同一份 `miniaudio.h`。

### 5.3 csproj 打包改造

- 去掉「按宿主 OS 条件加 Content」的写法，改为**收集 `runtimes/<rid>/native/*` 全量打包**（目录存在才打，本地开发仍只编宿主那一份进输出）；
- 若 iOS 需要 `NativeReference` / buildTransitive targets，可考虑把原生库拆成独立包
  （如 `Line.Framework.Audio.Native`，参考依赖里已有的 `SkiaSharp.NativeAssets.*` / `HarfBuzzSharp.NativeAssets.*` 的分平台包形态），
  或者单包 + `buildTransitive` 处理 iOS。桌面 + Android 用单包 `runtimes/` 就够。

### 5.4 无头冒烟测试（可选但强烈建议）

- 用 miniaudio 的 `null` 后端（`ma_backend_null = 14`）在 CI 里做一次「加载库 → 建 context → 枚举设备 → 建解码器解一小段 WAV」的冒烟，验证每个平台的 `.so/.dll/.dylib` 能被加载且符号齐全（无头 runner 没声卡，不能测真实播放）。

## 6. 分期与工作量

| 阶段 | 内容 | 工作量 | 风险 |
|---|---|---|---|
| P1 | 桌面：win-x64 + osx universal + linux-x64（+ linux-arm64 可选）进 NuGet；托管后端枚举/默认列表按平台补齐 | 0.5~1 天 | 低（脚本基本可用，改动集中在 CI 矩阵 + csproj 打包 + 枚举） |
| P2 | Android 三 ABI（NDK 交叉 + runtimes 路径 + null/null 后端冒烟） | 0.5~1 天 | 中 |
| P3 | iOS（ObjC 编译 + 静态库/xcframework + NativeReference + AOT 下 P/Invoke） | 1~2 天 | 高 |

## 7. 风险与注意

- **glibc 基线**：GitHub runner（ubuntu-latest）的 glibc 较新，编出的 `.so` 在旧发行版上会 `GLIBC_2.xx not found` → 用老底包容器编，或接受「要求较新 glibc」并写进 readme。
- **macOS 公证**：需要 `MA_NO_RUNTIME_LINKING` + framework 链接（否则用户 app 公证过不了）。
- **iOS 是唯一有不确定性的部分**：编译本身能跑通，但打包/链接/DllImport 解析要试错。
- **版本同步**：`MINIAUDIO_VERSION` / `MINIAUDIO_SHA256` 在脚本里 pin 一份即可，所有平台共用。
- **测试边界**：CI 上只能编译 + null 后端冒烟，真实声卡（WASAPI/CoreAudio/AAudio）要人工在对应系统上试听。

---

## 8. 候选现成包评估（结论：不采用，自编更轻）

查过 NuGet 上能提供 miniaudio 预编译原生库的包（2026-12-26）：

| 包 | RID 覆盖 | 引入的原生库之外的东西 | 许可/维护 | 问题 |
|---|---|---|---|---|
| `SoundFlow` 1.4.2 | win x64/x86/arm64、linux x64/arm/arm64、osx x64/arm64、android arm/arm64/x64、ios-arm64 framework、freebsd x64/arm64 | `SoundFlow.dll` **946KB 整套引擎** + xml；`SoundFlow.targets`；无 NuGet 依赖；原生命名 `miniaudio`（win 输出 `miniaudio.dll`） | MIT，532★，321k 下载，活跃 | 原生库是 raw `ma_*`（1174 符号）+ `sf_*`，**不兼容 `lf_*` 薄封装**；android-arm64 单库 3.7MB（未裁剪全功能）；miniaudio 追 dev 分支；iOS 只是拷 framework、没有 `NativeReference` |
| `Xanadu.Audio.Miniaudio.Bindings` 0.11.25.2 | win x64/arm64、linux x64/arm64、osx x64/arm64、android arm64/x64、**ios xcframework（真机 + 模拟器）** | 托管绑定 dll（net10/net11）+ 函数指针；`buildTransitive` targets（iOS `NativeReference`）；无 NuGet 依赖 | MIT，0★，2 个版本，2026-12 才出 | 只导出 raw `ma_*`（1178）；库名 `xanadu-miniaudio`；缺 android-arm / linux-arm / freebsd；太新 |
| `AlvorKit.MiniAudio.Native` | 桌面 8 个 RID（含 linux-arm、win-x86） | 纯原生（`libminiaudio`）+ MIT-0 AND BSD-3 | 11 版本 | 无移动端、无托管绑定 |
| `Hexa.NET.MiniAudio` | 桌面 + android arm64/x64 | 托管绑定 + 原生 | MIT，4★ | 无 arm32、无 iOS |
| `JAJ.Packages.MiniAudioEx` | 桌面 + android arm/arm64 + ios-arm64 framework | 托管绑定；基于 modified miniaudio | 64 版本，48k 下载 | 缺 android-x64；修改版 miniaudio |
| `SimpleAudioPlayer.Native` | 桌面 + android×3 + ios | 托管 + ffmpeg | **LGPL-2.1** | 许可不合适 |

共同结论：**它们的原生库都只导出 raw `ma_*`（库名还各不相同），没有 `lf_*` 那套扁平薄封装**。
要用它们就得重写整个托管 P/Invoke 层（还要处理平台间库名/版本差异），而且会带进一整套托管程序集；
即便只取原生库文件，符号也对不上。**自编 9KB wrapper 反而最轻**（见 §9.2 的体积数据）。

## 9. 自编方案细化（推荐）

### 9.1 脚本目标参数

`scripts/build-miniaudio.sh [--target <rid>]`：不带参数 = 按 `uname` 探测宿主（保持现有行为、本地开发零感知）；
带 `--target` 时按下表编，产物写 `Line.Framework.Default/nativeLibs/<rid>/native/`（入仓，供打包）。

> **已实现（2026-12-26，分支 feat/miniaudio-cross-build）**：linux-x64、linux-arm64、win-x64、win-x86、
> win-arm64、android-arm64、android-arm、android-x64 已编好收集进 `nativeLibs/`；`pack` 会全部作为
> `runtimes/<rid>/native/` 进 NuGet。macOS 目标需要 Apple SDK（只能在 macOS 上编），iOS 未做。

| target | 编译器（CI 上） | 关键参数 | 产物 |
|---|---|---|---|
| `linux-x64` | gcc | `-O2/-Os -fPIC -shared -std=c11 -lpthread -ldl -lm`（本地默认） | `liblf_audio.so` |
| `linux-arm64` | `gcc-aarch64-linux-gnu` | 同上（交叉） | `liblf_audio.so` |
| `win-x64` | MSYS2 gcc（windows runner）或 `x86_64-w64-mingw32-gcc` | `-O2 -shared -std=c11 -lole32 -lwinmm -ldbghelp` | `lf_audio.dll` |
| `win-x86` | `i686-w64-mingw32-gcc`（可选） | 同上 | `lf_audio.dll` |
| `win-arm64` | llvm-mingw `aarch64-w64-mingw32-gcc`（可选） | 同上 | `lf_audio.dll` |
| `osx-x64` / `osx-arm64` | macOS runner clang | `-O2 -fPIC -dynamiclib -arch x86_64 -arch arm64 -std=c11 -DMA_NO_RUNTIME_LINKING -framework CoreFoundation -framework CoreAudio -framework AudioToolbox -lpthread -lm` → 一份 fat dylib，两个 RID 各放一份 | `liblf_audio.dylib` |
| `android-arm64` / `android-arm` / `android-x64` | ubuntu runner + NDK clang（`aarch64-linux-android21-clang` / `armv7a-linux-androideabi21-clang` / `x86_64-linux-android21-clang`） | `-O2 -fPIC -shared -std=c11`；`-Wl,-soname,liblf_audio.so`；产出 `llvm-strip` | `liblf_audio.so` |
| `ios-arm64` / `iossimulator-arm64` / `iossimulator-x64` | macOS runner + Xcode | **按 Objective-C 编译**（`-x objective-c`）；`-DMA_NO_RUNTIME_LINKING` + framework 链接；设备 `-arch arm64 -miphoneos-version-min=13`，模拟器 `-arch arm64 -arch x86_64 -mios-simulator-version-min=13` | `lf_audio.framework` → `xcframework` |

### 9.2 轻量化（推荐默认开启，体积实测 2026-12-26，Linux x64）

| 设置 | 体积 | 动态导出符号数 |
|---|---:|---:|
| 当前（`-O2`，无 strip） | 668 KB | 820（15 个 `lf_*` + 805 个 `ma_*`） |
| `-Os -s` | 445 KB | 820 |
| `-Os -s` + 隐藏内部符号（只导出 `lf_*`） | **372 KB** | **15** |

隐藏内部符号的做法：在 `lf_audio_native.c` 给 15 个 `lf_*` 导出函数加导出宏
（Windows `__declspec(dllexport)`，其它 `__attribute__((visibility("default")))`），
编译加 `-fvisibility=hidden`（PE 侧用 `-Wl,--exclude-all-symbols` 或 `.def`）。
好处：体积再降 16%、符号不污染、避免和其它库的 `ma_*` 冲突（比如用户同时引了 SoundFlow）。
`MA_NO_*` 宏沿用现有（ENCODING / GENERATION / RESOURCE_MANAGER / NODE_GRAPH / ENGINE），不开新功能。

对比：SoundFlow 同平台 `libminiaudio.so` 约 839KB（linux-x64）、3.7MB（android-arm64）。

### 9.3 CI 矩阵（新 workflow `miniaudio-native.yml`）

| runner | 目标 |
|---|---|
| `ubuntu-latest` | linux-x64、linux-arm64（apt `gcc-aarch64-linux-gnu`）、android ×3（`android-actions/setup-android` + NDK，参考 SoundFlow 的 `ANDROID_PLATFORM=android-21`）、可选 win-x64/x86（mingw 交叉） |
| `windows-latest` | win-x64（MSYS2）、可选 win-arm64（llvm-mingw） |
| `macos-latest` | osx universal dylib、iOS（xcodebuild 出 xcframework） |

- 每个 job 上传 artifact `native-<rid>`；汇总 job 下载后摆成 `Line.Framework.Default/nativeLibs/<rid>/native/` 再 `dotnet pack`；
- `build.yml`（PR）只编宿主目标（快）；`publish.yml` / 手动 workflow 编全矩阵；
- 头文件仍由脚本拉取 + SHA-256 校验；可用 `actions/cache` 缓存在 `Audio/Native/miniaudio.h`。

### 9.4 打包（csproj）

- **已实现**：`nativeLibs/**/*` 在 `pack` 时全部作为 `runtimes/<rid>/native/` 收进包
  （`<None Include="nativeLibs/**/*" Pack="true" PackagePath="runtimes/%(RecursiveDir)%(Filename)%(Extension)" />`）；
- 指定 `RuntimeIdentifier` 的构建把 `nativeLibs/<rid>/native/*` 拷到输出根（注：dotnet publish -r 时
  RID **不会**传给 ProjectReference，项目引用方式跨 RID publish 需手动拷或改走 NuGet 包）；
- 本地（无 RID）开发仍保留 BeforeBuild 编译宿主那一份并 Link 到输出根（不再 `Pack`，避免与 nativeLibs 重复）；
- iOS：`native/ios/lf_audio.xcframework` + `buildTransitive` targets（照 Xanadu 的写法：
  `TargetPlatformIdentifier == 'ios'` 时加 `NativeReference Kind="Framework"`，缺库时告警）；
  `DllImport("lf_audio")` 在 iOS 动态 framework 下的解析要实测（不行就用 `NativeLibrary.SetDllImportResolver` 或改名/`__Internal`）。

### 9.5 托管侧（必须）

同 §4：`MiniaudioBackend` 补全 + 按平台默认后端列表 + `LF_AUDIO_BACKEND` 解析/`DisplayName`。
这部分不依赖原生库里到底有什么 —— 但**不补的话 Windows/macOS/Android 没后端可用**。

### 9.6 冒烟

同 §5.4：null 后端加载 → 建 context → 枚举设备 → 解一小段 WAV。

## 10. 结论（自编路线）

- 采用 **自编 9KB wrapper**（不引 SoundFlow / Xanadu 等），理由：轻（约 0.37~0.6MB/平台、15 个导出符号、零托管依赖）、可控（特性裁剪已知）、许可干净（MIT-0 + 我们自己的 MIT）。
- 顺序：**P1 桌面**（脚本 `--target` + 轻量 flags/导出宏 + CI 矩阵 + csproj 收集 + 托管后端枚举）→ **P2 Android** → **P3 iOS**。
- 可借鉴：SoundFlow 的 `build-miniaudio.yml`（矩阵/NDK/iOS framework 配方）、Xanadu 的 `buildTransitive` targets（iOS `NativeReference`）。
