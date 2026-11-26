using System.Collections.ObjectModel;
using System.Diagnostics;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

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
    private readonly IMicrocodeService _microcode;
    private readonly ILocalizationService _localization;

    private readonly ObservableAsPropertyHelper<AppPage> _currentPage;
    private readonly ObservableAsPropertyHelper<Game?> _currentGame;
    private readonly ObservableAsPropertyHelper<ChromeStrings> _strings;
    private readonly ObservableAsPropertyHelper<bool> _useMotion;

    private bool _isImmersion;
    private bool _openedFirstMicrocodeNotice;
    public MainViewModel(
        INavigationService navigation,
        IDialogService dialogs,
        ISettingsService settings,
        ILocalizationService localization,
        IGameSelectionService selection,
        IAccountService account,
        IContentService content,
        IMicrocodeService microcode,
        BootstrapContext bootstrap)
    {
        _navigation = navigation;
        _dialogs = dialogs;
        _settings = settings;
        _content = content;
        _selection = selection;
        _microcode = microcode;
        _localization = localization;
        ShowAccountEntry = bootstrap.Channel == LauncherChannel.Official;

        _isImmersion = settings.Launcher.ImmersionMode;
        _useMotion = settings.LauncherChanged
            .Select(static launcher => !Motion.IsReduced(launcher.ReduceMotion))
            .DistinctUntilChanged()
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(UseMotion), !Motion.IsReduced(settings.Launcher.ReduceMotion));

        _currentPage = navigation.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(CurrentPage), navigation.CurrentPage);

        _currentGame = selection.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(CurrentGame), selection.CurrentGame);

        var initialStrings = ChromeStrings.From(localization);
        var chromeStrings = localization.LanguageChanged
            .Select(_ => ChromeStrings.From(localization));
        _strings = chromeStrings
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(Strings), initialStrings);
        AccountCaption = initialStrings.SignIn;

        ShowAccount = ReactiveCommand.Create(() =>
        {
            if (account.CurrentUser?.IsSignedIn == true)
            {
                IsMicrocodeNoticeOpen = false;
                IsAccountMenuOpen = !IsAccountMenuOpen;
            }
            else _dialogs.Show(new DialogRequest.Login());
        });

        OpenAccountCentre = ReactiveCommand.CreateFromTask(async () =>
        {
            IsAccountMenuOpen = false;
            var publisher = settings.Launcher.Publisher;
            var user = account.CurrentUser;
            if (user?.IsSignedIn != true) return;
            var link = await account.CreateBrowserSignInLinkAsync(ContentLinkService.AccountCentreUri(publisher), localization.Language);
            if (settings.Launcher.Publisher == publisher && account.CurrentUser?.Token == user.Token) SafeLink.Open(link);
        });

        ShowGameRoles = ReactiveCommand.Create(() =>
        {
            IsAccountMenuOpen = false;
            if (account.CurrentUser?.IsSignedIn == true) _dialogs.Show(new DialogRequest.PersonalCenter());
        });

        SignOut = ReactiveCommand.CreateFromTask(async () =>
        {
            IsAccountMenuOpen = false;
            await account.SignOutAsync();
        });

        OpenTopUp = ReactiveCommand.CreateFromTask(async () =>
        {
            if (TopUpDestination is not { } destination) return;
            var link = await account.CreateBrowserSignInLinkAsync(destination, localization.Language).ConfigureAwait(true);
            SafeLink.Open(link);
        });

        ShowMessageCenter = ReactiveCommand.Create(() =>
        {
            IsAccountMenuOpen = false;
            if (HasMicrocodeNotice) IsMicrocodeNoticeOpen = !IsMicrocodeNoticeOpen;
        });

        OpenHardwareAdvisory = ReactiveCommand.Create(() => { SafeLink.Open(_microcode.AdvisoryUri); });

        ShowSettings = ReactiveCommand.Create(() => _dialogs.Show(new DialogRequest.LauncherSettings()));

        ToggleAllGames = ReactiveCommand.Create(() => _navigation.NavigateTo(
            _navigation.CurrentPage == AppPage.AllGames ? AppPage.GameHome : AppPage.AllGames));

        ToggleImmersion = ReactiveCommand.Create(() => { IsImmersion = !IsImmersion; });

        OpenLink = ReactiveCommand.Create<string?>(LaunchBrowser);

        this.WhenActivated(disposables =>
        {
            if (ShowAccountEntry)
            {
                Signal.Merge(account.User.Select(_ => RxVoid.Default),
                        settings.LauncherChanged.Select(static value => value.Publisher).DistinctUntilChanged().Select(_ => RxVoid.Default),
                        navigation.Current.Select(_ => RxVoid.Default))
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(_ => IsAccountMenuOpen = false)
                    .DisposeWith(disposables);

                Signal.Merge(
                        account.User.Select(_ => RxVoid.Default),
                        selection.Current.Select(_ => RxVoid.Default),
                        settings.LauncherChanged.Select(_ => RxVoid.Default))
                    .StartWith(RxVoid.Default)
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Select(_ => ReadAccountContext())
                    .DistinctUntilChangedBy(context =>
                        (context.Game?.AppCode, context.User?.UserId, context.User?.Token, context.Publisher, context.Role))
                    .Select(context =>
                        (context.Publisher == LauncherRegion.Global ? Signal.Emit(context.Role?.Uid)
                            : context.User is { IsSignedIn: true, Token.Length: > 0 } && context.Game is { } game
                            ? Signal.FromAsync(token => LoadAccountUidAsync(content, game, token)).StartWith((string?)null)
                            : Signal.Emit<string?>(null))
                        .Select(uid => (Context: context, Uid: uid)))
                    .SwitchTo()
                    .CombineLatest(chromeStrings.StartWith(ChromeStrings.From(localization)),
                        static (role, strings) => (role.Context, role.Uid, Strings: strings))
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(update =>
                    {
                        // 换游戏、发行方或会话后，已排入界面队列的旧角色也不能覆盖当前账号栏。
                        var current = ReadAccountContext();
                        if (update.Context.Publisher != current.Publisher ||
                            update.Context.Game?.AppCode != current.Game?.AppCode ||
                            update.Context.User?.UserId != current.User?.UserId ||
                            update.Context.User?.Token != current.User?.Token ||
                            update.Context.Role != current.Role)
                            return;

                        AccountCaption = current.User?.IsSignedIn == true
                            ? update.Uid ?? update.Strings.PersonalCenter
                            : update.Strings.SignIn;
                    })
                    .DisposeWith(disposables);
            }

            // 本次主页的切换覆盖偏好，到另一游戏或页面时重新采用设置值。
            Signal.Merge(
                    _settings.LauncherChanged.Select(s => s.ImmersionMode).DistinctUntilChanged(),
                    selection.Current.DistinctUntilChangedBy(game => game?.AppCode, StringComparer.Ordinal)
                        .Select(_ => _settings.Launcher.ImmersionMode),
                    navigation.Current.DistinctUntilChanged().Select(_ => _settings.Launcher.ImmersionMode))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(v => IsImmersion = v)
                .DisposeWith(disposables);

            _content.Content
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(ReplaceMediaLinks)
                .DisposeWith(disposables);

            selection.Current
                .CombineLatest(navigation.Current, static (game, page) =>
                    page == AppPage.GameHome && game?.Theme == GameTheme.Endfield)
                .DistinctUntilChanged()
                .Select(visible => visible
                    ? Signal.FromAsync(token => Task.Run(() => microcode.CheckAsync(token), token))
                    : Signal.Emit<MicrocodeInfo?>(null))
                .SwitchTo()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(ApplyMicrocodeNotice, static ex => Trace.WriteLine($"[header] microcode: {ex.GetType().Name}"))
                .DisposeWith(disposables);

            localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(HardwareNoticeRows)))
                .DisposeWith(disposables);

            selection.Current
                .Select(static game => game is null or { Show404Page: true })
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ =>
                {
                    if (navigation.CurrentPage != AppPage.AllGames) navigation.NavigateTo(AppPage.GameHome);
                })
                .DisposeWith(disposables);

            localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(NoGameContent)))
                .DisposeWith(disposables);

            Signal.Merge(
                    _content.Updates.Select(_ => RxVoid.Default),
                    selection.Current.Select(_ => RxVoid.Default),
                    navigation.Current.Select(_ => RxVoid.Default))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ =>
                {
                    this.RaisePropertyChanged(nameof(HasTopUp));
                    this.RaisePropertyChanged(nameof(HasAccountActions));
                })
                .DisposeWith(disposables);

            Signal.Merge(
                    ShowAccount.ThrownExceptions,
                    OpenAccountCentre.ThrownExceptions,
                    ShowGameRoles.ThrownExceptions,
                    SignOut.ThrownExceptions,
                    OpenTopUp.ThrownExceptions,
                    ShowMessageCenter.ThrownExceptions,
                    OpenHardwareAdvisory.ThrownExceptions,
                    ShowSettings.ThrownExceptions,
                    ToggleAllGames.ThrownExceptions,
                    ToggleImmersion.ThrownExceptions,
                    OpenLink.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[shell] command failed: {ex}"))
                .DisposeWith(disposables);
        });

        (Game? Game, UserInfo? User, LauncherRegion Publisher, GameRoleBinding? Role) ReadAccountContext()
        {
            var game = selection.CurrentGame;
            var user = account.CurrentUser;
            var launcher = settings.Launcher;
            return (game, user, launcher.Publisher, CharacterBindingService.FindBinding(launcher, user, game?.AppCode));
        }
    }

    public AppPage CurrentPage => _currentPage.Value;

    public string NoGameContent => _localization["404"];

    public Game? CurrentGame => _currentGame.Value;

    public ChromeStrings Strings => _strings.Value;

    public bool UseMotion => _useMotion.Value;

    public string AccountCaption
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccountTooltip));
        }
    }

    public string? AccountTooltip => IsAccountMenuOpen ? null : AccountCaption;

    public bool IsAccountMenuOpen
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccountTooltip));
        }
    }

    public ObservableCollection<MediaLink> MediaLinks { get; } = [];

    public bool IsImmersion
    {
        get => _isImmersion;
        private set => this.RaiseAndSetIfChanged(ref _isImmersion, value);
    }

    public bool IsWindowMaximized
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<RxVoid, RxVoid> ShowAccount { get; }
    public ReactiveCommand<RxVoid, RxVoid> OpenAccountCentre { get; }
    public ReactiveCommand<RxVoid, RxVoid> ShowGameRoles { get; }
    public ReactiveCommand<RxVoid, RxVoid> SignOut { get; }

    public bool ShowAccountEntry { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenTopUp { get; }

    public bool HasTopUp => TopUpDestination is not null;

    public bool HasAccountActions => ShowAccountEntry || HasTopUp;

    public ReactiveCommand<RxVoid, RxVoid> ShowMessageCenter { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenHardwareAdvisory { get; }

    public bool IsMicrocodeNoticeOpen
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool HasMicrocodeNotice => MicrocodeNotice is not null;

    private MicrocodeInfo? MicrocodeNotice { get; set; }

    public IEnumerable<HardwareNoticeRow> HardwareNoticeRows
    {
        get
        {
            if (MicrocodeNotice is not { } info) yield break;

            if (!string.IsNullOrWhiteSpace(info.CpuName))
                yield return new(_localization["microcode.cpu_name_label"], info.CpuName);
            if (!string.IsNullOrWhiteSpace(info.BaseboardName))
                yield return new(_localization["microcode.motherboard_name_label"], info.BaseboardName);
            if (!string.IsNullOrWhiteSpace(info.MicrocodeVersion))
                yield return new(_localization["microcode.current_microcode_version"], info.MicrocodeVersion);
            if (!string.IsNullOrWhiteSpace(info.BiosReleaseDate))
                yield return new(_localization["microcode.bios_release_date"], info.BiosReleaseDate);
        }
    }

    private void ApplyMicrocodeNotice(MicrocodeInfo? info)
    {
        if (_navigation.CurrentPage != AppPage.GameHome || _selection.CurrentGame?.Theme != GameTheme.Endfield)
            info = null;
        MicrocodeNotice = info;
        this.RaisePropertyChanged(nameof(HasMicrocodeNotice));
        this.RaisePropertyChanged(nameof(HardwareNoticeRows));
        if (info is null) IsMicrocodeNoticeOpen = false;
        else if (info.FirstCheck && !_openedFirstMicrocodeNotice &&
                 !_settings.Launcher.MicrocodeNoticeAcknowledged)
        {
            _openedFirstMicrocodeNotice = true;
            IsMicrocodeNoticeOpen = true;
        }
    }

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

    private static async Task<string?> LoadAccountUidAsync(
        IContentService content, Game game, CancellationToken cancellationToken)
    {
        try
        {
            var (character, _) = await CharacterLookup.LoadDefaultAsync(content, game, cancellationToken)
                .ConfigureAwait(false);
            return character?.Uid;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[header] character lookup failed ({ex.GetType().Name}).");
            return null;
        }
    }

    private Uri? TopUpDestination
    {
        get
        {
            var update = _content.CurrentUpdate;
            if (_navigation.CurrentPage != AppPage.GameHome
                || _selection.CurrentGame?.AppCode != update.AppCode
                || _settings.Launcher.Publisher != update.Publisher
                || !SafeLink.TryParse(update.Content?.UrlConfig?.PaymentUrl, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || uri.IdnHost != (update.Publisher == LauncherRegion.Global ? "user.gryphline.com" : "user.hypergryph.com")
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
    string PersonalCenter,
    string GameRoles,
    string SignOut,
    string TopUp,
    string MessageCenter,
    string Settings,
    string EnterImmersion,
    string ExitImmersion,
    string Minimize,
    string Maximize,
    string Restore,
    string Close,
    string HardwareAlert,
    string MicrocodeWarning,
    string MicrocodeSuggestion,
    string AdvisoryLeadIn,
    string AdvisoryLink,
    string AdvisoryTrailer)
{
    public static ChromeStrings From(ILocalizationService l) => new(
        l["header.login"],
        l["header.userCenter"],
        l["header.game_roles"],
        l["header.logout"],
        l["header.topup_center"],
        l["header.message_center"],
        l["header.settings"],
        l["header.immersion_enter"],
        l["header.immersion_exit"],
        l["header.minimize"],
        l["header.maximize"],
        l["header.restore"],
        l["header.close"],
        l["microcode.device_upgrade_alert"],
        l["microcode.intel_cpu_microcode_low_warn"],
        l["microcode.suggest_update_bios_microcode"],
        l["microcode.check_intel_doc_solution1"],
        l["microcode.check_intel_doc_solution2"],
        l["microcode.check_intel_doc_solution3"]);
}

public readonly record struct HardwareNoticeRow(string Label, string Value);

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
        "DISCORD" => "IconMediaDiscord",
        "DOUYIN" or "TIKTOK" => "IconMediaDouyin",
        "FACEBOOK" => "IconMediaFacebook",
        "SKLAND" or "SKLAND_GL" => "IconMediaSkland",
        "SKLANDTOOL" => "IconMediaSklandTool",
        "TAPTAP" => "IconMediaTaptap",
        "WECHAT" => "IconMediaWechat",
        "WEIBO" => "IconMediaWeibo",
        "X" => "IconMediaX",
        "XIAOHONGSHU" => "IconMediaXiaohongshu",
        "YOUTUBE" => "IconMediaYouTube",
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
