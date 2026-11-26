using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public sealed class OfficialGameCatalogSource(
    LauncherApiClient api, BootstrapContext bootstrap, IGameRegistry? registry = null,
    LauncherApiClient? globalApi = null, ISettingsService? settings = null) : IGameCatalogSource
{
    private const string StoppedGamesKind = "batch_get_latest_game";
    private const string LauncherActionsKind = "batch_get_launcher_action";

    public async Task<IReadOnlyList<Game>?> FetchAsync(CancellationToken cancellationToken = default)
    {
        var supported = BuiltInGameCatalogSource.Games;
        if (registry is null || globalApi is null)
            return await FetchRegionAsync(api, bootstrap.AppCode, supported, cancellationToken).ConfigureAwait(false);

        var china = new List<Game>(supported.Count);
        var global = new List<Game>();
        var publisher = settings?.Launcher.Publisher ?? LauncherRegion.China;
        foreach (var game in supported)
        {
            var install = registry.Find(game.AppCode);
            var region = install is null ? publisher : GameChannel.Find(install.Channel, install.SubChannel)?.Region;
            if (region == LauncherRegion.Global)
                global.Add(game);
            else
                china.Add(game);
        }

        var responses = await Task.WhenAll(
            FetchRegionAsync(api, bootstrap.AppCode, china, cancellationToken),
            FetchRegionAsync(globalApi, GameChannel.Gryphline.LauncherAppCode, global, cancellationToken))
            .ConfigureAwait(false);
        var byCode = responses.SelectMany(static result => result).ToDictionary(static game => game.AppCode, StringComparer.Ordinal);
        return [.. supported.Select(game => byCode.GetValueOrDefault(game.AppCode, game))];
    }

    private static async Task<IReadOnlyList<Game>> FetchRegionAsync(
        LauncherApiClient api, string launcherAppCode, IReadOnlyList<Game> games, CancellationToken cancellationToken)
    {
        var publisher = api.Options.Region;
        var mapped = games.Select(game => (Game: game, WireCode: KnownGames.PublisherAppCode(game.AppCode, publisher)))
            .Where(static item => item.WireCode is not null).ToArray();
        if (mapped.Length == 0) return games;

        var appCodes = mapped.Select(static item => item.WireCode!).ToArray();
        NativeProxyResponseEnvelope? result = null;
        try
        {
            result = await api.SendNativeBatchAsync(new NativeProxyEnvelope
            {
                ProxyRequests =
                [
                    new() { Kind = StoppedGamesKind, GetStoppedGames = new(appCodes) },
                    new() { Kind = LauncherActionsKind, GetLauncherActions = new(appCodes, launcherAppCode) },
                ],
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LauncherApiException or HttpRequestException or IOException or System.Text.Json.JsonException)
        {
        }

        var responses = result?.ProxyResponses ?? [];
        var stopped = responses.FirstOrDefault(static response => response.Kind == StoppedGamesKind)?.StoppedGames?.Games;
        var actions = responses.FirstOrDefault(static response => response.Kind == LauncherActionsKind)?.LauncherActions?.Games;
        // 停服响应只使用映射的键；未返回映射时保留上次判定。
        return [.. mapped.Select(item => item.Game with
        {
            AvailabilityPublisher = publisher,
            ServiceStopped = stopped?.ContainsKey(item.WireCode!),
            LauncherAccess = actions?.GetValueOrDefault(item.WireCode!)?.Action is >= 0 and <= 2 and int action
                ? (LauncherGameAccess)action : null,
        })];
    }
}
