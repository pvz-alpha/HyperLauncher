# 媒体与背景管线

本项目的主页与全部游戏页背景由以下组件协同完成：

- **远程文件缓存**：[HyperSDK/Content/MediaFileCache.cs](../../HyperSDK/Content/MediaFileCache.cs)
- **静态壁纸绘制与位图缓存**：[HyperLauncher/Controls/Rendering/BackgroundArt.cs](../../HyperLauncher/Controls/Rendering/BackgroundArt.cs)（含 `ArtworkCache`）
- **小图缓存**：[HyperLauncher/Presentation/RemoteImage.cs](../../HyperLauncher/Presentation/RemoteImage.cs)
- **动态视频播放**：[HyperLauncher/Controls/Rendering/FfmpegVideoSurface.cs](../../HyperLauncher/Controls/Rendering/FfmpegVideoSurface.cs) + [HighResolutionWaiter.cs](../../HyperLauncher/Controls/Rendering/HighResolutionWaiter.cs)
- **背景模糊**：[HyperLauncher/Controls/Rendering/BackdropBlur.cs](../../HyperLauncher/Controls/Rendering/BackdropBlur.cs)

---

## 1. FFmpeg 依赖与分发

- `HyperLauncher` 引用 `FFmpeg.AutoGen 9.0.1.1`，原生 LGPL-3.0 最小裁剪共享库位于 `HyperLauncher/runtimes/win-x64/native/`（仅包含 `avcodec-63.dll`、`avformat-63.dll`、`avutil-61.dll`、`swscale-10.dll`，由 [packaging/Build-FFmpeg.sh](../../packaging/Build-FFmpeg.sh) 基于官方 `n9.0.3` 源码交叉编译），发布时随 `Licenses/FFmpeg-LGPL-3.0.txt`、`Licenses/GPL-3.0.txt` 与 `Licenses/FFmpeg-NOTICE.txt` 一并输出。

---

## 2. 静态壁纸管线（`BackgroundArt` + `ArtworkCache`）

1. `GameHomeViewModel` 收到主页内容后，以 `RemoteBackgroundBudget = 200ms` 等待远程静态图：若 200ms 内命中缓存或下载完成，直接展示远程图；超时先展示包内回退图，远程图到达后核对 `_artworkGeneration` 再交叉淡化切换。
2. `ArtworkCache` 维护 `64 MiB` 解码位图 LRU；主页静态壁纸按 `OriginalWidth = 0`（原图分辨率）解码，交由 `BackgroundArt` 在 Skia 绘制时按 `object-cover` 居中裁剪并应用 `Overscan = 1.027`。
3. 游戏切换时不清空旧静态图，保留至目标图就绪后执行 `400ms ease-in-out` 双层交叉淡化。

---

## 3. 动态壁纸与缓存清理管线

1. **缓存优先与流播切换**：
   - `GameHomeViewModel` 先查 `MediaFileCache.TryGetFresh(url, MediaKind.Video)`；命中则直接播本地文件。
   - 未命中时先将 `Source` 指向在线 URL 立即播放，同时后台调用 `MediaFileCache.GetAsync` 完整下载（按 `(kind, url)` 去重，2 分钟响应头/读停滞超时，512 MiB 总预算与单文件上限，1 分钟刚交付保护期）。
   - 下载完成后等待 `FfmpegVideoSurface.MediaEnded` 在循环边界无缝切换到本地文件；若本地缓存文件解码失败，`TryRecoverFromCachedVideoFailure` 调用 `MediaFileCache.Discard` 丢弃坏文件并回退重试。
2. **清理缓存时的无缝衔接**：
   - 用户点击「清理缓存」时，`MediaFileCache.ClearAsync` 先发出 `Clearing` 事件并递增代次取消在途下载。
   - `GameHomeViewModel` 监听 `Clearing`，通过 `MediaFileCache.GetBytesAsync` 加载内存字节并赋值给 `BackgroundVideoMemory`（`VideoMemorySource`），绑定到 `FfmpegVideoSurface.MemorySource`；控件检测到 `memory.Url == Source` 时切换为自定义 `AVIOContext` 内存源重开，释放磁盘文件句柄。
3. **切换游戏与壁纸模式切换**：
   - 切换游戏时旧视频立即启动 `300ms` 淡出（`CloseDelay = 300ms`），淡出结束后才停止解码；新视频在首帧就绪后 `800ms` 淡入。
   - 同游戏内切换静态/动态壁纸时，视频与双层热点同步按 `800ms` 淡入或淡出（切静态时 `CloseDelay = 800ms`）。

---

## 4. 实时背景模糊（`BackdropBlur`）

- 顶部壁纸切换胶囊（`BlurRadius = 4`）与右侧媒体栏（`BlurRadius = 6`）使用 `BackdropBlur`：在 Skia 绘制阶段直接采样当前帧已绘制的壁纸内容，将取样范围限制在控件矩形并沿边界镜像（`SKShaderTileMode.Mirror`），输出按圆角裁剪；没有可用 Skia 上下文时回退纯半透明暗层。
