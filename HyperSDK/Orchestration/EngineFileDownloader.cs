using System.Net;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public sealed class EngineFileDownloader : IFileDownloader, IFileSizeProbe, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly DownloadEngineOptions _template;
    private readonly DownloadTransferBudget _transferBudget;
    private readonly Lock _liveGate = new();
    private readonly HashSet<DownloadEngine> _live = [with(ReferenceEqualityComparer.Instance)];

    private int _stop;
    private bool _clearOnStop;
    private int _disposed;
    private bool _closed;

    private const int StopNone = 0;
    private const int StopPause = 1;
    private const int StopCancel = 2;

    public EngineFileDownloader(
        HttpClient http,
        DownloadEngineOptions? options = null,
        int concurrency = 4,
        bool ownsHttp = false)
        : this(http, options, concurrency, ownsHttp, transferBudget: null)
    {
    }

    internal EngineFileDownloader(
        HttpClient http,
        DownloadEngineOptions options,
        int concurrency,
        DownloadTransferBudget transferBudget)
        : this(http, options, concurrency, ownsHttp: false, transferBudget)
    {
    }

    private EngineFileDownloader(
        HttpClient http,
        DownloadEngineOptions? options,
        int concurrency,
        bool ownsHttp,
        DownloadTransferBudget? transferBudget)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);

        _http = http;
        _ownsHttp = ownsHttp;
        _template = options ?? new DownloadEngineOptions();
        _transferBudget = transferBudget ?? new DownloadTransferBudget(
            concurrency,
            _template.SpeedLimitBytesPerSecond);
    }

    public long SpeedLimitBytesPerSecond
    {
        get => _transferBudget.SpeedLimitBytesPerSecond;
        set => _transferBudget.SpeedLimitBytesPerSecond = value;
    }

    internal DownloadTransferBudget TransferBudget => _transferBudget;

    public void Pause()
    {
        Interlocked.CompareExchange(ref _stop, StopPause, StopNone);
        foreach (var engine in SnapshotLive()) engine.Pause();
    }

    public void Cancel(bool deletePartialFiles = false)
    {
        _clearOnStop = deletePartialFiles;
        Interlocked.Exchange(ref _stop, StopCancel);
        foreach (var engine in SnapshotLive()) engine.Cancel(deletePartialFiles);
    }

    public void Rearm()
    {
        _clearOnStop = false;
        Interlocked.Exchange(ref _stop, StopNone);
    }

    public bool IsStopped => Volatile.Read(ref _stop) != StopNone;

    public async Task<long?> TryGetSizeAsync(Uri source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_template.ResponseTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, source)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        if (_template.UserAgent is { Length: > 0 } userAgent)
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        try
        {
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentRange?.Length is > 0 and var rangeLength) return rangeLength;
            return response.Content.Headers.ContentLength is > 0 and var contentLength ? contentLength : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    public async Task<DownloadedFile> DownloadAsync(
        FileDownloadRequest request, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (IsStopped) throw new OperationCanceledException("The download was stopped before this file started.");

        var destination = Path.GetFullPath(request.DestinationPath);
        var root = Path.GetDirectoryName(destination)
                   ?? throw new FileDownloadException($"'{destination}' has no parent directory.");

        var options = _template.Clone();
        options.SpeedLimitBytesPerSecond = 0;
        options.MaxConcurrentFiles = 1;

        var session = new DownloadSession
        {
            SessionId = SessionIdFor(request),
            InstallRoot = root,

            Items =
            [
                new DownloadItem
                {
                    RelativePath = Path.GetFileName(destination),
                    Url = request.Source,
                    Size = request.ExpectedSize > 0 ? request.ExpectedSize : 0,
                    IsSizeKnown = request.ExpectedSize >= 0,
                    Md5 = request.ExpectedMd5,
                    UseDestinationAsPartial = request.UseDestinationAsPartial,
                },
            ],
        };

        if (!request.AllowResume)
        {
            if (request.UseDestinationAsPartial) File.Delete(LongPath.Io(destination));
            else ResumeStore.DeletePartialArtefacts(destination, deletePayload: true);
        }

        var engine = new DownloadEngine(_http, options, _transferBudget);

        try
        {
            AddLive(engine);

            ApplyPendingStop(engine);

            var result = await engine
                .RunAsync(session, new ByteDeltaAdapter(bytesDelta, request.UseDestinationAsPartial), ct)
                .ConfigureAwait(false);

            switch (result.Outcome)
            {
                case DownloadOutcome.Completed:
                    break;

                case DownloadOutcome.Paused:
                case DownloadOutcome.Canceled:
                    throw new OperationCanceledException($"'{request.RelativePath ?? request.Source.AbsoluteUri}' was stopped.");

                default:
                    throw new FileDownloadException(Describe(request, result))
                    {
                        RelativePath = request.RelativePath,
                    };
            }
        }
        finally
        {
            RemoveLive(engine);
            engine.Dispose();
        }

        var size = DurableFile.LengthOf(destination);
        if (size < 0)
        {
            throw new FileDownloadException($"'{destination}' is missing after a transfer that reported success.")
            {
                RelativePath = request.RelativePath,
            };
        }

        var md5 = request.UseDestinationAsPartial || options.VerifyAfterDownload && options.ExistingFilePolicy == ExistingFilePolicy.SizeAndHash
            ? request.ExpectedMd5 : null;
        return new DownloadedFile(destination, size, md5);
    }

    private void ApplyPendingStop(DownloadEngine engine)
    {
        switch (Volatile.Read(ref _stop))
        {
            case StopPause:
                engine.Pause();
                break;

            case StopCancel:
                engine.Cancel(_clearOnStop);
                break;
        }
    }

    private static string Describe(FileDownloadRequest request, DownloadResult result)
    {
        var name = request.RelativePath ?? request.Source.AbsoluteUri;
        return result.Failures.Count > 0
            ? $"{name}: {result.Failures[0]}"
            : $"{name}: transfer ended as {result.Outcome}";
    }

    private static string SessionIdFor(FileDownloadRequest request)
    {
        var seed = request.RelativePath ?? request.DestinationPath;
        var hash = 0xCBF29CE484222325UL;
        foreach (var c in seed)
        {
            hash ^= c;
            hash *= 0x100000001B3UL;
        }

        return "file-" + hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var engine in CloseLive()) engine.Cancel();
        if (_ownsHttp) _http.Dispose();
    }

    private void AddLive(DownloadEngine engine)
    {
        lock (_liveGate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _live.Add(engine);
        }
    }

    private void RemoveLive(DownloadEngine engine)
    {
        lock (_liveGate) _live.Remove(engine);
    }

    private DownloadEngine[] SnapshotLive()
    {
        lock (_liveGate) return [.. _live];
    }

    private DownloadEngine[] CloseLive()
    {
        lock (_liveGate)
        {
            if (_closed) return [];
            _closed = true;
            return [.. _live];
        }
    }

    private sealed class ByteDeltaAdapter(IProgress<long>? sink, bool includeResumeOffset) : IProgress<DownloadState>
    {
        private readonly Lock _gate = new();
        private long _last = includeResumeOffset ? 0 : -1;

        public void Report(DownloadState value)
        {
            if (sink is null) return;
            if (value.Step != DownloadPhase.Download || value.Progress is not { } progress) return;

            long delta;
            lock (_gate)
            {
                if (_last < 0)
                {
                    _last = progress.Value;
                    return;
                }

                delta = progress.Value - _last;
                if (delta <= 0) return;
                _last = progress.Value;
            }

            sink.Report(delta);
        }
    }
}
