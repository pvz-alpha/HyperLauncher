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

public sealed class GameHomeViewModel : ViewModelBase, IDisposable
{

    private const double CompactWidth = 1024;

    private static readonly TimeSpan RemoteBackgroundBudget = TimeSpan.FromMilliseconds(200);

    private static readonly Uri EndfieldBackground =
        new("avares://HyperLauncher/Assets/Games/endfield/background.webp");

    private static readonly Uri ArknightsBackground =
        new("avares://HyperLauncher/Assets/Games/arknights/background.webp");

    private static readonly Uri PopucomBackground =
        new("avares://HyperLauncher/Assets/Games/popucom/background.webp");

    private readonly IContentService _content;
    private readonly MediaFileCache _mediaCache;
    private readonly IGameRegistry _registry;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;
    private readonly ITelemetry _telemetry;

    private readonly StateSignal<int> _decodeWidth;
    private readonly MultipleDisposable _lifetime = new();

    private HomeStrings _strings;
    private IImage? _background;
    private HotspotContent _hotspot = HotspotContent.Empty;
    private bool _hasVideo;
    private bool _isDynamicWallpaper;
    private bool _isMotionReduced;
    private bool _hasBanners;
    private bool _hasNotices;
    private bool _hasMediaLinks;
    private bool _isDashboardOpen;
    private bool _isCompact;
    private double _displayWidth = 1168;
    private double _artworkWidth = 1440;
    private string _appCode = string.Empty;
    private string? _videoRemoteSource;
    private string? _videoCachedSource;
    private string? _availableVideoSource;
    private int _videoCacheEpoch;

