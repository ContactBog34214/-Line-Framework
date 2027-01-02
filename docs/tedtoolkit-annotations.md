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

## Boxing：显式装箱

- `.editorconfig` 将 `TAB201` 设为 `warning`：任何值类型 → 引用类型的隐式转换都会被标出。
- **能避免的装箱直接改代码**：例如 `Enum.HasFlag` 改为按位与、`string.Concat(char...)` 改为
  `string.Create`、插值里 `int`/`string` 混用三元改为先 `ToString()`。
- **有意在 API 边界装箱**（`ArgumentOutOfRangeException` 的 actualValue、`WindowAttributes` 的 `object` 值表、
  `UnknownEvent` 保存原生事件、`GraphicsDescription` 作为 `IExtraCreateInfo`）用
  `Boxer.Box(...)` / `Boxer.Box<TTarget, TValue>(...)` 显式声明，不改变目标静态类型。
- 不使用 `Boxer.Box` 掩盖可以消除的装箱。
