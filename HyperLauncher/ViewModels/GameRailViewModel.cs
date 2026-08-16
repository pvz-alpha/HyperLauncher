using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public enum GameBadgeKind
{
    NotInstalled,
    Booked,
    Queued,
    Downloading,
    Paused,
    Error,
    Update,
    Installed,
}

public sealed class GameTileViewModel : ReactiveObject
{
    private string _displayName = "";
    private string _badgeLabel = "";
    private string _actionLabel = "";
    private string _sizeText = "";
    private string _progressText = "";
    private GameBadgeKind _badge;
    private Geometry? _badgeIcon;
    private IBrush? _badgeFill;
    private IBrush? _badgeStroke;
    private double _badgeStrokeThickness;
    private double _progress;
    private bool _hasProgress;
    private bool _isSelected;
    private bool _canQuickAction;

    public GameTileViewModel(string uuid, GameTheme? theme)
    {
        Uuid = uuid;
        Theme = theme;
        Accent = GameArtwork.Accent(theme);
    }

    public string Uuid { get; }

    public GameTheme? Theme { get; }

    public IBrush Accent { get; }

    public IImage? Icon => GameArtwork.Icon(Theme);

    public IImage? Cover => GameArtwork.Cover(Theme);

    public bool HasIcon => Icon is not null;

    public bool HasCover => Cover is not null;

    public string Monogram { get; private set; } = "?";

    public string DisplayName
    {
        get => _displayName;
        private set => this.RaiseAndSetIfChanged(ref _displayName, value);
    }

    public GameBadgeKind Badge
    {
        get => _badge;
        private set => this.RaiseAndSetIfChanged(ref _badge, value);
    }

    public string BadgeLabel
    {
        get => _badgeLabel;
        private set
        {
            this.RaiseAndSetIfChanged(ref _badgeLabel, value);
            this.RaisePropertyChanged(nameof(HasBadgeLabel));
        }
    }

    public bool HasBadgeLabel => _badgeLabel.Length > 0;

    public Geometry? BadgeIcon
    {
        get => _badgeIcon;
        private set => this.RaiseAndSetIfChanged(ref _badgeIcon, value);
    }

    public IBrush? BadgeFill
    {
        get => _badgeFill;
        private set => this.RaiseAndSetIfChanged(ref _badgeFill, value);
    }

    public IBrush? BadgeStroke
    {
        get => _badgeStroke;
        private set => this.RaiseAndSetIfChanged(ref _badgeStroke, value);
    }

    public double BadgeStrokeThickness
    {
        get => _badgeStrokeThickness;
        private set => this.RaiseAndSetIfChanged(ref _badgeStrokeThickness, value);
    }

    public string ActionLabel
    {
        get => _actionLabel;
        private set => this.RaiseAndSetIfChanged(ref _actionLabel, value);
    }

    public string SizeText
    {
        get => _sizeText;
        private set => this.RaiseAndSetIfChanged(ref _sizeText, value);
    }

    public double Progress
    {
        get => _progress;
        private set => this.RaiseAndSetIfChanged(ref _progress, value);
    }

