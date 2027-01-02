# 滤镜系统（纹理滤镜 + FilterContainer 容器）方案

状态：**已实现**（2027-01-02）。

## 目标

1. **别在 VideoPlayer 里做滤镜**：VideoPlayer 只负责把帧画到自己的纹理上；
   想加效果就在控件树里给它**套一层 `FilterContainer`**。
2. **滤镜系统认识 Graphics**：一个滤镜 = 吃一张 `ITexture`、吐一张 `ITexture`（GPU 端）。
3. **管线改了只从被改的那一级开始**：管线按级缓存中间纹理，某级失效就从那级重跑，
   前面的级复用缓存输出。
4. **`FilterContainer` 是 UI 容器**：子树内容变了才渲染成一张材质（离屏纹理），
   然后经滤镜管线处理，最后作为 quad 合成回父容器；`CanScale => true`（缩放时按新尺寸重画，
   不是把旧纹理拉伸）。

## 1. 纹理滤镜（`Line.Framework/Graphics/Filters/`）

```csharp
/// 纹理滤镜：输入一张纹理，输出一张纹理（GPU；在渲染线程上调用）。
public interface ITextureFilter : IDisposable
{
    string Name { get; }
    bool Enabled { get; set; }

    /// 参数版本：改了滤镜参数就 +1（管线据此只从这一级开始重算）。
    long Version { get; }

    /// 处理 input → 输出纹理。实现可以复用自己上一张输出纹理（尺寸变了才重建）。
    ITexture Apply(IGraphicsDevice device, ITexture input);
}
```

### 管线与缓存

```csharp
public sealed class TextureFilterPipeline : IDisposable
{
    public int Count { get; }
    public void Add(ITextureFilter filter);      // 结构版本 +1
    public bool Remove(ITextureFilter filter);   // 结构版本 +1
    public void Clear();
    public IReadOnlyList<ITextureFilter> Snapshot();
    public long StructureVersion { get; }

    /// 依次处理；只从「第一个失效的级」开始重跑，前面的复用缓存输出。
    /// 没有启用的滤镜时直接返回 input（零开销）。
    public ITexture Apply(IGraphicsDevice device, ITexture input, long inputVersion);
}
```

每级缓存记：`输入纹理引用 + 输入版本 + 滤镜版本 + 启用状态 + 输出纹理`。
- 全部相同 → 直接复用这一级的输出（下游的输入也就没变，可继续复用）。
- 某一级重跑了 → 它之后所有级都必须重跑（输入换了）——这就是「从被更改的地方开始」。
- `Enabled == false` 的滤镜视为直通（不跑、不分配输出）。

## 2. GPU 模糊滤镜

`GaussianBlurFilter : ITextureFilter`
- 可分离高斯：先横向、再纵向两遍（两个离屏目标 + 一个全屏片元着色器，GLSL 450）。
- 参数：`Radius`（强度，像素；`new GaussianBlurFilter(3)` 就是强度 3）。
- 参数改了 `Version++`；尺寸变了重建离屏目标。

## 3. `FilterContainer`（`Line.Framework.Default.UIWidgets`）

```csharp
public class FilterContainer : UIContainer
{
    public FilterContainer(IGraphicsDevice device, IResourceLayout quadLayout, IResourceSet whiteResourceSet);
    public TextureFilterPipeline Filters { get; }   // 往这里 Add 滤镜
    public override bool CanScale => true;          // 继承自 UIContainer
}
```

Compose 流程（全在渲染线程，资源惰性创建）：

1. **内容缓存**：和 `ShaderContainer` 同一套脏判定（子树 `ContentVersion` / `LayoutDirty` /
   自身尺寸 / 缩放 / `Refresh`）——只有内容确实变了才把子树画进「内容纹理」。
   - 容器像素尺寸 = 布局尺寸 × 累积缩放（`CanScale`），所以缩放后按新尺寸重画，不拉伸旧纹理。
2. **滤镜**：内容纹理 → `Filters.Apply(device, contentTexture, contentVersion)` → 最终纹理。
   内容没变但滤镜参数/管线变了 → 只重跑受影响的那几级（内容纹理不重画）。
3. **合成**：把最终纹理作为一个 quad 写进父容器 arena（继承裁剪与组透明度）。

## 4. SimpleGame 演示

- 把 `VideoPlayer` 放进 `FilterContainer` 里，加 `new GaussianBlurFilter(3)`。
- 加「模糊」按钮开关它（对比清晰/模糊），状态条显示经手帧耗时。

## 5. 已定（用户确认）

- CPU 像素管线（`PixelMaterial` / `IPixelFilter` / 旧 `FilterContainer`）**已删除**，只保留纹理滤镜这套。
- 模糊参数叫 `Radius`（像素）。
- 上一版加在 `VideoPlayer` 上的 `Filters` 已撤掉（滤镜只在 `FilterContainer` 里做）。

## 6. 文件清单

| 文件 | 内容 |
|---|---|
| `Line.Framework/Graphics/Filters/ITextureFilter.cs` | 纹理滤镜接口（`Enabled` / `Version` / `Apply(device, input)`） |
| `Line.Framework/Graphics/Filters/TextureFilterPipeline.cs` | 有序管线 + 按级缓存（改了只从那一级重跑） |
| `Line.Framework/Graphics/Filters/GaussianBlurFilter.cs` | GPU 可分离高斯模糊（`Radius`；横纵两遍 + 两个离屏目标） |
| `Line.Framework.Default/UIWidgets/FilterContainer.cs` | UI 容器：内容变了才画进材质 → 滤镜管线 → quad 合成（`CanScale`） |
| `SimpleGame` | `VideoPlayer` 包进 `FilterContainer`，加 `GaussianBlurFilter(3)` + 「模糊」开关按钮 |