    public GameHomeViewModel()
        : this(
            Resolve<IContentService>(),
            Resolve<MediaFileCache>(),
            Resolve<IGameSelectionService>(),
            Resolve<IGameRegistry>(),
            Resolve<ISettingsService>(),
            Resolve<ILocalizationService>(),
            Resolve<IAccountService>(),
            Resolve<IDialogService>(),
            Resolve<IToastService>(),
            Resolve<ITelemetry>())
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
        ITelemetry telemetry)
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

        _strings = HomeStrings.From(localization);
        _isDynamicWallpaper = settings.Launcher.DynamicWallpaper;
        _isMotionReduced = settings.Launcher.ReduceMotion;
        _decodeWidth = new StateSignal<int>(ArtworkCache.Bucket(_artworkWidth));

        Dashboard = new DashboardViewModel(account, content, selection, localization, toasts, dialogs);
        Action = new PrimaryActionViewModel();

        UseDynamicWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: true));
        UseStaticWallpaper = ReactiveCommand.CreateFromTask(() => SetWallpaperAsync(isDynamic: false));
        OpenLink = ReactiveCommand.Create<string?>(url => Open(url, "media"));
        OpenHotspot = ReactiveCommand.Create(() => Open(Hotspot.JumpUrl, "single_ent"));
        ToggleDashboard = ReactiveCommand.Create(() =>
        {
            if (Dashboard.IsAvailable) IsDashboardOpen = !IsDashboardOpen;
        });

        Signal.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => Dashboard.PropertyChanged += handler,
                handler => Dashboard.PropertyChanged -= handler)
            .Where(change => change.EventArgs.PropertyName == nameof(DashboardViewModel.IsAvailable))
            .Select(_ => Dashboard.IsAvailable)
            .StartWith(Dashboard.IsAvailable)
            .DistinctUntilChanged()
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(available =>
            {
                if (!available) IsDashboardOpen = false;
                this.RaisePropertyChanged(nameof(IsMediaRailVisible));
                this.RaisePropertyChanged(nameof(ShowDashboardSeparator));
                this.RaisePropertyChanged(nameof(IsDashboardPanelVisible));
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

            Action.Activator.Activate();
            new ActionDisposable(() => Action.Activator.Deactivate()).DisposeWith(disposables);

            _localization.LanguageChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Strings = HomeStrings.From(_localization))
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(launcher =>
                {
                    IsDynamicWallpaper = launcher.DynamicWallpaper;
                    IsMotionReduced = launcher.ReduceMotion;
                })
                .DisposeWith(disposables);

            selection.Current
                .Select(game => string.IsNullOrWhiteSpace(game?.AppCode)
                    ? Signal.Emit<MainContent?>(null)
                    : Signal.FromAsync(token => _content.LoadAsync(game.AppCode, token)))
                .Switch()
                .Subscribe(
                    static _ => { },
                    static ex => Trace.WriteLine($"[home] content: {ex}"))
                .DisposeWith(disposables);

            selection.Current
                .CombineLatest(
                    _content.Content,
                    _decodeWidth.DistinctUntilChanged(),
                    static (game, content, width) => (game, content, width))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Do(context => ApplyContent(context.game, context.content))
                .Select(context => Signal.FromAsync(async token =>
                {
                    await LoadArtworkAsync(context.game, context.content, context.width, token);
                    return RxVoid.Default;
                }))
                .Switch()
                .Subscribe(static _ => { }, static ex => Trace.WriteLine($"[home] artwork: {ex}"))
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
        get => _strings;
        private set
        {
            this.RaiseAndSetIfChanged(ref _strings, value);
            this.RaisePropertyChanged(nameof(DashboardToggleLabel));
        }
    }

    public IImage? Background
    {
        get => _background;
        private set => this.RaiseAndSetIfChanged(ref _background, value);
    }

    public HotspotContent Hotspot
    {
        get => _hotspot;
        private set => this.RaiseAndSetIfChanged(ref _hotspot, value);
    }

    public ObservableCollection<MediaLink> MediaLinks { get; } = [];

    public bool HasMediaLinks
    {
        get => _hasMediaLinks;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasMediaLinks, value);
            this.RaisePropertyChanged(nameof(IsMediaRailVisible));
            this.RaisePropertyChanged(nameof(ShowDashboardSeparator));
        }
    }

    public bool IsMediaRailVisible => HasMediaLinks || Dashboard.IsAvailable;

    public bool ShowDashboardSeparator => HasMediaLinks && Dashboard.IsAvailable;

    public bool IsDashboardOpen
    {
        get => _isDashboardOpen;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isDashboardOpen, value);
            this.RaisePropertyChanged(nameof(IsDashboardPanelVisible));
            this.RaisePropertyChanged(nameof(DashboardToggleLabel));
            this.RaisePropertyChanged(nameof(FooterMargin));
        }
    }

    public bool IsDashboardPanelVisible => Dashboard.IsAvailable && IsDashboardOpen;

    public string DashboardToggleLabel =>
        IsDashboardOpen ? Strings.CloseDashboard : Strings.OpenDashboard;

    public Thickness FooterMargin => new(0, 0, 0, IsDashboardOpen ? 52 : 0);

    public DashboardViewModel Dashboard { get; }

    public PrimaryActionViewModel Action { get; }

    public bool HasVideo
    {
        get => _hasVideo;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasVideo, value);
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
        }
    }

    public bool ShowDynamicWallpaper => HasVideo && IsDynamicWallpaper;

    public string? BackgroundVideoSource => ShowDynamicWallpaper ? _availableVideoSource : null;

    public bool IsDynamicWallpaper
    {
        get => _isDynamicWallpaper;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isDynamicWallpaper, value);
            this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
            this.RaisePropertyChanged(nameof(BackgroundVideoSource));
        }
    }

    public bool IsMotionReduced
    {
        get => _isMotionReduced;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isMotionReduced, value);
        }
    }

    public bool HasBanners
    {
        get => _hasBanners;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasBanners, value);
            RaiseFooterChanged();
        }
    }

    public bool HasNotices
    {
        get => _hasNotices;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasNotices, value);
            RaiseFooterChanged();
        }
    }

    public bool ShowBanners => HasBanners && !IsCompact;

    public bool HasFooterContent => HasBanners || HasNotices;

    public bool ShowEmptyFooterNote => !HasFooterContent;

    public bool IsCompact
    {
        get => _isCompact;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isCompact, value);
            this.RaisePropertyChanged(nameof(ShowBanners));
        }
    }

    public double DisplayWidth
    {
        get => _displayWidth;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;

            this.RaiseAndSetIfChanged(ref _displayWidth, value);
            IsCompact = value < CompactWidth;
        }
    }

    public double ArtworkWidth
    {
        get => _artworkWidth;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;

            this.RaiseAndSetIfChanged(ref _artworkWidth, value);
            _decodeWidth.OnNext(ArtworkCache.Bucket(value));
        }
    }

    public ReactiveCommand<RxVoid, RxVoid> UseDynamicWallpaper { get; }

    public ReactiveCommand<RxVoid, RxVoid> UseStaticWallpaper { get; }

    public ReactiveCommand<string?, RxVoid> OpenLink { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenHotspot { get; }

    public ReactiveCommand<RxVoid, RxVoid> ToggleDashboard { get; }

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
        _appCode = game?.AppCode ?? string.Empty;

        var images = content?.Images ?? LauncherImageSet.Empty;
        var videoSource = images.BackgroundVideo?.AbsoluteUri;
        if (!string.Equals(_videoRemoteSource, videoSource, StringComparison.Ordinal))
        {
            _videoRemoteSource = videoSource;
            Volatile.Write(ref _videoCachedSource, null);
            SetAvailableVideoSource(ResolveInitialVideoSource(videoSource));
        }

        HasVideo = videoSource is not null;
        HasBanners = images.VisibleBanners.Count > 0;
        HasNotices = HasAnnouncements(content);

        ReplaceMediaLinks(content);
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
        var images = content?.Images ?? LauncherImageSet.Empty;
        var videoLoad = LoadVideoAsync(images.BackgroundVideo?.AbsoluteUri, cancellationToken);

        try
        {
            var remote = images.Background is { } url
                ? ArtworkCache.GetRemoteAsync(_mediaCache, url, width, cancellationToken)
                : Task.FromResult<Bitmap?>(null);

            var settled = await Task
                .WhenAny(remote, Task.Delay(RemoteBackgroundBudget, CancellationToken.None));

            Background = (ReferenceEquals(settled, remote) ? await remote : null)
                ?? ArtworkCache.GetEmbedded(EmbeddedBackground(game?.Theme), width);

            Hotspot = await BuildHotspotAsync(game, content, width, cancellationToken);

            ArtworkCache.LogDiagnostics($"{game?.AppCode ?? "none"}@{width}");

            if (!ReferenceEquals(settled, remote) && await remote is { } late)
            {
                Background = late;
            }

            await videoLoad;

        }
        catch (OperationCanceledException)
        {

        }
    }

    private async Task<HotspotContent> BuildHotspotAsync(
        Game? game,
        MainContent? content,
        int width,
        CancellationToken cancellationToken)
    {
        var single = content?.SingleEnt?.SingleEnt;
        var images = content?.Images ?? LauncherImageSet.Empty;

        var art = await ArtworkCache.GetRemoteAsync(_mediaCache, images.HeroArt, 580, cancellationToken);
        var button = await ArtworkCache.GetRemoteAsync(_mediaCache, images.HeroButton, 320, cancellationToken);
        var buttonHover = await ArtworkCache.GetRemoteAsync(_mediaCache, images.HeroButtonHover, 320, cancellationToken);

        return new HotspotContent
        {
            Title = game?.DisplayName ?? game?.GameName ?? string.Empty,
            VersionText = InstalledVersion(game),
            Art = art,
            Button = button,
            ButtonHover = buttonHover,
            JumpUrl = single?.JumpUrl,
            CallToAction = Strings.OpenHotspot,
        };
    }

    private string InstalledVersion(Game? game)
    {
        if (game is null || string.IsNullOrEmpty(game.Uuid)) return string.Empty;

        var version = _registry.Find(game.Uuid)?.Version;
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
            throw;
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

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}
