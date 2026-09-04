# 媒体管线

> 核对日期：2026-09-02。媒体管线只负责主页实际使用的图片、视频和侧栏素材；游戏下载与热更新缓存是另一套生命周期。

## 概述

项目的动态壁纸功能使用 FFmpeg.AutoGen 进行视频解码。视频帧通过 sws_scale 转换为 BGRA 格式，再经 Avalonia Skia 绘制到界面。缓存和源切换有完整的生命周期管理。

## 技术栈

| 组件 | 用途 |
|------|------|
| FFmpeg.AutoGen 9.0.1 | FFmpeg 绑定（静态 DllImport） |
| avcodec-63 / avformat-63 / avutil-61 / swscale-10 | 原生 FFmpeg 库 |
| Avalonia.Skia | Skia 渲染 |
| MediaFileCache | 磁盘缓存 |
| FfmpegVideoSurface | 自定义控件 |

## FfmpegVideoSurface

### 架构

```
FfmpegVideoSurface (Avalonia Control)
├── 解码线程 (FfmpegVideoSurfaceDecode)
│   ├── avformat_open_input (打开文件/URL/内存)
│   ├── av_find_best_stream → avcodec (解码器)
│   ├── sws_scale (YUV → BGRA)
│   └── 循环: av_read_frame → avcodec_send_packet → avcodec_receive_frame
├── 双缓冲 (BGRA 帧)
│   ├── 缓冲 0 (解码/渲染交替)
│   └── 缓冲 1
├── Skia 渲染 (ICustomDrawOperation)
│   └── SKImage.FromPixels → SKCanvas.DrawImage
└── 事件
    ├── MediaOpening / MediaOpened
    ├── FirstFramePresented
    ├── MediaEnded
    └── MediaFailed
```
### 解码循环

```csharp
private void DecodeLoop(string source, int generation, CancellationToken ct)
{
    EnsureLibraryPath();  // 设置 ffmpeg.RootPath
    TryOpen(...);         // 打开媒体源
    TryEnsureBuffers();   // 分配双缓冲

    while (!ct.IsCancellationRequested)
    {
        av_read_frame → avcodec_send_packet → avcodec_receive_frame
        → sws_scale (转 BGRA)
        → ConvertAndPublishFrame (写入缓冲 + 通知 UI)
        → PaceFrame (帧率控制)
    }
}
```
### 循环处理

EOF 时先通知 UI 层（MediaEnded），等待上层决定是否继续循环：

```csharp
// 解码线程
IsEnded = true;
_loopGate.Reset();
RaiseOnUi(MediaEnded);

// 等待上层: Play() 或源切换
while (generation == _mediaGeneration && !_loopGate.Wait(50))
    ;

// 如果上层调了 Play() → 继续循环
// 如果上层切换了源 → 退出循环
```
上层（GameHomeViewModel）在 MediaEnded 时检查缓存是否就绪，决定切源还是继续。

### 源切换（远程 → 缓存）

当缓存下载完成，TryUseCachedVideoAtLoopBoundary() 切换源时：

1. 保留上一帧渲染（preserveFrame）
2. 不触发 MediaOpening（避免 Opacity 归零闪现静态背景）
3. 旧解码线程通过 CancellationToken + _mediaGeneration 退出
4. 新解码线程打开缓存文件，复用相同尺寸的缓冲
5. 首帧就绪后原子切换到新帧

### 内存源

清除缓存后，MediaFileCache.GetBytesAsync 下载远程视频到内存，RegisterMemorySource 注册。后续循环从内存读取，避免 HTTP seek 卡顿：

```csharp
// 自定义 AVIO 从 byte[] 读取
var io = avio_alloc_context(buffer, size, 0, opaque, MemoryRead, null, MemorySeek);
formatContext->pb = io;
formatContext->flags |= AVFMT_FLAG_CUSTOM_IO;
avformat_open_input(&formatContext, "", null, null);
```
内存源通过 MemorySourceRegistered 事件通知实例自动 Reload()。

## 媒体缓存

### MediaFileCache

- 图片和视频分别缓存到 Cache/Media/Images 和 Cache/Media/Videos
- URL SHA-256 作为文件身份
- 新鲜期 30 天，图片/视频软预算 256 MiB / 512 MiB
- 按显式更新时间维护 LRU 淘汰
- 下载使用同目录临时文件 + 原子替换

### 缓存策略

- 缓存实际渲染的媒体（主背景、热点、轮播、侧栏），不预下载未使用的字段
- 视频首次未命中时在线播放 + 后台缓存
- 缓存完成后在 MediaEnded 循环边界切换，不中途替换
- 过期媒体回退旧文件 + 后台合并刷新

### 清除缓存后的处理

清除缓存后，MediaFileCache.GetBytesAsync 下载远程视频到内存，注册到 FfmpegVideoSurface.MemorySources。下载完成前有一小段远程播放，完成后自动切到内存源，避免 HTTP seek 循环卡顿。下次启动时重新下载磁盘缓存。

## 帧率控制

PaceFrame 使用 PTS（Presentation Time Stamp）和 Stopwatch 控制帧率：

```csharp
private void PaceFrame(Stopwatch sw, double targetSeconds, CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        var delta = targetSeconds - sw.Elapsed.TotalSeconds;
        if (delta <= 0) return;
        if (delta > 0.004) Thread.Sleep(1);
        else Thread.Yield();
    }
}
```
## 主题和页面切换

媒体资源不携带主题色。游戏切换时由 `GameHomeViewModel` 先提交目标身份、清除旧游戏的内容列表，再并行读取媒体；
`GameHomeView` 保留旧背景直到目标帧就绪。按钮和公告等 UI 画刷由 `GameTheme` 独立解析，避免把背景缓存或远程内容
当成颜色配置来源。

## 线程模型

- **解码线程**：FfmpegVideoSurfaceDecode（后台线程，IsBackground = true）
- **渲染线程**：Avalonia 渲染线程（通过 ICustomDrawOperation）
- **UI 线程**：事件通知、MediaEnded → Play() 循环决策
- **同步**：Lock 类型锁保护双缓冲，ManualResetEventSlim 协调 EOF 循环决策
