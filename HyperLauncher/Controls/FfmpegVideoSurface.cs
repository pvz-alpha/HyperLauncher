using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using FFmpeg.AutoGen;
using SkiaSharp;

namespace HyperLauncher.Controls;

/// <summary>
/// 使用 FFmpeg.AutoGen 解码视频帧，转换为 BGRA 后交给 Avalonia 的 Skia 视觉树绘制。
/// 使用 FFmpeg.AutoGen 作为视频解码后端。
/// 解码循环运行在自有线程中，EOF 时在同一个线程内 seek 回开头继续循环，
/// 不重建线程，因此循环边界无卡顿、退出时线程能快速结束。
/// </summary>
public sealed unsafe class FfmpegVideoSurface : Control, IDisposable
{
    private const int BufferCount = 2;
    private const int MaxVideoDimension = 8192;
    private static readonly TimeSpan DefaultCloseDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// 撤源后保留帧、延迟停解码的时长，需覆盖上层淡出。<see cref="MediaClosing"/> 处理器可按退场原因调整，
    /// 停播计时在事件返回后才按此值安排。
    /// </summary>
    public TimeSpan CloseDelay { get; set; } = DefaultCloseDelay;

    private static readonly Lock LibraryPathGate = new();
    private static int _libraryPathReady;

    // 内存视频源注册表：远程 URL → 视频字节。
    // 用于清除缓存后本次会话内继续从内存循环播放，避免远程 HTTP seek 卡顿。
    private static readonly Dictionary<string, byte[]> MemorySources = [];
    private static readonly Lock MemorySourcesGate = new();
    private static readonly avio_alloc_context_read_packet MemoryReadCallback = MemoryRead;
    private static readonly avio_alloc_context_seek MemorySeekCallback = MemorySeek;
    private static readonly AVIOInterruptCB_callback FormatInterruptCallback = InterruptFormatIo;

    private sealed class MemoryReadState
    {
        public required byte[] Data;
        public int Position;
        public GCHandle Handle;
    }

    private sealed class FormatInterruptState
    {
        public required FfmpegVideoSurface Owner;
        public required CancellationToken CancellationToken;
        public required int Generation;
    }

    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<FfmpegVideoSurface, string?>(nameof(Source));

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<FfmpegVideoSurface, Stretch>(nameof(Stretch), Stretch.Uniform);

    private readonly object[] _bufferGates = [new(), new()];
    private readonly FrameBuffer[] _buffers = [new(), new()];
    private readonly Lock _playbackGate = new();

    // FFmpeg 解码状态（仅解码线程访问）。
    private AVFormatContext* _formatContext;
    private AVCodecContext* _codecContext;
    private SwsContext* _swsContext;
    private AVFrame* _frame;
    private AVFrame* _rgbFrame;
    private AVFrame* _transferFrame;
    private AVPacket* _packet;
    private AVBufferRef* _hwDeviceContext;
    private AVIOContext* _ioContext;
    private MemoryReadState? _memoryState;
    private GCHandle _formatInterruptHandle;
    private int _videoStreamIndex = -1;
    private int _nativeWidth;
    private int _nativeHeight;
    // 当前帧缓冲尺寸（缩放后的输出尺寸），仅解码线程写入。
    private int _width;
    private int _height;
    private int _stride;
    private AVRational _timeBase;
    private double _frameRate;

    // 硬件解码在本进程首次失败后不再尝试，避免每次切源都重复创建失败的设备。
    private static int _hardwareDecodeBroken;

    // UI 线程写入、解码线程读取的目标像素尺寸，打包为 (宽 << 32 | 高) 保证原子读写；0 表示尚未布局。
    private long _targetPixelSize;
    private int _targetStretch = (int)Stretch.Uniform;

    private Thread? _decodeThread;
    private CancellationTokenSource? _decodeCancellation;
    private readonly ManualResetEventSlim _loopGate = new(false);

    private string? _openedSource;
    private IDisposable? _pendingClose;
    private int _closeGeneration;
    private int _attached;
    private int _currentBuffer = -1;
    private int _firstFrameGeneration = -1;
    private int _mediaGeneration;
    private int _endedGeneration = -1;
    private bool _requestedPreserveFrame;
    private bool _isClosing;
    private bool _disposed;
    private TopLevel? _topLevel;

    public FfmpegVideoSurface()
    {
        ClipToBounds = true;
    }

    public event EventHandler? MediaOpening;

    public event EventHandler? MediaOpened;

    public event EventHandler? FirstFramePresented;

    public event EventHandler? MediaClosing;

    public event EventHandler? MediaEnded;

    public event EventHandler? MediaFailed;

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public bool IsEnded =>
        Volatile.Read(ref _endedGeneration) == Volatile.Read(ref _mediaGeneration);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Interlocked.Exchange(ref _attached, 1);

        if (_disposed) return;

        MemorySourceRegistered += OnMemorySourceRegistered;
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.ScalingChanged += OnScalingChanged;
        UpdateTargetPixelSize();

        if (IsVisible && !string.IsNullOrWhiteSpace(Source))
            StartSource(Source);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Interlocked.Exchange(ref _attached, 0);
        MemorySourceRegistered -= OnMemorySourceRegistered;
        if (_topLevel is not null) _topLevel.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
        StopPlayback();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateTargetPixelSize();

