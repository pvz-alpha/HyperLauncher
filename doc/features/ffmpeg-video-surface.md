# FfmpegVideoSurface

> 核对日期：2026-09-02。该控件只在 Windows x64 运行时使用 FFmpeg 原生库，媒体源和缓存失败都必须可回退。

## 概述

FfmpegVideoSurface 是自定义 Avalonia 控件，使用 FFmpeg.AutoGen 进行视频解码，将 BGRA 帧通过 Skia 绘制到界面。支持文件、HTTP URL 和内存源三种输入。

## 继承链

```
Control (Avalonia)
└── FfmpegVideoSurface : IDisposable
```
## 公开 API

### 属性

| 属性 | 类型 | 说明 |
|------|------|------|
| Source | string? | 视频源（文件路径、HTTP URL 或内存源键） |
| Stretch | Stretch | 缩放模式（UniformToFill 用于背景） |
| IsEnded | bool | 是否已播放到结尾 |

### 事件

| 事件 | 说明 |
|------|------|
| MediaOpening | 媒体即将打开 |
| MediaOpened | 媒体已打开 |
| FirstFramePresented | 首帧已渲染 |
| MediaEnded | 播放到结尾（循环前触发） |
| MediaFailed | 解码失败 |

### 方法

| 方法 | 说明 |
|------|------|
| Play() | 继续循环播放 |
| Reload() | 强制重新加载当前源（源切换时使用） |
| Dispose() | 释放资源 |

## 内部架构

### 静态成员

```csharp
// 内存源注册表
private static readonly Dictionary<string, byte[]> MemorySources;
private static readonly Lock MemorySourcesGate;

// 静态事件：内存源注册后通知实例 Reload
public static event EventHandler? MemorySourceRegistered;

// FFmpeg 库路径设置
private static readonly Lock LibraryPathGate;
private static int _libraryPathReady;
```
### 实例字段

```csharp
// FFmpeg 解码状态（仅解码线程访问）
private AVFormatContext* _formatContext;
private AVCodecContext* _codecContext;
private SwsContext* _swsContext;
private AVFrame* _frame, _rgbFrame;
private AVPacket* _packet;
private byte* _rgbBuffer;
private AVIOContext* _ioContext;       // 内存源 AVIO
private MemoryReadState? _memoryState; // 内存源状态

// 渲染缓冲（双缓冲）
private readonly Lock[] _bufferGates;
private readonly FrameBuffer[] _buffers;
private int _currentBuffer;

// 解码线程
private Thread? _decodeThread;
private CancellationTokenSource? _decodeCancellation;
private readonly ManualResetEventSlim _loopGate;  // 循环协调
```
### 双缓冲

两个 BGRA 帧缓冲，解码线程和渲染线程交替使用：

```
解码线程: 写入缓冲 1 → 设置 _currentBuffer = 1 → 通知 UI
渲染线程: 读取 _currentBuffer → Skia 绘制
解码线程: 写入缓冲 0 → 设置 _currentBuffer = 0 → 通知 UI
```
- Lock 保护每个缓冲，Monitor.TryEnter 非阻塞获取
- 解码线程跳过 _currentBuffer，写入另一个缓冲
- 渲染线程读取 _currentBuffer，持有锁

## 解码循环

```csharp
private void DecodeLoop(string source, int generation, CancellationToken ct)
{
    EnsureLibraryPath();           // 设置 ffmpeg.RootPath
    TryOpen(source, ...);          // 打开媒体源
    TryEnsureBuffers(width, height, stride);  // 分配双缓冲

    var stopwatch = Stopwatch.StartNew();
    while (!ct.IsCancellationRequested && generation == _mediaGeneration)
    {
        var readResult = av_read_frame(_formatContext, _packet);
        if (readResult == AVERROR_EOF)
        {
            IsEnded = true;
            _loopGate.Reset();
            RaiseOnUi(MediaEnded);

            // 等待上层决定（Play 或切换源）
            while (generation == _mediaGeneration && !ct.IsCancellationRequested
                   && !_loopGate.Wait(50)) { }

            if (generation != _mediaGeneration || ct.IsCancellationRequested) break;
            if (!SeekToStart()) break;

            stopwatch.Restart();
            continue;
        }

        // 发送包到解码器
        avcodec_send_packet(_codecContext, _packet);
        while (avcodec_receive_frame(_codecContext, _frame) >= 0)
        {
            PaceFrame(stopwatch, FramePtsSeconds(_frame->pts), ct);
            ConvertAndPublishFrame(width, height, stride, generation);
        }
        av_packet_unref(_packet);
    }
}
```
## 内存源

通过 RegisterMemorySource(url, byte[]) 注册，后续打开该 URL 时从内存读取：

```csharp
private static int MemoryRead(void* opaque, byte* buffer, int size)
{
    var state = (MemoryReadState)GCHandle.FromIntPtr((nint)opaque).Target!;
    var count = Math.Min(size, state.Data.Length - state.Position);
    Marshal.Copy(state.Data, state.Position, (nint)buffer, count);
    state.Position += count;
    return count > 0 ? count : AVERROR_EOF;
}

private static long MemorySeek(void* opaque, long offset, int whence)
{
    var state = (MemoryReadState)GCHandle.FromIntPtr((nint)opaque).Target!;
    // SEEK_SET / SEEK_CUR / SEEK_END / AVSEEK_SIZE
    ...
}
```
使用 avio_alloc_context + AVFMT_FLAG_CUSTOM_IO 创建自定义 I/O 上下文。

## 源切换

切换源时（远程 → 缓存）：

1. StopPlayback(preserveFrame: true) 保留上一帧渲染
2. 不触发 MediaOpening（避免 Opacity 归零）
3. 旧解码线程退出
4. 新解码线程打开新源，复用相同尺寸缓冲
5. 首帧就绪后原子切换

## 帧率控制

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
## 线程安全

- **解码线程**：FfmpegVideoSurfaceDecode（后台，IsBackground = true）
- **渲染线程**：Avalonia 渲染线程（ICustomDrawOperation）
- **UI 线程**：事件通知、MediaEnded → Play() 循环决策
- Lock 保护双缓冲
- ManualResetEventSlim 协调 EOF 循环决策
- Volatile.Read / Interlocked 保护共享状态

## 与主页 Popup 的边界

视频控件不处理下载、主题或弹窗。主页在游戏选择变化时先淡出旧视频，收到新源首帧后淡入；下载进度浮窗由
`GameHomeView` 单独管理，不叠加在解码线程回调中。这样视频帧刷新不会触发按钮模板重建，也不会让 Popup 生命周期依赖
FFmpeg 的事件顺序。
