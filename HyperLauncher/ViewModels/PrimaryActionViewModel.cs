using System.Diagnostics;
using System.Globalization;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public sealed class PrimaryActionViewModel : ViewModelBase, IDisposable
{
    private readonly IGameActionService _action;
    private readonly IGameSelectionService _selection;
    private readonly ILocalizationService _localization;
    private readonly ISettingsService _settings;
    private readonly IGameRegistry _registry;
    private readonly IDownloadCacheService _cache;
    private readonly IShortcutService _shortcuts;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly IChannelSwitchService _channels;

    private readonly StateSignal<MainButtonState> _stateChanges = new(MainButtonState.DownloadGame);

    private MainButtonPresentation _presentation = new() { State = MainButtonState.DownloadGame };
    private DownloadState? _progress;
    private ChannelSwitchProgress? _channelProgress;
    private Game? _game;

    private MainButtonState _state = MainButtonState.DownloadGame;
    private string _label = "";
    private bool _isMenuVisible = true;
    private GameTheme _accent = GameTheme.Endfield;
    private IReadOnlyList<ActionMenuEntry> _menu = [];

    public PrimaryActionViewModel(
        IGameActionService action,
        IGameSelectionService selection,
        ILocalizationService localization,
        ISettingsService settings,
        IGameRegistry registry,
        IDownloadCacheService cache,
        IShortcutService shortcuts,
        IDialogService dialogs,
        IToastService toasts,
        IChannelSwitchService channels)
    {
        _action = action;
        _selection = selection;
        _localization = localization;
        _settings = settings;
        _registry = registry;
        _cache = cache;
        _shortcuts = shortcuts;
        _dialogs = dialogs;
        _toasts = toasts;
        _channels = channels;

        _game = selection.CurrentGame;

        var states = _stateChanges.DistinctUntilChanged();

        Primary = ReactiveCommand.CreateFromTask(
            InvokePrimaryAsync,
            states.Select(ActionPolicy.CanInvoke));

        Pause = ReactiveCommand.CreateFromTask(
            PauseCurrentAsync,
            states.Select(static s => s == MainButtonState.Downloading));

        Resume = ReactiveCommand.CreateFromTask(
            ResumeCurrentAsync,
            states.Select(static s => s is MainButtonState.DownloadPaused or MainButtonState.ContinueDownload));

        Cancel = ReactiveCommand.CreateFromTask(
            CancelCurrentAsync,
            states.Select(CanCancelCurrent));

        Retry = ReactiveCommand.CreateFromTask(
            () => _action.InvokeAsync(),
            states.Select(static s => s == MainButtonState.DownloadExcept));

        ClearDownloadCache = ReactiveCommand.CreateFromTask(ClearCacheAsync);

        OpenGameSettings = ReactiveCommand.Create(() =>
            _dialogs.Show(AppDialog.GameSettings, CurrentUuid));

        CheckGameComplete = ReactiveCommand.Create(
            () => _dialogs.Show(AppDialog.IntegrityCheck, CurrentUuid),
            states.Select(ActionPolicy.IsInstalledAndIdle));

        AddDesktopShortcut = ReactiveCommand.CreateFromTask(
            CreateShortcutAsync,
            states.Select(ActionPolicy.IsInstalled));

        ToggleRenderMode = ReactiveCommand.CreateFromTask(
            ToggleRenderModeAsync,
            states.Select(ActionPolicy.IsInstalledAndIdle));

        GoToStore = ReactiveCommand.Create(OpenStore);

        this.WhenActivated(disposables =>
        {
            _action.Presentation
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _presentation = p;
                    Refresh();
                })
                .DisposeWith(disposables);

            _action.Progress
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _progress = p;
                    Refresh();
                })
                .DisposeWith(disposables);

            _channels.Progress
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _channelProgress = p;
                    Refresh();
                })
                .DisposeWith(disposables);

            _selection.Current
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(g =>
                {
                    _game = g;
                    Refresh();
                })
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Refresh())
                .DisposeWith(disposables);

            _settings.GameChanged
                .Where(s => s.Uuid == CurrentUuid)
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Refresh())
                .DisposeWith(disposables);

            Signal.Merge(
                    Primary.ThrownExceptions,
                    Pause.ThrownExceptions,
                    Resume.ThrownExceptions,
                    Cancel.ThrownExceptions,
                    Retry.ThrownExceptions,
                    ClearDownloadCache.ThrownExceptions,
                    OpenGameSettings.ThrownExceptions,
                    CheckGameComplete.ThrownExceptions,
                    AddDesktopShortcut.ThrownExceptions,
                    ToggleRenderMode.ThrownExceptions,
                    GoToStore.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[action-button] command failed: {ex}"))
                .DisposeWith(disposables);

            Refresh();
        });

        Refresh();
    }

    public MainButtonState State
    {
        get => _state;
        private set => this.RaiseAndSetIfChanged(ref _state, value);
    }

    public string Label
    {
        get => _label;
        private set => this.RaiseAndSetIfChanged(ref _label, value);
    }

    public string? Tooltip
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? SubLine
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? Readout
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public double Ratio
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsIndeterminate
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsMenuVisible
    {
        get => _isMenuVisible;
        private set => this.RaiseAndSetIfChanged(ref _isMenuVisible, value);
    }

    public GameTheme Accent
    {
        get => _accent;
        private set => this.RaiseAndSetIfChanged(ref _accent, value);
    }

    public IReadOnlyList<ActionMenuEntry> Menu
    {
        get => _menu;
        private set => this.RaiseAndSetIfChanged(ref _menu, value);
    }

    public string MenuTooltip => _localization["mainBtn.gameSettings"];

    public string? StoreUrl { get; set; }

    public ReactiveCommand<RxVoid, RxVoid> Primary { get; }

    public ReactiveCommand<RxVoid, RxVoid> Pause { get; }

    public ReactiveCommand<RxVoid, RxVoid> Resume { get; }

    public ReactiveCommand<RxVoid, RxVoid> Cancel { get; }

    public ReactiveCommand<RxVoid, RxVoid> Retry { get; }

    public ReactiveCommand<RxVoid, RxVoid> ClearDownloadCache { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenGameSettings { get; }

    public ReactiveCommand<RxVoid, RxVoid> CheckGameComplete { get; }

    public ReactiveCommand<RxVoid, RxVoid> AddDesktopShortcut { get; }

    public ReactiveCommand<RxVoid, RxVoid> ToggleRenderMode { get; }

    public ReactiveCommand<RxVoid, RxVoid> GoToStore { get; }

    public void Dispose()
    {
        Primary.Dispose();
        Pause.Dispose();
        Resume.Dispose();
        Cancel.Dispose();
        Retry.Dispose();
        ClearDownloadCache.Dispose();
        OpenGameSettings.Dispose();
        CheckGameComplete.Dispose();
        AddDesktopShortcut.Dispose();
        ToggleRenderMode.Dispose();
        GoToStore.Dispose();

        _stateChanges.Dispose();
    }

    private string CurrentUuid => _game?.Uuid ?? _presentation.Uuid;

    private void Refresh()
    {
        var channelProgress = string.Equals(
            _channelProgress?.Uuid,
            CurrentUuid,
            StringComparison.Ordinal)
            ? _channelProgress
            : null;
        var state = channelProgress is null
            ? _presentation.State
            : StateFor(channelProgress.Stage);
        var sourceProgress = channelProgress?.State ?? _progress;
        var display = ProgressDisplay.Resolve(
            sourceProgress,
            ActionPolicy.RateStateFor(state, _game?.State),
            CultureInfo.CurrentCulture);

        var showsProgress = channelProgress is not null ||
                            (ActionPolicy.IsProgress(state) && display.IsActive && _game?.IsPreDownload != true);

        State = state;
        _stateChanges.OnNext(state);

        Label = ResolveCaption(state, channelProgress is not null);
        Tooltip = channelProgress is not null || string.IsNullOrWhiteSpace(_presentation.Tooltip)
            ? Label
            : _presentation.Tooltip;
        Accent = _game?.Theme ?? GameTheme.Endfield;

        Ratio = showsProgress ? display.Ratio : 0;
        IsIndeterminate = showsProgress && display.IsIndeterminate;
        Readout = showsProgress && !display.IsIndeterminate
            ? display.Percent.ToString(CultureInfo.CurrentCulture) + "%"
            : null;

        SubLine = ComposeSubLine(state, display, showsProgress);
        IsMenuVisible = channelProgress is not null || ActionPolicy.HasMenu(state);
        Menu = channelProgress is { } active
            ? BuildChannelMenu(state, active)
            : BuildMenu(state);
    }

    private static MainButtonState StateFor(ChannelSwitchStage stage) => stage switch
    {
        ChannelSwitchStage.Detecting or ChannelSwitchStage.Verifying => MainButtonState.CheckingGameComplete,
        ChannelSwitchStage.Downloading => MainButtonState.Downloading,
        ChannelSwitchStage.Replacing => MainButtonState.Installing,
        ChannelSwitchStage.Paused => MainButtonState.DownloadPaused,
        _ => MainButtonState.Installing,
    };

    private string ResolveCaption(MainButtonState state, bool channelOperation)
    {
        if (!channelOperation && !string.IsNullOrWhiteSpace(_presentation.TextNormal)) return _presentation.TextNormal;

        var wire = ButtonCaptions.WireName(state);
        var key = ButtonCaptions.NormalPrefix + wire;
        var localized = _localization[key];

        return string.IsNullOrWhiteSpace(localized) || string.Equals(localized, key, StringComparison.Ordinal)
            ? wire
            : localized;
    }

    private IReadOnlyList<ActionMenuEntry> BuildChannelMenu(
        MainButtonState state, ChannelSwitchProgress progress)
    {
        var entries = new List<ActionMenuEntry>(2);
        if (progress.Stage == ChannelSwitchStage.Downloading)
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.pause"], Pause));
        }
        else if (progress.Stage == ChannelSwitchStage.Paused)
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.resume"], Resume));
        }

        entries.Add(new ActionMenuEntry(_localization["mainBtn.cancel"], Cancel)
        {
            StartsGroup = entries.Count > 0,
        });

        return entries;
    }

    private string? ComposeSubLine(MainButtonState state, DownloadDisplay display, bool showsProgress)
    {
        if (showsProgress)
        {
            var parts = new List<string>(3);
            if (display.ShowSpeed && display.SpeedText.Length > 0) parts.Add(display.SpeedText);
            if (display.ShowEta && display.EtaText.Length > 0) parts.Add(display.EtaText);
            if (display.ShowAmount && display.AmountText.Length > 0) parts.Add(display.AmountText);
            if (parts.Count > 0) return string.Join(" · ", parts);
        }

        if (!string.IsNullOrWhiteSpace(_presentation.SubTip)) return _presentation.SubTip;

        if (display.IsActive && display.ShowAmount && display.AmountText.Length > 0)
        {
            return display.AmountText;
        }

        if (ActionPolicy.IsInstalled(state) && CurrentUuid.Length > 0)
        {
            var version = _settings.GetGame(CurrentUuid).InstalledVersion;
            if (!string.IsNullOrWhiteSpace(version)) return version;
        }

        return null;
    }

    private IReadOnlyList<ActionMenuEntry> BuildMenu(MainButtonState state)
    {
        if (!ActionPolicy.HasMenu(state)) return [];

        var entries = new List<ActionMenuEntry>(8);

        if (state == MainButtonState.Downloading)
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.pause"], Pause));
        }

        if (state is MainButtonState.DownloadPaused or MainButtonState.ContinueDownload)
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.resume"], Resume));
        }

        if (state == MainButtonState.DownloadExcept)
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.retry"], Retry));
        }

        if (ActionPolicy.CanCancel(state))
        {
            entries.Add(new ActionMenuEntry(_localization["mainBtn.cancel"], Cancel));
        }

        if (ActionPolicy.HasStandardMenu(state))
        {
            var startsGroup = entries.Count > 0;

            entries.Add(new ActionMenuEntry(_localization["mainBtn.cleanDownloadCache"], ClearDownloadCache)
            {
                StartsGroup = startsGroup,
            });
            entries.Add(new ActionMenuEntry(_localization["mainBtn.gameSettings"], OpenGameSettings));
            entries.Add(new ActionMenuEntry(_localization["mainBtn.checkGameComplete"], CheckGameComplete));
            entries.Add(new ActionMenuEntry(_localization["mainBtn.adddShortcut"], AddDesktopShortcut));
            if (KnownGames.ByUuid(CurrentUuid)?.SupportsRenderMode == true)
            {
                entries.Add(new ActionMenuEntry(_localization["mainBtn.renderMode"], ToggleRenderMode)
                {
                    IsCheckable = true,
                    IsChecked = _settings.GetGame(CurrentUuid).RenderMode == RenderMode.DirectX11,
                });
            }
            entries.Add(new ActionMenuEntry(_localization["mainBtn.goToStore"], GoToStore)
            {
                StartsGroup = true,
            });
        }

        return entries;
    }

    private Task InvokePrimaryAsync()
    {
        if (IsChannelOperation)
        {
            return State == MainButtonState.DownloadPaused
                ? Task.Run(() => _channels.ResumeAsync(CurrentUuid))
                : Task.CompletedTask;
        }

        return State switch
        {
            MainButtonState.DownloadPaused => _action.ResumeAsync(),
            _ => _action.InvokeAsync(),
        };
    }

    private bool IsChannelOperation =>
        _channelProgress is not null &&
        string.Equals(_channelProgress.Uuid, CurrentUuid, StringComparison.Ordinal);

    private Task PauseCurrentAsync() =>
        IsChannelOperation ? _channels.PauseAsync(CurrentUuid) : _action.PauseAsync();

    private Task ResumeCurrentAsync() =>
        IsChannelOperation
            ? Task.Run(() => _channels.ResumeAsync(CurrentUuid))
            : _action.ResumeAsync();

    private Task CancelCurrentAsync() =>
        IsChannelOperation ? _channels.CancelAsync(CurrentUuid) : _action.CancelAsync();

    private bool CanCancelCurrent(MainButtonState state) =>
        IsChannelOperation || ActionPolicy.CanCancel(state);

    private async Task ClearCacheAsync()
    {
        var size = await _cache.MeasureAsync().ConfigureAwait(true);
        if (size <= 0)
        {
            _toasts.Show(_localization["mainBtn.toast.cacheEmpty"]);
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
                _localization["mainBtn.cleanDownloadCache"],
                _localization.Format("mainBtn.confirm.cleanDownloadCache", ByteScale.Format(size)),
                destructive: true)
            .ConfigureAwait(true);

        if (!confirmed) return;

        var freed = await _cache.ClearAsync().ConfigureAwait(true);
        _toasts.Show(
            _localization.Format("mainBtn.toast.cacheCleared", ByteScale.Format(freed)),
            ToastKind.Success);
    }

    private async Task CreateShortcutAsync()
    {
        var uuid = CurrentUuid;
        if (uuid.Length == 0) return;

        var settings = _settings.GetGame(uuid);
        var name = _game?.DisplayName ?? _game?.GameName ?? uuid;
        var target = _registry.Find(uuid)?.ExecutablePath;

        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            _toasts.Show(_localization["mainBtn.toast.shortcutFailed"], ToastKind.Warning);
            return;
        }

        var created = await _shortcuts
            .CreateDesktopShortcutAsync(name, target, settings.LaunchArguments)
            .ConfigureAwait(true);
        _toasts.Show(
            _localization[created ? "mainBtn.toast.shortcutCreated" : "mainBtn.toast.shortcutFailed"],
            created ? ToastKind.Success : ToastKind.Warning);
    }

    private async Task ToggleRenderModeAsync()
    {
        var uuid = CurrentUuid;
        if (KnownGames.ByUuid(uuid)?.SupportsRenderMode != true) return;

        var next = _settings.GetGame(uuid).RenderMode == RenderMode.DirectX11
            ? RenderMode.Vulkan
            : RenderMode.DirectX11;

        await _settings.UpdateGameAsync(uuid, g => g with { RenderMode = next }).ConfigureAwait(true);
        Refresh();
    }

    private void OpenStore()
    {
        if (string.IsNullOrWhiteSpace(StoreUrl) ||
            !Uri.TryCreate(StoreUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            _toasts.Show(_localization["mainBtn.toast.storeUnavailable"], ToastKind.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true })?.Dispose();
    }


}

