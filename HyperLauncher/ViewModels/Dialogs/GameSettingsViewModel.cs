using System.Globalization;
using Avalonia.Media;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs;

/// <summary>当前游戏设置和渠道切换规划的对话框状态。</summary>
public sealed class GameSettingsViewModel : DialogViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly IGameRegistry _registry;
    private readonly GameActionService _actions;
    private readonly PreDownloadService _preDownload;
    private readonly IToastService _toasts;
    private readonly IChannelSwitchService _channels;
    private readonly IDialogPlatform _platform;
    private readonly RunningGameGuard _runningGame;
    private readonly GameUninstallSurveyService _uninstallSurvey;

    private bool _applying;
    private readonly string _appCode;
    private readonly bool _auditMode;
    private InstalledGame? _installed;
    private string? _installPath;
    private string? _installedVersion;
    private bool _useDirectX11;
    private string? _launchArguments;
    private GameChannel? _currentChannel;
    private ChannelChoice? _selectedChannel;
    private IReadOnlyList<ChannelChoice> _availableChannels = [];
    private ChannelSwitchPlan? _pendingChannelPlan;
    private IReadOnlyList<ChannelDifferenceItem> _channelDifferences = [];
    private bool _channelOperationActive;
    public GameSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IGameSelectionService selection,
        IGameCatalogService catalog,
        IGameRegistry registry,
        GameActionService actions,
        PreDownloadService preDownload,
        IToastService toasts,
        IChannelSwitchService channels,
        IDialogPlatform platform,
        RunningGameGuard runningGame,
        GameUninstallSurveyService uninstallSurvey,
        string? appCode = null)
        : base(dialogs, localization)
    {
        _settings = settings;
        _registry = registry;
        _actions = actions;
        _preDownload = preDownload;
        _toasts = toasts;
        _channels = channels;
        _platform = platform;
        _runningGame = runningGame;
        _uninstallSurvey = uninstallSurvey;

        var selected = selection.CurrentGame;
        _appCode = appCode ?? selected?.AppCode ?? "";

        var game = string.IsNullOrEmpty(_appCode) ? null : catalog.Find(_appCode);
        if (game is null && string.Equals(selected?.AppCode, _appCode, StringComparison.Ordinal)) game = selected;

        GameName = game?.DisplayName ?? game?.GameName ?? "";
        var known = KnownGames.ByIdentifier(_appCode);
        SupportsRenderMode = known?.SupportsRenderMode == true;
        SupportsTroubleshooting = known?.SupportsDeepProfiler == true;
        GameIcon = GameArtwork.Icon(game?.Theme);
        var launcher = settings.Launcher;
        _auditMode = launcher.AuditMode;
        if (_auditMode && launcher.DevMode && _appCode.Length > 0)
            Injection = new InjectionSettingsViewModel(dialogs, localization, settings, platform, _appCode);
        Reload();

        ChangeInstallPath = ReactiveCommand.CreateFromTask(ChangeInstallPathAsync);
        OpenInstallFolder = ReactiveCommand.Create(() => _platform.OpenFolder(_installPath ?? ""));
        OpenClientLogs = ReactiveCommand.Create(OpenClientLogFolder);
        Uninstall = ReactiveCommand.CreateFromTask(UninstallAsync);
        SwitchChannel = ReactiveCommand.CreateFromTask(SwitchChannelAsync);
        ApplyChannelSwitch = ReactiveCommand.CreateFromTask(ApplyChannelSwitchAsync);
        DismissChannelDifferences = ReactiveCommand.Create(ClearPendingChannelPlan);
    }

    public GameSettingsViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameCatalogService>(),
            AppHost.GetForDesign<IGameRegistry>(),
            AppHost.GetForDesign<GameActionService>(),
            AppHost.GetForDesign<PreDownloadService>(),
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<IChannelSwitchService>(),
            NullDialogPlatform.Instance,
            AppHost.GetForDesign<RunningGameGuard>(),
            AppHost.GetForDesign<GameUninstallSurveyService>())
    {
    }

    public override string Title => S["header.settings"];

    public string GameName { get; }

    public IImage? GameIcon { get; }

    public InjectionSettingsViewModel? Injection { get; }

    public bool HasDevelopmentSettings => Injection is not null;

    public bool SupportsRenderMode { get; }

    public bool SupportsTroubleshooting { get; }

    public bool IsInstalled => _installed is not null;

    public bool IsNotInstalled => _installed is null;

    public string LocationHeader => S["gameresource.current_game_path"];

    public string ChangePathLabel => S["gameresource.modify_local_game_path"];

    public string OpenFolderLabel => S["gameresource.open_file_location"];

    public string NotInstalledText => S["gamesetting.not_installed"];

    public string? InstallPath
    {
        get => _installPath;
        private set => this.RaiseAndSetIfChanged(ref _installPath, value);
    }

    public string VersionText => Fill("gameresource.game_version", _installedVersion ?? "—");

    public string SizeOnDiskText => Humanise.Bytes(_installed?.SizeOnDisk ?? 0);

    public string SizeOnDiskLabel => S["gamesetting.size_on_disk"];

    public ReactiveCommand<RxVoid, RxVoid> ChangeInstallPath { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenInstallFolder { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenClientLogs { get; }

    public string RenderModeLabel => S["gameresource.game_render_mode"];

    public string VulkanLabel => S["gameresource.vulkan"];

    public string DirectX11Label => S["gameresource.directx_11"];

    public bool DeepProfiler
    {
        get;
        set
        {
            if (!SupportsTroubleshooting || field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!_applying)
                PersistGame(g => g with
                {
                    DeepProfiler = value,
                    DeepProfilerLaunchCount = value ? 0 : g.DeepProfilerLaunchCount,
                });
        }
    }

    public string ArgumentsLabel => S["gamesetting.endfield.startup_command_line"];

    public int LaunchArgumentsLimit => GameLaunchProfile.Default.MaxUserArgumentLength;

    public string LaunchArgumentsCount =>
        FormattableString.Invariant($"{LaunchArguments?.Length ?? 0}/{LaunchArgumentsLimit}");

    public bool UseDirectX11
    {
        get => _useDirectX11;
        set
        {
            if (!SupportsRenderMode) return;
            if (_useDirectX11 == value) return;
            this.RaiseAndSetIfChanged(ref _useDirectX11, value);
            this.RaisePropertyChanged(nameof(UseVulkan));

            if (!_applying)
                PersistGame(g => g with { RenderMode = value ? RenderMode.DirectX11 : RenderMode.Vulkan });
        }
    }

    public bool UseVulkan
    {
        get => !_useDirectX11;
        set
        {
            if (value) UseDirectX11 = false;
        }
    }

    public string? LaunchArguments
    {
        get => _launchArguments;
        set
        {
            if (string.Equals(_launchArguments, value, StringComparison.Ordinal)) return;
            this.RaiseAndSetIfChanged(ref _launchArguments, value);
            this.RaisePropertyChanged(nameof(LaunchArgumentsCount));

            if (!_applying) PersistGame(g => g with { LaunchArguments = value });
        }
    }

    public string UninstallLabel => S["gameresource.uninstall_game"];

    public string ChannelHeader => S["gamesetting.channel.header"];

    public bool ShowChannelSettings => _auditMode && IsInstalled;

    public string PublisherUnavailable => S["gamesetting.publisher.unavailable"];

    public bool IsPublisherUnavailable => GameChannel.ForPublisher(_appCode, _settings.Launcher.Publisher).Count == 0;

    public string CurrentChannelText => Fill(
        "gamesetting.channel.current",
        _currentChannel is null ? S["gamesetting.channel.unknown"] : ChannelName(_currentChannel));

    public string ChannelSwitchLabel => S["gamesetting.channel.switch"];

    public string ChannelSwitchWarning => S["gamesetting.channel.warning"];

    public IReadOnlyList<ChannelChoice> AvailableChannels => _availableChannels;

    public bool HasPendingChannelPlan => _pendingChannelPlan is not null;

    public bool ShowChannelSelector => !HasPendingChannelPlan && !IsPublisherUnavailable;

    public bool CanApplyChannelSwitch => HasPendingChannelPlan && !IsBusy && !_channelOperationActive;

    public IReadOnlyList<ChannelDifferenceItem> ChannelDifferences => _channelDifferences;

    public string ChannelDifferencesHeader => S["gamesetting.channel.differences.header"];

    public string ChannelDifferencesSummary => _pendingChannelPlan is { } plan
        ? Fill(
            "gamesetting.channel.differences.summary",
            plan.Differences.Count.ToString("N0", CultureInfo.CurrentCulture),
            plan.Update.DownloadCount.ToString("N0", CultureInfo.CurrentCulture),
            Humanise.Bytes(plan.Update.BytesToTransfer),
            plan.Update.RemoveCount.ToString("N0", CultureInfo.CurrentCulture))
        : string.Empty;

    public string ApplyChannelSwitchLabel => S["gamesetting.channel.differences.apply"];

    public string DismissChannelDifferencesLabel => S["gamesetting.channel.differences.dismiss"];

    public ChannelChoice? SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            if (Equals(_selectedChannel, value)) return;
            this.RaiseAndSetIfChanged(ref _selectedChannel, value);
            this.RaisePropertyChanged(nameof(CanSwitchChannel));
        }
    }

    public bool CanSwitchChannel =>
        IsInstalled && !IsBusy && !_channelOperationActive && _currentChannel is not null &&
        !HasPendingChannelPlan &&
        SelectedChannel is { } selected &&
        !string.Equals(selected.Channel.Id, _currentChannel.Id, StringComparison.Ordinal);

    public bool IsBusy
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanApplyChannelSwitch));
        }
    }

    public ReactiveCommand<RxVoid, RxVoid> Uninstall { get; }

    public ReactiveCommand<RxVoid, RxVoid> SwitchChannel { get; }

    public ReactiveCommand<RxVoid, RxVoid> ApplyChannelSwitch { get; }

    public ReactiveCommand<RxVoid, RxVoid> DismissChannelDifferences { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        ChangeInstallPath.ThrownExceptions,
        OpenInstallFolder.ThrownExceptions,
        OpenClientLogs.ThrownExceptions,
        Uninstall.ThrownExceptions,
        SwitchChannel.ThrownExceptions,
        ApplyChannelSwitch.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        Injection?.Activator.Activate().DisposeWith(disposables);

        _registry.Installed
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => Reload())
            .DisposeWith(disposables);

        _settings.GameChanged
            .Where(g => string.Equals(g.AppCode, _appCode, StringComparison.Ordinal))
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(ReadFrom)
            .DisposeWith(disposables);

        _channels.Progress
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(progress =>
            {
                _channelOperationActive = progress is { } value &&
                    string.Equals(value.AppCode, _appCode, StringComparison.Ordinal);
                this.RaisePropertyChanged(nameof(CanApplyChannelSwitch));
                this.RaisePropertyChanged(nameof(CanSwitchChannel));
            })
            .DisposeWith(disposables);

        if (_auditMode) _ = RefreshChannelAsync();
    }

    private void Reload()
    {
        _installed = string.IsNullOrEmpty(_appCode) ? null : _registry.Find(_appCode);
        ReadFrom(string.IsNullOrEmpty(_appCode) ? new GameSettings() : _settings.GetGame(_appCode));
    }

    private void ReadFrom(GameSettings game)
    {
        _applying = true;
        try
        {
            InstallPath = _installed?.InstallPath ?? game.InstallPath;
            _installedVersion = _installed?.Version ?? game.InstalledVersion;
            UseDirectX11 = game.RenderMode == RenderMode.DirectX11;
            DeepProfiler = game.DeepProfiler;
            LaunchArguments = game.LaunchArguments;

        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(IsInstalled));
        this.RaisePropertyChanged(nameof(IsNotInstalled));
        this.RaisePropertyChanged(nameof(ShowChannelSettings));
        this.RaisePropertyChanged(nameof(VersionText));
        this.RaisePropertyChanged(nameof(SizeOnDiskText));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
    }

    private void PersistGame(Func<GameSettings, GameSettings> mutate)
    {
        if (string.IsNullOrEmpty(_appCode)) return;
        _ = _settings.UpdateGameAsync(_appCode, mutate);
    }

    private void OpenClientLogFolder()
    {
        if (!SupportsTroubleshooting || _installed?.InstallPath is not { Length: > 0 } root ||
            !Directory.Exists(root)) return;

        var folder = Path.Combine(root, "Endfield_Data", "Persistent", "Logs");
        while (!string.Equals(folder, root, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(folder))
        {
            if (Path.GetDirectoryName(folder) is not { } parent) return;
            folder = parent;
        }
        _platform.OpenFolder(folder);
    }

    private async Task ChangeInstallPathAsync()
    {
        var installed = _registry.Find(_appCode);
        if (installed is null || KnownGames.ByAppCode(_appCode) is not { } game || !CanRelinkInstall()) return;

        var picked = await _platform
            .PickFolderAsync(S["gameresource.select_installation_path"], InstallPath)
            .ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked)) return;
        var target = await GameProbe.FindInstallForRelinkAsync(picked, game);
        var path = target?.InstallPath ?? picked;
        if (string.Equals(path, installed.InstallPath, StringComparison.OrdinalIgnoreCase)) return;

        var channel = GameChannel.Find(installed.Channel, installed.SubChannel);
        var expectedAppCode = KnownGames.PublisherAppCode(_appCode, channel?.Region ?? _settings.Launcher.Publisher);
        var targetAppCode = target?.Config?.AppCode;
        var problem = InstallLocations.CheckInstallLocation(path, _appCode) switch
        {
            InstallPathIssue.LauncherDirectory => "gameresource.current_directory_launcher_file_directory_change_another",
            InstallPathIssue.TooLong => "gameresource.installation_path_too_long_reselect",
            _ when targetAppCode is null => "gameresource.game_installation_not_found",
            _ when KnownGames.ByAppCode(targetAppCode)?.AppCode != _appCode =>
                "gameresource.there_already_other_game_resources_selected_directory",
            _ when !targetAppCode.Equals(expectedAppCode, StringComparison.OrdinalIgnoreCase) ||
                   installed.ChannelId is { } channelId && target?.ChannelId != channelId =>
                "gameresource.game_resources_selected_folder_don_t_match",
            _ => null,
        };
        if (problem is not null || target is null)
        {
            await Dialogs.ConfirmAsync(new ConfirmRequest(S["gameresource.prompt"],
                S[problem ?? "gameresource.game_installation_not_found"], S["gameresource.ok"], ShowCancel: false));
            return;
        }

        if (!CanRelinkInstall() || !string.Equals(_registry.Find(_appCode)?.InstallPath, installed.InstallPath,
                StringComparison.OrdinalIgnoreCase)) return;

        await _settings.UpdateGameAsync(_appCode, current => current with
        {
            InstallPath = path,
            InstalledVersion = target.Version,
            ServerId = target.ChannelId,
        });
        await _registry.RefreshAsync().ConfigureAwait(true);
    }

    private bool CanRelinkInstall()
    {
        if (!_channelOperationActive && !_actions.IsBusyFor(_appCode) && !_preDownload.IsBusyFor(_appCode)) return true;
        _toasts.Show(S["gameresource.finish_tasks_before_relinking"], ToastKind.Warning);
        return false;
    }

    private async Task RefreshChannelAsync()
    {
        if (string.IsNullOrWhiteSpace(_appCode) || !IsInstalled)
        {
            _currentChannel = null;
            SetAvailableChannels([]);
            this.RaisePropertyChanged(nameof(CurrentChannelText));
            return;
        }

        try
        {
            // 当前渠道只读取本地 config.ini；可切换渠道来自代码内置列表，不做联网探测。
            _currentChannel = await _channels.GetCurrentAsync(_appCode).ConfigureAwait(true);
            RefreshChannelChoices();
            RaiseChannelProperties();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ChannelSwitchException)
        {
            _currentChannel = null;
            SetAvailableChannels([]);
            RaiseChannelProperties();
        }
    }

    private void RefreshChannelChoices()
    {
        var publisher = _settings.Launcher.Publisher;
        var choices = IsInstalled
            ? GameChannel.ForPublisher(_appCode, publisher).Select(channel => new ChannelChoice(channel, ChannelName(channel))).ToList()
            : [];
        if (_currentChannel is { } detected && detected.Region == publisher &&
            choices.All(choice => choice.Channel.Id != detected.Id))
            choices.Insert(0, new ChannelChoice(detected, ChannelName(detected)));
        SetAvailableChannels(choices);
    }

    private void SetAvailableChannels(IReadOnlyList<ChannelChoice> choices)
    {
        // 必须先发布列表再发布选中项，否则 ComboBox 会按旧的空列表把选中项回写成 null。
        _selectedChannel = null;
        _availableChannels = choices;
        this.RaisePropertyChanged(nameof(AvailableChannels));

        _selectedChannel = choices.FirstOrDefault(choice =>
            string.Equals(choice.Channel.Id, _currentChannel?.Id, StringComparison.Ordinal)) ??
            (choices is [var first, ..] ? first : null);
        this.RaisePropertyChanged(nameof(SelectedChannel));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
    }

    private void RaiseChannelProperties()
    {
        this.RaisePropertyChanged(nameof(CurrentChannelText));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
        this.RaisePropertyChanged(nameof(HasPendingChannelPlan));
        this.RaisePropertyChanged(nameof(IsPublisherUnavailable));
        this.RaisePropertyChanged(nameof(ShowChannelSelector));
        this.RaisePropertyChanged(nameof(ChannelDifferences));
        this.RaisePropertyChanged(nameof(ChannelDifferencesSummary));
    }

    private async Task SwitchChannelAsync()
    {
        if (!CanSwitchChannel || SelectedChannel is not { } selected) return;

        IsBusy = true;
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
        try
        {
            // 同一 appcode 已存在目标渠道安装时只切换启动目标，不改写任何安装文件。
            var installedTarget = _installed?.Installations.FirstOrDefault(item =>
                string.Equals(item.ChannelId, selected.Channel.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.ChannelId,
                    $"{selected.Channel.Channel}:{selected.Channel.SubChannel}",
                    StringComparison.OrdinalIgnoreCase));
            if (installedTarget is not null)
            {
                if (_currentChannel?.Region != selected.Channel.Region && !await Dialogs.ConfirmAsync(
                        ChannelSwitchLabel, Fill("gamesetting.publisher.confirm_installed", ChannelName(selected.Channel)),
                        ChannelSwitchLabel, Tr("gameresource.cancel")).ConfigureAwait(true))
                    return;

                if (!await _registry
                        .SelectInstallationAsync(_appCode, selected.Channel.Id)
                        .ConfigureAwait(true))
                    throw new ChannelSwitchException("The selected channel installation is unavailable.");

                _toasts.Show(
                    Fill("gamesetting.channel.success", ChannelName(selected.Channel)),
                    ToastKind.Success);
                Reload();
                await RefreshChannelAsync().ConfigureAwait(true);
                return;
            }

            // 渠道规划和切换会处理数万条清单路径，不能让首次同步准备工作占用 UI 调度线程。
            var plan = await Task.Run(
                () => _channels.PlanAsync(_appCode, selected.Channel)).ConfigureAwait(true);
            _pendingChannelPlan = plan;
            _channelDifferences = [.. plan.Differences.Select(d =>
                new ChannelDifferenceItem(
                    d.Path,
                    DifferenceActionText(d),
                    Humanise.Bytes(d.Size),
                    d.Reason))];
            RaiseChannelProperties();
        }
        catch (PublisherSourceVersionException)
        {
            _toasts.Show(S["gamesetting.publisher.update_source"], ToastKind.Warning);
        }
        catch (Exception ex) when (ex is ChannelSwitchException or HttpRequestException or IOException)
        {
            _toasts.Show(
                ex is ChannelSwitchException
                    ? ChannelSwitchWarning
                    : S["gamesetting.channel.network_error"],
                ToastKind.Error);
        }
        catch (OperationCanceledException)
        {
            _toasts.Show(ChannelSwitchWarning, ToastKind.Warning);
        }
        finally
        {
            IsBusy = false;
            this.RaisePropertyChanged(nameof(CanSwitchChannel));
        }
    }

    private async Task ApplyChannelSwitchAsync()
    {
        if (IsBusy || _pendingChannelPlan is not { } plan) return;

        var confirmed = await Dialogs.ConfirmAsync(
            ChannelSwitchLabel,
            Fill(
                "gamesetting.channel.confirm",
                ChannelName(plan.Current),
                ChannelName(plan.Target),
                plan.Update.DownloadCount.ToString("N0", CultureInfo.CurrentCulture),
                Humanise.Bytes(plan.Update.BytesToTransfer),
                plan.Update.RemoveCount.ToString("N0", CultureInfo.CurrentCulture)),
            ChannelSwitchLabel,
            Tr("gameresource.cancel"),
            destructive: true).ConfigureAwait(true);
        if (!confirmed) return;

        IsBusy = true;
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
        try
        {
            var result = await Task.Run(() => _channels.SwitchAsync(plan)).ConfigureAwait(true);
            if (result.Status == InstallStatus.Cancelled) return;

            if (!result.Succeeded)
                throw new ChannelSwitchException(result.Error ?? ChannelSwitchWarning);

            _toasts.Show(Fill("gamesetting.channel.success", ChannelName(plan.Target)), ToastKind.Success);
            ClearPendingChannelPlan();
            Reload();
            await RefreshChannelAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InstallException or HttpRequestException or IOException)
        {
            _toasts.Show(
                ex is InstallException
                    ? ChannelSwitchWarning
                    : S["gamesetting.channel.network_error"],
                ToastKind.Error);
        }
        catch (OperationCanceledException)
        {
            _toasts.Show(ChannelSwitchWarning, ToastKind.Warning);
        }
        finally
        {
            IsBusy = false;
            this.RaisePropertyChanged(nameof(CanSwitchChannel));
        }
    }

    private void ClearPendingChannelPlan()
    {
        _pendingChannelPlan = null;
        _channelDifferences = [];
        SelectedChannel = AvailableChannels.FirstOrDefault(choice =>
            string.Equals(choice.Channel.Id, _currentChannel?.Id, StringComparison.Ordinal));
        RaiseChannelProperties();
    }

    private string DifferenceActionText(ChannelSwitchDifference difference) => difference.Action switch
    {
        FileAction.Remove => S["gamesetting.channel.differences.remove"],
        FileAction.Download when difference.CurrentMd5 is null => S["gamesetting.channel.differences.add"],
        FileAction.Download => S["gamesetting.channel.differences.replace"],
        FileAction.Patch => S["gamesetting.channel.differences.replace"],
        _ => S["gamesetting.channel.differences.change"],
    };

    private string ChannelName(GameChannel channel) => channel.DisplayNameKey is { Length: > 0 } key
        ? S[key]
        : Fill("gamesetting.channel.discovered", channel.Channel, channel.SubChannel);

    private async Task UninstallAsync()
    {
        if (IsBusy || _installed is not { } install) return;

        IsBusy = true;
        try
        {
            if (InstallLocations.IsOfficialLauncherPath(install.InstallPath))
            {
                _toasts.Show(Tr("gameresource.uninstallation_failed"), ToastKind.Error);
                return;
            }

            var survey = await _uninstallSurvey.LoadAsync(install, _settings.Launcher.Language);
            var activeTransfer = _actions.HasActiveTransfer(_appCode) || _preDownload.IsBusyFor(_appCode);
            var prompt = Tr("gameresource.sure_uninstall_game");
            if (activeTransfer)
                prompt += "\n" + Tr("gameresource.re_currently_downloading_game_confirming_uninstallation");
            var message = DestructiveMessage.Compose(prompt,
                (LocationHeader, install.InstallPath),
                (SizeOnDiskLabel, Humanise.Bytes(install.SizeOnDisk)));
            var confirmed = await Dialogs.ConfirmAsync(new ConfirmRequest(UninstallLabel, message,
                UninstallLabel, Tr("gameresource.cancel"), Destructive: true, Detail: survey));
            if (!confirmed || !await _runningGame.ConfirmClosedAsync(_appCode) ||
                _registry.Find(_appCode) is not { } current ||
                !string.Equals(current.InstallPath, install.InstallPath, StringComparison.OrdinalIgnoreCase) ||
                current.Version != install.Version || current.Channel != install.Channel || current.SubChannel != install.SubChannel)
                return;

            if (!await _actions.StopTransferForUninstallAsync(_appCode, activeTransfer) ||
                !await _preDownload.StopTransferForUninstallAsync(_appCode, activeTransfer))
            {
                _toasts.Show(Tr("gameresource.uninstallation_failed"), ToastKind.Error);
                return;
            }

            await _actions.UninstallAsync(_appCode).ConfigureAwait(true);

            if (_registry.Find(_appCode) is not null)
            {
                _toasts.Show(Tr("gameresource.uninstallation_failed"), ToastKind.Error);
                return;
            }

            if (survey is not null) _uninstallSurvey.Record(install, survey);
            _toasts.Show(Tr("gameresource.uninstallation_successful"), ToastKind.Success);
            RequestClose();
        }
        catch (Exception)
        {
            _toasts.Show(Tr("gameresource.uninstallation_failed"), ToastKind.Error);
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed record InjectionMethodChoice(InjectionMethod Method, string DisplayName);

public sealed record ChannelChoice(GameChannel Channel, string DisplayName);

public sealed record ChannelDifferenceItem(
    string Path,
    string ActionText,
    string SizeText,
    string Reason)
{
    public string Tooltip => $"{Path} - {Reason}";
}
