using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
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

    private readonly BehaviorSubject<MainButtonState> _stateChanges = new(MainButtonState.DownloadGame);

    private MainButtonPresentation _presentation = new() { State = MainButtonState.DownloadGame };
    private DownloadState? _progress;
    private Game? _game;

    private MainButtonState _state = MainButtonState.DownloadGame;
    private string _label = "";
    private string? _tooltip;
    private string? _subLine;
    private string? _readout;
    private double _ratio;
    private bool _isIndeterminate;
    private bool _isMenuVisible = true;
    private GameTheme _accent = GameTheme.Endfield;
    private IReadOnlyList<ActionMenuEntry> _menu = [];

    public PrimaryActionViewModel()
        : this(
            Resolve<IGameActionService>(),
            Resolve<IGameSelectionService>(),
            Resolve<ILocalizationService>(),
            Resolve<ISettingsService>(),
            Resolve<IGameRegistry>(),
            Resolve<IDownloadCacheService>(),
            Resolve<IShortcutService>(),
            Resolve<IDialogService>(),
            Resolve<IToastService>())
    {
    }

    public PrimaryActionViewModel(
        IGameActionService action,
        IGameSelectionService selection,
        ILocalizationService localization,
        ISettingsService settings,
        IGameRegistry registry,
        IDownloadCacheService cache,
        IShortcutService shortcuts,
        IDialogService dialogs,
        IToastService toasts)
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

        _game = selection.CurrentGame;

        var states = _stateChanges.DistinctUntilChanged();

        Primary = ReactiveCommand.CreateFromTask(
            InvokePrimaryAsync,
            states.Select(ActionPolicy.CanInvoke));

        Pause = ReactiveCommand.CreateFromTask(
            () => _action.PauseAsync(),
            states.Select(static s => s == MainButtonState.Downloading));

        Resume = ReactiveCommand.CreateFromTask(
            () => _action.ResumeAsync(),
            states.Select(static s => s is MainButtonState.DownloadPaused or MainButtonState.ContinueDownload));

        Cancel = ReactiveCommand.CreateFromTask(
            () => _action.CancelAsync(),
            states.Select(ActionPolicy.CanCancel));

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
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(p =>
                {
                    _presentation = p;
                    Refresh();
                })
                .DisposeWith(disposables);

            _action.Progress
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(p =>
                {
                    _progress = p;
                    Refresh();
                })
                .DisposeWith(disposables);

            _selection.Current
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(g =>
                {
                    _game = g;
                    Refresh();
                })
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => Refresh())
                .DisposeWith(disposables);

            _settings.GameChanged
                .Where(s => s.Uuid == CurrentUuid)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => Refresh())
                .DisposeWith(disposables);

            Observable.Merge(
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
        get => _tooltip;
        private set => this.RaiseAndSetIfChanged(ref _tooltip, value);
    }

    public string? SubLine
    {
        get => _subLine;
        private set => this.RaiseAndSetIfChanged(ref _subLine, value);
    }

    public string? Readout
    {
        get => _readout;
        private set => this.RaiseAndSetIfChanged(ref _readout, value);
    }

    public double Ratio
    {
        get => _ratio;
        private set => this.RaiseAndSetIfChanged(ref _ratio, value);
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => this.RaiseAndSetIfChanged(ref _isIndeterminate, value);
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

    public ReactiveCommand<Unit, Unit> Primary { get; }

    public ReactiveCommand<Unit, Unit> Pause { get; }

    public ReactiveCommand<Unit, Unit> Resume { get; }

    public ReactiveCommand<Unit, Unit> Cancel { get; }

    public ReactiveCommand<Unit, Unit> Retry { get; }

    public ReactiveCommand<Unit, Unit> ClearDownloadCache { get; }

    public ReactiveCommand<Unit, Unit> OpenGameSettings { get; }

    public ReactiveCommand<Unit, Unit> CheckGameComplete { get; }

    public ReactiveCommand<Unit, Unit> AddDesktopShortcut { get; }

    public ReactiveCommand<Unit, Unit> ToggleRenderMode { get; }

    public ReactiveCommand<Unit, Unit> GoToStore { get; }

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
        var state = _presentation.State;
        var display = ProgressDisplay.Resolve(
            _progress,
            ActionPolicy.RateStateFor(state, _game?.State),
            CultureInfo.CurrentCulture);

        var showsProgress = ActionPolicy.IsProgress(state) && display.IsActive && _game?.IsPreDownload != true;

        State = state;
        _stateChanges.OnNext(state);

        Label = ResolveCaption(state);
        Tooltip = string.IsNullOrWhiteSpace(_presentation.Tooltip) ? Label : _presentation.Tooltip;
        Accent = _game?.Theme ?? GameTheme.Endfield;

        Ratio = showsProgress ? display.Ratio : 0;
        IsIndeterminate = showsProgress && display.IsIndeterminate;
        Readout = showsProgress && !display.IsIndeterminate
            ? display.Percent.ToString(CultureInfo.CurrentCulture) + "%"
            : null;

        SubLine = ComposeSubLine(state, display, showsProgress);
        IsMenuVisible = ActionPolicy.HasMenu(state);
        Menu = BuildMenu(state);
    }

    private string ResolveCaption(MainButtonState state)
    {
        if (!string.IsNullOrWhiteSpace(_presentation.TextNormal)) return _presentation.TextNormal;

        var wire = ButtonCaptions.WireName(state);
        var key = ButtonCaptions.NormalPrefix + wire;
        var localized = _localization[key];

        return string.IsNullOrWhiteSpace(localized) || string.Equals(localized, key, StringComparison.Ordinal)
            ? wire
            : localized;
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

    private Task InvokePrimaryAsync() => State switch
    {
        MainButtonState.DownloadPaused => _action.ResumeAsync(),
        _ => _action.InvokeAsync(),
    };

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

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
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
