using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record BoundCharacter(string Nickname, string Uid, string Server)
{
    public static BoundCharacter From(GameAccount account) => new(
        string.IsNullOrWhiteSpace(account.Nickname) ? account.Uid ?? "" : account.Nickname,
        account.Uid ?? "",
        account.ServerName ?? "");

    public bool HasServer => !string.IsNullOrEmpty(Server);
}

public sealed class PersonalCenterViewModel : DialogViewModelBase
{
    private readonly IAccountService _account;
    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;

    private UserInfo? _user;
    private bool _loadingCharacters;

    public PersonalCenterViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IAccountService account,
        IContentService content,
        IGameSelectionService selection,
        IToastService toasts,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _account = account;
        _content = content;
        _selection = selection;
        _toasts = toasts;
        _platform = platform;
        _user = account.CurrentUser;

        CopyUid = ReactiveCommand.CreateFromTask(CopyUidAsync);
        SignOut = ReactiveCommand.CreateFromTask(SignOutAsync);
        SignIn = ReactiveCommand.Create(() => Dialogs.Show(AppDialog.Login));
        OpenAccountCentre = ReactiveCommand.Create(() => _platform.OpenUrl(AccountCentreUri));
    }

    public PersonalCenterViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IToastService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["header.userCenter"];

    public bool IsSignedIn => _user?.IsSignedIn == true;

    public bool IsSignedOut => !IsSignedIn;

    public string Nickname =>
        string.IsNullOrWhiteSpace(_user?.NickName) ? S["header.login"] : _user!.NickName!;

    public string Monogram
    {
        get
        {
            var source = _user?.NickName;
            if (string.IsNullOrWhiteSpace(source)) source = _user?.UserId;
            return string.IsNullOrWhiteSpace(source) ? "?" : source[..1].ToUpperInvariant();
        }
    }

    public string UidLabel => S["dashboard.uid_label"];

    public string Uid => string.IsNullOrEmpty(_user?.UserId) ? "—" : _user!.UserId;

    public string ContactLabel => S["personal.contact"];

    public string Contact
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_user?.Phone)) return _user!.Phone!;
            if (!string.IsNullOrWhiteSpace(_user?.Email)) return _user!.Email!;
            return "—";
        }
    }

    public string CopyLabel => S["web.copied"];

    public string CharactersHeader => S["dashboard.character_binding"];

    public string NoCharactersText => S["dashboard.no_character_found_notice"];

    public string SignedOutText => S["dashboard.view_more_after_binding_character"];

    public string SignInLabel => S["header.login"];

    public string SignOutLabel => S["header.logout"];

    public string AccountCentreLabel => S["header.userCenter"];

    public ObservableCollection<BoundCharacter> Characters { get; } = [];

    public bool HasCharacters => Characters.Count > 0;

    public bool IsLoadingCharacters
    {
        get => _loadingCharacters;
        private set => this.RaiseAndSetIfChanged(ref _loadingCharacters, value);
    }

    public Uri AccountCentreUri { get; } = new("https://user.hypergryph.com/");

    public ReactiveCommand<Unit, Unit> CopyUid { get; }

    public ReactiveCommand<Unit, Unit> SignOut { get; }

    public ReactiveCommand<Unit, Unit> SignIn { get; }

    public ReactiveCommand<Unit, Unit> OpenAccountCentre { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        CopyUid.ThrownExceptions,
        SignOut.ThrownExceptions,
        SignIn.ThrownExceptions,
        OpenAccountCentre.ThrownExceptions,
    ];

    protected override void OnActivated(ActivationDisposable disposables)
    {
        _account.User
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(OnUserChanged)
            .DisposeWith(disposables);
    }

    private void OnUserChanged(UserInfo? user)
    {
        _user = user;
        this.RaisePropertyChanged(string.Empty);
        LoadCharacters();
    }

    private void LoadCharacters()
    {
        Characters.Clear();
        this.RaisePropertyChanged(nameof(HasCharacters));

        var appCode = _selection.CurrentGame?.AppCode;
        if (!IsSignedIn || string.IsNullOrEmpty(appCode)) return;

        IsLoadingCharacters = true;

        Observable.FromAsync(ct => _content.LoadGameAccountsAsync(appCode, ct))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(
                accounts =>
                {
                    foreach (var account in accounts) Characters.Add(BoundCharacter.From(account));
                    IsLoadingCharacters = false;
                    this.RaisePropertyChanged(nameof(HasCharacters));
                },
                _ =>
                {
                    IsLoadingCharacters = false;
                    this.RaisePropertyChanged(nameof(HasCharacters));
                });
    }

    private async Task CopyUidAsync()
    {
        if (string.IsNullOrEmpty(_user?.UserId)) return;

        await _platform.CopyToClipboardAsync(_user.UserId).ConfigureAwait(true);
        _toasts.Show(Tr("web.copied"), ToastKind.Success);
    }

    private async Task SignOutAsync()
    {
        await _account.SignOutAsync().ConfigureAwait(true);
        RequestClose();
    }
}
