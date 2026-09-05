using System.Diagnostics;
using System.Text;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>
/// 管理官方预下载缓存。预下载只保存已校验的加密分卷和身份标记，正式更新阶段才在取得密码后复用并解压。
/// </summary>
public sealed class PreDownloadService : IPreDownloadService, IStagedDataOwner, IDisposable
{

    public const string CompletionMarkerName = "completed";

    public const string IdentityMarkerName = "identity";

    private const int CheckReportInterval = 256;

    private readonly IGameSelectionService _selection;
    private readonly IGameRegistry _registry;
    private readonly DownloadHost _host;
    private readonly IGameContentResolver _content;
    private readonly ISettingsService? _settings;
    private readonly ILocalizationService? _localization;
    private readonly IGameStateSink? _sink;
    private readonly ITelemetry? _telemetry;
    private readonly BootstrapContext? _bootstrap;

    private readonly StateSignal<PreDownloadPresentation> _presentation;
    private readonly ThrottledPublisher<DownloadState?> _progress;
    private readonly Signal<GameActionRequest> _requests = new();
    private readonly List<IDisposable> _subscriptions = [];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Snapshot> _snapshots = new(StringComparer.Ordinal);

    private string? _selectedAppCode;
    private Job? _job;
    private Task _lastOperation = Task.CompletedTask;
    private long _lastClickTicks;
    private bool _disposed;

    public PreDownloadService(
        IGameSelectionService selection,
        IGameRegistry registry,
        DownloadHost host,
        IGameContentResolver? content = null,
        ISettingsService? settings = null,
        ILocalizationService? localization = null,
        IGameStateSink? sink = null,
        ITelemetry? telemetry = null,
        BootstrapContext? bootstrap = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(host);

        _selection = selection;
        _registry = registry;
        _host = host;
        _content = content ?? UnavailableContentResolver.Instance;
        _settings = settings;
        _localization = localization;
        _sink = sink;
        _telemetry = telemetry;
        _bootstrap = bootstrap;

        _selectedAppCode = selection.CurrentGame?.AppCode;

        _presentation = new StateSignal<PreDownloadPresentation>(
            ButtonCaptions.Present(_selectedAppCode ?? "", PreDownloadState.None, _localization));

        _progress = new ThrottledPublisher<DownloadState?>(null, host.Options.ProgressInterval);
        _subscriptions.Add(selection.Current.Subscribe(OnSelectionChanged));
        _subscriptions.Add(registry.Installed.Subscribe(OnRegistryChanged));
    }

    public IObservable<PreDownloadPresentation> Presentation => _presentation;

    public IObservable<DownloadState?> Progress => _progress.Observable;

    public IObservable<GameActionRequest> Requests => _requests;

    public PreDownloadState CurrentState => _presentation.Value.State;

    public DownloadState? CurrentProgress => _progress.Value;

    public Task LastOperation
    {
        get { lock (_gate) return _lastOperation; }
    }