    /// <summary>
    /// 记录控件实际像素尺寸，解码线程据此把帧直接缩放到显示所需大小；
    /// 背景视频源分辨率远高于窗口，全分辨率转换、复制和上传纹理都是浪费。
    /// </summary>
    private void UpdateTargetPixelSize()
    {
        var scaling = _topLevel?.RenderScaling ?? 1;
        var width = (long)Math.Ceiling(Bounds.Width * scaling);
        var height = (long)Math.Ceiling(Bounds.Height * scaling);
        Volatile.Write(ref _targetStretch, (int)Stretch);
        Interlocked.Exchange(
            ref _targetPixelSize,
            width > 0 && height > 0 ? (width << 32) | (height & 0xFFFFFFFF) : 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            var source = change.GetNewValue<string?>();
            if (Volatile.Read(ref _attached) != 0)
                StartSource(source);
        }
        else if (change.Property == IsVisibleProperty)
        {
            if (!change.GetNewValue<bool>())
                RequestPlaybackStop();
            else if (Volatile.Read(ref _attached) != 0 && !string.IsNullOrWhiteSpace(Source))
                StartSource(Source);
        }
        else if (change.Property == StretchProperty)
        {
            UpdateTargetPixelSize();
            InvalidateVisual();
        }
        else if (change.Property == BoundsProperty)
        {
            UpdateTargetPixelSize();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var index = Volatile.Read(ref _currentBuffer);
        if ((uint)index >= BufferCount || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        context.Custom(new FrameDrawOperation(this, index, Bounds, Stretch));
    }

    /// <summary>
    /// 解码循环本身会在 EOF 时继续循环，
    /// 因此这里只需重置 Ended 标记。
    /// </summary>
    public void Play()
    {
        Volatile.Write(ref _endedGeneration, -1);
        Volatile.Write(ref _firstFrameGeneration, Volatile.Read(ref _mediaGeneration));
        _loopGate.Set();
    }

    /// <summary>
    /// 强制重新打开当前源。清除缓存后内存源就绪时调用，让播放器改从内存读取。
    /// </summary>
    public void Reload()
    {
        if (_disposed || Volatile.Read(ref _attached) == 0) return;
        var source = Source;
        if (string.IsNullOrWhiteSpace(source)) return;
        StartSource(source, force: true);
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        Interlocked.Exchange(ref _attached, 0);
        StopPlayback();
        GC.SuppressFinalize(this);
    }

    private void StartSource(string? source, bool force = false)
    {
        if (_disposed || Volatile.Read(ref _attached) == 0) return;

        if (string.IsNullOrWhiteSpace(source))
        {
            RequestPlaybackStop();
            return;
        }

        CancelPendingClose();

        if (!force &&
            IsSourceActive(source))
        {
            Play();
            return;
        }

        // 若当前仍有可渲染帧，说明是源切换（远程→缓存），保留旧帧且不触发
        // MediaOpening（否则上层会把 Opacity 置 0，闪现静态背景）。
        var hadFrame = Volatile.Read(ref _currentBuffer) >= 0;
        if (!hadFrame)
            MediaOpening?.Invoke(this, EventArgs.Empty);

        QueuePlayback(source, preserveFrame: hadFrame, force);
    }

    private void QueuePlayback(string? source, bool preserveFrame, bool force = false)
    {
        lock (_playbackGate)
        {
            var sameRequest = string.Equals(_openedSource, source, StringComparison.Ordinal);
            var needsStrongerCleanup = source is null &&
                                       _requestedPreserveFrame &&
                                       !preserveFrame;

            if (!force && sameRequest && !needsStrongerCleanup &&
                (source is null || _decodeThread is { IsAlive: true }))
            {
                if (source is null && !preserveFrame)
                    ClearFrame();
                return;
            }

            var predecessor = _decodeThread;
            var predecessorCancellation = _decodeCancellation;
            var generation = Interlocked.Increment(ref _mediaGeneration);

            predecessorCancellation?.Cancel();
            _loopGate.Set();

            var cancellation = new CancellationTokenSource();

            _requestedPreserveFrame = preserveFrame;
            _openedSource = source;
            _decodeCancellation = cancellation;
            Volatile.Write(ref _endedGeneration, -1);
            Volatile.Write(ref _firstFrameGeneration, source is null ? -1 : generation);

            // 原生缓冲仍由后台交接线程安全释放，可见帧只在退场结束后撤下。
            if (!preserveFrame)
                ClearFrame();

            var worker = new Thread(() => ReplacePlayback(
                source,
                preserveFrame,
                generation,
                predecessor,
                predecessorCancellation,
                cancellation.Token))
            {
                IsBackground = true,
                Name = "FfmpegVideoSurfaceDecode",
            };
            _decodeThread = worker;

            // 在线程发布给后续请求前启动，避免新请求观察到尚未启动的前驱线程。
            worker.Start();
        }
    }

    private void ReplacePlayback(
        string? source,
        bool preserveFrame,
        int generation,
        Thread? predecessor,
        CancellationTokenSource? predecessorCancellation,
        CancellationToken cancellationToken)
    {
        try
        {
            if (predecessor is { IsAlive: true } && predecessor != Thread.CurrentThread)
                predecessor.Join();
        }
        finally
        {
            predecessorCancellation?.Dispose();
        }

        if (cancellationToken.IsCancellationRequested ||
            generation != Volatile.Read(ref _mediaGeneration))
        {
            return;
        }

        ReleaseDecodeResources();
        if (!preserveFrame)
            ReleaseBuffers();

        if (source is not null)
            DecodeLoop(source, generation, cancellationToken);
    }

    private void OnMemorySourceRegistered(object? sender, EventArgs e)
    {
        var source = Source;
        if (string.IsNullOrWhiteSpace(source)) return;
        if (TryGetMemorySource(source, out _))
            Reload();
    }

    private void StopPlayback(bool preserveFrame = false)
    {
        CancelPendingClose();

        // 解码线程和原生资源按请求顺序在后台交接，UI 线程不等待网络读取或解码退出。
        QueuePlayback(null, preserveFrame);
    }

    private void RequestPlaybackStop()
    {
        if (_disposed || Volatile.Read(ref _attached) == 0)
        {
            StopPlayback();
            return;
        }

        if (_isClosing || IsStopRequested()) return;

        if (Volatile.Read(ref _currentBuffer) < 0)
        {
            StopPlayback();
            return;
        }

        _isClosing = true;
        var generation = Interlocked.Increment(ref _closeGeneration);
        MediaClosing?.Invoke(this, EventArgs.Empty);

        // 事件处理器可能同步恢复或切换视频源，此时不再安排旧请求的停播。
        if (!_isClosing || generation != Volatile.Read(ref _closeGeneration)) return;

        _pendingClose = DispatcherTimer.RunOnce(() =>
        {
            _pendingClose = null;
            if (!_isClosing || generation != Volatile.Read(ref _closeGeneration)) return;

            _isClosing = false;
            StopPlayback();
        }, CloseDelay);
    }

    private void CancelPendingClose()
    {
        Interlocked.Increment(ref _closeGeneration);
        _isClosing = false;
        _pendingClose?.Dispose();
        _pendingClose = null;
    }

    private bool IsSourceActive(string source)
    {
        lock (_playbackGate)
        {
            return string.Equals(source, _openedSource, StringComparison.Ordinal) &&
                   _decodeThread is { IsAlive: true };
        }
    }

    private bool IsStopRequested()
    {
        lock (_playbackGate)
            return _openedSource is null;
    }

    private void ClearFrame()
    {
        Volatile.Write(ref _currentBuffer, -1);
        InvalidateVisualOnUi();
    }

    /// <summary>
    /// 注册内存视频源。键为远程 URL，值为视频文件字节。
    /// 清除缓存后，后续打开该远程 URL 时优先从内存读取。
    /// </summary>
    public static event EventHandler? MemorySourceRegistered;

    public static void RegisterMemorySource(string key, byte[] data)
    {
        if (string.IsNullOrWhiteSpace(key) || data.Length == 0) return;

        lock (MemorySourcesGate)
            MemorySources[key] = data;

        // 注册可能来自后台线程，而事件处理器会触达 Avalonia 控件，
        // 统一切回 UI 线程触发，避免跨线程访问异常。
        Dispatcher.UIThread.Post(() => MemorySourceRegistered?.Invoke(null, EventArgs.Empty));
    }

    private static bool TryGetMemorySource(string key, out byte[] data)
    {
        lock (MemorySourcesGate)
            return MemorySources.TryGetValue(key, out data!);
    }

    private static unsafe int MemoryRead(void* opaque, byte* buffer, int bufferSize)
    {
        var state = (MemoryReadState)GCHandle.FromIntPtr((nint)opaque).Target!;
        var remaining = state.Data.Length - state.Position;
        if (remaining <= 0) return ffmpeg.AVERROR_EOF;

        var count = Math.Min(bufferSize, remaining);
        Marshal.Copy(state.Data, state.Position, (nint)buffer, count);
        state.Position += count;
        return count;
    }

    private static unsafe long MemorySeek(void* opaque, long offset, int whence)
    {
        var state = (MemoryReadState)GCHandle.FromIntPtr((nint)opaque).Target!;
        long position = whence switch
        {
            0 => offset,                         // SEEK_SET
            1 => state.Position + offset,        // SEEK_CUR
            2 => state.Data.Length + offset,     // SEEK_END
            ffmpeg.AVSEEK_SIZE => state.Data.Length,
            _ => -1,
        };

        if (whence == ffmpeg.AVSEEK_SIZE) return position;
        if (position < 0 || position > state.Data.Length) return -1;

        state.Position = (int)position;
        return position;
    }

    private static void EnsureLibraryPath()
    {
        if (Volatile.Read(ref _libraryPathReady) != 0) return;

        lock (LibraryPathGate)
        {
            if (_libraryPathReady != 0) return;
            // 原生 FFmpeg 库按 .NET 运行时约定输出到 runtimes\win-x64\native。
            // 网络库不再需要显式 avformat_network_init，FFmpeg 会按需自动初始化。
            ffmpeg.RootPath = Path.Combine(
                AppContext.BaseDirectory, "runtimes", "win-x64", "native");
            Interlocked.Exchange(ref _libraryPathReady, 1);
        }
    }

    private void DecodeLoop(string source, int generation, CancellationToken cancellationToken)
    {
        using var waiter = new HighResolutionWaiter();
        try
        {
            EnsureLibraryPath();

            // 打开失败多半是网络或文件问题，不能据此判定硬件不可用；硬件初始化失败由 SetupDecoder 内部回退。
            var allowHardware = Volatile.Read(ref _hardwareDecodeBroken) == 0;
            if (!TryOpen(source, generation, allowHardware, cancellationToken))
            {
                RaiseMediaFailedOnUi(generation);
                return;
            }

            // 在解码线程同步分配帧缓冲，避免首帧解码时缓冲尚未就绪。
            var (width, height) = ResolveOutputSize();
            if (!TryEnsureBuffers(width, height, Align32(checked(width * 4))))
            {
                RaiseMediaFailedOnUi(generation);
                return;
            }

            // 在 UI 线程触发 MediaOpened。
            var generationAtOpen = generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generationAtOpen != Volatile.Read(ref _mediaGeneration)) return;
                MediaOpened?.Invoke(this, EventArgs.Empty);
            }, DispatcherPriority.Background);

            var stopwatch = Stopwatch.StartNew();
            var lastPtsSeconds = 0.0;

            while (!cancellationToken.IsCancellationRequested &&
                   generation == Volatile.Read(ref _mediaGeneration))
            {
                var readResult = ffmpeg.av_read_frame(_formatContext, _packet);
                if (readResult < 0)
                {
                    if (cancellationToken.IsCancellationRequested ||
                        generation != Volatile.Read(ref _mediaGeneration))
                    {
                        break;
                    }

                    // EOF 或读取错误。EOF 时在同一个线程内 seek 回开头继续循环。
                    if (readResult == ffmpeg.AVERROR_EOF)
                    {
                        Volatile.Write(ref _endedGeneration, generation);
                        _loopGate.Reset();
                        RaiseMediaEndedOnUi(generation);

                        // 等待上层决定：切换源（generation 变化）则退出，
                        // Play() 则继续循环。避免在缓存已就绪时做无谓的远程 HTTP seek。
                        var waitDeadline = Environment.TickCount64 + 2000;
                        while (generation == Volatile.Read(ref _mediaGeneration) &&
                               !cancellationToken.IsCancellationRequested &&
                               !_loopGate.Wait(50, CancellationToken.None) &&
                               Environment.TickCount64 < waitDeadline)
                        {
                        }

                        if (cancellationToken.IsCancellationRequested ||
                            generation != Volatile.Read(ref _mediaGeneration))
                        {
                            break;
                        }

                        if (!SeekToStart())
                        {
                            RaiseMediaFailedOnUi(generation);
                            break;
                        }

                        stopwatch.Restart();
                        lastPtsSeconds = 0.0;
                        continue;
                    }

                    if (readResult != ffmpeg.AVERROR_EOF)
                        RaiseMediaFailedOnUi(generation);
                    break;
                }

                var hardwareFailed = false;
                try
                {
                    if (_packet->stream_index != _videoStreamIndex)
                        continue;

                    ffmpeg.avcodec_send_packet(_codecContext, _packet);
                    while (ffmpeg.avcodec_receive_frame(_codecContext, _frame) >= 0)
                    {
                        if (cancellationToken.IsCancellationRequested) return;

                        var framePtsSeconds = FramePtsSeconds(_frame->pts);
                        if (framePtsSeconds >= 0)
                        {
                            PaceFrame(waiter, stopwatch, framePtsSeconds, cancellationToken);
                            lastPtsSeconds = framePtsSeconds;
                        }

                        if (!ConvertAndPublishFrame(generation))
                        {
                            hardwareFailed = _hwDeviceContext != null;
                            ffmpeg.av_frame_unref(_frame);
                            if (hardwareFailed) break;
                        }
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(_packet);
                }

                // 个别驱动能创建设备却无法回读表面；当前帧保持显示，从头改用软件解码。
                if (hardwareFailed)
                {
                    if (!ReopenInSoftware(source, generation, cancellationToken))
                    {
                        RaiseMediaFailedOnUi(generation);
                        break;
                    }

                    stopwatch.Restart();
                    lastPtsSeconds = 0.0;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ffmpeg] 解码失败: {ex.GetType().Name}: {ex.Message}");
            RaiseMediaFailedOnUi(generation);
        }
        finally
        {
            // 解码线程是当前代次原生资源的唯一所有者；退出后立即释放，
            // 后续切源线程仍会再次执行幂等清理以覆盖打开失败路径。
            ReleaseDecodeResources();
        }
    }

    private bool ReopenInSoftware(string source, int generation, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _hardwareDecodeBroken, 1);
        Trace.WriteLine("[ffmpeg] 硬件解码不可用，改用软件解码。");

        // 帧缓冲保持不动，新解码器首帧到达前继续显示最后一帧。
        ReleaseDecodeResources();
        return !cancellationToken.IsCancellationRequested &&
               generation == Volatile.Read(ref _mediaGeneration) &&
               TryOpen(source, generation, allowHardware: false, cancellationToken);
    }

