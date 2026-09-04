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
    private static readonly TimeSpan CloseDelay = TimeSpan.FromMilliseconds(300);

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
    private AVPacket* _packet;
    private byte* _rgbBuffer;
    private AVIOContext* _ioContext;
    private MemoryReadState? _memoryState;
    private GCHandle _formatInterruptHandle;
    private int _videoStreamIndex = -1;
    private int _width;
    private int _height;
    private int _stride;
    private AVRational _timeBase;
    private double _frameRate;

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

        if (IsVisible && !string.IsNullOrWhiteSpace(Source))
            StartSource(Source);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Interlocked.Exchange(ref _attached, 0);
        MemorySourceRegistered -= OnMemorySourceRegistered;
        StopPlayback();
        base.OnDetachedFromVisualTree(e);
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
            InvalidateVisual();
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
                cancellation.Token,
                predecessor,
                predecessorCancellation))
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
        CancellationToken cancellationToken,
        Thread? predecessor,
        CancellationTokenSource? predecessorCancellation)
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
        try
        {
            EnsureLibraryPath();

            if (!TryOpen(source, generation, cancellationToken, out var width, out var height, out var stride))
            {
                RaiseMediaFailedOnUi(generation);
                return;
            }

            // 在解码线程同步分配帧缓冲，避免首帧解码时缓冲尚未就绪。
            if (!TryEnsureBuffers(width, height, stride))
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
                               !_loopGate.Wait(50) &&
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
                            PaceFrame(stopwatch, framePtsSeconds, cancellationToken);
                            lastPtsSeconds = framePtsSeconds;
                        }

                        ConvertAndPublishFrame(width, height, stride, generation);
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(_packet);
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

    private bool TryOpen(
        string source,
        int generation,
        CancellationToken cancellationToken,
        out int width,
        out int height,
        out int stride)
    {
        width = 0;
        height = 0;
        stride = 0;

        // 清除缓存后，远程 URL 可能在内存中有对应视频字节，优先从内存读取。
        if (TryGetMemorySource(source, out var memoryData))
            return TryOpenMemory(
                memoryData,
                generation,
                cancellationToken,
                out width,
                out height,
                out stride);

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

        return SetupDecoder(out width, out height, out stride);
    }

    private bool TryOpenMemory(
        byte[] data,
        int generation,
        CancellationToken cancellationToken,
        out int width,
        out int height,
        out int stride)
    {
        width = 0;
        height = 0;
        stride = 0;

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

        return SetupDecoder(out width, out height, out stride);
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

    private bool SetupDecoder(out int width, out int height, out int stride)
    {
        width = 0;
        height = 0;
        stride = 0;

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

        var codecContext = ffmpeg.avcodec_alloc_context3(codec);
        if (codecContext == null)
            return false;

        _codecContext = codecContext;

        if (ffmpeg.avcodec_parameters_to_context(_codecContext, codecParams) < 0)
            return false;

        codecContext->thread_count = Math.Clamp(Environment.ProcessorCount - 1, 1, 16);

        if (ffmpeg.avcodec_open2(_codecContext, codec, null) < 0)
            return false;

        width = _codecContext->width;
        height = _codecContext->height;
        if (width <= 0 || height <= 0 || width > MaxVideoDimension || height > MaxVideoDimension)
            return false;

        _width = width;
        _height = height;
        _stride = Align32(checked(width * 4));
        _timeBase = stream->time_base;
        _frameRate = codecParams->framerate.num > 0 && codecParams->framerate.den > 0
            ? codecParams->framerate.num / (double)codecParams->framerate.den
            : 30.0;

        _frame = ffmpeg.av_frame_alloc();
        _rgbFrame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        if (_frame == null || _rgbFrame == null || _packet == null)
            return false;

        var rgbBufferSize = ffmpeg.av_image_get_buffer_size(
            AVPixelFormat.AV_PIX_FMT_BGRA, width, height, 32);
        if (rgbBufferSize <= 0)
            return false;

        _rgbBuffer = (byte*)ffmpeg.av_malloc((ulong)rgbBufferSize);
        if (_rgbBuffer == null)
            return false;

        var data = new byte_ptrArray4();
        var linesize = new int_array4();
        ffmpeg.av_image_fill_arrays(
            ref data, ref linesize, _rgbBuffer, AVPixelFormat.AV_PIX_FMT_BGRA, width, height, 32);
        _rgbFrame->data[0] = data[0];
        _rgbFrame->data[1] = data[1];
        _rgbFrame->data[2] = data[2];
        _rgbFrame->data[3] = data[3];
        // sws_scale_frame 通过 AVFrame 读取输出格式和尺寸；显式填写这些字段，
        // 避免依赖 av_image_fill_arrays 只初始化 data/linesize 的实现细节。
        _rgbFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
        _rgbFrame->width = width;
        _rgbFrame->height = height;
        _rgbFrame->linesize[0] = linesize[0];
        _rgbFrame->linesize[1] = linesize[1];
        _rgbFrame->linesize[2] = linesize[2];
        _rgbFrame->linesize[3] = linesize[3];

        _swsContext = ffmpeg.sws_getContext(
            width, height, _codecContext->pix_fmt,
            width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_BILINEAR, null, null, null);

        stride = _stride;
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

    private void ConvertAndPublishFrame(int width, int height, int stride, int generation)
    {
        if (generation != Volatile.Read(ref _mediaGeneration)) return;

        // 不使用 sws_scale 的 byte*[]/int[] 重载：FFmpeg.AutoGen 在 .NET 11
        // 下会经过数组封送，原生端可能收到损坏的平面指针并在 swscale 中崩溃。
        // AVFrame 版本直接传递原生结构，避免该封送路径。
        if (ffmpeg.sws_scale_frame(_swsContext, _rgbFrame, _frame) < 0)
            return;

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

    private void PaceFrame(Stopwatch stopwatch, double targetSeconds, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var elapsed = stopwatch.Elapsed.TotalSeconds;
            var delta = targetSeconds - elapsed;
            if (delta <= 0) return;

            if (delta > 0.004)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.Yield();
            }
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
    }

    private void ReleaseDecodeResources()
    {
        if (_swsContext != null)
        {
            ffmpeg.sws_freeContext(_swsContext);
            _swsContext = null;
        }

        if (_rgbBuffer != null)
        {
            ffmpeg.av_free(_rgbBuffer);
            _rgbBuffer = null;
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

        if (_codecContext != null)
        {
            var context = _codecContext;
            ffmpeg.avcodec_free_context(&context);
            _codecContext = null;
        }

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

            var imageInfo = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var pixmap = new SKPixmap(imageInfo, frame.Pointer, frame.Stride);
            using var image = SKImage.FromPixels(pixmap);
            if (image is null) return;

            var source = new SKRect(0, 0, frame.Width, frame.Height);
            var destination = Destination(source, bounds, stretch);
            canvas.DrawImage(image, source, destination, new SKSamplingOptions(SKFilterMode.Linear));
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
