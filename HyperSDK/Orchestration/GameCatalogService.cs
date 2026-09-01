using System.Text.Json;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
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
            Uuid = "arknights",
            AppCode = "GzD1CpaWgmSq1wew",
            GameName = "Arknights",
            DisplayName = "明日方舟",
            Theme = GameTheme.Arknights,
            State = GameState.Uninstalled,
            IsGame = true,
        },
        new Game
        {
            Uuid = "endfield",
            AppCode = "6LL0KJuqHBVz33WK",
            GameName = "Endfield",
            DisplayName = "明日方舟：终末地",
            Theme = GameTheme.Endfield,
            State = GameState.Uninstalled,
            IsGame = true,
        },
        new Game
        {
            Uuid = "popucom",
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

    private readonly Dictionary<string, LiveState> _live = new(StringComparer.Ordinal);

    private IReadOnlyList<Game> _offered;

    private IDisposable? _registrySubscription;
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
    }

    public IObservable<IReadOnlyList<Game>> Games => _games;

    public IReadOnlyList<Game> Current => _games.Value;

    public Game? Find(string uuid)
    {
        foreach (var game in _games.Value)
        {
            if (string.Equals(game.Uuid, uuid, StringComparison.Ordinal)) return game;
        }

        return null;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Game>? fetched;
        try
        {
            fetched = await _source.FetchAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {

            return;
        }

        if (fetched is null || fetched.Count == 0) return;

        lock (_gate) _offered = fetched;

        await SaveCacheAsync(fetched, cancellationToken).ConfigureAwait(false);
        Republish();
    }

    public void ReportGameState(string uuid, GameState state, DownloadState? download, bool isPreDownload = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uuid);

        lock (_gate)
        {
            if (download is null && state is GameState.Installed or GameState.Uninstalled)
                _live.Remove(uuid);
            else
                _live[uuid] = new LiveState(state, download, isPreDownload);
        }

        Republish();
    }

    private void Republish()
    {
        if (_disposed) return;
        _games.OnNext(Merge());
    }

    private IReadOnlyList<Game> Merge()
    {
        IReadOnlyList<Game> offered;
        Dictionary<string, LiveState> live;

        lock (_gate)
        {
            offered = _offered;
            live = new Dictionary<string, LiveState>(_live, StringComparer.Ordinal);
        }

        var merged = new List<Game>(offered.Count);

        foreach (var game in offered)
        {
            var installed = _registry.Find(game.Uuid);
            var hasLive = live.TryGetValue(game.Uuid, out var reading);

            var state = hasLive
                ? reading.State
                : installed is null ? GameState.Uninstalled : GameState.Installed;

            merged.Add(game with
            {
                State = state,
                DownloadState = hasLive ? reading.Download : null,
                IsPreDownload = hasLive && reading.IsPreDownload ? true : null,
            });
        }

        return Order(merged);
    }

    private IReadOnlyList<Game> Order(List<Game> games)
    {
        var order = _settings?.Launcher.GameOrder;
        if (order is not { Count: > 0 }) return games;

        var rank = new Dictionary<string, int>(order.Count, StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

        return [.. games
            .Select((game, index) => (game, index))
            .OrderBy(entry => rank.TryGetValue(entry.game.Uuid, out var r) ? r : int.MaxValue)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.game)];
    }

    //private static IReadOnlyList<Game> NormalizeIdentities(IReadOnlyList<Game> games)
    //{
    //    var normalized = new List<Game>(games.Count);
    //    foreach (var game in games)
    //    {
    //        var known = KnownGames.ByUuid(game.Uuid);
    //        normalized.Add(known is null ? game : game with { AppCode = known.AppCode });
    //    }

    //    return normalized;
    //}

    private static string? CachePathFor(BootstrapContext? bootstrap) =>
        bootstrap?.DataDirectory is { Length: > 0 } dir
            ? Path.Combine(Path.GetFullPath(dir), "catalog.json")
            : null;

    private IReadOnlyList<Game>? LoadCache()
    {
        if (_cachePath is null || !File.Exists(_cachePath)) return null;

        try
        {
            var bytes = File.ReadAllBytes(_cachePath);
            if (bytes.Length == 0) return null;

            var games = JsonSerializer.Deserialize(bytes, HyperSdkJsonContext.Default.IReadOnlyListGame);
            return games is { Count: > 0 } ? games : null;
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

            var clean = new List<Game>(games.Count);
            foreach (var game in games) clean.Add(game with { DownloadState = null, IsPreDownload = null });

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                (IReadOnlyList<Game>)clean, HyperSdkJsonContext.Default.IReadOnlyListGame);

            await DurableFile.WriteAllBytesAtomicAsync(_cachePath, bytes, ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _registrySubscription?.Dispose();
        _registrySubscription = null;
        _games.Dispose();
    }

    private readonly record struct LiveState(GameState State, DownloadState? Download, bool IsPreDownload);
}
