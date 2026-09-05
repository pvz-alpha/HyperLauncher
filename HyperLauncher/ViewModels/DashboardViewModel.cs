using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public enum DashboardPanelState
{

    SignedOut,

    Loading,

    NoCharacter,

    Loaded,

    Stale,

    Failed,
}

public sealed class DashboardStrings
{
    public DashboardStrings(ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        Sanity = loc["dashboard.sanity"];
        DailyActivity = loc["dashboard.daily_activity"];
        WeeklyAffairs = loc["dashboard.weekly_affairs"];
        BattlePassLevel = loc["dashboard.battle_pass_level"];
        PermissionLevel = loc["dashboard.permission_level"];
        DailyMission = loc["dashboard.daily_mission"];
        WeeklyMission = loc["dashboard.weekly_mission"];
        PublicRecruitment = loc["dashboard.public_recruitment"];
        AnnihilationOperation = loc["dashboard.annihilation_operation"];
        SecurityStation = loc["dashboard.security_station"];
        MainThemeProgress = loc["dashboard.main_theme_progress"];

        Disclaimer = loc["dashboard.data_query_delay_disclaimer"];
        NoCharacter = loc["dashboard.no_character_found_notice"];
        Copied = loc["copied"];

        SignIn = loc["header.login"];
        Retry = loc["download.retry"];

        SignInInvitation = loc["dashboard.sign_in_to_view_character_data"];  
        FullAt = loc["dashboard.sanity_full_at"];                           
        AsOf = loc["dashboard.data_as_of"];                                 
        LoadFailed = loc["dashboard.load_failed"];                          
        Refresh = loc["dashboard.refresh_now"];                             
        CopyUid = loc["dashboard.copy_uid"];                                
        PlayerId = loc["dashboard.player_id"];                              
        LevelPrefix = loc["dashboard.level_prefix"];                        
        Loading = loc["dashboard.loading_character_data"];                  
    }

    public string Sanity { get; }
    public string DailyActivity { get; }
    public string WeeklyAffairs { get; }
    public string BattlePassLevel { get; }
    public string PermissionLevel { get; }
    public string DailyMission { get; }
    public string WeeklyMission { get; }
    public string PublicRecruitment { get; }
    public string AnnihilationOperation { get; }
    public string SecurityStation { get; }
    public string MainThemeProgress { get; }

    public string Disclaimer { get; }
    public string NoCharacter { get; }
    public string Copied { get; }

    public string SignIn { get; }
    public string Retry { get; }

    public string SignInInvitation { get; }
    public string FullAt { get; }
    public string AsOf { get; }
    public string LoadFailed { get; }
    public string Refresh { get; }
    public string CopyUid { get; }
    public string PlayerId { get; }
    public string LevelPrefix { get; }
    public string Loading { get; }
}

internal static class Readout
{
    public const string Dash = "—";

    public static string Number(int? value) =>
        value?.ToString("N0", CultureInfo.CurrentCulture) ?? Dash;

    public static string Over(int? max) =>
        max is { } m ? "/" + m.ToString("N0", CultureInfo.CurrentCulture) : string.Empty;

    public static string TextOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Dash : value;

    public static string Compose(string? template, string value)
    {
        if (string.IsNullOrEmpty(template)) return value;
        if (!template.Contains("{0}", StringComparison.Ordinal)) return template + " " + value;

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, value);
        }
        catch (FormatException)
        {
            return template + " " + value;
        }
    }

    public static double? Ratio(int? current, int? max) =>
        current is { } c && max is { } m && m > 0 ? Math.Clamp((double)c / m, 0, 1) : null;

    public static string Clock(DateTimeOffset? moment)
    {
        if (moment is not { } m) return Dash;
        var local = m.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date
            ? local.ToString("t", CultureInfo.CurrentCulture)
            : local.ToString("g", CultureInfo.CurrentCulture);
    }

    public static string Countdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return string.Empty;

        var minutes = (int)Math.Ceiling(remaining.TotalMinutes);
        return string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}:{minutes % 60:00}");
    }
}

public sealed record SanityReadout
{
    public static readonly SanityReadout Empty = new();

    public bool IsPresent { get; init; }

    public string ValueText { get; init; } = Readout.Dash;

    public string MaxText { get; init; } = string.Empty;

    public double Value { get; init; }

    public double Maximum { get; init; }

    public bool IsFull { get; init; }

    public bool HasRecovery { get; init; }

