using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.Services;
using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

/// <summary>
/// 主按钮或预下载按钮悬停时显示的下载浮窗数据。
/// </summary>
public sealed record DownloadCardModel
{
    public static DownloadCardModel Hidden { get; } = new();

    public bool IsActive { get; init; }
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string PercentText { get; init; } = "0%";
    public string AmountText { get; init; } = "";
    public string SpeedText { get; init; } = "";
    public string EtaText { get; init; } = "";
    public IBrush AccentBrush { get; init; } = Brushes.White;
    public double Ratio { get; init; }
    public bool IsIndeterminate { get; init; }
    public bool ShowAmount { get; init; }
    public bool ShowSpeed { get; init; }
    public bool ShowEta { get; init; }
}

/// <summary>
/// 将预下载按钮的可见状态集中为一个不可变快照，避免 XAML 绑定的多个派生属性在刷新间隙不同步。
/// </summary>
public sealed record PreDownloadButtonPresentation(
    PreDownloadState State,
    bool IsVisible,
    string? Tooltip,
    string AccessibleName,
    DownloadCardModel Card,
    GameTheme Theme = GameTheme.Endfield)
{
    public static PreDownloadButtonPresentation Hidden { get; } = new(
        PreDownloadState.None,
        IsVisible: false,
        Tooltip: null,
        AccessibleName: string.Empty,
        Card: DownloadCardModel.Hidden,
        Theme: GameTheme.Endfield);

    public bool IsEndfield => Theme is GameTheme.Endfield or GameTheme.Theme3;

    public bool IsArknights => Theme == GameTheme.Arknights;

    public bool IsPopucom => Theme == GameTheme.Popucom;

    public bool ShowArrow => State is
        PreDownloadState.DownloadGame or
        PreDownloadState.ContinueDownload or
        PreDownloadState.Downloading;

    public bool IsDownloading => State == PreDownloadState.Downloading;

    public bool ShowPause => State == PreDownloadState.DownloadPaused;

    public bool ShowAlert => State == PreDownloadState.DownloadExcept;

    public bool ShowSolidRing => State is
        PreDownloadState.DownloadPaused or
        PreDownloadState.DownloadExcept or
        PreDownloadState.QueuingDownload;

    public bool ShowChecking => State == PreDownloadState.CheckingDownloadZip;

    public bool ShowQueue => State == PreDownloadState.QueuingDownload;

    public bool ShowRetryOnHover => State is
        PreDownloadState.DownloadPaused or
        PreDownloadState.DownloadExcept or
        PreDownloadState.QueuingDownload;

    public bool IsComplete => State == PreDownloadState.PreDownloadFinish;
}

/// <summary>
/// 把业务层的主操作、渠道切换和预下载状态转换为主页按钮与进度浮窗的展示模型。
/// </summary>
public sealed class PrimaryActionViewModel : ViewModelBase, IDisposable
{
    /// <summary>
    /// 下载展示模型改变时通知视图重新判断已打开的浮窗，避免浮窗在任务结束后滞留。
    /// </summary>
    public event EventHandler? ProgressCardChanged;
    private readonly IGameActionService _action;
    private readonly IPreDownloadService _preDownload;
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
    private readonly StateSignal<PreDownloadState> _preDownloadStateChanges = new(PreDownloadState.None);

    private MainButtonPresentation _presentation = new() { State = MainButtonState.DownloadGame };
    private PreDownloadPresentation _preDownloadPresentation = new() { State = PreDownloadState.None };
    private DownloadState? _progress;
    private DownloadState? _preDownloadProgress;
    private ChannelSwitchProgress? _channelProgress;
    private Game? _game;

    private MainButtonState _state = MainButtonState.DownloadGame;
    private string _label = "";
    private bool _isMenuVisible = true;
    private GameTheme _accent = GameTheme.Endfield;
    private IReadOnlyList<ActionMenuEntry> _menu = [];
    private DownloadCardModel _mainDownloadCard = DownloadCardModel.Hidden;
    private PreDownloadButtonPresentation _preDownloadButton = PreDownloadButtonPresentation.Hidden;

