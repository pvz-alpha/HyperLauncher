using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>
/// 按内置渠道上下文规划官方清单差异并事务化替换游戏文件；目标清单不可用时不会删除现有文件。
/// </summary>
public sealed class ChannelSwitchService : IChannelSwitchService, IDisposable
{
    private readonly HttpClient _http;
    private readonly IGameRegistry _registry;
    private readonly DownloadHost _host;
    private readonly BootstrapContext _bootstrap;
    private readonly IGameContentResolver? _content;
    private readonly IGameProcessLauncher? _launcher;
    private readonly ITelemetry? _telemetry;
    private readonly ThrottledPublisher<ChannelSwitchProgress?> _progress;
    private readonly Lock _operationGate = new();
    private string? _activeAppCode;
    private CancellationTokenSource? _operationCancellation;
    private EngineFileDownloader? _activeDownloader;
    private ChannelSwitchPlan? _pausedPlan;
    private bool _pauseRequested;
    private bool _cancelRequested;

    public ChannelSwitchService(
        HttpClient http,
        IGameRegistry registry,
        DownloadHost host,
        BootstrapContext bootstrap,
        IGameProcessLauncher? launcher = null,
        ITelemetry? telemetry = null,
        IGameContentResolver? content = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(bootstrap);

        _http = http;
        _registry = registry;
        _host = host;
        _bootstrap = bootstrap;
        _content = content;
        _launcher = launcher;
        _telemetry = telemetry;
        _progress = new ThrottledPublisher<ChannelSwitchProgress?>(null, host.Options.ProgressInterval);
    }

    public IObservable<ChannelSwitchProgress?> Progress => _progress.Observable;

    public void Dispose()
    {
        CancellationTokenSource? operation;
        EngineFileDownloader? downloader;
        lock (_operationGate)
        {
            operation = _operationCancellation;
            downloader = _activeDownloader;
            _operationCancellation = null;
            _activeDownloader = null;
            _activeAppCode = null;
            _pausedPlan = null;
            _cancelRequested = true;
        }

        try { downloader?.Cancel(deletePartialFiles: false); }
        catch (ObjectDisposedException) { }
        try { operation?.Cancel(); }
        catch (ObjectDisposedException) { }
        operation?.Dispose();
        _progress.Dispose();
    }