    public bool HasProgress
    {
        get => _hasProgress;
        private set => this.RaiseAndSetIfChanged(ref _hasProgress, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => this.RaiseAndSetIfChanged(ref _progressText, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        internal set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }

    public bool CanQuickAction
    {
        get => _canQuickAction;
        private set => this.RaiseAndSetIfChanged(ref _canQuickAction, value);
    }

    internal void Update(Game game, InstalledGame? installed, GameCatalogStrings strings)
    {
        DisplayName = FirstNonEmpty(game.DisplayName, game.GameName, game.AppCode, game.Uuid);
        Monogram = DisplayName.Length > 0 ? DisplayName[..1] : "?";

        Badge = Classify(game, installed);
        BadgeLabel = strings.Badge(Badge);
        ActionLabel = strings.Action(Badge);
        CanQuickAction = Badge is not (GameBadgeKind.Booked or GameBadgeKind.Queued);
        ApplyBadgePaint(Badge);

        var progress = game.DownloadState?.Progress;
        HasProgress = Badge is GameBadgeKind.Downloading or GameBadgeKind.Paused && progress is not null;
        Progress = progress?.Ratio ?? 0;
        ProgressText = HasProgress
            ? (progress?.Percent ?? 0).ToString(CultureInfo.CurrentCulture) + "%"
            : "";

        SizeText = DescribeSize(installed, progress);
    }

    private void ApplyBadgePaint(GameBadgeKind kind)
    {
        var (key, thickness, brushKey) = kind switch
        {
            GameBadgeKind.Installed => ("IconMainbtnPlayTriangle", 0d, "HlTextPrimaryBrush"),
            GameBadgeKind.Downloading => ("IconMainbtnDownloadArrow", 0d, ""),
            GameBadgeKind.Update => ("IconMainbtnDownloadArrow", 0d, ""),
            GameBadgeKind.Paused => ("IconStatusPause", 0d, "HlWarningBrush"),
            GameBadgeKind.Queued => ("IconStatusQueueClock", 4d, "HlTextSecondaryBrush"),
            GameBadgeKind.Error => ("IconStatusAlertExclamation", 0d, "HlErrorBrush"),
            GameBadgeKind.Booked => ("IconHeaderNoticeBell", 0d, "HlTextSecondaryBrush"),
            _ => ("IconDownloadArrowBoxed", 0d, "HlTextTertiaryBrush"),
        };

        var paint = brushKey.Length == 0 ? Accent : GameArtwork.Brush(brushKey);

        BadgeIcon = GameArtwork.Glyph(key);
        BadgeStrokeThickness = thickness;
        BadgeFill = thickness > 0 ? null : paint;
        BadgeStroke = thickness > 0 ? paint : null;
    }

    private static GameBadgeKind Classify(Game game, InstalledGame? installed) => game.State switch
    {
        GameState.Download => GameBadgeKind.Downloading,
        GameState.Queue => GameBadgeKind.Queued,
        GameState.Pause => GameBadgeKind.Paused,
        GameState.Except => GameBadgeKind.Error,
        GameState.Booked or GameState.BookedDownloadable or GameState.BookedDownloadableMark => GameBadgeKind.Booked,

        GameState.Installed when installed is { NeedsRepair: true } => GameBadgeKind.Update,
        GameState.Installed => GameBadgeKind.Installed,
        _ => GameBadgeKind.NotInstalled,
    };

    private static string DescribeSize(InstalledGame? installed, DownloadProgress? progress)
    {
        if (installed is { SizeOnDisk: > 0 }) return FormatBytes(installed.SizeOnDisk);
        if (progress is { To: > 0 }) return FormatBytes(progress.To);
        return "";
    }

    private static string FormatBytes(long bytes)
    {
        const double Kb = 1024d;
        const double Mb = Kb * 1024d;
        const double Gb = Mb * 1024d;

        var culture = CultureInfo.CurrentCulture;
        return bytes switch
        {
            >= (long)Gb => (bytes / Gb).ToString("0.0", culture) + " GB",
            >= (long)Mb => (bytes / Mb).ToString("0", culture) + " MB",
            >= (long)Kb => (bytes / Kb).ToString("0", culture) + " KB",
            _ => bytes.ToString("0", culture) + " B",
        };
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate;
        }

        return "";
    }
}

internal static class GameArtwork
{

    private const int CoverDecodeWidth = 360;

    private static readonly Dictionary<string, IImage?> Cache = new(StringComparer.Ordinal);

    public static IImage? Icon(GameTheme? theme) =>
        Folder(theme) is { } folder
            ? Resolve("HlGameIcon" + Suffix(theme), $"{folder}/icon-official.png", decodeWidth: 0)
            : null;

    public static IImage? Cover(GameTheme? theme) =>
        Folder(theme) is { } folder
            ? Resolve("HlGameCover" + Suffix(theme) + "ZhCn", $"{folder}/cover-zh-cn.webp", CoverDecodeWidth)
            : null;

    public static IBrush Accent(GameTheme? theme) => Brush(theme switch
    {
        GameTheme.Endfield => "HlAccentEndfieldBrush",
        GameTheme.Arknights => "HlAccentArknightsBrush",
        GameTheme.Popucom => "HlAccentPopucomBrush",
        _ => "HlAccentBrush",
    });

    public static IBrush Brush(string key) =>
        Application.Current is { } app && app.TryFindResource(key, out var found) && found is IBrush brush
            ? brush
            : Brushes.White;

    public static Geometry? Glyph(string key) =>
        Application.Current is { } app && app.TryFindResource(key, out var found)
            ? found as Geometry
            : null;

