using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia.Media;
using HyperLauncher.Controls;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;
using ReactiveUI;
using CacheMode = HyperSDK.Api.CacheMode;

namespace HyperLauncher.ViewModels;

/// <summary>
/// 全部游戏页的横向网格状态，继承统一的游戏选择和持久化排序逻辑。
/// </summary>
public sealed class AllGamesViewModel : GameListViewModel
{

    private const double MinimumCardWidth = 208;

    private const double MaximumCardWidth = 256;

    private const double CardGap = 16;

    private readonly INavigationService _navigation;
    private readonly StateSignal<GameTileViewModel?> _preview = new(null);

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
        IGameActionService actions,
        IContentService content,
        MediaFileCache mediaCache)
        : base(catalog, registry, selection, settings, localization, navigation, actions)
    {
        _navigation = navigation;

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

            navigation.Current
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(page =>
                {
                    if (page != AppPage.AllGames) return Signal.Empty<IImage?>();

                    _preview.OnNext(Games.FirstOrDefault());
                    return ObserveBackground(catalog, content, mediaCache, localization);
                })
                .SwitchTo()
                .Subscribe(
                    image => Background = image,
                    static ex => Trace.WriteLine($"[all-games] artwork: {ex.GetType().Name}"))
                .DisposeWith(disposables);
        });

        IsMotionReduced = Motion.IsReduced(settings.Launcher.ReduceMotion);
    }

    public ObservableCollection<GameGridRowViewModel> Rows { get; } = [];

    public ReactiveCommand<RxVoid, RxVoid> GoBack { get; }

    public IImage? Background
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
        if (_navigation.CurrentPage == AppPage.AllGames)
            _preview.OnNext(tile);
    }

    private IObservable<IImage?> ObserveBackground(
        IGameCatalogService catalog,
        IContentService content,
        MediaFileCache mediaCache,
        ILocalizationService localization)
    {
        var images = catalog.Games
            .Select(static games => games
                .Where(static game => game.IsGame != false)
                .Select(static game => game.AppCode)
                .Distinct(StringComparer.Ordinal)
                .ToArray())
            .DistinctUntilChangedBy(static codes => string.Join(',', codes), StringComparer.Ordinal)
            .CombineLatest(localization.LanguageChanged, static (codes, language) => (codes, language))
            .Select(request => ObserveImageList(content, request.codes, request.language.ToLowerInvariant())
                .ObserveOn(AvaloniaScheduler.Instance))
            .SwitchTo()
            .StartWith((IReadOnlyList<GameImageEntry>)[]);

        return _preview
            .CombineLatest(images, (hovered, entries) =>
            {
                var tile = hovered is not null && Games.Contains(hovered) ? hovered : Games.FirstOrDefault();
                var remote = entries.FirstOrDefault(entry =>
                    string.Equals(entry.AppCode, tile?.AppCode, StringComparison.Ordinal))?.BackgroundUri;
                return (Theme: tile?.Theme, Remote: remote);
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

    private static async Task<IImage?> LoadBackgroundAsync(
        GameTheme? theme,
        Uri? remote,
        MediaFileCache mediaCache,
        CancellationToken cancellationToken)
    {
        // 固定窗口包含 1312px 以内的画面，按现有背景解码档位向上取整。
        var width = ArtworkCache.Bucket(1312);
        if (await ArtworkCache.GetRemoteAsync(mediaCache, remote, width, cancellationToken).ConfigureAwait(false) is { } image)
            return image;

        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(
            () => ArtworkCache.GetEmbedded(GameArtwork.CatalogBackgroundUri(theme), width),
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
