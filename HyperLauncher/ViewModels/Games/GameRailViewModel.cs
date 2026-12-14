using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Shell;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Selection;
using CacheMode = HyperSDK.Api.CacheMode;

namespace HyperLauncher.ViewModels.Games;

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

/// <summary>左栏和全部游戏页共享的游戏磁贴展示状态。</summary>
public sealed class GameTileViewModel(string appCode, GameTheme? theme) : ReactiveObject
{
    private string _displayName = "";
    private string _badgeLabel = "";
    private string _actionLabel = "";
    private string _sizeText = "";
    private string _progressText = "";

    public string AppCode { get; } = appCode;

    public GameTheme? Theme { get; } = theme;

    public IBrush Accent { get; } = GameArtwork.Accent(theme);

    public IImage? Icon => RemoteIcon ?? GameArtwork.Icon(Theme);

    internal IImage? RemoteIcon
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            this.RaisePropertyChanged(nameof(Icon));
            this.RaisePropertyChanged(nameof(HasIcon));
        }
    }

    public IImage? Cover => RemoteCover ?? GameArtwork.Cover(Theme, CoverLanguage);

    internal string CoverLanguage
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged(nameof(Cover));
            this.RaisePropertyChanged(nameof(HasCover));
        }
    } = "zh-cn";

    internal IImage? RemoteCover
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            this.RaisePropertyChanged(nameof(Cover));
            this.RaisePropertyChanged(nameof(HasCover));
        }
    }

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
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasTransferState));
            this.RaisePropertyChanged(nameof(ShowRailStatusIcon));
            this.RaisePropertyChanged(nameof(IsRailQueued));
        }
    }

    public bool HasTransferState => Badge is GameBadgeKind.Downloading or GameBadgeKind.Paused or
        GameBadgeKind.Queued or GameBadgeKind.Error;

    public bool ShowRailStatusIcon => HasTransferState && Badge != GameBadgeKind.Downloading;

    public bool IsRailQueued => Badge == GameBadgeKind.Queued;

    public bool ShowRailProgress
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ShowRailDownloadArrow
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ShowBookingMark
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string RailTooltip
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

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
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public IBrush? BadgeFill
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public IBrush? BadgeStroke
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public double BadgeStrokeThickness
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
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
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool HasProgress
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => this.RaiseAndSetIfChanged(ref _progressText, value);
    }

    public bool IsSelected
    {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsPreviewed
    {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanQuickAction
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    internal bool IsPreDownload { get; private set; }

    internal void Update(Game game, InstalledGame? installed, GameCatalogStrings strings, GameUpdateStatus update)
    {
        DisplayName = FirstNonEmpty(game.DisplayName, game.GameName, game.AppCode);
        Monogram = DisplayName.Length > 0 ? DisplayName[..1] : "?";

        Badge = Classify(game, installed, update);
        IsPreDownload = game.IsPreDownload == true;
        var phase = Badge == GameBadgeKind.Downloading ? game.DownloadState?.Step : null;
        var working = phase is { } activePhase and not DownloadPhase.Download ? strings.Working(activePhase) : null;
        BadgeLabel = working ?? strings.Badge(Badge);
        ActionLabel = working ?? strings.Action(Badge);
        CanQuickAction = working is null && Badge is not (GameBadgeKind.Booked or GameBadgeKind.Queued);
        ApplyBadgePaint(Badge);

        var progress = game.DownloadState?.Progress;
        ShowRailProgress = HasTransferState && progress is not null;
        ShowRailDownloadArrow = Badge == GameBadgeKind.Downloading && game.DownloadState?.Step == DownloadPhase.Download;
        ShowBookingMark = game.State == GameState.BookedDownloadableMark;
        RailTooltip = ShowBookingMark
            ? strings.BookingReady.Replace("%1", DisplayName, StringComparison.Ordinal)
            : DisplayName;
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

    private static GameBadgeKind Classify(Game game, InstalledGame? installed, GameUpdateStatus update) => game.State switch
    {
        GameState.Download => GameBadgeKind.Downloading,
        GameState.Queue => GameBadgeKind.Queued,
        GameState.Pause => GameBadgeKind.Paused,
        GameState.Except => GameBadgeKind.Error,
        GameState.Booked or GameState.BookedDownloadable or GameState.BookedDownloadableMark => GameBadgeKind.Booked,

        GameState.Installed when installed is { NeedsRepair: true } || update == GameUpdateStatus.UpdateAvailable => GameBadgeKind.Update,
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

    private static readonly Dictionary<string, IImage?> Cache = [with(StringComparer.Ordinal)];

    public static IImage? Icon(GameTheme? theme) =>
        Folder(theme) is { } folder
            ? Resolve("HlGameIcon" + Suffix(theme), $"{folder}/icon-official.png", decodeWidth: 0)
            : null;

    public static IImage? Cover(GameTheme? theme, string language)
    {
        if (Folder(theme) is not { } folder) return null;
        var localized = new Uri($"avares://HyperLauncher/Assets/Games/{folder}/cover-{language}.webp");
        return ArtworkCache.GetEmbedded(localized, CoverDecodeWidth)
            ?? Resolve("HlGameCover" + Suffix(theme) + "ZhCn", $"{folder}/cover-zh-cn.webp", CoverDecodeWidth);
    }

    public static Uri? CatalogBackgroundUri(GameTheme? theme) => theme switch
    {
        GameTheme.Arknights => new Uri("avares://HyperLauncher/Assets/Games/arknights/catalog-background.webp"),
        _ when Folder(theme) is { } folder => new Uri($"avares://HyperLauncher/Assets/Games/{folder}/background.webp"),
        _ => null,
    };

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

    private static Bitmap? FromAsset(string relativePath, int decodeWidth)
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
    private readonly string _checking;
    private readonly string _decompressing;
    private readonly string _installing;

    private GameCatalogStrings(ILocalizationService loc)
    {
        AllGames = loc["allGames"];
        Back = loc["back"];
        Empty = loc["404"];

        Installed = Optional(loc, "allGames.state.installed");           
        NotInstalled = Optional(loc, "allGames.state.not_installed");    
        Booked = loc["mainBtn.normal.booked"];
        BookingReady = loc["gameState.booked_downloadable_mark"];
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
        _checking = loc["download.checking_game_complete"];
        _decompressing = loc["download.decompressing"];
        _installing = loc["download.installing"];
    }

    public string AllGames { get; }
    public string Back { get; }
    public string Empty { get; }

    public string Installed { get; }
    public string NotInstalled { get; }
    public string Booked { get; }
    public string BookingReady { get; }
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

    public string Working(DownloadPhase phase) => phase switch
    {
        DownloadPhase.Check or DownloadPhase.GameCompleteCheck => _checking,
        DownloadPhase.Decompress => _decompressing,
        _ => _installing,
    };
}

/// <summary>
/// 游戏集合的共享基类，负责把注册表变化映射为磁贴、当前选择与可持久化顺序。
/// </summary>
public abstract class GameListViewModel : ViewModelBase
{
    private readonly IGameSelectionService _selection;
    private readonly INavigationService _navigation;
    private readonly GameActionService _actions;
    private readonly IPreDownloadService _preDownload;
    private readonly GamePrimaryActionFlow _primaryAction;

    private IReadOnlyList<Game> _catalogue;
    private IReadOnlyList<InstalledGame> _installed;
    private IReadOnlyList<string> _order;
    private string? _selectedAppCode;
    private GameCatalogStrings _strings;
    protected GameListViewModel(
        IGameCatalogService catalog,
        IGameRegistry registry,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        INavigationService navigation,
        GameActionService actions, IPreDownloadService preDownload, GamePrimaryActionFlow primaryAction)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(actions);

        _selection = selection;
        _navigation = navigation;
        _actions = actions;
        _preDownload = preDownload;
        _primaryAction = primaryAction;

        _catalogue = CatalogPadding.Apply(catalog.Current);
        _installed = registry.Current;
        _order = settings.Launcher.GameOrder;
        _selectedAppCode = selection.CurrentGame?.AppCode;
        _strings = GameCatalogStrings.From(localization);

        OpenGame = ReactiveCommand.CreateFromTask<GameTileViewModel>(OpenGameAsync);
        QuickAction = ReactiveCommand.CreateFromTask<GameTileViewModel>(QuickActionAsync);
        PersistOrder = ReactiveCommand.CreateFromTask(PersistOrderAsync);

        Sync();

        this.WhenActivated(disposables =>
        {
            catalog.Games
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(games => { _catalogue = CatalogPadding.Apply(games); Sync(); })
                .DisposeWith(disposables);

            registry.Installed
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(installed => { _installed = installed; Sync(); })
                .DisposeWith(disposables);

            actions.Presentation
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Sync())
                .DisposeWith(disposables);

            settings.LauncherChanged
                .Select(s => s.GameOrder)
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(order => { _order = order; Sync(); })
                .DisposeWith(disposables);

            selection.Current
                .Select(game => game?.AppCode)
                .DistinctUntilChanged(StringComparer.Ordinal)
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(appCode => { _selectedAppCode = appCode; ApplySelection(); })
                .DisposeWith(disposables);

            localization.LanguageChanged
                .Select(_ => GameCatalogStrings.From(localization))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(strings => { Strings = strings; Sync(); })
                .DisposeWith(disposables);

            Signal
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
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<GameTileViewModel, RxVoid> OpenGame { get; }

    public ReactiveCommand<GameTileViewModel, RxVoid> QuickAction { get; }

    public ReactiveCommand<RxVoid, RxVoid> PersistOrder { get; }

    public void Move(int from, int to)
    {
        if (from == to) return;
        if ((uint)from >= (uint)Games.Count || (uint)to >= (uint)Games.Count) return;

        Games.Move(from, to);
    }

    public int IndexOf(GameTileViewModel tile) => Games.IndexOf(tile);

    private async Task OpenGameAsync(GameTileViewModel tile)
    {
        await _selection.SelectAsync(tile.AppCode).ConfigureAwait(true);
        _navigation.NavigateTo(AppPage.GameHome);
    }

    private async Task QuickActionAsync(GameTileViewModel tile)
    {
        if (!tile.CanQuickAction) return;

        var pause = tile.Badge == GameBadgeKind.Downloading;
        var preDownload = tile.IsPreDownload;
        await _selection.SelectAsync(tile.AppCode).ConfigureAwait(true);
        if (_selection.CurrentGame is not { } game || game.AppCode != tile.AppCode) return;

        if (pause)
        {
            if (preDownload) await _preDownload.PauseAsync().ConfigureAwait(true);
            else await _actions.PauseAsync().ConfigureAwait(true);
            return;
        }

        _navigation.NavigateTo(AppPage.GameHome);
        if (preDownload) await _primaryAction.InvokePreDownloadAsync().ConfigureAwait(true);
        else
        {
            // 从目录切到此前未打开的游戏时，等该游戏的更新或暂停状态完成读取后再分派。
            await _actions.RefreshAsync(game.AppCode).ConfigureAwait(true);
            await _primaryAction.InvokeAsync(game).ConfigureAwait(true);
        }
    }

    protected async Task<RxVoid> RefreshInstalledGamesAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(_installed.Select(g => _actions.RefreshAsync(g.AppCode, cancellationToken))).ConfigureAwait(true);
        if (!cancellationToken.IsCancellationRequested) Sync();
        return RxVoid.Default;
    }

    private async Task PersistOrderAsync()
    {
        var order = new string[Games.Count];
        for (var i = 0; i < order.Length; i++) order[i] = Games[i].AppCode;

        _order = order;
        await _selection.ReorderAsync(order).ConfigureAwait(true);
    }

    private void Sync()
    {
        var ordered = GameOrder.Sort(_catalogue, _order);

        for (var target = 0; target < ordered.Count; target++)
        {
            var game = ordered[target];
            var current = IndexOfAppCode(game.AppCode);

            if (current < 0)
            {
                Games.Insert(target, new GameTileViewModel(game.AppCode, game.Theme));
            }
            else if (current != target)
            {
                Games.Move(current, target);
            }

            Games[target].Update(game, FindInstalled(game.AppCode), _strings, _actions.GetUpdateStatus(game.AppCode));
        }

        while (Games.Count > ordered.Count) Games.RemoveAt(Games.Count - 1);

        HasGames = Games.Count > 0;
        ApplySelection();
    }

    private void ApplySelection()
    {
        foreach (var tile in Games)
        {
            tile.IsSelected = string.Equals(tile.AppCode, _selectedAppCode, StringComparison.Ordinal);
        }
    }

    private int IndexOfAppCode(string appCode)
    {
        for (var i = 0; i < Games.Count; i++)
        {
            if (string.Equals(Games[i].AppCode, appCode, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private InstalledGame? FindInstalled(string appCode)
    {
        foreach (var installed in _installed)
        {
            if (string.Equals(installed.AppCode, appCode, StringComparison.Ordinal)) return installed;
        }

        return null;
    }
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
                AppCode = $"padded-{i:D4}-{source.AppCode}",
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

/// <summary>左侧游戏栏专用投影，维持紧凑列宽和当前游戏高亮。</summary>
public sealed class GameRailViewModel : GameListViewModel
{
    private static readonly TimeSpan IconRefreshInterval = TimeSpan.FromMinutes(5);
    private readonly INavigationService _navigation;
    private readonly ObservableAsPropertyHelper<bool> _isAllGamesOpen;
    private readonly ObservableAsPropertyHelper<bool> _useMotion;

    public GameRailViewModel(
        IGameCatalogService catalog,
        IGameRegistry registry,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        INavigationService navigation,
        GameActionService actions, IPreDownloadService preDownload, GamePrimaryActionFlow primaryAction,
        IContentService content, MediaFileCache mediaCache)
        : base(catalog, registry, selection, settings, localization, navigation, actions, preDownload, primaryAction)
    {
        _navigation = navigation;

        _isAllGamesOpen = navigation.Current
            .Select(page => page == AppPage.AllGames)
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(IsAllGamesOpen), initialValue: navigation.CurrentPage == AppPage.AllGames);

        _useMotion = settings.LauncherChanged
            .Select(static launcher => !Motion.IsReduced(launcher.ReduceMotion))
            .DistinctUntilChanged()
            .ObserveOn(AvaloniaScheduler.Instance)
            .ToProperty(this, nameof(UseMotion), initialValue: !Motion.IsReduced(settings.Launcher.ReduceMotion));

        ToggleAllGames = ReactiveCommand.Create(() => _navigation.NavigateTo(
            _navigation.CurrentPage == AppPage.AllGames ? AppPage.GameHome : AppPage.AllGames));

        this.WhenActivated(disposables =>
        {
            ToggleAllGames.ThrownExceptions
                .Subscribe(static ex => Trace.WriteLine($"[rail] command failed: {ex}"))
                .DisposeWith(disposables);

            catalog.Games
                .Select(static games => games.Where(static game => game.IsGame != false)
                    .Select(static game => game.AppCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())
                .DistinctUntilChangedBy(static codes => string.Join(',', codes), StringComparer.Ordinal)
                .CombineLatest(localization.LanguageChanged,
                    settings.LauncherChanged.Select(static launcher => launcher.Publisher).DistinctUntilChanged(),
                    static (codes, language, publisher) => (codes, language, publisher))
                .ObserveOn(AvaloniaScheduler.Instance)
                .Select(request => ObserveIcons(content, mediaCache, request.codes, request.language.ToLowerInvariant())
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .StartWith((IReadOnlyDictionary<string, IImage>?)new Dictionary<string, IImage>()))
                .SwitchTo()
                .Subscribe(icons =>
                {
                    if (icons is null) return;
                    foreach (var tile in Games)
                        tile.RemoteIcon = icons.GetValueOrDefault(tile.AppCode);
                }, static ex => Trace.WriteLine($"[rail] game icons: {ex.GetType().Name}"))
                .DisposeWith(disposables);
        });
    }

    public bool IsAllGamesOpen => _isAllGamesOpen.Value;

    public bool UseMotion => _useMotion.Value;

    public ReactiveCommand<RxVoid, RxVoid> ToggleAllGames { get; }

    private static IObservable<IReadOnlyDictionary<string, IImage>?> ObserveIcons(
        IContentService content, MediaFileCache mediaCache, string[] appCodes, string language)
    {
        if (appCodes.Length == 0) return Signal.Empty<IReadOnlyDictionary<string, IImage>?>();

        var cached = Signal.FromAsync(token => LoadIconsAsync(content, mediaCache, appCodes, language, CacheMode.CacheOnly, token));
        var refresh = Signal.Interval(IconRefreshInterval, TaskPoolSequencer.Instance)
            .Select(static _ => RxVoid.Default)
            .StartWith(RxVoid.Default)
            .Select(_ => Signal.FromAsync(token => LoadIconsAsync(content, mediaCache, appCodes, language, CacheMode.Refresh, token)))
            .SwitchTo();
        return cached.Concat(refresh);
    }

    private static async Task<IReadOnlyDictionary<string, IImage>?> LoadIconsAsync(
        IContentService content, MediaFileCache mediaCache, string[] appCodes, string language, CacheMode cacheMode,
        CancellationToken cancellationToken)
    {
        var urls = await content.LoadGameIconsAsync(appCodes, language, cacheMode, cancellationToken).ConfigureAwait(false);
        if (urls is null) return null;

        var loaded = await Task.WhenAll(urls.Select(async pair =>
            (pair.Key, Image: await ArtworkCache.GetRemoteAsync(mediaCache, pair.Value, 96, cancellationToken)
                .ConfigureAwait(false)))).ConfigureAwait(false);
        var icons = new Dictionary<string, IImage>(StringComparer.Ordinal);
        foreach (var (code, image) in loaded)
        {
            if (image is not null) icons.Add(code, image);
        }
        return icons;
    }
}