    private static string? Folder(GameTheme? theme) => theme switch
    {
        GameTheme.Endfield => "endfield",
        GameTheme.Arknights => "arknights",
        GameTheme.Popucom => "popucom",
        _ => null,
    };

    private static string Suffix(GameTheme? theme) => theme switch
    {
        GameTheme.Endfield => "Endfield",
        GameTheme.Arknights => "Arknights",
        GameTheme.Popucom => "Popucom",
        _ => "",
    };

    private static IImage? Resolve(string resourceKey, string relativePath, int decodeWidth)
    {
        if (Cache.TryGetValue(resourceKey, out var cached)) return cached;

        var image = FromResource(resourceKey) ?? FromAsset(relativePath, decodeWidth);
        Cache[resourceKey] = image;
        return image;
    }

    private static IImage? FromResource(string key) =>
        Application.Current is { } app && app.TryFindResource(key, out var found)
            ? found as IImage
            : null;

    private static IImage? FromAsset(string relativePath, int decodeWidth)
    {
        var uri = new Uri("avares://HyperLauncher/Assets/Games/" + relativePath);

        try
        {
            if (!AssetLoader.Exists(uri)) return null;

            using var stream = AssetLoader.Open(uri);
            return decodeWidth > 0
                ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.HighQuality)
                : new Bitmap(stream);
        }
        catch (Exception ex)
        {

            Trace.WriteLine($"[catalogue] artwork {uri} unavailable: {ex.Message}");
            return null;
        }
    }
}

public sealed class GameCatalogStrings
{
    private GameCatalogStrings(ILocalizationService loc)
    {
        AllGames = loc["allGames"];
        Back = loc["back"];
        Empty = loc["404"];
        DragToReorder = Optional(loc, "allGames.drag_to_reorder");       

        Installed = Optional(loc, "allGames.state.installed");           
        NotInstalled = Optional(loc, "allGames.state.not_installed");    
        Booked = loc["mainBtn.normal.booked"];
        Queued = loc["download.queuing_download"];
        Downloading = loc["download.downloading"];
        Paused = loc["download.download_paused"];
        Error = loc["download.download_except"];
        Update = loc["download.update_game"];

        Play = loc["download.start_game"];
        Download = loc["download.download_game"];
        Pause = loc["download.pause_download"];
        Resume = loc["download.continue_download"];
        Retry = loc["download.retry"];
    }

    public string AllGames { get; }
    public string Back { get; }
    public string Empty { get; }
    public string DragToReorder { get; }

    public string Installed { get; }
    public string NotInstalled { get; }
    public string Booked { get; }
    public string Queued { get; }
    public string Downloading { get; }
    public string Paused { get; }
    public string Error { get; }
    public string Update { get; }

    public string Play { get; }
    public string Download { get; }
    public string Pause { get; }
    public string Resume { get; }
    public string Retry { get; }

    public bool HasDragHint => DragToReorder.Length > 0;

    public static GameCatalogStrings From(ILocalizationService loc) => new(loc);

    private static string Optional(ILocalizationService loc, string key)
    {
        var value = loc[key];
        return string.Equals(value, key, StringComparison.Ordinal) ? "" : value;
    }

    public string Badge(GameBadgeKind kind) => kind switch
    {
        GameBadgeKind.Installed => Installed,
        GameBadgeKind.Downloading => Downloading,
        GameBadgeKind.Paused => Paused,
        GameBadgeKind.Queued => Queued,
        GameBadgeKind.Error => Error,
        GameBadgeKind.Booked => Booked,
        GameBadgeKind.Update => Update,
        _ => NotInstalled,
    };

    public string Action(GameBadgeKind kind) => kind switch
    {
        GameBadgeKind.Installed => Play,
        GameBadgeKind.Downloading => Pause,
        GameBadgeKind.Paused => Resume,
        GameBadgeKind.Queued => Queued,
        GameBadgeKind.Error => Retry,
        GameBadgeKind.Booked => Booked,
        GameBadgeKind.Update => Update,
        _ => Download,
    };
}

public abstract class GameListViewModel : ViewModelBase
{
    private readonly IGameSelectionService _selection;
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;
    private readonly IGameActionService _actions;

    private IReadOnlyList<Game> _catalogue;
    private IReadOnlyList<InstalledGame> _installed;
    private IReadOnlyList<string> _order;
    private string? _selectedUuid;
    private GameCatalogStrings _strings;
    private bool _hasGames;