    public string FullAtText { get; init; } = Readout.Dash;

    public string RemainingText { get; init; } = string.Empty;

    public static SanityReadout Compute(ApGauge? ap, DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var current = ap?.Current;
        var max = ap?.Max;
        var fullAt = ap?.CompleteRecoveryAt;

        var readout = new SanityReadout
        {
            IsPresent = true,
            MaxText = Readout.Over(max),
            Maximum = max is > 0 ? max.Value : 0,
        };

        if (current is null)
        {

            return readout with { HasRecovery = false };
        }

        if (max is not > 0 || fullAt is not { } target || target <= fetchedAt || current >= max)
        {
            var settled = Math.Min(current.Value, max ?? current.Value);
            return readout with
            {
                ValueText = Readout.Number(settled),
                Value = settled,
                IsFull = max is > 0 && settled >= max.Value,
            };
        }

        var missingAtFetch = max.Value - current.Value;
        var secondsPerPoint = (target - fetchedAt).TotalSeconds / missingAtFetch;
        var remaining = target - now;

        double live;
        if (remaining <= TimeSpan.Zero || secondsPerPoint <= 0)
        {
            live = max.Value;
        }
        else
        {
            var missingNow = remaining.TotalSeconds / secondsPerPoint;
            live = Math.Clamp(max.Value - missingNow, current.Value, max.Value);
        }

        var whole = (int)Math.Floor(live);
        var isFull = whole >= max.Value;

        return readout with
        {
            ValueText = Readout.Number(whole),
            Value = live,
            IsFull = isFull,
            HasRecovery = true,
            FullAtText = Readout.Clock(target),
            RemainingText = isFull ? string.Empty : "(" + Readout.Countdown(remaining) + ")",
        };
    }
}

public sealed class DashboardStatViewModel
{
    public DashboardStatViewModel(
        string iconKey,
        string label,
        string value,
        string maxText = "",
        double? ratio = null,
        string accentBrushKey = "HlAccentBrush")
    {
        IconKey = iconKey;
        Label = label;
        Value = value;
        MaxText = maxText;
        Ratio = ratio;
        AccentBrushKey = accentBrushKey;
    }

    public string IconKey { get; }

    public string Label { get; }

    public string Value { get; }

    public string MaxText { get; }

    public double? Ratio { get; }

    public string AccentBrushKey { get; }

    public bool HasBar => Ratio is not null;

    public double BarValue => Ratio ?? 0;

    public static DashboardStatViewModel Pair(
        string iconKey,
        string label,
        int? current,
        int? max,
        string accentBrushKey = "HlAccentBrush") =>
        new(iconKey, label, Readout.Number(current), Readout.Over(max), Readout.Ratio(current, max), accentBrushKey);

    public static DashboardStatViewModel Pair(
        string iconKey,
        string label,
        CurMax? pair,
        string accentBrushKey = "HlAccentBrush") =>
        Pair(iconKey, label, pair?.Current, pair?.Max, accentBrushKey);

    public static DashboardStatViewModel Pair(
        string iconKey,
        string label,
        LevelPair? pair,
        string accentBrushKey = "HlAccentBrush") =>
        Pair(iconKey, label, pair?.Current, pair?.MaxLevel, accentBrushKey);

    public static DashboardStatViewModel Text(
        string iconKey,
        string label,
        string? value,
        string accentBrushKey = "HlAccentBrush") =>
        new(iconKey, label, Readout.TextOrDash(value), accentBrushKey: accentBrushKey);
}

public sealed record DashboardSnapshot
{
    public required string BizCode { get; init; }

    public string? Nickname { get; init; }

    public string? Uid { get; init; }

    public string? RoleId { get; init; }

    public int? Level { get; init; }

    public ApGauge? Ap { get; init; }

    public IReadOnlyList<DashboardStatViewModel> Stats { get; init; } = [];

    public required DateTimeOffset FetchedAt { get; init; }

    public bool IsArknights => string.Equals(BizCode, KanbanBizCodes.Arknights, StringComparison.Ordinal);

    public bool IsEndfield => string.Equals(BizCode, KanbanBizCodes.Beyond, StringComparison.Ordinal);
}

public sealed record DashboardLoadResult
{
    public GetKanbanResponse? Response { get; init; }

    public Exception? Error { get; init; }

    public bool Skipped { get; init; }

    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

    public TimeSpan PollInterval => Response?.PollInterval ?? TimeSpan.FromMinutes(5);
}

