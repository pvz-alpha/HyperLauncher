using System.Diagnostics;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Download;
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
    private readonly DownloadHost _host;
    private readonly ISettingsService? _settings;
    private readonly ILocalizationService? _localization;
    private readonly IAccountService? _account;
    private readonly IGameProcessLauncher? _launcher;
    private readonly IGameStateSink? _sink;
    private readonly IIntegrityService? _integrity;
    private readonly ITelemetry? _telemetry;
    private readonly BootstrapContext? _bootstrap;

    private readonly StateSignal<MainButtonPresentation> _presentation;
    private readonly ThrottledPublisher<DownloadState?> _progress;
    private readonly ThrottledPublisher<RailUpdate?> _rail;
    private readonly Signal<GameActionRequest> _requests = new();
    private readonly Signal<IntegrityReport> _integrityReports = new();
    private readonly List<IDisposable> _subscriptions = [];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, GameSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GameAvailability> _availability = new(StringComparer.Ordinal);

    private string? _selectedAppCode;
    private Job? _job;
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
        _account = account;
        _launcher = launcher;
        _sink = sink;
        _integrity = integrity;
        _telemetry = telemetry;
        _bootstrap = bootstrap;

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

    public IObservable<IntegrityReport> IntegrityReports => _integrityReports;

    public MainButtonState CurrentState => _presentation.Value.State;

    public DownloadState? CurrentProgress => _progress.Value;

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
        var snapshot = await BuildSnapshotAsync(appCode, game, cancellationToken).ConfigureAwait(false);

        if (registryRevision != Volatile.Read(ref _registryRevision)) return;

        lock (_gate) _snapshots[appCode] = snapshot;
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
                await StartAsync(appCode, LauncherOperation.Update, cancellationToken).ConfigureAwait(false);
                break;

            case MainButtonAction.Resume:
                await StartAsync(appCode, ResumeOperationFor(appCode), cancellationToken).ConfigureAwait(false);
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
                Request(GameActionRequestKind.Book, appCode);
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
            if (_job is { Status: not (OperationStatus.Idle or OperationStatus.Completed) }) return null;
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
                var preDownloadRoot = InstallLocations.PreDownloadStagingRoot(root);
                var identity = PreDownloadService.ReadIdentity(preDownloadRoot);
                var probed = await ProbeRegularPackageAsync(root, package, cancellationToken).ConfigureAwait(false);
                return GameInstaller.EstimateOfficialUpdate(
                    appCode, package, root, staging, preDownloadRoot,
                    identity?.SourceVersion, identity?.TargetVersion, probed);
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
        string root, OfficialPatchPackage package, CancellationToken cancellationToken)
    {
        if (package.RegularPackage is not { IsSizeAuthoritative: false } regular) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EstimateProbeTimeout);
        using var downloader = _host.CreateFileDownloader(InstallLocations.TransfersDirectory(root));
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
            if (_job is { } job && string.Equals(job.AppCode, appCode, StringComparison.Ordinal) &&
                job.Operation != LauncherOperation.None)
            {
                return job.Operation;
            }

            if (_snapshots.TryGetValue(appCode, out var snapshot))
            {
                if (snapshot.NeedsRepair) return LauncherOperation.Repair;
                if (snapshot is { IsInstalled: true, UpdateAvailable: true }) return LauncherOperation.Update;
            }
        }

        return LauncherOperation.Install;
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
        job.Downloader?.Pause();
        _telemetry?.Event("download_pause", new Dictionary<string, string> { ["app_code"] = job.AppCode });

        SetStatus(job, OperationStatus.Paused);
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        var appCode = _selectedAppCode;
        if (appCode is null) return Task.CompletedTask;

        return StartAsync(appCode, ResumeOperationFor(appCode), cancellationToken);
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
        job.Downloader?.Cancel(deletePartialFiles: false);

        try
        {
            await job.Cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }

        if (job.Task is { } task)
        {
            try
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        SetStatus(job, OperationStatus.Idle);
        _progress.PostNow(null);
        await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task UninstallAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);

        var game = _selection.CurrentGame?.AppCode == appCode ? _selection.CurrentGame : null;
        var root = ResolveRoot(appCode, game);
        if (root is null) return;

        if (InstallLocations.IsOfficialLauncherPath(root))
        {
            Fail(appCode, "refusing to uninstall from the official launcher's directory");
            return;
        }

        var job = BeginJob(appCode, LauncherOperation.Uninstall);
        if (job is null) return;

        try
        {
            SetStatus(job, OperationStatus.Running);

            var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());
            await installer
                .UninstallAsync(new UninstallRequest { InstallRoot = root }, ProgressFor<InstallProgress>(job), job.Cts.Token)
                .ConfigureAwait(false);

            await _registry.UnregisterAsync(appCode, cancellationToken).ConfigureAwait(false);
            _rail.PostNow(new RailUpdate(appCode, GameState.Uninstalled, null, false));
            SetStatus(job, OperationStatus.Idle);
        }
        catch (Exception ex) when (ex is InstallException or IOException or UnauthorizedAccessException)
        {
            Fail(appCode, ex.Message);
            SetStatus(job, OperationStatus.Faulted);
        }
        finally
        {
            EndJob(job);
            _progress.PostNow(null);
            await RefreshAsync(appCode, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate) return _job is { Status: OperationStatus.Running or OperationStatus.Queued };
        }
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
            job.Downloader?.Cancel(deletePartialFiles: false);
            try { await job.Cts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        }

        _progress.PostNow(null);
        await RefreshAsync(job?.AppCode, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StartAsync(string appCode, LauncherOperation operation, CancellationToken cancellationToken)
    {

        await DrainStoppingJobAsync().ConfigureAwait(false);

        var job = BeginJob(appCode, operation);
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
            await RunAsync(job, job.Cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(job.AppCode, ex.Message);
            SetStatus(job, OperationStatus.Faulted);
        }
        finally
        {
            EndJob(job);
        }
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

        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
    }

    private async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        SetStatus(job, OperationStatus.Queued);

        var game = _selection.CurrentGame?.AppCode == job.AppCode ? _selection.CurrentGame : null;
        var root = ResolveRoot(job.AppCode, game);

        if (root is null)
        {
            Request(GameActionRequestKind.ChooseInstallPath, job.AppCode);
            SetStatus(job, OperationStatus.Idle);
            return;
        }

        // 已安装的官方目录允许执行用户明确触发的正式更新；全新安装和修复仍禁止
        // 写入官方启动器目录，避免把独立安装状态混入官方启动器管理范围。
        if (InstallLocations.IsOfficialLauncherPath(root) &&
            job.Operation is not LauncherOperation.Update)
        {
            Fail(job.AppCode, "refusing to install into the official launcher's directory");
            SetStatus(job, OperationStatus.Faulted);
            return;
        }

        var version = await _content.GetLatestAsync(job.AppCode, job.Cts.Token).ConfigureAwait(false);
        if (version is null)
        {
            Fail(job.AppCode, "no content source is configured (see IGameContentResolver)", "error.noContentSource");
            SetStatus(job, OperationStatus.Faulted);
            return;
        }

        var manifest = await _content.GetManifestAsync(version, job.Cts.Token).ConfigureAwait(false);
        if (manifest is null || manifest.Count == 0)
        {
            Fail(job.AppCode, $"no usable manifest for {job.AppCode} {version.Version}", "error.manifestUnavailable");
            SetStatus(job, OperationStatus.Faulted);
            return;
        }

        var inspection = await GameInstaller.InspectAsync(root, job.Cts.Token).ConfigureAwait(false);
        if (inspection.RequiresRecovery)
        {
            var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());
            var recovery = await installer
                .RecoverAsync(root, RecoveryDecision.Automatic, job.Cts.Token)
                .ConfigureAwait(false);
            if (!recovery.IsConsistent)
            {
                Fail(
                    job.AppCode,
                    "the interrupted operation could not be rolled back because game files remain in use",
                    "error.file_in_use");
                SetStatus(job, OperationStatus.Faulted);
                return;
            }
        }

        var staging = InstallPaths.DefaultStagingRoot(root);
        var payload = InstallPaths.PayloadDirectory(staging);

        try
        {
            var transferred = await PrefetchAsync(job, version, manifest, root, payload).ConfigureAwait(false);
            if (!transferred) return;

            await PlaceAsync(job, version, manifest, root, staging).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(job, job.Intent == StopIntent.Pause ? OperationStatus.Paused : OperationStatus.Idle);
            if (job.Intent != StopIntent.Pause) _progress.PostNow(null);
        }
        catch (Exception ex) when (ex is InstallException or DownloadException or IOException or
                                       UnauthorizedAccessException or HttpRequestException)
        {
            Fail(job.AppCode, ex.Message);
            SetStatus(job, OperationStatus.Faulted);
        }
        finally
        {
            await RefreshAsync(job.AppCode, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<bool> PrefetchAsync(
        Job job, GameVersionInfo version, GameManifest manifest, string root, string payload)
    {
        // 官方 v2 更新由安装器选择正式普通 ZIP 或完整预下载缓存的加密分卷；
        // 两种归档都必须由同一事务链处理，不能在这里预取完整目标文件树。
        if (job.Operation == LauncherOperation.Update && version.OfficialPatch is not null) return true;

        // 完整安装包由 GameInstaller 在 staging 中下载并校验，避免预取阶段先按
        // game_files 逐文件传输一遍。
        if (job.Operation == LauncherOperation.Install && version.Packages is { Count: > 0 }) return true;

        var items = TransferPlan.Build(manifest, version.FileUrlPrefix, root, payload);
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
                _progress.PostNow(null);
                return false;

            default:
                Fail(job.AppCode, result.Failures.Count > 0
                    ? result.Failures[0].ToString()
                    : "the transfer failed with no reported cause");
                SetStatus(job, OperationStatus.Faulted);
                return false;
        }
    }

    private async Task PlaceAsync(
        Job job, GameVersionInfo version, GameManifest manifest, string root, string staging)
    {
        using var downloader = _host.CreateFileDownloader(InstallLocations.TransfersDirectory(root));
        job.Downloader = downloader;
        // 整包安装和官方 v2 更新跳过逐文件预取，但仍应立即进入可暂停/取消的运行态。
        SetStatus(job, OperationStatus.Running);

        var installer = new GameInstaller(
            downloader, new ManagedSingleStreamPatchApplier(), _host.CreateInstallerOptions());
        var progress = ProgressFor<InstallProgress>(job);

        try
        {
            if (job.Operation == LauncherOperation.Update)
            {
                var preDownloadRoot = InstallLocations.PreDownloadStagingRoot(root);
                var preDownloadIdentity = PreDownloadService.ReadIdentity(preDownloadRoot);
                await installer.UpdateAsync(
                    new UpdateRequest
                    {
                        InstallRoot = root,
                        TargetManifest = manifest,
                        TargetVersion = version.Version,
                        FileUrlPrefix = version.FileUrlPrefix,
                        PatchUrlPrefix = version.PatchUrlPrefix,
                        Patches = version.Patches,
                        // pkg.packs[] 是全新安装的整包分卷，更新由 patch 或 files/ 清单驱动。
                        Packages = null,
                        OfficialPatch = version.OfficialPatch,
                        PreDownloadStagingRoot = preDownloadRoot,
                        PreDownloadSourceVersion = preDownloadIdentity?.SourceVersion,
                        PreDownloadTargetVersion = preDownloadIdentity?.TargetVersion,
                        StagingRoot = staging,
                        Branch = version.Branch,
                    },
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
                        StagingRoot = staging,
                    },
                    progress, job.Cts.Token).ConfigureAwait(false);
            }
            else
            {
                await installer.InstallAsync(
                    new InstallRequest
                    {
                        InstallRoot = root,
                        Manifest = manifest,
                        Version = version.Version,
                        AppCode = job.AppCode,
                        Branch = version.Branch,
                        FileUrlPrefix = version.FileUrlPrefix,
                        Packages = version.Packages,
                        TotalBytes = version.TotalBytes,
                        StagingRoot = staging,
                        AllowNonEmptyTarget = true,
                    },
                    progress, job.Cts.Token).ConfigureAwait(false);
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
        _progress.PostNow(null);
        _rail.PostNow(new RailUpdate(job.AppCode, GameState.Installed, null, false));
        _telemetry?.Event("install_complete", new Dictionary<string, string>
        {
            ["app_code"] = job.AppCode,
            ["version"] = version.Version,
        });

        SetStatus(job, OperationStatus.Idle);
    }

    public async Task<IntegrityReport?> CheckGameCompleteAsync(
        string? appCode = null, CancellationToken cancellationToken = default)
    {
        appCode ??= _selectedAppCode;
        if (appCode is null || _integrity is null) return null;

        var job = BeginJob(appCode, LauncherOperation.Verify);
        if (job is null) return null;

        try
        {
            SetStatus(job, OperationStatus.Running);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, job.Cts.Token);
            var report = await _integrity
                .VerifyAsync(appCode, ProgressFor<DownloadState>(job), linked.Token)
                .ConfigureAwait(false);

            SetStatus(job, OperationStatus.Idle);
            if (!_disposed) _integrityReports.OnNext(report);

            _telemetry?.Event("check_game_complete", new Dictionary<string, string>
            {
                ["app_code"] = appCode,
                ["healthy"] = report.IsHealthy ? "1" : "0",
            });

            return report;
        }
        catch (OperationCanceledException)
        {
            SetStatus(job, OperationStatus.Idle);
            return null;
        }
        catch (Exception ex) when (ex is InstallException or IOException or UnauthorizedAccessException)
        {
            Fail(appCode, ex.Message);
            SetStatus(job, OperationStatus.Idle);
            return null;
        }
        finally
        {
            EndJob(job);
            _progress.PostNow(null);
        }
    }

    private async Task LaunchAsync(string appCode, CancellationToken cancellationToken)
    {
        if (_launcher is null) return;

        var installed = _registry.Find(appCode);
        if (installed is null)
        {
            Fail(appCode, "the game is not registered as installed");
            return;
        }

        var job = BeginJob(appCode, LauncherOperation.Launch);
        if (job is null) return;

        try
        {
            SetStatus(job, OperationStatus.Running);

            var settings = _settings?.GetGame(appCode) ?? new GameSettings { AppCode = appCode };
            var result = await _launcher.LaunchAsync(installed, settings, cancellationToken).ConfigureAwait(false);

            if (!result.Started) Fail(appCode, result.Error ?? "the game did not start");

            SetStatus(job, OperationStatus.Idle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Fail(appCode, ex.Message);
            SetStatus(job, OperationStatus.Idle);
        }
        finally
        {
            EndJob(job);
            PublishPresentation();
        }
    }

    private Job? BeginJob(string appCode, LauncherOperation operation)
    {
        Job? replaced;

        lock (_gate)
        {
            if (_job is { Status: OperationStatus.Running or OperationStatus.Queued }) return null;

            replaced = _job;
            _job = new Job(appCode, operation);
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

    private void SetStatus(Job job, OperationStatus status)
    {
        lock (_gate) job.Status = status;
        PublishPresentation();
    }

    private IProgress<T> ProgressFor<T>(Job job) => new JobProgress<T>(this, job);

    private void OnProgress(Job job, DownloadState state)
    {

        if (state.Progress is { To: <= 0 } && state.Step is not DownloadPhase.Copy) return;

        bool phaseChanged;
        lock (_gate)
        {
            phaseChanged = job.Phase != state.Step;
            job.Phase = state.Step;
        }

        if (phaseChanged) PublishPresentation();

        var railState = MainButtonStateMachine.GameStateFor(_presentation.Value.State);
        _rail.Post(new RailUpdate(job.AppCode, railState, state, false));

        if (!string.Equals(job.AppCode, _selectedAppCode, StringComparison.Ordinal)) return;

        if (phaseChanged) _progress.PostNow(state);
        else _progress.Post(state);
    }

    private void OnSelectionChanged(Game? game)
    {
        _selectedAppCode = game?.AppCode;

        var running = false;
        lock (_gate)
        {
            running = _job is not null && string.Equals(_job.AppCode, _selectedAppCode, StringComparison.Ordinal);
        }

        if (!running) _progress.PostNow(null);

        PublishPresentation();

        if (game is not null) _ = RefreshAsync(game.AppCode, CancellationToken.None);
    }

    private void OnRegistryChanged(IReadOnlyList<InstalledGame> installed)
    {
        _ = installed;
        Interlocked.Increment(ref _registryRevision);
        lock (_gate) _snapshots.Clear();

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
        var next = ButtonCaptions.Present(appCode, state, _localization, SubTipFor(inputs, state));

        if (next != _presentation.Value) _presentation.OnNext(next);
    }

    private static string? SubTipFor(MainButtonInputs inputs, MainButtonState state)
    {
        if (inputs.NeedsRepair && state == MainButtonState.ContinueDownload)
            return ButtonCaptions.SubTips.RepairNeeded;

        return null;
    }

    private MainButtonInputs BuildInputs(string appCode)
    {
        lock (_gate)
        {
            _snapshots.TryGetValue(appCode, out var snapshot);
            var availability = _availability.GetValueOrDefault(appCode, GameAvailability.Default);
            var job = _job is not null && string.Equals(_job.AppCode, appCode, StringComparison.Ordinal) ? _job : null;

            return new MainButtonInputs
            {
                AppCode = appCode,
                Availability = availability,
                IsInstalled = snapshot?.IsInstalled ?? _registry.Find(appCode) is not null,
                UpdateAvailable = snapshot?.UpdateAvailable ?? false,
                HasResumableDownload = snapshot?.HasStaged ?? false,
                NeedsRepair = snapshot?.NeedsRepair ?? false,
                Operation = job?.Operation ?? LauncherOperation.None,
                Status = job?.Status ?? OperationStatus.Idle,
                Phase = job?.Phase ?? DownloadPhase.Download,
                IsGameRunning = _launcher?.IsRunning(appCode) ?? false,
                IsSignedIn = _account?.CurrentUser is not null,
                IsLaunching = job is { Operation: LauncherOperation.Launch, Status: OperationStatus.Running },
            };
        }
    }

    private string? ResolveRoot(string appCode, Game? game)
    {
        game ??= new Game { AppCode = appCode };
        return InstallLocations.Resolve(game, _registry, _settings, _bootstrap);
    }

    private async Task<GameSnapshot> BuildSnapshotAsync(string appCode, Game? game, CancellationToken ct)
    {
        var root = ResolveRoot(appCode, game);
        var installed = _registry.Find(appCode);

        var isInstalled = installed is not null;
        var needsRepair = installed?.NeedsRepair ?? false;
        string? version = installed?.Version;

        if (root is not null)
        {
            try
            {
                var inspection = await GameInstaller.InspectAsync(root, ct).ConfigureAwait(false);
                isInstalled = inspection.Condition == InstallCondition.Installed || isInstalled;
                needsRepair |= inspection.RequiresRecovery;
                version ??= inspection.Version;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        GameVersionInfo? latest = null;
        try
        {
            latest = await _content.GetLatestAsync(appCode, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { }

        var updateAvailable = isInstalled &&
                              latest is not null &&
                              version is { Length: > 0 } &&
                              !string.Equals(latest.Version, version, StringComparison.Ordinal);

        return new GameSnapshot
        {
            AppCode = appCode,
            InstallRoot = root,
            IsInstalled = isInstalled,
            InstalledVersion = version,
            NeedsRepair = needsRepair,
            HasStaged = InstallLocations.HasStagedWork(root),
            UpdateAvailable = updateAvailable,
            Latest = latest,
        };
    }

    private void Request(GameActionRequestKind kind, string appCode, string? messageKey = null, string? message = null)
    {
        if (_disposed) return;
        _requests.OnNext(new GameActionRequest
        {
            Kind = kind,
            AppCode = appCode,
            MessageKey = messageKey,
            Message = message,
        });
    }

    private void Fail(string appCode, string message, string? messageKey = null)
    {
        _telemetry?.Log(TelemetryLevel.Error, $"[{appCode}] {message}");
        Request(GameActionRequestKind.Error, appCode, messageKey ?? "error.operationFailed", message);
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
        _rail.Dispose();
        _presentation.Dispose();
        _requests.Dispose();
        _integrityReports.Dispose();
    }

    private enum StopIntent
    {
        None,
        Pause,
        Cancel,
    }

    private sealed class Job(string appCode, LauncherOperation operation) : IDisposable
    {
        public string AppCode { get; } = appCode;
        public LauncherOperation Operation { get; } = operation;
        public OperationStatus Status { get; set; } = OperationStatus.Queued;
        public DownloadPhase Phase { get; set; } = DownloadPhase.Download;
        public StopIntent Intent { get; set; } = StopIntent.None;
        public DownloadEngine? Engine { get; set; }
        public EngineFileDownloader? Downloader { get; set; }
        public Task? Task { get; set; }
        public CancellationTokenSource Cts { get; } = new();

        public void Dispose() => Cts.Dispose();
    }

    private sealed record GameSnapshot
    {
        public required string AppCode { get; init; }
        public string? InstallRoot { get; init; }
        public bool IsInstalled { get; init; }
        public string? InstalledVersion { get; init; }
        public bool NeedsRepair { get; init; }
        public bool HasStaged { get; init; }
        public bool UpdateAvailable { get; init; }
        public GameVersionInfo? Latest { get; init; }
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