    protected GameListViewModel(
        IGameCatalogService catalog,
        IGameRegistry registry,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        INavigationService navigation,
        IGameActionService actions)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(actions);

        _selection = selection;
        _settings = settings;
        _navigation = navigation;
        _actions = actions;

        _catalogue = CatalogPadding.Apply(catalog.Current);
        _installed = registry.Current;
        _order = settings.Launcher.GameOrder;
        _selectedUuid = selection.CurrentGame?.Uuid;
        _strings = GameCatalogStrings.From(localization);

        OpenGame = ReactiveCommand.CreateFromTask<GameTileViewModel>(OpenGameAsync);
        QuickAction = ReactiveCommand.CreateFromTask<GameTileViewModel>(QuickActionAsync);
        PersistOrder = ReactiveCommand.CreateFromTask(PersistOrderAsync);

        Sync();

        this.WhenActivated(disposables =>
        {
            catalog.Games
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(games => { _catalogue = CatalogPadding.Apply(games); Sync(); })
                .DisposeWith(disposables);

            registry.Installed
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(installed => { _installed = installed; Sync(); })
                .DisposeWith(disposables);

            settings.LauncherChanged
                .Select(s => s.GameOrder)
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(order => { _order = order; Sync(); })
                .DisposeWith(disposables);

            selection.Current
                .Select(game => game?.Uuid)
                .DistinctUntilChanged(StringComparer.Ordinal)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(uuid => { _selectedUuid = uuid; ApplySelection(); })
                .DisposeWith(disposables);

            localization.LanguageChanged
                .Select(_ => GameCatalogStrings.From(localization))
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(strings => { Strings = strings; Sync(); })
                .DisposeWith(disposables);

            Observable
                .Merge(OpenGame.ThrownExceptions, QuickAction.ThrownExceptions, PersistOrder.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[catalogue] command failed: {ex}"))
                .DisposeWith(disposables);
        });
    }

    public ObservableCollection<GameTileViewModel> Games { get; } = [];

    public GameCatalogStrings Strings
    {
        get => _strings;
        private set => this.RaiseAndSetIfChanged(ref _strings, value);
    }

    public bool HasGames
    {
        get => _hasGames;
        private set => this.RaiseAndSetIfChanged(ref _hasGames, value);
    }

    public ReactiveCommand<GameTileViewModel, Unit> OpenGame { get; }

    public ReactiveCommand<GameTileViewModel, Unit> QuickAction { get; }

    public ReactiveCommand<Unit, Unit> PersistOrder { get; }

    public void Move(int from, int to)
    {
        if (from == to) return;
        if ((uint)from >= (uint)Games.Count || (uint)to >= (uint)Games.Count) return;

        Games.Move(from, to);
    }

    public int IndexOf(GameTileViewModel tile) => Games.IndexOf(tile);

    private async Task OpenGameAsync(GameTileViewModel tile)
    {
        await _selection.SelectAsync(tile.Uuid).ConfigureAwait(true);
        _navigation.NavigateTo(AppPage.GameHome);
    }

    private async Task QuickActionAsync(GameTileViewModel tile)
    {
        if (!tile.CanQuickAction) return;

        await _selection.SelectAsync(tile.Uuid).ConfigureAwait(true);

        if (tile.Badge == GameBadgeKind.Downloading)
        {
            await _actions.PauseAsync().ConfigureAwait(true);
            return;
        }

        _navigation.NavigateTo(AppPage.GameHome);
        await _actions.InvokeAsync().ConfigureAwait(true);
    }

    private async Task PersistOrderAsync()
    {
        var order = new string[Games.Count];
        for (var i = 0; i < order.Length; i++) order[i] = Games[i].Uuid;

        _order = order;

        await _selection.ReorderAsync(order).ConfigureAwait(true);

        await _settings.UpdateLauncherAsync(s => s with { GameOrder = order }).ConfigureAwait(true);
    }

    private void Sync()
    {
        var ordered = Sort(_catalogue, _order);

        for (var target = 0; target < ordered.Count; target++)
        {
            var game = ordered[target];
            var current = IndexOfUuid(game.Uuid);

            if (current < 0)
            {
                Games.Insert(target, new GameTileViewModel(game.Uuid, game.Theme));
            }
            else if (current != target)
            {
                Games.Move(current, target);
            }

            Games[target].Update(game, FindInstalled(game.Uuid), _strings);
        }

        while (Games.Count > ordered.Count) Games.RemoveAt(Games.Count - 1);

        HasGames = Games.Count > 0;
        ApplySelection();
    }

