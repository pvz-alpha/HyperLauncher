using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record BoundCharacter(string GameName, string Nickname, string Uid, string Server)
{
    public bool HasServer => !string.IsNullOrWhiteSpace(Server);

    public string Monogram => string.IsNullOrWhiteSpace(Nickname) ? "?" : Nickname[..1].ToUpperInvariant();
}

/// <summary>当前账号与所选游戏关联角色的对话框状态。</summary>
public sealed class PersonalCenterViewModel : DialogViewModelBase
{
    private readonly IAccountService _account;
    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;
    private readonly ISettingsService _settings;

    private UserInfo? _user;
    private CharacterLoadState _characterState = new CharacterLoadState.Idle();
    private CancellationTokenSource? _characterLoad;
    private int _characterGeneration;
    private string? _requestedAppCode;
    private string? _requestedUserId;

    public PersonalCenterViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        IToastService toasts,
        IDialogPlatform platform,
        ISettingsService settings)
        : base(dialogs, localization)
    {
        _account = account;
        _content = content;
        _selection = selection;
        _toasts = toasts;
        _platform = platform;
        _settings = settings;
        _user = account.CurrentUser;

        CopyCharacterUid = ReactiveCommand.CreateFromTask(CopyCharacterUidAsync);
        SignOut = ReactiveCommand.CreateFromTask(SignOutAsync);
        SignIn = ReactiveCommand.Create(() => Dialogs.Show(AppDialog.Login));
        OpenAccountCentre = ReactiveCommand.CreateFromTask(() => _platform.OpenAccountPageAsync(AccountCentreUri));
        RetryCharacterLoad = ReactiveCommand.Create(() => BeginCharacterLoad(_selection.CurrentGame, force: true));
    }

    public PersonalCenterViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IToastService>(),
            NullDialogPlatform.Instance,
            AppHost.GetForDesign<ISettingsService>())
    {
    }

    public override string Title => S["header.userCenter"];

    public bool IsSignedIn => _user?.IsSignedIn == true;

    public bool IsSignedOut => !IsSignedIn;

    public string SignedOutText => S["dashboard.sign_in_to_view_character_data"];

    public string SignInLabel => S["header.login"];

    public string SignOutLabel => S["header.logout"];

    public string AccountCentreLabel => S["header.userCenter"];

    public string CharacterHeader => S["dashboard.character_binding"];

    public string CharacterUidLabel => S["dashboard.uid_label"];

    public string CharacterServerLabel => S["dashboard.server_label"];

    public string CopyCharacterUidLabel => S["dashboard.copy_uid"];

    public string LoadingCharacterText => S["dashboard.loading_character_data"];

    public string NoCharacterText => S["dashboard.no_character_found_notice"];

    public string CharacterLoadErrorText => S["dashboard.load_failed"];

    public string RetryLabel => S["common.retry"];

    public BoundCharacter? DefaultCharacter => _characterState switch
    {
        CharacterLoadState.Loaded(var character) => character,
        CharacterLoadState.Idle or CharacterLoadState.Loading or CharacterLoadState.Empty or CharacterLoadState.Failed => null,
    };

    public bool HasDefaultCharacter => _characterState is CharacterLoadState.Loaded;

    public bool IsLoadingCharacter => _characterState is CharacterLoadState.Loading;

    public bool ShowNoCharacter => _characterState is CharacterLoadState.Empty;

    public bool ShowCharacterLoadError => _characterState is CharacterLoadState.Failed;

    public Uri AccountCentreUri => new(_settings.Launcher.Publisher == LauncherRegion.Global
        ? "https://user.gryphline.com/" : "https://user.hypergryph.com/");

    public ReactiveCommand<RxVoid, RxVoid> CopyCharacterUid { get; }

    public ReactiveCommand<RxVoid, RxVoid> SignOut { get; }

    public ReactiveCommand<RxVoid, RxVoid> SignIn { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenAccountCentre { get; }

    public ReactiveCommand<RxVoid, RxVoid> RetryCharacterLoad { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        CopyCharacterUid.ThrownExceptions,
        SignOut.ThrownExceptions,
        SignIn.ThrownExceptions,
        OpenAccountCentre.ThrownExceptions,
        RetryCharacterLoad.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        new ActionDisposable(() =>
        {
            CancelCharacterLoad();
            _requestedAppCode = null;
            _requestedUserId = null;
        }).DisposeWith(disposables);

        _account.User
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnUserChanged)
            .DisposeWith(disposables);

        _selection.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnGameChanged)
            .DisposeWith(disposables);

        OnUserChanged(_account.CurrentUser);
        OnGameChanged(_selection.CurrentGame);
    }

    private void OnUserChanged(UserInfo? user)
    {
        var identityChanged = !string.Equals(_user?.UserId, user?.UserId, StringComparison.Ordinal);
        _user = user;
        this.RaisePropertyChanged(string.Empty);

        if (identityChanged)
            BeginCharacterLoad(_selection.CurrentGame, force: true);
    }

    private void OnGameChanged(Game? game) => BeginCharacterLoad(game, force: false);

    private void BeginCharacterLoad(Game? game, bool force)
    {
        var appCode = game?.AppCode;
        var userId = _user?.UserId;
        if (!force &&
            string.Equals(_requestedAppCode, appCode, StringComparison.Ordinal) &&
            string.Equals(_requestedUserId, userId, StringComparison.Ordinal))
        {
            return;
        }

        _requestedAppCode = appCode;
        _requestedUserId = userId;
        CancelCharacterLoad();

        if (!IsSignedIn || string.IsNullOrWhiteSpace(appCode))
        {
            SetCharacterState(new CharacterLoadState.Idle());
            return;
        }

        var generation = Interlocked.Increment(ref _characterGeneration);
        var load = new CancellationTokenSource();
        _characterLoad = load;
        SetCharacterState(new CharacterLoadState.Loading());
        _ = LoadCharacterAsync(game!, appCode, generation, load.Token);
    }

    private async Task LoadCharacterAsync(
        Game game,
        string appCode,
        int generation,
        CancellationToken cancellationToken)
    {
        CharacterLoadState state;
        try
        {
            var dashboardTask = _content.LoadDashboardAsync(
                appCode,
                account: null,
                cancellationToken: cancellationToken);
            var accountsTask = _content.LoadGameAccountsAsync(appCode, cancellationToken);
            await Task.WhenAll(dashboardTask, accountsTask).ConfigureAwait(false);

            var dashboard = await dashboardTask.ConfigureAwait(false);
            var accounts = await accountsTask.ConfigureAwait(false);
            var character = BuildDefaultCharacter(game, dashboard, accounts ?? []);
            state = character is not null
                ? new CharacterLoadState.Loaded(character)
                : dashboard is null || accounts is null
                    ? new CharacterLoadState.Failed()
                    : new CharacterLoadState.Empty();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[personal-center] character load failed ({ex.GetType().Name}).");

            state = new CharacterLoadState.Failed();
        }

        if (!IsCharacterRequestCurrent(generation, cancellationToken)) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (IsCharacterRequestCurrent(generation, cancellationToken))
                SetCharacterState(state);
        });
    }

    private void SetCharacterState(CharacterLoadState state)
    {
        _characterState = state;
        this.RaisePropertyChanged(string.Empty);
    }

    private bool IsCharacterRequestCurrent(int generation, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        generation == Volatile.Read(ref _characterGeneration) &&
        IsSignedIn;

    private void CancelCharacterLoad()
    {
        Interlocked.Increment(ref _characterGeneration);
        var load = Interlocked.Exchange(ref _characterLoad, null);
        if (load is null) return;

        load.Cancel();
        load.Dispose();
    }

    private static BoundCharacter? BuildDefaultCharacter(
        Game game,
        GetKanbanResponse? dashboard,
        IReadOnlyList<GameAccount> accounts)
    {
        string? uid = null;
        string? roleId = null;
        string? nickname = null;

        if (dashboard?.BeyondKanban is { } beyond)
        {
            uid = beyond.Uid;
            roleId = beyond.RoleId;
            nickname = beyond.Nickname;
        }
        else if (dashboard?.ArkKanban is { } arknights)
        {
            uid = arknights.Uid;
            roleId = arknights.RoleId;
            nickname = arknights.Nickname;
        }

        var account = FindAccount(accounts, uid, roleId);
        if (account is null && string.IsNullOrWhiteSpace(uid) && accounts.Count > 0)
            account = accounts[0];
        uid = FirstNonEmpty(uid, account?.Uid);
        nickname = FirstNonEmpty(nickname, account?.Nickname, uid);
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(nickname)) return null;

        return new BoundCharacter(
            GameName(game),
            nickname,
            uid,
            account?.ServerName ?? string.Empty);
    }

    private static GameAccount? FindAccount(
        IReadOnlyList<GameAccount> accounts,
        string? uid,
        string? roleId)
    {
        if (string.IsNullOrWhiteSpace(uid) && string.IsNullOrWhiteSpace(roleId)) return null;

        return accounts.FirstOrDefault(account =>
                   !string.IsNullOrWhiteSpace(uid) &&
                   string.Equals(account.Uid, uid, StringComparison.Ordinal) &&
                   (string.IsNullOrWhiteSpace(roleId) ||
                    string.Equals(account.RoleId, roleId, StringComparison.Ordinal)))
               ?? accounts.FirstOrDefault(account =>
                   !string.IsNullOrWhiteSpace(uid) &&
                   string.Equals(account.Uid, uid, StringComparison.Ordinal));
    }

    private static string GameName(Game game) =>
        FirstNonEmpty(game.DisplayName, game.GameName, game.AppCode) ?? string.Empty;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private async Task CopyCharacterUidAsync()
    {
        var uid = DefaultCharacter?.Uid;
        if (string.IsNullOrWhiteSpace(uid)) return;

        await _platform.CopyToClipboardAsync(uid).ConfigureAwait(true);
        _toasts.Show(Tr("web.copied"), ToastKind.Success);
    }

    private async Task SignOutAsync()
    {
        await _account.SignOutAsync().ConfigureAwait(true);
        RequestClose();
    }

    private closed record CharacterLoadState
    {
        public sealed record Idle : CharacterLoadState;
        public sealed record Loading : CharacterLoadState;
        public sealed record Loaded(BoundCharacter Character) : CharacterLoadState;
        public sealed record Empty : CharacterLoadState;
        public sealed record Failed : CharacterLoadState;
    }
}
