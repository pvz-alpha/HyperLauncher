using Avalonia.Threading;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Dialogs.Accounts;

/// <summary>当前账号与所选游戏关联角色的对话框状态。</summary>
public sealed class PersonalCenterViewModel : DialogViewModelBase
{
    private readonly IAccountService _account;
    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;
    private readonly ISettingsService _settings;
    private readonly CharacterBindingService _bindings;

    private UserInfo? _user;
    private CharacterLoadState _characterState = new CharacterLoadState.Idle();
    private CancellationTokenSource? _characterLoad;
    private int _characterGeneration;
    private string? _requestedAppCode;
    private string? _requestedUserId;
    private LauncherRegion? _requestedPublisher;
    private GameRoleBinding? _requestedBinding;

    public PersonalCenterViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        IToastService toasts,
        IDialogPlatform platform,
        ISettingsService settings,
        CharacterBindingService bindings)
        : base(dialogs, localization)
    {
        _account = account;
        _content = content;
        _selection = selection;
        _toasts = toasts;
        _platform = platform;
        _settings = settings;
        _bindings = bindings;
        _user = account.CurrentUser;

        CopyCharacterUid = ReactiveCommand.CreateFromTask(CopyCharacterUidAsync);
        SignOut = ReactiveCommand.CreateFromTask(SignOutAsync);
        SignIn = ReactiveCommand.Create(() => Dialogs.Show(new DialogRequest.Login()));
        OpenAccountCentre = ReactiveCommand.CreateFromTask(() => _platform.OpenAccountPageAsync(AccountCentreUri));
        RetryCharacterLoad = ReactiveCommand.Create(() => BeginCharacterLoad(_selection.CurrentGame, force: true));
        ChooseCharacter = ReactiveCommand.CreateFromTask(bindings.ChooseAsync);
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
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<CharacterBindingService>())
    {
    }

    public override string Title => S["header.game_roles"];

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

    public bool CanChooseCharacter => _bindings.CanBind(_selection.CurrentGame?.AppCode);

    public string ChooseCharacterLabel => HasDefaultCharacter ? S["dashboard.switch_character"] : S["dashboard.bind_character"];

    public ReactiveCommand<RxVoid, RxVoid> ChooseCharacter { get; }

    public Uri AccountCentreUri => ContentLinkService.AccountCentreUri(_settings.Launcher.Publisher);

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
        ChooseCharacter.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        new ActionDisposable(() =>
        {
            CancelCharacterLoad();
            _requestedAppCode = null;
            _requestedUserId = null;
            _requestedPublisher = null;
        }).DisposeWith(disposables);

        _account.User
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnUserChanged)
            .DisposeWith(disposables);

        _selection.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnGameChanged)
            .DisposeWith(disposables);

        _settings.LauncherChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => OnGameChanged(_selection.CurrentGame))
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
        var launcher = _settings.Launcher;
        var binding = GameDashboard.FindBinding(launcher, _user, appCode);
        if (!force &&
            string.Equals(_requestedAppCode, appCode, StringComparison.Ordinal) &&
            string.Equals(_requestedUserId, userId, StringComparison.Ordinal) &&
            _requestedPublisher == launcher.Publisher && _requestedBinding == binding)
        {
            return;
        }

        _requestedAppCode = appCode;
        _requestedUserId = userId;
        _requestedPublisher = launcher.Publisher;
        _requestedBinding = binding;
        CancelCharacterLoad();

        if (!IsSignedIn || string.IsNullOrWhiteSpace(appCode))
        {
            SetCharacterState(new CharacterLoadState.Idle());
            return;
        }

        if (CanChooseCharacter && binding is null)
        {
            SetCharacterState(new CharacterLoadState.Idle());
            return;
        }

        var generation = Interlocked.Increment(ref _characterGeneration);
        var load = new CancellationTokenSource();
        _characterLoad = load;
        SetCharacterState(new CharacterLoadState.Loading());
        _ = LoadCharacterAsync(game!, generation, binding, load.Token);
    }

    private async Task LoadCharacterAsync(
        Game game,
        int generation,
        GameRoleBinding? binding,
        CancellationToken cancellationToken)
    {
        CharacterLoadState state;
        try
        {
            var (character, requestFailed) = await CharacterLookup.LoadDefaultAsync(_content, game, cancellationToken,
                    GameDashboard.ForRequest(binding))
                .ConfigureAwait(false);
            state = character is not null
                ? new CharacterLoadState.Loaded(character)
                : requestFailed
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
