using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record IntegrityCheckRequest(
    string AppCode,
    IntegrityReport Report,
    bool RepairWhenDamaged = false);

/// <summary>当前游戏设置、完整性检查和渠道切换规划的对话框状态。</summary>
public sealed class GameSettingsViewModel : DialogViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly IGameRegistry _registry;
    private readonly IGameActionService _actions;
    private readonly IShortcutService _shortcuts;
    private readonly IToastService _toasts;
    private readonly IChannelSwitchService _channels;
    private readonly IDialogPlatform _platform;

    private bool _applying;
    private readonly string _appCode;
    private InstalledGame? _installed;
    private string? _installPath;
    private string? _installedVersion;
    private bool _useDirectX11;
    private string? _launchArguments;
    private bool _injectionEnabled;
    private InjectionMethod _injectionMethod = InjectionMethod.RemoteThread;
    private InjectionMethodChoice? _selectedInjectionMethod;
    private IReadOnlyList<InjectionMethodChoice> _injectionMethods = [];
    private IReadOnlyList<string> _injectionDllPaths = [];
    private string? _selectedInjectionDllPath;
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
        IGameActionService actions,
        IShortcutService shortcuts,
        IToastService toasts,
        IChannelSwitchService channels,
        IDialogPlatform platform,
        string? appCode = null)
        : base(dialogs, localization)
    {
        _settings = settings;
        _registry = registry;
        _actions = actions;
        _shortcuts = shortcuts;
        _toasts = toasts;
        _channels = channels;
        _platform = platform;

        var selected = selection.CurrentGame;
        _appCode = appCode ?? selected?.AppCode ?? "";

        var game = string.IsNullOrEmpty(_appCode) ? null : catalog.Find(_appCode);
        if (game is null && string.Equals(selected?.AppCode, _appCode, StringComparison.Ordinal)) game = selected;

        GameName = game?.DisplayName ?? game?.GameName ?? "";
        SupportsRenderMode = KnownGames.ByIdentifier(_appCode)?.SupportsRenderMode == true;
        _injectionMethods = BuildInjectionMethods();

        Reload();

        ChangeInstallPath = ReactiveCommand.CreateFromTask(ChangeInstallPathAsync);
        OpenInstallFolder = ReactiveCommand.Create(() => _platform.OpenFolder(_installPath ?? ""));
        Verify = ReactiveCommand.CreateFromTask(VerifyAsync);
        Repair = ReactiveCommand.CreateFromTask(RepairAsync);
        CreateShortcut = ReactiveCommand.CreateFromTask(CreateShortcutAsync);
        Uninstall = ReactiveCommand.CreateFromTask(UninstallAsync);
        SwitchChannel = ReactiveCommand.CreateFromTask(SwitchChannelAsync);
        ApplyChannelSwitch = ReactiveCommand.CreateFromTask(ApplyChannelSwitchAsync);
        DismissChannelDifferences = ReactiveCommand.Create(ClearPendingChannelPlan);
        AddInjectionDlls = ReactiveCommand.CreateFromTask(AddInjectionDllsAsync);
        RemoveInjectionDll = ReactiveCommand.Create(RemoveSelectedInjectionDll);
    }

    public GameSettingsViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameCatalogService>(),
            AppHost.GetForDesign<IGameRegistry>(),
            AppHost.GetForDesign<IGameActionService>(),
            AppHost.GetForDesign<IShortcutService>(),
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<IChannelSwitchService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["mainBtn.gameSettings"];

    public override string? Subtitle => string.IsNullOrEmpty(GameName) ? null : GameName;

    public string GameName { get; }

    public bool SupportsRenderMode { get; }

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

    public string LaunchHeader => S["gamesetting.endfield.startup_settings"];

    public string RenderModeLabel => S["gameresource.game_render_mode"];

    public string RenderModeHint => S["gameresource.if_startup_abnormal_try_switching_options"];

    public string VulkanLabel => S["gameresource.vulkan"];

    public string DirectX11Label => S["gameresource.directx_11"];

    public string ArgumentsLabel => S["gamesetting.endfield.startup_command_line"];

    public string ArgumentsPlaceholder => S["gamesetting.endfield.leave_field_empty_unless_absolutely_necessary"];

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

            if (!_applying) PersistGame(g => g with { LaunchArguments = value });
        }
    }

    public string InjectionHeader => S["gamesetting.injection.header"];

    public string InjectionEnabledLabel => S["gamesetting.injection.enabled"];

    public string InjectionEnabledHint => S["gamesetting.injection.enabled_hint"];

    public bool InjectionEnabled
    {
        get => _injectionEnabled;
        set
        {
            if (_injectionEnabled == value) return;
            this.RaiseAndSetIfChanged(ref _injectionEnabled, value);
            if (!_applying)
                PersistGame(g => g with
                {
                    Injection = (g.Injection ?? new GameInjectionSettings()) with { Enabled = value },
                });
        }
    }

    public string InjectionMethodLabel => S["gamesetting.injection.method"];

    public string InjectionMethodHint => S["gamesetting.injection.method_hint"];

    public string InjectionDllsLabel => S["gamesetting.injection.dlls"];

    public string AddInjectionDllLabel => S["gamesetting.injection.add"];

    public string RemoveInjectionDllLabel => S["gamesetting.injection.remove"];

    public string InjectionDllsEmptyText => S["gamesetting.injection.empty"];

    public IReadOnlyList<InjectionMethodChoice> InjectionMethods => _injectionMethods;

    public InjectionMethodChoice? SelectedInjectionMethod
    {
        get => _selectedInjectionMethod;
        set
        {
            // ComboBox 在刷新 ItemsSource 时会短暂写入 null；这不是用户修改，不应覆盖已保存的方法。
            if (value is null)
            {
                if (_selectedInjectionMethod is not null)
                    this.RaiseAndSetIfChanged(ref _selectedInjectionMethod, null);
                return;
            }

            var method = value.Method;
            if (_injectionMethod == method && Equals(_selectedInjectionMethod, value)) return;

            _injectionMethod = method;
            this.RaiseAndSetIfChanged(ref _selectedInjectionMethod, value);
            if (!_applying)
                PersistGame(g => g with
                {
                    Injection = (g.Injection ?? new GameInjectionSettings()) with { Method = method },
                });
        }
    }

    public IReadOnlyList<string> InjectionDllPaths
    {
        get => _injectionDllPaths;
        private set
        {
            if (ReferenceEquals(_injectionDllPaths, value)) return;
            this.RaiseAndSetIfChanged(ref _injectionDllPaths, value);
            this.RaisePropertyChanged(nameof(HasInjectionDlls));
            this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
        }
    }

    public string? SelectedInjectionDllPath
    {
        get => _selectedInjectionDllPath;
        set
        {
            if (string.Equals(_selectedInjectionDllPath, value, StringComparison.Ordinal)) return;
            this.RaiseAndSetIfChanged(ref _selectedInjectionDllPath, value);
            this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
        }
    }

    public bool HasInjectionDlls => _injectionDllPaths.Count > 0;

    public bool CanRemoveInjectionDll => !string.IsNullOrWhiteSpace(_selectedInjectionDllPath);

    public string MaintenanceHeader => S["gamesetting.advanced_settings"];

    public string VerifyLabel => S["mainBtn.checkGameComplete"];

    public string RepairLabel => S["game.start_repair"];

    public string ShortcutLabel => S["mainBtn.adddShortcut"];

    public string UninstallLabel => S["gameresource.uninstall_game"];

    public string ChannelHeader => S["gamesetting.channel.header"];

    public string CurrentChannelText => Fill(
        "gamesetting.channel.current",
        _currentChannel is null ? S["gamesetting.channel.unknown"] : ChannelName(_currentChannel));

    public string ChannelSwitchLabel => S["gamesetting.channel.switch"];

    public string ChannelSwitchWarning => S["gamesetting.channel.warning"];

    public IReadOnlyList<ChannelChoice> AvailableChannels => _availableChannels;

    public bool HasPendingChannelPlan => _pendingChannelPlan is not null;

    public bool ShowChannelSelector => !HasPendingChannelPlan;

    public bool CanApplyChannelSwitch => HasPendingChannelPlan && !IsBusy && !_channelOperationActive;

    public IReadOnlyList<ChannelDifferenceItem> ChannelDifferences => _channelDifferences;

    public string ChannelDifferencesHeader => S["gamesetting.channel.differences.header"];

    public string ChannelDifferencesSummary => _pendingChannelPlan is { } plan
        ? Fill(
            "gamesetting.channel.differences.summary",
            plan.Differences.Count.ToString("N0"),
            plan.Update.DownloadCount.ToString("N0"),
            Humanise.Bytes(plan.Update.BytesToTransfer),
            plan.Update.RemoveCount.ToString("N0"))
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

    public ReactiveCommand<RxVoid, RxVoid> Verify { get; }

    public ReactiveCommand<RxVoid, RxVoid> Repair { get; }

    public ReactiveCommand<RxVoid, RxVoid> CreateShortcut { get; }

    public ReactiveCommand<RxVoid, RxVoid> Uninstall { get; }

    public ReactiveCommand<RxVoid, RxVoid> SwitchChannel { get; }

    public ReactiveCommand<RxVoid, RxVoid> ApplyChannelSwitch { get; }

    public ReactiveCommand<RxVoid, RxVoid> DismissChannelDifferences { get; }

    public ReactiveCommand<RxVoid, RxVoid> AddInjectionDlls { get; }

    public ReactiveCommand<RxVoid, RxVoid> RemoveInjectionDll { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        ChangeInstallPath.ThrownExceptions,
        OpenInstallFolder.ThrownExceptions,
        Verify.ThrownExceptions,
        Repair.ThrownExceptions,
        CreateShortcut.ThrownExceptions,
        Uninstall.ThrownExceptions,
        SwitchChannel.ThrownExceptions,
        ApplyChannelSwitch.ThrownExceptions,
        AddInjectionDlls.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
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

        _ = RefreshChannelAsync();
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
            InstallPath = game.InstallPath ?? _installed?.InstallPath;
            _installedVersion = game.InstalledVersion ?? _installed?.Version;
            UseDirectX11 = game.RenderMode == RenderMode.DirectX11;
            LaunchArguments = game.LaunchArguments;

            var injection = game.Injection ?? new GameInjectionSettings();
            _injectionEnabled = injection.Enabled;
            _injectionMethod = Enum.IsDefined(injection.Method)
                ? injection.Method
                : InjectionMethod.RemoteThread;
            _selectedInjectionMethod = _injectionMethods.FirstOrDefault(
                option => option.Method == _injectionMethod);
            _injectionDllPaths = NormalizeDllPaths(injection.DllPaths);
            _selectedInjectionDllPath = null;
        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(IsInstalled));
        this.RaisePropertyChanged(nameof(IsNotInstalled));
        this.RaisePropertyChanged(nameof(VersionText));
        this.RaisePropertyChanged(nameof(SizeOnDiskText));
        this.RaisePropertyChanged(nameof(InjectionEnabled));
        this.RaisePropertyChanged(nameof(SelectedInjectionMethod));
        this.RaisePropertyChanged(nameof(InjectionDllPaths));
        this.RaisePropertyChanged(nameof(HasInjectionDlls));
        this.RaisePropertyChanged(nameof(SelectedInjectionDllPath));
        this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
    }

    private void PersistGame(Func<GameSettings, GameSettings> mutate)
    {
        if (string.IsNullOrEmpty(_appCode)) return;
        _ = _settings.UpdateGameAsync(_appCode, mutate);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();

        _injectionMethods = BuildInjectionMethods();
        _selectedInjectionMethod = _injectionMethods.FirstOrDefault(
            option => option.Method == _injectionMethod);
        this.RaisePropertyChanged(nameof(InjectionMethods));
        this.RaisePropertyChanged(nameof(SelectedInjectionMethod));
    }

    private IReadOnlyList<InjectionMethodChoice> BuildInjectionMethods() =>
    [
        new(InjectionMethod.RemoteThread, S["gamesetting.injection.method.remote_thread"]),
        new(InjectionMethod.ThreadContext, S["gamesetting.injection.method.thread_context"]),
    ];

    private async Task AddInjectionDllsAsync()
    {
        var picked = await _platform
            .PickFilesAsync(
                S["gamesetting.injection.file_picker_title"],
                InstallPath,
                allowMultiple: true)
            .ConfigureAwait(true);

        if (picked.Count == 0) return;

        var paths = _injectionDllPaths
            .Concat(picked)
            .Select(NormalizeDllPath)
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths.SequenceEqual(_injectionDllPaths, StringComparer.OrdinalIgnoreCase)) return;

        InjectionDllPaths = paths;
        PersistGame(g => g with
        {
            Injection = (g.Injection ?? new GameInjectionSettings()) with { DllPaths = paths },
        });
    }

    private void RemoveSelectedInjectionDll()
    {
        var selected = _selectedInjectionDllPath;
        if (string.IsNullOrWhiteSpace(selected)) return;

        var paths = _injectionDllPaths
            .Where(path => !string.Equals(path, selected, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        SelectedInjectionDllPath = null;
        if (paths.Length == _injectionDllPaths.Count) return;

        InjectionDllPaths = paths;
        PersistGame(g => g with
        {
            Injection = (g.Injection ?? new GameInjectionSettings()) with { DllPaths = paths },
        });
    }

    private static IReadOnlyList<string> NormalizeDllPaths(IEnumerable<string>? paths)
    {
        if (paths is null) return [];

        return paths
            .Select(NormalizeDllPath)
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? NormalizeDllPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var fullPath = Path.GetFullPath(path.Trim());
            return string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase)
                ? fullPath
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (PathTooLongException)
        {
            return null;
        }
    }

    private async Task ChangeInstallPathAsync()
    {
        var picked = await _platform
            .PickFolderAsync(S["gameresource.select_installation_path"], InstallPath)
            .ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(picked)) return;
        if (string.Equals(picked, InstallPath, StringComparison.OrdinalIgnoreCase)) return;

        if (IsInstalled)
        {
            var confirmed = await Dialogs.ConfirmAsync(
                ChangePathLabel,
                DestructiveMessage.Compose(
                    Tr("gamesetting.change_path_warning"),
                    (LocationHeader, InstallPath),
                    (ChangePathLabel, picked),
                    (SizeOnDiskLabel, SizeOnDiskText)),
                Tr("gameresource.ok"),
                Tr("gameresource.cancel")).ConfigureAwait(true);

            if (!confirmed) return;
        }

        InstallPath = picked;
        PersistGame(g => g with { InstallPath = picked });
        await _registry.RefreshAsync().ConfigureAwait(true);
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
            var available = await _channels.GetAvailableChannelsAsync(_appCode).ConfigureAwait(true);
            var choices = available
                .Select(channel => new ChannelChoice(channel, ChannelName(channel)))
                .ToList();
            if (_currentChannel is { } detected &&
                choices.All(choice => !string.Equals(choice.Channel.Id, detected.Id, StringComparison.Ordinal)))
            {
                choices.Insert(0, new ChannelChoice(detected, ChannelName(detected)));
            }

            SetAvailableChannels(choices);
            RaiseChannelProperties();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ChannelSwitchException)
        {
            _currentChannel = null;
            SetAvailableChannels([]);
            RaiseChannelProperties();
        }
    }

    private void SetAvailableChannels(IReadOnlyList<ChannelChoice> choices)
    {
        // 必须先发布列表再发布选中项，否则 ComboBox 会按旧的空列表把选中项回写成 null。
        _selectedChannel = null;
        _availableChannels = choices;
        this.RaisePropertyChanged(nameof(AvailableChannels));

        _selectedChannel = choices.FirstOrDefault(choice =>
            string.Equals(choice.Channel.Id, _currentChannel?.Id, StringComparison.Ordinal));
        this.RaisePropertyChanged(nameof(SelectedChannel));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
    }

    private void RaiseChannelProperties()
    {
        this.RaisePropertyChanged(nameof(CurrentChannelText));
        this.RaisePropertyChanged(nameof(CanSwitchChannel));
        this.RaisePropertyChanged(nameof(HasPendingChannelPlan));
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
                plan.Update.DownloadCount.ToString("N0"),
                Humanise.Bytes(plan.Update.BytesToTransfer),
                plan.Update.RemoveCount.ToString("N0")),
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
            await _registry.RefreshAsync().ConfigureAwait(true);
            await RefreshChannelAsync().ConfigureAwait(true);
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

    private async Task RepairAsync()
    {
        RequestClose();
        var report = await _actions.CheckGameCompleteAsync(_appCode).ConfigureAwait(true);
        if (report is not null)
        {
            Dialogs.Show(
                AppDialog.IntegrityCheck,
                new IntegrityCheckRequest(_appCode, RepairWhenDamaged: true, Report: report));
        }
    }

    private async Task VerifyAsync()
    {
        RequestClose();
        var report = await _actions.CheckGameCompleteAsync(_appCode).ConfigureAwait(true);
        if (report is not null)
            Dialogs.Show(AppDialog.IntegrityCheck, new IntegrityCheckRequest(_appCode, Report: report));
    }

    private async Task CreateShortcutAsync()
    {
        var target = _installed?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            _toasts.Show(Tr("game.network_data_exception_start_game_failed"), ToastKind.Error);
            return;
        }

        var name = string.IsNullOrEmpty(GameName) ? _appCode : GameName;
        var created = await _shortcuts
            .CreateDesktopShortcutAsync(name, target, LaunchArguments)
            .ConfigureAwait(true);

        _toasts.Show(
            created ? Tr("webdata.create_game_shortcut_successful") : Tr("game.network_data_exception_start_game_failed"),
            created ? ToastKind.Success : ToastKind.Error);
    }

    private async Task UninstallAsync()
    {
        if (IsBusy || _installed is null) return;

        var confirmed = await Dialogs.ConfirmAsync(
            UninstallLabel,
            DestructiveMessage.Compose(
                Tr("gameresource.sure_uninstall_game"),
                (LocationHeader, _installed.InstallPath),
                (SizeOnDiskLabel, Humanise.Bytes(_installed.SizeOnDisk))),
            UninstallLabel,
            Tr("gameresource.cancel"),
            destructive: true).ConfigureAwait(true);

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await _actions.UninstallAsync(_appCode).ConfigureAwait(true);

            if (_registry.Find(_appCode) is not null)
            {
                _toasts.Show(Tr("gameresource.uninstallation_failed"), ToastKind.Error);
                return;
            }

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
