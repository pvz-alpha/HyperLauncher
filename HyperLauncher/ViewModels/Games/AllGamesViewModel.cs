using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia.Media;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Shell;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using CacheMode = HyperSDK.Api.CacheMode;

namespace HyperLauncher.ViewModels.Games;

/// <summary>
/// 全部游戏页的横向网格状态，继承统一的游戏选择和持久化排序逻辑。
/// </summary>
public sealed class AllGamesViewModel : GameListViewModel, IDisposable
{

    private const double MinimumCardWidth = 208;

    private const double MaximumCardWidth = 256;

    private const double CardGap = 16;

    private readonly INavigationService _navigation;
    private readonly IGameSelectionService _selection;
    private readonly IContentService _content;
    private readonly MediaFileCache _mediaCache;
    private readonly ILocalizationService _localization;
    private readonly StateSignal<GameTileViewModel?> _preview = new(null);
    private IReadOnlyDictionary<string, IImage?> _remoteCovers = new Dictionary<string, IImage?>();

    private int _columnCount = 1;
    private double _cardWidth = MinimumCardWidth;
    private double _viewportWidth;

    public AllGamesViewModel(
        IGameCatalogService catalog,
        IGameRegistry registry,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        INavigationService navigation,
        GameActionService actions,
        IPreDownloadService preDownload,
        IContentService content,
        MediaFileCache mediaCache,
        GamePrimaryActionFlow primaryAction)
        : base(catalog, registry, selection, settings, localization, navigation, actions, preDownload, primaryAction)
    {
        _navigation = navigation;
        _selection = selection;
        _content = content;
        _mediaCache = mediaCache;
        _localization = localization;

        GoBack = ReactiveCommand.Create(() => _navigation.NavigateTo(AppPage.GameHome));

        Games.CollectionChanged += OnGamesChanged;
        RebuildRows();

        this.WhenActivated(disposables =>
        {
            GoBack.ThrownExceptions
                .Subscribe(static ex => Trace.WriteLine($"[all-games] command failed: {ex}"))
                .DisposeWith(disposables);

            settings.LauncherChanged
                .Select(static launcher => Motion.IsReduced(launcher.ReduceMotion))
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(reduced => IsMotionReduced = reduced)
                .DisposeWith(disposables);

            var artwork = new StateSignal<IReadOnlyList<GameImageEntry>>([]);
            artwork.DisposeWith(disposables);

            artwork
                .DistinctUntilChangedBy(static entries => string.Join('\n',
                    entries.Select(static entry => $"{entry.AppCode}:{entry.CoverUri}")))
                .Select(entries => Signal.FromAsync(token => LoadCoversAsync(entries, mediaCache, token))
                    .ObserveOn(AvaloniaScheduler.Instance))
                .SwitchTo()
                .Subscribe(covers =>
                {
                    _remoteCovers = covers;
                    ApplyCovers();
                }, static ex => Trace.WriteLine($"[all-games] covers: {ex.GetType().Name}"))
                .DisposeWith(disposables);

            navigation.Current
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(page => page == AppPage.AllGames
                    ? Signal.FromAsync(RefreshInstalledGamesAsync) : Signal.Empty<RxVoid>())
                .SwitchTo()
                .Subscribe(_ => { }, static ex => Trace.WriteLine($"[all-games] game status: {ex.GetType().Name}"))
                .DisposeWith(disposables);

            navigation.Current
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(page =>
                {
                    if (page != AppPage.AllGames)
                    {
                        IsBackdropVisible = false;
                        return Signal.Empty<IImage?>();
                    }

                    PreviewSelectedGame();
                    return ObserveBackground(catalog, content, mediaCache, localization, settings, artwork.OnNext);
                })
                .SwitchTo()
                .Subscribe(
                    image =>
                    {
                        if (image is null || _navigation.CurrentPage != AppPage.AllGames) return;
                        Background = image;
                        IsBackdropVisible = true;
                    },
                    static ex => Trace.WriteLine($"[all-games] artwork: {ex.GetType().Name}"))
                .DisposeWith(disposables);
        });

        IsMotionReduced = Motion.IsReduced(settings.Launcher.ReduceMotion);
    }