public static class ActionPolicy
{

    public static bool IsProgress(MainButtonState state) => state is
        MainButtonState.Downloading or
        MainButtonState.CheckingDownloadZip or
        MainButtonState.Installing or
        MainButtonState.CheckingGameComplete;

    public static bool CanInvoke(MainButtonState state) => state is
        MainButtonState.DownloadGame or
        MainButtonState.UpdateGame or
        MainButtonState.StartGame or
        MainButtonState.ContinueDownload or
        MainButtonState.DownloadPaused or
        MainButtonState.DownloadExcept or
        MainButtonState.NeedLogin or
        MainButtonState.NeedPurchase or
        MainButtonState.Booked or
        MainButtonState.Unbook;

    public static bool CanCancel(MainButtonState state) => state is
        MainButtonState.Downloading or
        MainButtonState.QueuingDownload or
        MainButtonState.DownloadPaused or
        MainButtonState.ContinueDownload or
        MainButtonState.DownloadExcept or
        MainButtonState.CheckingGameComplete;

    public static bool IsInstalled(MainButtonState state) => state is
        MainButtonState.StartGame or
        MainButtonState.UpdateGame or
        MainButtonState.InGame;

    public static bool IsInstalledAndIdle(MainButtonState state) => state is
        MainButtonState.StartGame or
        MainButtonState.UpdateGame;

    public static bool HasMenu(MainButtonState state) => state is not (
        MainButtonState.PrepareStartGame or
        MainButtonState.CheckingDownloadZip or
        MainButtonState.Installing or
        MainButtonState.NeedLogin or
        MainButtonState.NeedPurchase or
        MainButtonState.Booked or
        MainButtonState.Unbook or
        MainButtonState.DisableDownload or
        MainButtonState.GameServiceStopped);

    public static bool HasStandardMenu(MainButtonState state) => state is
        MainButtonState.DownloadGame or
        MainButtonState.UpdateGame or
        MainButtonState.StartGame or
        MainButtonState.InGame;

    public static GameState RateStateFor(MainButtonState state, GameState? gameState) => state switch
    {
        MainButtonState.DownloadPaused => GameState.Pause,
        MainButtonState.QueuingDownload => GameState.Queue,
        MainButtonState.DownloadExcept => GameState.Except,
        _ => gameState ?? GameState.Download,
    };
}
