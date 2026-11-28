using HyperSDK.Abstractions;
using ModelContextProtocol.Protocol;

namespace HyperSDK.Mcp;

/// <summary>MCP 内部只读加载结果，以非空值结果或结构化失败响应取代可空元组与空值宽容。</summary>
internal readonly union McpLoadResult<T>(T, CallToolResult) where T : struct;

/// <summary>统一读取当前上下文或指定游戏的主页内容快照，避免在多个工具与宿主中重复匹配游戏、发行方与语言。</summary>
public static class McpContentSnapshot
{
    /// <summary>读取当前选中游戏与当前发行方、语言一致的内存快照；不匹配时返回无内容占位快照。</summary>
    public static ContentUpdate ReadCurrent(
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        IContentService content)
    {
        var selected = selection.CurrentGame?.AppCode ?? string.Empty;
        var publisher = settings.Launcher.Publisher;
        var language = localization.Language;
        var update = content.CurrentUpdate;
        return update.AppCode == selected && update.Publisher == publisher &&
               string.Equals(update.Language, language, StringComparison.OrdinalIgnoreCase)
            ? update
            : new(selected, language, null, publisher);
    }

    /// <summary>按可选 app_code 解析主页内容；命中当前快照时直接复用同一实例，否则通过 SDK 预取而不切换界面选择。</summary>
    internal static async ValueTask<McpLoadResult<ContentUpdate>> LoadAsync(
        IGameCatalogService catalog,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        IContentService content,
        string? requestedAppCode,
        CancellationToken token,
        bool requireContent = true)
    {
        var target = requestedAppCode ?? selection.CurrentGame?.AppCode;
        if (string.IsNullOrWhiteSpace(target))
            return JsonMcpTool.Error("no_game_selected", "Select a game or provide an app_code from list_games.");
        if (catalog.Find(target) is not { } game)
            return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games for the active publisher.");

        var publisher = settings.Launcher.Publisher;
        var language = localization.Language;
        var snapshot = content.CurrentUpdate;
        if (snapshot.AppCode == game.AppCode && snapshot.Publisher == publisher &&
            string.Equals(snapshot.Language, language, StringComparison.OrdinalIgnoreCase) &&
            snapshot.Content is not null)
        {
            return snapshot;
        }

        var page = await content.PreloadAsync(game.AppCode, language, token).ConfigureAwait(false);

        // 预取不改变选择；等待期间若请求的上下文已变化，要求调用方重新查询。
        if (settings.Launcher.Publisher != publisher ||
            !string.Equals(localization.Language, language, StringComparison.OrdinalIgnoreCase) ||
            (requestedAppCode is null && selection.CurrentGame?.AppCode != game.AppCode))
        {
            return JsonMcpTool.Error("state_changed", "The game, publisher, or language changed. Query again.");
        }

        if (page is null && requireContent)
        {
            return JsonMcpTool.Error("content_unavailable",
                "Home-page content is unavailable in the active language and publisher.");
        }

        return new ContentUpdate(game.AppCode, language, page, publisher);
    }
}
