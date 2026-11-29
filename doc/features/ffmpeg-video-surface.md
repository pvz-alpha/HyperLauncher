# FFmpeg 动态壁纸控件（`FfmpegVideoSurface`）

- **源码位置**：
  - [HyperLauncher/Controls/Rendering/FfmpegVideoSurface.cs](../../HyperLauncher/Controls/Rendering/FfmpegVideoSurface.cs)
  - [HyperLauncher/Controls/Rendering/HighResolutionWaiter.cs](../../HyperLauncher/Controls/Rendering/HighResolutionWaiter.cs)
- **依赖**：`FFmpeg.AutoGen 9.0.1.1` + `HyperLauncher/runtimes/win-x64/native/`（LGPL-3.0 共享库）。

---

## 1. 控件接口与属性

| 成员 | 类型 | 说明 |
| :--- | :--- | :--- |
| `Source` | `StyledProperty<string?>` | 视频本地路径或 HTTP(S) URL；为空时进入延迟关闭流程 |
| `MemorySource` | `StyledProperty<VideoMemorySource?>` | 内存视频源 `record VideoMemorySource(string Url, byte[] Bytes)`；当 `Url == Source` 时使用自定义 `AVIOContext` 从内存解码（用于缓存清理期间继续播放） |
| `Stretch` | `StyledProperty<Stretch>` | 视频填充方式，参与动态输出像素尺寸计算 |
| `CloseDelay` | `TimeSpan`（默认 `300ms`） | 停止播放并撤帧前的延迟，可在 `MediaClosing` 回调中动态调整（例如同游戏切静态壁纸时设为 `800ms` 与淡出同步） |
| `MediaOpened` / `MediaEnded` / `MediaFailed` / `MediaClosing` | 事件 | 生命周期回调；`MediaClosing` 允许宿主在撤帧前触发淡出动画并调整 `CloseDelay` |

已移除早期版本的静态 `MemorySources` 字典与 `RegisterMemorySource` API，内存源完全通过 `MemorySource` 依赖属性绑定传递。

---

## 2. 解码与硬件加速管线

1. **按需加载 FFmpeg 原生库**：静态 `LibraryPathGate`（`Lock`）确保进程内仅初始化一次 `ffmpeg.RootPath`。
2. **自定义内存 AVIO 与网络 IO 中断**：
   - 匹配 `MemorySource` 时创建自定义 `AVIOContext`（`MemoryReadCallback` / `MemorySeekCallback`）；释放时遵循 FFmpeg 约定先 `av_freep(&context->buffer)` 再 `avio_context_free`。
   - `ConfigureFormatInterrupt` 安装 `AVIOInterruptCB`（`FormatInterruptCallback`），在取消或代次变更时立即中断阻塞中的网络读取。
3. **D3D11VA 硬解与进程级软解回退**：
   - `OpenCodec` / `TryAttachHardwareDevice` 枚举解码器硬件配置，匹配 `AV_HWDEVICE_TYPE_D3D11VA`（`AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX`）并通过 `av_hwdevice_ctx_create` 创建硬件上下文（单线程解码）。
   - 硬件帧（`_frame->hw_frames_ctx != null`）经 `av_hwframe_transfer_data(_transferFrame, _frame, 0)` 回读为系统内存帧（通常为 NV12）。
   - 若设备创建、解码器打开（`RetryCodecInSoftware`）或表面回读（`ReopenInSoftware`）失败，置位进程级 `_hardwareDecodeBroken = 1`，自动回退至软件解码（线程数 `Math.Clamp(Environment.ProcessorCount / 2, 1, 4)`）。
4. **按显示像素缩小与色彩转换**：
   - 监听 `BoundsProperty`、`StretchProperty` 与 `TopLevel.ScalingChanged`，将目标像素尺寸打包存入 `_targetPixelSize`；`ResolveOutputSize` 计算偶数对齐的缩小尺寸（只缩小不放大，带 16px 迟滞避免抖动）。
   - `EnsureScaler` 与 `ConvertAndPublishFrame` 使用 `sws_getCachedContext(..., SWS_BICUBIC)` + `sws_scale_frame(_swsContext, _rgbFrame, source)` 输出到 `_rgbFrame`（由 `av_frame_get_buffer(_rgbFrame, 32)` 分配），避免 .NET 11 下数组指针封送开销。

---

## 3. 帧节拍、双缓冲与 Skia 渲染

- **高精度帧节拍（`HighResolutionWaiter`）**：`PaceFrame` 使用 CsWin32 `CreateWaitableTimerEx(..., CREATE_WAITABLE_TIMER_HIGH_RESOLUTION)` 以单次最长 `50ms`、截止阈值 `0.5ms` 精确等待下一帧 PTS，不再使用 `Thread.Sleep(1)`/`Thread.Yield()` 空转；仅在计时器创建失败时回退 `Thread.Sleep`。
- **循环与 EOF 处理**：单个视频循环播放；到达 EOF 时发出 `MediaEnded` 并等待最多 `2000ms` 供宿主决定是否切换本地文件，随后在原文件上重播。
- **并发与后台切换**：
  - 双缓冲槽使用 `object[] _bufferGates`（`Monitor.TryEnter` / `lock`），播放替换由 `Lock _playbackGate` 串行化。
  - `QueuePlayback` / `ReplacePlayback` 将旧解码线程的 `Thread.Join()` 与原生清理移交后台工作线程，确保 UI 线程切换游戏零阻塞。
  - `Source` 清空或不可见时调用 `RequestPlaybackStop()`：先触发 `MediaClosing`，再经 `DispatcherTimer.RunOnce(..., CloseDelay)` 延迟真正停止解码与释放帧。
- **Skia 自绘与透明度**：`DrawFrame` 经 `ISkiaSharpApiLease` 读取 `lease.CurrentOpacity` 并应用到 `SKPaint` 的 Alpha 通道（否则 Avalonia `Opacity` 动画对自绘无效），以 `SKAlphaType.Opaque` 与线性采样绘制。