    public PrimaryActionViewModel(
        IGameActionService action,
        IPreDownloadService preDownload,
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
        _preDownload = preDownload;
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
        var preDownloadStates = _preDownloadStateChanges.DistinctUntilChanged();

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

        CheckGameComplete = ReactiveCommand.CreateFromTask(
            CheckIntegrityAsync,
            states.Select(ActionPolicy.IsInstalledAndIdle));

        AddDesktopShortcut = ReactiveCommand.CreateFromTask(
            CreateShortcutAsync,
            states.Select(ActionPolicy.IsInstalled));

        ToggleRenderMode = ReactiveCommand.CreateFromTask(
            ToggleRenderModeAsync,
            states.Select(ActionPolicy.IsInstalledAndIdle));

        GoToStore = ReactiveCommand.Create(OpenStore);

        PreDownload = ReactiveCommand.CreateFromTask(
            () => _preDownload.InvokeAsync(),
            preDownloadStates.Select(static state => state != PreDownloadState.None));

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

            _preDownload.Presentation
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _preDownloadPresentation = p;
                    RefreshPreDownload();
                })
                .DisposeWith(disposables);

            _preDownload.Progress
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _preDownloadProgress = p;
                    RefreshPreDownload();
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
                    RefreshPreDownload();
                })
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ =>
                {
                    Refresh();
                    RefreshPreDownload();
                })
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
                    GoToStore.ThrownExceptions,
                    PreDownload.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[action-button] command failed: {ex}"))
                .DisposeWith(disposables);

            Refresh();
            RefreshPreDownload();
        });

        Refresh();
        RefreshPreDownload();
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
        private set
        {
            // 高频进度刷新不应重建内容相同的 MenuFlyout，否则打开的菜单会被立即关闭。
            if (_menu.Count == value.Count && _menu.SequenceEqual(value)) return;
            this.RaiseAndSetIfChanged(ref _menu, value);
        }
    }

    public string MenuTooltip => _localization["mainBtn.gameSettings"];

    public string? StoreUrl { get; set; }

    public DownloadCardModel MainDownloadCard
    {
        get => _mainDownloadCard;
        private set => this.RaiseAndSetIfChanged(ref _mainDownloadCard, value);
    }

    /// <summary>
    /// 预下载圆形按钮的当前状态、可访问文本与浮窗内容。
    /// </summary>
    public PreDownloadButtonPresentation PreDownloadButton
    {
        get => _preDownloadButton;
        private set => this.RaiseAndSetIfChanged(ref _preDownloadButton, value);
    }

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

    public ReactiveCommand<RxVoid, RxVoid> PreDownload { get; }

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
        PreDownload.Dispose();

        _stateChanges.Dispose();
        _preDownloadStateChanges.Dispose();
    }

    private string CurrentUuid => _game?.Uuid ?? _presentation.Uuid;

    private void RefreshPreDownload()
    {
        var matches = string.Equals(
            _preDownloadPresentation.Uuid,
            CurrentUuid,
            StringComparison.Ordinal);
        var state = matches ? _preDownloadPresentation.State : PreDownloadState.None;
        var display = ProgressDisplay.Resolve(
            matches ? _preDownloadProgress : null,
            PreDownloadGameState(state),
            CultureInfo.CurrentCulture);
        var showsCard = matches && display.IsActive && PreDownloadPolicy.ShowsProgress(state);
        var tooltip = string.IsNullOrWhiteSpace(_preDownloadPresentation.Tooltip)
            ? _preDownloadPresentation.TextNormal
            : _preDownloadPresentation.Tooltip;
        if (showsCard && !display.IsIndeterminate)
            tooltip = string.Concat(tooltip, "  ", display.Percent.ToString(CultureInfo.CurrentCulture), "%");

        var accessibleName = _preDownloadPresentation.TextNormal ??
                             _preDownloadPresentation.Tooltip ??
                             string.Empty;
        var button = new PreDownloadButtonPresentation(
            state,
            IsVisible: state != PreDownloadState.None,
            Tooltip: showsCard ? null : tooltip,
            AccessibleName: accessibleName,
            Card: BuildDownloadCard(
                showsCard,
                display,
                _preDownloadPresentation.TextNormal,
                _game?.DisplayName ?? _game?.GameName,
                _game?.Theme),
            Theme: _game?.Theme ?? GameTheme.Endfield);

        PreDownloadButton = button;
        _preDownloadStateChanges.OnNext(button.State);
        ProgressCardChanged?.Invoke(this, EventArgs.Empty);
    }

    private static GameState PreDownloadGameState(PreDownloadState state) => state switch
    {
        PreDownloadState.DownloadPaused => GameState.Pause,
        PreDownloadState.QueuingDownload => GameState.Queue,
        PreDownloadState.DownloadExcept => GameState.Except,
        _ => GameState.Download,
    };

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
                            (ActionPolicy.ShowsProgress(state) && display.IsActive && _game?.IsPreDownload != true);

        State = state;
        _stateChanges.OnNext(state);

        Label = ResolveCaption(state, channelProgress is not null);
        Tooltip = showsProgress
            ? null
            : channelProgress is not null || string.IsNullOrWhiteSpace(_presentation.Tooltip)
                ? Label
                : _presentation.Tooltip;
        Accent = _game?.Theme ?? GameTheme.Endfield;

        Ratio = showsProgress ? display.Ratio : 0;
        IsIndeterminate = showsProgress && display.IsIndeterminate;
        Readout = showsProgress && !display.IsIndeterminate
            ? display.Percent.ToString(CultureInfo.CurrentCulture) + "%"
            : null;
        MainDownloadCard = BuildDownloadCard(
            showsProgress,
            display,
            Label,
            _game?.DisplayName ?? _game?.GameName,
            _game?.Theme);
        ProgressCardChanged?.Invoke(this, EventArgs.Empty);

        SubLine = ComposeSubLine(state, showsProgress);
        IsMenuVisible = channelProgress is not null || ActionPolicy.HasMenu(state);
        Menu = channelProgress is { } active
            ? BuildChannelMenu(state, active)
            : BuildMenu(state);
    }

    private static DownloadCardModel BuildDownloadCard(
        bool isActive,
        DownloadDisplay display,
        string? title,
        string? subtitle,
        GameTheme? theme = null)
    {
        if (!isActive) return DownloadCardModel.Hidden;

        return new DownloadCardModel
        {
            IsActive = true,
            Title = title ?? "",
            Subtitle = subtitle,
            PercentText = display.Percent.ToString(CultureInfo.CurrentCulture) + "%",
            AmountText = display.AmountText,
            SpeedText = display.SpeedText,
            EtaText = display.EtaText,
            Ratio = display.Ratio,
            IsIndeterminate = display.IsIndeterminate,
            ShowAmount = display.ShowAmount,
            ShowSpeed = display.ShowSpeed,
            ShowEta = display.ShowEta,
            AccentBrush = GameArtwork.Accent(theme),
        };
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

    private string? ComposeSubLine(MainButtonState state, bool showsProgress)
    {
        if (!string.IsNullOrWhiteSpace(_presentation.SubTip)) return _presentation.SubTip;

        if (showsProgress) return null;

        if (ActionPolicy.IsInstalled(state) && CurrentUuid.Length > 0)
        {
            var version = _settings.GetGame(CurrentUuid).InstalledVersion;
            if (!string.IsNullOrWhiteSpace(version)) return version;
        }

        return null;
    }

    private async Task CheckIntegrityAsync()
    {
        var uuid = CurrentUuid;
        if (uuid.Length == 0) return;

        var report = await _action.CheckGameCompleteAsync(uuid).ConfigureAwait(true);
        if (report is not null)
            _dialogs.Show(AppDialog.IntegrityCheck, new IntegrityCheckRequest(uuid, Report: report));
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
        return State switch
        {
            MainButtonState.Downloading or MainButtonState.QueuingDownload => PauseCurrentAsync(),
            MainButtonState.DownloadPaused => ResumeCurrentAsync(),
            _ when IsChannelOperation => Task.CompletedTask,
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

    public static bool ShowsProgress(MainButtonState state) => state is
        MainButtonState.ContinueDownload or
        MainButtonState.Downloading or
        MainButtonState.CheckingDownloadZip or
        MainButtonState.CheckingGameComplete or
        MainButtonState.Installing or
        MainButtonState.DownloadExcept or
        MainButtonState.DownloadPaused or
        MainButtonState.QueuingDownload;

    public static bool CanInvoke(MainButtonState state) => state is
        MainButtonState.DownloadGame or
        MainButtonState.UpdateGame or
        MainButtonState.StartGame or
        MainButtonState.ContinueDownload or
        MainButtonState.Downloading or
        MainButtonState.QueuingDownload or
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

public static class PreDownloadPolicy
{
    public static bool ShowsProgress(PreDownloadState state) => state is
        PreDownloadState.ContinueDownload or
        PreDownloadState.Downloading or
        PreDownloadState.CheckingDownloadZip or
        PreDownloadState.DownloadExcept or
        PreDownloadState.DownloadPaused or
        PreDownloadState.QueuingDownload;
}
