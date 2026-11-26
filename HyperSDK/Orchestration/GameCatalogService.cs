using System.Text.Json;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>获取启动器可展示的游戏目录。</summary>
public interface IGameCatalogSource
{

    /// <summary>读取最新游戏目录；不可用时返回 <see langword="null"/>。</summary>
    Task<IReadOnlyList<Game>?> FetchAsync(CancellationToken cancellationToken = default);
}

public sealed class BuiltInGameCatalogSource : IGameCatalogSource
{

    public static IReadOnlyList<Game> Games { get; } =
    [
        new Game
        {
            AppCode = "GzD1CpaWgmSq1wew",
            GameName = "Arknights",
            DisplayName = "明日方舟",
            Theme = GameTheme.Arknights,
            State = GameState.Uninstalled,
            IsGame = true,
        },
        new Game
        {
            AppCode = "6LL0KJuqHBVz33WK",
            GameName = "Endfield",
            DisplayName = "明日方舟：终末地",
            Theme = GameTheme.Endfield,
            State = GameState.Uninstalled,
            IsGame = true,
        },
        new Game
        {
            AppCode = "Vp2jukCCSUGztqli",
            GameName = "POPUCOM",
            DisplayName = "泡姆泡姆",
            Theme = GameTheme.Popucom,
            State = GameState.Uninstalled,
            IsGame = true,
        },
    ];

    public Task<IReadOnlyList<Game>?> FetchAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Game>?>(Games);
}

/// <summary>
/// 合并内置游戏目录、安装探测和运行中状态，向 UI 提供稳定的游戏集合及状态回写入口。
/// </summary>
public sealed class GameCatalogService : IGameCatalogService, IGameStateSink, IDisposable
{
    private readonly IGameCatalogSource _source;
    private readonly IGameRegistry _registry;
    private readonly ISettingsService? _settings;
    private readonly string? _cachePath;
    private readonly StateSignal<IReadOnlyList<Game>> _games;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refresh = new(1);

    private readonly Dictionary<(string AppCode, bool PreDownload), LiveState> _live = [];

    private IReadOnlyList<Game> _offered;

    private IDisposable? _registrySubscription;
    private readonly IDisposable? _publisherSubscription;
    private bool _disposed;

    public GameCatalogService(
        IGameRegistry registry,
        IGameCatalogSource? source = null,
        ISettingsService? settings = null,
        BootstrapContext? bootstrap = null)
    {
        ArgumentNullException.ThrowIfNull(registry);

        _registry = registry;
        _source = source ?? new BuiltInGameCatalogSource();
        _settings = settings;
        _cachePath = CachePathFor(bootstrap);

        _offered = LoadCache() ?? BuiltInGameCatalogSource.Games;
        _games = new StateSignal<IReadOnlyList<Game>>(Merge());

        _registrySubscription = _registry.Installed.Subscribe(_ => Republish());
        _publisherSubscription = _settings?.LauncherChanged.Select(static launcher => launcher.Publisher)
            .DistinctUntilChanged().Skip(1).Subscribe(publisher =>
            {
                Republish();
                _ = RefreshAsync();
            });
    }

    public IObservable<IReadOnlyList<Game>> Games => _games;

    public IReadOnlyList<Game> Current => _games.Value;

