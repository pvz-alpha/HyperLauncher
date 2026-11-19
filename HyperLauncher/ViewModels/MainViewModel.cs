using System.Collections.ObjectModel;
using System.Diagnostics;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

/// <summary>
/// 窗口级状态入口，协调页面导航、账号入口和沉浸模式，不承载具体游戏业务。
/// </summary>
public class MainViewModel : ViewModelBase
{
    private readonly INavigationService _navigation;
    private readonly IDialogService _dialogs;
    private readonly ISettingsService _settings;
    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;

    private readonly ObservableAsPropertyHelper<AppPage> _currentPage;
    private readonly ObservableAsPropertyHelper<Game?> _currentGame;
    private readonly ObservableAsPropertyHelper<UserInfo?> _user;
    private readonly ObservableAsPropertyHelper<ChromeStrings> _strings;

    private bool _isImmersion;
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
        _selection = selection;

        _isImmersion = settings.Launcher.ImmersionMode;

        _currentPage = navigation.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(CurrentPage), navigation.CurrentPage);

        _currentGame = selection.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(CurrentGame), selection.CurrentGame);

        _user = account.User
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(User));

        _strings = localization.LanguageChanged
            .Select(_ => ChromeStrings.From(localization))
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(Strings), ChromeStrings.From(localization));

        ShowAccount = ReactiveCommand.Create(() =>
            _dialogs.Show(User is null ? AppDialog.Login : AppDialog.PersonalCenter));

        OpenTopUp = ReactiveCommand.CreateFromTask(async () =>
        {
            if (TopUpDestination is not { } destination) return;
            var link = await account.CreateBrowserSignInLinkAsync(destination, localization.Language).ConfigureAwait(true);
            SafeLink.Open(link);
        });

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
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(v => IsImmersion = v)
                .DisposeWith(disposables);

            _content.Content
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(ReplaceMediaLinks)
                .DisposeWith(disposables);

            Signal.Merge(
                    _content.Updates.Select(_ => RxVoid.Default),
                    selection.Current.Select(_ => RxVoid.Default),
                    navigation.Current.Select(_ => RxVoid.Default))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(HasTopUp)))
                .DisposeWith(disposables);

            Signal.Merge(
                    ShowAccount.ThrownExceptions,
                    OpenTopUp.ThrownExceptions,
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
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<RxVoid, RxVoid> ShowAccount { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenTopUp { get; }

    public bool HasTopUp => TopUpDestination is not null;

    public ReactiveCommand<RxVoid, RxVoid> ShowMessageCenter { get; }

    public ReactiveCommand<RxVoid, RxVoid> ShowSettings { get; }

    public ReactiveCommand<RxVoid, RxVoid> ToggleAllGames { get; }

    public ReactiveCommand<RxVoid, RxVoid> ToggleImmersion { get; }

    public ReactiveCommand<string?, RxVoid> OpenLink { get; }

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

    private Uri? TopUpDestination
    {
        get
        {
            var update = _content.CurrentUpdate;
            if (_navigation.CurrentPage != AppPage.GameHome
                || _selection.CurrentGame?.AppCode != update.AppCode
                || !SafeLink.TryParse(update.Content?.UrlConfig?.PaymentUrl, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || uri.IdnHost != "user.hypergryph.com"
                || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            {
                return null;
            }

            return uri;
        }
    }
}

/// <summary>窗口标题栏需要随语言切换刷新的文本快照。</summary>
public sealed record ChromeStrings(
    string SignIn,
    string TopUp,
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
        l["header.topup_center"],
        l["header.message_center"],
        l["header.settings"],
        l["header.immersion_enter"],
        l["header.immersion_exit"],
        l["header.minimize"],
        l["header.maximize"],
        l["header.restore"],
        l["header.close"]);
}

/// <summary>右侧媒体栏的单个外部链接及其本地缓存缩略图状态。</summary>
public sealed class MediaLink : ReactiveObject
{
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
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public static MediaLink From(SidebarItem item) => new(item);
}
