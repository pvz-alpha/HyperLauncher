using System.Diagnostics;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>
/// 主游戏操作编排器。它选择安装、更新、校验、修复或启动路径，并将底层进度规整为主按钮和游戏栏可消费的状态流。
/// </summary>
public sealed class GameActionService : IGameActionService, IStagedDataOwner, IDisposable
{
    private readonly IGameSelectionService _selection;
    private readonly IGameRegistry _registry;
    private readonly IGameContentResolver _content;
    private readonly GameActionSnapshotReader _snapshotReader;
    private readonly DownloadHost _host;
    private readonly IPatchApplier _patchApplier;
    private readonly ISettingsService? _settings;
    private readonly ILocalizationService? _localization;
    private readonly IAccountService? _account;
    private readonly IGameProcessLauncher? _launcher;
    private readonly IGameStateSink? _sink;
    private readonly IIntegrityService? _integrity;
    private readonly ITelemetry? _telemetry;
    private readonly IGameCatalogService? _catalog;

    private readonly StateSignal<MainButtonPresentation> _presentation;
    private readonly ThrottledPublisher<DownloadState?> _progress;
    private readonly ThrottledPublisher<RailUpdate?> _rail;
    private readonly Signal<GameActionRequest> _requests = new();
    private readonly List<IDisposable> _subscriptions = [];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, GameSnapshot> _snapshots = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, GameAvailability> _availability = [with(StringComparer.Ordinal)];

    private string? _selectedAppCode;
    private readonly Dictionary<string, Job> _jobs = [with(StringComparer.Ordinal)];
    private Task _lastOperation = Task.CompletedTask;
    private long _lastClickTicks;
    private long _registryRevision;
    private bool _disposed;

    public GameActionService(
        IGameSelectionService selection,
        IGameRegistry registry,
        DownloadHost host,
        IGameContentResolver? content = null,
        ISettingsService? settings = null,
        ILocalizationService? localization = null,
        IAccountService? account = null,
        IGameProcessLauncher? launcher = null,
        IGameStateSink? sink = null,
        IIntegrityService? integrity = null,
        ITelemetry? telemetry = null,
        IGameCatalogService? catalog = null,
        IPatchApplier? patchApplier = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(host);

        _selection = selection;
        _registry = registry;
        _host = host;
        _patchApplier = patchApplier ?? new ManagedSingleStreamPatchApplier();
        _content = content ?? UnavailableContentResolver.Instance;
        _snapshotReader = new GameActionSnapshotReader(registry, _content);
        _settings = settings;
        _localization = localization;
        _account = account;
        _launcher = launcher;
        _sink = sink;
        _integrity = integrity;
        _telemetry = telemetry;
        _catalog = catalog;

        _selectedAppCode = selection.CurrentGame?.AppCode;

        _presentation = new StateSignal<MainButtonPresentation>(
            ButtonCaptions.Present(_selectedAppCode ?? "", MainButtonState.DownloadGame, _localization));

        _progress = new ThrottledPublisher<DownloadState?>(null, host.Options.ProgressInterval);

        _rail = new ThrottledPublisher<RailUpdate?>(
            null,
            TimeSpan.FromMilliseconds(Math.Max(250, host.Options.ProgressInterval.TotalMilliseconds * 2)));

        _subscriptions.Add(_rail.Observable.Subscribe(update =>
        {
            if (update is { } value) _sink?.ReportGameState(value.AppCode, value.State, value.Download, value.IsPreDownload);
        }));

        _subscriptions.Add(selection.Current.Subscribe(OnSelectionChanged));
        _subscriptions.Add(_registry.Installed.Subscribe(OnRegistryChanged));
        if (_localization is not null) _subscriptions.Add(_localization.LanguageChanged.Subscribe(_ => PublishPresentation()));
        if (_catalog is not null) _subscriptions.Add(_catalog.Games.Subscribe(_ => PublishPresentation()));
        if (_account is not null) _subscriptions.Add(_account.User.Subscribe(_ => PublishPresentation()));

        if (_launcher is not null)
        {
            _subscriptions.Add(_launcher.Running.Subscribe(_ => PublishPresentation()));
            _subscriptions.Add(_launcher.Exited.Subscribe(_ => PublishPresentation()));
        }
    }

    public IObservable<MainButtonPresentation> Presentation => _presentation;

    public IObservable<DownloadState?> Progress => _progress.Observable;

    public IObservable<GameActionRequest> Requests => _requests;

    public MainButtonState CurrentState => _presentation.Value.State;

    public DownloadState? CurrentProgress => _progress.Value;

    public (MainButtonState State, DownloadState? Progress) GetStatus(string appCode)
    {
        var inputs = BuildInputs(appCode);
        lock (_gate)
            return (MainButtonStateMachine.Resolve(inputs), _jobs.GetValueOrDefault(appCode)?.Progress ??
                _snapshots.GetValueOrDefault(appCode)?.SharedProgress);
    }

    public GameUpdateStatus CurrentUpdateStatus =>
        _selectedAppCode is { } appCode ? GetUpdateStatus(appCode) : GameUpdateStatus.Unknown;

    public GameUpdateStatus GetUpdateStatus(string appCode)
    {
        lock (_gate)
            return _snapshots.GetValueOrDefault(appCode)?.UpdateStatus ?? GameUpdateStatus.Unknown;
    }

    public Task LastOperation
    {
        get { lock (_gate) return _lastOperation; }
    }

    public void SetAvailability(string appCode, GameAvailability availability)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ArgumentNullException.ThrowIfNull(availability);

