using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using HyperSDK.Models;

namespace HyperSDK.Download;

public sealed class DownloadEngine : IDownloadEngine, IDisposable
{
    private enum StopKind
    {
        None = 0,
        Pause = 1,
        Cancel = 2,
        CancelAndClear = 3,
    }

    private readonly DownloadEngineOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TokenBucket _bucket;
    private readonly DownloadTransferBudget? _transferBudget;
    private readonly IntegrityVerifier _verifier = new();

    private volatile CancellationTokenSource? _stopSource;
    private int _stopKind;
    private int _running;
    private bool _disposed;

    public DownloadEngine() : this(new DownloadEngineOptions())
    {
    }

    public DownloadEngine(DownloadEngineOptions options)
        : this(CreateHttpClient(options), options, ownsHttp: true)
    {
    }

    public DownloadEngine(HttpClient http, DownloadEngineOptions? options = null)
        : this(http, options ?? new DownloadEngineOptions(), ownsHttp: false, transferBudget: null)
    {
    }

    internal DownloadEngine(
        HttpClient http,
        DownloadEngineOptions options,
        DownloadTransferBudget transferBudget)
        : this(http, options, ownsHttp: false, transferBudget)
    {
    }

    private DownloadEngine(
        HttpClient http,
        DownloadEngineOptions options,
        bool ownsHttp,
        DownloadTransferBudget? transferBudget = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options.Clone();
        _http = http;
        _ownsHttp = ownsHttp;
        _transferBudget = transferBudget;
        _bucket = transferBudget is null ? new TokenBucket(_options.SpeedLimitBytesPerSecond) : null!;
    }

    public static SocketsHttpHandler CreateHandler(DownloadEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        return new SocketsHttpHandler
        {
            MaxConnectionsPerServer = options.MaxConnectionsPerServer,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = options.ConnectTimeout,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            UseCookies = false,
        };
    }

