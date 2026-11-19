using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public sealed class OfficialGameCatalogSource(LauncherApiClient api, BootstrapContext bootstrap) : IGameCatalogSource
{
    private const string StoppedGamesKind = "batch_get_latest_game";
    private const string LauncherActionsKind = "batch_get_launcher_action";

    public async Task<IReadOnlyList<Game>?> FetchAsync(CancellationToken cancellationToken = default)
    {
        var supported = BuiltInGameCatalogSource.Games;
        var appCodes = supported.Select(static game => game.AppCode).ToArray();
        var result = await api.SendNativeBatchAsync(new NativeProxyEnvelope
        {
            ProxyRequests =
            [
                new() { Kind = StoppedGamesKind, GetStoppedGames = new(appCodes) },
                new() { Kind = LauncherActionsKind, GetLauncherActions = new(appCodes, bootstrap.AppCode) },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var responses = result?.ProxyResponses ?? [];
        var stopped = responses.FirstOrDefault(static response => response.Kind == StoppedGamesKind)?.StoppedGames?.Games;
        var actions = responses.FirstOrDefault(static response => response.Kind == LauncherActionsKind)?.LauncherActions?.Games;
        if (stopped is null && actions is null) return null;

        // 停服响应只使用映射的键；未返回映射时保留上次判定。
        return [.. supported.Select(game => game with
        {
            ServiceStopped = stopped?.ContainsKey(game.AppCode),
            LauncherAccess = actions?.GetValueOrDefault(game.AppCode)?.Action is >= 0 and <= 2 and int action
                ? (LauncherGameAccess)action : null,
        })];
    }
}
