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
            Description = """
                Get current launcher home-page artwork and links for a game. For a named game, look up its app_code with list_games and pass it here. Omitting app_code uses the selected game. The active publisher and launcher language determine the content; this read does not change the selection.
                Use wallpapers.static_image_url and wallpapers.dynamic_video_url for the static wallpaper image and dynamic wallpaper video. Use version_hotspots.static and version_hotspots.dynamic for each wallpaper mode's version logo (logo_url), hotspot button image (button_url), and hover image (button_hover_url). An absent layer has no supplied assets.
                Use carousel.banners[].image_url for home-page announcement banner images. Use list_announcements for article titles and IDs.
                Use media_sidebar for social platforms and other right-sidebar entries. The media field identifies the platform. For a count of clickable destinations, include nonempty jump_url fields on entries and their labels[], excluding QR-only pictures. Distinguish social platforms from customer service and game-tool menus. Also returns announcement tab summaries, catalogue artwork, and survey/top-up URLs.
                """,
            InputSchema = ContentInput,
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = true },
        }, async (arguments, token) =>
        {
            string? requested = null;
            if (arguments is { Count: > 0 } && (arguments.Count != 1 ||
                !arguments.TryGetValue("app_code", out var value) ||
                (requested = GameMcpTools.ReadString(value, 64)) is null))
                return JsonMcpTool.Error("invalid_arguments", "Provide only an optional app_code from list_games.");

            return await McpContentSnapshot.LoadAsync(
                    catalog, selection, settings, localization, content, requested, token, requireContent: true)
                .ConfigureAwait(false) switch
            {
                ContentUpdate snapshot => JsonMcpTool.Result(McpGameHomeContent.From(snapshot),
                    GameHomeMcpJsonContext.Default.McpGameHomeContent),
                CallToolResult error => error,
            };
        });
}
