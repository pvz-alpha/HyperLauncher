using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Orchestration;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Mcp;

public static class GameMcpTools
{
    private static readonly JsonElement GameInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Game ID from list_games.","minLength":1,"maxLength":64}},"required":["app_code"],"additionalProperties":false}
        """);

    private static readonly JsonElement InstallInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Game ID from list_games.","minLength":1,"maxLength":64},"install_path":{"type":["string","null"],"description":"Suggested directory for install_game, or the exact active installation path to guard other operations.","minLength":1,"maxLength":512}},"required":["app_code"],"additionalProperties":false}
        """);

    private static readonly JsonElement OrderInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_codes":{"type":"array","description":"Every canonical app_code from list_games, listed once in the desired display order.","minItems":1,"uniqueItems":true,"items":{"type":"string","minLength":1,"maxLength":64}}},"required":["app_codes"],"additionalProperties":false}
        """);

    private static readonly ToolAnnotations ReadOnly = new() { ReadOnlyHint = true, OpenWorldHint = false };
    private static readonly ToolAnnotations ReadRemote = new() { ReadOnlyHint = true, OpenWorldHint = true };

    public static IReadOnlyList<McpServerTool> Create(IGameMcpOperations operations) =>
    [
        new JsonMcpTool(new Tool
        {
            Name = "list_games",
            Description = "List supported games in display order and their local installations for the active publisher.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = ReadOnly,
        }, async (arguments, token) =>
        {
            if (arguments is { Count: > 0 })
                return JsonMcpTool.Error("invalid_arguments", "list_games takes no arguments.");
            var games = await operations.ListGamesAsync(token).ConfigureAwait(false);
            return JsonMcpTool.Result(new McpGameListPayload(games), GameMcpInternalJsonContext.Default.McpGameListPayload);
        }),
        CreateStatusTool("get_game_status",
            "Read the game's current state, progress and most recent launcher request.", refresh: false, operations),
        CreateStatusTool("check_game_update",
            "Check whether the active installation has an update and return its current status.", refresh: true, operations),
        CreateActionTool("install_game",
            "Request a new installation. HyperLauncher may ask the user to confirm the installation directory and space.", McpGameAction.Install, operations),
        CreateActionTool("update_game",
            "Request an update of the active installation. HyperLauncher may ask the user to confirm.", McpGameAction.Update, operations),
        CreateActionTool("launch_game",
            "Start the active registered installation with standard game launch options.", McpGameAction.Launch, operations),
    ];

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
            Description = "Set the saved display order for all games in the active catalogue. Provide every canonical app_code from list_games once in the desired order.",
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
        ForGame("pause_game_download", "Pause the active or queued main download for this game.",
            new ToolAnnotations { ReadOnlyHint = false }, async (appCode, _, token) =>
            {
                if (catalog.Find(appCode) is not { } game)
                    return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.");

                return await actions.PauseGameAsync(game.AppCode, token).ConfigureAwait(false)
                    ? JsonMcpTool.Result(new McpOperationResult("paused"))
                    : JsonMcpTool.Error("invalid_state", "Only queued or actively downloading main tasks can be paused.");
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

    private static McpServerTool CreateStatusTool(
        string name, string description, bool refresh, IGameMcpOperations operations) =>
        ForGame(name, description, refresh ? ReadRemote : ReadOnly, async (appCode, _, token) =>
        {
            var state = await operations.GetGameStateAsync(appCode, refresh, token).ConfigureAwait(false);
            return state is null ? JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.")
                : JsonMcpTool.Result(state, McpToolJsonContext.Default.McpGameState);
        });

    private static McpServerTool CreateActionTool(
        string name, string description, McpGameAction action, IGameMcpOperations operations) =>
        ForGame(name, description, new ToolAnnotations
        {
            ReadOnlyHint = false,
            DestructiveHint = action == McpGameAction.Update,
        }, async (appCode, installPath, token) =>
        {
            var result = await operations.StartAsync(appCode, action, installPath, token).ConfigureAwait(false);
            return JsonMcpTool.Result(result);
        }, allowInstallPath: true);

    internal static string? ReadString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text &&
        text.Length <= maxLength && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) ? text : null;

}