    public Game? Find(string appCode)
    {
        appCode = KnownGames.ByIdentifier(appCode)?.AppCode ?? appCode;
        foreach (var game in _games.Value)
        {
            if (string.Equals(game.AppCode, appCode, StringComparison.OrdinalIgnoreCase)) return game;
        }

        return null;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fetched = await _source.FetchAsync(cancellationToken).ConfigureAwait(false);
            if (fetched is not { Count: > 0 } || _disposed) return;

            IReadOnlyList<Game> next;
            lock (_gate)
            {
                var previous = _offered.ToDictionary(static game => game.AppCode, StringComparer.OrdinalIgnoreCase);
                next = [.. NormalizeCatalog(fetched).Select(game =>
                    previous.TryGetValue(game.AppCode, out var old) && old.AvailabilityPublisher == game.AvailabilityPublisher ? game with
                    {
                        ServiceStopped = game.ServiceStopped ?? old.ServiceStopped,
                        LauncherAccess = game.LauncherAccess ?? old.LauncherAccess,
                    } : game)];
                if (_offered.SequenceEqual(next)) return;
                _offered = next;
            }

            Republish();
            await SaveCacheAsync(next, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LauncherApiException or HttpRequestException or IOException or JsonException)
        {
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void ReportGameState(string appCode, GameState state, DownloadState? download, bool isPreDownload = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        appCode = KnownGames.ByIdentifier(appCode)?.AppCode ?? appCode.Trim();

        lock (_gate)
        {
            var key = (appCode, isPreDownload);
            if (download is null && state is GameState.Installed or GameState.Uninstalled)
                _live.Remove(key);
            else
                _live[key] = new LiveState(state, download, isPreDownload);
        }

        Republish();
    }

    private void Republish()
    {
        if (_disposed) return;
        _games.OnNext(Merge());
    }

    private List<Game> Merge()
    {
        IReadOnlyList<Game> offered;
        Dictionary<(string AppCode, bool PreDownload), LiveState> live;

        lock (_gate)
        {
            offered = _offered;
            live = [with(_live)];
        }

        var merged = new List<Game>(offered.Count);

        foreach (var game in offered)
        {
            var appCode = CanonicalAppCode(game.AppCode, game.AppCode);
            if (appCode is null) continue;
            var installed = _registry.Find(appCode);
            var publisher = installed is null ? _settings?.Launcher.Publisher ?? LauncherRegion.China
                : GameChannel.Find(installed.Channel, installed.SubChannel)?.Region ?? LauncherRegion.China;
            var unsupported = installed is null && publisher == LauncherRegion.Global &&
                KnownGames.ByAppCode(appCode) is { GlobalAppCode: null };
            var hasLive = live.TryGetValue((appCode, false), out var reading);
            if (live.TryGetValue((appCode, true), out var preDownload) &&
                (!hasLive || (preDownload.State is GameState.Queue or GameState.Download &&
                              reading.State is not (GameState.Queue or GameState.Download))))
            {
                hasLive = true;
                reading = preDownload;
            }

            var state = hasLive
                ? reading.State
                : installed is null ? GameState.Uninstalled : GameState.Installed;

            merged.Add(game with
            {
                AppCode = appCode,
                ServiceStopped = game.AvailabilityPublisher == publisher ? game.ServiceStopped : null,
                LauncherAccess = unsupported ? LauncherGameAccess.DownloadDisabled
                    : game.AvailabilityPublisher == publisher ? game.LauncherAccess : null,
                State = state,
                DownloadState = hasLive ? reading.Download : null,
                IsPreDownload = hasLive && reading.IsPreDownload ? true : null,
            });
        }

        return Order(merged);
    }

    private List<Game> Order(List<Game> games)
    {
        var order = _settings?.Launcher.GameOrder;
        if (order is not { Count: > 0 }) return games;

        var rank = new Dictionary<string, int>(order.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

        return [.. games
            .Select((game, index) => (game, index))
            .OrderBy(entry => rank.TryGetValue(entry.game.AppCode, out var r) ? r : int.MaxValue)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.game)];
    }

    private static string? CachePathFor(BootstrapContext? bootstrap) =>
        bootstrap?.DataDirectory is { Length: > 0 } dir
            ? Path.Combine(Path.GetFullPath(dir), "catalog.json")
            : null;

    private List<Game>? LoadCache()
    {
        if (_cachePath is null || !File.Exists(_cachePath)) return null;

        try
        {
            var bytes = File.ReadAllBytes(_cachePath);
            if (bytes.Length == 0) return null;

            var games = JsonSerializer.Deserialize(bytes, HyperSdkJsonContext.Default.IReadOnlyListGame);
            var normalized = games is null ? [] : NormalizeCatalog(games);
            return normalized.Count > 0 ? normalized : null;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private async Task SaveCacheAsync(IReadOnlyList<Game> games, CancellationToken ct)
    {
        if (_cachePath is null) return;

        try
        {

            var clean = NormalizeCatalog(games)
                .Select(static game => game with { DownloadState = null, IsPreDownload = null })
                .ToList();

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                (IReadOnlyList<Game>)clean, HyperSdkJsonContext.Default.IReadOnlyListGame);

            await DurableFile.WriteAllBytesAtomicAsync(_cachePath, bytes, ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static List<Game> NormalizeCatalog(IReadOnlyList<Game> games)
    {
        var result = new List<Game>(games.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            var appCode = CanonicalAppCode(game.AppCode, game.AppCode);
            if (appCode is null || !seen.Add(appCode)) continue;
            result.Add(game with { AppCode = appCode });
        }
        return result;
    }

    private static string? CanonicalAppCode(string? appCode, string? fallback)
    {
        var candidate = FirstNonEmpty(appCode, fallback);
        return candidate is null ? null : KnownGames.ByIdentifier(candidate)?.AppCode ?? candidate;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _registrySubscription?.Dispose();
        _registrySubscription = null;
        _publisherSubscription?.Dispose();
        _games.Dispose();
    }

    private readonly record struct LiveState(GameState State, DownloadState? Download, bool IsPreDownload);
}
