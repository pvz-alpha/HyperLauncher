using System.Text.Json.Serialization;
using Avalonia.Threading;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.ViewModels.Shell;
using HyperLauncher.Mcp;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpCharacterTools(
    BootstrapContext bootstrap,
    RegionalAccountService accounts,
    ISettingsService settings,
    IGameCatalogService catalog,
    IGameSelectionService selection,
    IContentService content,
    INavigationService navigation,
    IDialogService dialogs,
    GameHomeViewModel home)
{
    private static readonly ToolAnnotations ReadRemote = new() { ReadOnlyHint = true, OpenWorldHint = true };

    public IReadOnlyList<McpServerTool> Create() =>
    [
        new JsonMcpTool(new Tool
        {
            Name = "open_game_dashboard",
            Description = "Open the currently selected game's character dashboard on the launcher home page.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true,
            },
        }, async (arguments, token) => arguments is { Count: > 0 }
            ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments. Use select_game to change the selected game.")
            : await Dispatcher.UIThread.InvokeAsync(OpenDashboard, DispatcherPriority.Background, token)),
        GameMcpTools.ForGame("get_game_roles",
            "List the signed-in account's characters for a game, including UID, role ID, nickname and server.",
            ReadRemote, (appCode, _, token) => QueryAsync(appCode, ReadRolesAsync, token)),
        GameMcpTools.ForGame("get_game_dashboard",
            "Get the default or bound character's dashboard, including level, sanity and task progress where available.",
            ReadRemote, (appCode, _, token) => QueryAsync(appCode, ReadDashboardAsync, token)),
    ];

    private bool IsAvailable => bootstrap.Channel == LauncherChannel.Official;

    private CallToolResult OpenDashboard()
    {
        if (!IsAvailable) return AccountUnavailable();
        if (accounts.CurrentUser is not { IsSignedIn: true, Token.Length: > 0 }) return SignInRequired();
        if (selection.CurrentGame is not { Show404Page: not true } game ||
            !DashboardViewModel.SupportsDashboard(game.AppCode, game.Theme))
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
        if (!home.TryOpenDashboard(game.AppCode))
            return JsonMcpTool.Error("not_ready", "The game home is still switching contexts. Retry after the current game is shown.");

        navigation.NavigateTo(AppPage.GameHome);
        window.ShowAndActivate();
        return JsonMcpTool.Result(new McpOperationResult(navigation.CurrentPage == AppPage.GameHome ? "ok" : "accepted"));
    }

    private async ValueTask<CallToolResult> QueryAsync(
        string appCode, Func<CharacterContext, CancellationToken, Task<CallToolResult>> query, CancellationToken token) =>
        await await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!IsAvailable) return AccountUnavailable();
            if (catalog.Find(appCode) is not { } game)
                return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.");
            var launcher = settings.Launcher;
            var publisher = launcher.Publisher;
            if (KnownGames.PublisherAppCode(game.AppCode, publisher) is null)
                return JsonMcpTool.Error("unavailable", "This game is unavailable for the active publisher.");
            if (accounts.ForRegion(publisher).CurrentUser is not { IsSignedIn: true, Token.Length: > 0 } user)
                return SignInRequired();

            var binding = CharacterBindingService.FindBinding(launcher, user, game.AppCode);
            var result = await query(new(game, publisher, binding), token);
            token.ThrowIfCancellationRequested();

            // 丢弃切换发行方、切换账号或重新绑定角色前发出的请求结果。
            var current = settings.Launcher;
            if (current.Publisher != publisher || accounts.CurrentUser is not { } active ||
                active.UserId != user.UserId || active.Token != user.Token ||
                CharacterBindingService.FindBinding(current, active, game.AppCode) != binding)
                return JsonMcpTool.Error("state_changed", "The active account or role changed. Query again.");

            return result;
        }, DispatcherPriority.Background, token);

    private async Task<CallToolResult> ReadRolesAsync(CharacterContext context, CancellationToken token)
    {
        var roles = await content.LoadGameAccountsAsync(context.Game.AppCode, token);
        if (roles is null)
            return JsonMcpTool.Error("load_failed", "The game character list could not be loaded.");

        return JsonMcpTool.Result(new McpGameRoles(context.Game.AppCode, context.PublisherName, roles),
            GuiMcpCharacterJsonContext.Default.McpGameRoles);
    }

    private async Task<CallToolResult> ReadDashboardAsync(CharacterContext context, CancellationToken token)
    {
        if (!DashboardViewModel.SupportsDashboard(context.Game.AppCode, context.Game.Theme))
            return DashboardUnavailable();
        if (context.Publisher == LauncherRegion.Global && context.Binding is null)
            return JsonMcpTool.Error("role_binding_required", "Bind a character in HyperLauncher before querying the dashboard.");

        var result = await content.LoadDashboardAsync(context.Game.AppCode, CharacterBindingService.ForRequest(context.Binding), token);
        if (result is null)
            return JsonMcpTool.Error("load_failed", "The game dashboard could not be loaded.");

        return JsonMcpTool.Result(new McpGameDashboard(context.Game.AppCode, context.PublisherName,
                result.HasDashboard, result.HasDashboard ? result : null),
            GuiMcpCharacterJsonContext.Default.McpGameDashboard);
    }

    private static CallToolResult AccountUnavailable() =>
        JsonMcpTool.Error("unavailable", "Account access is unavailable in this launcher channel.");

    private static CallToolResult DashboardUnavailable() =>
        JsonMcpTool.Error("dashboard_unavailable", "This game has no character dashboard.");

    private static CallToolResult SignInRequired() =>
        JsonMcpTool.Error("sign_in_required", "Sign in to the active publisher in HyperLauncher.");

    private readonly record struct CharacterContext(Game Game, LauncherRegion Publisher, GameRoleBinding? Binding)
    {
        public string PublisherName => Publisher == LauncherRegion.Global ? "gryphline" : "hypergryph";
    }
}

internal sealed record McpGameRoles(string AppCode, string Publisher, IReadOnlyList<GameAccount> Roles);
internal sealed record McpGameDashboard(string AppCode, string Publisher, bool HasCharacter, GetKanbanResponse? Dashboard);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpGameRoles))]
[JsonSerializable(typeof(McpGameDashboard))]
internal sealed partial class GuiMcpCharacterJsonContext : JsonSerializerContext;
