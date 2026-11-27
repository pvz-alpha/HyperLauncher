using System.Text.Json;
using HyperSDK.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

public static class GameHomeMcpTools
{
    private static readonly JsonElement ContentInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games. Omit to use the currently selected game.","minLength":1,"maxLength":64}},"additionalProperties":false}
        """);

    public static McpServerTool Create(IGameCatalogService catalog, IGameSelectionService selection,
        ISettingsService settings, ILocalizationService localization, IContentService content) =>
        new JsonMcpTool(new Tool
        {
            Name = "get_game_home_content",
            Description = "Read public home-page media and links for the selected or specified game (optional app_code from list_games) under the active publisher and launcher language without changing GUI selection. Returns static and dynamic wallpaper URLs, carousel banners, right-sidebar entries with QR images and nested links, separate static and dynamic version hotspots (omitting absent layers), announcement tab summaries, and survey/top-up URLs. Credentials are never included; use list_announcements for article titles and IDs.",
            InputSchema = ContentInput,
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = true },
        }, async (arguments, token) =>
        {
            string? requested = null;
            if (arguments is { Count: > 0 } && (arguments.Count != 1 ||
                !arguments.TryGetValue("app_code", out var value) ||
                (requested = GameMcpTools.ReadString(value, 64)) is null))
                return JsonMcpTool.Error("invalid_arguments", "Provide only an optional app_code from list_games.");

            var (update, error) = await McpContentSnapshot.LoadAsync(
                catalog, selection, settings, localization, content, requested, token, requireContent: true)
                .ConfigureAwait(false);
            if (error is not null || update is not { } snapshot) return error!;

            return JsonMcpTool.Result(McpGameHomeContent.From(snapshot),
                GameHomeMcpJsonContext.Default.McpGameHomeContent);
        });
}
