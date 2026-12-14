using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Services.Shell;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace HyperLauncher.ViewModels.Home;

public sealed record HomeStrings(
    string DynamicWallpaper,
    string StaticWallpaper,
    string NoContent,
    string OpenHotspot,
    string OpenDashboard,
    string CloseDashboard)
{
    public static HomeStrings From(ILocalizationService localization) => new(
        localization["home.wallpaper_dynamic"],
        localization["home.wallpaper_static"],
        localization["home.no_content"],
        localization["home.hotspot_open"],
        localization["dashboard.open_character_dashboard"],
        localization["dashboard.close_character_dashboard"]);
}

/// <summary>
/// 主页单个热点的已解析素材与跳转信息；缺少素材时由布尔属性驱动相应部分隐藏。
/// </summary>
public sealed class HotspotContent
{
    public static readonly HotspotContent Empty = new();

    public string Title { get; init; } = string.Empty;

    public string VersionText { get; init; } = string.Empty;

    public IImage? Art { get; init; }

    public IImage? Button { get; init; }

    public IImage? ButtonHover { get; init; }

    public string? JumpUrl { get; init; }
    public bool NeedsToken { get; init; }

    public string CallToAction { get; init; } = string.Empty;

    public bool HasTitle => Title.Length > 0;

    public bool HasVersion => VersionText.Length > 0;

    public bool HasArt => Art is not null;

    public bool HasButtonArt => Button is not null;

    public bool HasButtonHover => ButtonHover is not null;

    public bool HasLink => !string.IsNullOrWhiteSpace(JumpUrl);

    public bool HasTextButton => HasLink && !HasButtonArt;
}

/// <summary>
/// 游戏主页的状态协调器，负责将当前游戏、远程内容、媒体缓存和用户设置汇总为可绑定的显示状态。
/// </summary>
public sealed class GameHomeViewModel : ViewModelBase, IDisposable
{
    private const double CompactWidth = 1024;

    private static readonly TimeSpan RemoteBackgroundBudget = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan VideoHandoffDuration = TimeSpan.FromMilliseconds(300);
    private static readonly Uri EndfieldBackground =
        new("avares://HyperLauncher/Assets/Games/endfield/background.webp");

    private static readonly Uri ArknightsBackground =
        new("avares://HyperLauncher/Assets/Games/arknights/background.webp");

    private static readonly Uri PopucomBackground =
        new("avares://HyperLauncher/Assets/Games/popucom/background.webp");

    // 设计器使用无参构造器，运行时构造器始终会覆盖这些占位值。
    private readonly IContentService _content = null!;
    private readonly MediaFileCache _mediaCache = null!;
    private readonly IGameRegistry _registry = null!;
    private readonly ISettingsService _settings = null!;
    private readonly IGameSelectionService _selection = null!;
    private readonly ILocalizationService _localization = null!;
    private readonly ITelemetry _telemetry = null!;
    private readonly ContentLinkService _links = null!;

    private readonly MultipleDisposable _lifetime = [];
    private readonly HashSet<string> _openDashboards = [with(StringComparer.Ordinal)];

    private string _appCode = string.Empty;
    private string? _videoRemoteSource;
    private string? _videoCachedSource;
    private string? _availableVideoSource;
    private IDisposable? _pendingVideoCommit;
    private long _videoHandoffUntil;
    private int _videoCacheEpoch;
    private CancellationTokenSource? _videoCacheLoad;
    private CancellationTokenSource? _videoMemoryLoad;
    private int _artworkGeneration;
    private bool _contentHasVideo;

    /// <summary>选择目标游戏后、清空旧内容前触发，视图据此关闭浮窗并设置入场起点。</summary>
    public event EventHandler? PresentationChanging;

    /// <summary>目标游戏身份已切换后触发，不等待网络内容以保持切换响应。</summary>
    public event EventHandler? PresentationPrepared;

    [DesignOnly(true)]
    public GameHomeViewModel()
    {
    }

