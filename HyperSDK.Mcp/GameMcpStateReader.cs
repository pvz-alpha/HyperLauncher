using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Selection;

namespace HyperSDK.Mcp;

public sealed class GameMcpStateReader(
    IGameCatalogService catalog,
    IGameRegistry registry,
    IGameSelectionService selection,
    ISettingsService settings,
    IGameProcessLauncher processes,
    GameActionService actions,
    PreDownloadService preDownload)
{
    public McpGame[] ListGames()
    {
        // 单次读取启动器设置快照，确保发行方与游戏排序来自同一状态。
        var launcher = settings.Launcher;
        var publisher = McpPublisher.Name(launcher.Publisher);
        var selected = selection.CurrentGame?.AppCode;
        return [.. GameOrder.Sort(catalog.Current, launcher.GameOrder).Select(game =>
        {
            var active = registry.Find(game.AppCode)?.InstallPath;
            McpInstallation[] installations = [.. registry.FindAll(game.AppCode).Select(install =>
                new McpInstallation(install.InstallPath, install.Version, install.ChannelId,
                    GameMcpTools.SameInstallPath(active, install.InstallPath)))];
            return new McpGame(game.AppCode, game.DisplayName ?? game.GameName ?? game.AppCode,
                publisher, game.AppCode == selected, installations)
            {
                ProductName = KnownGames.ByAppCode(game.AppCode)?.ProductName,
            };
        })];
    }

    /// <summary>并行刷新指定游戏的正式更新与预下载可用性，供跨宿主状态查询复用。</summary>
    public Task RefreshGameAsync(string appCode, CancellationToken cancellationToken) =>
        Task.WhenAll(actions.RefreshAsync(appCode, cancellationToken), preDownload.RefreshAsync(appCode, cancellationToken));

    public McpGameState? ReadGameState(string appCode, McpOperationResult? lastRequest = null)
    {
        if (catalog.Find(appCode) is not { } game) return null;
        appCode = game.AppCode;
        var installed = registry.Find(appCode);
        var main = actions.GetStatus(appCode);
        var pre = preDownload.GetStatus(appCode);
        return new(appCode, StateName(main.State), StateName(pre.State), installed?.InstallPath, installed?.Version,
            processes.IsRunning(appCode), FormatProgress(main.Progress), FormatProgress(pre.Progress))
        {
            UpdateStatus = StateName(actions.GetUpdateStatus(appCode)),
            LastRequest = lastRequest,
        };
    }

    public static string StateName<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private static McpProgress? FormatProgress(DownloadState? state) =>
        state?.Progress is not { } progress ? null : new(StateName(state.Step), progress.Value,
            Math.Max(0, progress.To - progress.From),
            progress.Speed is { } speed && double.IsFinite(speed) ? Math.Max(0, speed) : 0);
}