    public static HttpClient CreateHttpClient(DownloadEngineOptions options) =>
        new(CreateHandler(options), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public long SpeedLimitBytesPerSecond
    {
        get => _transferBudget?.SpeedLimitBytesPerSecond ?? _bucket.BytesPerSecond;
        set
        {
            _options.SpeedLimitBytesPerSecond = value;
            if (_transferBudget is null) _bucket.SetLimit(value);
            else _transferBudget.SpeedLimitBytesPerSecond = value;
        }
    }

    internal DownloadTransferBudget? TransferBudget => _transferBudget;

    public IIntegrityVerifier Verifier => _verifier;

    public void Pause() => RequestStop(StopKind.Pause);

    public void Cancel(bool deletePartialFiles = false) =>
        RequestStop(deletePartialFiles ? StopKind.CancelAndClear : StopKind.Cancel);

    public async Task<DownloadResult> RunAsync(
        DownloadSession session,
        IProgress<DownloadState>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.Exchange(ref _running, 1) == 1)
            throw new InvalidOperationException("This engine is already running a session.");

        using var stop = new CancellationTokenSource();
        Volatile.Write(ref _stopKind, (int)StopKind.None);
        _stopSource = stop;

        try
        {
            return await RunCoreAsync(session, progress, stop, ct).ConfigureAwait(false);
        }
        finally
        {
            _stopSource = null;
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<DownloadResult> RunCoreAsync(
        DownloadSession session,
        IProgress<DownloadState>? progress,
        CancellationTokenSource stop,
        CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var root = Path.GetFullPath(session.InstallRoot);
        Directory.CreateDirectory(root);

        var plan = await PlanAsync(session, root, progress, ct).ConfigureAwait(false);

        DiskSpacePreflight.Ensure(root, plan.BytesStillNeeded, _options.FreeSpaceMarginBytes);
        Log($"plan: {plan.Pending.Count} to fetch, {plan.FilesAlreadyPresent} present, " +
            $"{plan.BytesStillNeeded:N0} B needed, {plan.BytesAlreadyPresent:N0} B on disk");

        var sessionFile = session.SessionFilePath();
        var created = ResumeStore.TryReadSession(sessionFile)?.CreatedUtc ?? DateTimeOffset.UtcNow;
        await WriteSessionAsync(session, sessionFile, plan, created, SessionStatus.Running, ct).ConfigureAwait(false);

        var state = new RunState();

        if (plan.Pending.Count > 0)
        {
            await using var pump = new ProgressPump(
                progress,
                DownloadPhase.Download,
                from: 0,
                to: plan.TotalBytes,
                initialValue: plan.BytesAlreadyPresent,
                initialBytes: plan.BytesAlreadyPresent,
                _options);

            await Parallel.ForEachAsync(
                plan.Pending,
                new ParallelOptions { MaxDegreeOfParallelism = _options.MaxConcurrentFiles, CancellationToken = ct },
                async (file, token) =>
                {
                    if (stop.IsCancellationRequested) return;
                    await TransferAsync(file, pump, state, stop, token).ConfigureAwait(false);
                }).ConfigureAwait(false);

            pump.Publish();
        }

        var stopKind = (StopKind)Volatile.Read(ref _stopKind);

        if (stopKind == StopKind.CancelAndClear)
        {
            foreach (var file in plan.Pending) ResumeStore.DeletePartialArtefacts(file.Destination, deletePayload: true);
        }

        var failures = state.Failures.ToArray();

        if (stopKind == StopKind.None && failures.Length == 0 && _options.DeferPlacement)
        {
            await PlaceStagedAsync(plan, state, progress, ct).ConfigureAwait(false);
        }

        var outcome = stopKind switch
        {
            StopKind.Pause => DownloadOutcome.Paused,
            StopKind.Cancel or StopKind.CancelAndClear => DownloadOutcome.Canceled,
            _ => failures.Length == 0 ? DownloadOutcome.Completed : DownloadOutcome.Failed,
        };

        var status = outcome switch
        {
            DownloadOutcome.Paused => SessionStatus.Paused,
            DownloadOutcome.Canceled => SessionStatus.Canceled,
            DownloadOutcome.Completed => SessionStatus.Completed,
            _ => SessionStatus.Failed,
        };

        await WriteSessionAsync(session, sessionFile, plan, created, status, CancellationToken.None).ConfigureAwait(false);

        return new DownloadResult
        {
            Outcome = outcome,
            TotalFiles = session.Items.Count,
            FilesAlreadyPresent = plan.FilesAlreadyPresent,
            FilesDownloaded = state.FilesDownloaded,
            FilesPlaced = state.FilesPlaced,
            TotalBytes = plan.TotalBytes,
            BytesTransferred = Interlocked.Read(ref state.BytesTransferred),
            BytesAlreadyPresent = plan.BytesAlreadyPresent,
            Elapsed = Stopwatch.GetElapsedTime(startedAt),
            Failures = failures,
        };
    }

    private async Task<DownloadPlan> PlanAsync(
        DownloadSession session,
        string root,
        IProgress<DownloadState>? progress,
        CancellationToken ct)
    {
        var pending = new List<PlannedFile>();
        var hashCandidates = new List<(DownloadItem Item, string Destination)>();
        long totalBytes = 0;
        long presentBytes = 0;
        long resumedBytes = 0;
        long hashBytes = 0;
        var present = 0;

        foreach (var item in session.Items)
        {
            ct.ThrowIfCancellationRequested();

            var sizeKnown = item.IsSizeKnown;
            var size = sizeKnown ? Math.Max(item.Size, 0) : 0;
            totalBytes += size;

            var destination = PathSafety.ResolveUnderRoot(root, item.RelativePath);
            var info = new FileInfo(destination);

            if (info.Exists && (!sizeKnown || info.Length == size))
            {
                if (_options.ExistingFilePolicy == ExistingFilePolicy.SizeOnly || string.IsNullOrEmpty(item.Md5))
                {
                    present++;
                    presentBytes += sizeKnown ? size : info.Length;
                    ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
                    continue;
                }

                hashCandidates.Add((item, destination));
                hashBytes += size;
                continue;
            }

            pending.Add(BuildPlannedFile(session.SessionId, item, destination, ref resumedBytes));
        }

        if (hashCandidates.Count > 0)
        {
            await using var pump = new ProgressPump(
                progress, DownloadPhase.Check, from: 0, to: hashBytes, initialValue: 0, initialBytes: 0, _options);

            var verdicts = new bool[hashCandidates.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, hashCandidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = ct },
                async (index, token) =>
                {
                    var (item, destination) = hashCandidates[index];
                    var actual = await _verifier.ComputeMd5Async(destination, token).ConfigureAwait(false);
                    verdicts[index] = actual is not null && string.Equals(actual, item.Md5, StringComparison.OrdinalIgnoreCase);
                    pump.Advance(item.Size, item.Size);
                }).ConfigureAwait(false);

            pump.Publish();

            for (var i = 0; i < hashCandidates.Count; i++)
            {
                var (item, destination) = hashCandidates[i];
                if (verdicts[i])
                {
                    present++;
                    presentBytes += item.IsSizeKnown ? item.Size : SafeLength(destination);
                    ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
                    continue;
                }

                Log($"existing file failed md5, refetching: {item.RelativePath}");
                ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
                pending.Add(BuildPlannedFile(session.SessionId, item, destination, ref resumedBytes));
            }
        }

        long stillNeeded = 0;
        foreach (var file in pending)
        {
            if (file.Item.IsSizeKnown)
                stillNeeded += Math.Max(file.Item.Size - file.ResumeOffset, 0);
        }

        return new DownloadPlan
        {
            Pending = pending,
            FilesAlreadyPresent = present,
            TotalBytes = totalBytes,
            BytesAlreadyPresent = presentBytes + resumedBytes,
            BytesStillNeeded = stillNeeded,
        };
    }

    private PlannedFile BuildPlannedFile(string sessionId, DownloadItem item, string destination, ref long resumedBytes)
    {
        var partPath = PathSafety.PartPathFor(destination);
        var part = new FileInfo(partPath);
        long offset = 0;
        PartialFileState? state = null;

        if (part.Exists)
        {
            state = ResumeStore.TryReadPartialState(destination);

            if (state is null)
            {
                Log($"orphaned partial with no usable sidecar, discarding: {item.RelativePath}");
                ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
            }
            else if (!state.Matches(item))
            {
                Log($"partial belongs to a different resource, discarding: {item.RelativePath}");
                ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
                state = null;
            }
            else if (item.IsSizeKnown && part.Length > item.Size)
            {
                Log($"partial longer than the manifest says, discarding: {item.RelativePath}");
                ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
                state = null;
            }
            else
            {
                offset = part.Length;
                resumedBytes += offset;
            }
        }

        return new PlannedFile
        {
            Item = item,
            Destination = destination,
            PartPath = partPath,
            SessionId = sessionId,
            ResumeOffset = offset,
            State = state,

            ForceVerify = offset > 0 && state is not null &&
                (!state.CleanStop || !string.Equals(state.Url, item.Url.AbsoluteUri, StringComparison.Ordinal)),
        };
    }

    private async Task TransferAsync(
        PlannedFile file,
        ProgressPump pump,
        RunState state,
        CancellationTokenSource stop,
        CancellationToken callerToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, stop.Token);
        var ctx = new TransferContext(callerToken, stop.Token, linked.Token);

        for (var hashPass = 0; ; hashPass++)
        {
            var verdict = await TransferWithRetriesAsync(file, pump, state, ctx).ConfigureAwait(false);

            if (verdict is not FileVerdict.HashMismatch) return;
            if (hashPass >= _options.MaxHashMismatchRetries)
            {
                state.Failures.Add(new DownloadFileFailure
                {
                    RelativePath = file.Item.RelativePath,
                    Reason = DownloadFailureReason.HashMismatch,
                    Attempts = _options.MaxAttemptsPerFile,
                    Message = $"md5 still wrong after {hashPass + 1} full fetch(es)",
                });
                return;
            }

            var staged = SafeLength(file.PartPath);
            if (staged > 0) pump.Rewind(staged);
            ResumeStore.DeletePartialArtefacts(file.Destination, deletePayload: true);
            file.ResumeOffset = 0;
            file.State = null;
            file.ForceVerify = false;
            Log($"md5 mismatch, refetching from zero: {file.Item.RelativePath}");
        }
    }

