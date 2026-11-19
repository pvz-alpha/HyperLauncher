using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace HyperLauncher.ViewModels;

public sealed record HomeStrings(
    string DynamicWallpaper,
    string StaticWallpaper,
    string NoContent,
    string NoContentHint,
    string OpenHotspot,
    string OpenDashboard,
    string CloseDashboard)
{
    public static HomeStrings From(ILocalizationService localization) => new(
        localization["home.wallpaper_dynamic"],
        localization["home.wallpaper_static"],
        localization["home.no_content"],
        localization["home.no_content_hint"],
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
    private readonly ILocalizationService _localization = null!;
    private readonly ITelemetry _telemetry = null!;

    private readonly StateSignal<int> _decodeWidth = new(ArtworkCache.Bucket(1440));
    private readonly MultipleDisposable _lifetime = new();
    private readonly HashSet<string> _openDashboards = new(StringComparer.Ordinal);

    private string _appCode = string.Empty;
    private MainContent? _appliedContent;
    private string? _videoRemoteSource;
    private string? _videoCachedSource;
    private string? _availableVideoSource;
    private IDisposable? _pendingVideoCommit;
    private long _videoHandoffUntil;
    private int _videoCacheEpoch;
    private int _contentRequestGeneration;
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
        IDialogService dialogs,
        IToastService toasts,
        ITelemetry telemetry,
        PrimaryActionViewModel action)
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
        _localization = localization;
        _telemetry = telemetry;
        _mediaCache.Clearing += OnMediaCacheClearing;

        Strings = HomeStrings.From(localization);
        IsDynamicWallpaper = settings.Launcher.DynamicWallpaper;
        IsMotionReduced = Motion.IsReduced(settings.Launcher.ReduceMotion);
        _decodeWidth = new StateSignal<int>(ArtworkCache.Bucket(ArtworkWidth));

        Dashboard = new DashboardViewModel(account, content, selection, localization, toasts, dialogs);
        Action = action;

        UseDynamicWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: true));
        UseStaticWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: false));
        OpenLink = ReactiveCommand.Create<string?>(url => Open(url, "media"));
        OpenHotspot = ReactiveCommand.Create(() => Open(ActiveHotspot.JumpUrl, "single_ent"));
        ToggleDashboard = ReactiveCommand.Create(() =>
        {
            if (!Dashboard.IsAvailable || _appCode.Length == 0) return;

            var open = _openDashboards.Add(_appCode);
            if (!open) _openDashboards.Remove(_appCode);
            IsDashboardOpen = open;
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
                this.RaisePropertyChanged(nameof(IsMediaRailVisible));
                this.RaisePropertyChanged(nameof(ShowDashboardSeparator));
                this.RaisePropertyChanged(nameof(IsDashboardPanelVisible));
                this.RaisePropertyChanged(nameof(FooterMargin));
            })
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
            var presentation = new StateSignal<(Game? Game, MainContent? Content)>((null, null));
            presentation.DisposeWith(disposables);
            new ActionDisposable(() =>
            {
                Interlocked.Increment(ref _contentRequestGeneration);
                Interlocked.Increment(ref _artworkGeneration);
            })
                .DisposeWith(disposables);

            Action.Activator.Activate();
            new ActionDisposable(() => Action.Activator.Deactivate()).DisposeWith(disposables);

            // 看板入口本身依赖 IsAvailable，而展开面板又依赖入口状态；让看板随主页激活，
            // 避免初始收起时因视觉树未激活而永远无法探测当前游戏。
            Dashboard.Activator.Activate();
            new ActionDisposable(() => Dashboard.Activator.Deactivate()).DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Strings = HomeStrings.From(_localization))
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(launcher =>
                {
                    IsDynamicWallpaper = launcher.DynamicWallpaper;
                    IsMotionReduced = Motion.IsReduced(launcher.ReduceMotion);
                })
                .DisposeWith(disposables);

            presentation
                .CombineLatest(
                    _decodeWidth.DistinctUntilChanged(),
                    static (current, width) => (current.Game, current.Content, width))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Do(context => ApplyContent(context.Game, context.Content))
                .Select(context => Signal.FromAsync(async token =>
                {
                    await LoadArtworkAsync(context.Game, context.Content, context.width, token);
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
                        !ReferenceEquals(presentation.Value.Content, update.Content))
                    {
                        presentation.OnNext((requestedGame, update.Content));
                    }
                })
                .DisposeWith(disposables);

            selection.Current
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(game =>
                {
                    var generation = Interlocked.Increment(ref _contentRequestGeneration);

                    // 选择变化时立即推进目标身份，内容读取与控件入场并行进行。
                    requestedGame = game;
                    requestedAppCode = game?.AppCode ?? string.Empty;
                    PresentationChanging?.Invoke(this, EventArgs.Empty);
                    PrepareGameSelection(game);
                    presentation.OnNext((game, null));
                    PresentationPrepared?.Invoke(this, EventArgs.Empty);

                    return Signal.FromAsync(async token =>
                    {
                        if (string.IsNullOrWhiteSpace(game?.AppCode)) return RxVoid.Default;

                        var content = await _content
                            .LoadAsync(game.AppCode, token)
                            .ConfigureAwait(false);

                        if (!IsContentRequestCurrent(generation, token)) return RxVoid.Default;

                        // 某些缓存实现只返回内容而不重复发事件，直接发布一次保证首帧及时更新。
                        var currentUpdate = _content.CurrentUpdate;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (IsContentRequestCurrent(generation, token) &&
                                string.Equals(currentUpdate.AppCode, game.AppCode, StringComparison.Ordinal) &&
                                ReferenceEquals(currentUpdate.Content, content) &&
                                !ReferenceEquals(presentation.Value.Content, content))
                            {
                                presentation.OnNext((game, content));
                            }
                        });

                        return RxVoid.Default;
                    });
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
    /// 与官方一致，按内容是否提供 <c>video_url</c> 和用户壁纸模式选择热点层，
    /// 不等待视频实际出帧，避免视频暂缓提交期间先闪出静态热点。
    /// </summary>
    public bool IsVideoHotspotActive => _contentHasVideo && IsDynamicWallpaper;

    public bool IsStaticHotspotActive => !IsVideoHotspotActive;

    private HotspotContent ActiveHotspot => IsVideoHotspotActive ? VideoHotspot : StaticHotspot;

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
            this.RaisePropertyChanged(nameof(IsMediaRailVisible));
            this.RaisePropertyChanged(nameof(ShowDashboardSeparator));
        }
    }

    public bool IsMediaRailVisible => HasMediaLinks || Dashboard.IsAvailable;

    public bool ShowDashboardSeparator => HasMediaLinks && Dashboard.IsAvailable;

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

    public string DashboardToggleLabel =>
        IsDashboardOpen ? Strings.CloseDashboard : Strings.OpenDashboard;

    public Thickness FooterMargin => new(0, 0, 0, IsDashboardPanelVisible ? 52 : 0);

    public TimeSpan DashboardSlideDuration => IsMotionReduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(300);

    public DashboardViewModel Dashboard { get; } = null!;

    public PrimaryActionViewModel Action { get; } = null!;

    public bool HasVideo
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
        }
    }

    public bool ShowDynamicWallpaper => HasVideo && IsDynamicWallpaper;

    public string? BackgroundVideoSource => ShowDynamicWallpaper ? _availableVideoSource : null;

    public bool IsDynamicWallpaper
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
            RaiseHotspotLayerChanged();
        }
    }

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

    public double ArtworkWidth
    {
        get;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;

            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            _decodeWidth.OnNext(ArtworkCache.Bucket(value));
        }
    } = 1440;

    public ReactiveCommand<RxVoid, RxVoid> UseDynamicWallpaper { get; } = null!;

    public ReactiveCommand<RxVoid, RxVoid> UseStaticWallpaper { get; } = null!;

    public ReactiveCommand<string?, RxVoid> OpenLink { get; } = null!;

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
        _pendingVideoCommit?.Dispose();
        _pendingVideoCommit = null;
        _lifetime.Dispose();
        _decodeWidth.Dispose();
        Dashboard.Dispose();

        UseDynamicWallpaper.Dispose();
        UseStaticWallpaper.Dispose();
        OpenLink.Dispose();
        OpenHotspot.Dispose();
        ToggleDashboard.Dispose();
    }

    private void ApplyContent(Game? game, MainContent? content)
    {
        var appCode = game?.AppCode ?? string.Empty;
        var contentChanged = !string.Equals(_appCode, appCode, StringComparison.Ordinal) ||
            !ReferenceEquals(_appliedContent, content);

        _appCode = appCode;
        _appliedContent = content;

        if (contentChanged)
        {
            StaticHotspot = HotspotContent.Empty;
            VideoHotspot = HotspotContent.Empty;
        }

        var images = content?.Images ?? LauncherImageSet.Empty;
        ContentHasVideo = images.BackgroundVideo is not null;
        HasBanners = images.VisibleBanners.Count > 0;
        HasNotices = HasAnnouncements(content);

        ReplaceMediaLinks(content);
    }

    private void PrepareGameSelection(Game? game)
    {
        Interlocked.Increment(ref _artworkGeneration);
        _pendingVideoCommit?.Dispose();
        _pendingVideoCommit = null;
        BeginVideoHandoff();

        _appCode = game?.AppCode ?? string.Empty;
        IsDashboardOpen = _openDashboards.Contains(_appCode);
        _appliedContent = null;
        StaticHotspot = HotspotContent.Empty;
        VideoHotspot = HotspotContent.Empty;
        ContentHasVideo = false;
        HasBanners = false;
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
        MediaLinks.Clear();

        if (content is not null)
        {
            foreach (var item in content.Sidebars)
            {
                if (string.IsNullOrWhiteSpace(item.Media)) continue;
                MediaLinks.Add(MediaLink.From(item));
            }
        }

        HasMediaLinks = MediaLinks.Count > 0;
    }

    private async Task LoadArtworkAsync(
        Game? game,
        MainContent? content,
        int width,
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
                    () => ArtworkCache.GetRemoteAsync(_mediaCache, url, width, cancellationToken),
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
                () => ArtworkCache.GetEmbedded(EmbeddedBackground(game?.Theme), width),
                cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsArtworkCurrent(generation, cancellationToken))
                {
                    Background = background;
                    StageVideoSource(videoSource, generation, cancellationToken);
                }
            });

            ArtworkCache.LogDiagnostics($"{game?.AppCode ?? "none"}@{width}");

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
            var hotspot = await hotspotLoad.ConfigureAwait(false);
            if (!IsArtworkCurrent(generation, cancellationToken)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsArtworkCurrent(generation, cancellationToken)) return;
                StaticHotspot = hotspot.Static;
                VideoHotspot = hotspot.Video;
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

    private bool IsContentRequestCurrent(int generation, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        generation == Volatile.Read(ref _contentRequestGeneration);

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

                CommitVideoSource(remoteSource, cancellationToken);
            }, TimeSpan.FromMilliseconds(remaining));
            return;
        }

        CommitVideoSource(remoteSource, cancellationToken);
    }

    private void BeginVideoHandoff()
    {
        if (!ShowDynamicWallpaper || string.IsNullOrWhiteSpace(_availableVideoSource)) return;

        // 退场要和页面切换同时开始，不能等目标背景下载/解码完成后才撤视频。
        ClearVideoSource();
        _videoHandoffUntil = Environment.TickCount64 + (long)VideoHandoffDuration.TotalMilliseconds;
    }

    private void CommitVideoSource(string? remoteSource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remoteSource))
        {
            ClearVideoSource();
            return;
        }

        if (!string.Equals(_videoRemoteSource, remoteSource, StringComparison.Ordinal))
        {
            _videoRemoteSource = remoteSource;
            Volatile.Write(ref _videoCachedSource, null);
            SetAvailableVideoSource(ResolveInitialVideoSource(remoteSource));
        }

        HasVideo = true;
        _ = LoadVideoAsync(remoteSource, cancellationToken);
    }

    private void ClearVideoSource()
    {
        _videoRemoteSource = null;
        Volatile.Write(ref _videoCachedSource, null);
        SetAvailableVideoSource(null);
        HasVideo = false;
    }

    private async Task LoadVideoAsync(string? remoteSource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remoteSource) ||
            Volatile.Read(ref _videoCachedSource) is not null)
        {
            return;
        }

        var cacheEpoch = Volatile.Read(ref _videoCacheEpoch);
        string? cached;
        try
        {
            cached = await _mediaCache
                .GetAsync(remoteSource, MediaCacheKind.Video, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[video-cache] download failed ({ex.GetType().Name}).");
            return;
        }

        if (cached is null ||
            cancellationToken.IsCancellationRequested ||
            cacheEpoch != Volatile.Read(ref _videoCacheEpoch) ||
            !string.Equals(_videoRemoteSource, remoteSource, StringComparison.Ordinal))
        {
            return;
        }

        Volatile.Write(ref _videoCachedSource, cached);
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
        var cached = Interlocked.Exchange(ref _videoCachedSource, null);
        if (cached is not null && string.Equals(cached, _availableVideoSource, StringComparison.Ordinal))
        {
            SetAvailableVideoSource(_videoRemoteSource);

            // 清除缓存后，把远程视频下载到内存（不落盘），本次会话内循环从内存读取。
            if (_videoRemoteSource is not null)
                _ = DownloadVideoToMemoryAsync(_videoRemoteSource, _videoCacheEpoch);
        }
    }

    private async Task DownloadVideoToMemoryAsync(string url, int cacheEpoch)
    {
        try
        {
            var bytes = await _mediaCache
                .GetBytesAsync(url, MediaCacheKind.Video)
                .ConfigureAwait(false);

            if (bytes is null || bytes.Length == 0) return;
            if (cacheEpoch != Volatile.Read(ref _videoCacheEpoch) ||
                !string.Equals(url, _videoRemoteSource, StringComparison.Ordinal))
            {
                return;
            }

            FfmpegVideoSurface.RegisterMemorySource(url, bytes);
        }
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

    private void Open(string? url, string target)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme is not ("http" or "https")) return;

        _telemetry.Event(
            "launcher_hotspot_jump_event",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["appcode"] = _appCode,
                ["target"] = target,
                ["jump_url"] = uri.AbsoluteUri,
            });

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }


}
