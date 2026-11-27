using System.Diagnostics;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>
/// 管理官方预下载缓存。预下载只保存已校验的加密分卷，正式更新取得密码后才解压。
/// </summary>
public sealed class PreDownloadService : IPreDownloadService, IStagedDataOwner, IDisposable
{

    private readonly IGameSelectionService _selection;
    private readonly IGameRegistry _registry;
    private readonly DownloadHost _host;
    private readonly IGameContentResolver _content;
    private readonly ISettingsService? _settings;
    private readonly ILocalizationService? _localization;
    private readonly IGameStateSink? _sink;
    private readonly ITelemetry? _telemetry;
    private readonly IGameCatalogService? _catalog;

    private readonly StateSignal<PreDownloadPresentation> _presentation;
    private readonly ThrottledPublisher<DownloadState?> _progress;
    private readonly Signal<GameActionRequest> _requests = new();
    private readonly List<IDisposable> _subscriptions = [];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Snapshot> _snapshots = [with(StringComparer.Ordinal)];

    private string? _selectedAppCode;
    private readonly Dictionary<string, Job> _jobs = [with(StringComparer.Ordinal)];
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
        IGameCatalogService? catalog = null)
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
        _catalog = catalog;

        _selectedAppCode = selection.CurrentGame?.AppCode;

        _presentation = new StateSignal<PreDownloadPresentation>(
            ButtonCaptions.Present(_selectedAppCode ?? "", PreDownloadState.None, _localization));

        _progress = new ThrottledPublisher<DownloadState?>(null, host.Options.ProgressInterval);
        _subscriptions.Add(selection.Current.Subscribe(OnSelectionChanged));
        _subscriptions.Add(registry.Installed.Subscribe(OnRegistryChanged));
        if (_localization is not null) _subscriptions.Add(_localization.LanguageChanged.Subscribe(_ => PublishPresentation()));
        if (_catalog is not null) _subscriptions.Add(_catalog.Games.Subscribe(_ => PublishPresentation()));
    }

    public IObservable<PreDownloadPresentation> Presentation => _presentation;

    public IObservable<DownloadState?> Progress => _progress.Observable;

    public IObservable<GameActionRequest> Requests => _requests;

    public PreDownloadState CurrentState => _presentation.Value.State;

    public DownloadState? CurrentProgress => _progress.Value;

    public (PreDownloadState State, DownloadState? Progress) GetStatus(string appCode)
    {
        var inputs = BuildInputs(appCode);
        lock (_gate)
            return (PreDownloadStateMachine.Resolve(inputs), _jobs.GetValueOrDefault(appCode)?.Progress ??
                _snapshots.GetValueOrDefault(appCode)?.SharedProgress);
    }

    public bool IsCheckingArchives
    {
        get
        {
            lock (_gate) return _jobs.Values.Any(static job =>
                job is { Status: OperationStatus.Running, Phase: DownloadPhase.Check });
        }
    }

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

        var root = ResolveRoot(appCode);
        var installedVersion = _registry.Find(appCode)?.Version;
        GameVersionInfo? version = null;
        try
        {
            version = await _content
                .GetPreDownloadAsync(appCode, forceContentRefresh, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { }

        var complete = false;
        var hasStaged = false;
        DownloadState? sharedProgress = null;
        if (root is not null && version?.OfficialPreDownload is { } package &&
            installedVersion == package.SourceVersion &&
            await OfficialStaging.FindCacheIdAsync(root, appCode, package.SourceVersion, cancellationToken)
                .ConfigureAwait(false) is { } uuid &&
            (version.OfficialCacheId is null || version.OfficialCacheId == uuid))
        {
            var shared = OfficialStaging.FindDirectory(root, uuid, "preload");
            complete = shared is not null && OfficialStaging.HasCompleteVolumes(shared, package.Parts);
            if (!complete)
            {
                sharedProgress = await OfficialSdkTransfer.ReadProgressAsync(
                    OfficialStaging.FindDirectory(root, uuid, "predownload"),
                    OfficialSdkTransfer.VersionId(package.SourceVersion, package.TargetVersion),
                    package.Parts, cancellationToken).ConfigureAwait(false);
                hasStaged = sharedProgress is not null || package.Parts.Any(part =>
                    OfficialStaging.FindFile(shared, part.FileName, part.Size, complete: true) is not null);
            }
        }
        else
        {
            version = null;
        }

        var snapshot = new Snapshot
        {
            AppCode = appCode,
            InstallRoot = root,
            Version = version,
            IsComplete = complete,
            HasStaged = hasStaged,
            SharedProgress = sharedProgress,
        };

        lock (_gate)
        {
            if (_disposed || installedVersion != _registry.Find(appCode)?.Version ||
                !string.Equals(root, ResolveRoot(appCode), StringComparison.OrdinalIgnoreCase)) return;
            _snapshots.TryGetValue(appCode, out var previous);
            _snapshots[appCode] = snapshot;
            if (!_jobs.ContainsKey(appCode))
            {
                if (_selectedAppCode == appCode) _progress.PostNow(sharedProgress);
                if (previous?.SharedProgress != sharedProgress)
                    Report(appCode, sharedProgress is null ? OperationStatus.Idle : OperationStatus.Paused, sharedProgress);
            }
        }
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

    public Task<bool> StartForInstallationAsync(InstalledGame expected) => StartAsync(expected.AppCode, expected);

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

    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        _selectedAppCode is { } appCode ? PauseGameAsync(appCode, cancellationToken) : Task.CompletedTask;

    public async Task<bool> PauseGameAsync(string appCode, CancellationToken cancellationToken = default)
    {
        Job? job;
        bool waiting;
        lock (_gate)
        {
            job = _jobs.GetValueOrDefault(appCode);
            if (job is not { IsBusy: true }) return false;
            waiting = job.Status == OperationStatus.Queued;
            if (!waiting && job.Phase != DownloadPhase.Download) return false;

            job.Intent = StopIntent.Pause;
        }

        job.Engine?.Pause();
        if (waiting || job.Engine is null) await job.CancelAsync().ConfigureAwait(false);
        _telemetry?.Event("pre_download_pause", new Dictionary<string, string> { ["app_code"] = job.AppCode });

        if (job.Task is { } stopping) await stopping.WaitAsync(cancellationToken).ConfigureAwait(false);
        return job.Status == OperationStatus.Paused;
    }

    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        Job? job;
        lock (_gate)
        {
            job = SelectedJob();
            if (job is null || job.Status is OperationStatus.Idle or OperationStatus.Completed) return;
            job.Intent = StopIntent.Cancel;
        }

        job.Engine?.Cancel(deletePartialFiles: false);

        await job.CancelAsync().ConfigureAwait(false);

        if (job.Task is { } task)
        {
            try { await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        SetStatus(job, OperationStatus.Idle);
        EndJob(job);
        await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    public bool IsBusy
    {
        get { lock (_gate) return _jobs.Values.Any(static job => job.IsBusy); }
    }

    public Task AbandonStagedWorkAsync(CancellationToken cancellationToken = default) =>
        AbandonStagedWorkAsync(null, cancellationToken);

    public bool IsBusyFor(string appCode)
    {
        lock (_gate) return _jobs.GetValueOrDefault(appCode) is { IsBusy: true };
    }

    public bool HasActiveTransfer(string appCode)
    {
        lock (_gate) return _jobs.GetValueOrDefault(appCode) is { IsBusy: true } job && IsTransfer(job);
    }

    private static bool IsTransfer(Job job) =>
        job.Status == OperationStatus.Queued || job.Phase == DownloadPhase.Download;

    public async Task<bool> StopTransferForUninstallAsync(string appCode, bool allowStop, CancellationToken cancellationToken = default)
    {
        Job? job;
        lock (_gate)
        {
            job = _jobs.GetValueOrDefault(appCode);
            if (job is null) return true;
            if (job.IsBusy && (!allowStop || !IsTransfer(job))) return false;
            job.Intent = StopIntent.Cancel;
        }

        job.Engine?.Cancel(deletePartialFiles: false);
        await job.CancelAsync().ConfigureAwait(false);
        if (job.Task is { } task) await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        SetStatus(job, OperationStatus.Idle);
        EndJob(job);
        return true;
    }

    public async Task AbandonStagedWorkAsync(string? appCode, CancellationToken cancellationToken)
    {
        Job[] jobs;
        lock (_gate)
        {
            jobs = [.. _jobs.Values.Where(job =>
                job.Status != OperationStatus.Running && (appCode is null || job.AppCode == appCode))];
            foreach (var job in jobs) job.Intent = StopIntent.Cancel;
        }

        foreach (var job in jobs)
        {
            await job.CancelAsync().ConfigureAwait(false);
            if (job.Task is { } task) await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            SetStatus(job, OperationStatus.Idle);
            EndJob(job);
        }
    }

    private async Task<bool> StartAsync(string appCode, InstalledGame? expected = null)
    {

        await DrainStoppingJobAsync(appCode).ConfigureAwait(false);

        if (!GameAvailability.FromCatalog(_catalog?.Find(appCode)).AllowsDownload) return false;
        var installed = _registry.Find(appCode);
        if (expected is not null && (installed is null || !installed.HasSameIdentity(expected) ||
            PreDownloadStateMachine.ActionFor(GetStatus(appCode).State) is not (MainButtonAction.Install or MainButtonAction.Resume)))
            return false;

        var job = BeginJob(appCode);
        if (job is null) return false;
        job.InstallRoot = expected?.InstallPath ?? ResolveRoot(appCode);
        job.SourceVersion = installed?.Version;

        var task = RunDetachedAsync(job);
        lock (_gate)
        {
            job.Task = task;
            _lastOperation = task;
        }
        return true;
    }

    private async Task RunDetachedAsync(Job job)
    {

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        try
        {
            if (_host.GameQueue is { } queue)
                await queue.RunAsync(job.AppCode, () => SuspendForQueue(job), () => RunAttemptAsync(job), job.Cts.Token)
                    .ConfigureAwait(false);
            else
                await RunAttemptAsync(job).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(job, job.Intent == StopIntent.Pause ? OperationStatus.Paused : OperationStatus.Idle);
        }
        catch (Exception ex)
        {
            ReportFailure(job, ex.Message, ex is Install.InsufficientDiskSpaceException or Download.InsufficientDiskSpaceException
                ? "error.disk_space" : null);
        }
        finally
        {
            EndJob(job);
        }
    }

    private async Task<bool> RunAttemptAsync(Job job)
    {
        if (!string.Equals(job.InstallRoot, ResolveRoot(job.AppCode), StringComparison.OrdinalIgnoreCase) ||
            job.SourceVersion != _registry.Find(job.AppCode)?.Version ||
            !GameAvailability.FromCatalog(_catalog?.Find(job.AppCode)).AllowsDownload)
        {
            SetStatus(job, OperationStatus.Idle);
            return false;
        }

        using var power = _host.AcquireGameTaskPowerRequest();
        await RunAsync(job).ConfigureAwait(false);
        lock (_gate)
        {
            if (job.Intent != StopIntent.Yield || job.Status != OperationStatus.Queued) return false;
            job.Intent = StopIntent.None;
        }
        return true;
    }

    private void SuspendForQueue(Job job)
    {
        lock (_gate)
        {
            if (job.Status != OperationStatus.Running || job.Phase != DownloadPhase.Download ||
                job.Intent != StopIntent.None || job.Engine is not { } engine) return;
            job.Intent = StopIntent.Yield;
            engine.Pause();
        }
    }

    private async Task RunAsync(Job job)
    {
        SetStatus(job, OperationStatus.Queued);

        var root = job.InstallRoot;
        if (root is null)
        {

            SetStatus(job, OperationStatus.Idle);
            return;
        }

        Snapshot? previous;
        lock (_gate) previous = _snapshots.GetValueOrDefault(job.AppCode);

        var plan = await _content.CheckPreDownloadAsync(job.AppCode, job.Cts.Token).ConfigureAwait(false);
        job.Cts.Token.ThrowIfCancellationRequested();
        if (!string.Equals(root, ResolveRoot(job.AppCode), StringComparison.OrdinalIgnoreCase) ||
            job.SourceVersion != _registry.Find(job.AppCode)?.Version)
        {
            SetStatus(job, OperationStatus.Idle);
            return;
        }

        if (plan is PreDownloadPlan.Expired)
        {
            lock (_gate)
            {
                // 后台刷新可能已经取得下一期计划，只清除本次点击对应的旧快照。
                if (ReferenceEquals(_snapshots.GetValueOrDefault(job.AppCode), previous))
                    _snapshots.Remove(job.AppCode);
            }
            SetStatus(job, OperationStatus.Idle);
            if (!_disposed)
                _requests.OnNext(new GameActionRequest
                {
                    Kind = GameActionRequestKind.Warning,
                    AppCode = job.AppCode,
                    MessageKey = "game.pre_downloading_task_failed",
                });
            return;
        }

        if (plan is not PreDownloadPlan.Available(var version) || version.OfficialPreDownload is not { } package ||
            package.SourceVersion != job.SourceVersion)
        {
            ReportFailure(job, "No valid pre-download plan was returned.",
                "game.network_data_exception_check_game_version_failed");
            return;
        }

        using var installLock = InstallLock.TryAcquire(root) ?? throw new InstallLockedException(root);
        var uuid = await OfficialStaging.FindCacheIdAsync(root, job.AppCode, package.SourceVersion, job.Cts.Token)
            .ConfigureAwait(false);
        if (uuid is null || (version.OfficialCacheId is { } expected && expected != uuid))
            throw new InstallException("The official pre-download plan no longer matches the installation.");

        if (!await StageOfficialAsync(job, package, root, uuid).ConfigureAwait(false)) return;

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
        _telemetry?.Event("pre_download_complete", new Dictionary<string, string>
        {
            ["app_code"] = job.AppCode,
            ["version"] = version.Version,
        });

        SetStatus(job, OperationStatus.Idle);
    }

    private async Task<bool> StageOfficialAsync(
        Job job,
        OfficialPreDownloadPackage package,
        string root,
        string uuid)
    {
        SetStatus(job, OperationStatus.Running);
        var shared = OfficialStaging.ResolveDirectory(root, uuid, "preload") ??
                     throw new InstallException("The official pre-download output directory is unavailable.");
        var pending = new List<OfficialArchivePart>(package.Parts.Count);
        foreach (var part in package.Parts)
        {
            if (await OfficialStaging.FindVerifiedVolumeAsync(shared, part, null, job.Cts.Token).ConfigureAwait(false) is null)
                pending.Add(part);
        }
        if (pending.Count == 0) return true;

        var directory = OfficialStaging.ResolveDirectory(root, uuid, "predownload") ??
                        throw new InstallException("The official pre-download directory is unavailable.");
        var versionId = OfficialSdkTransfer.VersionId(package.SourceVersion, package.TargetVersion);
        var transfer = await OfficialSdkTransfer.OpenAsync(directory, shared, versionId, pending, job.Cts.Token)
            .ConfigureAwait(false);
        var items = pending.Select((part, index) => new DownloadItem
        {
            RelativePath = Path.GetRelativePath(directory, transfer.PartialPath(index)),
            Url = part.Url,
            Size = part.Size,
            Md5 = part.Md5,
            UseDestinationAsPartial = true,
        }).ToArray();

        var session = new DownloadSession
        {
            SessionId = versionId,
            InstallRoot = directory,

            Items = items,
        };

        using var engine = _host.CreateEngine(log: null, verifyFiles: true);
        job.Engine = engine;
        DownloadResult result;
        try
        {
            result = await engine
                .RunAsync(session, new JobProgress(this, job), job.Cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await transfer.SavePausedAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            job.Engine = null;
        }

        switch (result.Outcome)
        {
            case DownloadOutcome.Completed:
                if (await OfficialStaging.FindCacheIdAsync(root, job.AppCode, package.SourceVersion, job.Cts.Token)
                        .ConfigureAwait(false) != uuid)
                    throw new InstallException("The official pre-download cache no longer matches the installation.");
                await transfer.PublishAsync(job.Cts.Token).ConfigureAwait(false);
                return true;
            case DownloadOutcome.Paused:
                await transfer.SavePausedAsync().ConfigureAwait(false);
                SetStatus(job, OperationStatus.Paused);
                return false;
            case DownloadOutcome.Canceled:
                await transfer.SavePausedAsync().ConfigureAwait(false);
                SetStatus(job, OperationStatus.Idle);
                return false;
            default:
                await transfer.SavePausedAsync().ConfigureAwait(false);
                ReportFailure(job, result.Failures.Count > 0
                    ? result.Failures[0].ToString()
                    : "the official pre-load failed with no reported cause");
                return false;
        }
    }

    private Job? BeginJob(string appCode)
    {
        Job? replaced;
        Job job;

        lock (_gate)
        {
            replaced = _jobs.GetValueOrDefault(appCode);
            if (_disposed || replaced is { IsBusy: true } || replaced?.Task is { IsCompleted: false } ||
                _host.GameQueue is null && _jobs.Values.Any(static entry => entry.IsBusy)) return null;
            _jobs[appCode] = job = new Job(appCode) { Progress = replaced?.Progress };
        }

        replaced?.Dispose();
        SetStatus(job, OperationStatus.Queued);
        return job;
    }

    private void EndJob(Job job)
    {
        var drop = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_jobs.GetValueOrDefault(job.AppCode), job))
            {
                drop = true;
            }
            else if (job.Status is OperationStatus.Idle or OperationStatus.Completed)
            {
                _jobs.Remove(job.AppCode);
                drop = true;
            }
        }

        if (drop) job.Dispose();
        PublishPresentation();
    }

    private async Task DrainStoppingJobAsync(string appCode)
    {
        Task? pending;
        lock (_gate)
        {
            pending = _jobs.GetValueOrDefault(appCode) is { IsBusy: false } stopping
                ? stopping.Task
                : null;
        }

        if (pending is null || pending.IsCompleted) return;

        try { await pending.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
    }

    private void SetStatus(Job job, OperationStatus status, string? failureKey = null)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_jobs.GetValueOrDefault(job.AppCode), job)) return;
            if (status == OperationStatus.Paused && job.Intent == StopIntent.Yield)
                status = OperationStatus.Queued;
            job.Status = status;
            job.FailureKey = failureKey;
            if (status is OperationStatus.Idle or OperationStatus.Completed)
            {
                job.Progress = null;
                if (job.AppCode == _selectedAppCode) _progress.PostNow(null);
            }
        }
        Report(job.AppCode, status, job.Progress);
        PublishPresentation();
    }

    private void OnProgress(Job job, DownloadState state)
    {

        if (state.Progress is { To: <= 0 }) return;

        bool phaseChanged;
        lock (_gate)
        {
            if (!ReferenceEquals(_jobs.GetValueOrDefault(job.AppCode), job)) return;
            phaseChanged = job.Phase != state.Step;
            job.Phase = state.Step;
            job.Progress = state;
            if (job.AppCode == _selectedAppCode)
            {
                if (phaseChanged) _progress.PostNow(state);
                else _progress.Post(state);
            }
        }

        if (phaseChanged) PublishPresentation();

        Report(job.AppCode, job.Status, state);
        if (state.Step == DownloadPhase.Download) _host.GameQueue?.YieldIfWaiting(job.AppCode);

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
        lock (_gate)
        {
            _selectedAppCode = game?.AppCode;
            _progress.PostNow(SelectedJob()?.Progress ??
                (game is null ? null : _snapshots.GetValueOrDefault(game.AppCode)?.SharedProgress));
        }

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

        var inputs = BuildInputs(appCode);
        var state = PreDownloadStateMachine.Resolve(inputs);
        var next = ButtonCaptions.Present(appCode, state, _localization);
        if (state == PreDownloadState.DownloadExcept && inputs.FailureKey is { } failure && _localization is not null)
            next = next with { Tooltip = _localization.Get(failure) };

        if (next != _presentation.Value) _presentation.OnNext(next);
    }

    private PreDownloadInputs BuildInputs(string appCode)
    {
        lock (_gate)
        {
            _snapshots.TryGetValue(appCode, out var snapshot);
            var job = _jobs.GetValueOrDefault(appCode);

            return new PreDownloadInputs
            {
                AppCode = appCode,
                IsOffered = snapshot?.Version is not null &&
                    (job is { Status: OperationStatus.Queued or OperationStatus.Running } ||
                     GameAvailability.FromCatalog(_catalog?.Find(appCode)).AllowsDownload),
                IsComplete = snapshot?.IsComplete ?? false,
                HasResumableDownload = snapshot?.HasStaged ?? false,
                Status = job?.Status ?? (snapshot?.SharedProgress is null ? OperationStatus.Idle : OperationStatus.Paused),
                Phase = job?.Phase ?? DownloadPhase.Download,
                FailureKey = job?.FailureKey,
            };
        }
    }

    private string? ResolveRoot(string appCode) =>
        InstallLocations.Resolve(
            _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame! : new Game { AppCode = appCode },
            _registry, _settings);

    private void ReportFailure(Job job, string message, string? messageKey = null)
    {
        var appCode = job.AppCode;
        var key = messageKey ?? "download.predownload_failed_download_game_file_failed";
        SetStatus(job, OperationStatus.Faulted, key);
        _telemetry?.Log(TelemetryLevel.Error, $"[pre-download {appCode}] {message}");
        if (_disposed) return;

        _requests.OnNext(new GameActionRequest
        {
            Kind = GameActionRequestKind.Error,
            AppCode = appCode,
            MessageKey = key,
            Message = message,
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var subscription in _subscriptions) subscription.Dispose();
        _subscriptions.Clear();

        Job[] jobs;
        lock (_gate)
        {
            jobs = [.. _jobs.Values];
            _jobs.Clear();
        }
        foreach (var job in jobs)
        {
            _ = job.CancelAsync();
            if (job.Task is null or { IsCompleted: true }) job.Dispose();
        }

        _progress.Dispose();
        _presentation.Dispose();
        _requests.Dispose();
    }

    private enum StopIntent
    {
        None,
        Yield,
        Pause,
        Cancel,
    }

    private Job? SelectedJob() => _selectedAppCode is { } appCode ? _jobs.GetValueOrDefault(appCode) : null;

    private sealed class Job(string appCode) : IDisposable
    {
        public string AppCode { get; } = appCode;
        public OperationStatus Status { get; set; } = OperationStatus.Queued;
        public DownloadPhase Phase { get; set; } = DownloadPhase.Download;
        public string? FailureKey { get; set; }
        public StopIntent Intent { get; set; } = StopIntent.None;
        public DownloadEngine? Engine { get; set; }
        public DownloadState? Progress { get; set; }
        public string? InstallRoot { get; set; }
        public string? SourceVersion { get; set; }
        public Task? Task { get; set; }
        public CancellationTokenSource Cts { get; } = new();
        public bool IsBusy => Status is OperationStatus.Queued or OperationStatus.Running;

        public async Task CancelAsync()
        {
            try { await Cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => Cts.Dispose();
    }

    private sealed record Snapshot
    {
        public required string AppCode { get; init; }
        public string? InstallRoot { get; init; }
        public GameVersionInfo? Version { get; init; }
        public bool IsComplete { get; init; }
        public bool HasStaged { get; init; }
        public DownloadState? SharedProgress { get; init; }
    }

    private sealed class JobProgress(PreDownloadService owner, Job job) : IProgress<DownloadState>
    {
        public void Report(DownloadState value) => owner.OnProgress(job, value);
    }
}
