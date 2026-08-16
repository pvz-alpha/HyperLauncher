using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record IntegrityCheckRequest(string Uuid, bool RepairWhenDamaged = false);

public sealed class GameSettingsViewModel : DialogViewModelBase, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IGameSelectionService _selection;
    private readonly IGameRegistry _registry;
    private readonly IGameActionService _actions;
    private readonly IShortcutService _shortcuts;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;
    private readonly Subject<string?> _argumentsChanged = new();

    private bool _applying;
    private string _uuid;
    private InstalledGame? _installed;
    private string? _installPath;
    private string? _installedVersion;
    private bool _autoUpdate;
    private bool _useDirectX11;
    private string? _launchArguments;
    private bool _busy;

    public GameSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IGameSelectionService selection,
        IGameRegistry registry,
        IGameActionService actions,
        IShortcutService shortcuts,
        IToastService toasts,
        IDialogPlatform platform,
        string? uuid = null)
        : base(dialogs, localization)
    {
        _settings = settings;
        _selection = selection;
        _registry = registry;
        _actions = actions;
        _shortcuts = shortcuts;
        _toasts = toasts;
        _platform = platform;

        _uuid = uuid ?? selection.CurrentGame?.Uuid ?? "";
        GameName = selection.CurrentGame?.DisplayName ?? selection.CurrentGame?.GameName ?? "";

        Reload();

        ChangeInstallPath = ReactiveCommand.CreateFromTask(ChangeInstallPathAsync);
        OpenInstallFolder = ReactiveCommand.Create(() => _platform.OpenFolder(_installPath ?? ""));
        Verify = ReactiveCommand.Create(() =>
            Dialogs.Show(AppDialog.IntegrityCheck, new IntegrityCheckRequest(_uuid)));
        Repair = ReactiveCommand.CreateFromTask(RepairAsync);
        CreateShortcut = ReactiveCommand.CreateFromTask(CreateShortcutAsync);
        Uninstall = ReactiveCommand.CreateFromTask(UninstallAsync);
    }

    public GameSettingsViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameRegistry>(),
            AppHost.GetForDesign<IGameActionService>(),
            AppHost.GetForDesign<IShortcutService>(),
            AppHost.GetForDesign<IToastService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["mainBtn.gameSettings"];

    public override string? Subtitle => string.IsNullOrEmpty(GameName) ? null : GameName;

    public string GameName { get; }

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

    public ReactiveCommand<Unit, Unit> ChangeInstallPath { get; }

    public ReactiveCommand<Unit, Unit> OpenInstallFolder { get; }

    public string LaunchHeader => S["gamesetting.endfield.startup_settings"];

    public string RenderModeLabel => S["gameresource.game_render_mode"];

    public string RenderModeHint => S["gameresource.if_startup_abnormal_try_switching_options"];

    public string VulkanLabel => S["gameresource.vulkan"];

    public string DirectX11Label => S["gameresource.directx_11"];

    public string ArgumentsLabel => S["gamesetting.endfield.startup_command_line"];

    public string ArgumentsPlaceholder => S["gamesetting.endfield.leave_field_empty_unless_absolutely_necessary"];

    public string AutoUpdateLabel => S["gamesetting.auto_update_game"];

    public bool UseDirectX11
    {
        get => _useDirectX11;
        set
        {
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

            if (!_applying) _argumentsChanged.OnNext(value);
        }
    }

    public bool AutoUpdate
    {
        get => _autoUpdate;
        set
        {
            if (_autoUpdate == value) return;
            this.RaiseAndSetIfChanged(ref _autoUpdate, value);

            if (!_applying) PersistGame(g => g with { AutoUpdate = value });
        }
    }

    public string MaintenanceHeader => S["gamesetting.advanced_settings"];

    public string VerifyLabel => S["mainBtn.checkGameComplete"];

    public string RepairLabel => S["game.start_repair"];

    public string ShortcutLabel => S["mainBtn.adddShortcut"];

    public string UninstallLabel => S["gameresource.uninstall_game"];

    public bool IsBusy
    {
        get => _busy;
        private set => this.RaiseAndSetIfChanged(ref _busy, value);
    }

    public ReactiveCommand<Unit, Unit> Verify { get; }

    public ReactiveCommand<Unit, Unit> Repair { get; }

    public ReactiveCommand<Unit, Unit> CreateShortcut { get; }

    public ReactiveCommand<Unit, Unit> Uninstall { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        ChangeInstallPath.ThrownExceptions,
        OpenInstallFolder.ThrownExceptions,
        Verify.ThrownExceptions,
        Repair.ThrownExceptions,
        CreateShortcut.ThrownExceptions,
        Uninstall.ThrownExceptions,
    ];

    protected override void OnActivated(CompositeDisposable disposables)
    {
        _selection.Current
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(OnSelectionChanged)
            .DisposeWith(disposables);

        _registry.Installed
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => Reload())
            .DisposeWith(disposables);

        _settings.GameChanged
            .Where(g => string.Equals(g.Uuid, _uuid, StringComparison.Ordinal))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(ReadFrom)
            .DisposeWith(disposables);

        _argumentsChanged
            .Throttle(TimeSpan.FromMilliseconds(400), RxSchedulers.TaskpoolScheduler)
            .SelectMany(text => Observable.FromAsync(ct =>
                _settings.UpdateGameAsync(_uuid, g => g with { LaunchArguments = text }, ct)))
            .Subscribe(static _ => { }, static _ => { })
            .DisposeWith(disposables);
    }

    public void Dispose() => _argumentsChanged.Dispose();

    private void OnSelectionChanged(Game? game)
    {
        if (game is null || string.Equals(game.Uuid, _uuid, StringComparison.Ordinal)) return;

        _uuid = game.Uuid;
        Reload();
    }

    private void Reload()
    {
        _installed = string.IsNullOrEmpty(_uuid) ? null : _registry.Find(_uuid);
        ReadFrom(string.IsNullOrEmpty(_uuid) ? new GameSettings() : _settings.GetGame(_uuid));
    }

    private void ReadFrom(GameSettings game)
    {
        _applying = true;
        try
        {
            InstallPath = game.InstallPath ?? _installed?.InstallPath;
            _installedVersion = game.InstalledVersion ?? _installed?.Version;
            AutoUpdate = game.AutoUpdate;
            UseDirectX11 = game.RenderMode == RenderMode.DirectX11;
            LaunchArguments = game.LaunchArguments;
        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(IsInstalled));
        this.RaisePropertyChanged(nameof(IsNotInstalled));
        this.RaisePropertyChanged(nameof(VersionText));
        this.RaisePropertyChanged(nameof(SizeOnDiskText));
    }

    private void PersistGame(Func<GameSettings, GameSettings> mutate)
    {
        if (string.IsNullOrEmpty(_uuid)) return;
        _ = _settings.UpdateGameAsync(_uuid, mutate);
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

    private async Task RepairAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Tr("game.one_click_repair_reminder"),
            DestructiveMessage.Compose(
                Tr("game.scan_currently_installed_game_performed_confirm_missing"),
                (LocationHeader, InstallPath),
                (SizeOnDiskLabel, SizeOnDiskText)),
            Tr("game.start_repair"),
            Tr("gameresource.cancel")).ConfigureAwait(true);

        if (!confirmed) return;

        Dialogs.Show(AppDialog.IntegrityCheck, new IntegrityCheckRequest(_uuid, RepairWhenDamaged: true));
    }

    private async Task CreateShortcutAsync()
    {
        var target = _installed?.ExecutablePath ?? _installed?.InstallPath;
        if (string.IsNullOrWhiteSpace(target)) return;

        var name = string.IsNullOrEmpty(GameName) ? _uuid : GameName;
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
            await _actions.UninstallAsync(_uuid).ConfigureAwait(true);
            await _registry.UnregisterAsync(_uuid).ConfigureAwait(true);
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
