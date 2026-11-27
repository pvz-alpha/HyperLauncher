using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Orchestration;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

/// <summary>聚合可跨宿主复用的核心游戏、版本清单、维护与主页内容 MCP 工具，供 GUI 或其他宿主统一装配。</summary>
public sealed class GameMcpToolset(
    IGameCatalogService catalog,
    IGameRegistry registry,
    IGameSelectionService selection,
    ISettingsService settings,
    ILocalizationService localization,
    IContentService content,
    LiveGameContentResolver versions,
    GameActionService actions,
    PreDownloadService preDownload)
{
    public IReadOnlyList<McpServerTool> Create(
        IGameMcpOperations operations,
        McpToolDispatch? orderDispatch = null,
        Func<string, CancellationToken, Task<McpOperationResult>>? createShortcut = null)
    {
        ArgumentNullException.ThrowIfNull(operations);

        return
        [
            .. GameMcpTools.Create(operations),
            GameMcpTools.CreatePreDownloadTool(operations),
            GameMcpTools.CreateResumeTool(operations),
            GameMcpTools.CreatePauseTool(catalog, actions),
            GameMcpTools.CreatePausePreDownloadTool(catalog, preDownload),
            GameMcpTools.CreateOrderTool(catalog, selection, orderDispatch),
            .. GameVersionMcpTools.Create(catalog, registry, settings, versions),
            .. GameMaintenanceMcpTools.Create(operations, createShortcut),
            GameHomeMcpTools.Create(catalog, selection, settings, localization, content),
        ];
    }
}
