using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows.Input;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Home;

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

        CopyUid = loc["dashboard.copy_uid"];
        Retry = loc["download.retry"];

        LoadFailed = loc["dashboard.load_failed"];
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

    public string CopyUid { get; }
    public string Retry { get; }

    public string LoadFailed { get; }
    public string Loading { get; }
}

internal static class Readout
{
    public const string Dash = "—";

    // 官方直接输出整数，不加千分位，也不随系统区域变化。
    public static string Number(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? Dash;

    public static string TextOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Dash : value;

    public static double Ratio(int? current, int? max) =>
        current is { } c && max is { } m && m > 0 ? Math.Clamp((double)c / m, 0, 1) : 0;

    public static string Recovery(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return string.Empty;

        var minutes = (long)Math.Ceiling(remaining.TotalMinutes);
        return string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}h {minutes % 60}min");
    }
}

public sealed record SanityReadout
{
    public static readonly SanityReadout Empty = new();

    public string ValueText { get; init; } = Readout.Dash;

    public string MaxText { get; init; } = Readout.Dash;

    public string RecoveryText { get; init; } = string.Empty;

    public double? Ratio { get; init; }

    public static SanityReadout Compute(ApGauge? ap, DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var current = ap?.Current;
        var max = ap?.Max;
        var fullAt = ap is { CompleteRecoveryTime: > 0 } &&
                     ap.CompleteRecoveryTime <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? ap.CompleteRecoveryAt
            : null;

        var live = current;
        var remaining = TimeSpan.Zero;
        if (current is >= 0 && max is > 0 && current < max && fullAt is { } target && target > fetchedAt)
        {
            // 接口只提供回满时刻，按快照中的缺口推算两次拉取之间的恢复速度。
            var secondsPerPoint = (target - fetchedAt).TotalSeconds / (max.Value - current.Value);
            remaining = target - now;
            live = (int)Math.Floor(Math.Clamp(
                max.Value - remaining.TotalSeconds / secondsPerPoint, current.Value, max.Value));
        }

        return new SanityReadout
        {
            ValueText = Readout.Number(live),
            MaxText = Readout.Number(max),
            RecoveryText = Readout.Recovery(remaining),
            Ratio = live is not null && max is > 0 ? Readout.Ratio(live, max) : null,
        };
    }
}

/// <summary>看板单项读数和可用的进度信息。</summary>
public sealed class DashboardStatViewModel
{
    public static readonly DashboardStatViewModel Empty = new(string.Empty, string.Empty, Readout.Dash, null, null);

    private DashboardStatViewModel(
        string iconKey, string label, string value, string? total, double? ratio, string secondary = "")
    {
        IconKey = iconKey;
        Label = label;
        Value = value;
        TotalText = total is null ? string.Empty : "/ " + total;
        Ratio = ratio ?? 0;
        HasProgress = ratio.HasValue;
        Secondary = secondary;
    }

    public string IconKey { get; }

    public string Label { get; }

    public string Value { get; }

    public string TotalText { get; }

    public bool HasTotal => TotalText.Length > 0;

    public double Ratio { get; }

    public bool HasProgress { get; }

    /// <summary>理智恢复剩余时长。</summary>
    public string Secondary { get; }

    public bool HasSecondary => Secondary.Length > 0;

    public static DashboardStatViewModel Sanity(string iconKey, string label, SanityReadout readout) =>
        new(iconKey, label, readout.ValueText, readout.MaxText, readout.Ratio,
            readout.RecoveryText.Length == 0 ? string.Empty : $"({readout.RecoveryText})");

    public static DashboardStatViewModel Pair(string iconKey, string label, int? current, int? max) =>
        new(iconKey, label, Readout.Number(current), Readout.Number(max),
            current is not null && max is > 0 ? Readout.Ratio(current, max) : null);

    public static DashboardStatViewModel Pair(string iconKey, string label, CurMax? pair) =>
        Pair(iconKey, label, pair?.Current, pair?.Max);

    public static DashboardStatViewModel Pair(string iconKey, string label, LevelPair? pair) =>
        Pair(iconKey, label, pair?.Current, pair?.MaxLevel);

    /// <summary>主题曲进度是服务端预格式化文本，官方不显示分母。</summary>
    public static DashboardStatViewModel Text(string iconKey, string label, string? value) =>
        new(iconKey, label, Readout.TextOrDash(value), null, null);
}

public sealed record DashboardSnapshot
{
    public required string BizCode { get; init; }

    public string? Nickname { get; init; }

    public string? Uid { get; init; }

    public string? RoleId { get; init; }

    public int? Level { get; init; }

    public ApGauge? Ap { get; init; }

