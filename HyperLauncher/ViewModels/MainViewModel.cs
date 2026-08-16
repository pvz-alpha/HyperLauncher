using System.Collections.ObjectModel;
using System.Diagnostics;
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

namespace HyperLauncher.ViewModels;

public class MainViewModel : ViewModelBase
{
    private readonly INavigationService _navigation;
    private readonly IDialogService _dialogs;
    private readonly ISettingsService _settings;
    private readonly IContentService _content;

    private readonly ObservableAsPropertyHelper<AppPage> _currentPage;
    private readonly ObservableAsPropertyHelper<Game?> _currentGame;
    private readonly ObservableAsPropertyHelper<UserInfo?> _user;
    private readonly ObservableAsPropertyHelper<ChromeStrings> _strings;

    private bool _isImmersion;
    private bool _isWindowMaximized;

    public MainViewModel()
        : this(
            Resolve<INavigationService>(),
            Resolve<IDialogService>(),
            Resolve<ISettingsService>(),
            Resolve<ILocalizationService>(),
            Resolve<IGameSelectionService>(),
            Resolve<IAccountService>(),
            Resolve<IContentService>())
    {
    }

    public MainViewModel(
        INavigationService navigation,
        IDialogService dialogs,
        ISettingsService settings,
        ILocalizationService localization,
        IGameSelectionService selection,
        IAccountService account,
        IContentService content)
    {
        _navigation = navigation;
        _dialogs = dialogs;
        _settings = settings;
        _content = content;

        _isImmersion = settings.Launcher.ImmersionMode;

        _currentPage = navigation.Current
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, nameof(CurrentPage), navigation.CurrentPage);

        _currentGame = selection.Current
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, nameof(CurrentGame), selection.CurrentGame);

        _user = account.User
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, nameof(User));

        _strings = localization.LanguageChanged
            .Select(_ => ChromeStrings.From(localization))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, nameof(Strings), ChromeStrings.From(localization));

        ShowAccount = ReactiveCommand.Create(() =>
            _dialogs.Show(User is null ? AppDialog.Login : AppDialog.PersonalCenter));

        ShowMessageCenter = ReactiveCommand.Create(() => _dialogs.Show(AppDialog.MessageCenter));

        ShowSettings = ReactiveCommand.Create(() => _dialogs.Show(AppDialog.LauncherSettings));

        ToggleAllGames = ReactiveCommand.Create(() => _navigation.NavigateTo(
            _navigation.CurrentPage == AppPage.AllGames ? AppPage.GameHome : AppPage.AllGames));

        ToggleImmersion = ReactiveCommand.CreateFromTask(async () =>
        {
            var next = !IsImmersion;
            IsImmersion = next;
            await _settings.UpdateLauncherAsync(s => s with { ImmersionMode = next })
                .ConfigureAwait(false);
        });

        OpenLink = ReactiveCommand.Create<string?>(LaunchBrowser);

        this.WhenActivated(disposables =>
        {

            _settings.LauncherChanged
                .Select(s => s.ImmersionMode)
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(v => IsImmersion = v)
                .DisposeWith(disposables);

            _content.Content
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(ReplaceMediaLinks)
                .DisposeWith(disposables);

            Observable.Merge(
                    ShowAccount.ThrownExceptions,
                    ShowMessageCenter.ThrownExceptions,
                    ShowSettings.ThrownExceptions,
                    ToggleAllGames.ThrownExceptions,
                    ToggleImmersion.ThrownExceptions,
                    OpenLink.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[shell] command failed: {ex}"))
                .DisposeWith(disposables);
        });
    }

    public AppPage CurrentPage => _currentPage.Value;

    public Game? CurrentGame => _currentGame.Value;

    public UserInfo? User => _user.Value;

    public ChromeStrings Strings => _strings.Value;

    public ObservableCollection<MediaLink> MediaLinks { get; } = [];

    public bool IsImmersion
    {
        get => _isImmersion;
        set => this.RaiseAndSetIfChanged(ref _isImmersion, value);
    }

    public bool IsWindowMaximized
    {
        get => _isWindowMaximized;
        set => this.RaiseAndSetIfChanged(ref _isWindowMaximized, value);
    }

    public ReactiveCommand<Unit, Unit> ShowAccount { get; }

    public ReactiveCommand<Unit, Unit> ShowMessageCenter { get; }

    public ReactiveCommand<Unit, Unit> ShowSettings { get; }

    public ReactiveCommand<Unit, Unit> ToggleAllGames { get; }

    public ReactiveCommand<Unit, Unit> ToggleImmersion { get; }

    public ReactiveCommand<string?, Unit> OpenLink { get; }

    private void ReplaceMediaLinks(MainContent? content)
    {
        MediaLinks.Clear();
        if (content is null) return;

        foreach (var item in content.Sidebars)
        {
            if (string.IsNullOrWhiteSpace(item.Media)) continue;
            MediaLinks.Add(MediaLink.From(item));
        }
    }

    private static void LaunchBrowser(string? url) => SafeLink.Open(url);

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public sealed record ChromeStrings(
    string SignIn,
    string MessageCenter,
    string Settings,
    string EnterImmersion,
    string ExitImmersion,
    string Minimize,
    string Maximize,
    string Restore,
    string Close)
{
    public static ChromeStrings From(ILocalizationService l) => new(
        l["header.login"],
        l["header.message_center"],
        l["header.settings"],
        l["header.immersion_enter"],
        l["header.immersion_exit"],
        l["header.minimize"],
        l["header.maximize"],
        l["header.restore"],
        l["header.close"]);
}

public sealed class MediaLink : ReactiveObject
{
    private bool _isFlyoutOpen;

    private MediaLink(SidebarItem item)
    {
        Item = item;
        Media = item.Media?.Trim() ?? string.Empty;
        JumpUrl = item.JumpUrl;
    }

    public SidebarItem Item { get; }

    public string Media { get; }

    public string? JumpUrl { get; }

    public string Monogram => Media.Length <= 2 ? Media : Media[..2];

    public string? IconKey => Media.ToUpperInvariant() switch
    {
        "BILIBILI" => "IconMediaBilibili",
        "CS" or "CS_GL" => "IconMediaCs",
        "DOUYIN" or "TIKTOK" => "IconMediaDouyin",
        "SKLAND" or "SKLAND_GL" => "IconMediaSkland",
        "SKLANDTOOL" => "IconMediaSklandTool",
        "TAPTAP" => "IconMediaTaptap",
        "WECHAT" => "IconMediaWechat",
        "WEIBO" => "IconMediaWeibo",
        "XIAOHONGSHU" => "IconMediaXiaohongshu",
        _ => null,
    };

    public bool HasIcon => IconKey is not null;

    public bool HasFlyout =>
        !string.IsNullOrWhiteSpace(Item.Pic?.Url) || Item.SidebarLabelsOrEmpty.Count > 0;

    public bool IsFlyoutOpen
    {
        get => _isFlyoutOpen;
        set => this.RaiseAndSetIfChanged(ref _isFlyoutOpen, value);
    }

    public static MediaLink From(SidebarItem item) => new(item);
}
