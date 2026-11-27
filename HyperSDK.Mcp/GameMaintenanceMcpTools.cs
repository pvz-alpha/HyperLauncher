using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

/// <summary>提供共享的游戏维护类 MCP 工具（完整性校验、卸载与可选的桌面快捷方式创建）。</summary>
public static class GameMaintenanceMcpTools
{
    public static IReadOnlyList<McpServerTool> Create(
        IGameMcpOperations operations,
        Func<string, CancellationToken, Task<McpOperationResult>>? createShortcut = null)
    {
        ArgumentNullException.ThrowIfNull(operations);

        List<McpServerTool> tools =
        [
            GameMcpTools.ForGame(
                "verify_game_integrity",
                "Request an integrity check for app_code's active installation (optional install_path guards the expected path). After user confirmation in HyperLauncher, the launcher verifies files and repairs any missing or damaged files. Use get_game_status to track main_progress and last_request.",
                new ToolAnnotations
                {
                    ReadOnlyHint = false,
                    DestructiveHint = true,
                    IdempotentHint = false,
                    OpenWorldHint = true,
                },
                async (appCode, installPath, token) =>
                {
                    var result = await operations
                        .StartAsync(appCode, McpGameAction.VerifyIntegrity, installPath, token)
                        .ConfigureAwait(false);
                    return JsonMcpTool.Result(result);
                },
                allowInstallPath: true),
            GameMcpTools.ForGame(
                "uninstall_game",
                "Request removal of app_code's active installation (optional install_path guards the expected path). The user must confirm the installation path in HyperLauncher. Use get_game_status to check last_request.",
                new ToolAnnotations
                {
                    ReadOnlyHint = false,
                    DestructiveHint = true,
                    IdempotentHint = false,
                    OpenWorldHint = false,
                },
                async (appCode, installPath, token) =>
                {
                    var result = await operations
                        .StartAsync(appCode, McpGameAction.Uninstall, installPath, token)
                        .ConfigureAwait(false);
                    return JsonMcpTool.Result(result);
                },
                allowInstallPath: true),
        ];

        if (createShortcut is not null)
        {
            tools.Add(GameMcpTools.ForGame(
                "create_game_desktop_shortcut",
                "Create a Windows desktop shortcut with the game's display name and icon that opens the game's page in HyperLauncher. Pass app_code from list_games.",
                new ToolAnnotations
                {
                    ReadOnlyHint = false,
                    DestructiveHint = false,
                    IdempotentHint = true,
                    OpenWorldHint = false,
                },
                async (appCode, _, token) =>
                {
                    var result = await createShortcut(appCode, token).ConfigureAwait(false);
                    return JsonMcpTool.Result(result);
                }));
        }

        return tools;
    }
}
