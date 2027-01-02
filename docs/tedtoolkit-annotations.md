# TedToolkit.Annotations 使用约定

框架使用 `TedToolkit.Annotations.Const` 与 `TedToolkit.Annotations.Lifetime`（`PrivateAssets="all"`，分析器不进入传递依赖）。
`.editorconfig` 当前为 `annotated_only`：只检查显式写出的契约，既有未注解代码不强制。

## Const：只读边界

### 什么时候加

- **不可变数据对象**：类型本身所有状态只读/`init`，标类型级 `[Const(ConstDepth.DEPTH0_OR_GREATER)]`。
  当前包括：`AudioDeviceCreateInfo`、`AudioDeviceInfo`、`MidiMessage`、`AttributeModifier`、
  `GraphemeSpan`、`TextGlyphPlacement`、`VideoInstanceOptions`、`IGraphicsCapabilities`。
- **纯数据参数**：方法只读取参数、不修改也不把参数图里的可变引用存下来时，给参数加
  `[Const(ConstDepth.DEPTH1_OR_GREATER)]`。按值参数用 `DEPTH1_OR_GREATER` 而不是 `DEPTH0`（避免 `TAC308`）。
  例：`IResourceFactory.CreateBuffer/CreateTexture/CreateSampler/CreateResourceLayout`、
  `IAudioSystem.CreateDevice/CreateInput`、`WindowCreateInfo` 创建链、`GraphicsEquality`、`PixelFormatExtensions.GetByteSize`。
- **只读方法**：方法不修改 `this` 的实例状态时，在方法上加 `[Const]`；`Equals`/`GetHashCode` 等比较方法同样适用。
- **返回值保护**：返回内部只读数组/引用时，在 getter 上加 `[return: Const]`（自动属性可写 `{ [return: Const] get; }`）。

### 什么时候不要加

- **不要给 `out` 参数加 `[Const]`**（`TAC301`）。
- **不要在会接管/保存资源引用的参数上加 `[Const]`**：`CreateRenderTarget`/`CreatePipeline`/`CreateResourceSet`/
  `CreateTextureView`/`CreateSwapchain`/`SubmitCommands` 等参数里含有 GPU 资源或窗口引用，后端需要持有/转移它们，
  用 Lifetime 的 `[Owned]`/`[Borrow]` 表达所有权，而不是 `[Const]`。
- 不要为了消警告把可变字段强塞 `[Const]`；确实需要可写状态时用 `[Mutable]` 显式豁免。
- 内部快照纯数据结构体数组时，逐字段构造新元素（而不是 `Array.Copy`），避免分析器把元素引用当成 Const 逃逸。

### 诊断处理

- 新增注解处要求零 `TAC*` 诊断；`TAC303` 建议补契约时按建议补上。
- 构建：`dotnet build LineFramework.sln`，目前 Const 相关 0 warning。

## Assertions：断言支撑的前置条件

- 引入 `TedToolkit.Assertions` 与 `TedToolkit.Annotations.Assertions`；在 Core 中定义框架自有断言项：
  `BeNonEmptyFlags`、`BeWritableStream`、`BeSeekableStream`、`BePositiveVideoFormat`、`BeNonEmptyString`。
- 方法参数用生成的前置条件属性声明约束（如 `[BeWritableStreamPrecondition(exceptionType: typeof(ArgumentException))]`），
  方法体内用同一断言强制执行（`inner.Must().BeWritableStream();`），并同步补齐 XML `<exception>` 文档。
- 只用于原本就抛 `ArgumentException` 的边界，避免改变既有异常类型契约。
- `Line.Framework.Default` 复用 Core 生成的属性类型，因此在 Default 的构建目标中移除了重复的
  `TedToolkit.Annotations.Assertions.Analyzer`（避免 CS0436 重复生成）。