    private bool TryOpen(
        string source,
        int generation,
        bool allowHardware,
        CancellationToken cancellationToken)
    {
        // 清除缓存后，远程 URL 可能在内存中有对应视频字节，优先从内存读取。
        if (TryGetMemorySource(source, out var memoryData))
            return TryOpenMemory(memoryData, generation, allowHardware, cancellationToken);

        var url = source;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile)
            url = uri.LocalPath;

        var formatContext = ffmpeg.avformat_alloc_context();
        if (formatContext == null)
            return false;

        ConfigureFormatInterrupt(formatContext, generation, cancellationToken);
        var openedContext = formatContext;
        var openResult = ffmpeg.avformat_open_input(&openedContext, url, null, null);
        _formatContext = openedContext;
        if (openResult < 0)
            return false;

        return SetupDecoder(allowHardware);
    }

    private bool TryOpenMemory(
        byte[] data,
        int generation,
        bool allowHardware,
        CancellationToken cancellationToken)
    {
        var state = new MemoryReadState { Data = data };
        state.Handle = GCHandle.Alloc(state);
        _memoryState = state;

        var ioBuffer = (byte*)ffmpeg.av_malloc(32 * 1024);
        if (ioBuffer == null)
        {
            state.Handle.Free();
            _memoryState = null;
            return false;
        }

        var ioContext = ffmpeg.avio_alloc_context(
            ioBuffer,
            32 * 1024,
            0,
            (void*)GCHandle.ToIntPtr(state.Handle),
            MemoryReadCallback,
            null,
            MemorySeekCallback);

        if (ioContext == null)
        {
            ffmpeg.av_free(ioBuffer);
            state.Handle.Free();
            _memoryState = null;
            return false;
        }

        _ioContext = ioContext;

        var formatContext = ffmpeg.avformat_alloc_context();
        if (formatContext == null)
            return false;

        ConfigureFormatInterrupt(formatContext, generation, cancellationToken);
        formatContext->pb = ioContext;
        // 标记自定义 IO，avformat_close_input 不会释放 pb，由我们单独 avio_context_free。
        formatContext->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        var openedContext = formatContext;
        var openResult = ffmpeg.avformat_open_input(&openedContext, "", null, null);
        _formatContext = openedContext;

        if (openResult < 0)
            return false;

        return SetupDecoder(allowHardware);
    }

    private void ConfigureFormatInterrupt(
        AVFormatContext* formatContext,
        int generation,
        CancellationToken cancellationToken)
    {
        var state = new FormatInterruptState
        {
            Owner = this,
            CancellationToken = cancellationToken,
            Generation = generation,
        };
        _formatInterruptHandle = GCHandle.Alloc(state);
        formatContext->interrupt_callback = new AVIOInterruptCB
        {
            callback = FormatInterruptCallback,
            opaque = (void*)GCHandle.ToIntPtr(_formatInterruptHandle),
        };
    }

    private static int InterruptFormatIo(void* opaque)
    {
        if (opaque == null) return 1;

        try
        {
            var handle = GCHandle.FromIntPtr((nint)opaque);
            if (handle.Target is not FormatInterruptState state) return 1;

            return state.CancellationToken.IsCancellationRequested ||
                   state.Generation != Volatile.Read(ref state.Owner._mediaGeneration)
                ? 1
                : 0;
        }
        catch
        {
            // 异常不能越过原生回调边界。
            return 1;
        }
    }

    private bool SetupDecoder(bool allowHardware)
    {
        if (ffmpeg.avformat_find_stream_info(_formatContext, null) < 0)
            return false;

        var streamIndex = ffmpeg.av_find_best_stream(
            _formatContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
        if (streamIndex < 0)
            return false;

        _videoStreamIndex = streamIndex;
        var stream = _formatContext->streams[streamIndex];
        var codecParams = stream->codecpar;
        var codec = ffmpeg.avcodec_find_decoder(codecParams->codec_id);
        if (codec == null)
            return false;

        if (!OpenCodec(codec, codecParams, allowHardware) &&
            !(_hwDeviceContext != null && RetryCodecInSoftware(codec, codecParams)))
        {
            return false;
        }

        var width = _codecContext->width;
        var height = _codecContext->height;
        if (width <= 0 || height <= 0 || width > MaxVideoDimension || height > MaxVideoDimension)
            return false;

        _nativeWidth = width;
        _nativeHeight = height;
        _timeBase = stream->time_base;
        _frameRate = codecParams->framerate.num > 0 && codecParams->framerate.den > 0
            ? codecParams->framerate.num / (double)codecParams->framerate.den
            : 30.0;

        _frame = ffmpeg.av_frame_alloc();
        _rgbFrame = ffmpeg.av_frame_alloc();
        _transferFrame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();

        // 输出缓冲与缩放上下文在首帧按实际像素格式和显示尺寸懒创建：硬件解码回读后的格式
        // （通常 NV12）在打开时并不知道，显示尺寸也可能随 DPI 变化。
        return _frame != null && _rgbFrame != null && _transferFrame != null && _packet != null;
    }

    private bool OpenCodec(AVCodec* codec, AVCodecParameters* codecParams, bool allowHardware)
    {
        var codecContext = ffmpeg.avcodec_alloc_context3(codec);
        if (codecContext == null)
            return false;

        _codecContext = codecContext;

        if (ffmpeg.avcodec_parameters_to_context(_codecContext, codecParams) < 0)
            return false;

        var hardware = allowHardware && TryAttachHardwareDevice(codec);

        // 硬件解码由 GPU 完成，帧级多线程只会多占内存；软件解码 4 线程已足够背景视频的帧率，
        // 不再按核心数开满线程，每个帧线程都会额外持有整套参考帧。
        codecContext->thread_count = hardware ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

        return ffmpeg.avcodec_open2(_codecContext, codec, null) >= 0;
    }

    private bool RetryCodecInSoftware(AVCodec* codec, AVCodecParameters* codecParams)
    {
        Interlocked.Exchange(ref _hardwareDecodeBroken, 1);
        Trace.WriteLine("[ffmpeg] 硬件解码器打开失败，改用软件解码。");
        ReleaseCodec();
        return OpenCodec(codec, codecParams, allowHardware: false);
    }

    /// <summary>
    /// 为解码器挂接 D3D11VA 设备。挂接后默认 get_format 会优先选择硬件表面，
    /// 驱动不支持当前配置时 FFmpeg 也会自行回落到软件像素格式。
    /// </summary>
    private bool TryAttachHardwareDevice(AVCodec* codec)
    {
        var supported = false;
        for (var i = 0; ; i++)
        {
            var config = ffmpeg.avcodec_get_hw_config(codec, i);
            if (config == null) break;
            if (config->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA &&
                (config->methods & (int)AvCodecHwConfigMethod.AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0)
            {
                supported = true;
                break;
            }
        }

        if (!supported) return false;

        AVBufferRef* device = null;
        if (ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) < 0 ||
            device == null)
        {
            Interlocked.Exchange(ref _hardwareDecodeBroken, 1);
            return false;
        }

        _hwDeviceContext = device;
        _codecContext->hw_device_ctx = ffmpeg.av_buffer_ref(device);
        return _codecContext->hw_device_ctx != null;
    }

    /// <summary>按显示像素尺寸和拉伸方式计算输出尺寸，只缩小不放大，并保留当前缓冲以避免抖动重建。</summary>
    private (int Width, int Height) ResolveOutputSize()
    {
        var nativeWidth = _nativeWidth;
        var nativeHeight = _nativeHeight;
        var packed = Interlocked.Read(ref _targetPixelSize);
        var targetWidth = (int)(packed >> 32);
        var targetHeight = (int)(packed & 0xFFFFFFFF);

        if (targetWidth <= 0 || targetHeight <= 0)
            return _width > 0 && _height > 0 ? (_width, _height) : (nativeWidth, nativeHeight);

        var scaleX = targetWidth / (double)nativeWidth;
        var scaleY = targetHeight / (double)nativeHeight;
        var scale = (Stretch)Volatile.Read(ref _targetStretch) switch
        {
            Stretch.Uniform => Math.Min(scaleX, scaleY),
            Stretch.None => 1,
            // Fill 两轴都要覆盖，UniformToFill 取较大比例；两者都按较大边保证清晰度。
            _ => Math.Max(scaleX, scaleY),
        };
        scale = Math.Min(1, scale);

        var width = Math.Max(2, (int)Math.Ceiling(nativeWidth * scale) & ~1);
        var height = Math.Max(2, (int)Math.Ceiling(nativeHeight * scale) & ~1);

        // 当前缓冲已足够大且差距很小时继续使用，避免布局微调导致重建缓冲和闪帧。
        if (_width >= width && _height >= height &&
            _width - width <= 16 && _height - height <= 16)
        {
            return (_width, _height);
        }

        return (width, height);
    }

    private bool EnsureScaler(AVFrame* source, int width, int height)
    {
        if (_rgbFrame->width != width || _rgbFrame->height != height ||
            _rgbFrame->format != (int)AVPixelFormat.AV_PIX_FMT_BGRA || _rgbFrame->data[0] == null)
        {
            ffmpeg.av_frame_unref(_rgbFrame);
            _rgbFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
            _rgbFrame->width = width;
            _rgbFrame->height = height;
            if (ffmpeg.av_frame_get_buffer(_rgbFrame, 32) < 0)
                return false;
        }

        // 缓存上下文仅在源格式、源尺寸或目标尺寸变化时重建；缩小时双线性插值足以满足背景画面。
        _swsContext = ffmpeg.sws_getCachedContext(
            _swsContext,
            source->width, source->height, (AVPixelFormat)source->format,
            width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_BILINEAR, null, null, null);
        return _swsContext != null;
    }

    private bool SeekToStart()
    {
        if (_formatContext == null) return false;

        ffmpeg.av_seek_frame(_formatContext, _videoStreamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (_codecContext != null)
            ffmpeg.avcodec_flush_buffers(_codecContext);
        return true;
    }

    private double FramePtsSeconds(long pts)
    {
        if (pts == ffmpeg.AV_NOPTS_VALUE) return -1;
        if (_timeBase.den <= 0) return -1;
        return pts * _timeBase.num / (double)_timeBase.den;
    }

    /// <summary>转换并发布一帧；返回 false 只表示硬件表面回读失败，需要上层改用软件解码。</summary>
    private bool ConvertAndPublishFrame(int generation)
    {
        if (generation != Volatile.Read(ref _mediaGeneration)) return true;

        var source = _frame;
        if (_frame->hw_frames_ctx != null)
        {
            // D3D11 表面需先回读为系统内存帧（通常 NV12，比 BGRA 小一半多），再做缩放和格式转换。
            ffmpeg.av_frame_unref(_transferFrame);
            if (ffmpeg.av_hwframe_transfer_data(_transferFrame, _frame, 0) < 0)
                return false;
            source = _transferFrame;
        }

        var (width, height) = ResolveOutputSize();
        var stride = Align32(checked(width * 4));
        if (!TryEnsureBuffers(width, height, stride) || !EnsureScaler(source, width, height))
            return true;

        // 不使用 sws_scale 的 byte*[]/int[] 重载：FFmpeg.AutoGen 在 .NET 11
        // 下会经过数组封送，原生端可能收到损坏的平面指针并在 swscale 中崩溃。
        // AVFrame 版本直接传递原生结构，避免该封送路径。
        if (ffmpeg.sws_scale_frame(_swsContext, _rgbFrame, source) < 0)
            return true;

        PublishFrame(width, height, stride, generation);
        return true;
    }

    private void PublishFrame(int width, int height, int stride, int generation)
    {
        var rgbStride = _rgbFrame->linesize[0];

        var current = Volatile.Read(ref _currentBuffer);
        var target = -1;
        for (var i = 0; i < BufferCount; i++)
        {
            if (i == current) continue;
            if (Monitor.TryEnter(_bufferGates[i]))
            {
                target = i;
                break;
            }
        }

        if (target < 0) return;

        try
        {
            if (generation != Volatile.Read(ref _mediaGeneration)) return;

            var buffer = _buffers[target];
            if (buffer.Pointer == IntPtr.Zero ||
                buffer.Width != width ||
                buffer.Height != height ||
                buffer.Stride != stride)
            {
                return;
            }

            CopyBgra(_rgbFrame->data[0], rgbStride, (byte*)buffer.Pointer, stride, width, height);
            if (generation != Volatile.Read(ref _mediaGeneration)) return;

            Interlocked.Exchange(ref _currentBuffer, target);

            if (Interlocked.CompareExchange(ref _firstFrameGeneration, -1, generation) == generation)
            {
                var generationAtFrame = generation;
                Dispatcher.UIThread.Post(() =>
                {
                    if (generationAtFrame == Volatile.Read(ref _mediaGeneration))
                        FirstFramePresented?.Invoke(this, EventArgs.Empty);
                }, DispatcherPriority.Render);
            }
        }
        finally
        {
            Monitor.Exit(_bufferGates[target]);
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (generation == Volatile.Read(ref _mediaGeneration))
                InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private static void CopyBgra(byte* source, int sourceStride, byte* destination, int destinationStride, int width, int height)
    {
        var rowBytes = checked(width * 4);
        for (var y = 0; y < height; y++)
        {
            NativeMemory.Copy(
                source + (nint)(y * sourceStride),
                destination + (nint)(y * destinationStride),
                (nuint)rowBytes);
        }
    }

    private static void PaceFrame(
        HighResolutionWaiter waiter,
        Stopwatch stopwatch,
        double targetSeconds,
        CancellationToken cancellationToken)
    {
        // 分段等待让取消和切源最多延迟 50ms 生效；剩余不足 0.5ms 时直接放行，不为亚毫秒误差空转。
        while (!cancellationToken.IsCancellationRequested)
        {
            var delta = targetSeconds - stopwatch.Elapsed.TotalSeconds;
            if (delta <= 0.0005) return;

            waiter.Wait(TimeSpan.FromSeconds(Math.Min(delta, 0.05)));
        }
    }

    private bool TryEnsureBuffers(int width, int height, int stride)
    {
        if (_buffers[0].Pointer != IntPtr.Zero &&
            _buffers[0].Width == width &&
            _buffers[0].Height == height &&
            _buffers[0].Stride == stride)
        {
            return true;
        }

        ReleaseBuffers();

        var bytes = checked((nuint)stride * (nuint)height);
        for (var i = 0; i < BufferCount; i++)
        {
            var pointer = (nint)NativeMemory.AlignedAlloc(bytes, 32);
            if (pointer == IntPtr.Zero)
            {
                ReleaseBuffers();
                return false;
            }

            _buffers[i] = new FrameBuffer(width, height, stride, pointer);
        }

        _width = width;
        _height = height;
        _stride = stride;
        Volatile.Write(ref _currentBuffer, -1);
        return true;
    }

    private void ReleaseBuffers()
    {
        for (var i = 0; i < BufferCount; i++)
        {
            lock (_bufferGates[i])
            {
                var pointer = _buffers[i].Pointer;
                if (pointer != IntPtr.Zero)
                    NativeMemory.AlignedFree((void*)pointer);
                _buffers[i] = default;
            }
        }

        // 输出尺寸记录跟随缓冲失效，否则下次打开会按已释放缓冲的尺寸复用判断。
        _width = 0;
        _height = 0;
        _stride = 0;
    }

    private void ReleaseDecodeResources()
    {
        if (_swsContext != null)
        {
            ffmpeg.sws_freeContext(_swsContext);
            _swsContext = null;
        }

        if (_transferFrame != null)
        {
            var frame = _transferFrame;
            ffmpeg.av_frame_free(&frame);
            _transferFrame = null;
        }

        if (_frame != null)
        {
            var frame = _frame;
            ffmpeg.av_frame_free(&frame);
            _frame = null;
        }

        if (_rgbFrame != null)
        {
            var frame = _rgbFrame;
            ffmpeg.av_frame_free(&frame);
            _rgbFrame = null;
        }

        if (_packet != null)
        {
            var packet = _packet;
            ffmpeg.av_packet_free(&packet);
            _packet = null;
        }

        ReleaseCodec();

        if (_formatContext != null)
        {
            var context = _formatContext;
            ffmpeg.avformat_close_input(&context);
            _formatContext = null;
        }

        if (_ioContext != null)
        {
            var context = _ioContext;
            ffmpeg.avio_context_free(&context);
            _ioContext = null;
        }

        if (_formatInterruptHandle.IsAllocated)
            _formatInterruptHandle.Free();

        if (_memoryState is { } memoryState)
        {
            _memoryState = null;
            if (memoryState.Handle.IsAllocated)
                memoryState.Handle.Free();
        }

        _videoStreamIndex = -1;
    }

    private void ReleaseCodec()
    {
        if (_codecContext != null)
        {
            // avcodec_free_context 会释放解码器自己持有的 hw_device_ctx 引用。
            var context = _codecContext;
            ffmpeg.avcodec_free_context(&context);
            _codecContext = null;
        }

        if (_hwDeviceContext != null)
        {
            var device = _hwDeviceContext;
            ffmpeg.av_buffer_unref(&device);
            _hwDeviceContext = null;
        }
    }

    private void InvalidateVisualOnUi() => Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);

    private void RaiseMediaEndedOnUi(int generation)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == Volatile.Read(ref _mediaGeneration))
                MediaEnded?.Invoke(this, EventArgs.Empty);
        }, DispatcherPriority.Background);
    }

    private void RaiseMediaFailedOnUi(int generation)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == Volatile.Read(ref _mediaGeneration))
                MediaFailed?.Invoke(this, EventArgs.Empty);
        }, DispatcherPriority.Background);
    }

    private static int Align32(int value) => checked((value + 31) & ~31);

    private readonly record struct FrameBuffer(int Width, int Height, int Stride, nint Pointer);

    private sealed class FrameDrawOperation : ICustomDrawOperation
    {
        private readonly FfmpegVideoSurface _owner;
        private readonly int _index;
        private readonly Stretch _stretch;

        public FrameDrawOperation(FfmpegVideoSurface owner, int index, Rect bounds, Stretch stretch)
        {
            _owner = owner;
            _index = index;
            Bounds = bounds;
            _stretch = stretch;
        }

        public Rect Bounds { get; }

        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context) => _owner.DrawFrame(context, _index, Bounds, _stretch);

        public void Dispose() { }

        public bool Equals(ICustomDrawOperation? other) =>
            other is FrameDrawOperation operation &&
            ReferenceEquals(_owner, operation._owner) &&
            _index == operation._index &&
            Bounds == operation.Bounds &&
            _stretch == operation._stretch;

        public override bool Equals(object? obj) => obj is ICustomDrawOperation operation && Equals(operation);

        public override int GetHashCode() => HashCode.Combine(_owner, _index, Bounds, _stretch);
    }

    private void DrawFrame(ImmediateDrawingContext context, int index, Rect bounds, Stretch stretch)
    {
        lock (_bufferGates[index])
        {
            var frame = _buffers[index];
            if (frame.Pointer == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0) return;

            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature)
                return;

            using var lease = feature.Lease();
            var canvas = lease?.SkCanvas;
            if (canvas is null) return;

            // Avalonia Skia 默认不为 PushOpacity 建图层，只把累计透明度交给画刷；
            // 自绘必须自己应用 CurrentOpacity，否则控件 Opacity 及其过渡对视频完全无效。
            var opacity = Math.Clamp(lease!.CurrentOpacity, 0, 1);
            if (opacity <= 0) return;

            var imageInfo = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var pixmap = new SKPixmap(imageInfo, frame.Pointer, frame.Stride);
            using var image = SKImage.FromPixels(pixmap);
            if (image is null) return;

            var source = new SKRect(0, 0, frame.Width, frame.Height);
            var destination = Destination(source, bounds, stretch);
            if (opacity >= 1)
            {
                canvas.DrawImage(image, source, destination, new SKSamplingOptions(SKFilterMode.Linear));
                return;
            }

            using var paint = new SKPaint { Color = new SKColor(255, 255, 255, (byte)Math.Round(opacity * 255)) };
            canvas.DrawImage(image, source, destination, new SKSamplingOptions(SKFilterMode.Linear), paint);
        }
    }

    private static SKRect Destination(SKRect source, Rect bounds, Stretch stretch)
    {
        if (stretch == Stretch.Fill)
            return new SKRect((float)bounds.X, (float)bounds.Y, (float)bounds.Right, (float)bounds.Bottom);

        var sourceAspect = source.Width / source.Height;
        var boundsAspect = bounds.Width / bounds.Height;
        var fill = stretch == Stretch.UniformToFill;
        var scale = fill
            ? Math.Max(bounds.Width / source.Width, bounds.Height / source.Height)
            : Math.Min(bounds.Width / source.Width, bounds.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;

        if (stretch == Stretch.None)
        {
            width = source.Width;
            height = source.Height;
        }

        return new SKRect(
            (float)(bounds.X + (bounds.Width - width) / 2),
            (float)(bounds.Y + (bounds.Height - height) / 2),
            (float)(bounds.X + (bounds.Width + width) / 2),
            (float)(bounds.Y + (bounds.Height + height) / 2));
    }
}
