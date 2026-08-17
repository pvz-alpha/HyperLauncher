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

public sealed class SingleEntViewModel : DialogViewModelBase
{
    private readonly IContentService _content;
    private readonly IAccountService _account;
    private readonly IDialogPlatform _platform;

    private SingleEnt? _entry;
    private bool _signedIn;

    public SingleEntViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IContentService content,
        IAccountService account,
        IDialogPlatform platform,
        SingleEnt? entry = null)
        : base(dialogs, localization)
    {
        _content = content;
        _account = account;
        _platform = platform;
        _entry = entry ?? content.CurrentContent?.SingleEnt?.SingleEnt;
        _signedIn = account.CurrentUser?.IsSignedIn == true;

        Open = ReactiveCommand.Create(OpenDestination);
        SignIn = ReactiveCommand.Create(() => Dialogs.Show(AppDialog.Login));
    }

    public SingleEntViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IAccountService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["singleEnt.title"];

    public bool HasContent => _entry?.HasContent == true;

    public bool IsEmpty => !HasContent;

    public string EmptyText => S["singleEnt.empty"];

    public string DestinationLabel => S["singleEnt.destination"];

    public string Destination => string.IsNullOrWhiteSpace(_entry?.JumpUrl) ? "—" : _entry!.JumpUrl!;

    public string ArtworkLabel => S["singleEnt.artwork"];

    public string ArtworkUrl => string.IsNullOrWhiteSpace(_entry?.VersionUrl) ? "—" : _entry!.VersionUrl!;

    public bool RequiresSignIn => _entry?.NeedToken == true;

    public bool IsBlockedBySignIn => RequiresSignIn && !_signedIn;

    public string SignInRequiredText => S["singleEnt.sign_in_required"];

    public string SignInLabel => S["header.login"];

    public string OpenLabel => S["gamesetting.endfield.enter"];

    public bool CanOpen =>
        HasContent && !IsBlockedBySignIn && Uri.TryCreate(_entry?.JumpUrl, UriKind.Absolute, out _);

    public ReactiveCommand<Unit, Unit> Open { get; }

    public ReactiveCommand<Unit, Unit> SignIn { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        Open.ThrownExceptions,
        SignIn.ThrownExceptions,
    ];

    protected override void OnActivated(ActivationDisposable disposables)
    {
        _content.Content
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(content =>
            {
                _entry = content?.SingleEnt?.SingleEnt ?? _entry;
                this.RaisePropertyChanged(string.Empty);
            })
            .DisposeWith(disposables);

        _account.User
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(user =>
            {
                _signedIn = user?.IsSignedIn == true;
                this.RaisePropertyChanged(string.Empty);
            })
            .DisposeWith(disposables);
    }

    private void OpenDestination()
    {
        if (!Uri.TryCreate(_entry?.JumpUrl, UriKind.Absolute, out var uri)) return;

        _platform.OpenUrl(uri);
        RequestClose();
    }
}