    private async Task<FileVerdict> TransferWithRetriesAsync(
        PlannedFile file,
        ProgressPump pump,
        RunState state,
        TransferContext ctx)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (ctx.Combined.IsCancellationRequested) return FileVerdict.Stopped;

            try
            {
                await AttemptAsync(file, pump, state, ctx).ConfigureAwait(false);
                return await FinalizeAsync(file, state, ctx).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ctx.Caller.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (ctx.Stop.IsCancellationRequested)
            {
                return FileVerdict.Stopped;
            }
            catch (OperationCanceledException ex)
            {
                // 单个请求的 response/stall 超时使用独立令牌；它不是用户取消，
                // 必须转换为可重试的传输失败，不能让 OCE 直接冒泡到安装器。
                if (attempt < _options.MaxAttemptsPerFile)
                {
                    Log($"attempt {attempt} of {file.Item.RelativePath}: internal timeout: {ex.Message}, retrying");
                    if (!await DelayBeforeRetryAsync(attempt, ctx).ConfigureAwait(false)) return FileVerdict.Stopped;
                    continue;
                }

                state.Failures.Add(new DownloadFileFailure
                {
                    RelativePath = file.Item.RelativePath,
                    Reason = DownloadFailureReason.Transport,
                    Attempts = attempt,
                    Message = $"internal transfer timeout: {ex.Message}",
                });
                return FileVerdict.Failed;
            }
            catch (DownloadHttpStatusException ex)
            {
                if (IsRetryableStatus(ex.StatusCode) && attempt < _options.MaxAttemptsPerFile)
                {
                    Log($"attempt {attempt} of {file.Item.RelativePath}: HTTP {ex.StatusCode}, retrying");
                    if (!await DelayBeforeRetryAsync(attempt, ctx).ConfigureAwait(false)) return FileVerdict.Stopped;
                    continue;
                }

                state.Failures.Add(new DownloadFileFailure
                {
                    RelativePath = file.Item.RelativePath,
                    Reason = DownloadFailureReason.HttpStatus,
                    Attempts = attempt,
                    HttpStatus = ex.StatusCode,
                    Message = ex.Message,
                });
                return FileVerdict.Failed;
            }
            catch (DownloadSizeMismatchException ex)
            {
                state.Failures.Add(new DownloadFileFailure
                {
                    RelativePath = file.Item.RelativePath,
                    Reason = DownloadFailureReason.SizeMismatch,
                    Attempts = attempt,
                    Message = ex.Message,
                });
                return FileVerdict.Failed;
            }
            catch (Exception ex) when (ex is DownloadTransportException or HttpRequestException or IOException or UnauthorizedAccessException)
            {

                var io = ex is UnauthorizedAccessException || ex is IOException and not HttpIOException;

                if (attempt < _options.MaxAttemptsPerFile)
                {
                    Log($"attempt {attempt} of {file.Item.RelativePath}: {ex.GetType().Name}: {ex.Message}, retrying");
                    if (!await DelayBeforeRetryAsync(attempt, ctx).ConfigureAwait(false)) return FileVerdict.Stopped;
                    continue;
                }

                state.Failures.Add(new DownloadFileFailure
                {
                    RelativePath = file.Item.RelativePath,
                    Reason = io ? DownloadFailureReason.Io : DownloadFailureReason.Transport,
                    Attempts = attempt,
                    Message = ex.Message,
                });
                return FileVerdict.Failed;
            }
        }
    }

    private async Task AttemptAsync(PlannedFile file, ProgressPump pump, RunState state, TransferContext ctx)
    {
        using var transferSlot = _transferBudget is null
            ? null
            : await _transferBudget.AcquireTransferSlotAsync(ctx.Combined).ConfigureAwait(false);

        var item = file.Item;

        if (item.IsSizeKnown && item.Size == 0)
        {
            PathSafety.EnsureParentDirectory(file.PartPath);
            await File.WriteAllBytesAsync(file.PartPath, [], ctx.Combined).ConfigureAwait(false);
            return;
        }

        var offset = SafeLength(file.PartPath);
        if (item.IsSizeKnown && offset >= item.Size) return;

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Combined);
        attemptCts.CancelAfter(_options.ResponseTimeout);
        var token = attemptCts.Token;

        using var request = new HttpRequestMessage(HttpMethod.Get, item.Url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (_options.UserAgent is { Length: > 0 } userAgent)
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);

            if (file.State?.Validator is { Length: > 0 } validator)
                request.Headers.TryAddWithoutValidation("If-Range", validator);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ctx.Combined.IsCancellationRequested)
        {
            throw new DownloadTransportException($"no response headers within {_options.ResponseTimeout.TotalSeconds:0.#}s");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (offset > 0) Log($"resume {item.RelativePath}: 'Range: bytes={offset}-' answered HTTP {status}");

            long writeOffset;

            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    writeOffset = ValidatePartialContent(response, offset, item);
                    break;

                case HttpStatusCode.OK:

                    if (offset > 0)
                    {
                        Log($"server answered 200 to a Range request, restarting: {item.RelativePath}");
                        pump.Rewind(offset);
                    }

                    writeOffset = 0;
                    break;

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    ResumeStore.DeletePartialArtefacts(file.Destination, deletePayload: true);
                    pump.Rewind(offset);
                    file.State = null;
                    throw new DownloadTransportException("416 for our range; partial discarded");

                default:
                    throw new DownloadHttpStatusException(status, $"unexpected status {status}");
            }

            ValidateBodyLength(response, item, writeOffset);
            await RecordValidatorAsync(file, response, token).ConfigureAwait(false);

            await CopyBodyAsync(file, response, writeOffset, pump, state, ctx, attemptCts).ConfigureAwait(false);
        }
    }

    private static long ValidatePartialContent(HttpResponseMessage response, long offset, DownloadItem item)
    {
        var range = response.Content.Headers.ContentRange;
        if (range is null || range.From is null)
            throw new DownloadTransportException("206 without a usable Content-Range");

        if (range.From.Value != offset)
            throw new DownloadTransportException($"206 starts at {range.From.Value}, expected {offset}");

        if (item.IsSizeKnown && range.Length is { } total && item.Size > 0 && total != item.Size)
            throw new DownloadSizeMismatchException($"Content-Range length {total} != manifest size {item.Size}");

        return offset;
    }

    private static void ValidateBodyLength(HttpResponseMessage response, DownloadItem item, long writeOffset)
    {
        if (!item.IsSizeKnown || item.Size <= 0) return;
        if (response.Content.Headers.ContentLength is not { } length) return;

        var expected = item.Size - writeOffset;
        if (length != expected)
            throw new DownloadSizeMismatchException($"Content-Length {length} != expected {expected}");
    }

    private static async Task RecordValidatorAsync(PlannedFile file, HttpResponseMessage response, CancellationToken ct)
    {
        var validator = ExtractValidator(response);
        if (file.State is { } previous && previous.Url == file.Item.Url.AbsoluteUri &&
            string.Equals(previous.Validator, validator, StringComparison.Ordinal)) return;

        var state = new PartialFileState
        {
            Url = file.Item.Url.AbsoluteUri,
            Size = file.Item.Size,
            IsSizeKnown = file.Item.IsSizeKnown,
            Md5 = file.Item.Md5,
            Validator = validator,
            SessionId = file.SessionId,
            StartedUtc = DateTimeOffset.UtcNow,
            CleanStop = false,
        };

        await ResumeStore.WritePartialStateAsync(file.Destination, state, ct).ConfigureAwait(false);
        file.State = state;
    }

    private static string? ExtractValidator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { IsWeak: false, Tag.Length: > 0 } etag) return etag.Tag;
        if (response.Content.Headers.LastModified is { } modified)
            return modified.UtcDateTime.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    private async Task CopyBodyAsync(
        PlannedFile file,
        HttpResponseMessage response,
        long writeOffset,
        ProgressPump pump,
        RunState state,
        TransferContext ctx,
        CancellationTokenSource attemptCts)
    {
        var item = file.Item;
        var token = attemptCts.Token;

        var bufferSize = (int)Math.Clamp(
            item.IsSizeKnown ? item.Size : 0,
            64L * 1024,
            _options.MaxIoBufferBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        PathSafety.EnsureParentDirectory(file.PartPath);

        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var fileStream = OpenPart(file.PartPath, writeOffset, item.Size);

            await using (fileStream.ConfigureAwait(false))
            {
                try
                {
                    while (true)
                    {
                        attemptCts.CancelAfter(_options.StallTimeout);

                        var allowed = _transferBudget is null
                            ? await _bucket.AcquireAtMostAsync(bufferSize, token).ConfigureAwait(false)
                            : await _transferBudget.AcquireBytesAsync(bufferSize, token).ConfigureAwait(false);
                        var read = await body.ReadAsync(buffer.AsMemory(0, allowed), token).ConfigureAwait(false);

                        if (read < allowed)
                        {
                            if (_transferBudget is null) _bucket.Return(allowed - read);
                            else _transferBudget.ReturnBytes(allowed - read);
                        }
                        if (read == 0) break;

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);

                        pump.Advance(read, read);
                        Interlocked.Add(ref state.BytesTransferred, read);
                    }

                    await fileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ctx.Stop.IsCancellationRequested && _options.FlushToDiskOnStop)
                {
                    await FlushAndMarkCleanAsync(file, fileStream).ConfigureAwait(false);
                    throw;
                }
                catch (OperationCanceledException) when (!ctx.Combined.IsCancellationRequested)
                {
                    throw new DownloadTransportException(
                        $"no data for {_options.StallTimeout.TotalSeconds:0.#}s, aborting attempt");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task FlushAndMarkCleanAsync(PlannedFile file, FileStream fileStream)
    {
        try
        {
            await Task.Run(() => fileStream.Flush(flushToDisk: true), CancellationToken.None).ConfigureAwait(false);

            if (file.State is { } previous)
            {
                var clean = previous with { CleanStop = true };
                await ResumeStore.WritePartialStateAsync(file.Destination, clean, CancellationToken.None).ConfigureAwait(false);
                file.State = clean;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static FileStream OpenPart(string partPath, long writeOffset, long size)
    {

        var exists = File.Exists(partPath);

        var stream = new FileStream(partPath, new FileStreamOptions
        {
            Mode = exists ? FileMode.Open : FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = 0,
            PreallocationSize = exists ? 0 : Math.Max(size, 0),
        });

        if (stream.Length != writeOffset) stream.SetLength(writeOffset);
        stream.Position = writeOffset;
        return stream;
    }

    private async Task<FileVerdict> FinalizeAsync(PlannedFile file, RunState state, TransferContext ctx)
    {
        var item = file.Item;
        var length = SafeLength(file.PartPath);

        if (length < 0)
            throw new DownloadTransportException("partial file vanished after the transfer");

        if (item.IsSizeKnown && item.Size > 0 && length != item.Size)
            throw new DownloadTransportException($"staged {length} bytes, expected {item.Size}");

        var mustVerify = (_options.VerifyAfterDownload || file.ForceVerify) && !string.IsNullOrEmpty(item.Md5);
        if (mustVerify)
        {
            var actual = await _verifier.ComputeMd5Async(file.PartPath, ctx.Combined).ConfigureAwait(false) ?? throw new DownloadTransportException("could not read the staged file back to hash it");
            if (!string.Equals(actual, item.Md5, StringComparison.OrdinalIgnoreCase))
            {
                Log($"md5 {actual} != {item.Md5} for {item.RelativePath}");
                return FileVerdict.HashMismatch;
            }
        }

        Interlocked.Increment(ref state.FilesDownloaded);

        if (_options.DeferPlacement)
        {
            file.StagedAndVerified = true;
            return FileVerdict.Ok;
        }

        Place(file);
        Interlocked.Increment(ref state.FilesPlaced);
        return FileVerdict.Ok;
    }

    private static void Place(PlannedFile file)
    {
        PathSafety.EnsureParentDirectory(file.Destination);
        File.Move(file.PartPath, file.Destination, overwrite: true);

        ResumeStore.DeletePartialArtefacts(file.Destination, deletePayload: false);
    }

    private async Task PlaceStagedAsync(
        DownloadPlan plan,
        RunState state,
        IProgress<DownloadState>? progress,
        CancellationToken ct)
    {
        var staged = new List<PlannedFile>();
        foreach (var file in plan.Pending)
        {
            if (file.StagedAndVerified) staged.Add(file);
        }

        if (staged.Count == 0) return;

        await using var pump = new ProgressPump(
            progress, DownloadPhase.Copy, from: 0, to: staged.Count, initialValue: 0, initialBytes: 0, _options);

        foreach (var file in staged)
        {
            ct.ThrowIfCancellationRequested();
            Place(file);
            Interlocked.Increment(ref state.FilesPlaced);
            pump.Advance(1, file.Item.Size);
        }

        pump.Publish();
    }

    private async Task WriteSessionAsync(
        DownloadSession session,
        string sessionFile,
        DownloadPlan plan,
        DateTimeOffset created,
        SessionStatus status,
        CancellationToken ct)
    {
        List<SessionItemState>? items = null;
        if (_options.PersistItemList)
        {
            items = [with(session.Items.Count)];
            foreach (var item in session.Items)
            {
                items.Add(new SessionItemState
                {
                    Path = item.RelativePath,
                    Url = item.Url.AbsoluteUri,
                    Size = item.Size,
                    IsSizeKnown = item.IsSizeKnown,
                    Md5 = item.Md5,
                });
            }
        }

        await ResumeStore.WriteSessionAsync(sessionFile, new DownloadSessionState
        {
            SessionId = session.SessionId,
            InstallRoot = Path.GetFullPath(session.InstallRoot),
            Status = status,
            FileCount = session.Items.Count,
            TotalBytes = plan.TotalBytes,
            CreatedUtc = created,
            UpdatedUtc = DateTimeOffset.UtcNow,
            Items = items,
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> DelayBeforeRetryAsync(int attempt, TransferContext ctx)
    {
        var scale = Math.Pow(2, attempt - 1);
        var jitter = 1 + (Random.Shared.NextDouble() * 0.25);
        var delay = TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * scale * jitter);
        if (delay > _options.RetryMaxDelay) delay = _options.RetryMaxDelay;

        try
        {
            await Task.Delay(delay, ctx.Combined).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ctx.Caller.IsCancellationRequested)
        {
            return false;
        }
    }

    private static bool IsRetryableStatus(int status) =>
        status is 408 or 425 or 429 or 500 or 502 or 503 or 504;

    private static long SafeLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : -1;
    }

    private void RequestStop(StopKind kind)
    {
        Interlocked.CompareExchange(ref _stopKind, (int)kind, (int)StopKind.None);
        try
        {
            _stopSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Log(string message) => _options.Log?.Invoke(message);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }

    private enum FileVerdict
    {
        Ok,
        HashMismatch,
        Failed,
        Stopped,
    }

    private readonly record struct TransferContext(
        CancellationToken Caller,
        CancellationToken Stop,
        CancellationToken Combined);

    private sealed class PlannedFile
    {
        public required DownloadItem Item { get; init; }
        public required string Destination { get; init; }
        public required string PartPath { get; init; }
        public string? SessionId { get; set; }
        public long ResumeOffset { get; set; }
        public PartialFileState? State { get; set; }
        public bool ForceVerify { get; set; }
        public bool StagedAndVerified { get; set; }
    }

    private sealed class DownloadPlan
    {
        public required List<PlannedFile> Pending { get; init; }
        public int FilesAlreadyPresent { get; init; }
        public long TotalBytes { get; init; }
        public long BytesAlreadyPresent { get; init; }
        public long BytesStillNeeded { get; init; }
    }

    private sealed class RunState
    {
        public long BytesTransferred;
        public int FilesDownloaded;
        public int FilesPlaced;
        public readonly ConcurrentBag<DownloadFileFailure> Failures = [];
    }

    private sealed class DownloadSizeMismatchException(string message) : DownloadException(message);
}