    public GameHomeViewModel(
        IContentService content,
        MediaFileCache mediaCache,
        IGameSelectionService selection,
        IGameRegistry registry,
        ISettingsService settings,
        ILocalizationService localization,
        IAccountService account,
        IToastService toasts,
        ITelemetry telemetry,
        PrimaryActionViewModel action,
        ContentLinkService links,
        INavigationService navigation,
        BannerCarouselViewModel banners,
        CharacterBindingService roleBindings)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(mediaCache);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);

        _content = content;
        _mediaCache = mediaCache;
        _registry = registry;
        _settings = settings;
        _selection = selection;
        _localization = localization;
        _telemetry = telemetry;
        _links = links;
        _mediaCache.Clearing += OnMediaCacheClearing;

        Strings = HomeStrings.From(localization);
        IsDynamicBackgroundEnabled = settings.Launcher.DynamicBackgroundEnabled;
        IsDynamicWallpaper = settings.Launcher.DynamicWallpaper;
        IsMotionReduced = Motion.IsReduced(settings.Launcher.ReduceMotion);

        Dashboard = new DashboardViewModel(account, content, selection, localization, toasts, settings, roleBindings);
        Survey = new SurveyViewModel(content, settings, account, links);
        Action = action;

        UseDynamicWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: true));
        UseStaticWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: false));
        OpenLink = ReactiveCommand.CreateFromTask<MediaLink?>(async (link, cancellationToken) =>
        {
            if (link is not null)
                _ = await TryOpenLinkAsync(link.JumpUrl, link.Item.NeedToken == true, "media", cancellationToken)
                    .ConfigureAwait(true);
        });
        OpenHotspot = ReactiveCommand.CreateFromTask(async cancellationToken =>
        {
            await TryOpenHotspotAsync(cancellationToken).ConfigureAwait(true);
        });
        ToggleDashboard = ReactiveCommand.Create(() =>
        {
            if (!Dashboard.IsAvailable || _appCode.Length == 0) return;

            TrySetDashboardOpen(_appCode, !IsDashboardOpen);
        });

        Signal.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => Dashboard.PropertyChanged += handler,
                handler => Dashboard.PropertyChanged -= handler)
            .Where(change => change.EventArgs.PropertyName == nameof(DashboardViewModel.IsAvailable))
            .Select(_ => Dashboard.IsAvailable)
            .StartWith(Dashboard.IsAvailable)
            .DistinctUntilChanged()
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ =>
            {
                RaiseRailVisibility();
                this.RaisePropertyChanged(nameof(IsDashboardPanelVisible));
                this.RaisePropertyChanged(nameof(FooterMargin));
            })
            .DisposeWith(_lifetime);

        Survey.WhenAnyValue(survey => survey.IsVisible)
            .Subscribe(_ => RaiseRailVisibility())
            .DisposeWith(_lifetime);

        banners.WhenAnyValue(static carousel => carousel.HasSlides)
            .Subscribe(visible => HasBanners = visible)
            .DisposeWith(_lifetime);

        Signal.Merge(
                UseDynamicWallpaper.ThrownExceptions,
                UseStaticWallpaper.ThrownExceptions,
                OpenLink.ThrownExceptions,
                OpenHotspot.ThrownExceptions,
                ToggleDashboard.ThrownExceptions)
            .Subscribe(static ex => Trace.WriteLine($"[home] command failed: {ex}"))
            .DisposeWith(_lifetime);

        this.WhenActivated(disposables =>
        {
            Game? requestedGame = null;
            var requestedAppCode = string.Empty;
            var requestedLanguage = string.Empty;
            var requestedPublisher = _settings.Launcher.Publisher;
            var presentation = new StateSignal<(Game? Game, MainContent? Content)>((null, null));
            presentation.DisposeWith(disposables);
            new ActionDisposable(() =>
            {
                Interlocked.Increment(ref _artworkGeneration);
                Survey.SetContext("", null, null);
            })
                .DisposeWith(disposables);

            Action.Activator.Activate();
            new ActionDisposable(() => Action.Activator.Deactivate()).DisposeWith(disposables);

            // 看板入口本身依赖 IsAvailable，而展开面板又依赖入口状态；让看板随主页激活，
            // 避免初始收起时因视觉树未激活而永远无法探测当前游戏。
            Dashboard.Activator.Activate();
            new ActionDisposable(() => Dashboard.Activator.Deactivate()).DisposeWith(disposables);

            presentation
                .CombineLatest(account.User, navigation.Current, static (current, user, page) => (current, user, page))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(state =>
                {
                    var appCode = state.page == AppPage.GameHome ? state.current.Game?.AppCode ?? "" : "";
                    Survey.SetContext(appCode, state.current.Content?.UrlConfig?.SurveyUrl, state.user);
                })
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Strings = HomeStrings.From(_localization))
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(launcher =>
                {
                    IsDynamicBackgroundEnabled = launcher.DynamicBackgroundEnabled;
                    IsDynamicWallpaper = launcher.DynamicWallpaper;
                    IsMotionReduced = Motion.IsReduced(launcher.ReduceMotion);
                })
                .DisposeWith(disposables);

            presentation
                .ObserveOn(AvaloniaScheduler.Instance)
                .Do(context => ApplyContent(context.Game, context.Content))
                .Select(context => Signal.FromAsync(async token =>
                {
                    await LoadArtworkAsync(context.Game, context.Content, token);
                    return RxVoid.Default;
                }))
                .SwitchTo()
                .Subscribe(static _ => { }, static ex => Trace.WriteLine($"[home] artwork: {ex}"))
                .DisposeWith(disposables);

            _content.Updates
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(update =>
                {
                    if (string.Equals(update.AppCode, requestedAppCode, StringComparison.Ordinal) &&
                        string.Equals(update.Language, requestedLanguage, StringComparison.Ordinal) &&
                        update.Publisher == requestedPublisher && update.Publisher == _settings.Launcher.Publisher &&
                        update == _content.CurrentUpdate &&
                        !ReferenceEquals(presentation.Value.Content, update.Content))
                    {
                        presentation.OnNext((requestedGame, update.Content));
                    }
                })
                .DisposeWith(disposables);

            var publishers = _settings.LauncherChanged.Select(static value => value.Publisher).DistinctUntilChanged();
            selection.Current
                .CombineLatest(_localization.LanguageChanged, publishers, static (game, language, publisher) =>
                    (Game: game, Language: language.ToLowerInvariant(), Publisher: publisher))
                .DistinctUntilChangedBy(static request => (request.Game?.AppCode, request.Language, request.Publisher))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(request =>
                {
                    if (request.Publisher != _settings.Launcher.Publisher) return Signal.Empty<MainContent?>();
                    var appCode = request.Game?.AppCode ?? string.Empty;
                    var gameChanged = requestedAppCode != appCode || requestedPublisher != request.Publisher;
                    requestedGame = request.Game;
                    requestedAppCode = appCode;
                    requestedLanguage = request.Language;
                    requestedPublisher = request.Publisher;
                    if (gameChanged)
                    {
                        // 选择变化时先切换身份，网络读取与控件入场并行。
                        PresentationChanging?.Invoke(this, EventArgs.Empty);
                        PrepareGameSelection(request.Game);
                    }
                    presentation.OnNext((request.Game, null));
                    if (gameChanged) PresentationPrepared?.Invoke(this, EventArgs.Empty);

                    return Signal.FromAsync(token => _content.LoadAsync(appCode, request.Language, token));
                })
                .SwitchTo()
                .Subscribe(
                    static _ => { },
                    static ex => Trace.WriteLine($"[home] content: {ex}"))
                .DisposeWith(disposables);

            _telemetry.Event(
                "launcher_page_exposure",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["type"] = "game_mainpage",
                    ["appcode"] = _appCode,
                });
        });
    }

    public HomeStrings Strings
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(DashboardToggleLabel));
            this.RaisePropertyChanged(nameof(SurveyLabel));
        }
    } = null!;

    public IImage? Background
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>静态壁纸下的热点，对应接口 <c>single_ent</c>。</summary>
    public HotspotContent StaticHotspot
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = HotspotContent.Empty;

    /// <summary>动态壁纸下的热点，对应接口 <c>video_single_ent</c>；为空时动态壁纸下不显示热点。</summary>
    public HotspotContent VideoHotspot
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = HotspotContent.Empty;

    /// <summary>
    /// 与官方 1.7.3 一致：仅在内容含视频、全局动态背景启用、主窗处于显示状态且用户选择动态壁纸时激活动态热点层，
    /// 不等待视频实际出帧，避免视频暂缓提交期间先闪出静态热点。
    /// </summary>
    public bool IsVideoHotspotActive =>
        _contentHasVideo && IsDynamicBackgroundEnabled && IsDynamicWallpaper && IsMainWindowShown;

    public bool IsStaticHotspotActive => !IsVideoHotspotActive;

    private HotspotContent ActiveHotspot => IsVideoHotspotActive ? VideoHotspot : StaticHotspot;

    internal async Task<bool?> TryOpenHotspotAsync(CancellationToken cancellationToken = default)
    {
        var update = _content.CurrentUpdate;
        var settings = _settings.Launcher;
        if (_selection.CurrentGame is not { Show404Page: not true } game || game.AppCode != _appCode ||
            update.AppCode != _appCode || update.Publisher != settings.Publisher ||
            !string.Equals(update.Language, _localization.Language, StringComparison.OrdinalIgnoreCase) ||
            update.Content is not { } content)
            return null;

        var videoLayer = IsVideoHotspotActive;
        var current = videoLayer ? content.SingleEnt?.VideoSingleEnt : content.SingleEnt?.SingleEnt;
        var hotspot = ActiveHotspot;
        // 内容更新后，先确认已显示的热点属于同一份数据与当前壁纸层。
        if (videoLayer != (content.Images.BackgroundVideo is not null &&
                           settings.DynamicBackgroundEnabled &&
                           settings.DynamicWallpaper &&
                           IsMainWindowShown) ||
            current is not { HasContent: true, JumpUrl: { } url } ||
            !SafeLink.IsAllowed(url) || hotspot.JumpUrl != url || hotspot.NeedsToken != (current.NeedToken == true))
            return null;

        return await TryOpenLinkAsync(url, hotspot.NeedsToken, "single_ent", cancellationToken).ConfigureAwait(false);
    }

    private bool ContentHasVideo
    {
        get => _contentHasVideo;
        set
        {
            if (_contentHasVideo == value) return;
            _contentHasVideo = value;
            RaiseHotspotLayerChanged();
        }
    }

    private void RaiseHotspotLayerChanged()
    {
        this.RaisePropertyChanged(nameof(IsVideoHotspotActive));
        this.RaisePropertyChanged(nameof(IsStaticHotspotActive));
    }

    public ObservableCollection<MediaLink> MediaLinks { get; } = [];

    public bool HasMediaLinks
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseRailVisibility();
        }
    }

    public bool IsMediaRailVisible => HasMediaLinks || Dashboard.IsAvailable || Survey.IsVisible;

    public bool ShowDashboardSeparator => HasMediaLinks && (Dashboard.IsAvailable || Survey.IsVisible);

    public string SurveyLabel => _localization["sidebar.survey"];

    private void RaiseRailVisibility()
    {
        this.RaisePropertyChanged(nameof(IsMediaRailVisible));
        this.RaisePropertyChanged(nameof(ShowDashboardSeparator));
    }

    public bool IsDashboardOpen
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsDashboardPanelVisible));
            this.RaisePropertyChanged(nameof(DashboardToggleLabel));
            this.RaisePropertyChanged(nameof(FooterMargin));
        }
    }

    public bool IsDashboardPanelVisible => Dashboard.IsAvailable && IsDashboardOpen;

    internal bool TrySetDashboardOpen(string appCode, bool open)
    {
        if (open)
        {
            if (_appCode != appCode || !Dashboard.IsAvailableFor(appCode)) return false;
            _openDashboards.Add(appCode);
        }
        else
        {
            _openDashboards.Remove(appCode);
        }
        if (_appCode == appCode) IsDashboardOpen = open;
        return true;
    }

    public void CloseDashboard() => TrySetDashboardOpen(_appCode, open: false);

    public Task RefreshContentAsync(bool refreshSurvey) =>
        Task.WhenAll(
            _content.RefreshAsync(_appCode, _localization.Language),
            refreshSurvey ? Survey.RefreshAsync() : Task.CompletedTask);

    public string DashboardToggleLabel =>
        IsDashboardOpen ? Strings.CloseDashboard : Strings.OpenDashboard;

    public Thickness FooterMargin => new(0, 0, 0, IsDashboardPanelVisible ? 52 : 0);

    public TimeSpan DashboardSlideDuration => IsMotionReduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(300);

    public DashboardViewModel Dashboard { get; } = null!;

    public SurveyViewModel Survey { get; } = null!;

    public PrimaryActionViewModel Action { get; } = null!;

    public bool HasVideo
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowWallpaperControls));
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
        }
    }

    public bool ShowWallpaperControls => HasVideo && IsDynamicBackgroundEnabled;

    public bool ShowDynamicWallpaper =>
        HasVideo && IsDynamicBackgroundEnabled && IsDynamicWallpaper && IsMainWindowShown;

    public string? BackgroundVideoSource => ShowDynamicWallpaper ? _availableVideoSource : null;

    public VideoMemorySource? BackgroundVideoMemory
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsDynamicBackgroundEnabled
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!ShowDynamicWallpaper) ReleaseVideoMemory();
            if (value) EnsureVideoCached();
            else CancelVideoCacheLoad();
            this.RaisePropertyChanged(nameof(ShowWallpaperControls));
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
            RaiseHotspotLayerChanged();
        }
    } = true;

    public bool IsDynamicWallpaper
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!ShowDynamicWallpaper) ReleaseVideoMemory();
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
            RaiseHotspotLayerChanged();
        }
    }

    /// <summary>主窗口是否处于显示态（非最小化且未隐藏至托盘），控制动态背景播放与解码释放。</summary>
    public bool IsMainWindowShown
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!ShowDynamicWallpaper) ReleaseVideoMemory();
            if (value && HasVideo && IsDynamicBackgroundEnabled) EnsureVideoCached();
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
            RaiseHotspotLayerChanged();
        }
    } = true;

    public bool IsMotionReduced
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(DashboardSlideDuration));
        }
    }

    public bool HasBanners
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseFooterChanged();
        }
    }

    public bool HasNotices
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseFooterChanged();
        }
    }

    public bool ShowBanners => HasBanners && !IsCompact;

    public bool HasFooterContent => HasBanners || HasNotices;

    public bool ShowEmptyFooterNote => !HasFooterContent;

    public bool IsCompact
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowBanners));
        }
    }

    public double DisplayWidth
    {
        get;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;

            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            IsCompact = value < CompactWidth;
        }
    } = 1168;

    public ReactiveCommand<RxVoid, RxVoid> UseDynamicWallpaper { get; } = null!;

    public ReactiveCommand<RxVoid, RxVoid> UseStaticWallpaper { get; } = null!;

    public ReactiveCommand<MediaLink?, RxVoid> OpenLink { get; } = null!;

    public ReactiveCommand<RxVoid, RxVoid> OpenHotspot { get; } = null!;

    public ReactiveCommand<RxVoid, RxVoid> ToggleDashboard { get; } = null!;

    public bool TryUseCachedVideoAtLoopBoundary()
    {
        var cached = Volatile.Read(ref _videoCachedSource);
        if (string.IsNullOrWhiteSpace(cached)) return false;

        if (!File.Exists(cached))
        {
            Interlocked.CompareExchange(ref _videoCachedSource, null, cached);
            if (string.Equals(cached, _availableVideoSource, StringComparison.Ordinal))
            {
                SetAvailableVideoSource(_videoRemoteSource);
                return true;
            }

            return false;
        }

        if (string.Equals(cached, _availableVideoSource, StringComparison.Ordinal)) return false;

        SetAvailableVideoSource(cached);
        return true;
    }

    public bool TryRecoverFromCachedVideoFailure(string? failedSource)
    {
        var cached = Volatile.Read(ref _videoCachedSource);
        if (string.IsNullOrWhiteSpace(cached) ||
            !string.Equals(cached, failedSource, StringComparison.Ordinal) ||
            Interlocked.CompareExchange(ref _videoCachedSource, null, cached) != cached)
        {
            return false;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(_videoRemoteSource))
                _mediaCache.Discard(_videoRemoteSource, MediaCacheKind.Video);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[video-cache] discard failed ({ex.GetType().Name}).");
        }

        if (string.Equals(cached, _availableVideoSource, StringComparison.Ordinal))
            SetAvailableVideoSource(_videoRemoteSource);
        return true;
    }

    public void Dispose()
    {
        _mediaCache.Clearing -= OnMediaCacheClearing;
        CancelVideoCacheLoad();
        ReleaseVideoMemory();
        _pendingVideoCommit?.Dispose();
        _pendingVideoCommit = null;
        _lifetime.Dispose();
        Dashboard.Dispose();
        Survey.Dispose();

        UseDynamicWallpaper.Dispose();
        UseStaticWallpaper.Dispose();
        OpenLink.Dispose();
        OpenHotspot.Dispose();
        ToggleDashboard.Dispose();
    }

    private void ApplyContent(Game? game, MainContent? content)
    {
        var appCode = game?.AppCode ?? string.Empty;
        _appCode = appCode;

        var images = content?.Images ?? LauncherImageSet.Empty;
        ContentHasVideo = images.BackgroundVideo is not null;
        HasNotices = HasAnnouncements(content);

        ReplaceMediaLinks(content);
    }

    private void PrepareGameSelection(Game? game)
    {
        Interlocked.Increment(ref _artworkGeneration);
        _pendingVideoCommit?.Dispose();
        _pendingVideoCommit = null;
        if (ShowDynamicWallpaper && !string.IsNullOrWhiteSpace(_availableVideoSource))
            BeginVideoHandoff();
        else
            ClearVideoSource();

        _appCode = game?.AppCode ?? string.Empty;
        IsDashboardOpen = _openDashboards.Contains(_appCode);
        StaticHotspot = HotspotContent.Empty;
        VideoHotspot = HotspotContent.Empty;
        ContentHasVideo = false;
        HasNotices = false;
        ReplaceMediaLinks(null);
    }

    private static bool HasAnnouncements(MainContent? content)
    {
        if (content is null) return false;

        foreach (var tab in content.AnnouncementTabs)
        {
            if (tab.AnnouncementsOrEmpty.Count > 0) return true;
        }

        return false;
    }

    private void ReplaceMediaLinks(MainContent? content)
    {
        var items = content?.Sidebars.Where(static item => !string.IsNullOrWhiteSpace(item.Media)).ToArray() ?? [];
        if (MediaLinks.Count == items.Length && MediaLinks.Zip(items).All(static pair =>
            pair.First.Item with { SidebarLabels = null } == pair.Second with { SidebarLabels = null } &&
            pair.First.Item.SidebarLabelsOrEmpty.SequenceEqual(pair.Second.SidebarLabelsOrEmpty))) return;

        MediaLinks.Clear();
        foreach (var item in items) MediaLinks.Add(MediaLink.From(item));
        HasMediaLinks = MediaLinks.Count > 0;
    }

    private async Task LoadArtworkAsync(
        Game? game,
        MainContent? content,
        CancellationToken cancellationToken)
    {
        var generation = Interlocked.Increment(ref _artworkGeneration);
        var images = content?.Images ?? LauncherImageSet.Empty;
        var videoSource = images.BackgroundVideo?.AbsoluteUri;
        var hotspotLoad = Task.Run(
            () => BuildHotspotAsync(game, content, cancellationToken),
            cancellationToken);
        _ = PublishHotspotAsync(hotspotLoad, generation, cancellationToken);

        try
        {
            var remote = images.Background is { } url
                ? Task.Run(
                    () => ArtworkCache.GetRemoteAsync(_mediaCache, url, ArtworkCache.OriginalWidth, cancellationToken),
                    cancellationToken)
                : Task.FromResult<Bitmap?>(null);

            var settled = await Task
                .WhenAny(remote, Task.Delay(RemoteBackgroundBudget, CancellationToken.None));

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsArtworkCurrent(generation, cancellationToken)) return;

            Bitmap? background = null;
            if (ReferenceEquals(settled, remote))
            {
                try
                {
                    background = await remote.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException)
                {
                    Trace.WriteLine($"[home] background decode failed ({ex.GetType().Name}).");
                }
            }

            background ??= await Task.Run(
                () => ArtworkCache.GetEmbedded(EmbeddedBackground(game?.Theme), ArtworkCache.OriginalWidth),
                cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsArtworkCurrent(generation, cancellationToken))
                {
                    Background = background;
                    StageVideoSource(videoSource, generation, cancellationToken);
                }
            });

            ArtworkCache.LogDiagnostics(game?.AppCode ?? "none");

            if (!ReferenceEquals(settled, remote))
            {
                Bitmap? late = null;
                try
                {
                    late = await remote.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException)
                {
                    Trace.WriteLine($"[home] late background decode failed ({ex.GetType().Name}).");
                }

                if (late is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsArtworkCurrent(generation, cancellationToken))
                            Background = late;
                    });
                }
            }

        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[home] artwork load failed ({ex.GetType().Name}).");
        }
    }

    private async Task<(HotspotContent Static, HotspotContent Video)> BuildHotspotAsync(
        Game? game,
        MainContent? content,
        CancellationToken cancellationToken)
    {
        var images = content?.Images ?? LauncherImageSet.Empty;
        var staticLoad = BuildHotspotLayerAsync(
            game,
            content?.SingleEnt?.SingleEnt,
            images.HeroArt,
            images.HeroButton,
            images.HeroButtonHover,
            cancellationToken);
        // 没有视频的内容永远不会激活动态热点层，不为其下载素材。
        var videoLoad = images.BackgroundVideo is null
            ? Task.FromResult(HotspotContent.Empty)
            : BuildHotspotLayerAsync(
                game,
                content?.SingleEnt?.VideoSingleEnt,
                images.VideoHeroArt,
                images.VideoHeroButton,
                images.VideoHeroButtonHover,
                cancellationToken);
        await Task.WhenAll(staticLoad, videoLoad).ConfigureAwait(false);
        return (await staticLoad.ConfigureAwait(false), await videoLoad.ConfigureAwait(false));
    }

    private async Task<HotspotContent> BuildHotspotLayerAsync(
        Game? game,
        SingleEnt? single,
        Uri? art,
        Uri? button,
        Uri? buttonHover,
        CancellationToken cancellationToken)
    {
        // 官方只在 version_url 或 button_url 存在时渲染该层，仅有 jump_url 不构成可见热点。
        if (single?.HasContent != true) return HotspotContent.Empty;

        var artTask = ArtworkCache.GetRemoteAsync(_mediaCache, art, 580, cancellationToken);
        var buttonTask = ArtworkCache.GetRemoteAsync(_mediaCache, button, 320, cancellationToken);
        var buttonHoverTask = ArtworkCache.GetRemoteAsync(_mediaCache, buttonHover, 320, cancellationToken);
        await Task.WhenAll(artTask, buttonTask, buttonHoverTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        return new HotspotContent
        {
            Title = game?.DisplayName ?? game?.GameName ?? string.Empty,
            VersionText = InstalledVersion(game),
            Art = await artTask.ConfigureAwait(false),
            Button = await buttonTask.ConfigureAwait(false),
            ButtonHover = await buttonHoverTask.ConfigureAwait(false),
            JumpUrl = single.JumpUrl,
            NeedsToken = single.NeedToken == true,
            CallToAction = Strings.OpenHotspot,
        };
    }

    private async Task PublishHotspotAsync(
        Task<(HotspotContent Static, HotspotContent Video)> hotspotLoad,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var (staticHotspot, videoHotspot) = await hotspotLoad.ConfigureAwait(false);
            if (!IsArtworkCurrent(generation, cancellationToken)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsArtworkCurrent(generation, cancellationToken)) return;
                StaticHotspot = staticHotspot;
                VideoHotspot = videoHotspot;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[home] hotspot load failed ({ex.GetType().Name}).");
        }
    }

    private bool IsArtworkCurrent(int generation, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        generation == Volatile.Read(ref _artworkGeneration);

    private string InstalledVersion(Game? game)
    {
        if (game is null || string.IsNullOrEmpty(game.AppCode)) return string.Empty;

        var version = _registry.Find(game.AppCode)?.Version;
        return string.IsNullOrWhiteSpace(version) ? string.Empty : "v" + version;
    }

    private string? ResolveInitialVideoSource(string? remoteSource)
    {
        if (string.IsNullOrWhiteSpace(remoteSource)) return null;

        try
        {
            var cached = _mediaCache.TryGetFresh(remoteSource, MediaCacheKind.Video);
            if (cached is null) return remoteSource;

            Volatile.Write(ref _videoCachedSource, cached);
            return cached;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[video-cache] lookup failed ({ex.GetType().Name}).");
            return remoteSource;
        }
    }

    private void StageVideoSource(
        string? remoteSource,
        int generation,
        CancellationToken cancellationToken)
    {
        _pendingVideoCommit?.Dispose();
        _pendingVideoCommit = null;

        var sourceChanged = !string.Equals(_videoRemoteSource, remoteSource, StringComparison.Ordinal);
        if (sourceChanged && ShowDynamicWallpaper && !string.IsNullOrWhiteSpace(_availableVideoSource))
            BeginVideoHandoff();

        var remaining = _videoHandoffUntil - Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(remoteSource) && remaining > 0)
        {
            _pendingVideoCommit = DispatcherTimer.RunOnce(() =>
            {
                _pendingVideoCommit = null;
                if (!IsArtworkCurrent(generation, cancellationToken)) return;

                CommitVideoSource(remoteSource);
            }, TimeSpan.FromMilliseconds(remaining));
            return;
        }

        CommitVideoSource(remoteSource);
    }

    private void BeginVideoHandoff()
    {
        if (!ShowDynamicWallpaper || string.IsNullOrWhiteSpace(_availableVideoSource)) return;

        // 退场要和页面切换同时开始，不能等目标背景下载/解码完成后才撤视频。
        ClearVideoSource();
        _videoHandoffUntil = Environment.TickCount64 + (long)VideoHandoffDuration.TotalMilliseconds;
    }

    private void CommitVideoSource(string? remoteSource)
    {
        if (string.IsNullOrWhiteSpace(remoteSource))
        {
            ClearVideoSource();
            return;
        }

        if (!string.Equals(_videoRemoteSource, remoteSource, StringComparison.Ordinal))
        {
            CancelVideoCacheLoad();
            ReleaseVideoMemory();
            _videoRemoteSource = remoteSource;
            Volatile.Write(ref _videoCachedSource, null);
            SetAvailableVideoSource(ResolveInitialVideoSource(remoteSource));
        }

        HasVideo = true;
        if (IsDynamicBackgroundEnabled) EnsureVideoCached();
    }

    private void ClearVideoSource()
    {
        CancelVideoCacheLoad();
        ReleaseVideoMemory();
        _videoRemoteSource = null;
        Volatile.Write(ref _videoCachedSource, null);
        SetAvailableVideoSource(null);
        HasVideo = false;
    }

    private void EnsureVideoCached()
    {
        if (_videoRemoteSource is not { Length: > 0 } source || _videoCacheLoad is not null ||
            Volatile.Read(ref _videoCachedSource) is not null) return;

        _videoCacheLoad = new CancellationTokenSource();
        _ = LoadVideoAsync(source, _videoCacheLoad);
    }

    private void CancelVideoCacheLoad()
    {
        var load = _videoCacheLoad;
        _videoCacheLoad = null;
        load?.Cancel();
    }

    private async Task LoadVideoAsync(string remoteSource, CancellationTokenSource load)
    {
        var cacheEpoch = Volatile.Read(ref _videoCacheEpoch);
        try
        {
            var cached = await _mediaCache.GetAsync(remoteSource, MediaCacheKind.Video, load.Token);
            if (cached is not null && ReferenceEquals(_videoCacheLoad, load) &&
                cacheEpoch == Volatile.Read(ref _videoCacheEpoch))
                Volatile.Write(ref _videoCachedSource, cached);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[video-cache] download failed ({ex.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(_videoCacheLoad, load)) _videoCacheLoad = null;
            load.Dispose();
        }
    }

    private void SetAvailableVideoSource(string? source)
    {
        if (string.Equals(_availableVideoSource, source, StringComparison.Ordinal)) return;

        _availableVideoSource = source;
        this.RaisePropertyChanged(nameof(BackgroundVideoSource));
    }

    private void OnMediaCacheClearing(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _videoCacheEpoch);

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ResetCachedVideoSource);
            return;
        }

        ResetCachedVideoSource();
    }

    private void ResetCachedVideoSource()
    {
        CancelVideoCacheLoad();
        var cached = Interlocked.Exchange(ref _videoCachedSource, null);
        if (cached is not null && string.Equals(cached, _availableVideoSource, StringComparison.Ordinal))
        {
            SetAvailableVideoSource(_videoRemoteSource);

            // 清除缓存后，把远程视频下载到内存（不落盘），本次会话内循环从内存读取。
            if (ShowDynamicWallpaper && _videoRemoteSource is { } url)
            {
                ReleaseVideoMemory();
                _videoMemoryLoad = new CancellationTokenSource();
                _ = DownloadVideoToMemoryAsync(url, _videoCacheEpoch, _videoMemoryLoad.Token);
            }
        }
    }

    private void ReleaseVideoMemory()
    {
        var load = _videoMemoryLoad;
        _videoMemoryLoad = null;
        load?.Cancel();
        load?.Dispose();
        BackgroundVideoMemory = null;
    }

    private async Task DownloadVideoToMemoryAsync(string url, int cacheEpoch, CancellationToken ct)
    {
        try
        {
            var bytes = await _mediaCache
                .GetBytesAsync(url, MediaCacheKind.Video, ct)
                .ConfigureAwait(false);

            if (bytes is null || bytes.Length == 0) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested && cacheEpoch == _videoCacheEpoch &&
                    string.Equals(url, _videoRemoteSource, StringComparison.Ordinal))
                    BackgroundVideoMemory = new VideoMemorySource(url, bytes);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.WriteLine($"[video-cache] 内存下载失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Uri? EmbeddedBackground(GameTheme? theme) => theme switch
    {
        GameTheme.Arknights => ArknightsBackground,
        GameTheme.Endfield => EndfieldBackground,
        GameTheme.Popucom => PopucomBackground,
        _ => null,
    };

    private async Task SetWallpaperAsync(bool isDynamic)
    {
        IsDynamicWallpaper = isDynamic;

        _telemetry.Event(
            "launcher_image_switch_click",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["appcode"] = _appCode,
                ["switch_to"] = isDynamic ? "dynamic" : "static",
            });

        await _settings
            .UpdateLauncherAsync(settings => settings with { DynamicWallpaper = isDynamic })
            .ConfigureAwait(false);
    }

    private void RaiseFooterChanged()
    {
        this.RaisePropertyChanged(nameof(ShowBanners));
        this.RaisePropertyChanged(nameof(HasFooterContent));
        this.RaisePropertyChanged(nameof(ShowEmptyFooterNote));
    }

    private Task<bool> TryOpenLinkAsync(
        string? url, bool needsToken, string target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SafeLink.TryParse(url, out var uri)) return Task.FromResult(false);

        _telemetry.Event(
            "launcher_hotspot_jump_event",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["appcode"] = _appCode,
                ["target"] = target,
                ["jump_url"] = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped),
            });

        return _links.TryOpenAsync(uri.AbsoluteUri, needsToken, cancellationToken);
    }


}