    public Task<IReadOnlyList<GameChannel>> GetAvailableChannelsAsync(
        string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        if (KnownGames.ByAppCode(appCode) is null)
            throw new ChannelSwitchException("This game is not supported.");

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GameChannel.Supported);
    }

    public async Task<GameChannel?> GetCurrentAsync(
        string appCode, CancellationToken cancellationToken = default)
    {
        var root = ResolveRoot(appCode);
        if (root is null) return null;

        // 渠道信息已经写在加密 config.ini 中，读取它即可，不需要触发远程发现或完整探测。
        var config = await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false);
        var channel = GameChannel.Find(config?.Channel, config?.SubChannel);
        if (channel is not null) return channel;

        return string.IsNullOrWhiteSpace(config?.Channel) || string.IsNullOrWhiteSpace(config.SubChannel)
            ? null
            : GameChannel.CreateDetected(config.Channel, config.SubChannel);
    }

    public async Task<ChannelSwitchPlan> PlanAsync(
        string appCode,
        GameChannel target,
        CancellationToken cancellationToken = default)
    {
        BeginOperation(appCode, ChannelSwitchStage.Detecting, ProgressState(DownloadPhase.GameCompleteCheck, 0, 5));
        try
        {
            using var linked = LinkOperationToken(appCode, cancellationToken);
            return await PlanCoreAsync(appCode, target, linked.Token).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException ex)
        {
            _telemetry?.Log(TelemetryLevel.Error,
                $"channel plan directory disappeared for '{appCode}'", ex);
            throw new ChannelSwitchException("The game directory changed while preparing the channel switch.");
        }
        catch (OperationCanceledException ex)
        {
            _telemetry?.Log(TelemetryLevel.Error,
                $"channel plan stopped unexpectedly for '{appCode}' (exception={ex.GetType().Name})", ex);
            throw new ChannelSwitchException(
                $"The channel check stopped unexpectedly: {ex.Message}", ex);
        }
        finally
        {
            EndOperation(appCode);
        }
    }

    private async Task<ChannelSwitchPlan> PlanCoreAsync(
        string appCode,
        GameChannel target,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ArgumentNullException.ThrowIfNull(target);

        var root = ResolveRoot(appCode)
                   ?? throw new ChannelSwitchException($"'{appCode}' has no installed directory.");
        if (!DurableFile.DirectoryExists(root))
            throw new ChannelSwitchException($"The installed directory no longer exists: '{root}'.");

        if (_launcher?.IsRunning(appCode) == true)
            throw new ChannelSwitchException("Stop the game before switching channels.");

        var knownGame = KnownGames.ByAppCode(appCode)
                        ?? throw new ChannelSwitchException("This game is not supported.");
        var detected = await GameProbe.ProbeAsync(root, InstallOrigin.Detected, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChannelSwitchException("The installed game could not be identified.");

        if (detected.Config is not { } config || KnownGames.ByAppCode(config.AppCode) != knownGame)
            throw new ChannelSwitchException("The installed game app code is not supported.");

        var current = GameChannel.Find(config.Channel, config.SubChannel)
                      ?? GameChannel.CreateDetected(config.Channel, config.SubChannel);
        ReportPlanStep(appCode, 1);
        var supportedTarget = GameChannel.ForPublisher(appCode, target.Region).FirstOrDefault(channel => channel == target ||
            (string.Equals(channel.Id, target.Id, StringComparison.Ordinal) &&
             string.Equals(channel.LauncherAppCode, target.LauncherAppCode, StringComparison.OrdinalIgnoreCase))) ?? throw new ChannelSwitchException("The requested channel is not supported by this launcher.");
        if (string.Equals(current.Id, supportedTarget.Id, StringComparison.Ordinal))
            throw new ChannelSwitchException("The game is already using this channel.");

        ReportPlanStep(appCode, 2);
        var currentResolver = CreateResolver(current, appCode);
        var targetResolver = CreateResolver(supportedTarget, appCode);

        var currentVersion = await currentResolver.GetLatestAsync(appCode, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChannelSwitchException("The current channel version could not be retrieved.");
        var targetVersion = await targetResolver.GetLatestAsync(appCode, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChannelSwitchException("The target channel version could not be retrieved.");

        // 跨发行版时，只有源版本与清单匹配才能安全复用共同文件。
        if (current.Region != supportedTarget.Region && currentVersion.Version != config.Version)
            throw new PublisherSourceVersionException();

        ReportPlanStep(appCode, 3);
        var currentManifest = await currentResolver.GetManifestAsync(currentVersion, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChannelSwitchException("The current channel file list could not be retrieved.");
        var targetManifest = await targetResolver.GetManifestAsync(targetVersion, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChannelSwitchException("The target channel file list could not be retrieved.");

        if (currentManifest.Count == 0 || targetManifest.Count == 0)
            throw new ChannelSwitchException("The channel file list was empty and the switch was cancelled.");

        if (currentManifest.Find(GameConfigReader.FileName) is null ||
            targetManifest.Find(GameConfigReader.FileName) is null)
            throw new ChannelSwitchException("The channel file list did not contain config.ini.");

        var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());
        ReportStage(appCode, ChannelSwitchStage.Verifying,
            ProgressState(DownloadPhase.GameCompleteCheck, 0, currentManifest.Count + targetManifest.Count));
        var update = installer.PlanManifestDelta(
            currentManifest,
            targetManifest,
            new InstallProgressForwarder(this, appCode, ChannelSwitchStage.Verifying),
            cancellationToken);

        ReportPlanStep(appCode, 5);

        return new ChannelSwitchPlan
        {
            AppCode = appCode,
            InstallRoot = root,
            Current = current,
            Target = supportedTarget,
            CurrentVersion = currentVersion,
            TargetVersion = targetVersion,
            CurrentManifest = currentManifest,
            TargetManifest = targetManifest,
            SourceConfig = config,
            Update = update,
            Differences = [.. update.Files
                .Where(file => file.Action != FileAction.Skip)
                .Select(file =>
                {
                    var currentFile = currentManifest.Find(file.File.Path);
                    return new ChannelSwitchDifference
                    {
                        Path = file.File.Path,
                        Action = file.Action,
                        Reason = file.Reason,
                        Size = file.File.Size,
                        TransferSize = file.TransferSize,
                        TargetMd5 = file.Action == FileAction.Remove ? null : file.File.Md5,
                        CurrentMd5 = currentFile?.Md5,
                        CurrentSize = currentFile?.Size,
                    };
                })],
        };
    }

    public async Task<InstallResult> SwitchAsync(
        ChannelSwitchPlan plan,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_launcher?.IsRunning(plan.AppCode) == true)
            throw new ChannelSwitchException("Stop the game before switching channels.");

        BeginOperation(plan.AppCode, ChannelSwitchStage.Downloading,
            ProgressState(DownloadPhase.Download, 0, plan.Update.BytesToTransfer));
        ChannelSwitchProgress? pausedProgress = null;
        try
        {
            if (!DurableFile.DirectoryExists(plan.InstallRoot))
                throw new ChannelSwitchException($"The installed directory no longer exists: '{plan.InstallRoot}'.");
            if (!string.Equals(ResolveRoot(plan.AppCode), plan.InstallRoot, StringComparison.OrdinalIgnoreCase))
                throw new ChannelSwitchException("The active installation changed after the switch was planned.");

            using var linked = LinkOperationToken(plan.AppCode, cancellationToken);
            using var downloader = _host.CreateFileDownloader(InstallLocations.TransfersDirectory(plan.InstallRoot));
            var pauseBeforeDownload = false;
            lock (_operationGate)
            {
                _activeDownloader = downloader;
                pauseBeforeDownload = _pauseRequested;
            }
            if (pauseBeforeDownload) downloader.Pause();
            var installer = new GameInstaller(downloader, null, _host.CreateInstallerOptions());
            var result = await installer.UpdateAsync(
                new UpdateRequest
                {
                    InstallRoot = plan.InstallRoot,
                    TargetManifest = plan.TargetManifest,
                    TargetVersion = plan.TargetVersion.Version,
                    FileUrlPrefix = plan.TargetVersion.FileUrlPrefix,
                    BaseManifest = plan.CurrentManifest,
                    RemoveObsoleteFiles = true,
                    Branch = plan.Target.Id,
                    PrecomputedPlan = plan.Update,
                    ExpectedSourceConfig = plan.SourceConfig,
                },
                new CompositeInstallProgress(progress,
                    new InstallProgressForwarder(this, plan.AppCode, null)),
                linked.Token).ConfigureAwait(false);

            if (result.Succeeded)
            {
                // 文件提交已经完成，后续只同步内存状态；不能把外部取消令牌带入收尾，
                // 否则会把“已切换成功”误报成 OperationCanceledException。
                await _registry.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
                if (_content is LiveGameContentResolver live)
                    live.Invalidate(plan.AppCode);
                _telemetry?.Event("game_channel_switch_complete", new Dictionary<string, string>
                {
                    ["app_code"] = plan.AppCode,
                    ["from"] = plan.Current.Id,
                    ["to"] = plan.Target.Id,
                    ["downloaded"] = result.FilesDownloaded.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["removed"] = result.FilesRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            }

            return result;
        }
        catch (OperationCanceledException ex)
        {
            bool paused;
            bool cancelled;
            lock (_operationGate)
            {
                paused = _pauseRequested && string.Equals(_activeAppCode, plan.AppCode, StringComparison.Ordinal);
                cancelled = _cancelRequested && string.Equals(_activeAppCode, plan.AppCode, StringComparison.Ordinal);
                if (paused) _pausedPlan = plan;
            }

            if (!paused && !cancelled)
            {
                _telemetry?.Log(TelemetryLevel.Error,
                    $"channel switch stopped unexpectedly for '{plan.AppCode}' (stage={_progress.Value?.Stage}, exception={ex.GetType().Name})",
                    ex);
                throw new ChannelSwitchException(
                    $"The channel switch stopped unexpectedly: {ex.Message}", ex);
            }

            _telemetry?.Log(TelemetryLevel.Info,
                $"channel switch {(paused ? "paused" : "cancelled")} for '{plan.AppCode}'", ex);

            if (paused)
            {
                var current = _progress.Value?.State ??
                    ProgressState(DownloadPhase.Download, 0, plan.Update.BytesToTransfer);
                ReportStage(plan.AppCode, ChannelSwitchStage.Paused, current);
                pausedProgress = new ChannelSwitchProgress
                {
                    AppCode = plan.AppCode,
                    Stage = ChannelSwitchStage.Paused,
                    State = current,
                };
            }

            return new InstallResult
            {
                Operation = InstallOperation.Update,
                Status = InstallStatus.Cancelled,
                Version = plan.TargetVersion.Version,
                Error = paused ? "paused" : "cancelled",
            };
        }
        catch (DirectoryNotFoundException ex)
        {
            _telemetry?.Log(TelemetryLevel.Error,
                $"channel switch directory disappeared: '{plan.InstallRoot}'", ex);
            throw new ChannelSwitchException(
                $"The game directory changed while switching channels: '{plan.InstallRoot}'.");
        }
        finally
        {
            EndOperation(plan.AppCode);
            if (pausedProgress is not null) _progress.PostNow(pausedProgress);
        }
    }

    public Task PauseAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        EngineFileDownloader? downloader;
        lock (_operationGate)
        {
            if (!string.Equals(_activeAppCode, appCode, StringComparison.Ordinal)) return Task.CompletedTask;
            _pauseRequested = true;
            downloader = _activeDownloader;
        }

        try { downloader?.Pause(); }
        catch (ObjectDisposedException) { }
        return Task.CompletedTask;
    }

    public Task ResumeAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ChannelSwitchPlan? plan;
        lock (_operationGate)
        {
            if (!string.Equals(_pausedPlan?.AppCode, appCode, StringComparison.Ordinal)) return Task.CompletedTask;
            plan = _pausedPlan;
            _pausedPlan = null;
        }

        return plan is null ? Task.CompletedTask : SwitchAsync(plan, cancellationToken: cancellationToken);
    }

    public Task CancelAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        CancellationTokenSource? operation;
        EngineFileDownloader? downloader;
        var clearPaused = false;
        lock (_operationGate)
        {
            operation = string.Equals(_activeAppCode, appCode, StringComparison.Ordinal)
                ? _operationCancellation
                : null;
            downloader = string.Equals(_activeAppCode, appCode, StringComparison.Ordinal)
                ? _activeDownloader
                : null;
            if (string.Equals(_pausedPlan?.AppCode, appCode, StringComparison.Ordinal))
            {
                _pausedPlan = null;
                clearPaused = true;
            }

            if (string.Equals(_activeAppCode, appCode, StringComparison.Ordinal))
            {
                _pauseRequested = false;
                _cancelRequested = true;
            }
        }

        try { downloader?.Cancel(deletePartialFiles: false); }
        catch (ObjectDisposedException) { }
        try { operation?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (clearPaused) _progress.PostNow(null);
        return Task.CompletedTask;
    }

    private LiveGameContentResolver CreateResolver(GameChannel channel, string appCode)
    {
        var options = LauncherApiOptions.ForRegion(channel.Region) with
        {
            Channel = channel.Channel,
            SubChannel = channel.SubChannel,
        };
        var bootstrap = _bootstrap with
        {
            AppCode = channel.LauncherAppCode,
            SubChannel = channel.LauncherSubChannel,
            Region = channel.Region,
        };
        var resolver = new LiveGameContentResolver(_http, options: options, bootstrap: bootstrap);
        resolver.MapAppCode(appCode, KnownGames.PublisherAppCode(appCode, channel.Region)
            ?? throw new ChannelSwitchException("The game is unavailable from this publisher."));
        return resolver;
    }

    private void BeginOperation(string appCode, ChannelSwitchStage stage, DownloadState state)
    {
        lock (_operationGate)
        {
            if (_activeAppCode is not null)
                throw new ChannelSwitchException("Another channel operation is already in progress.");
            if (_pausedPlan is not null)
                throw new ChannelSwitchException("Resume or cancel the paused channel operation first.");

            _activeAppCode = appCode;
            _operationCancellation = new CancellationTokenSource();
            _activeDownloader = null;
            _pausedPlan = null;
            _pauseRequested = false;
            _cancelRequested = false;
        }

        ReportStage(appCode, stage, state);
    }

    private void EndOperation(string appCode)
    {
        CancellationTokenSource? cancellation;
        lock (_operationGate)
        {
            if (!string.Equals(_activeAppCode, appCode, StringComparison.Ordinal)) return;
            _activeAppCode = null;
            _activeDownloader = null;
            cancellation = _operationCancellation;
            _operationCancellation = null;
            _pauseRequested = false;
        }

        cancellation?.Dispose();
        _progress.PostNow(null);
    }

    private CancellationTokenSource LinkOperationToken(string appCode, CancellationToken caller)
    {
        lock (_operationGate)
        {
            var operation = string.Equals(_activeAppCode, appCode, StringComparison.Ordinal)
                ? _operationCancellation?.Token ?? CancellationToken.None
                : CancellationToken.None;
            return CancellationTokenSource.CreateLinkedTokenSource(caller, operation);
        }
    }

    private void ReportPlanStep(string appCode, long value) =>
        ReportStage(appCode, ChannelSwitchStage.Detecting, ProgressState(DownloadPhase.GameCompleteCheck, value, 5));

    private bool IsActiveOperation(string appCode)
    {
        lock (_operationGate)
            return string.Equals(_activeAppCode, appCode, StringComparison.Ordinal);
    }

    private void ReportStage(string appCode, ChannelSwitchStage stage, DownloadState state) =>
        _progress.Post(new ChannelSwitchProgress { AppCode = appCode, Stage = stage, State = state });

    private static DownloadState ProgressState(DownloadPhase phase, long value, long total) => new()
    {
        Step = phase,
        Progress = new DownloadProgress
        {
            From = 0,
            To = Math.Max(0, total),
            Value = Math.Clamp(value, 0, Math.Max(0, total)),
        },
    };

    private string? ResolveRoot(string appCode) =>
        _registry.Find(appCode)?.InstallPath is { Length: > 0 } root
            ? Path.GetFullPath(root)
            : null;

    private sealed class InstallProgressForwarder(
        ChannelSwitchService owner,
        string appCode,
        ChannelSwitchStage? fixedStage) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            var stage = fixedStage ?? value.Phase switch
            {
                DownloadPhase.Download => ChannelSwitchStage.Downloading,
                DownloadPhase.Check or DownloadPhase.GameCompleteCheck => ChannelSwitchStage.Verifying,
                DownloadPhase.Decompress or DownloadPhase.Copy => ChannelSwitchStage.Replacing,
                _ => ChannelSwitchStage.Verifying,
            };
            owner.ReportStage(appCode, stage, value.ToDownloadState());
        }
    }

    private sealed class CompositeInstallProgress(
        IProgress<InstallProgress>? outer,
        IProgress<InstallProgress> channel) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            outer?.Report(value);
            channel.Report(value);
        }
    }

}