    public required DateTimeOffset FetchedAt { get; init; }

    // 终末地：日常活跃度、每周事务、通行证等级、权限等级；明日方舟：日常/周常任务。
    public DashboardStatViewModel Daily { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel Weekly { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel Protocol { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel Authority { get; init; } = DashboardStatViewModel.Empty;

    // 明日方舟 2x2 胶囊：公开招募、保全派驻、剿灭作战、主题曲进度。
    public DashboardStatViewModel Recruit { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel Security { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel Annihilation { get; init; } = DashboardStatViewModel.Empty;

    public DashboardStatViewModel ThemeSong { get; init; } = DashboardStatViewModel.Empty;

    public string IdText => "ID " + Readout.TextOrDash(Uid);

    public bool HasUid => !string.IsNullOrWhiteSpace(Uid);

    public bool HasLevel => Level.HasValue;

    public bool IsArknights => string.Equals(BizCode, KanbanBizCodes.Arknights, StringComparison.Ordinal);

    public bool IsEndfield => string.Equals(BizCode, KanbanBizCodes.Beyond, StringComparison.Ordinal);

    /// <summary>区分两款游戏和同一账号下的角色，避免正常轮询重复播放入场动画。</summary>
    public string Identity => BizCode + "|" + Uid + "|" + RoleId;
}

public sealed record DashboardLoadResult
{
    public required long ContextVersion { get; init; }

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
    private readonly ISettingsService? _settings;
    private readonly CharacterBindingService? _roleBindings;

    private readonly Signal<RxVoid> _loadTrigger = new();
    private readonly StateSignal<bool> _canLoad = new(false);
    private readonly MultipleDisposable _cleanup = [];

    private readonly ObservableAsPropertyHelper<bool> _isLoading;
    private readonly ObservableAsPropertyHelper<bool> _isNoCharacter;
    private readonly ObservableAsPropertyHelper<bool> _isFailed;
    private readonly ObservableAsPropertyHelper<bool> _showsReadouts;
    private readonly ObservableAsPropertyHelper<bool> _isBusy;
    private readonly ObservableAsPropertyHelper<bool> _isArknights;
    private readonly ObservableAsPropertyHelper<bool> _isEndfield;
    private readonly ObservableAsPropertyHelper<SanityReadout> _sanity;
    private readonly ObservableAsPropertyHelper<DashboardStatViewModel> _sanityStat;
    private readonly ObservableAsPropertyHelper<string> _nicknameText;

    private readonly bool _isSample;

    private string? _appCode;
    private string? _userId;
    private GameRoleBinding? _boundRole;
    private long _contextVersion;
    private bool _loadPending;
    private DateTimeOffset? _nextPollAt;
    private DateTimeOffset _lastLoadStarted;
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
        ISettingsService? settings = null,
        CharacterBindingService? roleBindings = null)
        : this(account, content, selection, localization, toasts, isSample: false, settings, roleBindings)
    {
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = TrimJustification)]
    private DashboardViewModel(
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        ILocalizationService localization,
        IToastService? toasts,
        bool isSample,
        ISettingsService? settings = null,
        CharacterBindingService? roleBindings = null)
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
        _settings = settings;
        _roleBindings = roleBindings;
        _isSample = isSample;
        _strings = new DashboardStrings(localization);

        Activator = new ViewModelActivator();

        Refresh = ReactiveCommand.CreateFromTask(FetchAsync, _canLoad, AvaloniaScheduler.Instance);
        CopyUid = ReactiveCommand.Create(() => Snapshot?.Uid);
        ChooseRole = ReactiveCommand.CreateFromTask(() => _roleBindings?.ChooseAsync() ?? Task.CompletedTask);

        Signal.Merge(
                Refresh.ThrownExceptions,
                CopyUid.ThrownExceptions,
                ChooseRole.ThrownExceptions)
            .Subscribe(OnUnexpected)
            .DisposeWith(_cleanup);

        Refresh.Subscribe(ApplyResult).DisposeWith(_cleanup);

        var state = this.WhenAnyValue(x => x.State);
        _isLoading = state.Select(static s => s == DashboardPanelState.Loading)
            .ToProperty(this, x => x.IsLoading, initialValue: false);
        _isNoCharacter = state.Select(static s => s == DashboardPanelState.NoCharacter)
            .ToProperty(this, x => x.IsNoCharacter, initialValue: false);
        _isFailed = state.Select(static s => s == DashboardPanelState.Failed)
            .ToProperty(this, x => x.IsFailed, initialValue: false);
        _showsReadouts = state
            .Select(static s => s is DashboardPanelState.Loaded or DashboardPanelState.Stale)
            .ToProperty(this, x => x.ShowsReadouts, initialValue: false);

        _isBusy = Refresh.IsExecuting.ToProperty(this, x => x.IsBusy, initialValue: false);

        var snapshot = this.WhenAnyValue(x => x.Snapshot);
        _isArknights = snapshot.Select(static s => s?.IsArknights == true)
            .ToProperty(this, x => x.IsArknights, initialValue: false);
        _isEndfield = snapshot.Select(static s => s?.IsEndfield == true)
            .ToProperty(this, x => x.IsEndfield, initialValue: false);
        _nicknameText = snapshot.Select(static s => Readout.TextOrDash(s?.Nickname))
            .ToProperty(this, x => x.NicknameText, initialValue: Readout.Dash);

        _sanity = this
            .WhenAnyValue(x => x.Snapshot, x => x.Now, static (s, now) =>
                s is null ? SanityReadout.Empty : SanityReadout.Compute(s.Ap, s.FetchedAt, now))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.Sanity, initialValue: SanityReadout.Empty);

        _sanityStat = this
            .WhenAnyValue(x => x.Sanity, x => x.Strings, x => x.CurrentTheme, static (readout, t, theme) =>
                DashboardStatViewModel.Sanity(
                    theme == GameTheme.Arknights ? "IconArtDashAkSanity" : "IconArtDashEfSanity",
                    t.Sanity, readout))
            .ToProperty(this, x => x.SanityStat, initialValue: DashboardStatViewModel.Empty);

        this.WhenActivated(OnActivated);
    }

    public ViewModelActivator Activator { get; }

    public DashboardStrings Strings
    {
        get => _strings;
        private set
        {
            this.RaiseAndSetIfChanged(ref _strings, value);
            this.RaisePropertyChanged(nameof(StaleText));
            this.RaisePropertyChanged(nameof(LevelText));
        }
    }

    public DashboardPanelState State
    {
        get => _state;
        private set
        {
            this.RaiseAndSetIfChanged(ref _state, value);
            this.RaisePropertyChanged(nameof(IsStale));
            this.RaisePropertyChanged(nameof(StaleText));
        }
    }

    public GameTheme? CurrentTheme
    {
        get => _currentTheme;
        private set
        {
            if (_currentTheme == value) return;

            _currentTheme = value;
            this.RaisePropertyChanged(nameof(CurrentTheme));
            this.RaisePropertyChanged(nameof(UsesArknightsTheme));
            this.RaisePropertyChanged(nameof(GameIconKey));
        }
    }

    public bool UsesArknightsTheme => CurrentTheme == GameTheme.Arknights;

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

    internal bool IsAvailableFor(string appCode) => IsAvailable && _appCode == appCode;

    public DashboardSnapshot? Snapshot
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(StaleText));
            this.RaisePropertyChanged(nameof(LevelText));
        }
    }

    public string StaleText => IsStale && Snapshot is { } snapshot
        ? _localization.Format("dashboard.data_as_of", snapshot.FetchedAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture))
        : string.Empty;

    public bool IsStale => State == DashboardPanelState.Stale;

    public string LevelText => Snapshot?.Level is { } level
        ? _localization["dashboard.level_prefix"] + Readout.Number(level)
        : string.Empty;

    public DateTimeOffset Now
    {
        get => _now;
        private set => this.RaiseAndSetIfChanged(ref _now, value);
    }

    public bool IsLoading => _isLoading.Value;
    public bool IsNoCharacter => _isNoCharacter.Value;
    public bool IsFailed => _isFailed.Value;
    public bool ShowsReadouts => _showsReadouts.Value;
    public bool IsBusy => _isBusy.Value;
    public bool IsArknights => _isArknights.Value;
    public bool IsEndfield => _isEndfield.Value;
    public SanityReadout Sanity => _sanity.Value;

    /// <summary>理智随时钟投影，因此和任务快照分开更新。</summary>
    public DashboardStatViewModel SanityStat => _sanityStat.Value;

    public string NicknameText => _nicknameText.Value;

    public ReactiveCommand<RxVoid, DashboardLoadResult> Refresh { get; }
    public ReactiveCommand<RxVoid, string?> CopyUid { get; }

    public ReactiveCommand<RxVoid, RxVoid> ChooseRole { get; }

    public bool CanBindRole { get; private set; }

    public bool RequiresBinding => CanBindRole && _boundRole is null;

    public string BindRoleLabel => _localization["dashboard.bind_character"];

    public string SwitchRoleLabel => _localization["dashboard.switch_character"];

    public string BindRoleHint => _localization["dashboard.view_more_after_binding_character"];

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
            isSample: true);

        vm.ApplySample(sample);
        return vm;
    }

    public void Dispose()
    {
        _cleanup.Dispose();
        _loadTrigger.Dispose();
        _canLoad.Dispose();

        _isLoading.Dispose();
        _isNoCharacter.Dispose();
        _isFailed.Dispose();
        _showsReadouts.Dispose();
        _isBusy.Dispose();
        _isArknights.Dispose();
        _isEndfield.Dispose();
        _sanity.Dispose();
        _sanityStat.Dispose();
        _nicknameText.Dispose();

        Refresh.Dispose();
        CopyUid.Dispose();
        ChooseRole.Dispose();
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
        Refresh.CanExecute
            .Where(static canExecute => canExecute)
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => TryLoadPending())
            .DisposeWith(disposables);

        _account.User
            .CombineLatest(_selection.Current, static (user, game) => (user, game))
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(context => OnContextChanged(context.user, context.game))
            .DisposeWith(disposables);

        _settings?.LauncherChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => OnContextChanged(_account.CurrentUser, _selection.CurrentGame))
            .DisposeWith(disposables);

        // 不依赖状态流是否重放初值；激活时先用当前快照建立看板可用状态。
        OnContextChanged(_account.CurrentUser, _selection.CurrentGame);
    }

    private void OnContextChanged(UserInfo? user, Game? game)
    {
        var appCode = game?.AppCode;
        var userId = user is { IsSignedIn: true, Token.Length: > 0 } ? user.UserId : null;
        var theme = ThemeForAppCode(appCode) ?? game?.Theme;
        // 看板是按业务游戏开放的能力，不能依赖远程目录是否带有 theme 字段。
        // 目录缓存或旧版本目录缺少主题时，仍应让明日方舟和终末地显示看板入口。
        var supported = SupportsDashboard(appCode, theme);
        var available = userId is not null && supported && !string.IsNullOrEmpty(appCode);
        var canBindRole = available && _roleBindings?.CanBind(appCode) == true;
        var binding = _settings is { } settings
            ? CharacterBindingService.FindBinding(settings.Launcher, user, appCode)
            : null;
        var canLoad = available && (!canBindRole || binding is not null);
        var themeChanged = CurrentTheme != theme;

        var sameContext = string.Equals(appCode, _appCode, StringComparison.Ordinal) &&
                          string.Equals(userId, _userId, StringComparison.Ordinal) &&
                          _boundRole == binding && CanBindRole == canBindRole && !themeChanged;
        if (sameContext && IsAvailable == available) return;

        _appCode = appCode;
        _userId = userId;
        _boundRole = binding;
        CanBindRole = canBindRole;
        this.RaisePropertyChanged(nameof(CanBindRole));
        this.RaisePropertyChanged(nameof(RequiresBinding));
        _contextVersion++;
        _loadPending = false;
        CurrentTheme = theme;
        _nextPollAt = null;
        _lastLoadStarted = default;
        _lastResponse = null;
        _canLoad.OnNext(canLoad);

        Snapshot = null;

        IsAvailable = available;

        if (!canLoad)
        {
            State = available ? DashboardPanelState.NoCharacter : DashboardPanelState.SignedOut;
            return;
        }

        State = DashboardPanelState.Loading;
        RequestLoad();
    }

    internal static bool SupportsDashboard(string? appCode, GameTheme? theme) =>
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

        if (_isSample || !IsPageVisible || _nextPollAt is not { } due || now < due) return;

        _nextPollAt = null;
        RequestLoad();
    }

    private void RequestLoad()
    {
        _loadPending = true;
        TryLoadPending();
    }

    private void TryLoadPending()
    {
        if (!IsPageVisible || !_loadPending || !((ICommand)Refresh).CanExecute(null)) return;

        _loadPending = false;
        _loadTrigger.OnNext(RxVoid.Default);
    }

    internal bool IsPageVisible
    {
        get;
        set
        {
            field = value;
            if (value) TryLoadPending();
        }
    } = true;

    internal void RefreshOnActivation()
    {
        if (!_isSample && _canLoad.Value && !IsBusy &&
            DateTimeOffset.Now - _lastLoadStarted >= TimeSpan.FromSeconds(30))
        {
            RequestLoad();
        }
    }

    private void OnLanguageChanged()
    {
        Strings = new DashboardStrings(_localization);
        this.RaisePropertyChanged(nameof(BindRoleLabel));
        this.RaisePropertyChanged(nameof(SwitchRoleLabel));
        this.RaisePropertyChanged(nameof(BindRoleHint));

        if (_lastResponse is { } response)
        {
            Snapshot = BuildSnapshot(response, _lastFetchedAt);
        }
    }

    private async Task<DashboardLoadResult> FetchAsync(CancellationToken cancellationToken)
    {
        var version = _contextVersion;
        var appCode = _appCode;
        if (_userId is null || string.IsNullOrEmpty(appCode))
        {
            return new DashboardLoadResult { ContextVersion = version, Skipped = true };
        }

        _lastLoadStarted = DateTimeOffset.Now;

        try
        {
            var response = await _content
                .LoadDashboardAsync(appCode, CharacterBindingService.ForRequest(_boundRole), cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return new DashboardLoadResult { ContextVersion = version, Response = response };
        }
        catch (OperationCanceledException)
        {
            return new DashboardLoadResult { ContextVersion = version, Skipped = true };
        }
        catch (Exception ex)
        {
            return new DashboardLoadResult { ContextVersion = version, Error = ex };
        }
    }

    private void ApplyResult(DashboardLoadResult result)
    {
        // 切换游戏或账号后，旧请求即使晚到也不能覆盖当前角色。
        if (result.ContextVersion != _contextVersion || result.Skipped) return;

        _nextPollAt = result.At + result.PollInterval;

        // 内容服务用 null 表示请求失败，只有成功返回的空看板才表示没有角色。
        if (result.Error is not null || result.Response is not { } response)
        {
            State = Snapshot is null ? DashboardPanelState.Failed : DashboardPanelState.Stale;
            return;
        }

        if (!response.HasDashboard)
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
            return new DashboardSnapshot
            {
                BizCode = KanbanBizCodes.Beyond,
                Nickname = beyond.Nickname,
                Uid = beyond.Uid,
                RoleId = beyond.RoleId,
                Ap = beyond.Ap,
                FetchedAt = at,
                Daily = DashboardStatViewModel.Pair(
                    "IconArtDashEfDaily", Strings.DailyActivity,
                    beyond.DailyTask?.Activity, beyond.DailyTask?.CompleteCount),
                Weekly = DashboardStatViewModel.Pair(
                    "IconArtDashEfWeekly", Strings.WeeklyAffairs,
                    beyond.WeeklyTask?.Current, beyond.WeeklyTask?.Max),
                Protocol = DashboardStatViewModel.Pair(
                    "IconArtDashEfProtocol", Strings.BattlePassLevel, beyond.BattlePassLevel),
                Authority = DashboardStatViewModel.Pair(
                    "IconArtDashEfAuthority", Strings.PermissionLevel, beyond.Level),
            };
        }

        var ark = response.ArkKanban;
        var play = ark?.ExtendGamePlayInfo;
        return new DashboardSnapshot
        {
            BizCode = KanbanBizCodes.Arknights,
            Nickname = ark?.Nickname,
            Uid = ark?.Uid,
            RoleId = ark?.RoleId,
            Level = ark?.Level,
            Ap = ark?.Ap,
            FetchedAt = at,
            Daily = DashboardStatViewModel.Pair("IconArtDashAkDaily", Strings.DailyMission, ark?.TaskInfo?.Daily),
            Weekly = DashboardStatViewModel.Pair("IconArtDashAkWeekly", Strings.WeeklyMission, ark?.TaskInfo?.Weekly),
            Recruit = DashboardStatViewModel.Pair("IconArtDashAkRecruit", Strings.PublicRecruitment, play?.Recruit),
            Security = DashboardStatViewModel.Pair("IconArtDashAkSecurity", Strings.SecurityStation, play?.Tower),
            Annihilation = DashboardStatViewModel.Pair(
                "IconArtDashAkAnnihilation", Strings.AnnihilationOperation, play?.Campaign),
            ThemeSong = DashboardStatViewModel.Text(
                "IconArtDashAkThemeSong", Strings.MainThemeProgress, play?.MainStageProgress),
        };
    }

    internal void NotifyUidCopied() => _toasts?.Show(Strings.Copied, ToastKind.Success);

    private void OnUnexpected(Exception error) =>
        System.Diagnostics.Trace.WriteLine($"[dashboard] {error}");

    #region Design-time and harness sample data

    private void ApplySample(DashboardSample sample)
    {
        var now = DateTimeOffset.Now;
        IsAvailable = sample != DashboardSample.SignedOut;
        CurrentTheme = sample is DashboardSample.Arknights or DashboardSample.Stale
            ? GameTheme.Arknights
            : GameTheme.Endfield;

        switch (sample)
        {
            case DashboardSample.SignedOut:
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
                Tower = new CurMax { Current = 1, Max = 4 },
                MainStageProgress = "15-8",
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
