using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public sealed class AllGamesViewModel : GameListViewModel
{

    private const double MinimumCardWidth = 208;

    private const double MaximumCardWidth = 300;

    private const double CardGap = 16;

    private readonly INavigationService _navigation;

    private int _columnCount = 1;
    private double _cardWidth = MinimumCardWidth;
    private double _viewportWidth;

    public AllGamesViewModel()
        : this(
            Resolve<IGameCatalogService>(),
            Resolve<IGameRegistry>(),
            Resolve<IGameSelectionService>(),
            Resolve<ISettingsService>(),
            Resolve<ILocalizationService>(),
            Resolve<INavigationService>(),
            Resolve<IGameActionService>())
    {
    }

    public AllGamesViewModel(
        IGameCatalogService catalog,
        IGameRegistry registry,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        INavigationService navigation,
        IGameActionService actions)
        : base(catalog, registry, selection, settings, localization, navigation, actions)
    {
        _navigation = navigation;

        GoBack = ReactiveCommand.Create(() => _navigation.NavigateTo(AppPage.GameHome));

        Games.CollectionChanged += OnGamesChanged;
        RebuildRows();

        this.WhenActivated(disposables =>
            GoBack.ThrownExceptions
                .Subscribe(static ex => Trace.WriteLine($"[all-games] command failed: {ex}"))
                .DisposeWith(disposables));
    }

    public ObservableCollection<GameGridRowViewModel> Rows { get; } = [];

    public ReactiveCommand<Unit, Unit> GoBack { get; }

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

public sealed class GameGridRowViewModel : ReactiveObject
{
    public ObservableCollection<GameTileViewModel> Items { get; } = [];
}