    public ObservableCollection<GameGridRowViewModel> Rows { get; } = [];

    public ReactiveCommand<RxVoid, RxVoid> GoBack { get; }

    public void Dispose() => _preview.Dispose();

    public IImage? Background
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsBackdropVisible
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsMotionReduced
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public void Preview(GameTileViewModel tile)
    {
        if (_navigation.CurrentPage == AppPage.AllGames && Games.Contains(tile))
            SetPreview(tile);
    }

    private void PreviewSelectedGame()
    {
        var appCode = _selection.CurrentGame?.AppCode;
        SetPreview(Games.FirstOrDefault(tile => string.Equals(tile.AppCode, appCode, StringComparison.Ordinal))
            ?? Games.FirstOrDefault());
    }

    private void SetPreview(GameTileViewModel? tile)
    {
        var previous = _preview.Value;
        if (ReferenceEquals(previous, tile)) return;

        previous?.IsPreviewed = false;
        tile?.IsPreviewed = true;
        _preview.OnNext(tile);
    }

    public async Task PreloadAsync(GameTileViewModel tile)
    {
        if (_navigation.CurrentPage != AppPage.AllGames || !Games.Contains(tile)) return;

        try
        {
            var content = await _content.PreloadAsync(tile.AppCode, _localization.Language).ConfigureAwait(false);
            if (content is null) return;

            var images = content.Images;
            var firstBanner = images.Banners is [var banner, ..] ? banner : null;
            Uri?[] sources = [images.Background, firstBanner, images.HeroArt, images.HeroButton];
            await Task.WhenAll(sources.OfType<Uri>().Distinct().Select(
                uri => _mediaCache.GetAsync(uri.AbsoluteUri, MediaCacheKind.Image))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[all-games] preload failed ({ex.GetType().Name}).");
        }
    }

    private IObservable<IImage?> ObserveBackground(
        IGameCatalogService catalog,
        IContentService content,
        MediaFileCache mediaCache,
        ILocalizationService localization,
        ISettingsService settings,
        Action<IReadOnlyList<GameImageEntry>> publishArtwork)
    {
        var images = catalog.Games
            .Select(static games => games
                .Where(static game => game.IsGame != false)
                .Select(static game => game.AppCode)
                .Distinct(StringComparer.Ordinal)
                .ToArray())
            .DistinctUntilChangedBy(static codes => string.Join(',', codes), StringComparer.Ordinal)
            .CombineLatest(localization.LanguageChanged,
                settings.LauncherChanged.Select(static value => value.Publisher).DistinctUntilChanged(),
                static (codes, language, publisher) => (codes, language, publisher))
            .Select(request => ObserveImageList(content, request.codes, request.language.ToLowerInvariant())
                .StartWith((IReadOnlyList<GameImageEntry>)[])
                .ObserveOn(AvaloniaScheduler.Instance))
            .SwitchTo()
            .Do(publishArtwork);

        return _preview
            .CombineLatest(images, static (tile, entries) =>
            {
                var remote = entries.FirstOrDefault(entry =>
                    string.Equals(entry.AppCode, tile?.AppCode, StringComparison.Ordinal))?.BackgroundUri;
                return (tile?.Theme, Remote: remote);
            })
            .DistinctUntilChanged()
            .Select(art => Signal.FromAsync(token => LoadBackgroundAsync(art.Theme, art.Remote, mediaCache, token))
                .ObserveOn(AvaloniaScheduler.Instance))
            .SwitchTo();
    }

    private static IObservable<IReadOnlyList<GameImageEntry>> ObserveImageList(
        IContentService content,
        string[] appCodes,
        string language) =>
        Signal.FromAsync(token => content.LoadGameImagesAsync(appCodes, language, CacheMode.CacheOnly, token))
            .Concat(Signal.FromAsync(token => content.LoadGameImagesAsync(appCodes, language, CacheMode.Refresh, token)));

    private static async Task<IReadOnlyDictionary<string, IImage?>> LoadCoversAsync(
        IReadOnlyList<GameImageEntry> entries, MediaFileCache mediaCache, CancellationToken cancellationToken)
    {
        var covers = await Task.WhenAll(entries.Where(static entry => entry.CoverUri is not null)
            .Select(async entry => KeyValuePair.Create(entry.AppCode,
                (IImage?)await ArtworkCache.GetRemoteAsync(mediaCache, entry.CoverUri, 360, cancellationToken)
                    .ConfigureAwait(false)))).ConfigureAwait(false);
        return new Dictionary<string, IImage?>(covers, StringComparer.Ordinal);
    }

    private void ApplyCovers()
    {
        var language = _localization.Language.ToLowerInvariant();
        foreach (var tile in Games)
        {
            tile.CoverLanguage = language;
            tile.RemoteCover = _remoteCovers.GetValueOrDefault(tile.AppCode);
        }
    }

    private static async Task<IImage?> LoadBackgroundAsync(
        GameTheme? theme,
        Uri? remote,
        MediaFileCache mediaCache,
        CancellationToken cancellationToken)
    {
        if (await ArtworkCache.GetRemoteAsync(mediaCache, remote, ArtworkCache.OriginalWidth, cancellationToken)
                .ConfigureAwait(false) is { } image)
            return image;

        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(
            () => ArtworkCache.GetEmbedded(GameArtwork.CatalogBackgroundUri(theme), ArtworkCache.OriginalWidth),
            cancellationToken).ConfigureAwait(false);
    }

    public int ColumnCount
    {
        get => _columnCount;
        private set
        {
            if (value == _columnCount) return;

            this.RaiseAndSetIfChanged(ref _columnCount, value);
            RebuildRows();
        }
    }

    public double CardWidth
    {
        get => _cardWidth;
        private set => this.RaiseAndSetIfChanged(ref _cardWidth, value);
    }

    public void SetViewportWidth(double width)
    {
        if (double.IsNaN(width) || width <= 0) return;

        _viewportWidth = width;
        Resolve();
    }

    private void Resolve()
    {
        var width = _viewportWidth;
        if (width <= 0) return;

        var fit = Math.Max(1, (int)((width + CardGap) / (MinimumCardWidth + CardGap)));
        var columns = Math.Clamp(fit, 1, Math.Max(1, Games.Count));

        ColumnCount = columns;
        CardWidth = Math.Clamp(
            (width - (CardGap * (columns - 1))) / columns,
            1,
            MaximumCardWidth);
    }

    private void OnGamesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_navigation.CurrentPage == AppPage.AllGames &&
            (_preview.Value is not { } tile || !Games.Contains(tile)))
            PreviewSelectedGame();

        ApplyCovers();
        Resolve();
        RebuildRows();
    }

    private void RebuildRows()
    {
        var columns = _columnCount;
        var rowCount = (Games.Count + columns - 1) / columns;

        for (var row = 0; row < rowCount; row++)
        {
            if (row == Rows.Count) Rows.Add(new GameGridRowViewModel());

            var target = Rows[row];
            var first = row * columns;
            var last = Math.Min(first + columns, Games.Count);

            for (var slot = 0; first + slot < last; slot++)
            {
                var tile = Games[first + slot];
                if (slot < target.Items.Count)
                {
                    if (!ReferenceEquals(target.Items[slot], tile)) target.Items[slot] = tile;
                }
                else
                {
                    target.Items.Add(tile);
                }
            }

            while (target.Items.Count > last - first) target.Items.RemoveAt(target.Items.Count - 1);
        }

        while (Rows.Count > rowCount) Rows.RemoveAt(Rows.Count - 1);
    }
}

/// <summary>
/// 网格中的单行投影；把一维游戏集合按当前列数切分，避免 XAML 自行计算索引。
/// </summary>
public sealed class GameGridRowViewModel : ReactiveObject
{
    public ObservableCollection<GameTileViewModel> Items { get; } = [];
}
