using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Orchestration;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

public static class GameMcpTools
{
    private static readonly JsonElement GameInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64}},"required":["app_code"],"additionalProperties":false}
        """);

    private static readonly JsonElement StatusInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},"refresh":{"type":"boolean","description":"Set true to refresh remote update and pre-download availability before reading state. Defaults to false (local state only)."}},"required":["app_code"],"additionalProperties":false}
        """);

    private static readonly JsonElement InstallInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},"install_path":{"type":["string","null"],"description":"Suggested directory for install_game, or the exact active installation path from list_games to guard other operations.","minLength":1,"maxLength":512}},"required":["app_code"],"additionalProperties":false}
        """);

    private static readonly JsonElement OrderInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_codes":{"type":"array","description":"Every canonical app_code from list_games, listed once in the desired display order.","minItems":1,"uniqueItems":true,"items":{"type":"string","minLength":1,"maxLength":64}}},"required":["app_codes"],"additionalProperties":false}
        """);

    private static readonly ToolAnnotations ReadOnly = new() { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = false };
    private static readonly ToolAnnotations ReadRemote = new() { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = true };

    public static IReadOnlyList<McpServerTool> Create(IGameMcpOperations operations) =>
    [
        new JsonMcpTool(new Tool
        {
            Name = "list_games",
            Description = "Find games by localized name or stable product_name ('Arknights', 'Endfield', 'POPUCOM') in the active publisher's catalogue. Returns canonical app_code for other game tools, display order, and selection. For local installation folders, read installations[].path. The current installation has is_active=true; an empty installations list means no registered local copies.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = ReadOnly,
        }, async (arguments, token) =>
        {
            if (arguments is { Count: > 0 })
                return JsonMcpTool.Error("invalid_arguments", "list_games takes no arguments.");
            var games = await operations.ListGamesAsync(token).ConfigureAwait(false);
            return JsonMcpTool.Result(new McpGameListPayload(games), GameMcpInternalJsonContext.Default.McpGameListPayload);
        }),
        CreateStatusTool(operations),
        CreateActionTool("install_game",
            "Request a new installation for app_code from list_games (optional install_path suggests the target directory). HyperLauncher may prompt the user to confirm the directory and disk space. Use get_game_status to track main_progress and last_request.", McpGameAction.Install, operations),
        CreateActionTool("update_game",
            "Request the released update for app_code's active installation (optional install_path guards the expected path). Reuses compatible cached pre-download volumes and downloads missing or damaged volumes; HyperLauncher may ask the user to confirm. Use get_game_status to track progress.", McpGameAction.Update, operations),
        CreateActionTool("launch_game",
            "Start the active registered installation for app_code (optional install_path guards the expected path). A playable game can still be launched while its pre-download is in progress. Use get_game_status to check last_request.", McpGameAction.Launch, operations),
    ];

    public static McpServerTool CreatePreDownloadTool(IGameMcpOperations operations) =>
        CreateActionTool("pre_download_game",
            "Start or resume the offered pre-download for app_code's active installation and keep encrypted patch volumes cached (optional install_path guards the expected path). Use pause_game_pre_download to pause, get_game_status to track pre_download_progress, and update_game after release to apply compatible cached volumes.",
            McpGameAction.PreDownload, operations);

    public static McpServerTool CreateResumeTool(IGameMcpOperations operations) =>
        ForGame("resume_game_download",
            "Resume a paused or interrupted main game download (install or update) for app_code. Use get_game_status to track main_progress, or pre_download_game to resume a pre-download.",
            new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false, OpenWorldHint = true },
            async (appCode, _, token) =>
            {
                var result = await operations.StartAsync(appCode, McpGameAction.ResumeDownload, null, token).ConfigureAwait(false);
                return JsonMcpTool.Result(result);
            });

    public static McpServerTool CreateOrderTool(
        IGameCatalogService catalog,
        IGameSelectionService selection,
        McpToolDispatch? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selection);

        return new JsonMcpTool(new Tool
        {
            Name = "set_game_order",
            Description = "Set the saved display order for all games in the active catalogue. Provide app_codes containing every canonical app_code from list_games exactly once in the desired order.",
            InputSchema = OrderInput,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = true,
                OpenWorldHint = false,
            },
        }, async (arguments, token) =>
        {
            if (arguments is not { Count: 1 } || !arguments.TryGetValue("app_codes", out var value) ||
                value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            {
                return JsonMcpTool.Error("invalid_arguments",
                    "Provide app_codes as a non-empty array containing every canonical app_code from list_games once, with no other arguments.");
            }

            var remaining = catalog.Current.Select(static game => game.AppCode).ToHashSet(StringComparer.Ordinal);
            if (value.GetArrayLength() != remaining.Count)
                return JsonMcpTool.Error("invalid_arguments", "Include every canonical app_code from list_games exactly once.");

            var ordered = new string[remaining.Count];
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (ReadString(item, 64) is not { } appCode || !remaining.Remove(appCode))
                    return JsonMcpTool.Error("invalid_arguments", "Use the exact app_codes from list_games with no duplicates.");

                ordered[index++] = appCode;
            }

            await selection.ReorderAsync(ordered, token).ConfigureAwait(false);
            return JsonMcpTool.Result(new McpOperationResult("ok"));
        }, dispatch);
    }

    public static McpServerTool CreatePauseTool(IGameCatalogService catalog, GameActionService actions) =>
        CreatePauseTool("pause_game_download",
            "Pause an active or queued main game download (install or update) for app_code. Use resume_game_download to resume, or pause_game_pre_download to pause a pre-download.",
            catalog, actions.PauseGameAsync, "Only queued or actively downloading main tasks can be paused.");

    public static McpServerTool CreatePausePreDownloadTool(IGameCatalogService catalog, PreDownloadService preDownload) =>
        CreatePauseTool("pause_game_pre_download",
            "Pause an active or queued pre-download for app_code and retain its downloaded data. Use pre_download_game to resume it.",
            catalog, preDownload.PauseGameAsync, "Only queued or actively downloading pre-download tasks can be paused.");

    private static McpServerTool CreatePauseTool(string name, string description, IGameCatalogService catalog,
        Func<string, CancellationToken, Task<bool>> pause, string invalidState) =>
        ForGame(name, description, new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false },
            async (appCode, _, token) =>
            {
                if (catalog.Find(appCode) is not { } game)
                    return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.");

                return await pause(game.AppCode, token).ConfigureAwait(false)
                    ? JsonMcpTool.Result(new McpOperationResult("paused"))
                    : JsonMcpTool.Error("invalid_state", invalidState);
            });

    public static bool SameInstallPath(string? left, string? right) =>
        left is not null && right is not null && NormalizeInstallPath(left) is { } path &&
        string.Equals(path, NormalizeInstallPath(right), StringComparison.OrdinalIgnoreCase);

    public static string? NormalizeInstallPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    public static McpServerTool ForGame(
        string name, string description, ToolAnnotations annotations,
        Func<string, string?, CancellationToken, ValueTask<CallToolResult>> invoke,
        bool allowInstallPath = false,
        McpToolDispatch? dispatch = null) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = allowInstallPath ? InstallInput : GameInput,
            Annotations = annotations,
        }, (arguments, token) =>
        {
            if (arguments is null || !arguments.TryGetValue("app_code", out var code) || ReadString(code, 64) is not { } appCode ||
                arguments.Keys.Any(key => key != "app_code" && (!allowInstallPath || key != "install_path")))
                return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments", "Provide an app_code from list_games and only the documented arguments."));

            string? installPath = null;
            if (allowInstallPath && arguments.TryGetValue("install_path", out var path) && path.ValueKind != JsonValueKind.Null &&
                (installPath = ReadString(path, 512)) is null)
                return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments", "install_path must be a nonempty string or null."));

            return invoke(appCode, installPath, token);
        }, dispatch);

    private static JsonMcpTool CreateStatusTool(IGameMcpOperations operations) =>
        new JsonMcpTool(new Tool
        {
            Name = "get_game_status",
            Description = "Read the current game installation directory (install_path) and installed_version, plus running, update, and download state. An absent install_path means there is no active installation. To see every registered path, use list_games. Set refresh=true to check remote update and pre-download availability first. Track async operations with main_progress, pre_download_progress, and last_request. Use get_game_versions for remote versions, download links, or archive extraction passwords.",
            InputSchema = StatusInput,
            Annotations = ReadRemote,
        }, async (arguments, token) =>
        {
            if (arguments is not { Count: 1 or 2 } || !arguments.TryGetValue("app_code", out var code) ||
                ReadString(code, 64) is not { } appCode)
            {
                return JsonMcpTool.Error("invalid_arguments",
                    "Provide an app_code from list_games and an optional boolean refresh.");
            }

            var refresh = false;
            if (arguments.Count == 2)
            {
                if (!arguments.TryGetValue("refresh", out var refreshValue) ||
                    refreshValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return JsonMcpTool.Error("invalid_arguments",
                        "Provide only app_code and an optional boolean refresh.");
                }

                refresh = refreshValue.GetBoolean();
            }

            var state = await operations.GetGameStateAsync(appCode, refresh, token).ConfigureAwait(false);
            return state is null
                ? JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.")
                : JsonMcpTool.Result(state, McpToolJsonContext.Default.McpGameState);
        });

    private static McpServerTool CreateActionTool(
        string name, string description, McpGameAction action, IGameMcpOperations operations) =>
        ForGame(name, description, new ToolAnnotations
        {
            ReadOnlyHint = false,
            DestructiveHint = action == McpGameAction.Update,
            IdempotentHint = false,
            OpenWorldHint = action != McpGameAction.Launch,
        }, async (appCode, installPath, token) =>
        {
            var result = await operations.StartAsync(appCode, action, installPath, token).ConfigureAwait(false);
            return JsonMcpTool.Result(result);
        }, allowInstallPath: true);

    internal static string? ReadString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text &&
        text.Length <= maxLength && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) ? text : null;
}