public enum DashboardSample
{
    SignedOut,
    Loading,
    NoCharacter,
    Endfield,
    Arknights,
    Stale,
    Failed,

    RegenDemo,
}

/// <summary>
/// 游戏角色看板的按需数据加载器；不可用时主页会同时收起看板和与之相关的视觉分隔。
/// </summary>
public sealed class DashboardViewModel : ReactiveObject, IActivatableViewModel, IDisposable
{

    private const string TrimJustification =
        "ReactiveUI expression-based property observation. View-model assemblies are rooted " +
        "via TrimmerRootAssembly so the observed properties and their metadata survive trimming.";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly IAccountService _account;
    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;
    private readonly ILocalizationService _localization;
    private readonly IToastService? _toasts;
    private readonly IDialogService? _dialogs;

    private readonly Signal<RxVoid> _loadTrigger = new();
    private readonly StateSignal<bool> _canLoad = new(false);
    private readonly MultipleDisposable _cleanup = new();

    private readonly ObservableAsPropertyHelper<bool> _isSignedOut;
    private readonly ObservableAsPropertyHelper<bool> _isLoading;
    private readonly ObservableAsPropertyHelper<bool> _isNoCharacter;
    private readonly ObservableAsPropertyHelper<bool> _isFailed;
    private readonly ObservableAsPropertyHelper<bool> _isStale;
    private readonly ObservableAsPropertyHelper<bool> _showsReadouts;
    private readonly ObservableAsPropertyHelper<bool> _isBusy;
    private readonly ObservableAsPropertyHelper<bool> _isArknights;
    private readonly ObservableAsPropertyHelper<bool> _isEndfield;
    private readonly ObservableAsPropertyHelper<SanityReadout> _sanity;
    private readonly ObservableAsPropertyHelper<IReadOnlyList<DashboardStatViewModel>> _stats;
    private readonly ObservableAsPropertyHelper<string> _nicknameText;
    private readonly ObservableAsPropertyHelper<string> _uidText;
    private readonly ObservableAsPropertyHelper<string> _levelText;
    private readonly ObservableAsPropertyHelper<bool> _hasLevel;
    private readonly ObservableAsPropertyHelper<string> _asOfText;
    private readonly ObservableAsPropertyHelper<string> _playerIdLine;
    private readonly ObservableAsPropertyHelper<string> _levelBadgeText;
    private readonly ObservableAsPropertyHelper<string> _fullAtLine;
    private readonly ObservableAsPropertyHelper<string> _asOfLine;
    private readonly ObservableAsPropertyHelper<string> _sanityIconKey;

    private readonly bool _isSample;

    private string? _appCode;
    private bool _hasSession;
    private DateTimeOffset? _nextPollAt;
    private GetKanbanResponse? _lastResponse;
    private DateTimeOffset _lastFetchedAt;
    private GameTheme? _currentTheme;

    private DashboardStrings _strings;
    private DashboardPanelState _state = DashboardPanelState.SignedOut;
    private DateTimeOffset _now = DateTimeOffset.Now;
    public DashboardViewModel()
        : this(
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<IDialogService>(),
            isSample: true)
    {
        ApplySample(DashboardSample.Endfield);
    }