        lock (_gate) _availability[appCode] = availability;
        PublishPresentation();
    }

    public async Task RefreshAsync(string? appCode = null, CancellationToken cancellationToken = default)
    {
        appCode ??= _selectedAppCode;
        if (appCode is null) return;

        var registryRevision = Volatile.Read(ref _registryRevision);
        var game = _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame : null;
        var snapshot = await _snapshotReader.ReadAsync(appCode, ResolveRoot(appCode, game), cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            if (_disposed || registryRevision != _registryRevision ||
                !string.Equals(snapshot.InstallRoot, ResolveRoot(appCode, game), StringComparison.OrdinalIgnoreCase)) return;
            _snapshots.TryGetValue(appCode, out var previous);
            if (snapshot is { IsInstalled: true, UpdateStatus: GameUpdateStatus.Unknown } &&
                previous is { IsInstalled: true } && previous.InstalledVersion == snapshot.InstalledVersion &&
                string.Equals(previous.InstallRoot, snapshot.InstallRoot, StringComparison.OrdinalIgnoreCase))
            {
                snapshot = snapshot with { UpdateStatus = previous.UpdateStatus };
            }
            _snapshots[appCode] = snapshot;
            if (!_jobs.ContainsKey(appCode))
            {
                if (_selectedAppCode == appCode) _progress.PostNow(snapshot.SharedProgress);
                if (previous?.SharedProgress != snapshot.SharedProgress)
                {
                    var state = snapshot.SharedProgress is not null ? GameState.Pause
                        : snapshot.IsInstalled ? GameState.Installed : GameState.Uninstalled;
                    _rail.PostNow(new RailUpdate(appCode, state, snapshot.SharedProgress, false));
                }
            }
        }
        PublishPresentation();
    }

    public async Task InvokeAsync(CancellationToken cancellationToken = default)
    {
        var appCode = _selectedAppCode;
        if (appCode is null) return;

        if (!AcceptClick()) return;

        var state = CurrentState;
        var action = MainButtonStateMachine.ActionFor(state);

        switch (action)
        {
            case MainButtonAction.Install:
                await StartAsync(appCode, LauncherOperation.Install, cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Update:
                await StartUpdateAsync(appCode, cancellationToken: cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Resume:
                await ResumeGameAsync(appCode, cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Repair:
                await StartAsync(appCode, LauncherOperation.Repair, cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Pause:
                await PauseAsync(cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Launch:
                await LaunchAsync(appCode, cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.SignIn:
                Request(GameActionRequestKind.SignIn, appCode);
                break;

            case MainButtonAction.Purchase:
                Request(GameActionRequestKind.Purchase, appCode);
                break;

            case MainButtonAction.Book:
                if (_settings is null)
                {
                    Request(GameActionRequestKind.Book, appCode);
                    break;
                }
                if (MainButtonStateMachine.Resolve(BuildInputs(appCode)) != MainButtonState.Unbook) break;
                await _settings.UpdateGameAsync(appCode, static current => current with { IsBooked = true },
                    cancellationToken).ConfigureAwait(false);
                PublishPresentation();
                break;
        }
    }

    // 普通 ZIP 的 package_size 不可信时需要一次 HEAD；确认框不能因 CDN 慢而迟迟不出现。
    private static readonly TimeSpan EstimateProbeTimeout = TimeSpan.FromSeconds(5);

    public async Task<UpdateEstimate?> EstimateUpdateAsync(CancellationToken cancellationToken = default)
    {
        var appCode = _selectedAppCode;
        if (appCode is null) return null;

        // 官方 _CanShowDlg：只在真正发起更新时弹窗；下载暂停/异常、修复或已有任务时直接继续原流程。
        if (MainButtonStateMachine.ActionFor(CurrentState) != MainButtonAction.Update) return null;
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(appCode) is { Status: not (OperationStatus.Idle or OperationStatus.Completed) })
                return null;
            if (_snapshots.TryGetValue(appCode, out var snapshot) && snapshot.NeedsRepair) return null;
        }

        var game = _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame : null;
        var root = ResolveRoot(appCode, game);
        if (root is null) return null;

        try
        {
            var version = await _content.GetLatestAsync(appCode, cancellationToken).ConfigureAwait(false);
            if (version is null) return null;

            var staging = InstallPaths.DefaultStagingRoot(root);
            if (version.OfficialPatch is { } package)
            {
                var currentCache = await OfficialStaging.FindCacheIdAsync(root, appCode, package.SourceVersion,
                    cancellationToken).ConfigureAwait(false);
                var officialPreload = currentCache is not null &&
                                      (version.OfficialCacheId is null || currentCache == version.OfficialCacheId)
                    ? OfficialStaging.FindDirectory(root, currentCache, "preload") : null;
                var probed = package.Parts.Count == 0
                    ? await ProbeRegularPackageAsync(package, cancellationToken).ConfigureAwait(false) : null;
                return GameInstaller.EstimateOfficialUpdate(appCode, package, root, root, probed, officialPreload);
            }

            var manifest = await _content.GetManifestAsync(version, cancellationToken).ConfigureAwait(false);
            if (manifest is null || manifest.Count == 0) return null;

            var items = TransferPlan.Build(manifest, version.FileUrlPrefix, root, InstallPaths.PayloadDirectory(staging));
            return GameInstaller.EstimateManifestUpdate(
                appCode, version.Version, root, staging, items.Sum(static item => Math.Max(0, item.Size)));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                                       InstallException or TimeoutException)
        {
            // 估算失败不应挡住更新：返回 null 让调用方按原流程继续，真正的错误由安装器报告。
            _telemetry?.Event("update_estimate_failed", new Dictionary<string, string>
            {
                ["app_code"] = appCode,
                ["error"] = ex.GetType().Name,
            });
            return null;
        }
    }

    private async Task<long?> ProbeRegularPackageAsync(
        OfficialPatchPackage package, CancellationToken cancellationToken)
    {
        if (package.RegularPackage is not { IsSizeAuthoritative: false } regular) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EstimateProbeTimeout);
        using var downloader = _host.CreateFileDownloader();
        if (downloader is not IFileSizeProbe probe) return null;

        try
        {
            return await probe.TryGetSizeAsync(regular.Url, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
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

    private LauncherOperation ResumeOperationFor(string appCode)
    {
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(appCode) is { Operation: not LauncherOperation.None } job)
            {
                return job.Operation;
            }

            if (_snapshots.TryGetValue(appCode, out var snapshot))
            {
                if (snapshot.NeedsRepair && snapshot.SharedProgress is null) return LauncherOperation.Repair;
                if (snapshot is { IsInstalled: true, UpdateStatus: GameUpdateStatus.UpdateAvailable })
                    return LauncherOperation.Update;
            }
        }

        return LauncherOperation.Install;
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
            if (job is not { Status: OperationStatus.Queued or OperationStatus.Running }) return false;
            waiting = job.Status == OperationStatus.Queued;
            if (!waiting && job.Phase != DownloadPhase.Download) return false;

            job.Intent = StopIntent.Pause;
        }

        job.Engine?.Pause();
        job.Downloader?.Pause();
        if (waiting || job.Engine is null && job.Downloader is null)
            await job.CancelAsync().ConfigureAwait(false);
        _telemetry?.Event("download_pause", new Dictionary<string, string> { ["app_code"] = job.AppCode });

        if (job.Task is { } stopping) await stopping.WaitAsync(cancellationToken).ConfigureAwait(false);
        return job.Status == OperationStatus.Paused;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        var appCode = _selectedAppCode;
        return appCode is null ? Task.CompletedTask : ResumeGameAsync(appCode, cancellationToken);
    }

    public Task<bool> ResumeRegisteredDownloadAsync(string appCode, MainButtonState expected,
        CancellationToken cancellationToken = default) =>
        GetStatus(appCode).State == expected && MainButtonStateMachine.ActionFor(expected) == MainButtonAction.Resume
            ? ResumeGameAsync(appCode, cancellationToken)
            : Task.FromResult(false);

    private Task<bool> ResumeGameAsync(string appCode, CancellationToken cancellationToken)
    {
        bool queued;
        lock (_gate)
        {
            queued = _jobs.GetValueOrDefault(appCode)?.Status == OperationStatus.Queued;
        }
        if (queued)
        {
            _host.GameQueue?.Prioritize(appCode);
            return Task.FromResult(true);
        }

        return StartAsync(appCode, ResumeOperationFor(appCode), cancellationToken);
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
        job.Downloader?.Cancel(deletePartialFiles: false);

        await job.CancelAsync().ConfigureAwait(false);

        if (job.Task is { } task)
        {
            try
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        SetStatus(job, OperationStatus.Idle);
        EndJob(job);
        await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    public Task UninstallAsync(string appCode, CancellationToken cancellationToken = default) =>
        UninstallCoreAsync(appCode, expected: null, cancellationToken);

    /// <summary>只卸载确认时的那份安装，并返回这份安装的操作结果。</summary>
    public Task<bool> TryUninstallAsync(InstalledGame expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return UninstallCoreAsync(expected.AppCode, expected, cancellationToken);
    }

    private async Task<bool> UninstallCoreAsync(string appCode, InstalledGame? expected, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);

        var game = _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame : null;
        var root = ResolveRoot(appCode, game);
        if (root is null || await IsGameRunningAsync(appCode, cancellationToken).ConfigureAwait(false)) return false;
        if (expected is not null &&
            (!string.Equals(root, expected.InstallPath, StringComparison.OrdinalIgnoreCase) ||
             _registry.Find(appCode) is not { } current || !expected.HasSameIdentity(current)))
            return false;

        if (InstallLocations.IsOfficialLauncherPath(root))
        {
            ReportUninstallFailure("refusing to uninstall from the official launcher's directory");
            return false;
        }

        var job = BeginJob(appCode, LauncherOperation.Uninstall);
        if (job is null) return false;

        try
        {
            SetStatus(job, OperationStatus.Running);

            var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());
            await installer
                .UninstallAsync(new UninstallRequest { InstallRoot = root, RunGameUninstallComponent = true },
                    ProgressFor<InstallProgress>(job), job.Cts.Token)
                .ConfigureAwait(false);

            if (expected is null || _registry.Find(appCode) is { } remaining && expected.HasSameIdentity(remaining))
                await _registry.UnregisterAsync(appCode, CancellationToken.None).ConfigureAwait(false);
            _rail.PostNow(new RailUpdate(appCode,
                _registry.Find(appCode) is null ? GameState.Uninstalled : GameState.Installed, null, false));
            SetStatus(job, OperationStatus.Idle);
            return true;
        }
        catch (Exception ex) when (ex is InstallException or IOException or UnauthorizedAccessException)
        {
            ReportUninstallFailure(ex.Message);
            SetStatus(job, OperationStatus.Faulted);
            return false;
        }
        finally
        {
            EndJob(job);
            await RefreshAsync(appCode, CancellationToken.None).ConfigureAwait(false);
        }

        void ReportUninstallFailure(string message)
        {
            if (expected is null) Fail(appCode, message, "gameresource.uninstall_game_failed");
            else _telemetry?.Log(TelemetryLevel.Error, $"[{appCode}] {message}");
        }
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate) return _jobs.Values.Any(static job => job.IsBusy);
        }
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
        job.Downloader?.Cancel(deletePartialFiles: false);
        await job.CancelAsync().ConfigureAwait(false);
        if (job.Task is { } task) await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        SetStatus(job, OperationStatus.Idle);
        EndJob(job);
        return true;
    }

    private static bool IsTransfer(Job job) =>
        job.Operation is LauncherOperation.Install or LauncherOperation.Update &&
        (job.Status == OperationStatus.Queued || job.Phase == DownloadPhase.Download);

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

    public Task<bool> StartUpdateAsync(
        string appCode, string? confirmedTargetVersion = null, CancellationToken cancellationToken = default) =>
        StartUpdateCoreAsync(appCode, confirmedTargetVersion, expected: null, cancellationToken);

    public Task<bool> StartUpdateForInstallationAsync(
        InstalledGame expected, string? confirmedTargetVersion, CancellationToken cancellationToken = default) =>
        StartUpdateCoreAsync(expected.AppCode, confirmedTargetVersion, expected, cancellationToken);

    private async Task<bool> StartUpdateCoreAsync(
        string appCode, string? confirmedTargetVersion, InstalledGame? expected, CancellationToken cancellationToken)
    {
        if (appCode != _selectedAppCode || CurrentState != MainButtonState.UpdateGame) return false;
        GameVersionInfo? confirmedVersion = null;
        if (confirmedTargetVersion is not null)
        {
            confirmedVersion = await _content.GetLatestAsync(appCode, cancellationToken).ConfigureAwait(false);
            if (confirmedVersion?.Version != confirmedTargetVersion) return false;
        }
        return await StartAsync(appCode, LauncherOperation.Update, cancellationToken, requiresUpdateState: true,
            confirmedVersion, expected).ConfigureAwait(false);
    }

    public async Task<DiskSpacePlan?> EstimateInstallAsync(
        string appCode, string root, CancellationToken cancellationToken = default)
    {
        var version = await _content.GetInstallAsync(appCode, root, cancellationToken).ConfigureAwait(false);
        if (version is null) return null;
        // 官方首次安装弹窗使用 pkg.total_size。缺少总量时才读取文件清单进行估算。
        var required = version.TotalBytes;
        if (required <= 0)
        {
            var manifest = await _content.GetManifestAsync(version, cancellationToken).ConfigureAwait(false);
            if (manifest is null) return null;
            required = GameInstaller.FullInstallPayloadBytes(manifest, version.Packages, required);
        }
        var resume = await OfficialStaging.ReadFullInstallProgressAsync(
            root, version.OfficialCacheId, version.Version, version.Packages, cancellationToken).ConfigureAwait(false);
        var staging = version.OfficialCacheId is not null && version.Packages is { Count: > 0 }
            ? root : InstallPaths.DefaultStagingRoot(root);
        return DiskSpace.Plan(staging, root,
            Math.Max(0, required - (resume?.Progress?.Value ?? 0)), includeMargin: version.TotalBytes <= 0);
    }

    public async Task<bool> StartInstallAsync(string appCode, string root, CancellationToken cancellationToken = default)
    {
        if (appCode != _selectedAppCode || CurrentState != MainButtonState.DownloadGame || _settings is null ||
            InstallLocations.CheckNewInstallPath(root, appCode) != InstallPathIssue.None) return false;
        await _settings.UpdateGameAsync(appCode, settings => settings with { InstallPath = root }, cancellationToken)
            .ConfigureAwait(false);
        if (appCode != _selectedAppCode) return false;
        return await StartAsync(appCode, LauncherOperation.Install, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StartAsync(
        string appCode, LauncherOperation operation, CancellationToken cancellationToken, bool requiresUpdateState = false,
        GameVersionInfo? confirmedVersion = null, InstalledGame? expected = null)
    {
        await DrainStoppingJobAsync(appCode, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var inputs = BuildInputs(appCode);
        if (!inputs.Availability.AllowsDownload) return false;
        if (requiresUpdateState && (_selectedAppCode != appCode ||
            MainButtonStateMachine.Resolve(inputs) != MainButtonState.UpdateGame)) return false;
        if (operation == LauncherOperation.Verify && MainButtonStateMachine.Resolve(inputs) != MainButtonState.StartGame)
            return false;
        var installed = _registry.Find(appCode);
        if (expected is not null && (installed is null || !installed.HasSameIdentity(expected))) return false;

        var job = BeginJob(appCode, operation);
        if (job is null) return false;
        job.ConfirmedVersion = confirmedVersion;
        var game = _catalog?.Find(appCode) ?? (_selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame : null);
        job.InstallRoot = expected?.InstallPath ?? ResolveRoot(appCode, game);
        job.SourceVersion = installed?.Version;

        var task = RunDetachedAsync(job);
        lock (_gate)
        {
            job.Task = task;
            _lastOperation = task;
        }
        return true;
    }

    public bool CanStartIntegrityCheck(string appCode) =>
        MainButtonStateMachine.Resolve(BuildInputs(appCode)) == MainButtonState.StartGame;

    public Task<bool> StartIntegrityCheckAsync(string appCode, CancellationToken cancellationToken = default) =>
        StartIntegrityCheckCoreAsync(appCode, expected: null, cancellationToken);

    public Task<bool> StartIntegrityCheckForInstallationAsync(InstalledGame expected, CancellationToken cancellationToken = default) =>
        StartIntegrityCheckCoreAsync(expected.AppCode, expected, cancellationToken);

    private async Task<bool> StartIntegrityCheckCoreAsync(string appCode, InstalledGame? expected, CancellationToken cancellationToken)
    {
        if (_integrity is null || !CanStartIntegrityCheck(appCode) ||
            await IsGameRunningAsync(appCode, cancellationToken).ConfigureAwait(false)) return false;

        return await StartAsync(appCode, LauncherOperation.Verify, cancellationToken, expected: expected).ConfigureAwait(false);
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
        catch (OperationCanceledException) when (job.Cts.IsCancellationRequested)
        {
            SetStatus(job, job.Intent == StopIntent.Pause ? OperationStatus.Paused : OperationStatus.Idle);
        }
        catch (Exception ex)
        {
            FailJob(job, ex);
        }
        finally
        {
            EndJob(job);
        }
    }

    private async Task<bool> RunAttemptAsync(Job job)
    {
        var game = _catalog?.Find(job.AppCode) ??
            (_selection.CurrentGame?.AppCode == job.AppCode ? _selection.CurrentGame : null);
        if (!string.Equals(job.InstallRoot, ResolveRoot(job.AppCode, game), StringComparison.OrdinalIgnoreCase) ||
            job.SourceVersion != _registry.Find(job.AppCode)?.Version ||
            !BuildInputs(job.AppCode).Availability.AllowsDownload ||
            await IsGameRunningAsync(job.AppCode, job.Cts.Token).ConfigureAwait(false))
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
            job.ConfirmedVersion = null;
        }
        return true;
    }

    private void SuspendForQueue(Job job)
    {
        lock (_gate)
        {
            if (job.Status != OperationStatus.Running || job.Phase != DownloadPhase.Download ||
                job.Intent != StopIntent.None || job.Engine is null && job.Downloader is null) return;
            job.Intent = StopIntent.Yield;
            job.Engine?.Pause();
            job.Downloader?.Pause();
        }
    }

    private async Task DrainStoppingJobAsync(string appCode, CancellationToken cancellationToken)
    {
        Task? pending;
        lock (_gate)
        {
            pending = _jobs.GetValueOrDefault(appCode) is { IsBusy: false } stopping ? stopping.Task : null;
        }
        if (pending is null || pending.IsCompleted) return;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private async Task RunAsync(Job job)
    {
        SetStatus(job, OperationStatus.Queued);

        var root = job.InstallRoot;

        if (root is null)
        {
            Request(GameActionRequestKind.ChooseInstallPath, job.AppCode);
            SetStatus(job, OperationStatus.Idle);
            return;
        }

        if (job.Operation == LauncherOperation.Verify)
        {
            await RunIntegrityAsync(job).ConfigureAwait(false);
            return;
        }

        var version = job.ConfirmedVersion ?? (job.Operation == LauncherOperation.Install
            ? await _content.GetInstallAsync(job.AppCode, root, job.Cts.Token).ConfigureAwait(false)
            : await _content.GetLatestAsync(job.AppCode, job.Cts.Token).ConfigureAwait(false));
        if (version is null)
        {
            ReportJobFailure(job, "no content source is configured (see IGameContentResolver)", "error.noContentSource");
            return;
        }

        if (InstallLocations.IsOfficialLauncherPath(root) && job.Operation != LauncherOperation.Update &&
            !(job.Operation == LauncherOperation.Install && InstallLocations.IsOfficialGameSubdirectory(root, job.AppCode) &&
              InstallLocations.IsEmptyOrStagedInstall(root)))
        {
            ReportJobFailure(job, "refusing to install into the official launcher's directory",
                "gamepath.current_directory_startup_directory_select_another_direc");
            return;
        }

        var manifest = await _content.GetManifestAsync(version, job.Cts.Token).ConfigureAwait(false);
        if (manifest is null || manifest.Count == 0)
        {
            ReportJobFailure(job, $"no usable manifest for {job.AppCode} {version.Version}", "error.manifestUnavailable");
            return;
        }

        var staging = InstallPaths.DefaultStagingRoot(root);
        var payload = InstallPaths.PayloadDirectory(staging);

        try
        {
            var transferred = await PrefetchAsync(job, version, manifest, root, payload).ConfigureAwait(false);
            if (!transferred) return;

            if (await IsGameRunningAsync(job.AppCode, job.Cts.Token).ConfigureAwait(false))
            {
                SetStatus(job, OperationStatus.Idle);
                return;
            }
            await PlaceAsync(job, version, manifest, root).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(job, job.Intent is StopIntent.Pause or StopIntent.Yield
                ? OperationStatus.Paused : OperationStatus.Idle);
        }
        catch (Exception ex) when (ex is InstallException or DownloadException or FileDownloadException or
                                       ZipSlipException or InvalidDataException or System.Security.Cryptography.CryptographicException or
                                       IOException or UnauthorizedAccessException or HttpRequestException)
        {
            FailJob(job, ex);
        }
        finally
        {
            await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<bool> PrefetchAsync(
        Job job, GameVersionInfo version, GameManifest manifest, string root, string payload)
    {
        // 官方更新由安装器接管正式分卷或预下载缓存。
        if (job.Operation == LauncherOperation.Update && version.OfficialPatch is not null) return true;

        // 完整安装包由 GameInstaller 在 staging 中下载并校验，避免预取阶段先按
        // game_files 逐文件传输一遍。
        if (job.Operation == LauncherOperation.Install && version.Packages is { Count: > 0 }) return true;

        var items = TransferPlan.Build(manifest, version.FileUrlPrefix, root, payload);
        if (items.Count == 0) return true;

        using var installLock = InstallLock.TryAcquire(root) ?? throw new InstallLockedException(root);
        var session = new DownloadSession
        {
            SessionId = TransferPlan.SessionIdFor(job.AppCode, version),
            InstallRoot = payload,

            Items = items,
        };

        using var engine = _host.CreateEngine();
        job.Engine = engine;

        SetStatus(job, OperationStatus.Running);

        DownloadResult result;
        try
        {
            result = await engine.RunAsync(session, ProgressFor<DownloadState>(job), job.Cts.Token).ConfigureAwait(false);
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
                return false;

            default:
                ReportJobFailure(job, result.Failures.Count > 0
                    ? result.Failures[0].ToString()
                    : "the transfer failed with no reported cause", "download.download_game_failed_check_game_zip_file");
                return false;
        }
    }

    private async Task PlaceAsync(
        Job job, GameVersionInfo version, GameManifest manifest, string root)
    {
        using var downloader = _host.CreateFileDownloader();
        job.Downloader = downloader;
        // 整包安装和官方 v2 更新跳过逐文件预取，但仍应立即进入可暂停/取消的运行态。
        SetStatus(job, OperationStatus.Running);

        var installer = new GameInstaller(downloader, _patchApplier, _host.CreateInstallerOptions());
        var progress = ProgressFor<InstallProgress>(job);

        try
        {
            if (job.Operation == LauncherOperation.Update)
            {
                await GameDeploymentService.UpdateVersionAsync(installer, job.AppCode, root, version, manifest, source: null,
                    progress, job.Cts.Token).ConfigureAwait(false);
            }
            else if (job.Operation == LauncherOperation.Repair)
            {
                await installer.RepairAsync(
                    new RepairRequest
                    {
                        InstallRoot = root,
                        Manifest = manifest,
                        FileUrlPrefix = version.FileUrlPrefix,
                    },
                    progress, job.Cts.Token).ConfigureAwait(false);
            }
            else
            {
                await GameDeploymentService.InstallVersionAsync(installer, job.AppCode, root, version, manifest,
                    allowNonEmptyTarget: true, progress, job.Cts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            job.Downloader = null;
        }

        var game = _selection.CurrentGame?.AppCode == job.AppCode ? _selection.CurrentGame : null;

        await _registry.RegisterAsync(
            new InstalledGame
            {
                AppCode = job.AppCode,
                InstallPath = root,
                Version = version.Version,
                ExecutablePath = InstallLocations.FindExecutable(root, game),
                SizeOnDisk = manifest.TotalSize,
                InstalledAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None).ConfigureAwait(false);

        await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);

        SetStatus(job, OperationStatus.Completed);
        _rail.PostNow(new RailUpdate(job.AppCode, GameState.Installed, null, false));
        _telemetry?.Event("install_complete", new Dictionary<string, string>
        {
            ["app_code"] = job.AppCode,
            ["version"] = version.Version,
        });

        SetStatus(job, OperationStatus.Idle);
    }

    private async Task RunIntegrityAsync(Job job)
    {
        var integrity = _integrity ?? throw new InvalidOperationException("Integrity service is unavailable.");
        var token = job.Cts.Token;
        var progress = ProgressFor<DownloadState>(job);

        if (job.RepairReport is null)
        {
            // 清单仍在加载时，先使用官方的占位进度，只显示 0% 和速度。
            OnProgress(job, new DownloadState
            {
                Step = DownloadPhase.GameCompleteCheck,
                FakeData = true,
                Progress = new() { To = 1 },
            });
            SetStatus(job, OperationStatus.Running);
            var report = await integrity.VerifyAsync(job.AppCode, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (report.IsHealthy)
            {
                SetStatus(job, OperationStatus.Idle);
                Request(GameActionRequestKind.Notice, job.AppCode, "game.current_game_file_latest_version");
                return;
            }

            job.RepairReport = report;
        }

        if (await IsGameRunningAsync(job.AppCode, token).ConfigureAwait(false))
        {
            Fail(job.AppCode, "The game started during the integrity check.", "error.game_running");
            SetStatus(job, OperationStatus.Idle);
            return;
        }

        using var downloader = _host.CreateFileDownloader();
        job.Downloader = downloader;
        SetStatus(job, OperationStatus.Running);
        try
        {
            await integrity.RepairAsync(job.AppCode, job.RepairReport, progress, token, downloader)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Intent is StopIntent.Pause or StopIntent.Yield)
        {
            SetStatus(job, OperationStatus.Paused);
            return;
        }
        finally
        {
            job.Downloader = null;
        }

        SetStatus(job, OperationStatus.Idle);
        Request(GameActionRequestKind.Notice, job.AppCode, "game.game_installed_successfully");
    }

    public Task<bool> LaunchRegisteredGameAsync(InstalledGame installation, CancellationToken cancellationToken = default) =>
        LaunchAsync(installation.AppCode, cancellationToken, installation);

    private async Task<bool> LaunchAsync(string appCode, CancellationToken cancellationToken, InstalledGame? expected = null)
    {
        if (_launcher is null || MainButtonStateMachine.Resolve(BuildInputs(appCode)) != MainButtonState.StartGame)
            return false;
        if (await IsGameRunningAsync(appCode, cancellationToken).ConfigureAwait(false)) return false;

        var installed = _registry.Find(appCode);
        if (installed is null)
        {
            Fail(appCode, "the game is not registered as installed");
            return false;
        }
        if (expected is not null && !installed.HasSameIdentity(expected)) return false;

        var job = BeginJob(appCode, LauncherOperation.Launch);
        if (job is null) return false;

        try
        {
            SetStatus(job, OperationStatus.Running);

            var settings = _settings?.GetGame(appCode) ?? new GameSettings { AppCode = appCode };
            if (expected is not null)
                settings = settings with { LaunchArguments = null, Injection = new() };
            var result = await _launcher.LaunchAsync(installed, settings, cancellationToken).ConfigureAwait(false);

            if (result.IsBlockedByLowDiskSpace)
                Request(GameActionRequestKind.LaunchBlocked, appCode, message: result.Error,
                    installPath: installed.InstallPath);
            else if (!result.Started)
                Fail(appCode, result.Error ?? "the game did not start");

            SetStatus(job, OperationStatus.Idle);
            return result.Started;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Fail(appCode, ex.Message);
            SetStatus(job, OperationStatus.Idle);
            return false;
        }
        finally
        {
            EndJob(job);
            PublishPresentation();
        }
    }

    private async Task<bool> IsGameRunningAsync(string appCode, CancellationToken cancellationToken)
    {
        if (_launcher is null) return false;
        if (_launcher.IsRunning(appCode)) return true;
        if (_host.GameQueue is not null && _registry.Find(appCode) is { } installed)
            await _launcher.ScanInstalledProcessesAsync([installed], cancellationToken).ConfigureAwait(false);
        return _launcher.IsRunning(appCode);
    }

    private Job? BeginJob(string appCode, LauncherOperation operation)
    {
        Job? replaced;
        Job job;

        lock (_gate)
        {
            replaced = _jobs.GetValueOrDefault(appCode);
            if (_disposed || replaced is { IsBusy: true } || replaced?.Task is { IsCompleted: false } ||
                _host.GameQueue is null && _jobs.Values.Any(static entry => entry.IsBusy)) return null;
            _jobs[appCode] = job = new Job(appCode, operation, replaced?.Progress)
            {
                RepairReport = operation == LauncherOperation.Verify ? replaced?.RepairReport : null,
            };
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

    private void SetStatus(Job job, OperationStatus status, string? failureKey = null)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_jobs.GetValueOrDefault(job.AppCode), job)) return;
            if (status == OperationStatus.Paused && job.Intent == StopIntent.Yield)
                status = OperationStatus.Queued;
            job.SetStatus(status, failureKey);
            if (status is OperationStatus.Idle or OperationStatus.Completed)
            {
                if (job.AppCode == _selectedAppCode) _progress.PostNow(null);
            }
        }
        if (ShowsRailProgress(job))
            _rail.PostNow(new RailUpdate(job.AppCode, RailStateFor(job), job.Progress, false));
        PublishPresentation();
    }

    private GameState RailStateFor(Job job) => job.Status switch
    {
        OperationStatus.Queued => GameState.Queue,
        OperationStatus.Running => GameState.Download,
        OperationStatus.Paused => GameState.Pause,
        OperationStatus.Faulted => GameState.Except,
        _ => _registry.Find(job.AppCode) is null ? GameState.Uninstalled : GameState.Installed,
    };

    private Job? SelectedJob() => _selectedAppCode is { } appCode ? _jobs.GetValueOrDefault(appCode) : null;

    private JobProgress<T> ProgressFor<T>(Job job) => new(this, job);

    private void OnProgress(Job job, DownloadState state)
    {

        if (state.Progress is { To: <= 0 } && state.Step is not DownloadPhase.Copy) return;

        bool phaseChanged;
        lock (_gate)
        {
            if (!ReferenceEquals(_jobs.GetValueOrDefault(job.AppCode), job) ||
                job.State is not JobState.Running running) return;
            phaseChanged = job.Phase != state.Step;
            job.State = running with { Progress = state };
            if (job.AppCode == _selectedAppCode)
            {
                if (phaseChanged) _progress.PostNow(state);
                else _progress.Post(state);
            }
        }

        if (phaseChanged) PublishPresentation();

        if (ShowsRailProgress(job))
            _rail.Post(new RailUpdate(job.AppCode, RailStateFor(job), state, false));
        if (state.Step == DownloadPhase.Download) _host.GameQueue?.YieldIfWaiting(job.AppCode);
    }

    private static bool ShowsRailProgress(Job job) =>
        job.Operation is LauncherOperation.Install or LauncherOperation.Update or LauncherOperation.Repair ||
        job is { Operation: LauncherOperation.Verify, RepairReport: not null };

    public DownloadPhase? InterruptedOnExit
    {
        get
        {
            lock (_gate)
            {
                var active = _jobs.Values.FirstOrDefault(static job =>
                    job.Status == OperationStatus.Running &&
                    (job.Operation == LauncherOperation.Verify ||
                     job.Phase != DownloadPhase.Download));
                return active?.Operation == LauncherOperation.Verify ? DownloadPhase.GameCompleteCheck : active?.Phase;
            }
        }
    }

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
        lock (_gate)
        {
            Interlocked.Increment(ref _registryRevision);
            // 安装大小等后台扫描结果不会改变版本判定的适用范围。
            foreach (var (code, snapshot) in _snapshots.ToArray())
            {
                var previous = snapshot.Registration;
                var current = installed.FirstOrDefault(game => game.AppCode == code);
                if (!string.Equals(previous?.InstallPath, current?.InstallPath, StringComparison.OrdinalIgnoreCase) ||
                    previous?.Version != current?.Version || previous?.Channel != current?.Channel ||
                    previous?.SubChannel != current?.SubChannel || previous?.NeedsRepair != current?.NeedsRepair)
                    _snapshots.Remove(code);
            }
        }

        PublishPresentation();

        var appCode = _selectedAppCode;
        if (appCode is not null) _ = RefreshAsync(appCode, CancellationToken.None);
    }

    private void PublishPresentation()
    {
        if (_disposed) return;

        var appCode = _selectedAppCode;
        if (appCode is null) return;

        var inputs = BuildInputs(appCode);
        var state = MainButtonStateMachine.Resolve(inputs);
        var next = ButtonCaptions.Present(appCode, state, _localization, phase: inputs.Phase);
        if (state == MainButtonState.DownloadExcept && inputs.FailureKey is { } failure && _localization is not null)
            next = next with { Tooltip = _localization.Get(failure) };
        if (state == MainButtonState.Downloading && inputs.Operation != LauncherOperation.Update)
            next = next with { Tooltip = null };

        if (next != _presentation.Value) _presentation.OnNext(next);
    }

    private MainButtonInputs BuildInputs(string appCode)
    {
        var booked = _settings?.GetGame(appCode).IsBooked is true;
        lock (_gate)
        {
            _snapshots.TryGetValue(appCode, out var snapshot);
            var availability = _availability.GetValueOrDefault(appCode) ??
                GameAvailability.FromCatalog(_catalog?.Find(appCode), booked);
            var job = _jobs.GetValueOrDefault(appCode);

            return new MainButtonInputs
            {
                AppCode = appCode,
                Availability = availability,
                IsInstalled = snapshot?.IsInstalled ?? _registry.Find(appCode) is not null,
                UpdateAvailable = snapshot?.UpdateStatus == GameUpdateStatus.UpdateAvailable,
                HasResumableDownload = snapshot?.HasStaged ?? false,
                NeedsRepair = snapshot?.NeedsRepair ?? false,
                Operation = job?.Operation ?? (snapshot?.SharedProgress is null
                    ? LauncherOperation.None
                    : snapshot.IsInstalled ? LauncherOperation.Update : LauncherOperation.Install),
                Status = job?.Status ?? (snapshot?.SharedProgress is null ? OperationStatus.Idle : OperationStatus.Paused),
                Phase = job?.Phase ?? DownloadPhase.Download,
                FailureKey = (job?.State as JobState.Faulted)?.FailureKey,
                IsGameRunning = _launcher?.IsRunning(appCode) ?? false,
                IsSignedIn = _account?.CurrentUser is not null,
                IsLaunching = job is { Operation: LauncherOperation.Launch, Status: OperationStatus.Running },
            };
        }
    }

    private string? ResolveRoot(string appCode, Game? game)
    {
        game ??= new Game { AppCode = appCode };
        return InstallLocations.Resolve(game, _registry, _settings);
    }

    private void Request(GameActionRequestKind kind, string appCode, string? messageKey = null, string? message = null,
        string? installPath = null)
    {
        if (_disposed) return;
        _requests.OnNext(new GameActionRequest
        {
            Kind = kind,
            AppCode = appCode,
            MessageKey = messageKey,
            Message = message,
            InstallPath = installPath,
        });
    }

    private void Fail(string appCode, string message, string? messageKey = null)
    {
        _telemetry?.Log(TelemetryLevel.Error, $"[{appCode}] {message}");
        Request(GameActionRequestKind.Error, appCode, messageKey ?? "error.operationFailed", message);
    }

    private void FailJob(Job job, Exception error)
    {
        var checking = job.Operation == LauncherOperation.Verify && job.RepairReport is null;
        var key = error switch
        {
            Install.InsufficientDiskSpaceException when job.Operation == LauncherOperation.Verify =>
                "download.game_resource_integrity_check_failed_insufficient_disk",
            Install.InsufficientDiskSpaceException or Download.InsufficientDiskSpaceException => "error.disk_space",
            _ when job.Operation == LauncherOperation.Verify => "game.game_resource_integrity_check_failed",
            _ when job.Phase == DownloadPhase.Copy => "download.update_game_failed_copy_file_failed",
            _ when job.Phase == DownloadPhase.Decompress => "download.update_game_failed_decompress_game_file_failed",
            _ when job.Phase == DownloadPhase.GameCompleteCheck => "game.game_resource_integrity_check_failed",
            _ when job.Phase == DownloadPhase.Check => "download.download_game_failed_check_game_zip_file",
            _ when job.Operation == LauncherOperation.Update && job.Phase == DownloadPhase.Download =>
                "download.update_game_failed_download_game_file_failed",
            _ when job.Phase == DownloadPhase.Download => "download.download_game_failed_check_game_zip_file",
            _ => "error.operationFailed",
        };
        if (checking)
        {
            Fail(job.AppCode, error.Message, key);
            SetStatus(job, OperationStatus.Idle);
        }
        else ReportJobFailure(job, error.Message, key);
    }

    private void ReportJobFailure(Job job, string message, string key)
    {
        SetStatus(job, OperationStatus.Faulted, key);
        Fail(job.AppCode, message, key);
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
        _rail.Dispose();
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

    private closed record JobState(OperationStatus Status, DownloadState? Progress)
    {
        public sealed record Queued(DownloadState? Progress) : JobState(OperationStatus.Queued, Progress);
        public sealed record Running(DownloadState? Progress) : JobState(OperationStatus.Running, Progress)
        {
            public DownloadPhase Phase => Progress?.Step ?? DownloadPhase.Download;
        }
        public sealed record Paused(DownloadState? Progress) : JobState(OperationStatus.Paused, Progress);
        public sealed record Faulted(DownloadState? Progress, string? FailureKey) : JobState(OperationStatus.Faulted, Progress);
        public sealed record Idle() : JobState(OperationStatus.Idle, null);
        public sealed record Completed() : JobState(OperationStatus.Completed, null);
    }

    private sealed class Job(string appCode, LauncherOperation operation, DownloadState? progress) : IDisposable
    {
        public string AppCode { get; } = appCode;
        public LauncherOperation Operation { get; } = operation;
        public JobState State { get; set; } = new JobState.Queued(progress);
        public OperationStatus Status => State.Status;
        public DownloadState? Progress => State.Progress;
        public DownloadPhase Phase => State is JobState.Running running ? running.Phase : DownloadPhase.Download;
        public StopIntent Intent { get; set; } = StopIntent.None;
        public GameVersionInfo? ConfirmedVersion { get; set; }
        public IntegrityReport? RepairReport { get; set; }
        public string? InstallRoot { get; set; }
        public string? SourceVersion { get; set; }
        public DownloadEngine? Engine { get; set; }
        public EngineFileDownloader? Downloader { get; set; }
        public Task? Task { get; set; }
        public CancellationTokenSource Cts { get; } = new();
        public bool IsBusy => Status is OperationStatus.Queued or OperationStatus.Running;

        public void SetStatus(OperationStatus status, string? failureKey)
        {
            State = status switch
            {
                OperationStatus.Queued => new JobState.Queued(Progress),
                OperationStatus.Running => new JobState.Running(Progress),
                OperationStatus.Paused => new JobState.Paused(Progress),
                OperationStatus.Faulted => new JobState.Faulted(Progress, failureKey),
                OperationStatus.Idle => new JobState.Idle(),
                OperationStatus.Completed => new JobState.Completed(),
                _ => throw new ArgumentOutOfRangeException(nameof(status)),
            };
        }

        public async Task CancelAsync()
        {
            try { await Cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => Cts.Dispose();
    }

    private readonly record struct RailUpdate(string AppCode, GameState State, DownloadState? Download, bool IsPreDownload);

    private sealed class JobProgress<T>(GameActionService owner, Job job) : IProgress<T>
    {
        public void Report(T value)
        {
            switch (value)
            {
                case DownloadState state:
                    owner.OnProgress(job, state);
                    break;

                case InstallProgress install:
                    owner.OnProgress(job, install.ToDownloadState());
                    break;
            }
        }
    }
}
