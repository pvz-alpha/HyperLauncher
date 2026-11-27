using System.Text.Json;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.ViewModels.Shell;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Mcp;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpCharacterTools(
    BootstrapContext bootstrap,
    RegionalAccountService accounts,
    ISettingsService settings,
    IGameSelectionService selection,
    INavigationService navigation,
    IDialogService dialogs,
    GameHomeViewModel home)
{
    private static readonly JsonElement DashboardInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"open":{"type":"boolean"}},"required":["open"],"additionalProperties":false}
        """);

    public IReadOnlyList<McpServerTool> Create() =>
    [
        new JsonMcpTool(new Tool
        {
            Name = "set_character_panel_visibility",
            Description = "Show or hide the currently selected game's character dashboard panel in the HyperLauncher window (opening it shows the game home page). Requires sign-in and non-immersion mode. Call select_game first if targeting another game, or use get_game_dashboard to read character stats as data.",
            InputSchema = DashboardInput,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true,
            },
        }, (arguments, _) => ValueTask.FromResult(
            arguments is { Count: 1 } && arguments.TryGetValue("open", out var open) &&
            open.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? SetDashboard(open.GetBoolean())
                : JsonMcpTool.Error("invalid_arguments", "Provide open as true or false.")), GuiMcpDispatch.InvokeAsync),
    ];

    private bool IsAvailable => bootstrap.Channel == LauncherChannel.Official;

    private CallToolResult SetDashboard(bool open)
    {
        if (!open)
        {
            // 选中游戏可能已变更而主页仍在切换，只清除目标游戏保存的展开状态。
            if (selection.CurrentGame is { } selected)
                home.TrySetDashboardOpen(selected.AppCode, open: false);
            return JsonMcpTool.Result(new McpOperationResult("ok"));
        }

        if (!IsAvailable) return AccountUnavailable();
        if (accounts.CurrentUser is not { IsSignedIn: true, Token.Length: > 0 }) return SignInRequired();
        if (selection.CurrentGame is not { Show404Page: not true } game ||
            !GameDashboard.IsSupported(game.AppCode, game.Theme))
            return DashboardUnavailable();
        if (dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation)
            return JsonMcpTool.Error("busy", "Close the current launcher dialog before opening the dashboard.");
        if (GuiMcpOperations.GetWindow() is not { DataContext: MainViewModel shell } window)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");

        // 从全部游戏页返回时，主页会恢复设置中的沉浸模式。
        var immersed = navigation.CurrentPage == AppPage.GameHome && shell.CurrentPage == AppPage.GameHome
            ? shell.IsImmersion : settings.Launcher.ImmersionMode;
        if (immersed)
            return JsonMcpTool.Error("immersion_active", "Exit immersion mode to open the character dashboard.");
        if (!home.TrySetDashboardOpen(game.AppCode, open: true))
            return JsonMcpTool.Error("not_ready", "The game home is still switching contexts. Retry after the current game is shown.");

        navigation.NavigateTo(AppPage.GameHome);
        window.ShowAndActivate();
        return JsonMcpTool.Result(new McpOperationResult(navigation.CurrentPage == AppPage.GameHome ? "ok" : "accepted"));
    }

    private static CallToolResult AccountUnavailable() =>
        JsonMcpTool.Error("unavailable", "Account access is unavailable in this launcher channel.");

    private static CallToolResult DashboardUnavailable() =>
        JsonMcpTool.Error("dashboard_unavailable", "This game has no character dashboard.");

    private static CallToolResult SignInRequired() =>
        JsonMcpTool.Error("sign_in_required", "Sign in to the active publisher in HyperLauncher.");
}