    public DashboardViewModel(
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        ILocalizationService localization,
        IToastService? toasts = null,
        IDialogService? dialogs = null)
        : this(account, content, selection, localization, toasts, dialogs, isSample: false)
    {
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = TrimJustification)]
    private DashboardViewModel(
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        ILocalizationService localization,
        IToastService? toasts,
        IDialogService? dialogs,
        bool isSample)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(localization);

        _account = account;
        _content = content;
        _selection = selection;
        _localization = localization;
        _toasts = toasts;
        _dialogs = dialogs;
        _isSample = isSample;
        _strings = new DashboardStrings(localization);

        Activator = new ViewModelActivator();

        Refresh = ReactiveCommand.CreateFromTask(FetchAsync, _canLoad, AvaloniaScheduler.Instance);
        SignIn = ReactiveCommand.Create(RequestSignIn);
        CopyUid = ReactiveCommand.Create(() => Snapshot?.Uid);

        Signal.Merge(
                Refresh.ThrownExceptions,
                SignIn.ThrownExceptions,
                CopyUid.ThrownExceptions)
            .Subscribe(OnUnexpected)
            .DisposeWith(_cleanup);

        Refresh.Subscribe(ApplyResult).DisposeWith(_cleanup);

        CopyUid.Where(static uid => !string.IsNullOrEmpty(uid))
            .Subscribe(_ => _toasts?.Show(Strings.Copied, ToastKind.Success))
            .DisposeWith(_cleanup);

        var state = this.WhenAnyValue(x => x.State);
        _isSignedOut = state.Select(static s => s == DashboardPanelState.SignedOut)
            .ToProperty(this, x => x.IsSignedOut, initialValue: true);
        _isLoading = state.Select(static s => s == DashboardPanelState.Loading)
            .ToProperty(this, x => x.IsLoading, initialValue: false);
        _isNoCharacter = state.Select(static s => s == DashboardPanelState.NoCharacter)
            .ToProperty(this, x => x.IsNoCharacter, initialValue: false);
        _isFailed = state.Select(static s => s == DashboardPanelState.Failed)
            .ToProperty(this, x => x.IsFailed, initialValue: false);
        _isStale = state.Select(static s => s == DashboardPanelState.Stale)
            .ToProperty(this, x => x.IsStale, initialValue: false);
        _showsReadouts = state
            .Select(static s => s is DashboardPanelState.Loaded or DashboardPanelState.Stale)
            .ToProperty(this, x => x.ShowsReadouts, initialValue: false);

        _isBusy = Refresh.IsExecuting.ToProperty(this, x => x.IsBusy, initialValue: false);

        var snapshot = this.WhenAnyValue(x => x.Snapshot);
        _isArknights = snapshot.Select(static s => s?.IsArknights == true)
            .ToProperty(this, x => x.IsArknights, initialValue: false);
        _isEndfield = snapshot.Select(static s => s?.IsEndfield == true)
            .ToProperty(this, x => x.IsEndfield, initialValue: false);
        _stats = snapshot.Select(static s => s?.Stats ?? Array.Empty<DashboardStatViewModel>())
            .ToProperty(this, x => x.Stats, initialValue: Array.Empty<DashboardStatViewModel>());
        _nicknameText = snapshot.Select(static s => Readout.TextOrDash(s?.Nickname))
            .ToProperty(this, x => x.NicknameText, initialValue: Readout.Dash);
        _uidText = snapshot.Select(static s => Readout.TextOrDash(s?.Uid))
            .ToProperty(this, x => x.UidText, initialValue: Readout.Dash);
        _levelText = snapshot.Select(static s => Readout.Number(s?.Level))
            .ToProperty(this, x => x.LevelText, initialValue: Readout.Dash);
        _hasLevel = snapshot.Select(static s => s?.Level is not null)
            .ToProperty(this, x => x.HasLevel, initialValue: false);
        _asOfText = snapshot.Select(static s => Readout.Clock(s?.FetchedAt))
            .ToProperty(this, x => x.AsOfText, initialValue: Readout.Dash);

        _sanityIconKey = snapshot
            .Select(static s => s?.IsEndfield == true
                ? "IconEndfieldDashboardEmblem"
                : "IconArknightsStatSanity")
            .ToProperty(this, x => x.SanityIconKey, initialValue: "IconArknightsStatSanity");

        var strings = this.WhenAnyValue(x => x.Strings);

        _playerIdLine = snapshot
            .CombineLatest(strings, static (s, t) => Readout.Compose(t.PlayerId, Readout.TextOrDash(s?.Uid)))
            .ToProperty(this, x => x.PlayerIdLine, initialValue: string.Empty);
        _levelBadgeText = snapshot
            .CombineLatest(strings, static (s, t) => Readout.Compose(t.LevelPrefix, Readout.Number(s?.Level)))
            .ToProperty(this, x => x.LevelBadgeText, initialValue: string.Empty);
        _asOfLine = snapshot
            .CombineLatest(strings, static (s, t) => Readout.Compose(t.AsOf, Readout.Clock(s?.FetchedAt)))
            .ToProperty(this, x => x.AsOfLine, initialValue: string.Empty);

        _sanity = this
            .WhenAnyValue(x => x.Snapshot, x => x.Now, static (s, now) =>
                s is null ? SanityReadout.Empty : SanityReadout.Compute(s.Ap, s.FetchedAt, now))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.Sanity, initialValue: SanityReadout.Empty);

        _fullAtLine = this
            .WhenAnyValue(x => x.Sanity)
            .CombineLatest(strings, static (s, t) => Readout.Compose(t.FullAt, s.FullAtText))
            .DistinctUntilChanged(StringComparer.Ordinal)
            .ToProperty(this, x => x.FullAtLine, initialValue: string.Empty);

        this.WhenActivated(OnActivated);
    }

    public ViewModelActivator Activator { get; }

    public DashboardStrings Strings
    {
        get => _strings;
        private set => this.RaiseAndSetIfChanged(ref _strings, value);
    }

    public DashboardPanelState State
    {
        get => _state;
        private set => this.RaiseAndSetIfChanged(ref _state, value);
    }

    public GameTheme? CurrentTheme
    {
        get => _currentTheme;
        private set
        {
            if (_currentTheme == value) return;

            _currentTheme = value;
            this.RaisePropertyChanged(nameof(CurrentTheme));
            this.RaisePropertyChanged(nameof(AccentBrushKey));
            this.RaisePropertyChanged(nameof(AccentHoverBrushKey));
            this.RaisePropertyChanged(nameof(AccentPressedBrushKey));
            this.RaisePropertyChanged(nameof(GameIconKey));
        }
    }

    public string AccentBrushKey => CurrentTheme switch
    {
        GameTheme.Endfield or GameTheme.Theme3 => "HlAccentEndfieldBrush",
        GameTheme.Arknights => "HlAccentArknightsBrush",
        GameTheme.Popucom => "HlAccentPopucomBrush",
        _ => "HlAccentBrush",
    };

    public string AccentHoverBrushKey => CurrentTheme switch
    {
        GameTheme.Endfield or GameTheme.Theme3 => "HlAccentEndfieldHoverBrush",
        GameTheme.Arknights => "HlAccentArknightsHoverBrush",
        GameTheme.Popucom => "HlAccentPopucomHoverBrush",
        _ => "HlAccentHoverBrush",
    };

    public string AccentPressedBrushKey => CurrentTheme switch
    {
        GameTheme.Endfield or GameTheme.Theme3 => "HlAccentEndfieldPressedBrush",
        GameTheme.Arknights => "HlAccentArknightsPressedBrush",
        GameTheme.Popucom => "HlAccentPopucomPressedBrush",
        _ => "HlAccentPressedBrush",
    };

    public string? GameIconKey => CurrentTheme switch
    {
        GameTheme.Endfield or GameTheme.Theme3 => "HlGameIconEndfield",
        GameTheme.Arknights => "HlGameIconArknights",
        GameTheme.Popucom => "HlGameIconPopucom",
        _ => null,
    };

    public bool IsAvailable
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public DashboardSnapshot? Snapshot
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public DateTimeOffset Now
    {
        get => _now;
        private set => this.RaiseAndSetIfChanged(ref _now, value);
    }

    public bool IsSignedOut => _isSignedOut.Value;
    public bool IsLoading => _isLoading.Value;
    public bool IsNoCharacter => _isNoCharacter.Value;
    public bool IsFailed => _isFailed.Value;
    public bool IsStale => _isStale.Value;
    public bool ShowsReadouts => _showsReadouts.Value;
    public bool IsBusy => _isBusy.Value;
    public bool IsArknights => _isArknights.Value;
    public bool IsEndfield => _isEndfield.Value;
    public SanityReadout Sanity => _sanity.Value;
    public IReadOnlyList<DashboardStatViewModel> Stats => _stats.Value;
    public string NicknameText => _nicknameText.Value;
    public string UidText => _uidText.Value;
    public string LevelText => _levelText.Value;
    public bool HasLevel => _hasLevel.Value;
    public string AsOfText => _asOfText.Value;

    public string SanityIconKey => _sanityIconKey.Value;

    public string PlayerIdLine => _playerIdLine.Value;

    public string LevelBadgeText => _levelBadgeText.Value;

    public string FullAtLine => _fullAtLine.Value;

    public string AsOfLine => _asOfLine.Value;

    public ReactiveCommand<RxVoid, DashboardLoadResult> Refresh { get; }
    public ReactiveCommand<RxVoid, RxVoid> SignIn { get; }

    public ReactiveCommand<RxVoid, string?> CopyUid { get; }

    public static DashboardViewModel CreateSample(
        DashboardSample sample,
        ILocalizationService? localization = null)
    {
        var vm = new DashboardViewModel(
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            localization ?? AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<IDialogService>(),
            isSample: true);

        vm.ApplySample(sample);
        return vm;
    }

    public void Dispose()
    {
        _cleanup.Dispose();
        _loadTrigger.Dispose();
        _canLoad.Dispose();

        _isSignedOut.Dispose();
        _isLoading.Dispose();
        _isNoCharacter.Dispose();
        _isFailed.Dispose();
        _isStale.Dispose();
        _showsReadouts.Dispose();
        _isBusy.Dispose();
        _isArknights.Dispose();
        _isEndfield.Dispose();
        _sanity.Dispose();
        _stats.Dispose();
        _nicknameText.Dispose();
        _uidText.Dispose();
        _levelText.Dispose();
        _hasLevel.Dispose();
        _asOfText.Dispose();
        _playerIdLine.Dispose();
        _levelBadgeText.Dispose();
        _fullAtLine.Dispose();
        _asOfLine.Dispose();
        _sanityIconKey.Dispose();

        Refresh.Dispose();
        SignIn.Dispose();
        CopyUid.Dispose();
    }

    private void OnActivated(MultipleDisposable disposables)
    {
        Signal.Interval(TickInterval, TaskPoolSequencer.Instance)
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => Tick(DateTimeOffset.Now))
            .DisposeWith(disposables);

        _localization.LanguageChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => OnLanguageChanged())
            .DisposeWith(disposables);

        if (_isSample) return;

        _loadTrigger.InvokeCommand(Refresh).DisposeWith(disposables);

        _account.User
            .CombineLatest(_selection.Current, static (user, game) => (user, game))
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(context => OnContextChanged(context.user, context.game))
            .DisposeWith(disposables);

        // 不依赖状态流是否重放初值；激活时先用当前快照建立看板可用状态。
        OnContextChanged(_account.CurrentUser, _selection.CurrentGame);
    }

    private void OnContextChanged(UserInfo? user, Game? game)
    {
        var appCode = game?.AppCode;
        var hasSession = user?.IsSignedIn == true;
        var theme = game?.Theme ?? ThemeForAppCode(appCode);
        // 看板是按业务游戏开放的能力，不能依赖远程目录是否带有 theme 字段。
        // 目录缓存或旧版本目录缺少主题时，仍应让明日方舟和终末地显示看板入口。
        var supported = SupportsDashboard(appCode, theme);
        var themeChanged = CurrentTheme != theme;

        var sameContext = string.Equals(appCode, _appCode, StringComparison.Ordinal) &&
                          hasSession == _hasSession &&
                          !themeChanged;
        if (sameContext && IsAvailable == supported) return;

        _appCode = appCode;
        _hasSession = hasSession;
        CurrentTheme = theme;
        _nextPollAt = null;
        _lastResponse = null;
        _canLoad.OnNext(hasSession && supported && !string.IsNullOrEmpty(appCode));

        Snapshot = null;

        IsAvailable = supported;

        if (!supported || !hasSession || string.IsNullOrEmpty(appCode))
        {
            State = DashboardPanelState.SignedOut;
            return;
        }

        State = DashboardPanelState.Loading;
        _loadTrigger.OnNext(RxVoid.Default);
    }

    private static bool SupportsDashboard(string? appCode, GameTheme? theme) =>
        theme is GameTheme.Endfield or GameTheme.Arknights ||
        string.Equals(appCode, "GzD1CpaWgmSq1wew", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(appCode, "6LL0KJuqHBVz33WK", StringComparison.OrdinalIgnoreCase);

    private static GameTheme? ThemeForAppCode(string? appCode) =>
        string.Equals(appCode, "GzD1CpaWgmSq1wew", StringComparison.OrdinalIgnoreCase)
            ? GameTheme.Arknights
            : string.Equals(appCode, "6LL0KJuqHBVz33WK", StringComparison.OrdinalIgnoreCase)
                ? GameTheme.Endfield
                : null;

    private void Tick(DateTimeOffset now)
    {
        Now = now;

        if (_isSample || _nextPollAt is not { } due || now < due) return;

        _nextPollAt = null;
        _loadTrigger.OnNext(RxVoid.Default);
    }

    private void OnLanguageChanged()
    {
        Strings = new DashboardStrings(_localization);

        if (_lastResponse is { } response)
        {
            Snapshot = BuildSnapshot(response, _lastFetchedAt);
        }
    }

    private async Task<DashboardLoadResult> FetchAsync(CancellationToken cancellationToken)
    {
        var appCode = _appCode;
        if (!_hasSession || string.IsNullOrEmpty(appCode))
        {
            return new DashboardLoadResult { Skipped = true };
        }

        try
        {
            var response = await _content
                .LoadDashboardAsync(appCode, null, cancellationToken)
                .ConfigureAwait(false);

            return new DashboardLoadResult { Response = response };
        }
        catch (OperationCanceledException)
        {
            return new DashboardLoadResult { Skipped = true };
        }
        catch (Exception ex)
        {
            return new DashboardLoadResult { Error = ex };
        }
    }

    private void ApplyResult(DashboardLoadResult result)
    {
        if (result.Skipped)
        {
            if (!_hasSession) State = DashboardPanelState.SignedOut;
            return;
        }

        _nextPollAt = result.At + result.PollInterval;

        if (result.Error is not null)
        {

            State = Snapshot is null ? DashboardPanelState.Failed : DashboardPanelState.Stale;
            return;
        }

        var response = result.Response;
        if (response is null || !response.HasDashboard)
        {
            _lastResponse = null;
            Snapshot = null;
            State = DashboardPanelState.NoCharacter;
            return;
        }

        _lastResponse = response;
        _lastFetchedAt = result.At;
        Snapshot = BuildSnapshot(response, result.At);
        State = DashboardPanelState.Loaded;
    }

    private DashboardSnapshot BuildSnapshot(GetKanbanResponse response, DateTimeOffset at)
    {
        if (response.BeyondKanban is { } beyond)
        {
            var snapshot = new DashboardSnapshot
            {
                BizCode = KanbanBizCodes.Beyond,
                Nickname = beyond.Nickname,
                Uid = beyond.Uid,
                RoleId = beyond.RoleId,
                Ap = beyond.Ap,
                FetchedAt = at,
            };

            return snapshot with { Stats = BuildEndfieldStats(beyond) };
        }

        var ark = response.ArkKanban;
        var arkSnapshot = new DashboardSnapshot
        {
            BizCode = KanbanBizCodes.Arknights,
            Nickname = ark?.Nickname,
            Uid = ark?.Uid,
            RoleId = ark?.RoleId,
            Level = ark?.Level,
            Ap = ark?.Ap,
            FetchedAt = at,
        };

        return arkSnapshot with { Stats = BuildArknightsStats(ark) };
    }

    private IReadOnlyList<DashboardStatViewModel> BuildEndfieldStats(BeyondKanban kanban) =>
    [
        DashboardStatViewModel.Pair(
            "IconEndfieldTaskDaily",
            Strings.DailyActivity,
            kanban.DailyTask?.Activity,
            kanban.DailyTask?.CompleteCount,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconEndfieldTaskProtocol",
            Strings.BattlePassLevel,
            kanban.BattlePassLevel,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconEndfieldTaskWeekly",
            Strings.WeeklyAffairs,
            kanban.WeeklyTask?.Current,
            kanban.WeeklyTask?.Max,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconEndfieldTaskAuthority",
            Strings.PermissionLevel,
            kanban.Level,
            AccentBrushKey),
    ];

    private IReadOnlyList<DashboardStatViewModel> BuildArknightsStats(ArkKanban? kanban) =>
    [
        DashboardStatViewModel.Pair(
            "IconArknightsStatDailyMission",
            Strings.DailyMission,
            kanban?.TaskInfo?.Daily,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconArknightsStatRecruitment",
            Strings.PublicRecruitment,
            kanban?.ExtendGamePlayInfo?.Recruit,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconArknightsStatSecurityStation",
            Strings.SecurityStation,
            kanban?.ExtendGamePlayInfo?.Tower,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconArtArknightsStatWeeklyMission",
            Strings.WeeklyMission,
            kanban?.TaskInfo?.Weekly,
            AccentBrushKey),
        DashboardStatViewModel.Pair(
            "IconArknightsStatAnnihilation",
            Strings.AnnihilationOperation,
            kanban?.ExtendGamePlayInfo?.Campaign,
            AccentBrushKey),
        DashboardStatViewModel.Text(
            "IconArknightsStatThemeSong",
            Strings.MainThemeProgress,
            kanban?.ExtendGamePlayInfo?.MainStageProgress,
            AccentBrushKey),
    ];

    private RxVoid RequestSignIn()
    {
        _dialogs?.Show(AppDialog.Login);
        return RxVoid.Default;
    }

    private void OnUnexpected(Exception error) =>
        System.Diagnostics.Trace.WriteLine($"[dashboard] {error}");

    #region Design-time and harness sample data

    private void ApplySample(DashboardSample sample)
    {
        var now = DateTimeOffset.Now;
        IsAvailable = true;
        _hasSession = sample != DashboardSample.SignedOut;
        _appCode = "endfield";
        CurrentTheme = sample is DashboardSample.Arknights or DashboardSample.Stale
            ? GameTheme.Arknights
            : GameTheme.Endfield;
        _canLoad.OnNext(_hasSession);

        switch (sample)
        {
            case DashboardSample.SignedOut:
                _hasSession = false;
                State = DashboardPanelState.SignedOut;
                break;

            case DashboardSample.Loading:
                State = DashboardPanelState.Loading;
                break;

            case DashboardSample.NoCharacter:
                State = DashboardPanelState.NoCharacter;
                break;

            case DashboardSample.Endfield:
                Adopt(SampleEndfield(now), now);
                State = DashboardPanelState.Loaded;
                break;

            case DashboardSample.Arknights:
                Adopt(SampleArknights(now), now);
                State = DashboardPanelState.Loaded;
                break;

            case DashboardSample.Stale:
                var fetched = now - TimeSpan.FromMinutes(37);
                Adopt(SampleArknights(fetched), fetched);
                State = DashboardPanelState.Stale;
                break;

            case DashboardSample.Failed:
                State = DashboardPanelState.Failed;
                break;

            case DashboardSample.RegenDemo:
                Adopt(SampleRegenDemo(now), now);
                State = DashboardPanelState.Loaded;
                break;

            default:
                State = DashboardPanelState.SignedOut;
                break;
        }

        void Adopt(GetKanbanResponse response, DateTimeOffset at)
        {
            _lastResponse = response;
            _lastFetchedAt = at;
            Snapshot = BuildSnapshot(response, at);
        }
    }

    private static GetKanbanResponse SampleEndfield(DateTimeOffset at) => new()
    {
        BizCode = KanbanBizCodes.Beyond,
        PollIntervalMinutes = 5,
        BeyondKanban = new BeyondKanban
        {
            Uid = "830041762",
            RoleId = "1",
            Nickname = "Perlica",
            Ap = new ApGauge
            {
                Current = 118,
                Max = 135,

                CompleteRecoveryTime = at.AddMinutes(17 * 6).ToUnixTimeSeconds(),
            },
            Level = new LevelPair { Current = 42, MaxLevel = 60 },
            BattlePassLevel = new LevelPair { Current = 12, MaxLevel = 60 },
            DailyTask = new DailyTaskInfo { Activity = 80, CompleteCount = 100 },
            WeeklyTask = new WeeklyTaskInfo { Current = 3, Max = 5 },
        },
    };

    private static GetKanbanResponse SampleArknights(DateTimeOffset at) => new()
    {
        BizCode = KanbanBizCodes.Arknights,
        PollIntervalMinutes = 5,
        ArkKanban = new ArkKanban
        {
            Uid = "12345678",
            RoleId = "2",
            Nickname = "Doctor",
            Level = 120,
            Ap = new ApGauge
            {
                Current = 84,
                Max = 135,
                CompleteRecoveryTime = at.AddMinutes(51 * 6).ToUnixTimeSeconds(),
            },
            TaskInfo = new ArkTaskInfo
            {
                Daily = new CurMax { Current = 12, Max = 16 },
                Weekly = new CurMax { Current = 3, Max = 8 },
            },
            ExtendGamePlayInfo = new ArkExtendGamePlayInfo
            {
                Recruit = new CurMax { Current = 2, Max = 4 },
                Campaign = new CurMax { Current = 1, Max = 1 },

            },
        },
    };

    private static GetKanbanResponse SampleRegenDemo(DateTimeOffset at) => new()
    {
        BizCode = KanbanBizCodes.Beyond,
        BeyondKanban = new BeyondKanban
        {
            Uid = "830041762",
            RoleId = "1",
            Nickname = "Perlica",
            Ap = new ApGauge
            {
                Current = 125,
                Max = 135,

                CompleteRecoveryTime = at.AddSeconds(60).ToUnixTimeSeconds(),
            },
            Level = new LevelPair { Current = 42, MaxLevel = 60 },
            BattlePassLevel = new LevelPair { Current = 12, MaxLevel = 60 },
            DailyTask = new DailyTaskInfo { Activity = 80, CompleteCount = 100 },
            WeeklyTask = new WeeklyTaskInfo { Current = 3, Max = 5 },
        },
    };

    #endregion
}