    public async Task RefreshAsync(string? appCode = null, CancellationToken cancellationToken = default)
    {
        await RefreshAsync(appCode, forceContentRefresh: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshAsync(
        string? appCode,
        bool forceContentRefresh,
        CancellationToken cancellationToken)
    {
        appCode ??= _selectedAppCode;
        if (appCode is null) return;

        GameVersionInfo? version = null;
        try
        {
            version = await _content
                .GetPreDownloadAsync(appCode, cancellationToken, forceContentRefresh)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { }

        var root = ResolveRoot(appCode);
        var staging = root is null ? null : InstallLocations.PreDownloadStagingRoot(root);

        var payload = staging is null ? null : InstallPaths.PayloadDirectory(staging);
        var official = version?.OfficialPreDownload;
        var identity = staging is null ? null : ReadIdentity(staging);
        var identityMatches = official is null || identity is not null &&
            string.Equals(identity.Value.SourceVersion, official.SourceVersion, StringComparison.Ordinal) &&
            string.Equals(identity.Value.TargetVersion, official.TargetVersion, StringComparison.Ordinal);
        var snapshot = new Snapshot
        {
            AppCode = appCode,
            InstallRoot = root,
            Version = version,
            IsComplete = version is not null && staging is not null &&
                         identityMatches &&
                         string.Equals(ReadMarker(staging), version.Version, StringComparison.Ordinal) &&
                         (official is null || OfficialPartsHaveExpectedSize(official, payload!)),
            HasStaged = identityMatches && InstallLocations.HasStagedPreDownload(root),
        };

        lock (_gate) _snapshots[appCode] = snapshot;
        PublishPresentation();
    }

    public async Task InvokeAsync(CancellationToken cancellationToken = default)
    {
        var appCode = _selectedAppCode;
        if (appCode is null) return;
        if (!AcceptClick()) return;

        switch (PreDownloadStateMachine.ActionFor(CurrentState))
        {
            case MainButtonAction.Install:
            case MainButtonAction.Resume:
                await StartAsync(appCode).ConfigureAwait(false);
                break;

            case MainButtonAction.Pause:
                await PauseAsync(cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private bool AcceptClick()
    {
        var window = _host.Options.ClickDebounce;
        if (window <= TimeSpan.Zero) return true;

        var now = Stopwatch.GetTimestamp();
        var threshold = (long)(window.TotalSeconds * Stopwatch.Frequency);

        lock (_gate)
        {
            if (_lastClickTicks != 0 && now - _lastClickTicks < threshold) return false;
            _lastClickTicks = now;
        }

        return true;
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        Job? job;
        lock (_gate)
        {
            job = _job;
            if (job is null || job.Status is not (OperationStatus.Running or OperationStatus.Queued))
                return Task.CompletedTask;

            job.Intent = StopIntent.Pause;
        }

        job.Engine?.Pause();
        _telemetry?.Event("pre_download_pause", new Dictionary<string, string> { ["app_code"] = job.AppCode });

        SetStatus(job, OperationStatus.Paused);
        return Task.CompletedTask;
    }

    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        Job? job;
        lock (_gate)
        {
            job = _job;
            if (job is null || job.Status is OperationStatus.Idle or OperationStatus.Completed) return;
            job.Intent = StopIntent.Cancel;
        }

        job.Engine?.Cancel(deletePartialFiles: false);

        try { await job.Cts.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }

        if (job.Task is { } task)
        {
            try { await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        SetStatus(job, OperationStatus.Idle);
        _progress.PostNow(null);
        Report(job.AppCode, OperationStatus.Idle, null);
        await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    public bool IsBusy
    {
        get { lock (_gate) return _job is { Status: OperationStatus.Running or OperationStatus.Queued }; }
    }

    public async Task AbandonStagedWorkAsync(CancellationToken cancellationToken = default)
    {
        Job? job;
        lock (_gate)
        {
            job = _job;
            _job = null;
        }

        if (job is not null)
        {
            job.Engine?.Cancel(deletePartialFiles: false);
            try { await job.Cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        _progress.PostNow(null);
        if (job is not null) Report(job.AppCode, OperationStatus.Idle, null);
        await RefreshAsync(job?.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StartAsync(string appCode)
    {

        await DrainStoppingJobAsync().ConfigureAwait(false);

        var job = BeginJob(appCode);
        if (job is null) return;

        var task = RunDetachedAsync(job);
        lock (_gate)
        {
            job.Task = task;
            _lastOperation = task;
        }
    }

    private async Task RunDetachedAsync(Job job)
    {

        await Task.Yield();

        try
        {
            await RunAsync(job).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(job, job.Intent == StopIntent.Pause ? OperationStatus.Paused : OperationStatus.Idle);
            if (job.Intent != StopIntent.Pause) _progress.PostNow(null);
        }
        catch (Exception ex)
        {
            Fail(job.AppCode, ex.Message);
            SetStatus(job, OperationStatus.Faulted);
        }
        finally
        {
            EndJob(job);
            Report(job.AppCode, job.Status, null);
        }
    }

    private async Task RunAsync(Job job)
    {
        SetStatus(job, OperationStatus.Queued);

        var root = ResolveRoot(job.AppCode);
        if (root is null)
        {

            SetStatus(job, OperationStatus.Idle);
            return;
        }

        var version = await _content
            .GetPreDownloadAsync(job.AppCode, job.Cts.Token, forceRefresh: true)
            .ConfigureAwait(false);
        if (version is null)
        {
            SetStatus(job, OperationStatus.Idle);
            return;
        }

        var staging = InstallLocations.PreDownloadStagingRoot(root);
        var payload = InstallPaths.PayloadDirectory(staging);

        if (version.OfficialPreDownload is { } official)
        {
            if (!PrepareOfficialStaging(job, official, staging)) return;
            await WriteIdentityAsync(
                    staging, official.SourceVersion, official.TargetVersion, job.Cts.Token)
                .ConfigureAwait(false);
            if (!await StageOfficialAsync(job, version, official, root, payload).ConfigureAwait(false)) return;
            if (!await CheckOfficialStagedAsync(job, official, payload).ConfigureAwait(false)) return;
        }
        else
        {
            var manifest = await _content.GetManifestAsync(version, job.Cts.Token).ConfigureAwait(false);
            if (manifest is null || manifest.Count == 0)
            {
                Fail(job.AppCode, $"no usable manifest for the {job.AppCode} pre-load", "error.manifestUnavailable");
                SetStatus(job, OperationStatus.Faulted);
                return;
            }

            if (!await StageAsync(job, version, manifest, root, payload).ConfigureAwait(false)) return;
            if (!CheckStaged(job, manifest, root, payload)) return;
        }

        await WriteMarkerAsync(staging, version.Version, job.Cts.Token).ConfigureAwait(false);

        lock (_gate)
        {
            _snapshots[job.AppCode] = new Snapshot
            {
                AppCode = job.AppCode,
                InstallRoot = root,
                Version = version,
                IsComplete = true,
                HasStaged = true,
            };
        }

        SetStatus(job, OperationStatus.Completed);
        _progress.PostNow(null);
        _telemetry?.Event("pre_download_complete", new Dictionary<string, string>
        {
            ["app_code"] = job.AppCode,
            ["version"] = version.Version,
        });

        SetStatus(job, OperationStatus.Idle);
    }

    private bool PrepareOfficialStaging(
        Job job,
        OfficialPreDownloadPackage package,
        string staging)
    {
        var existing = ReadIdentity(staging);
        if (existing is null && !DurableFile.DirectoryExists(staging)) return true;
        if (existing is not null &&
            string.Equals(existing.Value.SourceVersion, package.SourceVersion, StringComparison.Ordinal) &&
            string.Equals(existing.Value.TargetVersion, package.TargetVersion, StringComparison.Ordinal))
        {
            return true;
        }

        if (DurableFile.TryDeleteDirectory(staging)) return true;

        Fail(job.AppCode, "the previous pre-download cache could not be cleared");
        SetStatus(job, OperationStatus.Faulted);
        return false;
    }

    private async Task<bool> StageAsync(Job job, GameVersionInfo version, GameManifest manifest, string root, string payload)
    {
        var items = TransferPlan.Build(manifest, version.FileUrlPrefix, root, payload);

        SetStatus(job, OperationStatus.Running);
        if (items.Count == 0) return true;

        var session = new DownloadSession
        {
            SessionId = TransferPlan.SessionIdFor(job.AppCode, version),
            InstallRoot = payload,
            StateDirectory = InstallPaths.StateDirectory(root),
            Items = items,
        };

        using var engine = _host.CreateEngine();
        job.Engine = engine;

        DownloadResult result;
        try
        {
            result = await engine
                .RunAsync(session, new JobProgress(this, job), job.Cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            job.Engine = null;
        }

        switch (result.Outcome)
        {
            case DownloadOutcome.Completed:
                return true;

            case DownloadOutcome.Paused:
                SetStatus(job, OperationStatus.Paused);
                return false;

            case DownloadOutcome.Canceled:
                SetStatus(job, OperationStatus.Idle);
                _progress.PostNow(null);
                return false;

            default:
                Fail(job.AppCode, result.Failures.Count > 0
                    ? result.Failures[0].ToString()
                    : "the pre-load failed with no reported cause");
                SetStatus(job, OperationStatus.Faulted);
                return false;
        }
    }

    private async Task<bool> StageOfficialAsync(
        Job job,
        GameVersionInfo version,
        OfficialPreDownloadPackage package,
        string root,
        string payload)
    {
        var items = package.Parts.Select(static part => new DownloadItem
        {
            RelativePath = part.FileName,
            Url = part.Url,
            Size = part.Size,
            Md5 = part.Md5,
        }).ToArray();

        SetStatus(job, OperationStatus.Running);
        var session = new DownloadSession
        {
            SessionId = TransferPlan.SessionIdFor(job.AppCode, version) + "-official-v2",
            InstallRoot = payload,
            StateDirectory = InstallPaths.StateDirectory(root),
            Items = items,
        };

        using var engine = _host.CreateEngine();
        job.Engine = engine;
        DownloadResult result;
        try
        {
            result = await engine
                .RunAsync(session, new JobProgress(this, job), job.Cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            job.Engine = null;
        }

        switch (result.Outcome)
        {
            case DownloadOutcome.Completed:
                return true;
            case DownloadOutcome.Paused:
                SetStatus(job, OperationStatus.Paused);
                return false;
            case DownloadOutcome.Canceled:
                SetStatus(job, OperationStatus.Idle);
                _progress.PostNow(null);
                return false;
            default:
                Fail(job.AppCode, result.Failures.Count > 0
                    ? result.Failures[0].ToString()
                    : "the official pre-load failed with no reported cause");
                SetStatus(job, OperationStatus.Faulted);
                return false;
        }
    }

    private async Task<bool> CheckOfficialStagedAsync(
        Job job, OfficialPreDownloadPackage package, string payload)
    {
        var total = package.Parts.Sum(static part => part.Size);
        long verified = 0;
        foreach (var part in package.Parts)
        {
            job.Cts.Token.ThrowIfCancellationRequested();
            var path = Path.Combine(payload, part.FileName);
            if (DurableFile.LengthOf(path) != part.Size)
            {
                Fail(job.AppCode, $"the official pre-load volume '{part.FileName}' has the wrong size");
                SetStatus(job, OperationStatus.Faulted);
                _progress.PostNow(null);
                return false;
            }

            if (part.Md5 is { Length: 32 })
            {
                var actual = await DurableFile.TryComputeMd5Async(
                    path, null, job.Cts.Token).ConfigureAwait(false);
                if (!string.Equals(actual, part.Md5, StringComparison.OrdinalIgnoreCase))
                {
                    Fail(job.AppCode, $"the official pre-load volume '{part.FileName}' failed MD5 verification");
                    SetStatus(job, OperationStatus.Faulted);
                    _progress.PostNow(null);
                    return false;
                }
            }

            verified += part.Size;
            ReportCheck(job, verified, total);
        }

        ReportCheck(job, total, total);
        return true;
    }

    private static bool OfficialPartsHaveExpectedSize(
        OfficialPreDownloadPackage package,
        string payload)
    {
        foreach (var part in package.Parts)
        {
            if (DurableFile.LengthOf(Path.Combine(payload, part.FileName)) != part.Size) return false;
        }

        return true;
    }

    private bool CheckStaged(Job job, GameManifest manifest, string root, string payload)
    {
        var total = manifest.TotalSize;
        long verified = 0;
        var index = 0;

        foreach (var file in manifest.Files)
        {
            job.Cts.Token.ThrowIfCancellationRequested();

            var stagedPath = Path.Combine(payload, file.Path.Replace('/', Path.DirectorySeparatorChar));
            var installedPath = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));

            if (DurableFile.LengthOf(stagedPath) != file.Size && DurableFile.LengthOf(installedPath) != file.Size)
            {
                Fail(job.AppCode, $"the staged pre-load is missing or short at '{file.Path}'");
                SetStatus(job, OperationStatus.Faulted);
                _progress.PostNow(null);
                return false;
            }

            verified += file.Size;

            if (++index % CheckReportInterval == 0) ReportCheck(job, verified, total);
        }

        ReportCheck(job, total, total);
        return true;
    }

    private void ReportCheck(Job job, long value, long total) =>
        OnProgress(job, new DownloadState
        {
            Step = DownloadPhase.Check,
            Progress = new DownloadProgress { From = 0, To = total, Value = value },
        });

    private Job? BeginJob(string appCode)
    {
        Job? replaced;

        lock (_gate)
        {
            if (_job is { Status: OperationStatus.Running or OperationStatus.Queued }) return null;

            replaced = _job;
            _job = new Job(appCode);
        }

        replaced?.Dispose();
        return _job;
    }

    private void EndJob(Job job)
    {
        var drop = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_job, job))
            {
                drop = true;
            }
            else if (job.Status is OperationStatus.Idle or OperationStatus.Completed)
            {
                _job = null;
                drop = true;
            }
        }

        if (drop) job.Dispose();
        PublishPresentation();
    }

    private async Task DrainStoppingJobAsync()
    {
        Task? pending;
        lock (_gate)
        {
            pending = _job is { Status: not (OperationStatus.Running or OperationStatus.Queued) } stopping
                ? stopping.Task
                : null;
        }

        if (pending is null || pending.IsCompleted) return;

        try { await pending.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
    }

    private void SetStatus(Job job, OperationStatus status)
    {
        lock (_gate) job.Status = status;
        PublishPresentation();
    }

    private void OnProgress(Job job, DownloadState state)
    {

        if (state.Progress is { To: <= 0 }) return;

        bool phaseChanged;
        lock (_gate)
        {
            phaseChanged = job.Phase != state.Step;
            job.Phase = state.Step;
        }

        if (phaseChanged) PublishPresentation();

        Report(job.AppCode, job.Status, state);

        if (!string.Equals(job.AppCode, _selectedAppCode, StringComparison.Ordinal)) return;

        if (phaseChanged) _progress.PostNow(state);
        else _progress.Post(state);
    }

    private void Report(string appCode, OperationStatus status, DownloadState? state) =>
        _sink?.ReportGameState(appCode, RailStateFor(appCode, status, state), state, isPreDownload: true);

    private GameState RailStateFor(string appCode, OperationStatus status, DownloadState? state) => status switch
    {
        OperationStatus.Queued => GameState.Queue,
        OperationStatus.Running => GameState.Download,
        OperationStatus.Paused => GameState.Pause,
        OperationStatus.Faulted => GameState.Except,

        _ => state is not null ? GameState.Download
            : _registry.Find(appCode) is not null ? GameState.Installed
            : GameState.Uninstalled,
    };

    private void OnSelectionChanged(Game? game)
    {
        _selectedAppCode = game?.AppCode;

        var running = false;
        lock (_gate) running = _job is not null && string.Equals(_job.AppCode, _selectedAppCode, StringComparison.Ordinal);
        if (!running) _progress.PostNow(null);

        PublishPresentation();

        if (game is not null) _ = RefreshAsync(game.AppCode, CancellationToken.None);
    }

    private void OnRegistryChanged(IReadOnlyList<InstalledGame> installed)
    {
        _ = installed;
        var appCode = _selectedAppCode;
        if (appCode is not null)
        {
            lock (_gate) _snapshots.Remove(appCode);
            _ = RefreshAsync(appCode, forceContentRefresh: true, cancellationToken: CancellationToken.None);
        }
    }

    private void PublishPresentation()
    {
        if (_disposed) return;

        var appCode = _selectedAppCode;
        if (appCode is null) return;

        var state = PreDownloadStateMachine.Resolve(BuildInputs(appCode));
        var next = ButtonCaptions.Present(appCode, state, _localization);

        if (next != _presentation.Value) _presentation.OnNext(next);
    }

    private PreDownloadInputs BuildInputs(string appCode)
    {
        lock (_gate)
        {
            _snapshots.TryGetValue(appCode, out var snapshot);
            var job = _job is not null && string.Equals(_job.AppCode, appCode, StringComparison.Ordinal) ? _job : null;

            return new PreDownloadInputs
            {
                AppCode = appCode,
                IsOffered = snapshot?.Version is not null,
                IsComplete = snapshot?.IsComplete ?? false,
                HasResumableDownload = snapshot?.HasStaged ?? false,
                Status = job?.Status ?? OperationStatus.Idle,
                Phase = job?.Phase ?? DownloadPhase.Download,
            };
        }
    }

    private string? ResolveRoot(string appCode) =>
        InstallLocations.Resolve(
            _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame! : new Game { AppCode = appCode },
            _registry, _settings, _bootstrap);

    public static string? ReadMarker(string stagingRoot)
    {
        var path = Path.Combine(stagingRoot, CompletionMarkerName);

        try
        {
            return DurableFile.Exists(path) ? File.ReadAllText(LongPath.Io(path)).Trim() : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static (string SourceVersion, string TargetVersion)? ReadIdentity(string stagingRoot)
    {
        var path = Path.Combine(stagingRoot, IdentityMarkerName);

        try
        {
            if (!DurableFile.Exists(path)) return null;
            var lines = File.ReadAllLines(LongPath.Io(path));
            if (lines.Length != 2 || string.IsNullOrWhiteSpace(lines[0]) || string.IsNullOrWhiteSpace(lines[1]))
                return null;
            return (lines[0].Trim(), lines[1].Trim());
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static async Task WriteMarkerAsync(string stagingRoot, string version, CancellationToken ct)
    {
        try
        {
            await DurableFile
                .WriteAllBytesAtomicAsync(
                    Path.Combine(stagingRoot, CompletionMarkerName), Encoding.UTF8.GetBytes(version), ct)
                .ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static Task WriteIdentityAsync(
        string stagingRoot,
        string sourceVersion,
        string targetVersion,
        CancellationToken ct) =>
        DurableFile.WriteAllBytesAtomicAsync(
            Path.Combine(stagingRoot, IdentityMarkerName),
            Encoding.UTF8.GetBytes(sourceVersion + "\n" + targetVersion),
            ct);

    private void Fail(string appCode, string message, string? messageKey = null)
    {
        _telemetry?.Log(TelemetryLevel.Error, $"[pre-download {appCode}] {message}");
        if (_disposed) return;

        _requests.OnNext(new GameActionRequest
        {
            Kind = GameActionRequestKind.Error,
            AppCode = appCode,
            MessageKey = messageKey ?? "error.operationFailed",
            Message = message,
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var subscription in _subscriptions) subscription.Dispose();
        _subscriptions.Clear();

        lock (_gate)
        {
            _job?.Engine?.Cancel();
            _job?.Dispose();
            _job = null;
        }

        _progress.Dispose();
        _presentation.Dispose();
        _requests.Dispose();
    }

    private enum StopIntent
    {
        None,
        Pause,
        Cancel,
    }

    private sealed class Job(string appCode) : IDisposable
    {
        public string AppCode { get; } = appCode;
        public OperationStatus Status { get; set; } = OperationStatus.Queued;
        public DownloadPhase Phase { get; set; } = DownloadPhase.Download;
        public StopIntent Intent { get; set; } = StopIntent.None;
        public DownloadEngine? Engine { get; set; }
        public Task? Task { get; set; }
        public CancellationTokenSource Cts { get; } = new();

        public void Dispose() => Cts.Dispose();
    }

    private sealed record Snapshot
    {
        public required string AppCode { get; init; }
        public string? InstallRoot { get; init; }
        public GameVersionInfo? Version { get; init; }
        public bool IsComplete { get; init; }
        public bool HasStaged { get; init; }
    }

    private sealed class JobProgress(PreDownloadService owner, Job job) : IProgress<DownloadState>
    {
        public void Report(DownloadState value) => owner.OnProgress(job, value);
    }
}
