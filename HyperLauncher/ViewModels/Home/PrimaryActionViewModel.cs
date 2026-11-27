using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using HyperLauncher.Controls.Games;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Games;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Home;

/// <summary>
/// 主按钮或预下载按钮悬停时显示的下载浮窗数据。
/// </summary>
public sealed record DownloadCardModel
{
    public static DownloadCardModel Hidden { get; } = new();

    public bool IsActive { get; init; }
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string PercentText { get; init; } = "0%";
    public string AmountText { get; init; } = "";
    public string SpeedText { get; init; } = "";
    public string EtaText { get; init; } = "";
    public IBrush AccentBrush { get; init; } = Brushes.White;
    public double Ratio { get; init; }
    public bool ShowAmount { get; init; }
    public bool ShowSpeed { get; init; }
    public bool ShowEta { get; init; }

    /// <summary>官方速度与剩余时间用 justify-between 排布，速度隐藏时剩余时间落到左侧。</summary>
    public int EtaColumn => ShowSpeed ? 1 : 0;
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
    GameTheme Theme = GameTheme.Endfield,
    string? PersistentTip = null)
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
    private readonly IDownloadCacheService _cache;
    private readonly LauncherShortcutService _shortcuts;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly IChannelSwitchService _channels;
    private readonly GamePrimaryActionFlow _primaryAction;

    private readonly StateSignal<MainButtonState> _stateChanges = new(MainButtonState.DownloadGame);
    private readonly StateSignal<PreDownloadState> _preDownloadStateChanges = new(PreDownloadState.None);

    private MainButtonPresentation _presentation = new() { State = MainButtonState.DownloadGame };
    private PreDownloadPresentation _preDownloadPresentation = new() { State = PreDownloadState.None };
    private bool _mainShowsProgress;
    private DownloadState? _progress;
    private DownloadState? _preDownloadProgress;
    private ChannelSwitchProgress? _channelProgress;
    private Game? _game;

    private MainButtonState _state = MainButtonState.DownloadGame;

    public PrimaryActionViewModel(
        IGameActionService action,
        IPreDownloadService preDownload,
        IGameSelectionService selection,
        ILocalizationService localization,
        IDownloadCacheService cache,
        LauncherShortcutService shortcuts,
        IDialogService dialogs,
        IToastService toasts,
        IChannelSwitchService channels,
        GameIntegrityFlow integrity,
        GamePrimaryActionFlow primaryAction)
    {
        _action = action;
        _preDownload = preDownload;
        _selection = selection;
        _localization = localization;
        _cache = cache;
        _shortcuts = shortcuts;
        _dialogs = dialogs;
        _toasts = toasts;
        _channels = channels;
        _primaryAction = primaryAction;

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
            states.Select(static s => s is MainButtonState.DownloadPaused or MainButtonState.ContinueDownload or
                MainButtonState.QueuingDownload));

        Cancel = ReactiveCommand.CreateFromTask(() => _channels.CancelAsync(CurrentAppCode));

        ClearDownloadCache = ReactiveCommand.CreateFromTask(ClearCacheAsync);

        OpenGameSettings = ReactiveCommand.Create(() =>
            _dialogs.Show(new DialogRequest.GameSettings(CurrentAppCode)));

        CheckGameComplete = ReactiveCommand.CreateFromTask(
            () => integrity.StartAsync(CurrentAppCode));

        AddDesktopShortcut = ReactiveCommand.CreateFromTask(CreateShortcutAsync);

        PreDownload = ReactiveCommand.CreateFromTask(
            _primaryAction.InvokePreDownloadAsync,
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
                    _progress = ProgressDisplay.HoldLastValid(_progress, p);
                    Refresh();
                })
                .DisposeWith(disposables);

            _preDownload.Presentation
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _preDownloadPresentation = p;
                    RefreshPreDownload();
                    Refresh();
                })
                .DisposeWith(disposables);

            _preDownload.Progress
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(p =>
                {
                    _preDownloadProgress = ProgressDisplay.HoldLastValid(_preDownloadProgress, p);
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
                    this.RaisePropertyChanged(nameof(MenuLabel));
                    Refresh();
                    RefreshPreDownload();
                })
                .DisposeWith(disposables);

            Signal.Merge(
                    Primary.ThrownExceptions,
                    Pause.ThrownExceptions,
                    Resume.ThrownExceptions,
                    Cancel.ThrownExceptions,
                    ClearDownloadCache.ThrownExceptions,
                    OpenGameSettings.ThrownExceptions,
                    CheckGameComplete.ThrownExceptions,
                    AddDesktopShortcut.ThrownExceptions,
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
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string? HoverLabel
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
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

    public double Ratio
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsMenuVisible
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = true;

    public GameTheme Accent
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = GameTheme.Endfield;

    public IReadOnlyList<ActionMenuEntry> Menu
    {
        get;
        private set
        {
            // 高频进度刷新不应重建内容相同的 MenuFlyout，否则打开的菜单会被立即关闭。
            if (field.Count == value.Count && field.SequenceEqual(value)) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    } = [];

    public string MenuLabel => _localization["mainBtn.gameSettings"];

    public DownloadCardModel MainDownloadCard
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = DownloadCardModel.Hidden;

    /// <summary>
    /// 预下载圆形按钮的当前状态、可访问文本与浮窗内容。
    /// </summary>
    public PreDownloadButtonPresentation PreDownloadButton
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = PreDownloadButtonPresentation.Hidden;

    public ReactiveCommand<RxVoid, RxVoid> Primary { get; }

    public ReactiveCommand<RxVoid, RxVoid> Pause { get; }

    public ReactiveCommand<RxVoid, RxVoid> Resume { get; }

    public ReactiveCommand<RxVoid, RxVoid> Cancel { get; }

    public ReactiveCommand<RxVoid, RxVoid> ClearDownloadCache { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenGameSettings { get; }

    public ReactiveCommand<RxVoid, RxVoid> CheckGameComplete { get; }

    public ReactiveCommand<RxVoid, RxVoid> AddDesktopShortcut { get; }

    public ReactiveCommand<RxVoid, RxVoid> PreDownload { get; }

    public void Dispose()
    {
        Primary.Dispose();
        Pause.Dispose();
        Resume.Dispose();
        Cancel.Dispose();
        ClearDownloadCache.Dispose();
        OpenGameSettings.Dispose();
        CheckGameComplete.Dispose();
        AddDesktopShortcut.Dispose();
        PreDownload.Dispose();

        _stateChanges.Dispose();
        _preDownloadStateChanges.Dispose();
    }

    private string CurrentAppCode => _game?.AppCode ?? _presentation.AppCode;

    private PreDownloadState CurrentPreDownloadState => _preDownloadPresentation.AppCode == CurrentAppCode
        ? _preDownloadPresentation.State : PreDownloadState.None;

    private void RefreshPreDownload()
    {
        var matches = string.Equals(
            _preDownloadPresentation.AppCode,
            CurrentAppCode,
            StringComparison.Ordinal);
        var state = CurrentPreDownloadState;
        var display = ProgressDisplay.Resolve(
            matches ? _preDownloadProgress : null,
            PreDownloadGameState(state));
        var showsCard = matches && display.IsActive && PreDownloadPolicy.ShowsProgress(state);
        // 官方只在 下载/继续/已完成 悬停时显示 tooltip，异常态则常驻显示；其余状态只显示下载浮窗。
        var tooltip = string.IsNullOrWhiteSpace(_preDownloadPresentation.Tooltip)
            ? null
            : _preDownloadPresentation.Tooltip;
        var hoverTip = state is PreDownloadState.DownloadGame or
            PreDownloadState.ContinueDownload or
            PreDownloadState.PreDownloadFinish
            ? tooltip
            : null;

        var accessibleName = _preDownloadPresentation.TextNormal ??
                             _preDownloadPresentation.Tooltip ??
                             string.Empty;
        var button = new PreDownloadButtonPresentation(
            state,
            // 主游戏自身正在显示下载进度时，官方隐藏预下载按钮，避免两个下载入口并列。
            IsVisible: state != PreDownloadState.None && !_mainShowsProgress,
            Tooltip: hoverTip,
            AccessibleName: accessibleName,
            Card: BuildDownloadCard(
                showsCard && hoverTip is null,
                display,
                _preDownloadPresentation.TextNormal,
                state == PreDownloadState.DownloadExcept ? tooltip : null,
                _game?.Theme),
            Theme: _game?.Theme ?? GameTheme.Endfield,
            PersistentTip: state == PreDownloadState.DownloadExcept ? tooltip : null);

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
            _channelProgress?.AppCode,
            CurrentAppCode,
            StringComparison.Ordinal)
            ? _channelProgress
            : null;
        var state = channelProgress is null
            ? _presentation.State
            : StateFor(channelProgress.Stage);
        var sourceProgress = channelProgress?.State ?? _progress;
        var display = ProgressDisplay.Resolve(
            sourceProgress,
            ActionPolicy.RateStateFor(state, _game?.State));

        var showsProgress = channelProgress is not null ||
                            (ActionPolicy.ShowsProgress(state) && display.IsActive);

        State = state;
        _stateChanges.OnNext(state);

        Label = ResolveCaption(state, channelProgress is not null);
        HoverLabel = channelProgress is null ? _presentation.TextHover : null;
        var tip = channelProgress is null && !string.IsNullOrWhiteSpace(_presentation.Tooltip)
            ? _presentation.Tooltip
            : null;
        // 官方有进度时只显示下载浮窗，tooltip 作为浮窗副标题；无进度时只显示非空 tooltip，不回退到按钮文字。
        Tooltip = showsProgress ? null : tip;
        Accent = _game?.Theme ?? GameTheme.Endfield;

        // 官方主按钮不再显示百分比和填充条，进度只体现在图标外圈的进度环。
        Ratio = showsProgress ? display.Ratio : 0;
        MainDownloadCard = BuildDownloadCard(showsProgress, display, Label, tip, _game?.Theme);
        ProgressCardChanged?.Invoke(this, EventArgs.Empty);

        if (_mainShowsProgress != showsProgress)
        {
            _mainShowsProgress = showsProgress;
            RefreshPreDownload();
        }

        // 主按钮上方只保留真正的状态提示，安装版本在游戏设置页查看。
        SubLine = _presentation.SubTip;
        IsMenuVisible = CurrentAppCode.Length != 0;
        Menu = channelProgress is { } active
            ? BuildChannelMenu(active)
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
            PercentText = display.Percent.ToString(CultureInfo.InvariantCulture) + "%",
            AmountText = display.AmountText,
            SpeedText = display.SpeedText,
            EtaText = display.EtaText,
            Ratio = display.Ratio,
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
        var key = state == MainButtonState.DownloadPaused ? "download.download_paused" : ButtonCaptions.NormalPrefix + wire;
        var localized = _localization[key];

        return string.IsNullOrWhiteSpace(localized) || string.Equals(localized, key, StringComparison.Ordinal)
            ? wire
            : localized;
    }

    private List<ActionMenuEntry> BuildChannelMenu(ChannelSwitchProgress progress)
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

    private List<ActionMenuEntry> BuildMenu(MainButtonState state)
    {
        var canVerify = state == MainButtonState.StartGame && CurrentPreDownloadState is not (
            PreDownloadState.Downloading or PreDownloadState.QueuingDownload or PreDownloadState.CheckingDownloadZip);

        return
        [
            new(_localization["mainBtn.gameSettings"], OpenGameSettings),
            new(_localization["mainBtn.adddShortcut"], AddDesktopShortcut),
            new(_localization["mainBtn.checkGameComplete"], canVerify ? CheckGameComplete : null),
            new(_localization["mainBtn.cleanDownloadCache"],
                ActionPolicy.CanClearCache(state, CurrentPreDownloadState) ? ClearDownloadCache : null),
        ];

    }

    private Task InvokePrimaryAsync()
    {
        return State switch
        {
            MainButtonState.Downloading => PauseCurrentAsync(),
            MainButtonState.DownloadPaused or MainButtonState.QueuingDownload => ResumeCurrentAsync(),
            _ when IsChannelOperation => Task.CompletedTask,
            _ when _game is { } game => _primaryAction.InvokeAsync(game),
            _ => Task.CompletedTask,
        };
    }

    private bool IsChannelOperation =>
        _channelProgress is not null &&
        string.Equals(_channelProgress.AppCode, CurrentAppCode, StringComparison.Ordinal);

    private Task PauseCurrentAsync() =>
        IsChannelOperation ? _channels.PauseAsync(CurrentAppCode) : _action.PauseAsync();

    private Task ResumeCurrentAsync() =>
        IsChannelOperation
            ? Task.Run(() => _channels.ResumeAsync(CurrentAppCode))
            : _action.ResumeAsync();

    private async Task ClearCacheAsync()
    {
        var appCode = CurrentAppCode;
        if (appCode.Length == 0 || !ActionPolicy.CanClearCache(State, CurrentPreDownloadState)) return;
        var cleared = await _cache.ClearGameAsync(appCode).ConfigureAwait(true);
        _toasts.Show(
            _localization[cleared ? "toast.cacheCleared" : "toast.cacheClearFailed"],
            cleared ? ToastKind.Success : ToastKind.Warning);
    }

    private async Task CreateShortcutAsync()
    {
        var appCode = CurrentAppCode;
        if (appCode.Length == 0) return;

        var created = await _shortcuts
            .CreateAsync(appCode)
            .ConfigureAwait(true);
        _toasts.Show(
            _localization[created ? "webdata.create_game_shortcut_successful" : "mainBtn.toast.shortcutFailed"],
            created ? ToastKind.Success : ToastKind.Warning);
    }
}

public static class ActionPolicy
{
    public static bool ShowsProgress(MainButtonState state) => state is
        MainButtonState.ContinueDownload or
        MainButtonState.Downloading or
        MainButtonState.CheckingDownloadZip or
        MainButtonState.CheckingGameComplete or
        MainButtonState.Installing or
        MainButtonState.DownloadExcept or
        MainButtonState.DownloadPaused or
        MainButtonState.QueuingDownload;

    public static bool CanInvoke(MainButtonState state) =>
        MainButtonStateMachine.ActionFor(state) != MainButtonAction.None;

    public static bool CanClearCache(MainButtonState state, PreDownloadState preDownload) =>
        state is MainButtonState.DownloadPaused or MainButtonState.QueuingDownload or MainButtonState.DownloadExcept ||
        preDownload is PreDownloadState.DownloadPaused or PreDownloadState.DownloadExcept;

    public static GameState RateStateFor(MainButtonState state, GameState? gameState) => state switch
    {
        MainButtonState.DownloadPaused => GameState.Pause,
        MainButtonState.QueuingDownload => GameState.Queue,
        MainButtonState.DownloadExcept => GameState.Except,
        MainButtonState.CheckingGameComplete => GameState.Download,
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
