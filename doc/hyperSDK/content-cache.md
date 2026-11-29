# 内容解析与媒体缓存

## 1. `MediaFileCache`（远程图片与视频缓存）

[HyperSDK/Content/MediaFileCache.cs](../../HyperSDK/Content/MediaFileCache.cs) 负责主页静态背景、轮播图、热点素材、侧栏图标与动态壁纸视频的持久化缓存与并发去重。

### 存储目录与预算（`MediaFileCacheOptions`）

| 类别 | 路径 | 总预算 | 单文件上限 | 新鲜期 |
| :--- | :--- | :--- | :--- | :--- |
| 图片（`MediaKind.Image`） | `<DataDirectory>\Cache\Media\Images` | 256 MiB | 16 MiB | 30 天 |
| 视频（`MediaKind.Video`） | `<DataDirectory>\Cache\Media\Videos` | 512 MiB | 512 MiB | 30 天 |

- 其他默认策略：`RequestTimeout = 2 分钟`（约束响应头与单次读流停滞，不限制完整视频总时长）、`EvictionGracePeriod = 1 分钟`（保护刚交付给界面的文件不被立即淘汰）。
- **文件命名**：去除 URL Fragment 后计算 SHA-256，保留白名单安全扩展名（图片 `.avif/.bmp/.gif/.jpeg/.jpg/.png/.webp`，视频 `.avi/.m4v/.mkv/.mov/.mp4/.ts/.webm`）。

### 核心 API 与下载流程
- `TryGetFresh(url, kind)`：同步检查本地是否存在且未过期的缓存文件。
- `GetAsync(url, kind, ct)`：
  1. 若磁盘已有文件（即使过期），立即刷新访问时间并返回本地路径；过期文件同时在后台发起刷新下载，实现离线回退。
  2. 磁盘无文件时，按 `(kind, url)` 在 `_downloads` 中去重共享同一任务并等待完成。
  3. 响应校验（`ValidateResponse`）核对 `Content-Length`（非零且不超过单文件上限）与 `Content-Type`（`image/*`、`video/*`、`application/mp4` 或通用二进制流），经 `ArrayPool<byte>` 写入临时文件，校验后在 `SemaphoreSlim _commitGate` 下原子提交并触发按最近使用时间淘汰。
- `GetBytesAsync(url, kind, ct)`：用于清理缓存期间为正在播放的动态壁纸提供内存副本；当 `Content-Length` 已知且合法时直接 `GC.AllocateUninitializedArray<byte>` 避免多余拷贝，未知长度时回退 `MemoryStream`。
- `Discard(url, kind)`：丢弃损坏或解码失败的缓存文件。
- `MeasureAsync(ct)` / `ClearAsync(ct)`：统计占用并清理缓存；清理前触发 `Clearing` 事件并递增代次取消正在进行的旧下载，防止旧下载在清空后回写。
- **生命周期**：构造函数接收 `bool disposeHttpClient = false`（GUI `AppHost` 传 `true`，`HyperSdkClient` 传 `false`），按所有权决定 `Dispose()` 时是否释放 `HttpClient`。

---

## 2. `DiskResponseCache` 与 `ArtworkCache` / `RemoteImage`

- **`DiskResponseCache`**（`HyperSDK/Content/DiskResponseCache.cs`）：存储于 `<DataDirectory>\cache\api`，使用语义键（`ResponseCacheKeys`）缓存接口 JSON，仅受 7 天 TTL 约束，不与 `Cache\Media\` 混用。
- **`ArtworkCache`**（`HyperLauncher/Controls/Rendering/BackgroundArt.cs`）：GUI 侧解码位图 LRU 缓存（64 MiB 预算），主页静态壁纸以 `OriginalWidth = 0` 按原分辨率解码后由 `BackgroundArt` 绘制缩放，轮播图等按目标宽度解码。
- **`RemoteImage`**（`HyperLauncher/Presentation/RemoteImage.cs`）：面向图标/封面等小图的轻量解码缓存，使用 `Lock` 与 `(path, decodeWidth)` 元组键，失败不负缓存，避免离线恢复后永久失效。

---

## 3. UI 侧衔接（`GameHomeViewModel` 与 `FfmpegVideoSurface`）

- 静态背景加载采用 200ms 远端预算，超时先展示包内回退图，远端图到达后按代次校验再交叉淡化替换。
- 动态视频优先命中本地缓存，未命中时先在线流播同时后台完整下载，待当前循环触发 `FfmpegVideoSurface.MediaEnded` 时无缝切到本地文件；用户执行「清理缓存」触发 `MediaFileCache.Clearing` 时，`GameHomeViewModel` 通过 `GetBytesAsync` 切到内存源（`VideoMemorySource`），释放磁盘文件锁；若缓存视频解码失败，通过 `TryRecoverFromCachedVideoFailure` 调用 `MediaFileCache.Discard` 并重试。