    private void ApplySelection()
    {
        foreach (var tile in Games)
        {
            tile.IsSelected = string.Equals(tile.Uuid, _selectedUuid, StringComparison.Ordinal);
        }
    }

    private int IndexOfUuid(string uuid)
    {
        for (var i = 0; i < Games.Count; i++)
        {
            if (string.Equals(Games[i].Uuid, uuid, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private InstalledGame? FindInstalled(string uuid)
    {
        foreach (var installed in _installed)
        {
            if (string.Equals(installed.Uuid, uuid, StringComparison.Ordinal)) return installed;
        }

        return null;
    }

    private static List<Game> Sort(IReadOnlyList<Game> games, IReadOnlyList<string> order)
    {
        var sorted = new List<Game>(games);
        if (order.Count == 0 || sorted.Count < 2) return sorted;

        var rank = new Dictionary<string, int>(order.Count, StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

        var index = new Dictionary<string, int>(sorted.Count, StringComparer.Ordinal);
        for (var i = 0; i < sorted.Count; i++) index.TryAdd(sorted[i].Uuid, i);

        sorted.Sort((a, b) =>
        {
            var ra = rank.TryGetValue(a.Uuid, out var x) ? x : int.MaxValue;
            var rb = rank.TryGetValue(b.Uuid, out var y) ? y : int.MaxValue;
            if (ra != rb) return ra.CompareTo(rb);
            return index.GetValueOrDefault(a.Uuid).CompareTo(index.GetValueOrDefault(b.Uuid));
        });

        return sorted;
    }

    protected static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

internal static class CatalogPadding
{
    private static readonly GameState[] States =
    [
        GameState.Installed,
        GameState.Uninstalled,
        GameState.Download,
        GameState.Pause,
        GameState.Queue,
        GameState.Except,
        GameState.Booked,
    ];

    private static readonly int Target = Read();

    public static IReadOnlyList<Game> Apply(IReadOnlyList<Game> games)
    {
        if (Target <= games.Count || games.Count == 0) return games;

        var padded = new List<Game>(Target);
        padded.AddRange(games);

        for (var i = games.Count; i < Target; i++)
        {
            var source = games[i % games.Count];
            var state = States[i % States.Length];

            padded.Add(source with
            {
                Uuid = $"padded-{i:D4}-{source.Uuid}",
                DisplayName = $"{source.DisplayName ?? source.GameName} {i}",
                State = state,
                DownloadState = state is GameState.Download or GameState.Pause
                    ? new DownloadState
                    {
                        Step = DownloadPhase.Download,
                        Progress = new DownloadProgress
                        {
                            To = 32_212_254_720,
                            Value = 32_212_254_720L * ((i * 7 % 100) + 1) / 100,
                        },
                    }
                    : null,
            });
        }

        return padded;
    }

    private static int Read() =>
        int.TryParse(
            Environment.GetEnvironmentVariable("HL_PAD_CATALOG"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var count) && count is > 0 and <= 500
            ? count
            : 0;
}

public sealed class GameRailViewModel : GameListViewModel
{
    private readonly INavigationService _navigation;
    private readonly ObservableAsPropertyHelper<bool> _isAllGamesOpen;

    public GameRailViewModel()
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

    public GameRailViewModel(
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

        _isAllGamesOpen = navigation.Current
            .Select(page => page == AppPage.AllGames)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, nameof(IsAllGamesOpen), initialValue: navigation.CurrentPage == AppPage.AllGames);

        ToggleAllGames = ReactiveCommand.Create(() => _navigation.NavigateTo(
            _navigation.CurrentPage == AppPage.AllGames ? AppPage.GameHome : AppPage.AllGames));

        this.WhenActivated(disposables =>
            ToggleAllGames.ThrownExceptions
                .Subscribe(static ex => Trace.WriteLine($"[rail] command failed: {ex}"))
                .DisposeWith(disposables));
    }

    public bool IsAllGamesOpen => _isAllGamesOpen.Value;

    public ReactiveCommand<Unit, Unit> ToggleAllGames { get; }
}
